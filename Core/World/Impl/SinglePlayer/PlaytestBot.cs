using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using Helion.ACS;
using Helion.Geometry.Segments;
using Helion.Geometry.Vectors;
using Helion.Maps.Specials;
using Helion.Maps.Specials.ZDoom;
using Helion.Menus.Base;
using Helion.Resources.Definitions.MapInfo;
using Helion.Resources.Definitions.ZDoom;
using Helion.Util;
using Helion.World.Blockmap;
using Helion.World.Entities;
using Helion.World.Entities.Definition;
using Helion.World.Entities.Definition.States;
using Helion.World.Entities.Inventories;
using Helion.World.Entities.Inventories.Powerups;
using Helion.World.Entities.Players;
using Helion.World.Geometry.Lines;
using Helion.World.Geometry.Sectors;
using Helion.World.Geometry.Subsectors;
using Helion.World.Physics;
using Helion.World.Physics.Blockmap;
using Helion.World.Special.SectorMovement;

namespace Helion.World.Impl.SinglePlayer;

/// <summary>
/// General-purpose, zero-external-dependency 35 Hz real-time playtest bot that feeds
/// standard TickCommands (smooth mouse look, strafing, dodging, semi-auto/auto firing,
/// weapon selection, sector-graph portal pathfinding, door/switch Use, and exit completion).
/// Dormant with zero overhead unless explicitly activated via -playtestbot or `playtestbot 1`.
/// </summary>
public sealed class PlaytestBot
{
    private const double MaxYawStep = 0.24;          // ~13.75 deg/tic (~481 deg/sec) smooth look
    private const double MaxPitchStep = 0.12;        // ~6.9 deg/tic smooth vertical aim
    private const double AimFireToleranceYaw = 0.14; // ~8 deg
    private const double AimFireTolerancePitch = 0.26;
    private const double MaxStepUpHeight = 24.0;
    private const double MinPassClearance = 56.0;
    private const double UseTriggerDistance = 62.0;

    // Zero-allocation 2D local grid detour constants (37x37 @ 12u = +-216u around player)
    private const int LocalGridSize = 37;
    private const int LocalGridHalf = LocalGridSize / 2;
    private const int LocalGridCells = LocalGridSize * LocalGridSize;
    private const double LocalGridCell = 12.0;
    private const double LocalProbeRadius = 13.0;
    private const double DirectClearRadius = 16.2;

    private enum WaypointKind : byte
    {
        Walk = 0,
        ExitOrSwitch = 1,
        LedgeJump = 2,
        GapSprint = 3,
        GapJump = 4,
        LiftRide = 5,
        ShootSwitch = 6,
        TeleportCross = 7,
    }

    private enum LiftRideState : byte
    {
        None = 0,
        CallingSwitch = 1,
        WaitingForDrop = 2,
        Boarding = 3,
        RidingUp = 4,
        ExitingTop = 5,
    }

    private readonly struct LiftPlan
    {
        public readonly Line? CallLine;
        public readonly Vec2D CallPos;
        public readonly Vec2D CallAltPos;
        public readonly int LiftSectorId;
        public readonly Vec2D BoardWaitPos;
        public readonly Vec2D PlatformPos;
        public readonly Vec2D ExitPos;
        public readonly Line? TopDoorLine;
        public readonly double TargetTopZ;
        public readonly bool IsIslandTop;
        public readonly bool IsDownward;

        public LiftPlan(
            Line? callLine,
            Vec2D callPos,
            Vec2D callAltPos,
            int liftSectorId,
            Vec2D boardWaitPos,
            Vec2D platformPos,
            Vec2D exitPos,
            Line? topDoorLine,
            double targetTopZ,
            bool isIslandTop,
            bool isDownward = false)
        {
            CallLine = callLine;
            CallPos = callPos;
            CallAltPos = callAltPos;
            LiftSectorId = liftSectorId;
            BoardWaitPos = boardWaitPos;
            PlatformPos = platformPos;
            ExitPos = exitPos;
            TopDoorLine = topDoorLine;
            TargetTopZ = targetTopZ;
            IsIslandTop = isIslandTop;
            IsDownward = isDownward;
        }
    }

    private readonly struct Waypoint
    {
        public readonly Vec2D Position;
        public readonly Line? TriggerLine;
        public readonly WaypointKind Kind;
        public readonly Vec2D LaunchEdge;
        public readonly double TargetFloorZ;
        public readonly int LiftPlanIndex;

        public bool IsExitOrSwitch => Kind == WaypointKind.ExitOrSwitch;
        public bool IsJumpOrGap => Kind is WaypointKind.LedgeJump or WaypointKind.GapSprint or WaypointKind.GapJump;

        public Waypoint(
            Vec2D position,
            Line? triggerLine,
            WaypointKind kind = WaypointKind.Walk,
            Vec2D launchEdge = default,
            double targetFloorZ = 0.0,
            int liftPlanIndex = -1)
        {
            Position = position;
            TriggerLine = triggerLine;
            Kind = kind;
            LaunchEdge = launchEdge;
            TargetFloorZ = targetFloorZ;
            LiftPlanIndex = liftPlanIndex;
        }
    }

    private readonly struct DropEdge
    {
        public readonly int FromId;
        public readonly int SegIdx;
        public readonly int PartnerId;
        public readonly Vec2D EntryPos;
        public readonly Line? DoorLine;

        public DropEdge(int fromId, int segIdx, int partnerId, Vec2D entryPos, Line? doorLine)
        {
            FromId = fromId;
            SegIdx = segIdx;
            PartnerId = partnerId;
            EntryPos = entryPos;
            DoorLine = doorLine;
        }
    }

    // Reused Subsector-Graph BFS / pathfinding buffers (zero per-tick heap allocations)
    private readonly Queue<int> m_bfsQueue = new();
    private readonly List<DropEdge> m_bfsDropEdges = new(64);
    private readonly List<DropEdge> m_bfsUnsafeDropEdges = new(32);
    private readonly List<Waypoint> m_path = new();
    private readonly List<int> m_nodeChain = new();
    private readonly List<int> m_segChain = new();
    private readonly List<int> m_jumpSeedNodes = new(256);
    private readonly List<int> m_hopSeedBuffer = new(256);
    private readonly List<LiftPlan> m_bfsLiftPlans = new(16);
    private readonly HashSet<int> m_unreachableKeySectors = new();
    private readonly HashSet<int> m_keyDirectTags = new();
    private readonly HashSet<int> m_keyAdjacentTags = new();
    private readonly HashSet<int> m_exitBarrierTags = new();
    private readonly Queue<int> m_revSecQueue = new(32);
    private readonly HashSet<int> m_revSecVisited = new();
    private int m_loweringKeySectorId = -1;
    private Vec2D m_loweringKeyPos;
    private int m_waitingFloorSectorId = -1;
    private Vec2D m_waitingFloorPos;
    private int[] m_parentNode = [];
    private int[] m_parentSeg = [];
    private Vec2D[] m_entryPos = [];
    private byte[] m_parentJumpKind = [];
    private Vec2D[] m_parentRunwayPos = [];
    private Vec2D[] m_parentLaunchEdge = [];
    private double[] m_parentJumpMargin = [];
    private int[] m_parentLiftPlanIdx = [];
    private Line?[] m_enteredDoorLine = [];
    private bool[] m_reachedViaDrop = [];
    private int[] m_visitStamp = [];
    private int[] m_exploredStamp = [];
    private int[] m_everExploredStamp = [];
    private int m_currentStamp;
    private int m_currentExploreEpoch = 1;
    private int m_mapVisitEpoch = 1;
    private int m_jumpCommitTicks;

    // Active 5-state elevator / lift ride controller (handles switch-called, CrossLine floor pads, direct-use, & freestanding lift boxes)
    private LiftRideState m_liftState;
    private Line? m_liftCallLine;
    private Vec2D m_liftCallPos;
    private Vec2D m_liftCallAltPos;
    private bool m_liftCrossFlip;
    private bool m_liftIsIslandTop;
    private bool m_liftIsDownward;
    private int m_liftSectorId = -1;
    private int m_prevTickSectorId = -1;
    private double m_prevTickSectorFloorZ;
    private double m_sectorEntryFromZ;
    private int m_recentLiftSectorId = -1;
    private int m_recentLiftUntilTick = -100;
    private Vec2D m_liftBoardWaitPos;
    private Vec2D m_liftPlatformPos;
    private Vec2D m_liftExitPos;
    private Line? m_liftTopDoorLine;
    private double m_liftTargetTopZ;
    private int m_liftStateTicks;
    private int m_liftRetries;
    private Line? m_pendingUsedLiftLine;
    private int m_pendingUsedLiftTick = -100;
    private readonly Queue<int> m_liftBfsQueue = new(128);
    private int[] m_liftBfsParent = [];
    private int[] m_liftBfsStamp = [];
    private int m_liftBfsCurStamp;
    private readonly List<Vec2D> m_liftApproachWaypoints = new(32);
    private int m_liftApproachIndex;
    private int m_liftApproachTick = -100;
    private Vec2D m_liftApproachTarget;

    // Reused 2D local grid detour buffers (routes cleanly around interior barrier walls/pillars)
    private readonly Queue<int> m_localQueue = new(256);
    private readonly int[] m_localVisit = new int[LocalGridCells];
    private readonly int[] m_localParent = new int[LocalGridCells];
    private readonly double[] m_localFloorZ = new double[LocalGridCells];
    private readonly List<Vec2D> m_localDetour = new(64);
    private int m_localStamp;
    private int m_localDetourIndex;
    private int m_localDetourTick = -100;
    private Vec2D m_localDetourTarget;

    private int m_pathIndex;
    private int m_replanCooldown;
    private int m_strafeDir = 1;
    private int m_strafeSwitchTicks = 35;
    private int m_evadeTicks;
    private int m_evadeDir = 1;
    private int m_stuckCheckTick;
    private Vec2D m_stuckOrigin;
    private int m_lastUseTick = -100;
    private int m_deadTicks;
    private readonly Dictionary<int, int> m_skipEntityUntilTick = new();
    private readonly Dictionary<int, (int UntilTick, Vec3D SkipPos)> m_skipCombatUntilTick = new();
    private readonly Dictionary<int, (int FutileTicks, int LastSeenTick, int LastHealth)> m_combatFutility = new();
    private readonly Dictionary<int, int> m_skipLineUntilTick = new();
    private int m_lastCombatDamageTick = -1000;
    private readonly record struct WeaponFireProfile(
        bool IsProjectile,
        double ProjectileRadius,
        double ProjectileHalfHeight,
        double MuzzleZOffset,
        bool IsExplosive);

    private readonly record struct WeaponStateEval(
        bool CanFire,
        int EffectiveAmmoCost,
        bool HasActiveUpgradeBranch,
        bool FailedDueToAmmoPrint,
        bool FailedDueToLocked,
        bool FailedDueToSwitch,
        bool IsChargeRelease,
        bool IsExplosive,
        bool IsDefensive);

    private readonly record struct AimSolution(
        Vec3D AimPoint,
        Vec3D MuzzleOrigin,
        bool HasClearShot,
        bool IsPartialOcclusion,
        int PeekSide);

    private static readonly double[] AimGridLatFracs = [-0.78, -0.42, 0.0, 0.42, 0.78];
    private static readonly double[] AimGridZFracs = [0.14, 0.30, 0.55, 0.78, 0.90];

    private static readonly EntityActionFunctions.ActionFunction? s_fnFireMissile = GetActionFunctionOrNull("A_FIREMISSILE");
    private static readonly EntityActionFunctions.ActionFunction? s_fnFirePlasma = GetActionFunctionOrNull("A_FIREPLASMA");
    private static readonly EntityActionFunctions.ActionFunction? s_fnFireBfg = GetActionFunctionOrNull("A_FIREBFG");
    private static readonly EntityActionFunctions.ActionFunction? s_fnFireOldBfg = GetActionFunctionOrNull("A_FIREOLDBFG");
    private static readonly EntityActionFunctions.ActionFunction? s_fnFireCustomMissile = GetActionFunctionOrNull("A_FIRECUSTOMMISSILE");
    private static readonly EntityActionFunctions.ActionFunction? s_fnFireStGrenade = GetActionFunctionOrNull("A_FIRESTGRENADE");
    private static readonly EntityActionFunctions.ActionFunction? s_fnDecorateAnon = GetActionFunctionOrNull("__DECORATE_ANON__");
    private static readonly EntityActionFunctions.ActionFunction? s_fnFirePistol = GetActionFunctionOrNull("A_FIREPISTOL");
    private static readonly EntityActionFunctions.ActionFunction? s_fnFireShotgun = GetActionFunctionOrNull("A_FIRESHOTGUN");
    private static readonly EntityActionFunctions.ActionFunction? s_fnFireShotgun2 = GetActionFunctionOrNull("A_FIRESHOTGUN2");
    private static readonly EntityActionFunctions.ActionFunction? s_fnFireCGun = GetActionFunctionOrNull("A_FIRECGUN");
    private static readonly EntityActionFunctions.ActionFunction? s_fnFireBullets = GetActionFunctionOrNull("A_FIREBULLETS");
    private static readonly EntityActionFunctions.ActionFunction? s_fnFireAssaultGun = GetActionFunctionOrNull("A_FIREASSAULTGUN");
    private static readonly EntityActionFunctions.ActionFunction? s_fnRailAttack = GetActionFunctionOrNull("A_RAILATTACK");
    private static readonly EntityActionFunctions.ActionFunction? s_fnFireRailGun = GetActionFunctionOrNull("A_FireRailGun");
    private static readonly EntityActionFunctions.ActionFunction? s_fnPunch = GetActionFunctionOrNull("A_PUNCH");
    private static readonly EntityActionFunctions.ActionFunction? s_fnCustomPunch = GetActionFunctionOrNull("A_CUSTOMPUNCH");
    private static readonly EntityActionFunctions.ActionFunction? s_fnSaw = GetActionFunctionOrNull("A_SAW");
    private static readonly EntityActionFunctions.ActionFunction? s_fnJumpIf = GetActionFunctionOrNull("A_JUMPIF");
    private static readonly EntityActionFunctions.ActionFunction? s_fnJumpIfInventory = GetActionFunctionOrNull("A_JUMPIFINVENTORY");
    private static readonly EntityActionFunctions.ActionFunction? s_fnJumpIfNoAmmo = GetActionFunctionOrNull("A_JUMPIFNOAMMO");
    private static readonly EntityActionFunctions.ActionFunction? s_fnJump = GetActionFunctionOrNull("A_JUMP");
    private static readonly EntityActionFunctions.ActionFunction? s_fnTakeInventory = GetActionFunctionOrNull("A_TAKEINVENTORY");
    private static readonly EntityActionFunctions.ActionFunction? s_fnGiveInventory = GetActionFunctionOrNull("A_GIVEINVENTORY");
    private static readonly EntityActionFunctions.ActionFunction? s_fnSelectWeapon = GetActionFunctionOrNull("A_SELECTWEAPON");
    private static readonly EntityActionFunctions.ActionFunction? s_fnLower = GetActionFunctionOrNull("A_LOWER");
    private static readonly EntityActionFunctions.ActionFunction? s_fnPrint = GetActionFunctionOrNull("A_PRINT");
    private static readonly EntityActionFunctions.ActionFunction? s_fnPrintBold = GetActionFunctionOrNull("A_PRINTBOLD");
    private static readonly EntityActionFunctions.ActionFunction? s_fnWeaponReady = GetActionFunctionOrNull("A_WEAPONREADY");
    private static readonly EntityActionFunctions.ActionFunction? s_fnReFire = GetActionFunctionOrNull("A_REFIRE");

    private static EntityActionFunctions.ActionFunction? GetActionFunctionOrNull(string name) =>
        EntityActionFunctions.AllActionFunctions.TryGetValue(name, out var fn) ? fn : null;

    private readonly Dictionary<int, WeaponFireProfile> m_weaponFireProfiles = new();
    private AimSolution m_currentAimSolution;
    private int m_occludedCombatTicks;
    private int m_occludedCombatTargetId = -1;

    private int m_combatTargetTrackId = -1;
    private int m_combatTargetTrackHealth;
    private int m_combatTargetTrackTick;
    private Vec2D m_combatStuckOrigin;
    private int m_combatStuckTick;
    private int m_currentGoalEntityId = -1;
    private int m_currentGoalLineId = -1;
    private int m_trackedLineGoalId = -1;
    private int m_lineGoalProgressTick;
    private double m_lineGoalBestDistSq = double.MaxValue;
    private int m_lineGoalBestHops = int.MaxValue;
    private int m_usedSwitchLineId = -1;
    private int m_usedSwitchCount;
    private int m_timedRemoteDoorTag;
    private int m_timedRemoteDoorUntilTick;
    private int m_timedRemoteDoorFromSecId = -1;
    private bool m_timedRemoteDoorEnteredDoor;
    private bool m_timedRemoteDoorIsClosing;
    private Line? m_pendingRemoteDoorSwitchLine;
    private int m_pendingRemoteDoorSwitchTick = -100;
    private readonly Dictionary<int, int> m_remoteDoorSwitchTryCount = new();
    private int m_doorWaitLineId = -1;
    private int m_doorWaitStartTick;
    private int m_activePickupId = -1;
    private int m_goalProgressTick;
    private double m_goalBestDistSq = double.MaxValue;
    private int m_lastTargetId = -1;
    private int m_combatHoldTicks;
    private int m_lastWeaponSwitchTick = -100;

    // Macro stuck detection & optional Gemini Assist bridge (zero overhead when AssistDirectory == null)
    private Vec2D m_progressAnchorPos;
    private int m_progressAnchorTick = -1;
    private int m_lastObservedKills;
    private int m_lastObservedKeys;
    private int m_lastMeaningfulProgressTick = -1;
    private string m_currentMode = "navigating";
    private string m_currentGoalType = "none";
    private Vec2D m_currentGoalPos;
    private bool m_rushingTimedKey;

    private readonly MemoryStream m_jsonBuffer = new(2048);
    private readonly List<(double Dist, string Kind, int Id, double RelYawDeg, double ZDelta, bool Activated, bool Reachable, string Special, Vec2D Pos)> m_nearbyCache = new(32);
    private readonly List<(double Dist, double RelYawDeg, Vec2D Pos)> m_exploreTargetsCache = new(8);
    private readonly List<(Vec2D Pos, int SubsectorId, int UntilTick)> m_avoidZones = new(12);
    private int m_lastTelemetryTick = -100;
    private int m_lastPollTick = -100;
    private int m_lastAssistSeq = -1;
    private bool m_exitTelemetryWritten;

    // Persistent Gemini navigation commitment (prevents rebounding back to stuck routes)
    private bool m_assistNavGoalActive;
    private Vec2D m_assistNavGoalPos;
    private Line? m_assistNavGoalLine;
    private bool m_assistNavGoalUseOnArrive;
    private int m_assistNavGoalUntilTick;
    private int m_assistUnreachableCount;
    private Vec2D m_assistPreferredDir;
    private int m_assistPreferredUntilTick;

    // Active Gemini Assist direct-maneuver state (executed natively at 35 Hz)
    private int m_assistTicksRemaining;
    private bool m_assistIsGoto;
    private Vec2D m_assistGotoPos;
    private bool m_assistGotoUseOnArrive;
    private bool m_assistGotoJumpOnEdge;
    private double m_assistTargetYaw;
    private double m_assistTargetPitch;
    private bool m_assistHasPitch;
    private double m_assistForward;
    private double m_assistStrafe;
    private bool m_assistJump;
    private bool m_assistUse;
    private bool m_assistFire;
    private bool m_assistAllowCombatInterrupt = true;

    private enum StoreCategory : byte
    {
        PermanentUpgrade = 0,
        EmergencyAmmo = 1,
        EmergencyHealth = 2,
        EmergencyArmor = 3,
        WeaponAcquire = 4,
        CombatPowerup = 5,
        UtilityConversion = 6,
    }

    private sealed class StoreItem
    {
        public string MenuName = string.Empty;
        public string MenuTitle = string.Empty;
        public string GateCVarName = string.Empty;
        public string ItemName = string.Empty;
        public string CostBadge = string.Empty;
        public string RawCommand = string.Empty;
        public int XpCost;
        public int PowerNodeCost;
        public int KeyCost;
        public int ExtraLifeCost;
        public bool IsSell;
        public bool IsOneTime;
        public StoreCategory Category;
        public int BasePriority;
        public string WeaponHint = string.Empty;
        public bool IsAltfireUnlock;
        public bool IsModeUnlock;
        public bool IsAmmoUpgrade;
        public bool IsBladeUpgrade;
        public bool IsShoulderUnlock;
        public bool IsHookUnlock;
        public bool IsDashUpgrade;
        public bool Purchased;
        public int CooldownUntilTick;
        public int RejectCount;
        public int RejectedAtPurchaseTotal = -1;
        public int LastRejectTick = -1000;
    }

    // General-purpose mod BuyMenu & active ability state (discovered lazily from MENUDEF + KEYCONF; dormant on vanilla)
    private readonly List<StoreItem> m_storeItems = new(64);
    private readonly HashSet<string> m_purchasedStoreCommands = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> m_disabledStoreMenus = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> m_menuSuccessCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, int> m_menuRejectCounts = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> m_unlockedAltKeywords = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> m_unlockedModeKeywords = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> m_unlockedAmmoKeywords = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> m_altTransformedWeapons = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> m_ammoToggledWeapons = new(StringComparer.OrdinalIgnoreCase);
    private bool m_modMetadataScanned;
    private int m_lastStoreEvalTick = -100;
    private int m_pendingStoreIdx = -1;
    private int m_pendingStoreTick = -100;
    private int m_pendingXp;
    private int m_pendingNodes;
    private int m_pendingKeys;
    private int m_pendingLives;
    private int m_totalPurchases;
    private int m_storeRejectionsCount;
    private string m_lastPurchasedLabel = string.Empty;
    private string? m_bladeAbilityCmd;
    private string? m_shoulderAbilityCmd;
    private string? m_shoulderModeCmd;
    private string? m_weaponModeCmd;
    private bool m_hasUser1Ability;
    private bool m_hasUser2Ability;
    private bool m_hasUser3Ability;
    private bool m_ownsBladeUpgrade;
    private bool m_ownsShoulderEquipment;
    private bool m_ownsHookEquipment;
    private bool m_ownsDashUpgrade;
    private int m_lastBladeTick = -1000;
    private int m_lastShoulderTick = -1000;
    private int m_lastShoulderProbeTick = -1000;
    private int m_shoulderFiresSinceModeCycle;
    private int m_lastDashTick = -1000;
    private int m_lastHookTick = -1000;
    private int m_lastAltFireTick = -1000;
    private int m_lastWeaponModeToggleTick = -1000;
    private int m_pendingModeRecoveryUntilTick = -1000;
    private int m_lastUser2ToggleTick = -1000;
    private int m_altFireHoldTicks;
    private int m_altFireUsesOnWeapon;
    private string m_trackedWeaponName = string.Empty;
    private int m_weaponContinuousUseTicks;
    private int m_weaponModeChangesCount;
    private string? m_pendingAltOriginWeapon;
    private int m_pendingAltOriginSlot = -1;
    private int m_pendingAltOriginTick = -100;
    private int m_user1PulseTicks;
    private int m_user2PulseTicks;
    private int m_user3PulseTicks;
    private int m_abilitiesUsedCount;
    private int m_deathCount;
    private bool m_sessionLoaded;
    private bool m_sessionDirty;
    private volatile SaveNotification? m_lastSaveNotification;
    private SaveNotification? m_exportedSaveNotification;

    private sealed record SaveNotification(string FileName, string MapName);

    public bool AutoRespawn { get; set; } = true;
    public string? AssistDirectory { get; set; }
    public int TicksExecuted { get; private set; }
    public double StuckSeconds { get; private set; }
    public string CurrentMode => m_currentMode;
    public int LastAssistSeqApplied => m_lastAssistSeq;
    public string CurrentGoalType => m_currentGoalType;
    public Vec2D CurrentGoalPos => m_currentGoalPos;
    public int CurrentGoalLineId => m_currentGoalLineId;
    public int StoreCatalogCount => m_storeItems.Count;
    public int ModPurchasesCount => m_totalPurchases;
    public int ModStoreRejectedCount => m_storeRejectionsCount;
    public string LastPurchasedItem => m_lastPurchasedLabel;
    public int ModAbilitiesUsedCount => m_abilitiesUsedCount;
    public int WeaponModeChangesCount => m_weaponModeChangesCount;
    public Vec3D CurrentAimPoint => m_currentAimSolution.AimPoint;
    public bool CurrentTargetHasClearShot => m_currentAimSolution.HasClearShot;
    public bool CurrentAimIsPartialOcclusion => m_currentAimSolution.IsPartialOcclusion;
    public string CurrentNavDebug => m_liftState != LiftRideState.None
        ? $"LIFT:{m_liftState}(s{m_liftSectorId},dn={m_liftIsDownward},call=L{m_liftCallLine?.Id ?? -1}@({m_liftCallPos.X:F0},{m_liftCallPos.Y:F0}),plat=({m_liftPlatformPos.X:F0},{m_liftPlatformPos.Y:F0}),exit=({m_liftExitPos.X:F0},{m_liftExitPos.Y:F0}),t={m_liftStateTicks})"
        : (m_pathIndex < m_path.Count
            ? $"WP[{m_pathIndex}/{m_path.Count}]:{m_path[m_pathIndex].Kind}@({m_path[m_pathIndex].Position.X:F0},{m_path[m_pathIndex].Position.Y:F0},z={m_path[m_pathIndex].TargetFloorZ:F0},L{m_path[m_pathIndex].TriggerLine?.Id ?? -1})"
            : "WP:none");

    public string DumpCurrentPath()
    {
        if (m_path.Count == 0)
            return "EMPTY";
        var sb = new System.Text.StringBuilder();
        for (int i = 0; i < m_path.Count; i++)
        {
            var w = m_path[i];
            if (i > 0) sb.Append(" -> ");
            sb.Append(System.Globalization.CultureInfo.InvariantCulture,
                $"{i}:{w.Kind}@({w.Position.X:F0},{w.Position.Y:F0},z={w.TargetFloorZ:F0}");
            if (w.IsJumpOrGap)
                sb.Append(System.Globalization.CultureInfo.InvariantCulture, $",edge=({w.LaunchEdge.X:F0},{w.LaunchEdge.Y:F0})");
            if (w.TriggerLine != null)
                sb.Append(System.Globalization.CultureInfo.InvariantCulture, $",L{w.TriggerLine.Id}");
            if (w.Kind == WaypointKind.LiftRide && (uint)w.LiftPlanIndex < (uint)m_bfsLiftPlans.Count)
            {
                var lp = m_bfsLiftPlans[w.LiftPlanIndex];
                sb.Append(System.Globalization.CultureInfo.InvariantCulture, $",liftS{lp.LiftSectorId}->z{lp.TargetTopZ:F0}");
            }
            sb.Append(')');
        }
        return sb.ToString();
    }

    /// <summary>
    /// Copies permanent upgrade knowledge across map transitions (e.g. MAP01 -> MAP02 -> MAP03 -> MAP04)
    /// when the player carries inventory over from the previous level.
    /// </summary>
    public void CopySessionUpgradesFrom(PlaytestBot? previous)
    {
        if (previous == null)
            return;

        foreach (string cmd in previous.m_purchasedStoreCommands)
            m_purchasedStoreCommands.Add(cmd);
        foreach (string menu in previous.m_disabledStoreMenus)
            m_disabledStoreMenus.Add(menu);
        foreach (string kw in previous.m_unlockedAltKeywords)
            m_unlockedAltKeywords.Add(kw);
        foreach (string kw in previous.m_unlockedModeKeywords)
            m_unlockedModeKeywords.Add(kw);
        foreach (string kw in previous.m_unlockedAmmoKeywords)
            m_unlockedAmmoKeywords.Add(kw);
        foreach (string w in previous.m_altTransformedWeapons)
            m_altTransformedWeapons.Add(w);
        m_ownsBladeUpgrade |= previous.m_ownsBladeUpgrade;
        m_ownsShoulderEquipment |= previous.m_ownsShoulderEquipment;
        m_ownsHookEquipment |= previous.m_ownsHookEquipment;
        m_ownsDashUpgrade |= previous.m_ownsDashUpgrade;
        m_totalPurchases = previous.m_totalPurchases;
        m_lastPurchasedLabel = previous.m_lastPurchasedLabel;
        m_sessionLoaded = true;
        m_sessionDirty = true;
    }

    /// <summary>
    /// Thread-safe notification called by Client after an autosave finishes flushing to disk.
    /// </summary>
    public void NotifySaveCompleted(string fileName, string mapName)
    {
        if (string.IsNullOrWhiteSpace(fileName) || string.IsNullOrWhiteSpace(mapName))
            return;
        m_lastSaveNotification = new SaveNotification(fileName, mapName);
    }

    public int OwnedStoreUpgradesCount => m_purchasedStoreCommands.Count;
    public bool OwnsBladeUpgrade => m_ownsBladeUpgrade;
    public bool OwnsShoulderEquipment => m_ownsShoulderEquipment;
    public bool OwnsHookEquipment => m_ownsHookEquipment;
    public bool OwnsDashUpgrade => m_ownsDashUpgrade;

    /// <summary>
    /// Persists purchased one-time mod upgrades and unlocked ability flags to JSON (Native AOT safe)
    /// so resumed checkpoint runs retain full upgrade knowledge without re-buying or losing abilities.
    /// </summary>
    public void SaveSessionState(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return;

        try
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            using var ms = new MemoryStream(1024);
            using (var w = new Utf8JsonWriter(ms))
            {
                w.WriteStartObject();
                w.WriteNumber("version", 1);
                w.WriteNumber("totalPurchases", m_totalPurchases);
                w.WriteString("lastPurchasedLabel", m_lastPurchasedLabel);
                w.WriteBoolean("ownsBladeUpgrade", m_ownsBladeUpgrade);
                w.WriteBoolean("ownsShoulderEquipment", m_ownsShoulderEquipment);
                w.WriteBoolean("ownsHookEquipment", m_ownsHookEquipment);
                w.WriteBoolean("ownsDashUpgrade", m_ownsDashUpgrade);

                WriteStringSet(w, "purchasedStoreCommands", m_purchasedStoreCommands);
                WriteStringSet(w, "disabledStoreMenus", m_disabledStoreMenus);
                WriteStringSet(w, "unlockedAltKeywords", m_unlockedAltKeywords);
                WriteStringSet(w, "unlockedModeKeywords", m_unlockedModeKeywords);
                WriteStringSet(w, "unlockedAmmoKeywords", m_unlockedAmmoKeywords);
                WriteStringSet(w, "altTransformedWeapons", m_altTransformedWeapons);
                w.WriteEndObject();
            }

            string tmpPath = filePath + ".tmp";
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(ms.GetBuffer(), 0, (int)ms.Length);
            }
            File.Move(tmpPath, filePath, overwrite: true);
        }
        catch (IOException)
        {
            // Non-fatal: external reader may momentarily hold the file
        }
        catch (UnauthorizedAccessException)
        {
            // Non-fatal
        }
    }

    /// <summary>
    /// Loads and merges persisted bot upgrade session JSON produced by <see cref="SaveSessionState"/>.
    /// </summary>
    public bool TryLoadSessionState(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
            return false;

        try
        {
            byte[] raw = File.ReadAllBytes(filePath);
            if (raw.Length == 0)
                return false;

            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            ReadStringSet(root, "purchasedStoreCommands", m_purchasedStoreCommands);
            ReadStringSet(root, "disabledStoreMenus", m_disabledStoreMenus);
            ReadStringSet(root, "unlockedAltKeywords", m_unlockedAltKeywords);
            ReadStringSet(root, "unlockedModeKeywords", m_unlockedModeKeywords);
            ReadStringSet(root, "unlockedAmmoKeywords", m_unlockedAmmoKeywords);
            ReadStringSet(root, "altTransformedWeapons", m_altTransformedWeapons);

            m_ownsBladeUpgrade |= GetJsonBool(root, "ownsBladeUpgrade", false);
            m_ownsShoulderEquipment |= GetJsonBool(root, "ownsShoulderEquipment", false);
            m_ownsHookEquipment |= GetJsonBool(root, "ownsHookEquipment", false);
            m_ownsDashUpgrade |= GetJsonBool(root, "ownsDashUpgrade", false);

            if (root.TryGetProperty("totalPurchases", out var tpEl) && tpEl.TryGetInt32(out int tp) && tp > m_totalPurchases)
                m_totalPurchases = tp;
            if (root.TryGetProperty("lastPurchasedLabel", out var lblEl) && lblEl.ValueKind == JsonValueKind.String)
            {
                string lbl = lblEl.GetString() ?? string.Empty;
                if (string.IsNullOrEmpty(m_lastPurchasedLabel) && !string.IsNullOrEmpty(lbl))
                    m_lastPurchasedLabel = lbl;
            }

            // If metadata was already scanned, mark newly loaded one-time commands as purchased
            for (int i = 0; i < m_storeItems.Count; i++)
            {
                if (m_storeItems[i].IsOneTime && m_purchasedStoreCommands.Contains(m_storeItems[i].RawCommand))
                    m_storeItems[i].Purchased = true;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private void SaveSessionStateToAssistDir()
    {
        if (string.IsNullOrWhiteSpace(AssistDirectory))
            return;
        m_sessionDirty = false;
        SaveSessionState(Path.Combine(AssistDirectory, "bot_session.json"));
    }

    private void TryLoadSessionStateFromAssistDir()
    {
        if (string.IsNullOrWhiteSpace(AssistDirectory))
            return;
        TryLoadSessionState(Path.Combine(AssistDirectory, "bot_session.json"));
    }

    private static void WriteStringSet(Utf8JsonWriter writer, string propertyName, HashSet<string> values)
    {
        writer.WriteStartArray(propertyName);
        foreach (string val in values)
            writer.WriteStringValue(val);
        writer.WriteEndArray();
    }

    private static void ReadStringSet(JsonElement root, string propertyName, HashSet<string> target)
    {
        if (!root.TryGetProperty(propertyName, out var arr) || arr.ValueKind != JsonValueKind.Array)
            return;
        foreach (var item in arr.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                string? val = item.GetString();
                if (!string.IsNullOrWhiteSpace(val))
                    target.Add(val);
            }
        }
    }

    public void Reset()
    {
        m_path.Clear();
        m_pathIndex = 0;
        m_jumpCommitTicks = 0;
        m_bfsLiftPlans.Clear();
        m_unreachableKeySectors.Clear();
        m_keyDirectTags.Clear();
        m_keyAdjacentTags.Clear();
        m_exitBarrierTags.Clear();
        m_loweringKeySectorId = -1;
        m_loweringKeyPos = Vec2D.Zero;
        m_waitingFloorSectorId = -1;
        m_waitingFloorPos = Vec2D.Zero;
        m_liftState = LiftRideState.None;
        m_liftCallLine = null;
        m_liftCrossFlip = false;
        m_liftIsIslandTop = false;
        m_liftIsDownward = false;
        m_liftSectorId = -1;
        m_liftTopDoorLine = null;
        m_liftStateTicks = 0;
        m_liftRetries = 0;
        m_pendingUsedLiftLine = null;
        m_pendingUsedLiftTick = -100;
        m_liftApproachWaypoints.Clear();
        m_liftApproachIndex = 0;
        m_liftApproachTick = -100;
        m_prevTickSectorId = -1;
        m_prevTickSectorFloorZ = 0.0;
        m_sectorEntryFromZ = 0.0;
        m_recentLiftSectorId = -1;
        m_recentLiftUntilTick = -100;
        m_localDetour.Clear();
        m_localDetourIndex = 0;
        m_localDetourTick = -100;
        m_replanCooldown = 0;
        m_evadeTicks = 0;
        m_stuckCheckTick = 0;
        m_lastUseTick = -100;
        m_deadTicks = 0;
        m_lastTargetId = -1;
        m_combatHoldTicks = 0;
        m_lastWeaponSwitchTick = -100;
        m_skipEntityUntilTick.Clear();
        m_skipCombatUntilTick.Clear();
        m_combatFutility.Clear();
        m_skipLineUntilTick.Clear();
        m_lastCombatDamageTick = -1000;
        m_combatTargetTrackId = -1;
        m_combatTargetTrackHealth = 0;
        m_combatTargetTrackTick = 0;
        m_combatStuckOrigin = Vec2D.Zero;
        m_combatStuckTick = 0;
        m_avoidZones.Clear();
        m_currentExploreEpoch++;
        if (m_currentExploreEpoch == int.MaxValue)
        {
            Array.Clear(m_exploredStamp);
            m_currentExploreEpoch = 1;
        }
        m_mapVisitEpoch++;
        if (m_mapVisitEpoch == int.MaxValue)
        {
            Array.Clear(m_everExploredStamp);
            m_mapVisitEpoch = 1;
        }
        m_currentGoalEntityId = -1;
        m_currentGoalLineId = -1;
        m_trackedLineGoalId = -1;
        m_lineGoalProgressTick = 0;
        m_lineGoalBestDistSq = double.MaxValue;
        m_lineGoalBestHops = int.MaxValue;
        m_usedSwitchLineId = -1;
        m_usedSwitchCount = 0;
        m_timedRemoteDoorTag = 0;
        m_timedRemoteDoorUntilTick = 0;
        m_timedRemoteDoorFromSecId = -1;
        m_timedRemoteDoorEnteredDoor = false;
        m_timedRemoteDoorIsClosing = false;
        m_pendingRemoteDoorSwitchLine = null;
        m_pendingRemoteDoorSwitchTick = -100;
        m_remoteDoorSwitchTryCount.Clear();
        m_doorWaitLineId = -1;
        m_doorWaitStartTick = 0;
        m_activePickupId = -1;
        m_goalProgressTick = 0;
        m_goalBestDistSq = double.MaxValue;
        m_progressAnchorTick = -1;
        m_lastObservedKills = 0;
        m_lastObservedKeys = 0;
        m_lastMeaningfulProgressTick = -1;
        StuckSeconds = 0.0;
        m_currentMode = "navigating";
        m_currentGoalType = "none";
        m_currentGoalPos = Vec2D.Zero;
        m_rushingTimedKey = false;
        m_lastTelemetryTick = -100;
        m_lastPollTick = -100;
        m_exitTelemetryWritten = false;
        m_lastStoreEvalTick = -100;
        m_pendingStoreIdx = -1;
        m_pendingStoreTick = -100;
        m_lastBladeTick = -1000;
        m_lastShoulderTick = -1000;
        m_lastShoulderProbeTick = -1000;
        m_shoulderFiresSinceModeCycle = 0;
        m_lastDashTick = -1000;
        m_lastHookTick = -1000;
        m_lastAltFireTick = -1000;
        m_lastWeaponModeToggleTick = -1000;
        m_pendingModeRecoveryUntilTick = -1000;
        m_lastUser2ToggleTick = -1000;
        m_altFireHoldTicks = 0;
        m_altFireUsesOnWeapon = 0;
        m_trackedWeaponName = string.Empty;
        m_weaponContinuousUseTicks = 0;
        m_pendingAltOriginWeapon = null;
        m_pendingAltOriginSlot = -1;
        m_pendingAltOriginTick = -100;
        m_user1PulseTicks = 0;
        m_user2PulseTicks = 0;
        m_user3PulseTicks = 0;
        m_ammoToggledWeapons.Clear();
        m_weaponFireProfiles.Clear();
        m_currentAimSolution = default;
        m_occludedCombatTicks = 0;
        m_occludedCombatTargetId = -1;
        m_lastExitGoalLineId = -1;
        m_bestExitGoalDistSq = double.MaxValue;
        m_bestExitRemainingWps = int.MaxValue;
        ClearAssistNavCommitment();
        ClearAssistDirective();
    }

    public void NotifyWorldState(WorldBase world)
    {
        if (world.WorldState == WorldState.Exit)
        {
            m_currentMode = "exited";
            StuckSeconds = 0.0;
            if (AssistDirectory != null && !m_exitTelemetryWritten && !world.Player.IsDisposed)
            {
                m_exitTelemetryWritten = true;
                SaveSessionStateToAssistDir();
                WriteAssistTelemetry(world, world.Player);
            }
        }
    }

    public void FillTickCommand(WorldBase world, Player player, TickCommand cmd)
    {
        TicksExecuted++;
        cmd.Clear();

        if (player.IsDisposed || world.WorldState != WorldState.Normal)
            return;

        // Handle player death (optional respawn on Use pulse)
        if (player.IsDead())
        {
            if (m_deadTicks == 0)
                m_deathCount++;
            m_deadTicks++;
            m_currentMode = "dead";
            ClearAssistDirective();
            if (AutoRespawn && m_deadTicks > 35 && (m_deadTicks % 10) == 0)
                cmd.Add(TickCommands.Use);
            MaybeUpdateAssistBridge(world, player, forceTelemetry: false);
            return;
        }
        m_deadTicks = 0;

        // Wait cleanly during scripted intros/cutscenes (PROP_TOTALLYFROZEN / PROP_FROZEN)
        if (player.IsFrozen() || (player.ScriptCheatsMask & (64 | 2048)) != 0)
            return;

        // Restore persisted bot upgrade session (e.g. when resuming a saved checkpoint) before scanning MENUDEF
        if (!m_sessionLoaded && !string.IsNullOrWhiteSpace(AssistDirectory))
        {
            m_sessionLoaded = true;
            TryLoadSessionStateFromAssistDir();
            m_sessionDirty = true;
        }

        // Discover any MENUDEF BuyMenu store items & KEYCONF/MENUDEF mod ability controls once per map
        if (!m_modMetadataScanned)
            DiscoverModMetadata(world);

        if (m_sessionDirty && !string.IsNullOrWhiteSpace(AssistDirectory))
            SaveSessionStateToAssistDir();

        // Poll external Gemini Assist directives if bridge is enabled (every 4 ticks = ~9 Hz)
        if (AssistDirectory != null && world.Gametick - m_lastPollTick >= 4)
        {
            m_lastPollTick = world.Gametick;
            PollAssistCommand(world, player);
        }

        // Always move at full run speed during active playtesting
        if (!world.Config.Game.AlwaysRun)
            cmd.Add(TickCommands.Speed);

        // Mark player's current subsector as explored
        MarkCurrentSubsectorExplored(world, player);

        // 1. Scan threats (enemies in LOS) and incoming enemy projectiles
        //    Do not abort an active GapJump/GapSprint (or final runway alignment within 80u), or an imminent
        //    key-switch/exit press right beside the bot (<= 128u on same floor), for distant (>140-160u) snipers!
        bool committingGapLaunch = m_liftState == LiftRideState.None && m_pathIndex < m_path.Count &&
            (m_path[m_pathIndex].Kind is WaypointKind.GapJump or WaypointKind.GapSprint ||
             (m_pathIndex + 1 < m_path.Count &&
              m_path[m_pathIndex + 1].Kind is WaypointKind.GapJump or WaypointKind.GapSprint &&
              player.Position.XY.DistanceSquared(m_path[m_pathIndex].Position) <= 80.0 * 80.0));
        bool committingPrioritySwitch = m_liftState == LiftRideState.None && m_pathIndex < m_path.Count &&
            m_currentGoalType is "key_switch" or "exit" &&
            (m_path[m_pathIndex].IsExitOrSwitch ||
             (m_currentGoalType == "exit" && m_path[m_pathIndex].TriggerLine != null)) &&
            Math.Abs(player.Position.Z - m_path[m_pathIndex].TargetFloorZ) <= MaxStepUpHeight &&
            player.Position.XY.DistanceSquared(m_path[m_pathIndex].Position) <= 160.0 * 160.0;
        double combatMaxRange = (committingGapLaunch || committingPrioritySwitch || m_rushingTimedKey)
            ? (m_rushingTimedKey ? 96.0 : (committingPrioritySwitch ? 140.0 : 160.0))
            : 1800.0;
        Entity? combatTarget = FindBestVisibleEnemy(world, player, maxRangeOverride: combatMaxRange, out AimSolution combatAim);
        if (combatTarget != null)
        {
            if (m_combatStuckTick == 0 ||
                player.Position.XY.DistanceSquared(m_combatStuckOrigin) > 36.0 * 36.0 ||
                world.LevelStats.KillCount != m_lastObservedKills)
            {
                m_combatStuckOrigin = player.Position.XY;
                m_combatStuckTick = world.Gametick;
            }
            else if (world.Gametick - m_combatStuckTick > 140)
            {
                // Pinned in one spot in combat for >4s with zero kills (e.g. wide projectiles clipping a 32u pillar gap
                // while cycling targets): skip this obstructed target briefly so the bot repositions into the open!
                m_skipCombatUntilTick[combatTarget.Id] = (world.Gametick + 35 * 15, player.Position);
                m_skipEntityUntilTick[combatTarget.Id] = world.Gametick + 35 * 15;
                m_combatFutility.Remove(combatTarget.Id);
                m_combatTargetTrackId = -1;
                m_combatStuckTick = world.Gametick - 90;
                combatTarget = FindBestVisibleEnemy(world, player, maxRangeOverride: combatMaxRange, out combatAim);
            }
        }
        else if (m_combatStuckTick != 0 &&
                 (player.Position.XY.DistanceSquared(m_combatStuckOrigin) > 48.0 * 48.0 ||
                  world.Gametick - m_combatStuckTick > 210))
        {
            m_combatStuckTick = 0;
        }

        if (combatTarget != null)
        {
            if (combatTarget.Id == m_combatTargetTrackId && combatTarget.Health < m_combatTargetTrackHealth)
                m_lastCombatDamageTick = world.Gametick;

            if (combatTarget.Id != m_combatTargetTrackId || combatTarget.Health < m_combatTargetTrackHealth)
            {
                m_combatTargetTrackId = combatTarget.Id;
                m_combatTargetTrackHealth = combatTarget.Health;
                m_combatTargetTrackTick = world.Gametick;
            }
            else if (world.Gametick - m_combatTargetTrackTick > 120)
            {
                // Target took zero damage for 3.5s despite LOS (e.g. behind a windowsill/cliff lip/railing):
                // ignore it long enough that the bot doesn't cycle endlessly among several unreachable pit enemies!
                m_skipCombatUntilTick[combatTarget.Id] = (world.Gametick + 35 * 20, player.Position);
                m_skipEntityUntilTick[combatTarget.Id] = world.Gametick + 35 * 20;
                m_combatFutility.Remove(combatTarget.Id);
                m_combatTargetTrackId = -1;
                combatTarget = FindBestVisibleEnemy(world, player, maxRangeOverride: combatMaxRange, out combatAim);
            }
        }
        else
        {
            m_combatTargetTrackId = -1;
        }

        // Accumulate per-entity occluded / zero-damage combat futility across brief LOS flickers
        // (e.g. strafing behind a pillar barrier like MAP11 s110/s111 breaks LOS for a few ticks and would
        // otherwise reset contiguous timers forever, trapping the bot in combat <-> navigating oscillation).
        if (combatTarget != null && !IsMeleeWeapon(player.Weapon) &&
            m_liftState == LiftRideState.None && player.Sector.ActiveFloorMove == null)
        {
            bool hasPrevFut = m_combatFutility.TryGetValue(combatTarget.Id, out var fut);
            if (!hasPrevFut || world.Gametick - fut.LastSeenTick > 35 * 6)
            {
                fut = (0, world.Gametick, combatTarget.Health);
            }
            else if (combatTarget.Health < fut.LastHealth)
            {
                m_lastCombatDamageTick = world.Gametick;
                fut = (0, world.Gametick, combatTarget.Health);
            }
            else
            {
                int futAdd = !combatAim.HasClearShot ? 2 : 1;
                fut = (fut.FutileTicks + futAdd, world.Gametick, fut.LastHealth);
            }

            if (fut.FutileTicks >= 110)
            {
                m_skipCombatUntilTick[combatTarget.Id] = (world.Gametick + 35 * 18, player.Position);
                m_skipEntityUntilTick[combatTarget.Id] = world.Gametick + 35 * 18;
                m_combatFutility.Remove(combatTarget.Id);
                m_occludedCombatTicks = 0;
                m_occludedCombatTargetId = -1;
                m_combatTargetTrackId = -1;
                combatTarget = FindBestVisibleEnemy(world, player, maxRangeOverride: combatMaxRange, out combatAim);
            }
            else
            {
                m_combatFutility[combatTarget.Id] = fut;
            }
        }

        // If a ranged target stays occluded at muzzle height despite peeking (zero clear shots for ~1.6s),
        // skip it briefly without wasting bullets/cells into cover so the bot moves on or engages another foe.
        if (combatTarget != null && !IsMeleeWeapon(player.Weapon) && !combatAim.HasClearShot &&
            m_liftState == LiftRideState.None && player.Sector.ActiveFloorMove == null)
        {
            if (combatTarget.Id != m_occludedCombatTargetId)
            {
                m_occludedCombatTargetId = combatTarget.Id;
                m_occludedCombatTicks = 1;
            }
            else if (++m_occludedCombatTicks >= 55)
            {
                m_skipCombatUntilTick[combatTarget.Id] = (world.Gametick + 35 * 18, player.Position);
                m_skipEntityUntilTick[combatTarget.Id] = world.Gametick + 35 * 18;
                m_combatFutility.Remove(combatTarget.Id);
                m_occludedCombatTicks = 0;
                m_occludedCombatTargetId = -1;
                combatTarget = FindBestVisibleEnemy(world, player, maxRangeOverride: combatMaxRange, out combatAim);
            }
        }
        else
        {
            m_occludedCombatTicks = 0;
            m_occludedCombatTargetId = combatTarget?.Id ?? -1;
        }

        m_currentAimSolution = combatTarget != null ? combatAim : default;

        if (combatTarget != null)
        {
            m_lastTargetId = combatTarget.Id;
            m_combatHoldTicks = 12;
        }
        else if (m_combatHoldTicks > 0)
        {
            m_combatHoldTicks--;
        }

        // Pause Gemini route & stuck-zone avoidance timers during combat or door waits so fighting/opening doors
        // along an alternative route never expires the reroute or pulls the bot back to a stuck spot!
        if (combatTarget != null || m_combatHoldTicks > 0)
            ExtendAssistTimersOneTick(world.Gametick);
        else
            UpdateAssistNavGoalArrival(world, player, cmd);

        // Never time out an active key-switch / bar line goal while fighting enemies or riding a long elevator!
        if (m_trackedLineGoalId != -1 &&
            (combatTarget != null || m_liftState != LiftRideState.None || player.Sector.ActiveFloorMove != null))
        {
            m_lineGoalProgressTick++;
        }

        Vec2D dodgeVec = ComputeProjectileDodge(world, player);
        bool hasDodge = dodgeVec.X != 0 || dodgeVec.Y != 0;

        // Track continuous weapon usage so the bot smoothly rotates across its full upgraded arsenal over time
        if (player.Weapon != null)
        {
            string curWpnName = player.Weapon.Definition.Name;
            if (!curWpnName.Equals(m_trackedWeaponName, StringComparison.OrdinalIgnoreCase))
            {
                m_trackedWeaponName = curWpnName;
                m_weaponContinuousUseTicks = 0;
                m_altFireUsesOnWeapon = 0;
            }
            else if (combatTarget != null)
            {
                m_weaponContinuousUseTicks++;
            }
        }

        // 2. Opportunistic & emergency weapon selection:
        //    - If the current weapon's active Fire or AltFire mode is blocked by an "Insufficient Ammo" check
        //      (e.g. CryoBow in 25-cell Cluster mode with 10..24 cells, Rocket Launcher in 25-rocket Mini Nuke
        //      mode with 12 rockets, Plasma Stunbomb with < 10 cells, Chaingun Shield with < 20 clips),
        //      toggle weapon mode first so the weapon is immediately ready to fire!
        //    - If the current weapon cannot actually fire (e.g. CryoBow with 1..9 cells), switch immediately without
        //      pulling the trigger (preventing CryoBow's SwitchWeapon -> PerkFist infinite loop!).
        WeaponStateEval curPrimaryEval = player.Weapon != null
            ? EvaluateWeaponFireState(world, player, player.Weapon, altFire: false)
            : default;
        bool busyAltFireAnim = m_altFireHoldTicks > 0 ||
                               (player.Weapon != null && player.Weapon.IsAltFire && !(player.Weapon.ReadyToFire && player.Weapon.ReadyToAltFire));
        if (player.Weapon != null && player.PendingWeapon == null && !busyAltFireAnim &&
            m_weaponModeCmd != null && m_pendingStoreIdx < 0 &&
            (player.ScriptCheatsMask & (1024 | 2048)) == 0 &&
            world.Gametick - m_lastWeaponModeToggleTick >= 35)
        {
            bool primaryNeedsModeRecovery = !curPrimaryEval.CanFire && curPrimaryEval.FailedDueToAmmoPrint;
            bool altNeedsModeRecovery = false;
            if (!primaryNeedsModeRecovery && player.WeaponSlot != 2 && !IsMeleeWeapon(player.Weapon) &&
                player.Weapon.HasAltFire && player.CheckAltAmmo())
            {
                var preAltEval = EvaluateWeaponFireState(world, player, player.Weapon, altFire: true);
                altNeedsModeRecovery = !preAltEval.CanFire && preAltEval.FailedDueToAmmoPrint;
            }

            if (primaryNeedsModeRecovery || altNeedsModeRecovery)
            {
                ExecuteModCommandInWorld(world, player, m_weaponModeCmd);
                m_lastWeaponModeToggleTick = world.Gametick;
                if (primaryNeedsModeRecovery)
                    m_pendingModeRecoveryUntilTick = world.Gametick + 3;
                m_weaponModeChangesCount++;
                m_abilitiesUsedCount++;
                curPrimaryEval = EvaluateWeaponFireState(world, player, player.Weapon, altFire: false);
            }
        }

        bool awaitingModeRecovery = world.Gametick <= m_pendingModeRecoveryUntilTick;
        bool currentWeaponUsable = player.Weapon != null && HasUsableWeaponAmmo(world, player, player.Weapon, curPrimaryEval);
        bool urgentWeaponSwitch = (!currentWeaponUsable && !awaitingModeRecovery) ||
                                  (IsMeleeWeapon(player.Weapon) && CountRangedAmmoShots(world, player) > 0 &&
                                   (combatTarget == null || player.Position.XY.Distance(combatTarget.Position.XY) > 160.0));
        if (player.PendingWeapon == null &&
            (player.ScriptCheatsMask & (1024 | 2048)) == 0 &&
            !awaitingModeRecovery &&
            (urgentWeaponSwitch ||
             (!m_rushingTimedKey &&
              !busyAltFireAnim &&
              world.Gametick - m_lastWeaponSwitchTick >= 35)))
        {
            TrySelectBestWeapon(world, player, combatTarget, cmd, world.Gametick, urgentWeaponSwitch);
        }

        // 2a. General-purpose mod BuyMenu autonomous purchasing (spends accrued XP / Power Nodes / Loot Keys
        //     on emergency ammo/health when critical and high-ROI permanent weapon/ability upgrades over time)
        if (m_storeItems.Count > 0)
            UpdateModStorePurchasing(world, player, combatTarget);

        // 2b. Execute active Gemini Assist directive natively at 35 Hz (unless combat interrupts)
        if (m_assistTicksRemaining > 0 && (combatTarget == null || !m_assistAllowCombatInterrupt))
        {
            ExecuteAssistDirective(world, player, cmd, hasDodge ? dodgeVec : Vec2D.Zero);
            m_currentMode = "assist_override";
            ResetMacroProgress(world, player);
            MaybeUpdateAssistBridge(world, player, forceTelemetry: m_assistTicksRemaining == 0);
            return;
        }

        // Track the floor elevation we entered the current sector from so opportunistic lift riding
        // knows whether we boarded a lift from BELOW (ride up) vs stepped onto a sinking lift from ABOVE (don't loop!)
        int prevSecBeforeTick = m_prevTickSectorId;
        double prevFloorBeforeTick = m_prevTickSectorFloorZ;
        int tickCurSecId = player.Sector.Id;
        if (tickCurSecId != m_prevTickSectorId)
        {
            m_sectorEntryFromZ = m_prevTickSectorId >= 0 ? m_prevTickSectorFloorZ : player.Sector.Floor.Z;
            m_prevTickSectorId = tickCurSecId;
        }
        m_prevTickSectorFloorZ = player.Sector.Floor.Z;

        // Confirm remote ceiling-door switch activation (e.g. MAP09 L455 -> s101, L358..L360 -> s130/s100/s129)
        // on the actual tick its target sector begins opening, and clear the rush once we cross cleanly onto the far side!
        if (m_pendingRemoteDoorSwitchLine != null)
        {
            var rLine = m_pendingRemoteDoorSwitchLine;
            double reqH = Math.Max(MinPassClearance, player.Height);
            if (world.Gametick - m_pendingRemoteDoorSwitchTick <= 6)
            {
                if (HasActiveSectorMoveOnTarget(world, rLine) || !HasUnopenedLockTarget(world, rLine, reqH))
                {
                    m_pendingRemoteDoorSwitchLine = null;
                    bool isClosingDoor = rLine.Flags.Repeat || rLine.Special.LineSpecialType is
                        ZDoomLineSpecialType.DoorOpenClose or
                        ZDoomLineSpecialType.DoorGeneric or
                        ZDoomLineSpecialType.DoorLockedRaise;
                    // Engage a remote-door follow-through rush:
                    //  - Closing/repeatable remote wall-doors (e.g. MAP09 L455 -> s101, L358..L360 -> s130/s100/s129):
                    //    10s high-priority rush (allows re-entering already-visited hub rooms like s98!).
                    //  - Permanent remote wall-doors (e.g. MAP09 L157 -> s33, L143 -> s3):
                    //    brief 3s follow-through into unexplored space behind the freshly opened wall so the bot
                    //    steps through instead of immediately wandering away while the ceiling is still rising!
                    m_timedRemoteDoorTag = rLine.SectorTag;
                    m_timedRemoteDoorUntilTick = world.Gametick + (isClosingDoor ? 35 * 10 : 35 * 3);
                    m_timedRemoteDoorFromSecId = -1;
                    m_timedRemoteDoorEnteredDoor = false;
                    m_timedRemoteDoorIsClosing = isClosingDoor;
                    if (rLine.Flags.Repeat)
                        m_remoteDoorSwitchTryCount[rLine.Id] = m_remoteDoorSwitchTryCount.GetValueOrDefault(rLine.Id) + 1;
                    m_usedSwitchLineId = -1;
                    m_usedSwitchCount = 0;
                    m_lastMeaningfulProgressTick = world.Gametick;
                    m_replanCooldown = 0;
                }
            }
            else
            {
                m_pendingRemoteDoorSwitchLine = null;
            }
        }
        if (m_timedRemoteDoorTag != 0)
        {
            if (world.Gametick >= m_timedRemoteDoorUntilTick)
            {
                m_timedRemoteDoorTag = 0;
                m_timedRemoteDoorFromSecId = -1;
                m_timedRemoteDoorEnteredDoor = false;
                m_timedRemoteDoorIsClosing = false;
            }
            else if (player.Sector.Tag == m_timedRemoteDoorTag)
            {
                if (!m_timedRemoteDoorEnteredDoor)
                {
                    m_timedRemoteDoorEnteredDoor = true;
                    m_timedRemoteDoorFromSecId = prevSecBeforeTick;
                }
            }
            else if (m_timedRemoteDoorEnteredDoor)
            {
                // Keep rushing if we merely fell back down into the approach pit; once we step clear onto a
                // different non-approach sector at door elevation, we crossed the switch-opened wall!
                bool fellBackToApproach = player.Sector.Id == m_timedRemoteDoorFromSecId ||
                                          player.Position.Z < prevFloorBeforeTick - MaxStepUpHeight;
                if (!fellBackToApproach)
                {
                    m_timedRemoteDoorTag = 0;
                    m_timedRemoteDoorFromSecId = -1;
                    m_timedRemoteDoorEnteredDoor = false;
                    m_timedRemoteDoorIsClosing = false;
                    m_lastMeaningfulProgressTick = world.Gametick;
                    m_replanCooldown = 0;
                }
            }
        }

        // 2c. Opportunistic lift-ride detection:
        //     - If we just pressed a lift switch on a previous tick and its lift sector began dropping, wait & board it!
        //     - If we are currently standing on a lowered/ascending elevator boarded from below, stay on it!
        if (m_liftState == LiftRideState.None)
        {
            if (m_pendingUsedLiftLine != null && world.Gametick - m_pendingUsedLiftTick <= 6)
            {
                if (TryEngageLiftFromActivatedLine(world, player, m_pendingUsedLiftLine))
                    m_pendingUsedLiftLine = null;
            }
            else
            {
                m_pendingUsedLiftLine = null;
            }
        }
        if (m_liftState == LiftRideState.None)
            TryEngageOpportunisticActiveLiftRide(world, player);

        // 3. Replan sector-graph path periodically when exploring or if path finished
        //    (never interrupt mid-air, an active elevator ride, or an active ledge/gap jump unless timed out)
        if (m_replanCooldown > 0)
            m_replanCooldown--;

        bool activeJumpWp = m_pathIndex < m_path.Count && m_path[m_pathIndex].IsJumpOrGap;
        if (combatTarget != null || !activeJumpWp || m_liftState != LiftRideState.None)
        {
            m_jumpCommitTicks = 0;
        }
        else
        {
            m_jumpCommitTicks++;
            var jwp = m_path[m_pathIndex];
            bool fellInPit = jwp.Kind != WaypointKind.LedgeJump &&
                             player.OnGround &&
                             player.Position.Z < jwp.TargetFloorZ - 28.0 &&
                             m_jumpCommitTicks > 6;
            int maxJumpTicks = jwp.TargetFloorZ < player.Position.Z - MaxStepUpHeight ? 95 : 75;
            if (fellInPit || m_jumpCommitTicks > maxJumpTicks)
            {
                activeJumpWp = false;
                m_jumpCommitTicks = 0;
                m_replanCooldown = 0;
            }
        }

        bool activeSwitchDone = m_pathIndex < m_path.Count &&
                                m_path[m_pathIndex].TriggerLine is Line activeSwLine &&
                                ((activeSwLine.Activated && !activeSwLine.Flags.Repeat) ||
                                 (m_currentGoalType == "key_switch" && HasActiveSectorMoveOnTarget(world, activeSwLine)));
        if (activeSwitchDone)
            m_replanCooldown = 0;

        bool allowAirborneReplan = !activeJumpWp &&
                                   (activeSwitchDone || StuckSeconds >= 1.5) &&
                                   !(m_pathIndex < m_path.Count && m_path[m_pathIndex].TargetFloorZ < player.Position.Z - MaxStepUpHeight);
        bool allowCombatTimedKeyReplan = m_rushingTimedKey &&
            (m_pathIndex >= m_path.Count || m_currentGoalType is "key_lowering" or "key" or "timed_door");
        if (m_liftState == LiftRideState.None && (combatTarget == null || allowCombatTimedKeyReplan) &&
            (player.OnGround || allowAirborneReplan) && !activeJumpWp &&
            (m_path.Count == 0 || m_pathIndex >= m_path.Count || m_replanCooldown <= 0))
        {
            BuildNavigationPath(world, player);
            m_replanCooldown = 14;
            m_jumpCommitTicks = 0;
        }

        // 4. Advance waypoint index if close to current non-switch waypoint
        while (m_liftState == LiftRideState.None && m_pathIndex < m_path.Count)
        {
            var wp = m_path[m_pathIndex];
            if (wp.Kind == WaypointKind.LiftRide)
            {
                if ((uint)wp.LiftPlanIndex < (uint)m_bfsLiftPlans.Count)
                {
                    StartLiftRideFromPlan(world, player, m_bfsLiftPlans[wp.LiftPlanIndex]);
                    m_pathIndex++;
                }
                else
                {
                    m_pathIndex++;
                }
                break;
            }

            if (m_pathIndex + 1 < m_path.Count &&
                m_path[m_pathIndex + 1].Kind == WaypointKind.TeleportCross &&
                player.Position.XY.DistanceSquared(m_path[m_pathIndex + 1].LaunchEdge) < 120.0 * 120.0 &&
                Math.Abs(player.Position.Z - m_path[m_pathIndex + 1].TargetFloorZ) <= 32.0)
            {
                m_pathIndex += 2;
                continue;
            }

            if (wp.Kind == WaypointKind.TeleportCross)
            {
                if (player.Position.XY.DistanceSquared(wp.LaunchEdge) < 120.0 * 120.0 &&
                    Math.Abs(player.Position.Z - wp.TargetFloorZ) <= 32.0)
                {
                    m_pathIndex++;
                    continue;
                }
                break;
            }

            double distSq = player.Position.XY.DistanceSquared(wp.Position);
            if (wp.IsJumpOrGap)
            {
                var landSs = world.ToSubsector(wp.Position.X, wp.Position.Y);
                var landBox = landSs.BoundingBox;
                bool isCompactPlatform = (landBox.Max.X - landBox.Min.X) <= 84.0 && (landBox.Max.Y - landBox.Min.Y) <= 84.0;
                double landRad = isCompactPlatform ? (player.Sector.Id == landSs.Sector.Id ? 36.0 : 26.0) : 40.0;
                bool stillHighAirborne = wp.Kind != WaypointKind.LedgeJump && !player.OnGround &&
                                         player.Position.Z > wp.TargetFloorZ + (isCompactPlatform ? 10.0 : 40.0);
                bool landedOnTargetSector = player.OnGround && player.Sector.Id == landSs.Sector.Id &&
                                            Math.Abs(player.Position.Z - wp.TargetFloorZ) <= MaxStepUpHeight;
                if (!stillHighAirborne && (distSq < landRad * landRad || landedOnTargetSector) &&
                    player.Position.Z >= wp.TargetFloorZ - 12.0)
                {
                    m_pathIndex++;
                    m_jumpCommitTicks = 0;
                    continue;
                }
                // If a GapJump arc cleanly carried the player past one or more intermediate stepping stones directly
                // onto ANY later jump landing platform along m_path (e.g. vaulting over s89 & s88 straight onto
                // exit ledge s85!), advance immediately past that platform instead of backtracking into the pit!
                if (player.OnGround)
                {
                    int landedLaterIdx = -1;
                    for (int k = m_path.Count - 1; k > m_pathIndex; k--)
                    {
                        var laterWp = m_path[k];
                        if (!laterWp.IsJumpOrGap)
                            continue;
                        if (Math.Abs(player.Position.Z - laterWp.TargetFloorZ) > MaxStepUpHeight)
                            continue;
                        double laterDistSq = player.Position.XY.DistanceSquared(laterWp.Position);
                        var laterSec = world.ToSubsector(laterWp.Position.X, laterWp.Position.Y).Sector;
                        bool sameSolidSec = laterSec.Floor.Z >= laterWp.TargetFloorZ - MaxStepUpHeight &&
                                            player.Sector.Id == laterSec.Id &&
                                            laterDistSq < 96.0 * 96.0;
                        if (sameSolidSec || laterDistSq < 36.0 * 36.0)
                        {
                            landedLaterIdx = k;
                            break;
                        }
                    }
                    if (landedLaterIdx > m_pathIndex)
                    {
                        m_pathIndex = landedLaterIdx + 1;
                        m_jumpCommitTicks = 0;
                        continue;
                    }
                }
                break;
            }

            bool nextIsGap = m_pathIndex + 1 < m_path.Count &&
                             m_path[m_pathIndex + 1].Kind is WaypointKind.GapSprint or WaypointKind.GapJump;
            bool nextIsDescendingGap = nextIsGap && m_path[m_pathIndex + 1].TargetFloorZ < wp.TargetFloorZ - MaxStepUpHeight;
            bool onSinkingSector = player.Sector.ActiveFloorMove is { MoveDirection: MoveDirection.Down };
            bool isFinalWp = m_pathIndex == m_path.Count - 1;
            bool nextIsWideRunwayGap = nextIsGap && !nextIsDescendingGap &&
                wp.Position.DistanceSquared(m_path[m_pathIndex + 1].LaunchEdge) >= 72.0 * 72.0;
            double arriveRad = nextIsGap ? ((nextIsDescendingGap || nextIsWideRunwayGap) ? 20.0 : 12.0) : (isFinalWp ? 18.0 : 34.0);
            bool waitingToLandDrop = wp.TargetFloorZ < player.Position.Z - MaxStepUpHeight &&
                                     !(player.OnGround && player.Position.Z < wp.TargetFloorZ + 32.0);
            // If we are already lined up inside the launch corridor of an upcoming short flat gap (<= 56u, e.g.
            // right inside an opened key door or landing on a chained stepping stone) with clear floor ahead and
            // no closed door blocking the runway, launch immediately instead of walking backwards to runwayPt!
            bool alignedOnShortGapRunway = false;
            if (nextIsGap && !nextIsDescendingGap && !waitingToLandDrop &&
                wp.Kind == WaypointKind.Walk &&
                (wp.TriggerLine == null || !IsLineClosedDoor(wp.TriggerLine, player)) &&
                player.OnGround &&
                (onSinkingSector || Math.Abs(player.Position.Z - wp.TargetFloorZ) <= MaxStepUpHeight))
            {
                var gapWp = m_path[m_pathIndex + 1];
                double gapSpan = gapWp.Position.Distance(gapWp.LaunchEdge);
                Vec2D runwayVec = gapWp.LaunchEdge - wp.Position;
                double runwayLen = runwayVec.Length();
                if (gapSpan <= 84.0 && runwayLen > 12.0)
                {
                    Vec2D launchDir = new(runwayVec.X / runwayLen, runwayVec.Y / runwayLen);
                    Vec2D toEdge = gapWp.LaunchEdge - player.Position.XY;
                    double distAhead = toEdge.X * launchDir.X + toEdge.Y * launchDir.Y;
                    double lateral = Math.Abs(toEdge.X * launchDir.Y - toEdge.Y * launchDir.X);
                    double fwdSpeed = player.Velocity.X * launchDir.X + player.Velocity.Y * launchDir.Y;
                    double latSpeed = Math.Abs(player.Velocity.X * launchDir.Y - player.Velocity.Y * launchDir.X);
                    double minRunway = onSinkingSector ? -8.0 : (fwdSpeed >= 4.0 ? 12.0 : 18.0);
                    double maxLat = onSinkingSector ? 24.0 : 16.0;
                    double maxLatSpd = onSinkingSector ? 6.0 : 3.5;
                    if (distAhead >= minRunway && distAhead <= runwayLen + 24.0 && lateral <= maxLat && latSpeed <= maxLatSpd &&
                        !IsRayCrossingClosedDoor(world, player, player.Position.XY, gapWp.LaunchEdge) &&
                        IsSegmentClearOfBarriers(world, player, player.Position.XY, gapWp.LaunchEdge, player.Position.Z, player.Radius - 1.0, null, avoidDropOff: false))
                    {
                        alignedOnShortGapRunway = true;
                    }
                }
            }
            // If we already rounded an obstacle (e.g. freestanding switch pillar MAP15 s101/L634) onto the clear
            // approach side of a final ExitOrSwitch waypoint with only plain Walk waypoints in between, jump straight
            // to the switch waypoint instead of backtracking behind the pillar!
            if (!waitingToLandDrop && !isFinalWp && !nextIsGap &&
                wp.Kind == WaypointKind.Walk && wp.TriggerLine == null && player.OnGround)
            {
                var finalWp = m_path[m_path.Count - 1];
                if (finalWp.Kind == WaypointKind.ExitOrSwitch && finalWp.TriggerLine != null &&
                    Math.Abs(player.Position.Z - finalWp.TargetFloorZ) <= MaxStepUpHeight &&
                    player.Position.XY.DistanceSquared(finalWp.Position) < 160.0 * 160.0)
                {
                    bool allPlainWalkBetween = true;
                    for (int k = m_pathIndex; k < m_path.Count - 1; k++)
                    {
                        if (m_path[k].Kind != WaypointKind.Walk || m_path[k].TriggerLine != null)
                        {
                            allPlainWalkBetween = false;
                            break;
                        }
                    }
                    if (allPlainWalkBetween &&
                        IsSegmentClearOfBarriers(world, player, player.Position.XY, finalWp.Position, player.Position.Z, DirectClearRadius, finalWp.TriggerLine, avoidDropOff: true))
                    {
                        m_pathIndex = m_path.Count - 1;
                        break;
                    }
                }
            }
            // If we landed from a drop/sprint already PAST an intermediate plain Walk waypoint toward the next
            // same-elevation waypoint (e.g. landing on MAP06 s102 200u past the cliff-base waypoint right beside s135!),
            // advance immediately instead of running backwards to touch the cliff base!
            bool overshotPlainWalkWp = false;
            if (!waitingToLandDrop && !isFinalWp && !nextIsGap &&
                wp.Kind == WaypointKind.Walk && wp.TriggerLine == null && player.OnGround &&
                Math.Abs(player.Position.Z - wp.TargetFloorZ) <= MaxStepUpHeight)
            {
                var nextWp = m_path[m_pathIndex + 1];
                if (nextWp.Kind == WaypointKind.Walk &&
                    Math.Abs(player.Position.Z - nextWp.TargetFloorZ) <= MaxStepUpHeight &&
                    player.Position.XY.DistanceSquared(nextWp.Position) < wp.Position.DistanceSquared(nextWp.Position) &&
                    IsSegmentClearOfBarriers(world, player, player.Position.XY, nextWp.Position, player.Position.Z, DirectClearRadius, nextWp.TriggerLine, avoidDropOff: true))
                {
                    overshotPlainWalkWp = true;
                }
            }
            if (!wp.IsExitOrSwitch && wp.Kind != WaypointKind.ShootSwitch && !waitingToLandDrop &&
                (distSq < arriveRad * arriveRad || overshotPlainWalkWp || alignedOnShortGapRunway))
            {
                // If this waypoint guards a closed door, only advance once the door has clearance
                if (wp.TriggerLine != null && IsLineClosedDoor(wp.TriggerLine, player))
                    break;
                m_pathIndex++;
            }
            else
            {
                break;
            }
        }

        // 5. Determine desired aim direction, movement vector, attack, and Use
        bool waitingForDoor = false;
        bool inJumpManeuver = false;
        bool protectLedgeDrop = true;
        Vec2D moveGoalDir = Vec2D.Zero;
        double desiredYaw = player.AngleRadians;
        double desiredPitch = 0.0;

        if (combatTarget != null)
        {
            bool holdingMelee = IsMeleeWeapon(player.Weapon);
            Vec2D toEnemy = combatTarget.Position.XY - player.Position.XY;
            double dist = Math.Max(1.0, toEnemy.Length());

            // For ranged weapons, aim from the weapon's true muzzle height (HitscanAttackPos / ProjectileAttackPos)
            // toward the best exposed 3D point on the enemy's hitbox so partially occluded enemies (behind ledges,
            // pillars, doorways, or low ceilings) are struck cleanly without burning ammo into cover.
            Vec3D aimOrigin = holdingMelee
                ? new Vec3D(player.Position.X, player.Position.Y, player.Position.Z + player.ViewHeight)
                : combatAim.MuzzleOrigin;
            Vec3D aimPoint = holdingMelee
                ? new Vec3D(combatTarget.Position.X, combatTarget.Position.Y, combatTarget.Position.Z + combatTarget.Height * 0.55)
                : combatAim.AimPoint;

            Vec2D toAim = aimPoint.XY - aimOrigin.XY;
            double aimDist = Math.Max(1.0, toAim.Length());
            desiredYaw = Math.Atan2(toAim.Y, toAim.X);
            desiredPitch = Math.Clamp(Math.Atan2(aimPoint.Z - aimOrigin.Z, aimDist), -1.05, 1.05);

            // Smooth mouse turn toward exposed target point
            double yawDiff = NormalizeAngle(desiredYaw - player.AngleRadians);
            double pitchDiff = desiredPitch - player.PitchRadians;
            cmd.MouseAngle = Math.Clamp(yawDiff, -MaxYawStep, MaxYawStep);
            cmd.MousePitch = Math.Clamp(pitchDiff, -MaxPitchStep, MaxPitchStep);

            double meleeReach = holdingMelee
                ? Math.Max(92.0, player.Radius + combatTarget.Radius + Math.Max(48.0, player.Weapon!.Definition.Properties.MeleeRange))
                : 0.0;

            // Tighten aim tolerances when shooting an exposed head/limb/flank around cover so the bot
            // finishes aligning onto the narrow opening before pulling the trigger.
            double yawTol = !holdingMelee && combatAim.IsPartialOcclusion ? 0.08 : AimFireToleranceYaw;
            double pitchTol = !holdingMelee && combatAim.IsPartialOcclusion ? 0.09 : AimFireTolerancePitch;

            // Fire when aligned:
            // - Melee weapons (including fuel-fed chainsaws & mod blades) ONLY attack within real melee reach,
            //   never revving/swinging uselessly from across the room!
            // - Charge-release melee weapons (e.g. Crucible with Release: label) pulse Attack so the swing triggers.
            // - Ranged weapons ONLY fire when current weapon actually has enough ammo for its active Fire state
            //   (preventing CryoBow's <10-cell SwitchWeapon->PerkFist loop!), no AltFire charge/burst is active,
            //   and a muzzle shot corridor reaches an exposed part of the hitbox.
            bool busyAltFire = busyAltFireAnim;
            if (!busyAltFire && currentWeaponUsable && Math.Abs(yawDiff) <= yawTol && Math.Abs(pitchDiff) <= pitchTol)
            {
                if (holdingMelee)
                {
                    if (dist <= meleeReach)
                    {
                        bool chargeRelease = player.Weapon!.Definition.States.Labels.ContainsKey("Release");
                        if (chargeRelease)
                        {
                            if ((world.Gametick & 7) < 2)
                                cmd.Add(TickCommands.Attack);
                        }
                        else if (player.Weapon.HasAltFire && player.CheckAltAmmo() &&
                                 !string.IsNullOrEmpty(player.Weapon.Definition.Properties.Weapons.AmmoType) &&
                                 player.Inventory.Amount(player.Weapon.Definition.Properties.Weapons.AmmoType) >= 4 &&
                                 combatTarget.Health >= 60)
                        {
                            cmd.Add(TickCommands.AltAttack);
                        }
                        else
                        {
                            cmd.Add(TickCommands.Attack);
                        }
                    }
                }
                else if (combatAim.HasClearShot)
                {
                    bool semiAuto = IsSemiAutoWeapon(player.Weapon);
                    if (!semiAuto || (world.Gametick & 1) == 0)
                        cmd.Add(TickCommands.Attack);
                }
            }

            // While waiting for, boarding, or riding an elevator up, stay safely on the elevator/wait spot
            // instead of circle-strafing off the rising platform!
            if (m_liftState == LiftRideState.CallingSwitch)
            {
                // Release pre-call lift commitment cleanly without blacklisting the switch so combat
                // never freezes in front of enemies or times out & blacklists the lift switch!
                m_liftState = LiftRideState.None;
                m_liftCallLine = null;
                m_liftSectorId = -1;
                m_liftStateTicks = 0;
                m_replanCooldown = 0;
            }
            else if (m_liftState != LiftRideState.None)
            {
                moveGoalDir = UpdateLiftRideMovementOnly(world, player, out bool liftWait);
                if (liftWait)
                    waitingForDoor = true;
            }
            else if (m_rushingTimedKey && m_pathIndex < m_path.Count && (!hasDodge || player.Health > 45))
            {
                // Run-and-gun while rushing a timed lowering/waiting key pedestal or lift (e.g. MAP06 L244 -> s135)
                // so neither a firefight nor distant fireballs stall the bot and miss the lift timer!
                var keyWp = m_path[m_pathIndex];
                bool keyIntentionalDrop = !keyWp.IsJumpOrGap &&
                                          (keyWp.TargetFloorZ < player.Position.Z - MaxStepUpHeight ||
                                           (m_pathIndex + 1 < m_path.Count &&
                                            !m_path[m_pathIndex + 1].IsJumpOrGap &&
                                            m_path[m_pathIndex + 1].TargetFloorZ < keyWp.TargetFloorZ - MaxStepUpHeight &&
                                            player.Position.XY.DistanceSquared(keyWp.Position) < 64.0 * 64.0));
                Vec2D steer = ResolveLocalObstacleDetour(world, player, keyWp.Position, keyWp.TriggerLine, avoidDropOff: !keyIntentionalDrop);
                Vec2D toSteer = steer - player.Position.XY;
                double sDist = toSteer.Length();
                bool airborneOverDrop = !player.OnGround && !keyWp.IsJumpOrGap &&
                                        keyWp.TargetFloorZ < player.Position.Z - 48.0 &&
                                        world.ToSubsector(player.Position.X, player.Position.Y).Sector.Floor.Z <= keyWp.TargetFloorZ + MaxStepUpHeight;
                if (airborneOverDrop)
                {
                    // Already falling over the target lower floor: keep steady coast (no Forward release/re-press
                    // double-tap pulses!) or brake gently if about to sail past a close goal!
                    double velSq = player.Velocity.X * player.Velocity.X + player.Velocity.Y * player.Velocity.Y;
                    if (player.Position.XY.DistanceSquared(m_currentGoalPos) < 160.0 * 160.0 && velSq > 36.0)
                    {
                        double vLen = Math.Sqrt(velSq);
                        moveGoalDir = new Vec2D(-player.Velocity.X / vLen, -player.Velocity.Y / vLen);
                    }
                    else
                    {
                        moveGoalDir = Vec2D.Zero;
                    }
                }
                else
                {
                    moveGoalDir = sDist > 1.0 ? new Vec2D(toSteer.X / sDist, toSteer.Y / sDist) : Vec2D.Zero;
                }
                if (keyIntentionalDrop)
                    protectLedgeDrop = false;
            }
            else if (hasDodge)
            {
                moveGoalDir = dodgeVec;
            }
            else if (holdingMelee)
            {
                // Charge directly into melee range (detouring around pillars/doorframes when > 80% reach)
                // instead of circle-strafing sideways from afar!
                if (dist > meleeReach * 0.8)
                {
                    Vec2D steer = ResolveLocalObstacleDetour(world, player, combatTarget.Position.XY, null, avoidDropOff: true);
                    Vec2D toSteer = steer - player.Position.XY;
                    double sDist = toSteer.Length();
                    moveGoalDir = sDist > 1.0 ? new Vec2D(toSteer.X / sDist, toSteer.Y / sDist) : new Vec2D(toEnemy.X / dist, toEnemy.Y / dist);
                }
                else
                {
                    Vec2D fwdUnit = new(toEnemy.X / dist, toEnemy.Y / dist);
                    Vec2D rightUnit = new(fwdUnit.Y, -fwdUnit.X);
                    moveGoalDir = new Vec2D(
                        fwdUnit.X * 0.85 + rightUnit.X * m_strafeDir * 0.25,
                        fwdUnit.Y * 0.85 + rightUnit.Y * m_strafeDir * 0.25);
                }
            }
            else if (m_evadeTicks > 0)
            {
                // Combat stuck escape: if wedged in a narrow pillar niche or doorway corner during a firefight,
                // immediately step cleanly into the most open unobstructed floor direction while continuing to fire!
                m_evadeTicks--;
                Vec2D bestOpenDir = Vec2D.Zero;
                double bestOpenClear = 0.0;
                Vec2D pPos = player.Position.XY;
                for (int k = 0; k < 8; k++)
                {
                    double ang = k * (Math.PI * 0.25);
                    Vec2D dir = new(Math.Cos(ang), Math.Sin(ang));
                    double clear = 0.0;
                    for (double probe = 24.0; probe <= 72.0; probe += 24.0)
                    {
                        Vec2D pt = new(pPos.X + dir.X * probe, pPos.Y + dir.Y * probe);
                        if (IsSegmentClearOfBarriers(world, player, pPos, pt, player.Position.Z, player.Radius - 1.0, null, avoidDropOff: true))
                            clear = probe;
                        else
                            break;
                    }
                    if (clear > bestOpenClear)
                    {
                        bestOpenClear = clear;
                        bestOpenDir = dir;
                    }
                }
                moveGoalDir = bestOpenClear > 0.0 ? bestOpenDir : new Vec2D(-toEnemy.X / dist, -toEnemy.Y / dist);
            }
            else
            {
                m_strafeSwitchTicks--;
                if (m_strafeSwitchTicks <= 0)
                {
                    m_strafeDir = -m_strafeDir;
                    m_strafeSwitchTicks = 32 + (world.Gametick % 24);
                }

                Vec2D fwdUnit = new(toEnemy.X / dist, toEnemy.Y / dist);
                Vec2D rightUnit = new(fwdUnit.Y, -fwdUnit.X);
                if (!holdingMelee && !combatAim.HasClearShot && combatAim.PeekSide != 0)
                {
                    // Actively peek laterally out from behind a pillar/corner toward the open sightline
                    // while holding fire instead of wasting rounds into cover.
                    m_strafeDir = combatAim.PeekSide;
                    double peekRadial = dist > 360.0 ? 0.35 : (dist < 140.0 ? -0.35 : 0.0);
                    moveGoalDir = new Vec2D(
                        fwdUnit.X * peekRadial + rightUnit.X * combatAim.PeekSide * 1.0,
                        fwdUnit.Y * peekRadial + rightUnit.Y * combatAim.PeekSide * 1.0);
                }
                else
                {
                    double radial = dist < 150.0 ? -0.85 : (dist > 420.0 ? 0.85 : 0.0);
                    moveGoalDir = new Vec2D(
                        fwdUnit.X * radial + rightUnit.X * m_strafeDir * 0.9,
                        fwdUnit.Y * radial + rightUnit.Y * m_strafeDir * 0.9);
                }

                // Back away cleanly if standing dangerously close to a live explosive barrel during a firefight!
                if (TryGetNearestExplosiveBarrel(world, player.Position.XY, 112.0, out Vec2D barrelPos))
                {
                    Vec2D away = player.Position.XY - barrelPos;
                    double awayLen = away.Length();
                    if (awayLen > 1.0)
                    {
                        moveGoalDir = new Vec2D(
                            away.X / awayLen * 1.1 + rightUnit.X * m_strafeDir * 0.35,
                            away.Y / awayLen * 1.1 + rightUnit.Y * m_strafeDir * 0.35);
                    }
                }
            }
        }
        else if (m_liftState != LiftRideState.None)
        {
            ExecuteLiftRideStateMachine(world, player, cmd, out moveGoalDir, out waitingForDoor);
            bool dropToBoardLift = m_liftState is LiftRideState.WaitingForDrop or LiftRideState.Boarding &&
                                   world.ToSubsector(m_liftBoardWaitPos.X, m_liftBoardWaitPos.Y).Sector.Floor.Z < player.Position.Z - MaxStepUpHeight;
            bool dropToExitLift = m_liftState == LiftRideState.ExitingTop &&
                                  !m_liftIsDownward &&
                                  player.Sector.Id == m_liftSectorId &&
                                  world.ToSubsector(m_liftExitPos.X, m_liftExitPos.Y).Sector.Floor.Z < player.Position.Z - MaxStepUpHeight;
            if (dropToBoardLift || dropToExitLift ||
                ((m_liftState == LiftRideState.Boarding ||
                  (m_liftIsDownward && m_liftState is LiftRideState.CallingSwitch or LiftRideState.RidingUp or LiftRideState.ExitingTop)) &&
                 (uint)m_liftSectorId < (uint)world.Sectors.Count &&
                 world.Sectors[m_liftSectorId].Floor.Z < player.Position.Z - MaxStepUpHeight))
            {
                protectLedgeDrop = false;
            }
            if (hasDodge && m_liftState != LiftRideState.RidingUp)
                moveGoalDir = dodgeVec;
        }
        else
        {
            // Navigation / exploration / pickups / doors / exit switch
            Vec2D navTarget = player.Position.XY;
            Line? triggerLine = null;
            bool isExitOrSwitch = false;
            bool hasNavTarget = false;

            Waypoint activeWp = default;
            bool hasActiveWp = false;
            bool lockForGapOrJump = m_pathIndex < m_path.Count &&
                                    (m_path[m_pathIndex].IsJumpOrGap ||
                                     (m_pathIndex + 1 < m_path.Count && m_path[m_pathIndex + 1].IsJumpOrGap));

            Entity? nearbyPickup = (m_assistNavGoalActive || lockForGapOrJump || m_currentGoalType == "timed_door") ? null : FindOpportunisticPickup(world, player);
            if (nearbyPickup != null)
            {
                navTarget = nearbyPickup.Position.XY;
                hasNavTarget = true;
                m_activePickupId = nearbyPickup.Id;
            }
            else if (m_pathIndex < m_path.Count)
            {
                activeWp = m_path[m_pathIndex];
                hasActiveWp = true;
                navTarget = activeWp.Position;
                triggerLine = activeWp.TriggerLine;
                isExitOrSwitch = activeWp.IsExitOrSwitch;
                hasNavTarget = true;
                m_activePickupId = -1;
            }
            else
            {
                m_activePickupId = -1;
            }

            if (hasNavTarget)
            {
                Vec2D steerTarget = navTarget;
                Vec2D toNav = navTarget - player.Position.XY;
                double dist = toNav.Length();
                double targetAngle = dist > 1.0 ? Math.Atan2(toNav.Y, toNav.X) : player.AngleRadians;
                bool intentionalDrop = hasActiveWp && !activeWp.IsJumpOrGap &&
                                       (activeWp.TargetFloorZ < player.Position.Z - MaxStepUpHeight ||
                                        (m_pathIndex + 1 < m_path.Count &&
                                         !m_path[m_pathIndex + 1].IsJumpOrGap &&
                                         m_path[m_pathIndex + 1].TargetFloorZ < activeWp.TargetFloorZ - MaxStepUpHeight &&
                                         player.Position.XY.DistanceSquared(activeWp.Position) < 96.0 * 96.0));

                // Handle closed door, shootable switch, or exit/switch activation cleanly when within reach
                bool interactingWithTrigger = false;
                if (hasActiveWp && activeWp.Kind == WaypointKind.ShootSwitch && triggerLine != null)
                {
                    Vec2D aimPt = triggerLine.Segment.FromTime(0.5);
                    double lineDist = player.Position.XY.Distance(aimPt);
                    if (lineDist <= 384.0 && !IsUseRayBlockedByOtherWall(world, player.Position.XY, aimPt, triggerLine))
                    {
                        interactingWithTrigger = true;
                        waitingForDoor = true;
                        targetAngle = Math.Atan2(aimPt.Y - player.Position.Y, aimPt.X - player.Position.X);
                        double faceDiff = NormalizeAngle(targetAngle - player.AngleRadians);
                        if (Math.Abs(faceDiff) <= AimFireToleranceYaw && !IsMeleeWeapon(player.Weapon) &&
                            currentWeaponUsable && m_altFireHoldTicks == 0)
                        {
                            bool semiAuto = IsSemiAutoWeapon(player.Weapon);
                            if (!semiAuto || (world.Gametick & 1) == 0)
                                cmd.Add(TickCommands.Attack);
                            if (m_replanCooldown > 3)
                                m_replanCooldown = 3;
                        }
                        if (lineDist > 240.0)
                            moveGoalDir = new Vec2D(Math.Cos(targetAngle), Math.Sin(targetAngle));
                    }
                }
                else if (triggerLine != null)
                {
                    if (isExitOrSwitch && triggerLine.Activated && !triggerLine.Flags.Repeat)
                    {
                        m_doorWaitLineId = -1;
                        m_replanCooldown = 0;
                    }
                    else
                    {
                        Vec2D aimPt = ClosestPointOnSegmentInset(player.Position.XY, triggerLine.Segment);
                        double lineDist = player.Position.XY.Distance(aimPt);
                        bool closedDoor = !isExitOrSwitch && IsLineClosedDoor(triggerLine, player);
                        bool doorRising = !isExitOrSwitch && IsDoorCurrentlyRising(triggerLine);
                        bool canUseFromCurrentSide = (triggerLine.Flags.Activations & LineActivations.UseLineBack) != 0 ||
                                                     triggerLine.Segment.OnRight(player.Position.XY);

                        if ((closedDoor || isExitOrSwitch) && canUseFromCurrentSide && lineDist <= UseTriggerDistance &&
                            !IsUseRayBlockedByOtherWall(world, player.Position.XY, aimPt, triggerLine))
                        {
                            interactingWithTrigger = true;
                            targetAngle = Math.Atan2(aimPt.Y - player.Position.Y, aimPt.X - player.Position.X);
                            double faceDiff = NormalizeAngle(targetAngle - player.AngleRadians);

                            // Wait until grounded and until the exact 2D EntityUse ray intersects triggerLine.Segment
                            // (prevents mod wall-latch hijacks, wrong-side Use blacklisting on freestanding pillar switches
                            // like MAP15 L634, and off-angle misses on narrow 16u key bars like MAP15 L819..L829!).
                            bool groundedForUse = player.OnGround || player.Position.Z <= player.Sector.Floor.Z + 0.5 ||
                                                  triggerLine.Special.IsExitSpecial();
                            double useRange = player.Properties.Player.UseRange > 0 ? player.Properties.Player.UseRange : 64.0;
                            double nextYaw = player.AngleRadians + Math.Clamp(faceDiff, -MaxYawStep, MaxYawStep);
                            bool useRayHitsLine = true;
                            if (isExitOrSwitch)
                            {
                                var useRay = new Seg2D(player.Position.XY,
                                    player.Position.XY + Vec2D.UnitCircle(nextYaw) * useRange);
                                useRayHitsLine = useRay.IntersectionAsLine(triggerLine.Segment, out double uT, out double lT) &&
                                                 uT >= 0.0 && uT <= 1.0 && lT >= 0.0 && lT <= 1.0;
                            }
                            if (groundedForUse && useRayHitsLine && Math.Abs(faceDiff) < 0.55 && (isExitOrSwitch || !doorRising) && world.Gametick - m_lastUseTick >= 8)
                            {
                                cmd.Add(TickCommands.Use);
                                m_lastUseTick = world.Gametick;

                                // If we just activated a lift/elevator switch (NOT a walk-through lowering-floor door),
                                // watch its target lift sector on the next tick so we wait, board, and ride it!
                                bool isLiftSw = IsLiftLineSpecial(triggerLine.Special.LineSpecialType) &&
                                                (isExitOrSwitch || !IsLocalLoweringFloorDoorLine(triggerLine));
                                if (isLiftSw)
                                {
                                    m_pendingUsedLiftLine = triggerLine;
                                    m_pendingUsedLiftTick = world.Gametick;
                                }

                                // Replan promptly after pressing a key-lowering switch or remote door switch
                                // (e.g. MAP09 L455 tag 21 -> s101, L358..L360 -> s130/s100/s129) so we sprint through before it closes!
                                bool isKeySw = m_currentGoalType == "key_switch";
                                bool isRemoteDoorSw = triggerLine.Special.IsCeilingMove() && !IsLocalDoorCeilingLine(triggerLine) &&
                                                      triggerLine.SectorTag != 0;
                                if (isRemoteDoorSw)
                                {
                                    m_pendingRemoteDoorSwitchLine = triggerLine;
                                    m_pendingRemoteDoorSwitchTick = world.Gametick;
                                    if (m_replanCooldown > 2)
                                        m_replanCooldown = 2;
                                }
                                if (isKeySw && m_replanCooldown > 2)
                                    m_replanCooldown = 2;

                                // Prevent looping endlessly on repeatable or already-triggered non-exit switches
                                if (isExitOrSwitch && !triggerLine.Special.IsExitSpecial() && !isLiftSw &&
                                    lineDist <= 50.0 && Math.Abs(faceDiff) < 0.45)
                                {
                                    if (m_usedSwitchLineId == triggerLine.Id)
                                        m_usedSwitchCount++;
                                    else
                                    {
                                        m_usedSwitchLineId = triggerLine.Id;
                                        m_usedSwitchCount = 1;
                                    }

                                    int maxSwitchUses = isKeySw ? 5 : 2;
                                    if (m_usedSwitchCount >= maxSwitchUses)
                                    {
                                        int deferSecs = isKeySw ? 10 : (isRemoteDoorSw && triggerLine.Flags.Repeat ? 12 : 45);
                                        m_skipLineUntilTick[triggerLine.Id] = world.Gametick + 35 * deferSecs;
                                        m_usedSwitchLineId = -1;
                                        m_usedSwitchCount = 0;
                                        m_replanCooldown = 0;
                                    }
                                }
                            }

                            if (closedDoor)
                            {
                                if (doorRising)
                                {
                                    waitingForDoor = true;
                                    m_doorWaitLineId = triggerLine.Id;
                                    m_doorWaitStartTick = world.Gametick;
                                }
                                else
                                {
                                    if (m_doorWaitLineId != triggerLine.Id)
                                    {
                                        m_doorWaitLineId = triggerLine.Id;
                                        m_doorWaitStartTick = world.Gametick;
                                    }
                                    if (world.Gametick - m_doorWaitStartTick > 90)
                                    {
                                        // Door refused to open after 2.5s of Use pulses (e.g. one-way/remote-only): defer & reroute
                                        m_skipLineUntilTick[triggerLine.Id] = world.Gametick + 35 * 30;
                                        m_doorWaitLineId = -1;
                                        m_replanCooldown = 0;
                                        interactingWithTrigger = false;
                                    }
                                    else
                                    {
                                        waitingForDoor = true;
                                    }
                                }
                                // Step well within Doom's 64-unit UseRange, then hold until clearance opens
                                if (waitingForDoor && lineDist > 38.0)
                                    moveGoalDir = new Vec2D(Math.Cos(targetAngle), Math.Sin(targetAngle));
                            }
                            else
                            {
                                m_doorWaitLineId = -1;
                                // Stand close in front of the switch and keep pulsing Use until triggered
                                if (lineDist > 34.0)
                                    moveGoalDir = new Vec2D(Math.Cos(targetAngle), Math.Sin(targetAngle));
                            }
                        }
                        else
                        {
                            if (m_doorWaitLineId == triggerLine.Id && !closedDoor)
                            {
                                bool gapAfterDoor = (m_pathIndex + 1 < m_path.Count && m_path[m_pathIndex + 1].IsJumpOrGap) ||
                                                    (m_pathIndex + 2 < m_path.Count && m_path[m_pathIndex + 2].IsJumpOrGap) ||
                                                    (m_pathIndex + 3 < m_path.Count && m_path[m_pathIndex + 3].IsJumpOrGap);
                                if (gapAfterDoor)
                                    m_replanCooldown = 0;
                            }
                            m_doorWaitLineId = -1;
                        }
                    }
                }
                else
                {
                    m_doorWaitLineId = -1;
                }

                if (hasActiveWp && activeWp.IsJumpOrGap)
                {
                    inJumpManeuver = true;
                    double yawErr = NormalizeAngle(targetAngle - player.AngleRadians);
                    double distToEdge = player.Position.XY.Distance(activeWp.LaunchEdge);

                    if (activeWp.Kind == WaypointKind.LedgeJump)
                    {
                        // Sprint straight toward the raised ledge and jump right in front of the lip
                        if (dist > 1.0)
                            moveGoalDir = new Vec2D(toNav.X / dist, toNav.Y / dist);
                        if (player.OnGround && Math.Abs(yawErr) < 0.42 &&
                            distToEdge <= 56.0 && player.Position.Z < activeWp.TargetFloorZ - 14.0)
                        {
                            cmd.Add(TickCommands.Jump);
                        }
                    }
                    else
                    {
                        // GapSprint / GapJump: align cleanly before sprinting off the runway, then full-speed launch
                        // with a 15 u/tic airborne speed cap (stopping mod air-thrust runaway like SpectreLatch) and
                        // wall-aware ballistic air-braking once over a target rooftop that risks overshooting its far edge!
                        bool descendingGap = activeWp.TargetFloorZ < player.Position.Z - MaxStepUpHeight;
                        var jumpLandSs = world.ToSubsector(activeWp.Position.X, activeWp.Position.Y);
                        var jumpLandBox = jumpLandSs.BoundingBox;
                        bool compactLand = (jumpLandBox.Max.X - jumpLandBox.Min.X) <= 84.0 &&
                                           (jumpLandBox.Max.Y - jumpLandBox.Min.Y) <= 84.0;
                        bool overLandingSector = !player.OnGround &&
                                                 jumpLandSs.Sector.Id == player.Sector.Id &&
                                                 (descendingGap || compactLand);
                        if (overLandingSector)
                        {
                            if (descendingGap)
                            {
                                // Already airborne over the target landing rooftop/platform: predict touchdown (pos + vel * tRem).
                                // If momentum would carry us past the far cliff edge into a lower drop-off (with no solid catch-wall),
                                // actively air-brake back onto the roof; otherwise coast cleanly without reversing into the chasm!
                                var airLockDefs = world.ArchiveCollection.Definitions.LockDefinitions;
                                double g = Math.Max(0.25, player.Gravity);
                                double hAbove = Math.Max(0.0, player.Position.Z - activeWp.TargetFloorZ);
                                double vz = player.Velocity.Z;
                                double tRem = Math.Max(1.0, (vz + Math.Sqrt(vz * vz + 2.0 * g * hAbove)) / g);
                                Vec2D predLand = new(player.Position.X + player.Velocity.X * tRem,
                                                     player.Position.Y + player.Velocity.Y * tRem);
                                Vec2D leapVec = activeWp.Position - activeWp.LaunchEdge;
                                double leapLen = leapVec.Length();
                                Vec2D leapDir = leapLen > 1.0
                                    ? new Vec2D(leapVec.X / leapLen, leapVec.Y / leapLen)
                                    : (dist > 1.0 ? new Vec2D(toNav.X / dist, toNav.Y / dist) : new Vec2D(Math.Cos(player.AngleRadians), Math.Sin(player.AngleRadians)));
                                double fwdSpeed = player.Velocity.X * leapDir.X + player.Velocity.Y * leapDir.Y;
                                double fwdErr = (activeWp.Position.X - predLand.X) * leapDir.X +
                                                (activeWp.Position.Y - predLand.Y) * leapDir.Y;
                                var predSec = world.ToSubsector(predLand.X, predLand.Y).Sector;
                                bool farWallCatchesUs = IsRayBlockedBySolidLine(world, player, activeWp.Position, predLand, activeWp.TargetFloorZ, airLockDefs);
                                bool predDropsOffFarSide = !farWallCatchesUs &&
                                                           fwdErr < -18.0 &&
                                                           predSec.Floor.Z < activeWp.TargetFloorZ - MaxStepUpHeight;

                                Vec2D nextAim = m_pathIndex + 1 < m_path.Count ? m_path[m_pathIndex + 1].Position : activeWp.Position;
                                Vec2D toNext = nextAim - player.Position.XY;
                                if (toNext.LengthSquared() > 16.0 * 16.0)
                                    targetAngle = Math.Atan2(toNext.Y, toNext.X);

                                if (predDropsOffFarSide && fwdSpeed > 2.5)
                                {
                                    // Brake directly against runaway horizontal velocity to drop cleanly onto the target roof!
                                    double vLen = player.Velocity.XY.Length();
                                    moveGoalDir = vLen > 1.0
                                        ? new Vec2D(-player.Velocity.X / vLen, -player.Velocity.Y / vLen)
                                        : new Vec2D(-leapDir.X, -leapDir.Y);
                                }
                                else
                                {
                                    Vec2D toEdge = activeWp.LaunchEdge - player.Position.XY;
                                    double toEdgeLen = toEdge.Length();
                                    if (toEdgeLen > 1.0 && (player.Velocity.X * toEdge.X + player.Velocity.Y * toEdge.Y) > 0.0)
                                        moveGoalDir = new Vec2D(-toEdge.X / toEdgeLen, -toEdge.Y / toEdgeLen);
                                    else
                                        moveGoalDir = Vec2D.Zero;
                                }
                            }
                            else
                            {
                                // Airborne over a compact 64x64 stepping stone (e.g. GapJump across a 32u lava gap):
                                // If the path continues straight onto another aligned stepping stone ahead (e.g. s89 -> s88 -> s85),
                                // keep forward momentum and only correct lateral drift toward the stone's centerline;
                                // if we need to stop or make a sharp turn (e.g. s40 -> s54 or s88 -> s85 door), actively air-brake!
                                bool continuesStraight = false;
                                Vec2D fwdDir = Vec2D.Zero;
                                int lookIdx = m_pathIndex + 2 < m_path.Count && m_path[m_pathIndex + 2].IsJumpOrGap
                                    ? m_pathIndex + 2
                                    : (m_pathIndex + 1 < m_path.Count ? m_pathIndex + 1 : -1);
                                if (lookIdx >= 0)
                                {
                                    Vec2D toNextStone = m_path[lookIdx].Position - activeWp.Position;
                                    double nLen = toNextStone.Length();
                                    double vLen = player.Velocity.XY.Length();
                                    if (nLen > 24.0 && vLen > 3.0)
                                    {
                                        fwdDir = new Vec2D(toNextStone.X / nLen, toNextStone.Y / nLen);
                                        double alignDot = (player.Velocity.X * fwdDir.X + player.Velocity.Y * fwdDir.Y) / vLen;
                                        continuesStraight = alignDot > 0.70;
                                    }
                                }

                                if (continuesStraight)
                                {
                                    Vec2D perp = new(-fwdDir.Y, fwdDir.X);
                                    Vec2D toCenter = activeWp.Position - player.Position.XY;
                                    double latErr = toCenter.X * perp.X + toCenter.Y * perp.Y;
                                    double latVel = player.Velocity.X * perp.X + player.Velocity.Y * perp.Y;
                                    double latPush = Math.Clamp(latErr * 0.04 - latVel * 0.25, -0.75, 0.75);
                                    Vec2D desiredAir = new(fwdDir.X + perp.X * latPush, fwdDir.Y + perp.Y * latPush);
                                    double aLen = desiredAir.Length();
                                    moveGoalDir = aLen > 1e-4 ? new Vec2D(desiredAir.X / aLen, desiredAir.Y / aLen) : fwdDir;
                                }
                                else
                                {
                                    Vec2D toCenter = activeWp.Position - player.Position.XY;
                                    double cLen = toCenter.Length();
                                    Vec2D desiredAir = new(
                                        (cLen > 4.0 ? toCenter.X / cLen : 0.0) - player.Velocity.X * 0.16,
                                        (cLen > 4.0 ? toCenter.Y / cLen : 0.0) - player.Velocity.Y * 0.16);
                                    double aLen = desiredAir.Length();
                                    moveGoalDir = aLen > 0.15 ? new Vec2D(desiredAir.X / aLen, desiredAir.Y / aLen) : Vec2D.Zero;
                                }
                            }
                        }
                        else
                        {
                            bool onSinkingFloor = player.Sector.ActiveFloorMove is { MoveDirection: MoveDirection.Down };
                            bool longFlatGap = !descendingGap &&
                                               activeWp.Position.DistanceSquared(activeWp.LaunchEdge) >= 64.0 * 64.0;
                            double alignYawTol = onSinkingFloor ? 0.36 : 0.22;
                            bool needsAlign = player.OnGround && distToEdge > (descendingGap ? 28.0 : 18.0) && Math.Abs(yawErr) > alignYawTol;
                            if (needsAlign)
                            {
                                // Actively brake residual sideways ice-momentum while rotating onto a compact
                                // stepping-stone or wide-gap launch heading so turns never drift off the takeoff lip!
                                if (compactLand || longFlatGap)
                                {
                                    double vLen = player.Velocity.XY.Length();
                                    if (vLen > 2.0)
                                        moveGoalDir = new Vec2D(-player.Velocity.X / vLen, -player.Velocity.Y / vLen);
                                }
                            }
                            else if (dist > 1.0)
                            {
                                Vec2D navDir = new(toNav.X / dist, toNav.Y / dist);
                                if (player.OnGround && !descendingGap && (compactLand || longFlatGap))
                                {
                                    // Damp residual perpendicular velocity before cliff takeoff onto compact stones or diagonal corner leaps
                                    Vec2D perp = new(-navDir.Y, navDir.X);
                                    double latVel = player.Velocity.X * perp.X + player.Velocity.Y * perp.Y;
                                    if (Math.Abs(latVel) > 1.5)
                                    {
                                        double counter = Math.Clamp(-latVel * 0.22, -0.75, 0.75);
                                        Vec2D corr = new(navDir.X + perp.X * counter, navDir.Y + perp.Y * counter);
                                        double corrLen = corr.Length();
                                        navDir = corrLen > 1e-4 ? new Vec2D(corr.X / corrLen, corr.Y / corrLen) : navDir;
                                    }
                                }
                                // While airborne mid-chasm, cap Forward thrust at normal Doom sprint speed (~15 u/tic)
                                // so mod air-thrust scripts (e.g. Doom EXP SpectreLatch +0.5 u/tic) never accelerate
                                // leaps to 30+ u/tic and overshoot entire buildings!
                                double airFwdSpd = !player.OnGround
                                    ? (player.Velocity.X * navDir.X + player.Velocity.Y * navDir.Y)
                                    : 0.0;
                                if (!player.OnGround && airFwdSpd >= 15.0)
                                    moveGoalDir = Vec2D.Zero;
                                else
                                    moveGoalDir = navDir;
                            }

                            double jumpTriggerDist = descendingGap ? 14.0 : 32.0;
                            bool passedLaunchEdge = descendingGap && dist > 1.0 &&
                                ((player.Position.X - activeWp.LaunchEdge.X) * toNav.X +
                                 (player.Position.Y - activeWp.LaunchEdge.Y) * toNav.Y) >= -14.0 * dist;
                            if (activeWp.Kind == WaypointKind.GapJump && player.OnGround &&
                                Math.Abs(yawErr) < 0.30 && (distToEdge <= jumpTriggerDist || passedLaunchEdge))
                            {
                                cmd.Add(TickCommands.Jump);
                            }
                        }
                    }
                }
                else if (!interactingWithTrigger)
                {
                    Sector? loweringFloorSec = null;
                    if (hasActiveWp && !activeWp.IsJumpOrGap && dist <= 112.0)
                    {
                        var s1 = world.ToSubsector(activeWp.Position.X, activeWp.Position.Y).Sector;
                        if (s1.Id != player.Sector.Id && s1.Floor.Z > player.Position.Z + MaxStepUpHeight &&
                            s1.ActiveFloorMove is { MoveDirection: MoveDirection.Down } d1 &&
                            d1.DestZ <= player.Position.Z + MaxStepUpHeight)
                        {
                            loweringFloorSec = s1;
                        }
                        else if (dist > 1.0)
                        {
                            Vec2D stepBeyond = new(activeWp.Position.X + (toNav.X / dist) * 12.0,
                                                   activeWp.Position.Y + (toNav.Y / dist) * 12.0);
                            var s2 = world.ToSubsector(stepBeyond.X, stepBeyond.Y).Sector;
                            if (s2.Id != player.Sector.Id && s2.Floor.Z > player.Position.Z + MaxStepUpHeight &&
                                s2.ActiveFloorMove is { MoveDirection: MoveDirection.Down } d2 &&
                                d2.DestZ <= player.Position.Z + MaxStepUpHeight)
                            {
                                loweringFloorSec = s2;
                            }
                        }
                    }
                    bool airborneOverDrop = hasActiveWp && !player.OnGround && !activeWp.IsJumpOrGap &&
                                            activeWp.TargetFloorZ < player.Position.Z - 48.0 &&
                                            world.ToSubsector(player.Position.X, player.Position.Y).Sector.Floor.Z <= activeWp.TargetFloorZ + MaxStepUpHeight;
                    if (airborneOverDrop)
                    {
                        // Already falling over the target lower floor: avoid toggling Forward off/on mid-fall
                        // (which triggers mod double-tap air dashes!), gently air-brake if close to overshooting the goal,
                        // or when dropping off a tall (>160u) building roof where momentum would sail onto another rooftop!
                        double velSq = player.Velocity.X * player.Velocity.X + player.Velocity.Y * player.Velocity.Y;
                        double hDrop = Math.Max(0.0, player.Position.Z - activeWp.TargetFloorZ);
                        bool tallRoofOvershoot = false;
                        if (hDrop > 160.0 && velSq > 100.0)
                        {
                            double gDrop = Math.Max(0.25, player.Gravity);
                            double vzDrop = player.Velocity.Z;
                            double tDrop = Math.Max(1.0, (vzDrop + Math.Sqrt(vzDrop * vzDrop + 2.0 * gDrop * hDrop)) / gDrop);
                            Vec2D predDrop = new(player.Position.X + player.Velocity.X * tDrop,
                                                 player.Position.Y + player.Velocity.Y * tDrop);
                            tallRoofOvershoot = world.ToSubsector(predDrop.X, predDrop.Y).Sector.Floor.Z > activeWp.TargetFloorZ + MaxStepUpHeight;
                        }
                        if ((player.Position.XY.DistanceSquared(m_currentGoalPos) < 160.0 * 160.0 && velSq > 36.0) || tallRoofOvershoot)
                        {
                            double vLen = Math.Sqrt(velSq);
                            moveGoalDir = new Vec2D(-player.Velocity.X / vLen, -player.Velocity.Y / vLen);
                        }
                        else
                        {
                            moveGoalDir = Vec2D.Zero;
                        }
                    }
                    else if (loweringFloorSec != null)
                    {
                        // Calmly wait beside an actively lowering floor wall/pedestal/key-ledge (e.g. MAP06 s176)
                        // until its floor drops within step-up height instead of slamming into it and tripping stuck-avoid!
                        waitingForDoor = true;
                        if (dist > 48.0)
                            moveGoalDir = new Vec2D(toNav.X / dist, toNav.Y / dist);
                        else
                            moveGoalDir = Vec2D.Zero;
                    }
                    else
                    {
                        // Route cleanly around interior barrier walls / pillars inside non-convex sectors
                        steerTarget = ResolveLocalObstacleDetour(world, player, navTarget, triggerLine, avoidDropOff: !intentionalDrop);
                        Vec2D toSteer = steerTarget - player.Position.XY;
                        double steerDist = toSteer.Length();
                        if (steerDist > 1.0)
                        {
                            targetAngle = Math.Atan2(toSteer.Y, toSteer.X);
                            bool approachingGapRunway = hasActiveWp && !activeWp.IsJumpOrGap &&
                                                        m_pathIndex + 1 < m_path.Count &&
                                                        m_path[m_pathIndex + 1].IsJumpOrGap &&
                                                        steerDist < 96.0 &&
                                                        player.OnGround;
                            if (approachingGapRunway)
                            {
                                // Critically-damped PD steering (toTarget - k_d * vel) kills tangential orbital velocity
                                // at high Doom/mod speeds so the bot never limit-cycle orbits a gap takeoff runway point!
                                Vec2D pd = new(toSteer.X - player.Velocity.X * 3.0, toSteer.Y - player.Velocity.Y * 3.0);
                                double pdLen = pd.Length();
                                moveGoalDir = pdLen > 4.0 ? new Vec2D(pd.X / pdLen, pd.Y / pdLen) : Vec2D.Zero;
                            }
                            else
                            {
                                moveGoalDir = new Vec2D(toSteer.X / steerDist, toSteer.Y / steerDist);
                            }
                        }
                        else
                        {
                            moveGoalDir = Vec2D.Zero;
                        }
                    }
                }

                // Apply evasive wall-slide steering if stuck on a pillar/corner (never during jump/gap launches or timed key drops)
                if (m_evadeTicks > 0 && !waitingForDoor && !inJumpManeuver && !(intentionalDrop && m_rushingTimedKey))
                {
                    m_evadeTicks--;
                    double evadeAngle = targetAngle + m_evadeDir * 1.15; // ~66 deg slide around obstacle
                    moveGoalDir = new Vec2D(Math.Cos(evadeAngle), Math.Sin(evadeAngle));
                    targetAngle = evadeAngle;
                }

                if (hasDodge && !inJumpManeuver && !intentionalDrop && !(m_rushingTimedKey && player.Health > 45))
                    moveGoalDir = dodgeVec;

                // Allow stepping off a cliff ONLY for an explicit BFS drop-down waypoint (when not dodging/evading,
                // or unconditionally when actively rushing a timed lowering key pedestal!)
                if (intentionalDrop && (m_rushingTimedKey || (!hasDodge && m_evadeTicks == 0)))
                    protectLedgeDrop = false;

                double yawDiff = NormalizeAngle(targetAngle - player.AngleRadians);
                double pitchDiff = -player.PitchRadians; // Gently re-center horizon while navigating
                cmd.MouseAngle = Math.Clamp(yawDiff, -MaxYawStep, MaxYawStep);
                cmd.MousePitch = Math.Clamp(pitchDiff, -MaxPitchStep * 0.5, MaxPitchStep * 0.5);
            }
            else if (m_currentGoalType == "key_lowering" && (uint)m_loweringKeySectorId < (uint)world.Sectors.Count)
            {
                // Waiting right beside a lowering key pedestal or opening key alcove: face it calmly until reachable!
                var keySec = world.Sectors[m_loweringKeySectorId];
                if (keySec.Floor.Z <= player.Position.Z + MaxStepUpHeight ||
                    (keySec.ActiveFloorMove == null && keySec.ActiveCeilingMove == null))
                {
                    m_replanCooldown = 0;
                }
                else
                {
                    waitingForDoor = true;
                    Vec2D toKey = m_loweringKeyPos - player.Position.XY;
                    double targetAngle = toKey.LengthSquared() > 1.0 ? Math.Atan2(toKey.Y, toKey.X) : player.AngleRadians;
                    double yawDiff = NormalizeAngle(targetAngle - player.AngleRadians);
                    cmd.MouseAngle = Math.Clamp(yawDiff, -MaxYawStep, MaxYawStep);
                    cmd.MousePitch = Math.Clamp(-player.PitchRadians, -MaxPitchStep * 0.5, MaxPitchStep * 0.5);
                    if (m_replanCooldown > 4)
                        m_replanCooldown = 4;
                }
            }
            else if (m_currentGoalType == "waiting_floor" && (uint)m_waitingFloorSectorId < (uint)world.Sectors.Count)
            {
                // Waiting calmly beside a lowering alcove wall (e.g. MAP08 s94 revealing L572) or a rising bridge
                // (e.g. MAP08 s80 rising from lava) instead of dropping into a dead-end hazard pit!
                var waitSec = world.Sectors[m_waitingFloorSectorId];
                double reqWaitH = Math.Max(MinPassClearance, player.Height);
                bool waitOpen = Math.Abs(waitSec.Floor.Z - player.Position.Z) <= MaxStepUpHeight &&
                                waitSec.Ceiling.Z - Math.Max(waitSec.Floor.Z, player.Position.Z) >= reqWaitH;
                if (waitOpen || (waitSec.ActiveFloorMove == null && waitSec.ActiveCeilingMove == null))
                {
                    m_replanCooldown = 0;
                }
                else
                {
                    waitingForDoor = true;
                    Vec2D toFloor = m_waitingFloorPos - player.Position.XY;
                    double targetAngle = toFloor.LengthSquared() > 1.0 ? Math.Atan2(toFloor.Y, toFloor.X) : player.AngleRadians;
                    double yawDiff = NormalizeAngle(targetAngle - player.AngleRadians);
                    cmd.MouseAngle = Math.Clamp(yawDiff, -MaxYawStep, MaxYawStep);
                    cmd.MousePitch = Math.Clamp(-player.PitchRadians, -MaxPitchStep * 0.5, MaxPitchStep * 0.5);
                    if (m_replanCooldown > 4)
                        m_replanCooldown = 4;
                }
            }
            else
            {
                // Fallback sweep if map has no reachable path nodes: rotate safely in place near cliff drops
                // instead of blindly walking off elevated ledges!
                cmd.MouseAngle = 0.08;
                Vec2D fwd = new(Math.Cos(player.AngleRadians), Math.Sin(player.AngleRadians));
                if (IsDirectionCliffSafe(world, player, fwd, lookDist: 44.0, useWhiskers: true, maxWhiskerDist: 32.0, world.ArchiveCollection.Definitions.LockDefinitions))
                    moveGoalDir = fwd;
            }
        }

        // 6. Stuck detector (only when intending to move and not waiting for a rising door or launching a jump)
        if (!waitingForDoor && !inJumpManeuver && (moveGoalDir.X != 0 || moveGoalDir.Y != 0))
        {
            if (m_stuckCheckTick == 0)
            {
                m_stuckCheckTick = world.Gametick;
                m_stuckOrigin = player.Position.XY;
            }
            else if (world.Gametick - m_stuckCheckTick >= 14)
            {
                double moved = player.Position.XY.Distance(m_stuckOrigin);
                if (moved < 18.0)
                {
                    m_evadeDir = -m_evadeDir;
                    m_evadeTicks = 14;
                    m_strafeDir = -m_strafeDir;
                    m_replanCooldown = 0;
                    if (m_activePickupId != -1)
                    {
                        m_skipEntityUntilTick[m_activePickupId] = world.Gametick + 35 * 12;
                        m_activePickupId = -1;
                    }
                    // Also try tapping Use once in case an unlabeled/adjacent door or switch blocked us
                    if (world.Gametick - m_lastUseTick >= 14)
                    {
                        cmd.Add(TickCommands.Use);
                        m_lastUseTick = world.Gametick;
                    }
                }
                m_stuckCheckTick = world.Gametick;
                m_stuckOrigin = player.Position.XY;
            }
        }
        else
        {
            m_stuckCheckTick = 0;
        }

        // 7. Project world-space moveGoalDir into player-local Forward/Backward/Left/Right commands,
        //    with quantization-exact cliff/ledge protection & momentum braking when on an elevated ledge
        double runwayLookCap = double.PositiveInfinity;
        if (combatTarget == null && !inJumpManeuver && m_liftState == LiftRideState.None &&
            m_pathIndex + 1 < m_path.Count &&
            !m_path[m_pathIndex].IsJumpOrGap &&
            m_path[m_pathIndex + 1].IsJumpOrGap)
        {
            // Never let the 50u cliff-safety lookahead ray reach past the verified takeoff runway point
            // over the very cliff the bot is lining up to leap across (e.g. MAP08 stones & MAP09 s12 -> s6)!
            double distToRunway = player.Position.XY.Distance(m_path[m_pathIndex].Position);
            runwayLookCap = Math.Max(18.0, distToRunway + 8.0);
        }
        EmitMovementCommands(world, player, cmd, moveGoalDir,
            enforceLedgeSafety: protectLedgeDrop && player.OnGround && !inJumpManeuver,
            inCombat: combatTarget != null,
            maxLookDistOverride: runwayLookCap);

        // 7b. Mod weapon alt-fire, special ammo toggle (+User2), and active mod abilities (Glory Kill / Blade / Shoulder / Dash)
        ApplyModAbilitiesAndAltFire(world, player, cmd, combatTarget, hasDodge, dodgeVec, inJumpManeuver);

        // Pause Gemini goto countdown while waiting for a door/lift along Gemini's path
        if (waitingForDoor && combatTarget == null && m_combatHoldTicks == 0)
            ExtendAssistTimersOneTick(world.Gametick);

        // 8. Macro stuck / progress telemetry & optional Gemini Assist bridge export
        UpdateMacroProgressAndMode(world, player, combatTarget != null, waitingForDoor, m_path.Count > 0 || m_liftState != LiftRideState.None);
        MaybeUpdateAssistBridge(world, player, forceTelemetry: false);
    }

    private Entity? FindBestVisibleEnemy(WorldBase world, Player player, double maxRangeOverride, out AimSolution bestAim)
    {
        Entity? best = null;
        bestAim = default;
        double bestScore = double.MaxValue;
        Vec2D pPos = player.Position.XY;
        double pZ = player.Position.Z;
        bool meleeOnly = IsMeleeWeapon(player.Weapon);
        WeaponFireProfile fireProfile = meleeOnly ? default : GetWeaponFireProfile(world, player.Weapon);
        double maxRangeSq = maxRangeOverride * maxRangeOverride;
        bool onProgressionCommute = m_pathIndex < m_path.Count &&
                                    m_currentGoalType is "key" or "key_lowering" or "key_switch" or "key_cross"
                                        or "key_shoot" or "key_bar" or "exit" or "switch" or "cross_trigger"
                                        or "door" or "timed_door" or "waiting_floor" or "assist_goto";

        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || e.IsPlayer || e.IsDead() || !e.Flags.Shootable() || e.Flags.Friendly())
                continue;
            if (!e.Flags.CountKill() && !e.Definition.Flags.CountKill())
                continue;
            double distSq = pPos.DistanceSquared(e.Position.XY);
            if (distSq > maxRangeSq)
                continue;

            if (m_skipCombatUntilTick.TryGetValue(e.Id, out var skipCombat) && world.Gametick < skipCombat.UntilTick)
            {
                // An obstruction skip recorded from a different floor or distant vantage becomes stale once the bot
                // repositions onto the enemy's elevation or walks face-to-face into close blocking range (<= 112u),
                // PROVIDED a clear shot actually opened up (never un-skip an enemy still occluded behind a barrier!).
                bool sameFloorAsEnemy = Math.Abs(e.Position.Z - pZ) <= MaxStepUpHeight + 8.0;
                bool changedElevation = Math.Abs(pZ - skipCombat.SkipPos.Z) > 36.0;
                bool movedSignificantly = pPos.DistanceSquared(skipCombat.SkipPos.XY) > 64.0 * 64.0;
                bool canReengage = sameFloorAsEnemy && (changedElevation || (distSq <= 112.0 * 112.0 && movedSignificantly));
                if (canReengage && (meleeOnly || (world.CheckLineOfSight(player, e) && SolveTargetAim(world, player, e, fireProfile).HasClearShot)))
                    m_skipCombatUntilTick.Remove(e.Id);
                else
                    continue;
            }

            // Skip enemies deep down steep vertical shafts/chasms (e.g. 552u below MAP06 elevator s122)
            // where floor lips block shots & cause infinite combat stalls or rocket self-damage!
            double absDz = Math.Abs(e.Position.Z - pZ);
            if (absDz > 160.0 && absDz * absDz > distSq * (0.65 * 0.65))
                continue;

            // With melee-only weapons (including fuel-fed chainsaws & blades), target reachable same-elevation
            // enemies within 260u with a drop-free path (avoiding charging straight into explosive barrels!)
            if (meleeOnly)
            {
                if (distSq > 260.0 * 260.0)
                    continue;
                if (Math.Abs(e.Position.Z - pZ) > MaxStepUpHeight && distSq > 72.0 * 72.0)
                    continue;
                if (distSq > 96.0 * 96.0 &&
                    (!IsSegmentClearOfBarriers(world, player, pPos, e.Position.XY, pZ, player.Radius - 1.0, null, avoidDropOff: true) ||
                     IsNearExplosiveBarrel(world, e.Position.XY, 96.0)))
                    continue;
            }

            bool centerLos = world.CheckLineOfSight(player, e);
            AimSolution aim = default;
            if (meleeOnly)
            {
                if (!centerLos)
                    continue;
                aim = new AimSolution(
                    new Vec3D(e.Position.X, e.Position.Y, e.Position.Z + e.Height * 0.55),
                    new Vec3D(player.Position.X, player.Position.Y, player.Position.Z + player.ViewHeight),
                    HasClearShot: true,
                    IsPartialOcclusion: false,
                    PeekSide: 0);
            }
            else if (centerLos)
            {
                aim = SolveTargetAim(world, player, e, fireProfile);
                // Never abort an active progression commute (e.g. walking around to a lift/switch that lowers a
                // pillar barrier like MAP11 s110/s111) to stare at a ranged enemy with zero clear muzzle shot!
                if (!aim.HasClearShot && onProgressionCommute)
                    continue;
            }
            else if (e.Radius >= 36.0 && distSq <= 900.0 * 900.0)
            {
                // Wide enemies (e.g. SpiderMastermind 128u, Arachnotron 64u, Mancubus 48u, OverLord 43u) can expose
                // massive shootable flanks past a pillar even when their exact center XY fails CheckLineOfSight!
                aim = SolveTargetAim(world, player, e, fireProfile);
                if (!aim.HasClearShot)
                    continue;
            }
            else
            {
                continue;
            }

            double score = Math.Sqrt(distSq);
            if (!meleeOnly)
            {
                if (aim.HasClearShot)
                    score -= aim.IsPartialOcclusion ? 100.0 : 140.0;
                else
                    score += 360.0; // Strongly prefer any enemy with a clear muzzle shot over an occluded one
            }
            if (e.Id == m_lastTargetId)
                score -= 90.0; // Stick cleanly to current target to finish kills quickly
            if (e.Target() == player)
                score -= 40.0;

            if (score < bestScore)
            {
                bestScore = score;
                best = e;
                bestAim = aim;
            }
        }

        return best;
    }

    private WeaponFireProfile GetWeaponFireProfile(WorldBase world, Weapon? weapon)
    {
        if (weapon == null || IsMeleeWeapon(weapon))
            return default;

        int defId = weapon.Definition.Id;
        if (m_weaponFireProfiles.TryGetValue(defId, out var cached))
            return cached;

        var def = weapon.Definition;
        var frames = world.ArchiveCollection.EntityFrameTable.Frames;
        var composer = world.EntityManager.DefinitionComposer;
        bool hasHitscan = false;
        bool hasAmmoProjectile = false;
        bool anonProjectile = false;
        EntityDefinition? bestProjDef = null;
        double bestMuzzleZOffset = 0.0;
        bool isExplosive = false;

        void ConsiderProjectile(EntityDefinition? projDef, double spawnHeight, bool useAmmo, bool explosiveHint)
        {
            if (projDef == null || projDef.Flags.NoClip())
                return;
            if (!projDef.Flags.Missile() && projDef.Properties.Damage.Value <= 0 && (projDef.Properties.ExplosionDamage ?? 0) <= 0)
                return;
            if (bestProjDef == null || (useAmmo && !hasAmmoProjectile))
            {
                bestProjDef = projDef;
                bestMuzzleZOffset = Math.Clamp(spawnHeight, -12.0, 20.0);
            }
            if (useAmmo)
                hasAmmoProjectile = true;
            if (explosiveHint || (projDef.Properties.ExplosionDamage ?? 0) > 0 || ProjectileHasExplodeState(projDef, frames))
                isExplosive = true;
        }

        foreach (var kv in def.States.Labels)
        {
            if (!kv.Key.Equals("Fire", StringComparison.OrdinalIgnoreCase) &&
                !kv.Key.StartsWith("Fire.", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            int idx = kv.Value;
            for (int step = 0; step < 48 && (uint)idx < (uint)frames.Count; step++)
            {
                var frame = frames[idx];
                var fn = frame.ActionFunction;
                if (fn != null)
                {
                    if (fn == s_fnFirePistol || fn == s_fnFireShotgun || fn == s_fnFireShotgun2 ||
                        fn == s_fnFireCGun || fn == s_fnFireBullets || fn == s_fnFireAssaultGun ||
                        fn == s_fnRailAttack || fn == s_fnFireRailGun)
                    {
                        hasHitscan = true;
                    }
                    else if (fn == s_fnFireMissile)
                    {
                        ConsiderProjectile(composer.GetByName("Rocket"), 0.0, useAmmo: true, explosiveHint: true);
                    }
                    else if (fn == s_fnFirePlasma)
                    {
                        ConsiderProjectile(composer.GetByName("PlasmaBall"), 0.0, useAmmo: true, explosiveHint: false);
                    }
                    else if (fn == s_fnFireBfg || fn == s_fnFireOldBfg)
                    {
                        ConsiderProjectile(composer.GetByName("BFGBall"), 0.0, useAmmo: true, explosiveHint: true);
                    }
                    else if (fn == s_fnFireStGrenade)
                    {
                        ConsiderProjectile(composer.GetByName("Grenade"), 0.0, useAmmo: true, explosiveHint: true);
                    }
                    else if (fn == s_fnFireCustomMissile && frame.Args.Count > 0)
                    {
                        string missileType = frame.Args.GetString(0);
                        bool useAmmo = frame.Args.Count <= 2 || frame.Args.EvalBool(2, null, true);
                        double spawnH = frame.Args.Count > 4 ? frame.Args.EvalDouble(4, null, 0.0) : 0.0;
                        ConsiderProjectile(composer.GetByName(missileType), spawnH, useAmmo, explosiveHint: false);
                    }
                    else if (fn == s_fnDecorateAnon && frame.Args.Count > 0)
                    {
                        string code = frame.Args.GetString(0);
                        if (code.Contains("A_FireBullets", StringComparison.OrdinalIgnoreCase) ||
                            code.Contains("A_RailAttack", StringComparison.OrdinalIgnoreCase))
                        {
                            hasHitscan = true;
                        }
                        else if (code.Contains("A_FireCustomMissile", StringComparison.OrdinalIgnoreCase) ||
                                 code.Contains("A_FireProjectile", StringComparison.OrdinalIgnoreCase))
                        {
                            anonProjectile = true;
                        }
                    }
                }

                int next = frame.NextFrameIndex;
                if (next <= 0 || next == idx)
                    break;
                idx = next;
            }
        }

        WeaponFireProfile profile;
        if (hasHitscan && !hasAmmoProjectile)
        {
            profile = new WeaponFireProfile(false, 0.0, 0.0, 0.0, false);
        }
        else if (bestProjDef != null)
        {
            double pRad = Math.Clamp(bestProjDef.Properties.Radius, 4.0, 16.0);
            double pHalfH = Math.Clamp(bestProjDef.Properties.Height * 0.5, 2.0, 12.0);
            profile = new WeaponFireProfile(true, pRad, pHalfH, bestMuzzleZOffset, isExplosive);
        }
        else if (anonProjectile)
        {
            int slot = def.Properties.Weapons.SlotNumber;
            profile = new WeaponFireProfile(true, 11.0, 4.0, 0.0, slot is 5 or 7);
        }
        else if (!hasHitscan && def.Properties.Weapons.SlotNumber is 5 or 6 or 7)
        {
            int slot = def.Properties.Weapons.SlotNumber;
            profile = new WeaponFireProfile(true, slot == 5 ? 11.0 : 13.0, 4.0, 0.0, slot is 5 or 7);
        }
        else
        {
            profile = new WeaponFireProfile(false, 0.0, 0.0, 0.0, false);
        }

        m_weaponFireProfiles[defId] = profile;
        return profile;
    }

    private static bool ProjectileHasExplodeState(EntityDefinition projDef, List<EntityFrame> frames)
    {
        if (!projDef.States.Labels.TryGetValue(Constants.FrameStates.Death, out int idx))
            return false;

        for (int step = 0; step < 16 && (uint)idx < (uint)frames.Count; step++)
        {
            var frame = frames[idx];
            if (frame.ActionFunction == EntityActionFunctions.A_Explode)
                return true;
            int next = frame.NextFrameIndex;
            if (next <= 0 || next == idx)
                break;
            idx = next;
        }
        return false;
    }

    private static AimSolution SolveTargetAim(WorldBase world, Player player, Entity target, in WeaponFireProfile profile)
    {
        Vec3D muzzle = profile.IsProjectile
            ? new Vec3D(
                player.ProjectileAttackPos.X,
                player.ProjectileAttackPos.Y,
                player.ProjectileAttackPos.Z + profile.MuzzleZOffset + profile.ProjectileHalfHeight)
            : player.HitscanAttackPos;

        double targetHeight = Math.Max(8.0, target.Height);
        double targetRadius = Math.Max(4.0, target.Radius);
        Vec3D centerAim = new(target.Position.X, target.Position.Y, target.Position.Z + targetHeight * 0.55);

        Vec2D toTarget = target.Position.XY - muzzle.XY;
        double dist2D = toTarget.Length();
        if (dist2D <= player.Radius + targetRadius + 12.0)
        {
            Vec3D entry = centerAim;
            if (target.BoxIntersects(muzzle, centerAim, ref entry))
            {
                Vec3D toEntry = entry - muzzle;
                double len = toEntry.Length();
                if (len > 2.0)
                    entry = muzzle + toEntry * ((len - Math.Min(0.75, len * 0.25)) / len);
            }
            if (IsGeometryRayClear(world, player, muzzle, entry))
                return new AimSolution(centerAim, muzzle, HasClearShot: true, IsPartialOcclusion: false, PeekSide: 0);
        }

        // Fast path (~90% of open-arena shots): single check at center-mass before any grid scan!
        if (IsAimCandidateClear(world, player, target, muzzle, centerAim, profile))
            return new AimSolution(centerAim, muzzle, HasClearShot: true, IsPartialOcclusion: false, PeekSide: 0);

        // Partial-occlusion 5x5 hitbox scan (monotonic col=0..4 left->right, row=0..4 low->high; center=(2,2)).
        // Picks the clear point deepest inside the exposed area (most clear neighbors, ties closest to center)
        // so bullets, pellets, and projectiles target exposed heads/legs/flanks instead of grazing cover edges.
        double invD = 1.0 / dist2D;
        double rx = toTarget.Y * invD;
        double ry = -toTarget.X * invD;
        double latMargin = profile.IsProjectile ? Math.Min(profile.ProjectileRadius * 0.4, targetRadius * 0.25) : 2.0;
        double latScale = Math.Max(0.0, targetRadius - latMargin);

        Span<bool> clearGrid = stackalloc bool[25];
        bool anyClear = false;

        for (int row = 0; row < 5; row++)
        {
            double candZ = target.Position.Z + targetHeight * AimGridZFracs[row];
            for (int col = 0; col < 5; col++)
            {
                if (row == 2 && col == 2)
                    continue; // Already tested center-mass above
                double lat = AimGridLatFracs[col] * latScale;
                Vec3D cand = new(target.Position.X + rx * lat, target.Position.Y + ry * lat, candZ);
                if (IsAimCandidateClear(world, player, target, muzzle, cand, profile))
                {
                    clearGrid[row * 5 + col] = true;
                    anyClear = true;
                }
            }
        }

        if (anyClear)
        {
            int bestCol = 2;
            int bestRow = 2;
            double bestCellScore = double.NegativeInfinity;
            for (int row = 0; row < 5; row++)
            {
                for (int col = 0; col < 5; col++)
                {
                    int idx = row * 5 + col;
                    if (!clearGrid[idx])
                        continue;

                    int clearNeighbors = 0;
                    if (col > 0 && clearGrid[idx - 1]) clearNeighbors++;
                    if (col < 4 && clearGrid[idx + 1]) clearNeighbors++;
                    if (row > 0 && clearGrid[idx - 5]) clearNeighbors++;
                    if (row < 4 && clearGrid[idx + 5]) clearNeighbors++;

                    double cellScore = clearNeighbors * 2.5 - Math.Abs(col - 2) * 0.65 - Math.Abs(row - 2) * 0.45;
                    if (cellScore > bestCellScore)
                    {
                        bestCellScore = cellScore;
                        bestCol = col;
                        bestRow = row;
                    }
                }
            }

            double bestLat = AimGridLatFracs[bestCol] * latScale;
            Vec3D bestPoint = new(
                target.Position.X + rx * bestLat,
                target.Position.Y + ry * bestLat,
                target.Position.Z + targetHeight * AimGridZFracs[bestRow]);
            return new AimSolution(bestPoint, muzzle, HasClearShot: true, IsPartialOcclusion: true, PeekSide: Math.Sign(bestCol - 2));
        }

        // Completely occluded from current muzzle: probe stepping +-28u laterally to discover which side opens a shot
        int peekSide = 0;
        double peekDist = 28.0;
        for (int side = -1; side <= 1; side += 2)
        {
            Vec3D peekMuzzle = new(muzzle.X + rx * (peekDist * side), muzzle.Y + ry * (peekDist * side), muzzle.Z);
            if (!IsGeometryRayClear(world, player, muzzle, peekMuzzle))
                continue;

            Vec3D headAim = new(target.Position.X, target.Position.Y, target.Position.Z + targetHeight * 0.78);
            Vec3D lowAim = new(target.Position.X, target.Position.Y, target.Position.Z + targetHeight * 0.30);
            if (IsAimCandidateClear(world, player, target, peekMuzzle, centerAim, profile) ||
                IsAimCandidateClear(world, player, target, peekMuzzle, headAim, profile) ||
                IsAimCandidateClear(world, player, target, peekMuzzle, lowAim, profile))
            {
                peekSide = side;
                break;
            }
        }

        return new AimSolution(centerAim, muzzle, HasClearShot: false, IsPartialOcclusion: true, PeekSide: peekSide);
    }

    private static bool IsAimCandidateClear(
        WorldBase world,
        Player player,
        Entity target,
        in Vec3D muzzle,
        in Vec3D candPoint,
        in WeaponFireProfile profile)
    {
        Vec3D entry = candPoint;
        if (target.BoxIntersects(muzzle, candPoint, ref entry))
        {
            Vec3D toEntry = entry - muzzle;
            double len = toEntry.Length();
            if (len <= 2.0)
                return true;
            double pull = Math.Min(0.75, len * 0.25);
            entry = muzzle + toEntry * ((len - pull) / len);
        }

        if (!IsGeometryRayClear(world, player, muzzle, entry))
            return false;

        if (!profile.IsProjectile)
            return true;

        double dx = entry.X - muzzle.X;
        double dy = entry.Y - muzzle.Y;
        double d2D = Math.Sqrt(dx * dx + dy * dy);
        if (d2D <= 18.0)
            return true;

        // Horizontal projectile corridor whiskers (left & right of projectile radius)
        double sideClear = Math.Min(profile.ProjectileRadius - 1.0, Math.Min(11.0, player.Radius - 3.0));
        if (sideClear >= 3.0)
        {
            double invD = 1.0 / d2D;
            double rx = dy * invD;
            double ry = -dx * invD;
            for (int side = -1; side <= 1; side += 2)
            {
                Vec3D sideStart = new(muzzle.X + rx * (sideClear * side), muzzle.Y + ry * (sideClear * side), muzzle.Z);
                Vec3D sideEnd = new(entry.X + rx * (sideClear * side), entry.Y + ry * (sideClear * side), entry.Z);
                if (!IsGeometryRayClear(world, player, muzzle, sideStart) ||
                    !IsGeometryRayClear(world, player, sideStart, sideEnd))
                {
                    return false;
                }
            }
        }

        // Vertical projectile corridor whiskers (stopped 4u before target so target's own floor/ceiling doesn't false-block)
        double halfH = Math.Max(0.0, profile.ProjectileHalfHeight - 1.0);
        if (halfH >= 1.5 && d2D > 24.0)
        {
            double frac = (d2D - 4.0) / d2D;
            Vec3D corrEnd = muzzle + (entry - muzzle) * frac;
            Vec3D botStart = new(muzzle.X, muzzle.Y, muzzle.Z - halfH);
            Vec3D botEnd = new(corrEnd.X, corrEnd.Y, corrEnd.Z - halfH);
            Vec3D topStart = new(muzzle.X, muzzle.Y, muzzle.Z + halfH);
            Vec3D topEnd = new(corrEnd.X, corrEnd.Y, corrEnd.Z + halfH);
            if (!IsGeometryRayClear(world, player, botStart, botEnd) ||
                !IsGeometryRayClear(world, player, topStart, topEnd))
            {
                return false;
            }
        }

        if (profile.IsExplosive && IsExplosiveBarrelBlockingShot(world, muzzle.XY, entry.XY, maxSelfHarmDist: 148.0, profile.ProjectileRadius))
            return false;

        return true;
    }

    private static bool IsGeometryRayClear(WorldBase world, Player player, in Vec3D start, in Vec3D end)
    {
        double dx = end.X - start.X;
        double dy = end.Y - start.Y;
        double dist2D = Math.Sqrt(dx * dx + dy * dy);
        if (dist2D < 1.0)
            return true;

        double angle = Math.Atan2(dy, dx);
        double tanPitch = (end.Z - start.Z) / dist2D;
        double pitch = Math.Atan(tanPitch);
        Vec3D intersect = Vec3D.Zero;
        var bi = world.FireHitScan(player, start, end, angle, pitch, dist2D,
            Constants.HitscanTestDamage,
            HitScanOptions.PassThroughEntities | HitScanOptions.NoIgnoreSky,
            tanPitch, ref intersect, out var hitSector, out var hitPlane3D);
        if (hitSector != null || hitPlane3D != null)
            return false;
        if (bi.HasValue && bi.Value.GetIndex(out _) == IntersectType.Line)
            return false;
        return true;
    }

    private static bool IsExplosiveBarrelBlockingShot(WorldBase world, Vec2D start, Vec2D end, double maxSelfHarmDist, double projRadius)
    {
        Vec2D seg = end - start;
        double lenSq = seg.X * seg.X + seg.Y * seg.Y;
        if (lenSq < 1.0)
            return false;
        double maxDistSq = maxSelfHarmDist * maxSelfHarmDist;

        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || e.IsDead() || !e.Flags.Shootable() || e.Flags.CountKill() || e.IsPlayer)
                continue;
            if (!e.Definition.Name.Contains("Barrel", StringComparison.OrdinalIgnoreCase))
                continue;
            if (start.DistanceSquared(e.Position.XY) > maxDistSq)
                continue;

            Vec2D rel = e.Position.XY - start;
            double t = Math.Clamp((rel.X * seg.X + rel.Y * seg.Y) / lenSq, 0.0, 1.0);
            Vec2D closest = new(start.X + seg.X * t, start.Y + seg.Y * t);
            double hitRad = e.Radius + projRadius + 4.0;
            if (closest.DistanceSquared(e.Position.XY) <= hitRad * hitRad)
                return true;
        }
        return false;
    }

    private static Vec2D ComputeProjectileDodge(WorldBase world, Player player)
    {
        Vec2D pPos = player.Position.XY;
        double bestTti = 1.1;
        Vec2D bestDodge = Vec2D.Zero;

        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || !e.Flags.Missile() || ReferenceEquals(e.Owner(), player))
                continue;

            Vec2D rel = pPos - e.Position.XY;
            double distSq = rel.X * rel.X + rel.Y * rel.Y;
            if (distSq > 540.0 * 540.0 || distSq < 1.0)
                continue;

            Vec2D vel = e.Velocity.XY;
            double speedSq = vel.X * vel.X + vel.Y * vel.Y;
            if (speedSq < 4.0)
                continue;

            // Project player onto projectile ray: t in ticks
            double tTicks = (rel.X * vel.X + rel.Y * vel.Y) / speedSq;
            if (tTicks <= 0.0 || tTicks > 38.0)
                continue;

            double tSec = tTicks / 35.0;
            if (tSec >= bestTti)
                continue;

            Vec2D closest = new(e.Position.X + vel.X * tTicks, e.Position.Y + vel.Y * tTicks);
            Vec2D perp = pPos - closest;
            double missDist = perp.Length();
            double dangerRadius = player.Radius + e.Radius + 34.0;
            if (missDist > dangerRadius)
                continue;

            bestTti = tSec;
            double speed = Math.Sqrt(speedSq);
            // Perpendicular unit vector pointing away from projectile line
            Vec2D leftPerp = new(-vel.Y / speed, vel.X / speed);
            double side = (rel.X * leftPerp.X + rel.Y * leftPerp.Y) >= 0.0 ? 1.0 : -1.0;
            bestDodge = new Vec2D(leftPerp.X * side, leftPerp.Y * side);
        }

        return bestDodge;
    }

    private Entity? FindOpportunisticPickup(WorldBase world, Player player)
    {
        bool rushingLoweringKey = m_rushingTimedKey;
        bool headingToExit = m_currentGoalType == "exit";
        bool needHealth = player.Health < ((rushingLoweringKey || headingToExit) ? 35 : 75);
        bool needArmor = !rushingLoweringKey && !headingToExit && player.Armor < 50;
        bool needAmmo = !rushingLoweringKey && !headingToExit && (IsMeleeWeapon(player.Weapon) || CountRangedAmmoShots(world, player) < 25);
        Entity? best = null;
        double bestDistSq = (needAmmo ? 300.0 : 240.0) * (needAmmo ? 300.0 : 240.0);
        Vec2D pPos = player.Position.XY;

        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || !e.Flags.Special() || e.IsPlayer)
                continue;
            if (m_skipEntityUntilTick.TryGetValue(e.Id, out int skipUntil) && world.Gametick < skipUntil)
                continue;
            if (IsInAvoidZone(e.Position.XY, world.Gametick))
                continue;

            bool want = false;
            double maxRangeSq = 240.0 * 240.0;
            var def = e.Definition;
            if (def.IsType(Inventory.KeyClassName))
                want = !player.Inventory.HasItem(def);
            else if (!rushingLoweringKey && !headingToExit && def.IsType(Inventory.WeaponClassName))
                want = !player.Inventory.Weapons.OwnsWeapon(def) || needAmmo;
            else if (needHealth && def.IsType(Inventory.HealthClassName))
                want = true;
            else if (needArmor && def.IsType(Inventory.ArmorClassName))
                want = true;
            else if (needAmmo && def.IsType(Inventory.AmmoClassName) && MatchesOwnedWeaponAmmo(player, def))
            {
                want = true;
                maxRangeSq = 300.0 * 300.0;
            }

            if (!want)
                continue;

            // Never chase pickups on unsteppable pedestals (>24u up), off high balconies (>24u down),
            // behind impassable windows/railings/doors, or across unreachable sectors!
            double dz = e.Position.Z - player.Position.Z;
            if (Math.Abs(dz) > MaxStepUpHeight)
                continue;

            if (m_currentStamp > 0)
            {
                int ssId = world.ToSubsector(e.Position.X, e.Position.Y).Id;
                if ((uint)ssId >= (uint)m_visitStamp.Length || m_visitStamp[ssId] != m_currentStamp)
                    continue;
            }

            double distSq = pPos.DistanceSquared(e.Position.XY);
            if (distSq < maxRangeSq && distSq < bestDistSq && world.CheckLineOfSight(player, e) &&
                (def.IsType(Inventory.KeyClassName) || !IsNearExplosiveBarrel(world, e.Position.XY, 96.0)) &&
                IsSegmentClearOfBarriers(world, player, pPos, e.Position.XY, player.Position.Z, player.Radius - 1.0, null, avoidDropOff: true))
            {
                bestDistSq = distSq;
                best = e;
            }
        }

        return best;
    }

    private static bool MatchesOwnedWeaponAmmo(Player player, Helion.World.Entities.Definition.EntityDefinition pickupDef)
    {
        var owned = player.Inventory.Weapons.GetOwnedWeapons();
        for (int i = 0; i < owned.Count; i++)
        {
            string ammoType = owned[i].Definition.Properties.Weapons.AmmoType;
            if (!string.IsNullOrEmpty(ammoType) && pickupDef.IsType(ammoType))
                return true;
        }
        return false;
    }

    private static bool TryResolveStateJumpTarget(
        EntityDefinition def,
        EntityFrame currentFrame,
        FrameArgs args,
        int stateArgIndex,
        int totalFrames,
        out int targetIdx)
    {
        targetIdx = -1;
        if ((uint)stateArgIndex >= (uint)args.Count)
            return false;

        object raw = args.Values[stateArgIndex];
        if (raw is int relOffset)
        {
            int target = currentFrame.MasterFrameIndex + relOffset;
            if ((uint)target < (uint)totalFrames)
            {
                targetIdx = target;
                return true;
            }
            return false;
        }

        string str = args.GetString(stateArgIndex).Trim();
        if (string.IsNullOrEmpty(str))
            return false;

        if (int.TryParse(str, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int parsedOffset))
        {
            int target = currentFrame.MasterFrameIndex + parsedOffset;
            if ((uint)target < (uint)totalFrames)
            {
                targetIdx = target;
                return true;
            }
            return false;
        }

        if (def.States.Labels.TryGetValue(str, out int exactIdx))
        {
            targetIdx = exactIdx;
            return true;
        }

        foreach (var kv in def.States.Labels)
        {
            if (kv.Key.Equals(str, StringComparison.OrdinalIgnoreCase))
            {
                targetIdx = kv.Value;
                return true;
            }
        }
        return false;
    }

    private static bool IsWeaponAmmoNameMatch(string itemName, string weaponAmmoType, EntityDefinition? weaponAmmoDef)
    {
        if (string.IsNullOrEmpty(itemName) || string.IsNullOrEmpty(weaponAmmoType))
            return false;
        if (itemName.Equals(weaponAmmoType, StringComparison.OrdinalIgnoreCase))
            return true;
        return weaponAmmoDef != null && weaponAmmoDef.IsType(itemName);
    }

    private static WeaponStateEval EvaluateWeaponFireState(WorldBase world, Player player, Weapon weapon, bool altFire)
    {
        var def = weapon.Definition;
        string startLabel = altFire ? Constants.FrameStates.AltFire : Constants.FrameStates.Fire;
        if (!def.States.Labels.TryGetValue(startLabel, out int idx))
            return default;

        var frames = world.ArchiveCollection.EntityFrameTable.Frames;
        var props = def.Properties.Weapons;
        string ammoType = altFire
            ? (!string.IsNullOrEmpty(props.AmmoType2) ? props.AmmoType2 : props.AmmoType)
            : props.AmmoType;
        EntityDefinition? ammoDef = altFire ? (weapon.AmmoDefinition2 ?? weapon.AmmoDefinition) : weapon.AmmoDefinition;
        int baseAmmoUse = Math.Max(0, altFire ? props.AmmoUse2 : props.AmmoUse);
        int effectiveAmmoCost = baseAmmoUse;
        bool infiniteAmmo = player.Inventory.IsPowerupActive(PowerupType.InfiniteAmmo);
        bool hasUpgradeBranch = false;
        bool hasFired = false;
        bool isChargeRelease = false;
        bool isExplosive = false;
        bool isDefensive = false;
        bool followedChargeRelease = false;
        int readyIdx = def.States.Labels.TryGetValue(Constants.FrameStates.Ready, out int rIdx) ? rIdx : -1;

        for (int step = 0; step < 96 && (uint)idx < (uint)frames.Count; step++)
        {
            var frame = frames[idx];
            var fn = frame.ActionFunction;

            if (frame.ScriptAction != null)
            {
                hasFired = true;
                break;
            }

            if (fn != null)
            {
                if (fn == s_fnJumpIf && frame.Args.Count >= 2)
                {
                    string expr = frame.Args.GetString(0);
                    if (!expr.Contains("random", StringComparison.OrdinalIgnoreCase) &&
                        frame.Args.EvalBool(0, player, false) &&
                        TryResolveStateJumpTarget(def, frame, frame.Args, 1, frames.Count, out int jmpIdx))
                    {
                        if (!hasFired &&
                            (expr.Contains("CountInv", StringComparison.OrdinalIgnoreCase) ||
                             expr.Contains("CheckInventory", StringComparison.OrdinalIgnoreCase)) &&
                            (string.IsNullOrEmpty(ammoType) || !expr.Contains(ammoType, StringComparison.OrdinalIgnoreCase)))
                        {
                            hasUpgradeBranch = true;
                        }
                        idx = jmpIdx;
                        continue;
                    }
                }
                else if (fn == s_fnJumpIfInventory && frame.Args.Count >= 3)
                {
                    string itemName = frame.Args.GetString(0);
                    int reqAmt = frame.Args.EvalInt(1, player, 1);
                    int owned = player.Inventory.CheckInventory(itemName);
                    bool match;
                    if (reqAmt == 0)
                    {
                        var itemDef = world.EntityManager.DefinitionComposer.GetAmmoDefinition(itemName)
                            ?? world.EntityManager.DefinitionComposer.GetByName(itemName);
                        int max = itemDef != null && itemDef.IsType(Inventory.AmmoClassName)
                            ? player.GetAmmoCapacity(itemDef)
                            : (itemDef?.Properties.Inventory.MaxAmount ?? 1);
                        match = owned >= Math.Max(1, max);
                    }
                    else
                    {
                        match = owned >= reqAmt;
                    }

                    bool isAmmoCheck = IsWeaponAmmoNameMatch(itemName, ammoType, ammoDef);
                    if (isAmmoCheck && reqAmt > effectiveAmmoCost && !match)
                        effectiveAmmoCost = reqAmt;

                    if (match && TryResolveStateJumpTarget(def, frame, frame.Args, 2, frames.Count, out int jmpIdx))
                    {
                        if (!hasFired && !isAmmoCheck)
                            hasUpgradeBranch = true;
                        idx = jmpIdx;
                        continue;
                    }
                }
                else if (fn == s_fnJumpIfNoAmmo && frame.Args.Count >= 1)
                {
                    if (!player.Inventory.CheckAmmo(weapon, altFire) &&
                        TryResolveStateJumpTarget(def, frame, frame.Args, 0, frames.Count, out int jmpIdx))
                    {
                        idx = jmpIdx;
                        continue;
                    }
                }
                else if (fn == s_fnJump && frame.Args.Count == 2)
                {
                    int chance = frame.Args.EvalInt(0, player, 0);
                    if (chance >= 256 && TryResolveStateJumpTarget(def, frame, frame.Args, 1, frames.Count, out int jmpIdx))
                    {
                        idx = jmpIdx;
                        continue;
                    }
                }
                else if (fn == s_fnSelectWeapon || fn == s_fnLower)
                {
                    if (!hasFired)
                    {
                        return new WeaponStateEval(
                            CanFire: false,
                            EffectiveAmmoCost: effectiveAmmoCost,
                            HasActiveUpgradeBranch: hasUpgradeBranch,
                            FailedDueToAmmoPrint: false,
                            FailedDueToLocked: false,
                            FailedDueToSwitch: true,
                            IsChargeRelease: isChargeRelease,
                            IsExplosive: isExplosive,
                            IsDefensive: isDefensive);
                    }
                    break;
                }
                else if (fn == s_fnPrint || fn == s_fnPrintBold)
                {
                    if (!hasFired)
                    {
                        string msg = frame.Args.Count > 0 ? frame.Args.GetString(0) : string.Empty;
                        bool ammoMsg = msg.Contains("ammo", StringComparison.OrdinalIgnoreCase) ||
                                       msg.Contains("insufficient", StringComparison.OrdinalIgnoreCase);
                        bool lockMsg = msg.Contains("not unlocked", StringComparison.OrdinalIgnoreCase) ||
                                       msg.Contains("not available", StringComparison.OrdinalIgnoreCase) ||
                                       msg.Contains("not purchased", StringComparison.OrdinalIgnoreCase);
                        bool alreadyMsg = msg.Contains("already", StringComparison.OrdinalIgnoreCase);
                        if (ammoMsg || lockMsg || alreadyMsg)
                        {
                            return new WeaponStateEval(
                                CanFire: false,
                                EffectiveAmmoCost: effectiveAmmoCost,
                                HasActiveUpgradeBranch: hasUpgradeBranch,
                                FailedDueToAmmoPrint: ammoMsg,
                                FailedDueToLocked: lockMsg,
                                FailedDueToSwitch: false,
                                IsChargeRelease: isChargeRelease,
                                IsExplosive: isExplosive,
                                IsDefensive: isDefensive);
                        }
                    }
                }
                else if (fn == s_fnTakeInventory && frame.Args.Count >= 2)
                {
                    string itemName = frame.Args.GetString(0);
                    int takeAmt = frame.Args.EvalInt(1, player, 0);
                    if (takeAmt > 0 && IsWeaponAmmoNameMatch(itemName, ammoType, ammoDef) && takeAmt > effectiveAmmoCost)
                        effectiveAmmoCost = takeAmt;
                }
                else if (fn == s_fnGiveInventory && frame.Args.Count >= 1)
                {
                    string itemName = frame.Args.GetString(0);
                    if (altFire && (itemName.Contains("Shield", StringComparison.OrdinalIgnoreCase) ||
                                    itemName.Contains("Block", StringComparison.OrdinalIgnoreCase)))
                    {
                        isDefensive = true;
                        hasFired = true;
                    }
                }
                else if (fn == s_fnFirePistol || fn == s_fnFireShotgun || fn == s_fnFireShotgun2 ||
                         fn == s_fnFireCGun || fn == s_fnFireBullets || fn == s_fnFireAssaultGun ||
                         fn == s_fnRailAttack || fn == s_fnFireRailGun ||
                         fn == s_fnPunch || fn == s_fnCustomPunch || fn == s_fnSaw)
                {
                    hasFired = true;
                }
                else if (fn == s_fnFireMissile || fn == s_fnFireBfg || fn == s_fnFireOldBfg || fn == s_fnFireStGrenade)
                {
                    hasFired = true;
                    isExplosive = true;
                }
                else if (fn == s_fnFirePlasma)
                {
                    hasFired = true;
                }
                else if (fn == s_fnFireCustomMissile && frame.Args.Count > 0)
                {
                    hasFired = true;
                    string missileType = frame.Args.GetString(0);
                    var projDef = world.EntityManager.DefinitionComposer.GetByName(missileType);
                    if (projDef != null &&
                        ((projDef.Properties.ExplosionDamage ?? 0) > 0 ||
                         ProjectileHasExplodeState(projDef, frames) ||
                         missileType.Contains("Grenade", StringComparison.OrdinalIgnoreCase) ||
                         missileType.Contains("Nade", StringComparison.OrdinalIgnoreCase) ||
                         missileType.Contains("Nuke", StringComparison.OrdinalIgnoreCase) ||
                         missileType.Contains("Rocket", StringComparison.OrdinalIgnoreCase) ||
                         missileType.Contains("Cluster", StringComparison.OrdinalIgnoreCase)))
                    {
                        isExplosive = true;
                    }
                }
                else if (fn == s_fnDecorateAnon && frame.Args.Count > 0)
                {
                    string code = frame.Args.GetString(0);
                    if (code.Contains("A_Fire", StringComparison.OrdinalIgnoreCase) ||
                        code.Contains("A_Rail", StringComparison.OrdinalIgnoreCase) ||
                        code.Contains("A_CustomPunch", StringComparison.OrdinalIgnoreCase) ||
                        code.Contains("A_Saw", StringComparison.OrdinalIgnoreCase) ||
                        code.Contains("A_Explode", StringComparison.OrdinalIgnoreCase))
                    {
                        hasFired = true;
                        if (code.Contains("Nuke", StringComparison.OrdinalIgnoreCase) ||
                            code.Contains("Grenade", StringComparison.OrdinalIgnoreCase) ||
                            code.Contains("Nade", StringComparison.OrdinalIgnoreCase) ||
                            code.Contains("Rocket", StringComparison.OrdinalIgnoreCase) ||
                            code.Contains("CryoShot", StringComparison.OrdinalIgnoreCase))
                        {
                            isExplosive = true;
                        }
                    }
                }
                else if (fn == s_fnReFire && altFire && !hasFired && !followedChargeRelease)
                {
                    // Charge-release AltFire (e.g. CryoBow AltFire -> AltHold -> Charge -> Release1..4):
                    // validate the charged Release1 (or Release) state's ammo guard before committing to charge!
                    if (def.States.Labels.TryGetValue("Release1", out int rel1Idx))
                    {
                        isChargeRelease = true;
                        followedChargeRelease = true;
                        idx = rel1Idx;
                        continue;
                    }
                    if (def.States.Labels.TryGetValue("Release", out int relIdx))
                    {
                        isChargeRelease = true;
                        followedChargeRelease = true;
                        idx = relIdx;
                        continue;
                    }
                }
                else if (fn == s_fnWeaponReady && !hasFired)
                {
                    int wrfFlags = frame.Args.Count > 0 ? frame.Args.EvalInt(0, player, 0) : 0;
                    // Plain idle A_WeaponReady(0) before any firing action means the state aborted back to Ready
                    if (wrfFlags == 0)
                        break;
                }
            }

            if (hasFired && (effectiveAmmoCost > 0 || step >= 10))
                break;

            int next = frame.NextFrameIndex;
            if (next <= 0 || next == idx || (readyIdx >= 0 && next == readyIdx))
                break;
            idx = next;
        }

        if (!hasFired)
        {
            return new WeaponStateEval(
                CanFire: false,
                EffectiveAmmoCost: effectiveAmmoCost,
                HasActiveUpgradeBranch: hasUpgradeBranch,
                FailedDueToAmmoPrint: false,
                FailedDueToLocked: false,
                FailedDueToSwitch: false,
                IsChargeRelease: isChargeRelease,
                IsExplosive: isExplosive,
                IsDefensive: isDefensive);
        }

        // For AltFire, enforce that the player has enough ammo for the active branch's A_TakeInventory cost
        // (e.g. Chaingun 10Rn burst needing 10 Clip, SSG 12-Shell needing 8 Shells, Argent Rail needing 20 Cells).
        if (altFire && !infiniteAmmo && !string.IsNullOrEmpty(ammoType) &&
            effectiveAmmoCost > 0 && player.Inventory.Amount(ammoType) < effectiveAmmoCost)
        {
            return new WeaponStateEval(
                CanFire: false,
                EffectiveAmmoCost: effectiveAmmoCost,
                HasActiveUpgradeBranch: hasUpgradeBranch,
                FailedDueToAmmoPrint: true,
                FailedDueToLocked: false,
                FailedDueToSwitch: false,
                IsChargeRelease: isChargeRelease,
                IsExplosive: isExplosive,
                IsDefensive: isDefensive);
        }

        return new WeaponStateEval(
            CanFire: true,
            EffectiveAmmoCost: Math.Max(effectiveAmmoCost, baseAmmoUse),
            HasActiveUpgradeBranch: hasUpgradeBranch,
            FailedDueToAmmoPrint: false,
            FailedDueToLocked: false,
            FailedDueToSwitch: false,
            IsChargeRelease: isChargeRelease,
            IsExplosive: isExplosive,
            IsDefensive: isDefensive);
    }

    private static bool HasUsableWeaponAmmo(WorldBase world, Player player, Weapon w)
    {
        var eval = EvaluateWeaponFireState(world, player, w, altFire: false);
        return HasUsableWeaponAmmo(world, player, w, eval);
    }

    private static bool HasUsableWeaponAmmo(WorldBase world, Player player, Weapon w, in WeaponStateEval fireEval)
    {
        if (!player.Inventory.CheckAmmo(w))
            return false;

        if (!IsMeleeWeapon(w))
        {
            // Live pre-shot state check catches mod weapons with AmmoUse==0 that abort/switch/click when
            // ammo is below their true per-shot cost (e.g. CryoBow needing >= 10 Cells or 25 in Cluster mode!).
            if (!fireEval.CanFire)
                return false;

            string ammoType = w.Definition.Properties.Weapons.AmmoType;
            if (!string.IsNullOrEmpty(ammoType) &&
                !player.Inventory.IsPowerupActive(PowerupType.InfiniteAmmo) &&
                player.Inventory.Amount(ammoType) <= 0)
            {
                return false;
            }
        }

        return true;
    }

    private static int CountRangedAmmoShots(WorldBase world, Player player)
    {
        if (player.Inventory.IsPowerupActive(PowerupType.InfiniteAmmo))
            return 999;

        int totalShots = 0;
        var owned = player.Inventory.Weapons.GetOwnedWeapons();
        for (int i = 0; i < owned.Count; i++)
        {
            var w = owned[i];
            if (IsMeleeWeapon(w))
                continue;

            var eval = EvaluateWeaponFireState(world, player, w, altFire: false);
            if (!HasUsableWeaponAmmo(world, player, w, eval))
                continue;

            string ammoType = w.Definition.Properties.Weapons.AmmoType;
            if (string.IsNullOrEmpty(ammoType))
                continue;

            int amt = player.Inventory.Amount(ammoType);
            int use = Math.Max(1, Math.Max(w.Definition.Properties.Weapons.AmmoUse, eval.EffectiveAmmoCost));
            totalShots += amt / use;
        }
        return totalShots;
    }

    private static int CountTotalCarriedAmmo(Player player)
    {
        int total = 0;
        var items = player.Inventory.GetInventoryItems();
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].Amount > 0 && items[i].Definition.IsType(Inventory.AmmoClassName))
                total += items[i].Amount;
        }
        return total;
    }

    private void TrySelectBestWeapon(
        WorldBase world,
        Player player,
        Entity? combatTarget,
        TickCommand cmd,
        int gametick,
        bool urgentSwitch)
    {
        if (player.PendingWeapon != null)
            return;

        // Never switch away from a slotless script-controlled weapon (e.g. glory-kill finisher / cutscene weapon)
        if (player.Weapon != null && player.Inventory.Weapons.GetWeaponSlot(player.Weapon.Definition).Slot < 0)
            return;

        double targetDist = combatTarget != null ? player.Position.XY.Distance(combatTarget.Position.XY) : 320.0;
        bool closeSameElev = combatTarget != null && targetDist <= 145.0 &&
                             Math.Abs(combatTarget.Position.Z - player.Position.Z) <= MaxStepUpHeight;
        int rangedShots = CountRangedAmmoShots(world, player);
        bool nearBarrel = IsNearExplosiveBarrel(world, player.Position.XY, 140.0);
        var owned = player.Inventory.Weapons.GetOwnedWeapons();
        Weapon? best = null;
        int bestPriority = int.MinValue;
        WeaponSlot bestWeaponSlot = new(-1, -1);
        int curPriority = int.MinValue;

        for (int i = 0; i < owned.Count; i++)
        {
            var w = owned[i];
            if (!player.Inventory.Weapons.CanSelectWeapon(w))
                continue;

            var fireEval = EvaluateWeaponFireState(world, player, w, altFire: false);
            if (!HasUsableWeaponAmmo(world, player, w, fireEval))
                continue;

            var slotInfo = player.Inventory.Weapons.GetWeaponSlot(w.Definition);
            int slot = slotInfo.Slot;
            if (slot < 1 || slot > 10)
                continue;

            WeaponStateEval altEval = w.HasAltFire && !IsMeleeWeapon(w) && player.Inventory.CheckAmmo(w, altFire: true)
                ? EvaluateWeaponFireState(world, player, w, altFire: true)
                : default;
            WeaponFireProfile profile = IsMeleeWeapon(w) ? default : GetWeaponFireProfile(world, w);
            bool isCurrent = ReferenceEquals(w, player.Weapon);

            int priority = ScoreWeaponPriority(
                player, w, slot, slotInfo.SubSlot, targetDist, combatTarget,
                closeSameElev, rangedShots, nearBarrel, fireEval, altEval, profile, isCurrent);
            if (isCurrent)
                curPriority = priority;

            if (priority > bestPriority)
            {
                bestPriority = priority;
                best = w;
                bestWeaponSlot = slotInfo;
            }
        }

        if (best == null || player.Weapon == null || ReferenceEquals(best, player.Weapon))
            return;

        // Switch immediately when the current weapon is unusable or melee-with-ranged-available;
        // otherwise require a clear situational score advantage to keep combat smooth without weapon thrashing.
        bool shouldSwitch = urgentSwitch || curPriority == int.MinValue || bestPriority >= curPriority + 24;
        if (!shouldSwitch)
            return;

        if (EmitWeaponSwitchCommand(player, bestWeaponSlot, cmd))
            m_lastWeaponSwitchTick = gametick;
    }

    private static bool EmitWeaponSwitchCommand(Player player, WeaponSlot targetSlot, TickCommand cmd)
    {
        var weapons = player.Inventory.Weapons;

        // 1. Prefer direct WeaponSlot1..7 ONLY when Helion's slot key lands directly on the exact target subslot
        //    (avoids bouncing through an unusable higher subslot like dry CryoBow when aiming for BloxPlasmaRifle!).
        if (targetSlot.Slot >= 1 && targetSlot.Slot <= 7)
        {
            bool directSlotMatch = player.WeaponSlot == targetSlot.Slot
                ? weapons.GetNextSubSlot(player) == targetSlot
                : weapons.GetBestSubSlot(targetSlot.Slot) == targetSlot.SubSlot;
            if (directSlotMatch)
            {
                TickCommands slotCmd = targetSlot.Slot switch
                {
                    1 => TickCommands.WeaponSlot1,
                    2 => TickCommands.WeaponSlot2,
                    3 => TickCommands.WeaponSlot3,
                    4 => TickCommands.WeaponSlot4,
                    5 => TickCommands.WeaponSlot5,
                    6 => TickCommands.WeaponSlot6,
                    7 => TickCommands.WeaponSlot7,
                    _ => TickCommands.None,
                };
                if (slotCmd != TickCommands.None)
                {
                    cmd.Add(slotCmd);
                    return true;
                }
            }
        }

        // 2. Direct single-tick WeaponScroll for non-top subslots (e.g. BloxPlasmaRifle under CryoBow,
        //    PerkShotgun under PerkSuperShotgun) and high slots (e.g. Slot 8 Crucible / SentinelHammer)!
        int ownedCount = weapons.GetOwnedWeapons().Count;
        for (int step = 1; step < ownedCount; step++)
        {
            if (weapons.GetNextSlot(player, step) == targetSlot)
            {
                cmd.WeaponScroll = step;
                return true;
            }
            if (weapons.GetNextSlot(player, -step) == targetSlot)
            {
                cmd.WeaponScroll = -step;
                return true;
            }
        }

        // 3. Fallback single-step NextWeapon if slot table could not resolve exact scroll delta
        cmd.Add(TickCommands.NextWeapon);
        return true;
    }

    private int ScoreWeaponPriority(
        Player player,
        Weapon w,
        int slot,
        int subSlot,
        double targetDist,
        Entity? combatTarget,
        bool closeSameElev,
        int rangedShots,
        bool nearBarrel,
        in WeaponStateEval fireEval,
        in WeaponStateEval altEval,
        in WeaponFireProfile profile,
        bool isCurrent)
    {
        if (IsMeleeWeapon(w))
        {
            // High-reach melee superweapons (e.g. Crucible MeleeRange >= 100) shine at close range against tough foes
            if (w.Definition.Properties.MeleeRange >= 100.0)
                return (closeSameElev && combatTarget != null && combatTarget.Health >= 150) ? 700 : 190;

            string meleeAmmo = w.Definition.Properties.Weapons.AmmoType;
            bool hasFuel = !string.IsNullOrEmpty(meleeAmmo) && player.Inventory.Amount(meleeAmmo) > 0;
            // Fuel-fed chainsaw when critically low on ranged ammo: saw a close enemy to drop ammo refills!
            if (hasFuel && rangedShots <= 12 && closeSameElev)
                return 640;
            if (hasFuel && closeSameElev && fireEval.HasActiveUpgradeBranch && combatTarget != null && combatTarget.Health <= 140)
                return 520;
            if (hasFuel)
                return 160;
            if (w.Definition.Flags.WeaponMeleeWeapon() && subSlot > 0)
                return 130;
            return 100 + subSlot * 15;
        }

        int targetHp = combatTarget?.Health ?? 120;
        bool safeElevForRocket = combatTarget == null || Math.Abs(combatTarget.Position.Z - player.Position.Z) <= 128.0 || targetDist > 380.0;
        bool safeSplash = !nearBarrel && targetDist >= 210.0;
        bool isHeavyPerShot = fireEval.EffectiveAmmoCost >= 5;
        bool isExplosive = profile.IsExplosive || fireEval.IsExplosive;

        int score;
        switch (slot)
        {
            case 7: // Superweapons (BFG9000): save for tough enemies / groups at safe range
                score = (safeSplash && combatTarget != null && targetHp >= 240) ? 685
                    : (safeSplash && combatTarget != null && targetHp >= 150) ? 635
                    : 65;
                break;

            case 6: // Energy weapons: fast rapid plasma (low cost) vs heavy cryo/rail bolts (high per-shot cost)
                if (isHeavyPerShot)
                {
                    if (isExplosive && targetDist < 180.0)
                        score = 480; // Avoid wasting slow heavy splash bolts point-blank when SSG/Plasma/Chaingun shred faster
                    else if (combatTarget != null && targetHp < 85 && targetDist < 340.0)
                        score = 505; // Don't burn 10-25 cells per shot on weak trash at close-mid range
                    else if (targetDist >= 340.0)
                        score = 620; // Fast high-impact bolt excels at long range!
                    else
                        score = 600;
                }
                else
                {
                    // Rapid-fire Plasma Rifle: strong at close-mid range and versatile everywhere
                    score = targetDist < 340.0 ? 610 : 595;
                }
                break;

            case 5: // Rocket Launcher: excels at mid-long range against tough/medium foes when splash-safe
                if (!safeSplash || !safeElevForRocket)
                    score = 50;
                else if (combatTarget != null && targetHp >= 140 && targetDist >= 240.0)
                    score = 625;
                else if (targetDist >= 260.0)
                    score = 595;
                else
                    score = 525;
                break;

            case 4: // Chaingun / Rapid Hitscan: strong at mid-long range & hitscan stagger
                score = targetDist >= 340.0 ? 625 : 605;
                break;

            case 3: // Shotguns: SSG (subSlot > 0) dominates close range; Pump Shotgun (subSlot == 0) shines vs light/mid foes or when upgraded!
                if (subSlot > 0)
                {
                    score = targetDist <= 220.0 ? 635
                        : targetDist <= 340.0 ? 595
                        : 485;
                }
                else
                {
                    score = (targetDist >= 240.0 && targetDist <= 440.0 && targetHp <= 220) ? 580
                        : targetDist <= 220.0 ? 555
                        : 560;
                }
                break;

            case 2: // Sidearms (DualPistol / Upgraded AP Pistol): great ammo-saver vs weak enemies
                score = 330 + subSlot * 45;
                if (fireEval.HasActiveUpgradeBranch && combatTarget != null && targetHp <= 70 && targetDist >= 160.0)
                    score += 170;
                break;

            case 1:
                score = 110 + subSlot * 15;
                break;

            default:
                score = 220;
                break;
        }

        // Reward actively upgraded weapons (primary/ammo upgrades & unlocked upgraded AltFires!)
        if (fireEval.HasActiveUpgradeBranch)
            score += 36;
        if (altEval.CanFire && altEval.HasActiveUpgradeBranch)
            score += 24;

        // Ammo balance: favor well-stocked pools and conserve nearly-empty pools so the bot naturally uses all ammo types!
        string ammoType = w.Definition.Properties.Weapons.AmmoType;
        if (!string.IsNullOrEmpty(ammoType) && !player.Inventory.IsPowerupActive(PowerupType.InfiniteAmmo))
        {
            int amt = player.Inventory.Amount(ammoType);
            int cost = Math.Max(1, Math.Max(w.Definition.Properties.Weapons.AmmoUse, fireEval.EffectiveAmmoCost));
            int shotsLeft = amt / cost;
            int cap = w.AmmoDefinition != null ? Math.Max(1, player.GetAmmoCapacity(w.AmmoDefinition)) : 100;
            double ammoPct = (double)amt / cap;

            if (slot != 7)
            {
                if (shotsLeft <= 2)
                    score -= 65;
                else if (ammoPct >= 0.60)
                    score += 26;
                else if (ammoPct < 0.18)
                    score -= 28;
            }
        }

        // Smooth hysteresis + gentle interchangeable rotation:
        // Stay steady on the current weapon for ~4.5s of combat, then gently relax stickiness (capped at -32)
        // so peer high-tier / upgraded weapons take turns across encounters without ever downgrading to weak base guns!
        if (isCurrent)
        {
            if (m_weaponContinuousUseTicks < 157)
                score += 18;
            else
                score -= Math.Min(32, (m_weaponContinuousUseTicks - 157) / 6);
        }

        return score;
    }

    private static bool IsSemiAutoWeapon(Weapon? weapon)
    {
        if (weapon == null)
            return false;
        return weapon.Definition.Flags.WeaponNoAutofire();
    }

    private static bool IsMeleeWeapon(Weapon? weapon)
    {
        if (weapon == null)
            return false;
        var def = weapon.Definition;
        if (def.Flags.WeaponMeleeWeapon())
            return true;
        return def.Properties.Weapons.AmmoUse <= 0 &&
               (string.IsNullOrEmpty(def.Properties.Weapons.AmmoType) || def.Properties.Weapons.SlotNumber == 1);
    }

    // =========================================================================
    // General-Purpose Convex Subsector-Graph Portal BFS
    // (Immune to joined/split Doom sectors and interior solid walls)
    // =========================================================================

    private void EnsureBfsCapacity(int subsectorCount)
    {
        if (m_parentNode.Length < subsectorCount)
        {
            m_parentNode = new int[subsectorCount];
            m_parentSeg = new int[subsectorCount];
            m_entryPos = new Vec2D[subsectorCount];
            m_parentJumpKind = new byte[subsectorCount];
            m_parentRunwayPos = new Vec2D[subsectorCount];
            m_parentLaunchEdge = new Vec2D[subsectorCount];
            m_parentJumpMargin = new double[subsectorCount];
            m_parentLiftPlanIdx = new int[subsectorCount];
            m_enteredDoorLine = new Line?[subsectorCount];
            m_reachedViaDrop = new bool[subsectorCount];
            m_visitStamp = new int[subsectorCount];
            m_exploredStamp = new int[subsectorCount];
            m_everExploredStamp = new int[subsectorCount];
        }
    }

    private void MarkCurrentSubsectorExplored(WorldBase world, Player player)
    {
        var bsp = world.BspTree;
        var subsectors = bsp.Subsectors;
        int ssCount = subsectors.Length;
        if (ssCount == 0)
            return;
        EnsureBfsCapacity(ssCount);

        int ssId = world.ToSubsector(player.Position.X, player.Position.Y).Id;
        if ((uint)ssId >= (uint)ssCount)
            return;

        bool newlyVisited = m_exploredStamp[ssId] != m_currentExploreEpoch;
        bool everNew = m_everExploredStamp[ssId] != m_mapVisitEpoch;
        m_exploredStamp[ssId] = m_currentExploreEpoch;
        m_everExploredStamp[ssId] = m_mapVisitEpoch;

        // Mark nearby same-sector / open room subsectors within 160u explored too, so the bot
        // never paces back and forth across tiny BSP triangles inside the same room!
        Vec2D pPos = player.Position.XY;
        int curSecId = subsectors[ssId].Sector.Id;
        var partners = bsp.PartnerSegmentSubsectors;
        var curSs = subsectors[ssId];
        for (int s = curSs.SegIndex; s < curSs.SegIndex + curSs.SegCount; s++)
        {
            int pId = partners[s];
            if ((uint)pId < (uint)ssCount && subsectors[pId].Sector.Id == curSecId)
            {
                m_exploredStamp[pId] = m_currentExploreEpoch;
                m_everExploredStamp[pId] = m_mapVisitEpoch;
            }
        }

        // Periodically (every 8 ticks, or on entering a new subsector) mark nearby same-sector subsectors
        // (<= 180u) AND nearby same-elevation reachable subsectors (<= 96u, e.g. corridor lighting strips/trim/steps)
        // so the bot never ping-pongs back and forth along corridors over decorative sub-sectors!
        if (newlyVisited || (world.Gametick & 7) == 0)
        {
            double playerZ = player.Position.Z;
            bool hasBfs = m_currentStamp > 0 && m_visitStamp.Length >= ssCount;
            for (int i = 0; i < ssCount; i++)
            {
                if (m_exploredStamp[i] == m_currentExploreEpoch && m_everExploredStamp[i] == m_mapVisitEpoch)
                    continue;
                var ss = subsectors[i];
                var box = ss.BoundingBox;
                Vec2D c = new((box.Min.X + box.Max.X) * 0.5, (box.Min.Y + box.Max.Y) * 0.5);
                double dSq = c.DistanceSquared(pPos);
                if (ss.Sector.Id == curSecId)
                {
                    if (dSq <= 180.0 * 180.0)
                    {
                        m_exploredStamp[i] = m_currentExploreEpoch;
                        m_everExploredStamp[i] = m_mapVisitEpoch;
                    }
                }
                else if (dSq <= 96.0 * 96.0 &&
                         (!hasBfs || m_visitStamp[i] == m_currentStamp) &&
                         Math.Abs(ss.Sector.Floor.Z - playerZ) <= MaxStepUpHeight)
                {
                    m_exploredStamp[i] = m_currentExploreEpoch;
                    m_everExploredStamp[i] = m_mapVisitEpoch;
                }
            }
        }

        // Only first-ever subsector visits on this map count as true macro exploration progress
        // (prevents explore-epoch wraps inside a sealed/looping hall from hiding pacing forever!).
        if (everNew)
            m_lastMeaningfulProgressTick = world.Gametick;
    }

    private void ClearAssistNavCommitment()
    {
        m_assistNavGoalActive = false;
        m_assistNavGoalLine = null;
        m_assistNavGoalUseOnArrive = false;
        m_assistNavGoalUntilTick = 0;
        m_assistUnreachableCount = 0;
        m_assistPreferredDir = Vec2D.Zero;
        m_assistPreferredUntilTick = 0;
    }

    private void ExtendAssistTimersOneTick(int gametick)
    {
        if (m_assistNavGoalActive && m_assistNavGoalUntilTick > gametick)
            m_assistNavGoalUntilTick++;
        if (m_assistPreferredUntilTick > gametick)
            m_assistPreferredUntilTick++;
        for (int i = 0; i < m_avoidZones.Count; i++)
        {
            var z = m_avoidZones[i];
            if (z.UntilTick > gametick)
                m_avoidZones[i] = (z.Pos, z.SubsectorId, z.UntilTick + 1);
        }
    }

    private void UpdateAssistNavGoalArrival(WorldBase world, Player player, TickCommand cmd)
    {
        if (!m_assistNavGoalActive)
            return;

        if (world.Gametick >= m_assistNavGoalUntilTick)
        {
            m_assistNavGoalActive = false;
            m_assistNavGoalLine = null;
            m_replanCooldown = 0;
            return;
        }

        // If Gemini targeted a specific line (exit, switch, bar, or door), let WaypointKind.ExitOrSwitch
        // or the door portal handler aim cleanly at it and press Use instead of blindly cancelling at 54u!
        if (m_assistNavGoalLine != null)
        {
            var line = m_assistNavGoalLine;
            if (line.Special.IsExitSpecial())
                return;

            var lockDefs = world.ArchiveCollection.Definitions.LockDefinitions;
            bool isDoor = IsWalkThroughDoorLine(player, line, lockDefs);
            if (isDoor)
            {
                if (!IsLineClosedDoor(line, player))
                {
                    // Door is now open: walk through naturally and release commitment once past it
                    if (player.Position.XY.DistanceSquared(m_assistNavGoalPos) <= 40.0 * 40.0)
                    {
                        m_assistNavGoalActive = false;
                        m_assistNavGoalLine = null;
                        m_replanCooldown = 0;
                    }
                }
                return;
            }

            if ((line.Activated && !line.Flags.Repeat) || HasActiveSectorMoveOnTarget(world, line))
            {
                m_assistNavGoalActive = false;
                m_assistNavGoalLine = null;
                m_replanCooldown = 0;
            }
            return;
        }

        if (player.Position.XY.DistanceSquared(m_assistNavGoalPos) <= 40.0 * 40.0)
        {
            bool wasCorridorWaypoint = !m_assistNavGoalUseOnArrive;
            if (m_assistNavGoalUseOnArrive)
            {
                cmd.Add(TickCommands.Use);
                m_lastUseTick = world.Gametick;
            }
            m_assistNavGoalActive = false;
            m_assistNavGoalLine = null;
            // After reaching a corridor waypoint, keep pushing forward along Gemini's heading
            // into deeper unvisited rooms instead of turning back!
            if (wasCorridorWaypoint && (m_assistPreferredDir.X != 0 || m_assistPreferredDir.Y != 0))
                m_assistPreferredUntilTick = Math.Max(m_assistPreferredUntilTick, world.Gametick + 35 * 10);
            m_replanCooldown = 0;
        }
    }

    private bool IsInAvoidZone(Vec2D pos, int gametick)
    {
        for (int i = m_avoidZones.Count - 1; i >= 0; i--)
        {
            if (gametick >= m_avoidZones[i].UntilTick)
            {
                m_avoidZones.RemoveAt(i);
                continue;
            }
            if (pos.DistanceSquared(m_avoidZones[i].Pos) <= 132.0 * 132.0)
                return true;
        }
        return false;
    }

    private bool IsSubsectorInAvoidZone(int ssId, Vec2D ssCenter, int gametick)
    {
        for (int i = m_avoidZones.Count - 1; i >= 0; i--)
        {
            var z = m_avoidZones[i];
            if (gametick >= z.UntilTick)
            {
                m_avoidZones.RemoveAt(i);
                continue;
            }
            if ((z.SubsectorId >= 0 && ssId == z.SubsectorId) ||
                ssCenter.DistanceSquared(z.Pos) <= 116.0 * 116.0)
            {
                return true;
            }
        }
        return false;
    }

    private void AddAvoidZonePoint(WorldBase world, Vec2D pos, int subsectorId, int seconds)
    {
        int untilTick = world.Gametick + 35 * seconds;
        for (int i = m_avoidZones.Count - 1; i >= 0; i--)
        {
            if (world.Gametick >= m_avoidZones[i].UntilTick ||
                m_avoidZones[i].Pos.DistanceSquared(pos) < 96.0 * 96.0)
            {
                m_avoidZones.RemoveAt(i);
            }
        }
        if (m_avoidZones.Count >= 12)
            m_avoidZones.RemoveAt(0);
        m_avoidZones.Add((pos, subsectorId, untilTick));
    }

    private void RecordStuckAvoidance(WorldBase world, Player player, bool addStuckZone, int deferSeconds = 60)
    {
        int untilTick = world.Gametick + 35 * deferSeconds;
        if (m_currentGoalEntityId != -1)
        {
            // Never blacklist an unowned Key for 60s when stuck halfway across the map in a corridor;
            // only briefly defer if stalled right next to the key itself (<= 96u).
            bool isDistantKey = false;
            if (m_currentGoalType is "key" or "key_lowering" &&
                player.Position.XY.DistanceSquared(m_currentGoalPos) > 96.0 * 96.0)
            {
                isDistantKey = true;
            }
            if (!isDistantKey)
            {
                int entUntil = m_currentGoalType is "key" or "key_lowering"
                    ? world.Gametick + 35 * Math.Min(deferSeconds, 10)
                    : untilTick;
                m_skipEntityUntilTick[m_currentGoalEntityId] = entUntil;
            }
            m_currentGoalEntityId = -1;
        }
        if (m_currentGoalLineId != -1)
        {
            if ((uint)m_currentGoalLineId < (uint)world.Lines.Count)
            {
                var goalLine = world.Lines[m_currentGoalLineId];
                if (goalLine.Special.IsExitSpecial())
                {
                    // NEVER blacklist the map Exit for 60s when snagged on a corner/barrel along the route!
                    // Only allow a brief 6s deferral if literally stalled right at the exit switch (<= 96u).
                    if (player.Position.XY.DistanceSquared(m_currentGoalPos) <= 96.0 * 96.0)
                        m_skipLineUntilTick[m_currentGoalLineId] = world.Gametick + 35 * Math.Min(deferSeconds, 6);
                }
                else if (goalLine.HasSpecial && IsLiftLineSpecial(goalLine.Special.LineSpecialType))
                {
                    DeferLiftLineGroup(world, goalLine, untilTick, sameElevationOnly: false);
                }
                else
                {
                    m_skipLineUntilTick[m_currentGoalLineId] = untilTick;
                }
            }
            m_currentGoalLineId = -1;
        }
        if (m_activePickupId != -1)
        {
            m_skipEntityUntilTick[m_activePickupId] = untilTick;
            m_activePickupId = -1;
        }
        if (m_pathIndex < m_path.Count && m_path[m_pathIndex].TriggerLine is { } trigLine && !trigLine.Special.IsExitSpecial())
        {
            m_skipLineUntilTick[trigLine.Id] = untilTick;
        }

        if (addStuckZone)
        {
            int curSs = world.ToSubsector(player.Position.X, player.Position.Y).Id;
            AddAvoidZonePoint(world, player.Position.XY, curSs, deferSeconds);

            // Also remember the unreachable/failing goal spot if it was close to the stuck area
            // (never plant an avoid zone directly on top of an Exit switch or Key!)
            if (m_currentGoalType is not ("none" or "assist_goto" or "exit" or "key" or "key_lowering") &&
                m_currentGoalPos.DistanceSquared(player.Position.XY) > 96.0 * 96.0 &&
                m_currentGoalPos.DistanceSquared(player.Position.XY) < 360.0 * 360.0)
            {
                int goalSs = world.ToSubsector(m_currentGoalPos.X, m_currentGoalPos.Y).Id;
                AddAvoidZonePoint(world, m_currentGoalPos, goalSs, deferSeconds);
            }
        }
    }

    private void BuildNavigationPath(WorldBase world, Player player)
    {
        // Two-pass BFS: Pass 1 strictly avoids re-entering stuck zones (m_avoidZones) once the player
        // has moved outside them; Pass 2 falls back if blocking avoidZones yields no path at all, OR if
        // Pass 1 only fell back to generic "explore" while an avoid zone sealed the chokepoint to a Key/Exit!
        bool enforceAvoidInBfs = m_avoidZones.Count > 0 && !IsInAvoidZone(player.Position.XY, world.Gametick);
        if (BuildNavigationPathPass(world, player, blockAvoidZonesInBfs: enforceAvoidInBfs))
        {
            if (enforceAvoidInBfs && m_currentGoalType == "explore" &&
                HasUnreachedKeyOrExit(world, player, world.BspTree.Subsectors.Length))
            {
                if (BuildNavigationPathPass(world, player, blockAvoidZonesInBfs: false))
                {
                    if (m_currentGoalType is "exit" or "key" or "key_lowering" or "key_switch" or "key_cross" or "key_shoot" or "key_bar")
                        return;
                    BuildNavigationPathPass(world, player, blockAvoidZonesInBfs: true);
                }
            }
            return;
        }

        if (enforceAvoidInBfs && BuildNavigationPathPass(world, player, blockAvoidZonesInBfs: false))
            return;

        // If every reachable subsector was already marked explored in this epoch (e.g. after teleporting
        // onto a previously visited ledge while a switch is on cooldown), start a fresh exploration epoch
        // instead of stalling in no_path!
        int visitedCount = 0;
        for (int i = 0; i < m_visitStamp.Length && visitedCount < 2; i++)
        {
            if (m_visitStamp[i] == m_currentStamp)
                visitedCount++;
        }
        if (visitedCount >= 2)
        {
            m_currentExploreEpoch++;
            if (m_currentExploreEpoch == int.MaxValue)
            {
                Array.Clear(m_exploredStamp);
                m_currentExploreEpoch = 1;
            }
            if (BuildNavigationPathPass(world, player, blockAvoidZonesInBfs: false))
                return;
        }

        // Last-resort escape when trapped inside a sealed lift closet whose exit lift trigger is still on cooldown:
        // expire lift-line skip timers immediately so the bot can call the lift back out instead of stalling in no_path!
        if (m_skipLineUntilTick.Count > 0)
        {
            bool clearedLiftSkip = false;
            var allLines = world.Lines;
            for (int i = 0; i < allLines.Count; i++)
            {
                var line = allLines[i];
                if (line.HasSpecial && IsLiftLineSpecial(line.Special.LineSpecialType) &&
                    m_skipLineUntilTick.Remove(line.Id))
                {
                    clearedLiftSkip = true;
                }
            }
            if (clearedLiftSkip)
                BuildNavigationPathPass(world, player, blockAvoidZonesInBfs: false);
        }
    }

    private bool BuildNavigationPathPass(WorldBase world, Player player, bool blockAvoidZonesInBfs)
    {
        m_path.Clear();
        m_pathIndex = 0;
        m_jumpCommitTicks = 0;
        m_bfsLiftPlans.Clear();
        m_unreachableKeySectors.Clear();
        m_keyDirectTags.Clear();
        m_keyAdjacentTags.Clear();
        m_exitBarrierTags.Clear();
        m_loweringKeySectorId = -1;
        m_loweringKeyPos = Vec2D.Zero;
        m_waitingFloorSectorId = -1;
        m_waitingFloorPos = Vec2D.Zero;
        m_liftState = LiftRideState.None;
        m_liftCallLine = null;
        m_liftCrossFlip = false;
        m_liftIsIslandTop = false;
        m_liftIsDownward = false;
        m_liftSectorId = -1;
        m_liftTopDoorLine = null;
        m_liftStateTicks = 0;
        m_liftRetries = 0;
        m_pendingUsedLiftLine = null;
        m_pendingUsedLiftTick = -100;
        m_liftApproachWaypoints.Clear();
        m_liftApproachIndex = 0;
        m_liftApproachTick = -100;

        var bsp = world.BspTree;
        var subsectors = bsp.Subsectors;
        int ssCount = subsectors.Length;
        if (ssCount == 0)
            return false;

        EnsureBfsCapacity(ssCount);
        m_currentStamp++;
        if (m_currentStamp == int.MaxValue)
        {
            Array.Clear(m_visitStamp);
            m_currentStamp = 1;
        }

        int startId = world.ToSubsector(player.Position.X, player.Position.Y).Id;
        if ((uint)startId >= (uint)ssCount)
            return false;

        // In Doom, a 16u-radius player standing on a cliff edge can have their center XY overhanging a lower pit
        // sector (e.g. s38 at Z=-80) by 1..15u while physically supported by the upper ledge (e.g. s85 at Z=0):
        // resolve startId to the supporting subsector within the player's footprint so BFS plans from the ledge!
        if (player.OnGround && subsectors[startId].Sector.Floor.Z < player.Position.Z - MaxStepUpHeight)
        {
            double r = player.Radius;
            double bestFloorDiff = double.MaxValue;
            int supportId = startId;
            for (int k = 0; k < 8; k++)
            {
                double ox = k switch { 0 => r, 1 => -r, 2 => 0.0, 3 => 0.0, 4 => r, 5 => -r, 6 => r, _ => -r };
                double oy = k switch { 0 => 0.0, 1 => 0.0, 2 => r, 3 => -r, 4 => r, 5 => r, 6 => -r, _ => -r };
                int candId = world.ToSubsector(player.Position.X + ox, player.Position.Y + oy).Id;
                if ((uint)candId >= (uint)ssCount)
                    continue;
                double diff = Math.Abs(subsectors[candId].Sector.Floor.Z - player.Position.Z);
                if (diff <= MaxStepUpHeight && diff < bestFloorDiff)
                {
                    bestFloorDiff = diff;
                    supportId = candId;
                }
            }
            startId = supportId;
        }

        var lockDefs = world.ArchiveCollection.Definitions.LockDefinitions;
        var segments = bsp.Segments;
        var partners = bsp.PartnerSegmentSubsectors;
        var allLines = world.Lines;

        m_bfsQueue.Clear();
        m_bfsDropEdges.Clear();
        m_bfsUnsafeDropEdges.Clear();
        m_jumpSeedNodes.Clear();
        m_bfsLiftPlans.Clear();
        m_visitStamp[startId] = m_currentStamp;
        m_parentNode[startId] = -1;
        m_parentSeg[startId] = -1;
        m_entryPos[startId] = player.Position.XY;
        m_parentJumpKind[startId] = (byte)WaypointKind.Walk;
        m_parentLiftPlanIdx[startId] = -1;
        m_enteredDoorLine[startId] = null;
        m_reachedViaDrop[startId] = false;
        m_bfsQueue.Enqueue(startId);

        // Phase 1: Standard walkable Subsector-Graph BFS (stepUp <= 24u, zero jumps; defers pit-overshoot drops to Phase 2.5)
        RunWalkableBfsExpansion(world, player, subsectors, segments, partners, allLines, lockDefs, blockAvoidZonesInBfs, recordSeeds: true, drainUnsafeDrops: false);

        // Phase 2: If an unowned Key or Exit is still unreachable by safe walking alone, expand the
        // walkable frontier with general-purpose Ledge Jump-Up and Sprint-Gap / Chasm-Jump bridges
        // BEFORE falling back to risky pit-overshoot / intermediate-shelf drops!
        bool expandedJumps = false;
        if (HasUnreachedKeyOrExit(world, player, ssCount))
        {
            ExpandBfsWithJumpsAndGaps(world, player, subsectors, segments, partners, allLines, lockDefs, blockAvoidZonesInBfs);
            expandedJumps = true;
        }

        // Phase 2.5: Drain any remaining deferred pit-overshoot drops so lower pits/slime basins remain reachable if needed,
        // and expand multi-hop lifts or walk-over teleporters residing inside those newly reached pits (e.g. pit-to-bridge-switch
        // pads and multi-tier pit-escape elevators like MAP09 s114 -> L442 -> s115 -> L403 -> s125 -> L428 -> s123!)
        if (m_bfsUnsafeDropEdges.Count > 0)
        {
            RunWalkableBfsExpansion(world, player, subsectors, segments, partners, allLines, lockDefs, blockAvoidZonesInBfs, recordSeeds: !expandedJumps, drainUnsafeDrops: true);
            double postDropReqH = Math.Max(MinPassClearance, player.Height);
            for (int pitHop = 0; pitHop < 2 && HasUnreachedKeyOrExit(world, player, ssCount) && HasNoReachedExit(world, ssCount); pitHop++)
            {
                TryDiscoverLiftRideBridges(world, player, subsectors, segments, partners, allLines, lockDefs, postDropReqH, blockAvoidZonesInBfs);
                TryDiscoverTeleportBridges(world, player, subsectors, allLines, lockDefs, postDropReqH, blockAvoidZonesInBfs);
                if (m_bfsQueue.Count == 0)
                    break;
                RunWalkableBfsExpansion(world, player, subsectors, segments, partners, allLines, lockDefs, blockAvoidZonesInBfs, recordSeeds: false, drainUnsafeDrops: true);
            }
        }

        // Choose highest-priority reachable goal:
        // 0. Active Gemini Assist pathfound goto target (persists until arrival/expiry, never rebounds!)
        // 0.5. Active Gemini Assist preferred heading (continues exploring down Gemini's chosen corridor)
        // 1. Unowned key (outside stuck avoid zones)
        // 1.1. Actively lowering/unlocking unowned key pedestal or alcove (approach & wait to grab immediately!)
        // 1.2. Reachable switch / walk-over trigger / shootable switch that lowers or unlocks an unreachable key
        // 1.5. Reachable unlocked key-locked bars or key switches whose target sectors are still closed
        // 2. Reachable living monster (outside stuck avoid zones)
        // 3. Exit special line (outside stuck avoid zones)
        // 4. Unactivated usable switch or walk-over CrossLine sector trigger (outside stuck avoid zones)
        // 4.5. Reachable closed openable door leading into an unexplored room
        // 5. Nearest reachable unvisited subsector (continuous exploration instead of pacing dead-ends)
        int goalNode = -1;
        Vec2D goalPoint = Vec2D.Zero;
        Line? goalSwitchLine = null;
        bool goalIsShootSwitch = false;
        string goalType = "none";
        int goalLineId = -1;

        // 0. Active Gemini Assist pathfound goto target
        if (m_assistNavGoalActive && world.Gametick < m_assistNavGoalUntilTick)
        {
            Vec2D targetPos = m_assistNavGoalPos;
            int targetSs = world.ToSubsector(targetPos.X, targetPos.Y).Id;
            bool targetReachedInBfs = (uint)targetSs < (uint)ssCount && m_visitStamp[targetSs] == m_currentStamp;
            Line? assistSwitchLine = m_assistNavGoalLine;

            // If Gemini targeted a specific line (exit, switch, bar, or door), resolve a guaranteed BFS-reachable
            // stand point (or far-side room point for openable walk-through doors!) so 1-sided walls & recesses work 100%.
            if (m_assistNavGoalLine != null)
            {
                var line = m_assistNavGoalLine;
                if (IsWalkThroughDoorLine(player, line, lockDefs) && line.Back != null)
                {
                    bool isCrossDoor = (line.Flags.Activations & LineActivations.CrossLine) != 0 &&
                                       line.Special.CanActivate(player, line, ActivationContext.CrossLine, lockDefs, out _);
                    assistSwitchLine = null;
                    Vec2D fPos = ComputeLineStandPoint(line, line.Front.Sector.Id, offset: 40.0);
                    Vec2D bPos = ComputeLineStandPoint(line, line.Back.Sector.Id, offset: 40.0);
                    var fSsObj = world.ToSubsector(fPos.X, fPos.Y);
                    var bSsObj = world.ToSubsector(bPos.X, bPos.Y);
                    int fSs = fSsObj.Id;
                    int bSs = bSsObj.Id;
                    bool fOk = (uint)fSs < (uint)ssCount && m_visitStamp[fSs] == m_currentStamp &&
                               (fSsObj.Sector.Id == line.Front.Sector.Id ||
                                !IsUseRayBlockedByOtherWall(world, fPos, line.Segment.FromTime(0.5), line));
                    bool bOk = (uint)bSs < (uint)ssCount && m_visitStamp[bSs] == m_currentStamp;
                    if (!isCrossDoor && !fOk)
                    {
                        // One-way UseLine door whose front side is unreachable (e.g. MAP09 L329 on s101, L97 on s77):
                        // never route to its unopenable back wall!
                        targetReachedInBfs = false;
                    }
                    else if (fOk && bOk)
                    {
                        bool useBack = player.Position.XY.DistanceSquared(bPos) > player.Position.XY.DistanceSquared(fPos);
                        targetPos = useBack ? bPos : fPos;
                        targetSs = useBack ? bSs : fSs;
                        targetReachedInBfs = true;
                    }
                    else if (bOk)
                    {
                        targetPos = bPos;
                        targetSs = bSs;
                        targetReachedInBfs = true;
                    }
                    else if (fOk)
                    {
                        targetPos = fPos;
                        targetSs = fSs;
                        targetReachedInBfs = true;
                    }
                }
                else if (!targetReachedInBfs)
                {
                    double reqH = Math.Max(MinPassClearance, player.Height);
                    if (TryComputeSwitchStandPoint(
                            world, player, line, isUse: true, isCross: false, isShoot: false, ssCount, reqH,
                            wallClearRadius: 0.0, lockDefs, out Vec2D standPt, out int standSs))
                    {
                        targetPos = standPt;
                        targetSs = standSs;
                        targetReachedInBfs = true;
                    }
                    else
                    {
                        for (int attempt = 0; attempt < 3 && !targetReachedInBfs; attempt++)
                        {
                            double off = attempt switch { 0 => 28.0, 1 => 36.0, _ => 20.0 };
                            Vec2D sp = ComputeLineStandPoint(line, line.Front.Sector.Id, offset: off);
                            int sId = world.ToSubsector(sp.X, sp.Y).Id;
                            if ((uint)sId < (uint)ssCount && m_visitStamp[sId] == m_currentStamp)
                            {
                                targetPos = sp;
                                targetSs = sId;
                                targetReachedInBfs = true;
                            }
                        }
                    }
                }
            }

            if (targetReachedInBfs)
            {
                m_assistUnreachableCount = 0;
                goalNode = targetSs;
                goalPoint = targetPos;
                goalSwitchLine = assistSwitchLine;
                goalType = "assist_goto";
                goalLineId = m_assistNavGoalLine?.Id ?? -1;
            }
            else if (blockAvoidZonesInBfs)
            {
                // Avoid-zone Pass 1 blocked the corridor to Gemini's explicit target:
                // return false so Pass 2 routes cleanly to it without wiping m_assistNavGoalActive!
                return false;
            }
            else
            {
                // Pass 2: allow a tight unobstructed snap (<= 64u, never across a 1-sided wall!) for slightly
                // off-center coordinates; if truly behind a closed barrier/wall for 3 consecutive replans,
                // release cleanly instead of staring at a wall (while surviving 1-tick corner wedges!).
                int bestSs = -1;
                double bestDistSq = 64.0 * 64.0;
                Vec2D bestCenter = targetPos;
                for (int i = 0; i < ssCount; i++)
                {
                    if (m_visitStamp[i] != m_currentStamp || i == startId)
                        continue;
                    var box = subsectors[i].BoundingBox;
                    Vec2D c = new((box.Min.X + box.Max.X) * 0.5, (box.Min.Y + box.Max.Y) * 0.5);
                    double dSq = c.DistanceSquared(targetPos);
                    if (dSq < bestDistSq && !IsUseRayBlockedByOtherWall(world, c, targetPos, m_assistNavGoalLine))
                    {
                        bestDistSq = dSq;
                        bestSs = i;
                        bestCenter = c;
                    }
                }
                if (bestSs >= 0)
                {
                    m_assistUnreachableCount = 0;
                    goalNode = bestSs;
                    goalPoint = bestCenter;
                    goalSwitchLine = assistSwitchLine;
                    goalType = "assist_goto";
                    goalLineId = m_assistNavGoalLine?.Id ?? -1;
                }
                else
                {
                    m_assistUnreachableCount++;
                    if (m_assistUnreachableCount >= 3)
                    {
                        // Truly unreachable even without avoid-zones; release so local priorities (e.g. key_bar/switch) unlock it
                        m_assistNavGoalActive = false;
                        m_assistNavGoalLine = null;
                        m_assistUnreachableCount = 0;
                    }
                }
            }
        }

        // 0.4. If the player already holds a key (or no unowned keys / living monsters remain) and a zero-drop path
        //      directly to the Exit is unlocked, head straight to the Exit BEFORE generic assist_explore wander headings
        //      so an obstacle-nudge override_move never drags the bot away from an open Exit door!
        double requiredPassHeight = Math.Max(MinPassClearance, player.Height);
        if (goalNode < 0 && CountOwnedKeys(player) > 0 &&
            TryFindReachableExitGoal(world, player, allLines, ssCount, requiredPassHeight, lockDefs, allowDrop: false,
                out int unlockedExitSs, out Vec2D unlockedExitPos, out Line? unlockedExitSw, out int unlockedExitLineId))
        {
            goalNode = unlockedExitSs;
            goalPoint = unlockedExitPos;
            goalSwitchLine = unlockedExitSw;
            goalType = "exit";
            goalLineId = unlockedExitLineId;
        }

        // 0.5. Active Gemini Assist heading commitment (after override_move turns bot away from stuck spot)
        if (goalNode < 0 && world.Gametick < m_assistPreferredUntilTick &&
            (m_assistPreferredDir.X != 0 || m_assistPreferredDir.Y != 0))
        {
            int bestSs = -1;
            double bestScore = double.MinValue;
            Vec2D bestPos = Vec2D.Zero;
            Vec2D pPos = player.Position.XY;

            for (int i = 0; i < ssCount; i++)
            {
                if (m_visitStamp[i] != m_currentStamp || i == startId)
                    continue;
                var box = subsectors[i].BoundingBox;
                Vec2D c = new((box.Min.X + box.Max.X) * 0.5, (box.Min.Y + box.Max.Y) * 0.5);
                if (IsInAvoidZone(c, world.Gametick))
                    continue;

                Vec2D delta = c - pPos;
                double dist = delta.Length();
                if (dist < 140.0 || dist > 900.0)
                    continue;

                double align = (delta.X * m_assistPreferredDir.X + delta.Y * m_assistPreferredDir.Y) / dist;
                if (align < 0.35)
                    continue;

                bool unvisited = m_exploredStamp[i] != m_currentExploreEpoch;
                bool otherSector = subsectors[i].Sector.Id != player.Sector.Id;
                double score = align * 320.0 + Math.Min(dist, 520.0) * 0.45 + (unvisited ? 260.0 : 0.0) + (otherSector ? 220.0 : 0.0);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestSs = i;
                    bestPos = c;
                }
            }

            if (bestSs >= 0)
            {
                goalNode = bestSs;
                goalPoint = bestPos;
                goalType = "assist_explore";
                // Lock onto this forward room waypoint so the bot commits all the way down Gemini's corridor
                m_assistNavGoalActive = true;
                m_assistNavGoalPos = bestPos;
                m_assistNavGoalLine = null;
                m_assistNavGoalUseOnArrive = false;
                m_assistNavGoalUntilTick = Math.Min(m_assistPreferredUntilTick, world.Gametick + 35 * 7);
            }
        }

        // 1. Reachable unowned Key (while collecting tags/sectors of any currently unreachable unowned Keys)
        double bestKeyDist = double.MaxValue;
        bool bestKeyViaDrop = true;
        bool keyGoalIsTimed = false;
        if (goalNode < 0)
        {
            double bestLoweringDist = double.MaxValue;
            bool bestLoweringViaDrop = true;
            int loweringNode = -1;
            Vec2D loweringWaitPos = Vec2D.Zero;
            int loweringSecId = -1;
            Vec2D loweringKeyPos = Vec2D.Zero;

            for (var e = world.EntityManager.Head; e != null; e = e.Next)
            {
                if (e.IsDisposed || !e.Flags.Special() || !e.Definition.IsType(Inventory.KeyClassName))
                    continue;
                if (player.Inventory.HasItem(e.Definition))
                    continue;
                if (m_skipEntityUntilTick.TryGetValue(e.Id, out int skipUntil) && world.Gametick < skipUntil)
                    continue;
                if (IsInAvoidZone(e.Position.XY, world.Gametick))
                    continue;

                var keySs = world.ToSubsector(e.Position.X, e.Position.Y);
                int ssId = keySs.Id;
                if ((uint)ssId < (uint)ssCount && m_visitStamp[ssId] == m_currentStamp)
                {
                    bool viaDrop = m_reachedViaDrop[ssId];
                    double d = player.Position.XY.DistanceSquared(e.Position.XY);
                    if ((!viaDrop && bestKeyViaDrop) || (viaDrop == bestKeyViaDrop && d < bestKeyDist))
                    {
                        bestKeyViaDrop = viaDrop;
                        bestKeyDist = d;
                        goalNode = ssId;
                        goalPoint = e.Position.XY;
                        goalType = "key";
                        keyGoalIsTimed = IsKeySectorActivelyTimed(keySs.Sector);
                    }
                    continue;
                }

                // Low-headroom display niche / shelf key (e.g. MAP15 s214 with 48u headroom < 56u player height):
                // the player cannot stand inside keySec, but can grab the key from a bordering reachable sector
                // whenever its touch radius (player.Radius + key.Radius) extends past the shelf lip!
                var keySec = keySs.Sector;
                if (keySec.Ceiling.Z - keySec.Floor.Z < requiredPassHeight &&
                    keySec.ActiveCeilingMove == null && keySec.ActiveFloorMove == null)
                {
                    double maxTouchDist = player.Radius + Math.Max(16.0, e.Radius) - 1.0;
                    int nicheSs = -1;
                    Vec2D nichePos = Vec2D.Zero;
                    bool nicheViaDrop = true;
                    double nicheDist = double.MaxValue;
                    var nicheLines = keySec.Lines;
                    for (int li = 0; li < nicheLines.Length; li++)
                    {
                        var kl = nicheLines[li];
                        if (kl.Back == null || kl.Flags.Blocking.Players || kl.Flags.Blocking.Everything ||
                            kl.Flags.Blocking.PlayersMbf21 || kl.Flags.Blocking.LegacyImpassible)
                            continue;
                        var adjSec = kl.Front.Sector.Id == keySec.Id ? kl.Back.Sector : kl.Front.Sector;
                        if (adjSec.Id == keySec.Id || adjSec.Ceiling.Z - adjSec.Floor.Z < requiredPassHeight)
                            continue;
                        if (keySec.Floor.Z > adjSec.Floor.Z + player.Height ||
                            keySec.Floor.Z + Math.Max(16.0, e.Height) < adjSec.Floor.Z)
                            continue;
                        Vec2D edgePt = ClosestPointOnSegmentInset(e.Position.XY, kl.Segment);
                        Vec2D segDelta = kl.Segment.Delta;
                        double segLen = segDelta.Length();
                        if (segLen < 1e-3)
                            continue;
                        Vec2D frontNorm = new(segDelta.Y / segLen, -segDelta.X / segLen);
                        double sideSign = (kl.Back.Sector.Id == adjSec.Id && kl.Front.Sector.Id != adjSec.Id) ? -1.0 : 1.0;
                        for (int a = 0; a < 3; a++)
                        {
                            double off = a switch { 0 => player.Radius + 0.5, 1 => player.Radius + 2.5, _ => player.Radius + 5.0 };
                            Vec2D cand = new(edgePt.X + frontNorm.X * sideSign * off, edgePt.Y + frontNorm.Y * sideSign * off);
                            if (cand.Distance(e.Position.XY) > maxTouchDist)
                                continue;
                            var candSs = world.ToSubsector(cand.X, cand.Y);
                            if (candSs.Sector.Id != adjSec.Id || (uint)candSs.Id >= (uint)ssCount ||
                                m_visitStamp[candSs.Id] != m_currentStamp || IsInAvoidZone(cand, world.Gametick))
                                continue;
                            bool viaDrop = m_reachedViaDrop[candSs.Id];
                            double d = player.Position.XY.DistanceSquared(cand);
                            if ((!viaDrop && nicheViaDrop) || (viaDrop == nicheViaDrop && d < nicheDist))
                            {
                                nicheViaDrop = viaDrop;
                                nicheDist = d;
                                nicheSs = candSs.Id;
                                nichePos = cand;
                            }
                            break;
                        }
                    }
                    if (nicheSs >= 0)
                    {
                        if ((!nicheViaDrop && bestKeyViaDrop) || (nicheViaDrop == bestKeyViaDrop && nicheDist < bestKeyDist))
                        {
                            bestKeyViaDrop = nicheViaDrop;
                            bestKeyDist = nicheDist;
                            goalNode = nicheSs;
                            goalPoint = nichePos;
                            goalType = "key";
                            keyGoalIsTimed = false;
                        }
                        continue;
                    }
                }

                // Unreachable unowned Key: record its sector & tag (plus any closed/tall bordering barrier tags)
                m_unreachableKeySectors.Add(keySec.Id);
                if (keySec.Tag != 0)
                    m_keyDirectTags.Add(keySec.Tag);

                bool keySecLowering = keySec.ActiveFloorMove is { MoveDirection: MoveDirection.Down };
                double keyDestFloorZ = keySecLowering ? keySec.ActiveFloorMove!.MinZ : keySec.Floor.Z;
                bool isActivelyUnlocking =
                    keySecLowering ||
                    (keySec.ActiveFloorMove is { MoveDirection: MoveDirection.Up } && keySec.Floor.Z < player.Position.Z - MaxStepUpHeight);
                int movingKeyOrBarrierSecId = isActivelyUnlocking ? keySec.Id : -1;
                int bestAdjWaitSs = -1;
                Vec2D bestAdjWaitPos = Vec2D.Zero;
                double bestAdjWaitDist = double.MaxValue;
                bool bestAdjWaitSafe = false;

                var kLines = keySec.Lines;
                for (int li = 0; li < kLines.Length; li++)
                {
                    var kl = kLines[li];
                    if (kl.Back == null)
                        continue;
                    if (kl.Flags.Blocking.Players || kl.Flags.Blocking.Everything ||
                        kl.Flags.Blocking.PlayersMbf21 || kl.Flags.Blocking.LegacyImpassible)
                        continue;

                    var adjSec = kl.Front.Sector.Id == keySec.Id ? kl.Back.Sector : kl.Front.Sector;
                    if (adjSec.Id == keySec.Id)
                        continue;

                    bool adjClosedOrTall = adjSec.Ceiling.Z - adjSec.Floor.Z < requiredPassHeight ||
                                           adjSec.Floor.Z > keySec.Floor.Z + MaxStepUpHeight ||
                                           keySec.Floor.Z > adjSec.Floor.Z + MaxStepUpHeight;
                    if (adjSec.Tag != 0 && adjClosedOrTall)
                        m_keyAdjacentTags.Add(adjSec.Tag);

                    if ((adjSec.ActiveCeilingMove is { MoveDirection: MoveDirection.Up }) ||
                        (adjSec.ActiveFloorMove is { MoveDirection: MoveDirection.Down } && adjSec.Floor.Z > keySec.Floor.Z + MaxStepUpHeight) ||
                        (adjSec.ActiveFloorMove is { MoveDirection: MoveDirection.Up } && adjSec.Floor.Z < keySec.Floor.Z - MaxStepUpHeight))
                    {
                        isActivelyUnlocking = true;
                        if (movingKeyOrBarrierSecId < 0)
                            movingKeyOrBarrierSecId = adjSec.Id;
                    }

                    if (isActivelyUnlocking)
                    {
                        // Verify the bordering sector will actually be steppable onto keySec once lowered
                        // (e.g. MAP06 s135 drops to -512 bordering dry s102 at -512, NOT slime pit s101 at -568!)
                        if (keySecLowering &&
                            (keyDestFloorZ - adjSec.Floor.Z > MaxStepUpHeight ||
                             Math.Min(keySec.Ceiling.Z, adjSec.Ceiling.Z) - Math.Max(keyDestFloorZ, adjSec.Floor.Z) < requiredPassHeight))
                            continue;

                        // Keep waitPt inside adjSec itself (try shrinking offsets so narrow ledges never overshoot into an adjacent pit!)
                        for (int offTry = 0; offTry < 3; offTry++)
                        {
                            double off = offTry switch { 0 => 32.0, 1 => 20.0, _ => 12.0 };
                            Vec2D waitPt = ComputeLineStandPoint(kl, adjSec.Id, offset: off);
                            var waitSsObj = world.ToSubsector(waitPt.X, waitPt.Y);
                            if (waitSsObj.Sector.Id != adjSec.Id)
                                continue;
                            int waitSs = waitSsObj.Id;
                            if ((uint)waitSs < (uint)ssCount && m_visitStamp[waitSs] == m_currentStamp &&
                                !IsInAvoidZone(waitPt, world.Gametick))
                            {
                                bool safeFloor = adjSec.SectorDamageSpecial == null;
                                double wd = player.Position.XY.DistanceSquared(waitPt);
                                if ((safeFloor && !bestAdjWaitSafe) || (safeFloor == bestAdjWaitSafe && wd < bestAdjWaitDist))
                                {
                                    bestAdjWaitSafe = safeFloor;
                                    bestAdjWaitDist = wd;
                                    bestAdjWaitSs = waitSs;
                                    bestAdjWaitPos = waitPt;
                                }
                                break;
                            }
                        }
                    }
                }

                // Fallback wait spot for opening key alcoves/cages: nearest BFS-reachable subsector within 256u of the key
                if (isActivelyUnlocking && bestAdjWaitSs < 0)
                {
                    double nearSq = 256.0 * 256.0;
                    for (int si = 0; si < ssCount; si++)
                    {
                        if (m_visitStamp[si] != m_currentStamp)
                            continue;
                        if (keySecLowering && keyDestFloorZ - subsectors[si].Sector.Floor.Z > MaxStepUpHeight)
                            continue;
                        var sBox = subsectors[si].BoundingBox;
                        Vec2D sc = new((sBox.Min.X + sBox.Max.X) * 0.5, (sBox.Min.Y + sBox.Max.Y) * 0.5);
                        if (IsInAvoidZone(sc, world.Gametick))
                            continue;
                        double dKeySq = sc.DistanceSquared(e.Position.XY);
                        if (dKeySq < nearSq)
                        {
                            nearSq = dKeySq;
                            bestAdjWaitSs = si;
                            bestAdjWaitPos = sc;
                        }
                    }
                }

                // 1.1. If this key pedestal/alcove is actively lowering or opening right now,
                //      route straight to its boarding lip so we grab the key immediately (essential for slow & timed pedestals!)
                if (isActivelyUnlocking && bestAdjWaitSs >= 0)
                {
                    bool viaDrop = m_reachedViaDrop[bestAdjWaitSs];
                    double kd = player.Position.XY.DistanceSquared(bestAdjWaitPos);
                    if ((!viaDrop && bestLoweringViaDrop) || (viaDrop == bestLoweringViaDrop && kd < bestLoweringDist))
                    {
                        bestLoweringViaDrop = viaDrop;
                        bestLoweringDist = kd;
                        loweringNode = bestAdjWaitSs;
                        loweringWaitPos = bestAdjWaitPos;
                        loweringSecId = movingKeyOrBarrierSecId >= 0 ? movingKeyOrBarrierSecId : keySec.Id;
                        loweringKeyPos = e.Position.XY;
                    }
                }
            }

            if (goalNode < 0 && loweringNode >= 0)
            {
                goalNode = loweringNode;
                goalPoint = loweringWaitPos;
                goalType = "key_lowering";
                m_loweringKeySectorId = loweringSecId;
                m_loweringKeyPos = loweringKeyPos;
            }
        }

        // 1.12. Reachable unlocked key-locked bars or key switches whose target sectors are still closed
        //       (e.g. narrow 16u key-locked bar rows like MAP02's Red-Key bars L111..L126 or MAP16's 32x32
        //       Red-Key exit pillar s109 L694/L697). Runs ahead of exit-barrier waits/switches so once the bot
        //       reaches the exit room next to a key-locked barrier, it immediately unlocks it instead of turning back!
        if (goalNode < 0 && HasUnreachedKeyOrExit(world, player, ssCount))
        {
            double bestBarDist = double.MaxValue;
            bool bestBarViaDrop = true;
            for (int i = 0; i < allLines.Count; i++)
            {
                var line = allLines[i];
                if (!line.HasSpecial || !IsKeyLockedLine(line))
                    continue;
                if (IsWalkThroughDoorLine(player, line, lockDefs))
                    continue;
                if (m_skipLineUntilTick.TryGetValue(line.Id, out int skipBarUntil) && world.Gametick < skipBarUntil)
                    continue;
                if ((line.Flags.Activations & LineActivations.UseLine) == 0 ||
                    !line.Special.CanActivate(player, line, ActivationContext.UseLine, lockDefs, out _))
                    continue;
                if (!HasUnopenedLockTarget(world, line, requiredPassHeight))
                    continue;

                if (!TryComputeSwitchStandPoint(
                        world, player, line, isUse: true, isCross: false, isShoot: false, ssCount, requiredPassHeight,
                        wallClearRadius: 8.0, lockDefs, out Vec2D standPos, out int ssId))
                {
                    continue;
                }

                bool viaDrop = m_reachedViaDrop[ssId];
                double d = player.Position.XY.DistanceSquared(standPos);
                if ((!viaDrop && bestBarViaDrop) || (viaDrop == bestBarViaDrop && d < bestBarDist))
                {
                    bestBarViaDrop = viaDrop;
                    bestBarDist = d;
                    goalNode = ssId;
                    goalPoint = standPos;
                    goalSwitchLine = line;
                    goalType = "key_bar";
                    goalLineId = line.Id;
                }
            }
        }

        // 1.2. Reachable switch / walk-over CrossLine / shootable ImpactLine that lowers or unlocks an unreachable Key
        //      OR raises/opens a tagged barrier directly blocking an unreachable Exit (e.g. MAP04 L244 tag 3 for BlueCard,
        //      MAP04 L553 tag 20 raising pit bridge s98 in front of Yellow-Key exit door L546 -> L574,
        //      MAP06 L738 tag 26 raising bridge s74 in front of Yellow-Key exit door L631 -> L638!)
        //      Exit-barrier tags run at tier 2 (strictly below tier 0/1 key switches), so they never preempt reachable key switches!
        if (goalNode < 0 && HasNoReachedExit(world, ssCount))
            CollectUnreachedExitBarrierTags(world, player, ssCount, requiredPassHeight, lockDefs);

        // 1.15. If an exit barrier (e.g. MAP15 s68/s8 lowering floor-door or opening remote door) is ALREADY
        //       actively opening within 512u of the player, wait right beside its threshold instead of abandoning it
        //       to chase another distant switch while it moves!
        if (goalNode < 0 && m_unreachableKeySectors.Count == 0 && m_exitBarrierTags.Count > 0)
        {
            double bestExitWaitDist = 512.0 * 512.0;
            foreach (int ebTag in m_exitBarrierTags)
            {
                var taggedSecs = world.FindBySectorTag(ebTag);
                for (int si = 0; si < taggedSecs.Count; si++)
                {
                    var sec = taggedSecs[si];
                    bool openingFloorDown = sec.ActiveFloorMove is { MoveDirection: MoveDirection.Down };
                    bool openingFloorUp = sec.ActiveFloorMove is { MoveDirection: MoveDirection.Up };
                    bool openingCeilUp = sec.ActiveCeilingMove is { MoveDirection: MoveDirection.Up };
                    if (!openingFloorDown && !openingFloorUp && !openingCeilUp)
                        continue;

                    var sLines = sec.Lines;
                    for (int li = 0; li < sLines.Length; li++)
                    {
                        var bl = sLines[li];
                        if (bl.Back == null || bl.Flags.Blocking.Players || bl.Flags.Blocking.Everything ||
                            bl.Flags.Blocking.PlayersMbf21 || bl.Flags.Blocking.LegacyImpassible)
                            continue;
                        var adjSec = bl.Front.Sector.Id == sec.Id ? bl.Back.Sector : bl.Front.Sector;
                        if (adjSec.Id == sec.Id || adjSec.SectorDamageSpecial != null)
                            continue;

                        bool willBecomePassable = false;
                        if (openingFloorDown && sec.ActiveFloorMove is { } fmDn &&
                            sec.Ceiling.Z - Math.Max(sec.Floor.Z, fmDn.MaxZ) < requiredPassHeight &&
                            sec.Floor.Z > adjSec.Floor.Z + MaxStepUpHeight &&
                            fmDn.DestZ <= adjSec.Floor.Z + MaxStepUpHeight &&
                            Math.Min(sec.Ceiling.Z, adjSec.Ceiling.Z) - Math.Max(fmDn.DestZ, adjSec.Floor.Z) >= requiredPassHeight)
                        {
                            willBecomePassable = true;
                        }
                        else if (openingFloorUp && sec.ActiveFloorMove is { } fmUp &&
                                 sec.Floor.Z < adjSec.Floor.Z - MaxStepUpHeight &&
                                 fmUp.DestZ >= adjSec.Floor.Z - MaxStepUpHeight &&
                                 fmUp.DestZ <= adjSec.Floor.Z + MaxStepUpHeight &&
                                 Math.Min(sec.Ceiling.Z, adjSec.Ceiling.Z) - Math.Max(fmUp.DestZ, adjSec.Floor.Z) >= requiredPassHeight)
                        {
                            willBecomePassable = true;
                        }
                        else if (openingCeilUp && sec.ActiveCeilingMove is { } cmUp &&
                                 Math.Min(sec.Ceiling.Z, adjSec.Ceiling.Z) - Math.Max(sec.Floor.Z, adjSec.Floor.Z) < requiredPassHeight &&
                                 Math.Min(cmUp.DestZ, adjSec.Ceiling.Z) - Math.Max(sec.Floor.Z, adjSec.Floor.Z) >= requiredPassHeight &&
                                 Math.Abs(sec.Floor.Z - adjSec.Floor.Z) <= MaxStepUpHeight)
                        {
                            willBecomePassable = true;
                        }
                        if (!willBecomePassable)
                            continue;

                        for (int offTry = 0; offTry < 3; offTry++)
                        {
                            double off = offTry switch { 0 => 32.0, 1 => 20.0, _ => 12.0 };
                            Vec2D waitPt = ComputeLineStandPoint(bl, adjSec.Id, offset: off);
                            var waitSs = world.ToSubsector(waitPt.X, waitPt.Y);
                            if (waitSs.Sector.Id != adjSec.Id)
                                continue;
                            if ((uint)waitSs.Id < (uint)ssCount && m_visitStamp[waitSs.Id] == m_currentStamp &&
                                !m_reachedViaDrop[waitSs.Id] && !IsInAvoidZone(waitPt, world.Gametick))
                            {
                                double wd = player.Position.XY.DistanceSquared(waitPt);
                                if (wd < bestExitWaitDist)
                                {
                                    bestExitWaitDist = wd;
                                    goalNode = waitSs.Id;
                                    goalPoint = waitPt;
                                    goalType = "waiting_floor";
                                    m_waitingFloorSectorId = sec.Id;
                                    m_waitingFloorPos = bl.Segment.FromTime(0.5);
                                }
                                break;
                            }
                        }
                    }
                }
            }
        }

        if (goalNode < 0 && (m_unreachableKeySectors.Count > 0 || m_exitBarrierTags.Count > 0))
        {
            int bestTier = int.MaxValue;
            double bestKeySwDist = double.MaxValue;
            bool canShootSwitch = !IsMeleeWeapon(player.Weapon);

            for (int i = 0; i < allLines.Count; i++)
            {
                var line = allLines[i];
                if (!line.HasSpecial || !line.Special.IsSectorMove())
                    continue;
                if (IsWalkThroughDoorLine(player, line, lockDefs))
                    continue;
                if (m_skipLineUntilTick.TryGetValue(line.Id, out int skipKeySwUntil) && world.Gametick < skipKeySwUntil)
                    continue;

                int tier;
                if ((line.SectorTag != 0 && m_keyDirectTags.Contains(line.SectorTag)) ||
                    (line.SectorTag == 0 && line.Back != null && m_unreachableKeySectors.Contains(line.Back.Sector.Id)))
                {
                    tier = 0;
                }
                else if (line.SectorTag != 0 && m_keyAdjacentTags.Contains(line.SectorTag))
                {
                    tier = 1;
                }
                else if (line.SectorTag != 0 && m_exitBarrierTags.Contains(line.SectorTag))
                {
                    // Never chase repeatable exit-side lifts/doors (e.g. MAP15 L1264 -> s68) while unowned keys
                    // remain unreachable elsewhere; even once all keys are collected, skip LOCAL repeatable riding-lift
                    // faces (e.g. MAP15 L1077 on s188(464..600)) which are boarded by TryDiscoverLiftRideBridges,
                    // while keeping REMOTE lift switches (e.g. MAP11 L780) and closed lowering-floor exit barriers
                    // (e.g. MAP15 L1264 -> s68(120..120), L1370 -> s8(232..232)) eligible!
                    if (line.Flags.Repeat)
                    {
                        if (m_unreachableKeySectors.Count > 0 &&
                            (IsLiftLineSpecial(line.Special.LineSpecialType) || line.Special.IsCeilingMove()))
                            continue;
                        if (IsLiftLineSpecial(line.Special.LineSpecialType) &&
                            line.Back != null &&
                            (line.Back.Sector.Tag == line.SectorTag || line.Front.Sector.Tag == line.SectorTag))
                        {
                            // Keep local lift lines whose shared tag ALSO lowers a closed barrier sector
                            // (e.g. MAP16 L756/L757 tag 18 on s105(192..256) which also lowers closed wall s106(192..192)!).
                            bool hasClosedBarrierWithTag = false;
                            var taggedSecs = world.FindBySectorTag(line.SectorTag);
                            for (int ti = 0; ti < taggedSecs.Count; ti++)
                            {
                                var ts = taggedSecs[ti];
                                if (ts.Ceiling.Z - ts.Floor.Z < requiredPassHeight)
                                {
                                    hasClosedBarrierWithTag = true;
                                    break;
                                }
                            }
                            if (!hasClosedBarrierWithTag)
                                continue;
                        }
                    }
                    tier = 2;
                }
                else
                {
                    continue;
                }

                if (line.Activated && !line.Flags.Repeat)
                    continue;

                if (line.Special.IsCeilingMove() && !HasUnopenedLockTarget(world, line, requiredPassHeight))
                    continue;

                if (HasActiveSectorMoveOnTarget(world, line))
                    continue;

                bool isUse = (line.Flags.Activations & LineActivations.UseLine) != 0 &&
                             line.Special.CanActivate(player, line, ActivationContext.UseLine, lockDefs, out _);
                bool isCross = !isUse && (line.Flags.Activations & LineActivations.CrossLine) != 0 &&
                               line.Special.CanActivate(player, line, ActivationContext.CrossLine, lockDefs, out _);
                bool isShoot = !isUse && !isCross && canShootSwitch &&
                               (line.Flags.Activations & LineActivations.ImpactLine) != 0 &&
                               line.Special.CanActivate(player, line, ActivationContext.HitscanImpactsWall, lockDefs, out _);
                if (!isUse && !isCross && !isShoot)
                    continue;

                if (!TryComputeSwitchStandPoint(
                        world, player, line, isUse, isCross, isShoot, ssCount, requiredPassHeight,
                        wallClearRadius: 0.0, lockDefs, out Vec2D standPos, out int ssId))
                {
                    continue;
                }

                int effTier = tier * 2 + (m_reachedViaDrop[ssId] ? 1 : 0);
                double d = player.Position.XY.DistanceSquared(standPos);
                if (effTier < bestTier || (effTier == bestTier && d < bestKeySwDist))
                {
                    bestTier = effTier;
                    bestKeySwDist = d;
                    goalNode = ssId;
                    goalPoint = standPos;
                    goalSwitchLine = (isUse || isShoot) ? line : null;
                    goalIsShootSwitch = isShoot;
                    goalType = isUse ? "key_switch" : (isCross ? "key_cross" : "key_shoot");
                    goalLineId = line.Id;
                }
            }
        }

        // 1.6. Rush a recently activated remote switch-opened door (e.g. MAP09 L455 -> s101 -> s98, L358..L360 -> s130/s100/s129)
        //      cleanly onto its FAR side before it closes (never jumping back onto the approach side, and still rushing
        //      already-visited hub rooms like s98 when re-opening their timed entry wall!).
        if (goalNode < 0 && m_timedRemoteDoorTag != 0 && world.Gametick < m_timedRemoteDoorUntilTick)
        {
            if (!expandedJumps)
            {
                ExpandBfsWithJumpsAndGaps(world, player, subsectors, segments, partners, allLines, lockDefs, blockAvoidZonesInBfs);
                expandedJumps = true;
            }

            var taggedDoors = world.FindBySectorTag(m_timedRemoteDoorTag);
            int bestRushTier = int.MaxValue;
            double bestRushDist = double.MaxValue;
            int playerSecId = player.Sector.Id;
            for (int td = 0; td < taggedDoors.Count; td++)
            {
                var doorSec = taggedDoors[td];
                bool doorOpenOrOpening = doorSec.Ceiling.Z - doorSec.Floor.Z >= requiredPassHeight ||
                                         doorSec.ActiveCeilingMove is { MoveDirection: MoveDirection.Up };
                if (!doorOpenOrOpening)
                    continue;

                int doorSecId = doorSec.Id;
                for (int i = 0; i < ssCount; i++)
                {
                    if (m_visitStamp[i] != m_currentStamp)
                        continue;
                    if (subsectors[i].Sector.Id == doorSecId)
                        continue;
                    if (m_reachedViaDrop[i] && subsectors[i].Sector.SectorDamageSpecial != null)
                        continue;

                    // Verify BFS path to subsector i actually crosses THROUGH doorSec onto a distinct far-side sector
                    // (never stepping back off doorSec onto the approach side we entered from!).
                    int childAfterDoor = -1;
                    int parentBeforeDoor = -1;
                    int prevNode = i;
                    int doorWalk = m_parentNode[i];
                    int guard = 0;
                    bool passesThroughDoor = false;
                    while ((uint)doorWalk < (uint)ssCount && guard++ < 128)
                    {
                        if (subsectors[doorWalk].Sector.Id == doorSecId)
                        {
                            passesThroughDoor = true;
                            if (childAfterDoor < 0 && subsectors[prevNode].Sector.Id != doorSecId)
                                childAfterDoor = prevNode;
                            int p = m_parentNode[doorWalk];
                            while ((uint)p < (uint)ssCount && subsectors[p].Sector.Id == doorSecId && guard++ < 128)
                                p = m_parentNode[p];
                            parentBeforeDoor = p;
                            break;
                        }
                        prevNode = doorWalk;
                        doorWalk = m_parentNode[doorWalk];
                    }
                    if (!passesThroughDoor || childAfterDoor < 0)
                        continue;

                    int farSecId = subsectors[childAfterDoor].Sector.Id;
                    if ((uint)parentBeforeDoor < (uint)ssCount && subsectors[parentBeforeDoor].Sector.Id == farSecId)
                        continue;
                    if (playerSecId == doorSecId && m_timedRemoteDoorFromSecId >= 0 && farSecId == m_timedRemoteDoorFromSecId)
                        continue;

                    var box = subsectors[i].BoundingBox;
                    Vec2D c = new((box.Min.X + box.Max.X) * 0.5, (box.Min.Y + box.Max.Y) * 0.5);
                    if (IsInAvoidZone(c, world.Gametick))
                        continue;

                    bool unexplored = m_exploredStamp[i] != m_currentExploreEpoch;
                    // Permanent remote doors stay open forever: only follow through briefly when unexplored
                    // non-drop territory lies on the far side (never oscillate back through already-explored thin doors!).
                    if (!m_timedRemoteDoorIsClosing && !unexplored)
                        continue;
                    bool farIsDrop = m_reachedViaDrop[childAfterDoor] || subsectors[childAfterDoor].Sector.Floor.Z < doorSec.Floor.Z - MaxStepUpHeight;
                    bool goalIsDrop = m_reachedViaDrop[i];
                    if (!m_timedRemoteDoorIsClosing && (farIsDrop || goalIsDrop))
                        continue;
                    int tier = (!farIsDrop && !goalIsDrop && unexplored) ? 0
                        : ((!farIsDrop && unexplored) ? 1
                        : ((!farIsDrop && !goalIsDrop) ? 2
                        : (unexplored ? 3 : 4)));

                    double d = player.Position.XY.DistanceSquared(c);
                    if (tier < bestRushTier || (tier == bestRushTier && d < bestRushDist))
                    {
                        bestRushTier = tier;
                        bestRushDist = d;
                        goalNode = i;
                        goalPoint = c;
                        goalType = "timed_door";
                    }
                }
            }
        }

        // Two-tier goal scan for Priorities 2..5:
        //   Pass 0: finish all non-drop goals on the current ledge/elevation (monsters, exit, switches, doors, exploration)
        //   Pass 1: expand jumps/gaps/lifts (if not already expanded) and re-check non-drop goals
        //   Pass 2: voluntarily drop off irreversible >24u cliffs ONLY when no non-drop goal remains!
        int goalEntityId = -1;
        for (int goalPass = 0; goalPass < 3 && goalNode < 0; goalPass++)
        {
            bool allowDrop = goalPass == 2;
            if (goalPass == 1)
            {
                if (expandedJumps)
                    continue;
                ExpandBfsWithJumpsAndGaps(world, player, subsectors, segments, partners, allLines, lockDefs, blockAvoidZonesInBfs);
                expandedJumps = true;
            }

            // 2. Reachable living monster
            if (goalNode < 0)
            {
                double bestMobDist = double.MaxValue;
                for (var e = world.EntityManager.Head; e != null; e = e.Next)
                {
                    if (e.IsDisposed || e.IsPlayer || e.IsDead() || !e.Flags.Shootable() || e.Flags.Friendly())
                        continue;
                    if (!e.Flags.CountKill() && !e.Definition.Flags.CountKill())
                        continue;
                    if (m_skipEntityUntilTick.TryGetValue(e.Id, out int skipUntil) && world.Gametick < skipUntil)
                        continue;
                    if (IsInAvoidZone(e.Position.XY, world.Gametick))
                        continue;
                    int ssId = world.ToSubsector(e.Position.X, e.Position.Y).Id;
                    if ((uint)ssId < (uint)ssCount && m_visitStamp[ssId] == m_currentStamp &&
                        (allowDrop || !m_reachedViaDrop[ssId]) &&
                        !(m_reachedViaDrop[ssId] && subsectors[ssId].Sector.SectorDamageSpecial != null))
                    {
                        double d = player.Position.XY.DistanceSquared(e.Position.XY);
                        if (d < bestMobDist)
                        {
                            bestMobDist = d;
                            goalNode = ssId;
                            goalPoint = e.Position.XY;
                            goalEntityId = e.Id;
                            goalType = "monster";
                        }
                    }
                }
            }

            // Track navigation progress toward an entity goal; if stalled > 4.5s, defer it so the bot advances to exit/other rooms
            if (goalEntityId != -1)
            {
                double curDistSq = player.Position.XY.DistanceSquared(goalPoint);
                if (goalEntityId != m_currentGoalEntityId)
                {
                    m_currentGoalEntityId = goalEntityId;
                    m_goalBestDistSq = curDistSq;
                    m_goalProgressTick = world.Gametick;
                }
                else if (curDistSq < m_goalBestDistSq - 32.0 * 32.0)
                {
                    m_goalBestDistSq = curDistSq;
                    m_goalProgressTick = world.Gametick;
                }
                else if (world.Gametick - m_goalProgressTick > 160)
                {
                    m_skipEntityUntilTick[goalEntityId] = world.Gametick + 35 * 18;
                    m_currentGoalEntityId = -1;
                    goalEntityId = -1;
                    goalNode = -1;
                    goalType = "none";
                }
            }

            // 3. Reachable Exit special line
            if (goalNode < 0 &&
                TryFindReachableExitGoal(world, player, allLines, ssCount, requiredPassHeight, lockDefs, allowDrop,
                    out int exitSs, out Vec2D exitPos, out Line? exitSw, out int exitLineId))
            {
                goalNode = exitSs;
                goalPoint = exitPos;
                goalSwitchLine = exitSw;
                goalType = "exit";
                goalLineId = exitLineId;
            }

            // 4. Fallback: reachable unactivated Use switch, narrow/tagged bar, CrossLine trigger,
            //    or repeatable remote timed door switch whose target door closed again while progression lies beyond it
            if (goalNode < 0)
            {
                int bestSwTier = int.MaxValue;
                double bestSwDist = double.MaxValue;
                double requiredHeight = Math.Max(MinPassClearance, player.Height);
                bool needMoreProgress = HasUnreachedKeyOrExit(world, player, ssCount);
                for (int i = 0; i < allLines.Count; i++)
                {
                    var line = allLines[i];
                    if (!line.HasSpecial || !line.Special.IsSectorMove())
                        continue;
                    // Wide two-sided openable doors are navigated through via BFS & Priority 4.5, never stopped at as dead-end switches
                    if (IsWalkThroughDoorLine(player, line, lockDefs))
                        continue;
                    // Repeatable lifts (both CrossLine and UseLine) are handled via LiftRide bridges (and Priority 1.2 for keys),
                    // never chased as idle Priority 4 switches (avoids looping on dead-end powerup pillars like MAP06 L369/L458!)
                    if (line.Flags.Repeat && IsLiftLineSpecial(line.Special.LineSpecialType))
                        continue;
                    // Never intentionally seek out DoorClose / DoorWaitClose trap triggers as progression switches!
                    if (line.Special.LineSpecialType is ZDoomLineSpecialType.DoorClose or ZDoomLineSpecialType.DoorWaitClose)
                        continue;
                    // For narrow/tagged door-ceiling switches or bars, skip once their target sectors are already open or rising
                    if (line.Special.IsCeilingMove() && !HasUnopenedLockTarget(world, line, requiredHeight))
                        continue;
                    bool isRepeatableRemoteDoor = line.Flags.Repeat && line.Special.IsCeilingMove() &&
                                                  !IsLocalDoorCeilingLine(line) && line.SectorTag != 0;
                    if (isRepeatableRemoteDoor)
                    {
                        // Only press repeatable remote timed door switches (e.g. MAP09 L455 -> s101, L358..L360 -> s130/s100/s129)
                        // while keys/exit remain unreachable and their target wall is currently shut and idle!
                        if (!needMoreProgress || HasActiveSectorMoveOnTarget(world, line))
                            continue;
                    }
                    else if (line.Activated)
                    {
                        continue;
                    }
                    if (m_skipLineUntilTick.TryGetValue(line.Id, out int skipLineUntil) && world.Gametick < skipLineUntil)
                        continue;
                    bool isUse = (line.Flags.Activations & LineActivations.UseLine) != 0 &&
                                 line.Special.CanActivate(player, line, ActivationContext.UseLine, lockDefs, out _);
                    bool isCross = !isUse && (line.Flags.Activations & LineActivations.CrossLine) != 0 &&
                                   line.Special.CanActivate(player, line, ActivationContext.CrossLine, lockDefs, out _);
                    if (!isUse && !isCross)
                        continue;

                    if (!TryComputeSwitchStandPoint(
                            world, player, line, isUse, isCross, isShoot: false, ssCount, requiredHeight,
                            wallClearRadius: 0.0, lockDefs, out Vec2D standPos, out int ssId))
                    {
                        continue;
                    }
                    if (!allowDrop && m_reachedViaDrop[ssId])
                        continue;
                    if (m_reachedViaDrop[ssId] && subsectors[ssId].Sector.SectorDamageSpecial != null)
                        continue;

                    // Tier 0: permanent one-time switches/triggers AND never-yet-tried repeatable remote wall-door switches
                    //         once no unactivated permanent floor/stair builder sits within 640u (so local stairs like MAP09
                    //         L380/L180 are always raised BEFORE tripping L455, while nearby fresh wall switches like L455
                    //         or L143 are never preempted by distant cross-map switches!).
                    // Tier 1: fresh repeatable remote wall-door switch deferred behind a nearby (<640u) unactivated floor/stair builder.
                    // Tier 2+: already-tried repeatable remote wall-door switches in round-robin order (e.g. MAP09 s98 L358..L360).
                    int swTier = 0;
                    if (isRepeatableRemoteDoor)
                    {
                        int tryCnt = m_remoteDoorSwitchTryCount.GetValueOrDefault(line.Id);
                        if (tryCnt > 0)
                        {
                            swTier = 1 + tryCnt;
                        }
                        else if (HasNearbyUnactivatedFloorBuilder(allLines, standPos, 640.0))
                        {
                            swTier = 1;
                        }
                    }
                    double d = player.Position.XY.DistanceSquared(standPos);
                    if (swTier < bestSwTier || (swTier == bestSwTier && d < bestSwDist))
                    {
                        bestSwTier = swTier;
                        bestSwDist = d;
                        goalNode = ssId;
                        goalPoint = standPos;
                        goalSwitchLine = isUse ? line : null;
                        goalType = isUse ? "switch" : "cross_trigger";
                        goalLineId = line.Id;
                    }
                }
            }

            // 4.5. Reachable closed openable door leading into an unexplored room (leave current room & advance!)
            if (goalNode < 0)
            {
                double bestDoorDist = double.MaxValue;
                for (int i = 0; i < allLines.Count; i++)
                {
                    var line = allLines[i];
                    if (line.Back == null || !IsOpenableDoorLine(player, line, lockDefs) || !IsLineClosedDoor(line, player))
                        continue;
                    if (m_skipLineUntilTick.TryGetValue(line.Id, out int skipDoorUntil) && world.Gametick < skipDoorUntil)
                        continue;

                    // Check if the room on the far side of this door has unexplored subsectors reachable via BFS.
                    // One-way UseLine doors (e.g. MAP09 L329 on s101, L97 on s77) can ONLY be activated from line.Front:
                    // if line.Front is not reachable in BFS, never route to backStand on the unopenable sp=0 back face!
                    int frontSecId = line.Front.Sector.Id;
                    int backSecId = line.Back.Sector.Id;
                    bool isCrossDoor = (line.Flags.Activations & LineActivations.CrossLine) != 0 &&
                                       line.Special.CanActivate(player, line, ActivationContext.CrossLine, lockDefs, out _);
                    if (!isCrossDoor)
                    {
                        bool frontSideReachable = false;
                        Vec2D lineMid = line.Segment.FromTime(0.5);
                        for (int fa = 0; fa < 4 && !frontSideReachable; fa++)
                        {
                            double fOff = fa switch { 0 => 6.0, 1 => 20.0, 2 => 28.0, _ => 44.0 };
                            Vec2D fProbe = ComputeLineStandPoint(line, frontSecId, offset: fOff);
                            var fSsObj = world.ToSubsector(fProbe.X, fProbe.Y);
                            if ((uint)fSsObj.Id < (uint)ssCount &&
                                m_visitStamp[fSsObj.Id] == m_currentStamp &&
                                (allowDrop || !m_reachedViaDrop[fSsObj.Id]) &&
                                (fSsObj.Sector.Id == frontSecId ||
                                 (fSsObj.Sector.Ceiling.Z - fSsObj.Sector.Floor.Z >= requiredPassHeight &&
                                  !IsUseRayBlockedByOtherWall(world, fProbe, lineMid, line))))
                            {
                                frontSideReachable = true;
                            }
                        }
                        if (!frontSideReachable)
                            continue;
                    }

                    int farSs = -1;
                    Vec2D farPos = Vec2D.Zero;

                    double backRefZ = IsLocalLoweringFloorDoorLine(line) ? line.Front.Sector.Floor.Z : line.Back.Sector.Floor.Z;
                    for (int attempt = 0; attempt < 2 && farSs < 0; attempt++)
                    {
                        double probeOffset = attempt == 0 ? 44.0 : 28.0;
                        Vec2D frontStand = ComputeLineStandPoint(line, frontSecId, offset: probeOffset);
                        Vec2D backStand = ComputeLineStandPoint(line, backSecId, offset: probeOffset);
                        int frontSs = world.ToSubsector(frontStand.X, frontStand.Y).Id;
                        int backSs = world.ToSubsector(backStand.X, backStand.Y).Id;
                        if ((uint)frontSs < (uint)ssCount && m_visitStamp[frontSs] == m_currentStamp &&
                            subsectors[frontSs].Sector.Floor.Z >= line.Front.Sector.Floor.Z - MaxStepUpHeight &&
                            (allowDrop || !m_reachedViaDrop[frontSs]) &&
                            m_exploredStamp[frontSs] != m_currentExploreEpoch && !IsInAvoidZone(frontStand, world.Gametick))
                        {
                            farSs = frontSs;
                            farPos = frontStand;
                        }
                        else if ((uint)backSs < (uint)ssCount && m_visitStamp[backSs] == m_currentStamp &&
                                 subsectors[backSs].Sector.Floor.Z >= backRefZ - MaxStepUpHeight &&
                                 (allowDrop || !m_reachedViaDrop[backSs]) &&
                                 m_exploredStamp[backSs] != m_currentExploreEpoch && !IsInAvoidZone(backStand, world.Gametick))
                        {
                            farSs = backSs;
                            farPos = backStand;
                        }
                    }

                    if (farSs < 0)
                        continue;

                    double d = player.Position.XY.DistanceSquared(farPos);
                    if (d < bestDoorDist)
                    {
                        bestDoorDist = d;
                        goalNode = farSs;
                        goalPoint = farPos;
                        goalType = "door";
                        goalLineId = line.Id;
                    }
                }
            }

            // 5. Continuous exploration: nearest reachable unvisited subsector (strongly preferring OTHER rooms/sectors)
            if (goalNode < 0)
            {
                double bestExpScore = double.MaxValue;
                Vec2D pPos = player.Position.XY;
                int curSecId = player.Sector.Id;
                for (int i = 0; i < ssCount; i++)
                {
                    if (m_visitStamp[i] != m_currentStamp || i == startId || m_exploredStamp[i] == m_currentExploreEpoch)
                        continue;
                    if (!allowDrop && m_reachedViaDrop[i])
                        continue;
                    // Never voluntarily jump off an irreversible >24u cliff into a dead-end damaging lava/slime pit
                    // for idle exploration when no Key, Exit, Switch, Monster, or Door exists down there!
                    if (m_reachedViaDrop[i] && subsectors[i].Sector.SectorDamageSpecial != null)
                        continue;
                    var box = subsectors[i].BoundingBox;
                    Vec2D c = new((box.Min.X + box.Max.X) * 0.5, (box.Min.Y + box.Max.Y) * 0.5);
                    if (IsInAvoidZone(c, world.Gametick))
                        continue;
                    double dist = pPos.Distance(c);
                    if (dist < 36.0)
                        continue;
                    // Strongly prefer leaving the current sector/room over exploring corners of the same room
                    double score = dist + (subsectors[i].Sector.Id == curSecId ? 900.0 : 0.0);
                    if (score < bestExpScore)
                    {
                        bestExpScore = score;
                        goalNode = i;
                        goalPoint = c;
                        goalType = "explore";
                    }
                }
            }

            // 5.5. Before falling back to irreversible cliff drops (goalPass == 2), check if an adjacent wall/alcove
            //      is actively lowering into walkable elevation (e.g. MAP08 s94 revealing bridge switch L572) or an
            //      adjacent bridge is actively rising out of a pit (e.g. MAP08 s80 rising back from -72 lava):
            //      approach and wait calmly instead of jumping into a hazard pit!
            if (goalNode < 0 && goalPass == 1)
            {
                double bestWaitDist = double.MaxValue;
                Vec2D pPos = player.Position.XY;
                for (int i = 0; i < ssCount; i++)
                {
                    if (m_visitStamp[i] != m_currentStamp || m_reachedViaDrop[i])
                        continue;
                    var ss = subsectors[i];
                    var curSec = ss.Sector;
                    double curZ = curSec.Floor.Z;
                    int segEnd = ss.SegIndex + ss.SegCount;
                    for (int s = ss.SegIndex; s < segEnd; s++)
                    {
                        int pid = partners[s];
                        if ((uint)pid >= (uint)ssCount)
                            continue;
                        var adjSec = subsectors[pid].Sector;
                        if (adjSec.Id == curSec.Id || adjSec.ActiveFloorMove is not { } fm)
                            continue;
                        if (adjSec.Ceiling.Z - fm.DestZ < requiredPassHeight ||
                            Math.Min(curSec.Ceiling.Z, adjSec.Ceiling.Z) - Math.Max(curZ, fm.DestZ) < requiredPassHeight)
                            continue;

                        bool loweringWall = adjSec.Floor.Z > curZ + MaxStepUpHeight &&
                                            fm.MoveDirection == MoveDirection.Down &&
                                            fm.DestZ <= curZ + MaxStepUpHeight;
                        bool risingBridge = adjSec.Floor.Z < curZ - MaxStepUpHeight &&
                                            fm.MoveDirection == MoveDirection.Up &&
                                            fm.DestZ >= curZ - MaxStepUpHeight;
                        if (!loweringWall && !risingBridge)
                            continue;

                        ref var seg = ref segments[s];
                        if (seg.LineId >= 0 && (uint)seg.LineId < (uint)allLines.Count)
                        {
                            var bl = allLines[seg.LineId];
                            if (bl.Back == null || bl.Flags.Blocking.Players || bl.Flags.Blocking.Everything ||
                                bl.Flags.Blocking.PlayersMbf21 || bl.Flags.Blocking.LegacyImpassible)
                                continue;
                        }

                        Vec2D mid = new((seg.Start.X + seg.End.X) * 0.5, (seg.Start.Y + seg.End.Y) * 0.5);
                        Vec2D outDir = ComputeOutwardSegNormal(world, in seg, curSec.Id, mid);
                        Vec2D waitPt = (outDir.X != 0 || outDir.Y != 0)
                            ? new Vec2D(mid.X - outDir.X * 32.0, mid.Y - outDir.Y * 32.0)
                            : mid;
                        if (world.ToSubsector(waitPt.X, waitPt.Y).Sector.Id != curSec.Id)
                        {
                            var box = ss.BoundingBox;
                            waitPt = new Vec2D((box.Min.X + box.Max.X) * 0.5, (box.Min.Y + box.Max.Y) * 0.5);
                        }
                        double d = pPos.DistanceSquared(waitPt);
                        if (d < bestWaitDist)
                        {
                            bestWaitDist = d;
                            goalNode = i;
                            goalPoint = waitPt;
                            goalType = "waiting_floor";
                            m_waitingFloorSectorId = adjSec.Id;
                            m_waitingFloorPos = mid;
                        }
                    }
                }
            }
        }

        if (goalEntityId == -1)
            m_currentGoalEntityId = -1;

        // Track navigation progress toward a switch/door/bar line goal; if genuinely stalled, defer it so the bot moves on.
        // Track monotonic BFS hop count alongside straight-line distance so U-shaped corridors & pit/teleporter detours
        // (e.g. MAP04 s67 -> s110 -> s120 -> L532 -> s111 -> L553) never falsely time out while making real graph progress!
        if (goalLineId != -1 && goalType is "key_switch" or "key_cross" or "key_shoot" or "switch" or "cross_trigger" or "door" or "key_bar")
        {
            int curHops = 0;
            for (int w = goalNode; w != -1 && curHops < 512; w = m_parentNode[w])
                curHops++;
            double curDistSq = player.Position.XY.DistanceSquared(goalPoint);
            bool isCriticalSwitch = goalType is "key_switch" or "key_cross" or "key_shoot";
            bool activelyMakingWay = curDistSq > 160.0 * 160.0 && StuckSeconds < 2.5 &&
                                     world.Gametick - m_lastMeaningfulProgressTick < 140;
            int stallLimit = isCriticalSwitch ? 350 : 210;
            if (goalLineId != m_trackedLineGoalId)
            {
                m_trackedLineGoalId = goalLineId;
                m_lineGoalBestDistSq = curDistSq;
                m_lineGoalBestHops = curHops;
                m_lineGoalProgressTick = world.Gametick;
            }
            else if (curDistSq < m_lineGoalBestDistSq - 32.0 * 32.0 || curHops < m_lineGoalBestHops || activelyMakingWay)
            {
                if (curDistSq < m_lineGoalBestDistSq)
                    m_lineGoalBestDistSq = curDistSq;
                if (curHops < m_lineGoalBestHops)
                    m_lineGoalBestHops = curHops;
                m_lineGoalProgressTick = world.Gametick;
            }
            else if (world.Gametick - m_lineGoalProgressTick > stallLimit)
            {
                int skipUntil = world.Gametick + 35 * (isCriticalSwitch ? 8 : 18);
                m_skipLineUntilTick[goalLineId] = skipUntil;
                // If this stalled line is part of a multi-line tagged bar/switch group (e.g. 16-line Red-Key bars),
                // defer sibling lines sharing the same tag together so the bot doesn't cycle through all 16 lines!
                if ((uint)goalLineId < (uint)allLines.Count && allLines[goalLineId].SectorTag != 0)
                {
                    int tag = allLines[goalLineId].SectorTag;
                    for (int li = 0; li < allLines.Count; li++)
                    {
                        if (allLines[li].SectorTag == tag && allLines[li].HasSpecial)
                            m_skipLineUntilTick[allLines[li].Id] = skipUntil;
                    }
                }
                m_trackedLineGoalId = -1;
                m_lineGoalBestHops = int.MaxValue;
                goalNode = -1;
                goalLineId = -1;
                goalType = "none";
            }
        }
        else
        {
            m_trackedLineGoalId = -1;
            m_lineGoalBestHops = int.MaxValue;
        }

        // Last-resort sealed-room un-trap: if NO goal at all was found (fully explored sealed room with no
        // doors/keys/exits), retry any deferred unactivated one-shot Use switch (e.g. MAP15 L634 in citadel)
        // rather than idling until its 45s skip timer expires!
        if (goalNode < 0 && m_skipLineUntilTick.Count > 0)
        {
            double bestRetryDist = double.MaxValue;
            for (int i = 0; i < allLines.Count; i++)
            {
                var line = allLines[i];
                if (!line.HasSpecial || !line.Special.IsSectorMove() || line.Activated || line.Flags.Repeat)
                    continue;
                if (IsWalkThroughDoorLine(player, line, lockDefs))
                    continue;
                if (line.Special.LineSpecialType is ZDoomLineSpecialType.DoorClose or ZDoomLineSpecialType.DoorWaitClose)
                    continue;
                if (line.Special.IsCeilingMove() && !HasUnopenedLockTarget(world, line, requiredPassHeight))
                    continue;
                bool isUse = (line.Flags.Activations & LineActivations.UseLine) != 0 &&
                             line.Special.CanActivate(player, line, ActivationContext.UseLine, lockDefs, out _);
                if (!isUse)
                    continue;
                if (!TryComputeSwitchStandPoint(world, player, line, isUse: true, isCross: false, isShoot: false,
                        ssCount, requiredPassHeight, wallClearRadius: 0.0, lockDefs, out Vec2D standPos, out int ssId))
                    continue;
                double d = player.Position.XY.DistanceSquared(standPos);
                if (d < bestRetryDist)
                {
                    bestRetryDist = d;
                    goalNode = ssId;
                    goalPoint = standPos;
                    goalSwitchLine = line;
                    goalType = "switch";
                    goalLineId = line.Id;
                }
            }
        }

        m_currentGoalType = goalType;
        m_currentGoalPos = goalPoint;
        m_currentGoalLineId = goalLineId;
        m_rushingTimedKey = goalNode >= 0 &&
                            (goalType == "key_lowering" ||
                             (goalType == "key" && keyGoalIsTimed) ||
                             (goalType == "timed_door" && m_timedRemoteDoorIsClosing));

        if (goalNode < 0)
            return false;

        // Reconstruct subsector/segment chain start -> goalNode
        m_nodeChain.Clear();
        m_segChain.Clear();
        int walk = goalNode;
        while (walk != -1)
        {
            m_nodeChain.Add(walk);
            m_segChain.Add(m_parentSeg[walk]);
            walk = m_parentNode[walk];
        }

        // Emit portal waypoints from start -> goal
        for (int i = m_nodeChain.Count - 2; i >= 0; i--)
        {
            int nextSsId = m_nodeChain[i];
            int prevSsId = m_nodeChain[i + 1];
            int segIdx = m_segChain[i];

            var jumpKind = (WaypointKind)m_parentJumpKind[nextSsId];
            if (jumpKind == WaypointKind.TeleportCross)
            {
                // Approach the front side of the teleporter line, then walk cleanly across to the back side!
                Vec2D frontPos = m_parentRunwayPos[nextSsId];
                Vec2D backPos = m_parentLaunchEdge[nextSsId];
                Vec2D destPos = m_entryPos[nextSsId];
                double frontZ = world.ToSubsector(frontPos.X, frontPos.Y).Sector.Floor.Z;
                double destZ = subsectors[nextSsId].Sector.Floor.Z;
                m_path.Add(new Waypoint(frontPos, null, WaypointKind.Walk, targetFloorZ: frontZ));
                m_path.Add(new Waypoint(backPos, null, WaypointKind.TeleportCross, launchEdge: destPos, targetFloorZ: destZ));
                continue;
            }
            if (jumpKind == WaypointKind.LiftRide)
            {
                int planIdx = m_parentLiftPlanIdx[nextSsId];
                if ((uint)planIdx < (uint)m_bfsLiftPlans.Count)
                {
                    var lp = m_bfsLiftPlans[planIdx];
                    double callZ = world.ToSubsector(lp.CallPos.X, lp.CallPos.Y).Sector.Floor.Z;
                    m_path.Add(new Waypoint(lp.CallPos, null, WaypointKind.Walk, targetFloorZ: callZ));
                    m_path.Add(new Waypoint(lp.ExitPos, lp.CallLine, WaypointKind.LiftRide, lp.BoardWaitPos, lp.TargetTopZ, planIdx));
                }
                continue;
            }
            if (jumpKind != WaypointKind.Walk)
            {
                Vec2D runwayPos = m_parentRunwayPos[nextSsId];
                Vec2D launchEdge = m_parentLaunchEdge[nextSsId];
                double prevFloorZ = subsectors[prevSsId].Sector.Floor.Z;

                // If runwayPos sits behind a doorway or narrow takeoff threshold that earlier plain Walk waypoints
                // already stepped across toward launchEdge, trim those redundant forward-inside-the-runway waypoints
                // so the bot never walks through an opened door only to U-turn backwards out of it to reach runwayPos!
                // (Closed door waypoints stay intact so the bot always walks up to open closed doors first.)
                if (jumpKind is WaypointKind.GapSprint or WaypointKind.GapJump)
                {
                    Vec2D launchVec = launchEdge - runwayPos;
                    double runwayLen = launchVec.Length();
                    if (runwayLen > 12.0)
                    {
                        Vec2D launchDir = new(launchVec.X / runwayLen, launchVec.Y / runwayLen);
                        while (m_path.Count > 0)
                        {
                            var tail = m_path[^1];
                            if (tail.Kind != WaypointKind.Walk || Math.Abs(tail.TargetFloorZ - prevFloorZ) > MaxStepUpHeight)
                                break;
                            if (tail.TriggerLine != null && IsLineClosedDoor(tail.TriggerLine, player))
                                break;
                            Vec2D rel = tail.Position - runwayPos;
                            double along = rel.X * launchDir.X + rel.Y * launchDir.Y;
                            double perp = Math.Abs(rel.X * launchDir.Y - rel.Y * launchDir.X);
                            if (along > 4.0 && along <= runwayLen + 24.0 && perp <= 44.0)
                                m_path.RemoveAt(m_path.Count - 1);
                            else
                                break;
                        }
                    }
                }

                // First walk cleanly onto the takeoff approach/runway spot, then launch straight onto the landing ledge!
                m_path.Add(new Waypoint(runwayPos, null, WaypointKind.Walk, targetFloorZ: prevFloorZ));
                m_path.Add(new Waypoint(
                    m_entryPos[nextSsId],
                    null,
                    jumpKind,
                    launchEdge,
                    subsectors[nextSsId].Sector.Floor.Z));
                continue;
            }

            if ((uint)segIdx >= (uint)segments.Length)
                continue;

            ref var seg = ref segments[segIdx];
            Line? portalLine = (seg.LineId >= 0 && (uint)seg.LineId < (uint)allLines.Count) ? allLines[seg.LineId] : null;
            var prevSec = subsectors[prevSsId].Sector;
            var nextSec = subsectors[nextSsId].Sector;

            if (portalLine != null)
            {
                int prevSecId = prevSec.Id;
                int nextSecId = nextSec.Id;
                bool isFloorDoorLine = IsLocalLoweringFloorDoorLine(portalLine, requiredPassHeight);
                bool closedDoor = prevSecId != nextSecId && IsLineClosedDoor(portalLine, player);
                bool movingDoor = prevSecId != nextSecId &&
                                  (prevSec.ActiveCeilingMove != null || nextSec.ActiveCeilingMove != null ||
                                   (isFloorDoorLine && (prevSec.ActiveFloorMove != null || nextSec.ActiveFloorMove != null)));
                bool isDoorPortal = closedDoor || movingDoor;

                if (isDoorPortal)
                {
                    // Distinguish entering a closed door sector (emit approach + passThrough) from exiting
                    // the far face of a door sector we just entered (emit forward exit only — never emit a
                    // backwards approach waypoint that turns the player around inside the doorway!).
                    bool exitingDoorSector = prevSec.Ceiling.Z - prevSec.Floor.Z < requiredPassHeight ||
                                             ((prevSec.ActiveCeilingMove != null || (isFloorDoorLine && prevSec.ActiveFloorMove != null)) &&
                                              nextSec.Ceiling.Z - nextSec.Floor.Z >= requiredPassHeight);

                    if (exitingDoorSector && !IsOpenableDoorLineFromSide(player, portalLine, prevSecId, lockDefs))
                    {
                        Vec2D exitForward = ComputeLineStandPoint(portalLine, nextSecId, offset: 28.0);
                        if (m_path.Count == 0 || m_path[^1].Position.DistanceSquared(exitForward) > 16.0 * 16.0)
                            m_path.Add(new Waypoint(exitForward, null, WaypointKind.Walk, targetFloorZ: nextSec.Floor.Z));
                    }
                    else if (exitingDoorSector && m_path.Count > 0 && m_path[^1].TriggerLine != null)
                    {
                        Vec2D exitForward = ComputeLineStandPoint(portalLine, nextSecId, offset: 28.0);
                        m_path.Add(new Waypoint(exitForward, null, WaypointKind.Walk, targetFloorZ: nextSec.Floor.Z));
                    }
                    else
                    {
                        if (closedDoor)
                        {
                            Vec2D approach = ComputeLineStandPoint(portalLine, prevSecId, offset: 30.0);
                            if (world.ToSubsector(approach.X, approach.Y).Sector.Floor.Z < prevSec.Floor.Z - MaxStepUpHeight)
                            {
                                Vec2D closer = ComputeLineStandPoint(portalLine, prevSecId, offset: 18.0);
                                if (world.ToSubsector(closer.X, closer.Y).Sector.Floor.Z >= prevSec.Floor.Z - MaxStepUpHeight)
                                    approach = closer;
                                else
                                    approach = ComputeLineStandPoint(portalLine, prevSecId, offset: 12.0);
                            }
                            m_path.Add(new Waypoint(approach, portalLine, WaypointKind.Walk, targetFloorZ: prevSec.Floor.Z));
                        }
                        Vec2D passThrough = ComputeLineStandPoint(portalLine, nextSecId, offset: 24.0);
                        double passZ = isFloorDoorLine ? prevSec.Floor.Z : nextSec.Floor.Z;
                        m_path.Add(new Waypoint(passThrough, portalLine, WaypointKind.Walk, targetFloorZ: passZ));
                    }
                }
                else if (prevSecId != nextSecId)
                {
                    Vec2D wpPos = m_entryPos[nextSsId];
                    if (prevSec.Floor.Z - nextSec.Floor.Z > MaxStepUpHeight)
                    {
                        // Intentional BFS drop-down: on long cliff edges, align the drop point toward the next
                        // waypoint/goal (inset 24u from endpoints, verified landing in nextSec) and step 28u past
                        // the lip so the bot drops directly toward its destination without overshooting sideways!
                        double sdx = seg.End.X - seg.Start.X;
                        double sdy = seg.End.Y - seg.Start.Y;
                        double segLen = Math.Sqrt(sdx * sdx + sdy * sdy);
                        if (segLen > 56.0)
                        {
                            Vec2D lookAhead = i > 0 ? m_entryPos[m_nodeChain[i - 1]] : goalPoint;
                            double tProj = ((lookAhead.X - seg.Start.X) * sdx + (lookAhead.Y - seg.Start.Y) * sdy) / (segLen * segLen);
                            double insetT = 24.0 / segLen;
                            double tClamp = Math.Clamp(tProj, insetT, 1.0 - insetT);
                            Vec2D candEdge = new(seg.Start.X + sdx * tClamp, seg.Start.Y + sdy * tClamp);
                            Vec2D candOut = ComputeOutwardSegNormal(world, in seg, prevSecId, candEdge);
                            if (candOut.X != 0 || candOut.Y != 0)
                            {
                                Vec2D candLand = new(candEdge.X + candOut.X * 28.0, candEdge.Y + candOut.Y * 28.0);
                                bool candSafe = world.ToSubsector(candLand.X, candLand.Y).Sector.Id == nextSecId &&
                                                !IsPointBlockedBySolidWall(world, player, candEdge, prevSec.Floor.Z, player.Radius - 1.0, lockDefs) &&
                                                !IsPointBlockedBySolidWall(world, player, candLand, nextSec.Floor.Z, player.Radius - 1.0, lockDefs);
                                if (candSafe && prevSec.Floor.Z - nextSec.Floor.Z > 64.0)
                                {
                                    // Never shift a high drop edge if the outward normal, forward look-ahead, OR actual
                                    // approach launch trajectory (prevPt -> candEdge) carries over a deeper pit or slime!
                                    double dropH = prevSec.Floor.Z - nextSec.Floor.Z;
                                    double fallCarry = Math.Clamp(11.0 * Math.Sqrt(2.0 * dropH), 120.0, 320.0);
                                    Vec2D toLook = lookAhead - candEdge;
                                    double toLookLen = toLook.Length();
                                    Vec2D dirLook = toLookLen > 1.0 ? new Vec2D(toLook.X / toLookLen, toLook.Y / toLookLen) : candOut;
                                    Vec2D prevPt = m_path.Count > 0 ? m_path[^1].Position : player.Position.XY;
                                    Vec2D fromPrev = candEdge - prevPt;
                                    double fromPrevLen = fromPrev.Length();
                                    Vec2D dirApproach = fromPrevLen > 1.0 ? new Vec2D(fromPrev.X / fromPrevLen, fromPrev.Y / fromPrevLen) : candOut;
                                    for (double d = 40.0; d <= fallCarry && candSafe; d += 40.0)
                                    {
                                        for (int m = 0; m < 3; m++)
                                        {
                                            Vec2D probeDir = m switch { 0 => candOut, 1 => dirLook, _ => dirApproach };
                                            Vec2D farPt = new(candEdge.X + probeDir.X * d, candEdge.Y + probeDir.Y * d);
                                            // Check solid wall blocking at upper drop height (airborne player flies over lower walls!)
                                            if (IsRayBlockedBySolidLine(world, player, candEdge, farPt, prevSec.Floor.Z, lockDefs))
                                                continue;
                                            var farSec = world.ToSubsector(farPt.X, farPt.Y).Sector;
                                            if (farSec.Floor.Z < nextSec.Floor.Z - MaxStepUpHeight ||
                                                (farSec.SectorDamageSpecial != null && nextSec.SectorDamageSpecial == null))
                                            {
                                                candSafe = false;
                                                break;
                                            }
                                        }
                                    }
                                }
                                if (candSafe)
                                    wpPos = candEdge;
                            }
                        }

                        Vec2D dropOut = ComputeOutwardSegNormal(world, in seg, prevSecId, wpPos);
                        if (dropOut.X != 0 || dropOut.Y != 0)
                            wpPos = new Vec2D(wpPos.X + dropOut.X * 28.0, wpPos.Y + dropOut.Y * 28.0);
                    }
                    if (m_path.Count == 0 || m_path[^1].Position.DistanceSquared(wpPos) > 20.0 * 20.0)
                        m_path.Add(new Waypoint(wpPos, null, WaypointKind.Walk, targetFloorZ: nextSec.Floor.Z));
                }
            }
            else
            {
                // Internal BSP miniseg between convex regions (routes around interior pillars/corners)
                Vec2D wpPos = m_entryPos[nextSsId];
                if (prevSec.Id != nextSec.Id && prevSec.Floor.Z - nextSec.Floor.Z > MaxStepUpHeight)
                {
                    Vec2D dropOut = ComputeOutwardSegNormal(world, in seg, prevSec.Id, wpPos);
                    if (dropOut.X != 0 || dropOut.Y != 0)
                        wpPos = new Vec2D(wpPos.X + dropOut.X * 28.0, wpPos.Y + dropOut.Y * 28.0);
                }
                if (m_path.Count == 0 || m_path[^1].Position.DistanceSquared(wpPos) > 28.0 * 28.0)
                    m_path.Add(new Waypoint(wpPos, null, WaypointKind.Walk, targetFloorZ: nextSec.Floor.Z));
            }
        }

        WaypointKind finalKind = goalIsShootSwitch
            ? WaypointKind.ShootSwitch
            : (goalSwitchLine != null ? WaypointKind.ExitOrSwitch : WaypointKind.Walk);
        m_path.Add(new Waypoint(goalPoint, goalSwitchLine, finalKind, targetFloorZ: subsectors[goalNode].Sector.Floor.Z));

        // Trim immediate backwards BSP-midpoint zig-zags when the second same-elevation waypoint is cleanly visible ahead
        // (prevents curved walkways like MAP06 s119 from snapping backwards every replan cycle!)
        while (m_path.Count >= 2 &&
               m_path[0].Kind == WaypointKind.Walk && m_path[0].TriggerLine == null &&
               Math.Abs(m_path[0].TargetFloorZ - player.Position.Z) <= MaxStepUpHeight &&
               m_path[1].Kind == WaypointKind.Walk && m_path[1].TriggerLine == null &&
               Math.Abs(m_path[1].TargetFloorZ - player.Position.Z) <= MaxStepUpHeight)
        {
            Vec2D to0 = m_path[0].Position - player.Position.XY;
            Vec2D seg01 = m_path[1].Position - m_path[0].Position;
            Vec2D to1 = m_path[1].Position - player.Position.XY;
            if (to0.X * seg01.X + to0.Y * seg01.Y >= 0.0 || to1.LengthSquared() > 220.0 * 220.0)
                break;
            if (!IsSegmentClearOfBarriers(world, player, player.Position.XY, m_path[1].Position, player.Position.Z, DirectClearRadius, null, avoidDropOff: true))
                break;
            m_path.RemoveAt(0);
        }

        return true;
    }

    private bool TryFindReachableExitGoal(
        WorldBase world,
        Player player,
        List<Line> allLines,
        int ssCount,
        double requiredPassHeight,
        Resources.Definitions.Locks.LockDefinitions lockDefs,
        bool allowDrop,
        out int exitSsId,
        out Vec2D exitPos,
        out Line? exitSwitchLine,
        out int exitLineId)
    {
        exitSsId = -1;
        exitPos = Vec2D.Zero;
        exitSwitchLine = null;
        exitLineId = -1;
        double bestExitDist = double.MaxValue;

        for (int i = 0; i < allLines.Count; i++)
        {
            var line = allLines[i];
            if (!line.Special.IsExitSpecial())
                continue;
            if (m_skipLineUntilTick.TryGetValue(line.Id, out int skipExitUntil) && world.Gametick < skipExitUntil)
                continue;

            bool isUse = (line.Flags.Activations & LineActivations.UseLine) != 0 &&
                         line.Special.CanActivate(player, line, ActivationContext.UseLine, lockDefs, out _);
            bool isCross = !isUse && (line.Flags.Activations & LineActivations.CrossLine) != 0 &&
                           line.Special.CanActivate(player, line, ActivationContext.CrossLine, lockDefs, out _);
            if (!isUse && !isCross)
                continue;
            Vec2D standPos = Vec2D.Zero;
            int ssId = -1;
            bool foundStand = TryComputeSwitchStandPoint(
                world, player, line, isUse: isUse || !isCross, isCross: isCross, isShoot: false,
                ssCount, requiredPassHeight, wallClearRadius: 0.0, lockDefs, out standPos, out ssId);

            if (!foundStand && isUse)
            {
                Vec2D lineMid = line.Segment.FromTime(0.5);
                int frontSecId = line.Front.Sector.Id;
                for (int attempt = 0; attempt < 3 && !foundStand; attempt++)
                {
                    double off = attempt switch { 0 => 28.0, 1 => 36.0, _ => 20.0 };
                    Vec2D cand = ComputeLineStandPoint(line, frontSecId, offset: off);
                    var candSs = world.ToSubsector(cand.X, cand.Y);
                    if ((uint)candSs.Id < (uint)ssCount && m_visitStamp[candSs.Id] == m_currentStamp &&
                        candSs.Sector.Ceiling.Z - candSs.Sector.Floor.Z >= requiredPassHeight &&
                        !IsInAvoidZone(cand, world.Gametick) &&
                        !IsUseRayBlockedByOtherWall(world, cand, lineMid, line))
                    {
                        standPos = cand;
                        ssId = candSs.Id;
                        foundStand = true;
                    }
                }
            }

            if (!foundStand || (!allowDrop && m_reachedViaDrop[ssId]))
                continue;

            double d = player.Position.XY.DistanceSquared(standPos);
            if (d < bestExitDist)
            {
                bestExitDist = d;
                exitSsId = ssId;
                exitPos = standPos;
                exitSwitchLine = isUse ? line : null;
                exitLineId = line.Id;
            }
        }

        return exitSsId >= 0;
    }

    private static bool IsKeySectorActivelyTimed(Sector keySec)
    {
        if (keySec.ActiveFloorMove != null || keySec.ActiveCeilingMove != null)
            return true;
        var lines = keySec.Lines;
        for (int i = 0; i < lines.Length; i++)
        {
            var l = lines[i];
            if (l.Back == null)
                continue;
            var adj = l.Front.Sector.Id == keySec.Id ? l.Back.Sector : l.Front.Sector;
            if (adj.Id != keySec.Id && (adj.ActiveFloorMove != null || adj.ActiveCeilingMove != null))
                return true;
        }
        return false;
    }

    private static bool HasNearbyUnactivatedFloorBuilder(List<Line> allLines, Vec2D nearPos, double maxDist)
    {
        double maxDistSq = maxDist * maxDist;
        for (int i = 0; i < allLines.Count; i++)
        {
            var other = allLines[i];
            if (!other.HasSpecial || other.Activated || other.Flags.Repeat)
                continue;
            if (!other.Special.IsSectorMove() || other.Special.IsCeilingMove())
                continue;
            if (IsLiftLineSpecial(other.Special.LineSpecialType))
                continue;
            if (other.Segment.FromTime(0.5).DistanceSquared(nearPos) <= maxDistSq)
                return true;
        }
        return false;
    }

    private static bool HasActiveSectorMoveOnTarget(WorldBase world, Line line)
    {
        bool isCeil = line.Special.IsCeilingMove();
        if (line.SectorTag != 0)
        {
            var tagged = world.FindBySectorTag(line.SectorTag);
            for (int i = 0; i < tagged.Count; i++)
            {
                if (isCeil ? tagged[i].ActiveCeilingMove != null : tagged[i].ActiveFloorMove != null)
                    return true;
            }
            return false;
        }
        return line.Back != null && (isCeil ? line.Back.Sector.ActiveCeilingMove != null : line.Back.Sector.ActiveFloorMove != null);
    }

    private bool TryComputeSwitchStandPoint(
        WorldBase world,
        Player player,
        Line line,
        bool isUse,
        bool isCross,
        bool isShoot,
        int ssCount,
        double requiredHeight,
        double wallClearRadius,
        Resources.Definitions.Locks.LockDefinitions lockDefs,
        out Vec2D standPos,
        out int ssId)
    {
        standPos = Vec2D.Zero;
        ssId = -1;
        int frontSecId = line.Front.Sector.Id;
        Vec2D lineMid = line.Segment.FromTime(0.5);

        if (isCross)
        {
            if (line.Back == null)
                return false;

            int backSecId = line.Back.Sector.Id;
            bool sameSec = frontSecId == backSecId;
            Vec2D lineDelta = line.Segment.Delta;
            double segLen = Math.Sqrt(lineDelta.X * lineDelta.X + lineDelta.Y * lineDelta.Y);
            Vec2D lineNormal = segLen > 1e-4 ? new Vec2D(lineDelta.Y / segLen, -lineDelta.X / segLen) : new Vec2D(1.0, 0.0);

            bool frontOk = false;
            Vec2D frontPos = Vec2D.Zero;
            int frontSs = -1;
            for (int a = 0; a < 3; a++)
            {
                double off = a switch { 0 => 32.0, 1 => 20.0, _ => 10.0 };
                Vec2D cand = sameSec
                    ? new Vec2D(lineMid.X + lineNormal.X * off, lineMid.Y + lineNormal.Y * off)
                    : ComputeLineStandPoint(line, frontSecId, offset: off);
                var candSs = world.ToSubsector(cand.X, cand.Y);
                if (candSs.Sector.Id == frontSecId && (uint)candSs.Id < (uint)ssCount &&
                    m_visitStamp[candSs.Id] == m_currentStamp && !IsInAvoidZone(cand, world.Gametick) &&
                    !IsUseRayBlockedByOtherWall(world, cand, lineMid, line))
                {
                    frontOk = true;
                    frontPos = cand;
                    frontSs = candSs.Id;
                    break;
                }
            }

            bool backOk = false;
            Vec2D backPos = Vec2D.Zero;
            int backSs = -1;
            for (int a = 0; a < 4; a++)
            {
                double off = a switch { 0 => 32.0, 1 => 20.0, 2 => 10.0, _ => 6.0 };
                Vec2D cand = sameSec
                    ? new Vec2D(lineMid.X - lineNormal.X * off, lineMid.Y - lineNormal.Y * off)
                    : ComputeLineStandPoint(line, backSecId, offset: off);
                var candSs = world.ToSubsector(cand.X, cand.Y);
                if (candSs.Sector.Id == backSecId && (uint)candSs.Id < (uint)ssCount &&
                    m_visitStamp[candSs.Id] == m_currentStamp && !IsInAvoidZone(cand, world.Gametick) &&
                    !IsUseRayBlockedByOtherWall(world, cand, lineMid, line))
                {
                    backOk = true;
                    backPos = cand;
                    backSs = candSs.Id;
                    break;
                }
            }

            // Fallback for compact floor-switch pads (e.g. 16x16 raised floor triggers like MAP04 s78):
            // locate a BFS-reachable subsector center belonging to line.Back.Sector.
            if (!backOk && !sameSec && TryFindReachableSectorCenter(world, backSecId, ssCount, blockAvoidZonesInBfs: true, out Vec2D padCenter, out int padSs))
            {
                backOk = true;
                backPos = padCenter;
                backSs = padSs;
            }

            if (!frontOk || !backOk)
                return false;

            // Target whichever reachable side crosses the trigger line from the player's current side!
            bool useBack = sameSec
                ? player.Position.XY.DistanceSquared(backPos) > player.Position.XY.DistanceSquared(frontPos)
                : (player.Sector.Id != backSecId &&
                   (player.Sector.Id == frontSecId ||
                    player.Position.XY.DistanceSquared(backPos) >= player.Position.XY.DistanceSquared(frontPos)));
            standPos = useBack ? backPos : frontPos;
            ssId = useBack ? backSs : frontSs;
            return true;
        }

        if (isShoot)
        {
            for (int attempt = 0; attempt < 4; attempt++)
            {
                double off = attempt switch { 0 => 96.0, 1 => 160.0, 2 => 64.0, _ => 224.0 };
                Vec2D cand = ComputeLineStandPoint(line, frontSecId, offset: off);
                var candSs = world.ToSubsector(cand.X, cand.Y);
                if ((uint)candSs.Id >= (uint)ssCount || m_visitStamp[candSs.Id] != m_currentStamp)
                    continue;
                if (candSs.Sector.Ceiling.Z - candSs.Sector.Floor.Z < requiredHeight)
                    continue;
                if (IsInAvoidZone(cand, world.Gametick))
                    continue;
                if (IsUseRayBlockedByOtherWall(world, cand, lineMid, line))
                    continue;

                standPos = cand;
                ssId = candSs.Id;
                return true;
            }
            return false;
        }

        if (!isUse)
            return false;

        // UseLine switch: try ideal standoffs [28u, 36u, 20u] preferring unobstructed ray & wall clearance
        // (handles flat wall switches, deep 16u recesses, and narrow 40u corridors equally cleanly!)
        Vec2D fallbackPos = Vec2D.Zero;
        int fallbackSs = -1;

        for (int attempt = 0; attempt < 3; attempt++)
        {
            double off = attempt switch { 0 => 28.0, 1 => 36.0, _ => 20.0 };
            Vec2D cand = ComputeLineStandPoint(line, frontSecId, offset: off);
            var candSs = world.ToSubsector(cand.X, cand.Y);
            if ((uint)candSs.Id >= (uint)ssCount || m_visitStamp[candSs.Id] != m_currentStamp)
                continue;
            var candSec = candSs.Sector;
            if (candSec.Ceiling.Z - candSec.Floor.Z < requiredHeight)
                continue;
            if (IsInAvoidZone(cand, world.Gametick))
                continue;
            if (IsUseRayBlockedByOtherWall(world, cand, lineMid, line))
                continue;

            if (wallClearRadius > 0.0)
            {
                if (IsPointBlockedBySolidWall(world, player, cand, candSec.Floor.Z, wallClearRadius, lockDefs))
                    continue;
                standPos = cand;
                ssId = candSs.Id;
                return true;
            }

            if (!IsPointBlockedBySolidWall(world, player, cand, candSec.Floor.Z, player.Radius - 2.0, lockDefs))
            {
                standPos = cand;
                ssId = candSs.Id;
                return true;
            }

            if (fallbackSs < 0)
            {
                fallbackPos = cand;
                fallbackSs = candSs.Id;
            }
        }

        if (fallbackSs >= 0)
        {
            standPos = fallbackPos;
            ssId = fallbackSs;
            return true;
        }

        return false;
    }

    private static bool IsUseRayBlockedByOtherWall(WorldBase world, Vec2D start, Vec2D aimPt, Line? triggerLine)
    {
        double minX = Math.Min(start.X, aimPt.X) - 4.0;
        double minY = Math.Min(start.Y, aimPt.Y) - 4.0;
        double maxX = Math.Max(start.X, aimPt.X) + 4.0;
        double maxY = Math.Max(start.Y, aimPt.Y) + 4.0;

        var bm = world.Blockmap;
        var it = bm.CreateBoxIteration(minX, minY, maxX, maxY);
        var ray = new Seg2D(start, aimPt);

        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            int rowOff = by * it.Width;
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                ref var block = ref bm.Lines[rowOff + bx];
                int endIdx = block.BlockLineIndex + block.BlockLineCount;
                for (int i = block.BlockLineIndex; i < endIdx; i++)
                {
                    ref var line = ref bm.BlockLines[i];
                    if (triggerLine != null && line.LineId == triggerLine.Id)
                        continue;

                    bool blocksUse = line.OneSided || line.BackSector == null;
                    if (!blocksUse)
                    {
                        var front = line.FrontSector;
                        var back = line.BackSector!;
                        if (Math.Min(front.Ceiling.Z, back.Ceiling.Z) <= Math.Max(front.Floor.Z, back.Floor.Z))
                            blocksUse = true;
                    }

                    if (!blocksUse)
                        continue;

                    if (ray.IntersectionAsLine(line.Segment, out double tA, out double tB) &&
                        tA >= -1e-4 && tA < 0.99 && tB >= 0.0 && tB <= 1.0)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private void RunWalkableBfsExpansion(
        WorldBase world,
        Player player,
        Subsector[] subsectors,
        SubsectorSegment[] segments,
        int[] partners,
        List<Line> allLines,
        Resources.Definitions.Locks.LockDefinitions lockDefs,
        bool blockAvoidZonesInBfs,
        bool recordSeeds,
        bool drainUnsafeDrops = true)
    {
        int ssCount = subsectors.Length;
        while (true)
        {
            if (m_bfsQueue.Count == 0)
            {
                // Drain deferred irreversible cliff-drop edges (>24u drop) only after EVERY
                // zero-drop route (flat walkways & <=24u stairs) has been fully explored!
                // Stage 1: expand safe drops that land squarely on partnerSec without overshooting along
                // their ballistic fall-carry envelope into a deeper pit/slime river or flying onto a higher shelf.
                // Stage 2: only drain overshoot/shelf drops when drainUnsafeDrops==true (after safe gap jumps!).
                if (m_bfsDropEdges.Count > 0)
                {
                    for (int di = 0; di < m_bfsDropEdges.Count; di++)
                    {
                        var edge = m_bfsDropEdges[di];
                        if (m_visitStamp[edge.PartnerId] == m_currentStamp)
                            continue;

                        var fromSec = subsectors[edge.FromId].Sector;
                        var toSec = subsectors[edge.PartnerId].Sector;
                        if (fromSec.SectorDamageSpecial == null && toSec.SectorDamageSpecial != null)
                        {
                            m_bfsUnsafeDropEdges.Add(edge);
                            continue;
                        }
                        if (fromSec.Floor.Z - toSec.Floor.Z > 64.0)
                        {
                            ref var dSeg = ref segments[edge.SegIdx];
                            Vec2D dOut = ComputeOutwardSegNormal(world, in dSeg, fromSec.Id, edge.EntryPos);
                            if (dOut.X != 0 || dOut.Y != 0)
                            {
                                bool overshootsPit = false;
                                double dropH = fromSec.Floor.Z - toSec.Floor.Z;
                                double fallCarry = Math.Clamp(11.0 * Math.Sqrt(2.0 * dropH), 120.0, 280.0);
                                Vec2D probeStart = new(edge.EntryPos.X + dOut.X * 8.0, edge.EntryPos.Y + dOut.Y * 8.0);
                                // Check center + +-30 deg fan at launch elevation (falling player clears lower walls!)
                                const double cos30 = 0.8660254;
                                const double sin30 = 0.5;
                                for (int ray = 0; ray < 3 && !overshootsPit; ray++)
                                {
                                    Vec2D rDir = ray switch
                                    {
                                        0 => dOut,
                                        1 => new Vec2D(dOut.X * cos30 - dOut.Y * sin30, dOut.X * sin30 + dOut.Y * cos30),
                                        _ => new Vec2D(dOut.X * cos30 + dOut.Y * sin30, -dOut.X * sin30 + dOut.Y * cos30),
                                    };
                                    for (double d = 40.0; d <= fallCarry; d += 40.0)
                                    {
                                        Vec2D farPt = new(edge.EntryPos.X + rDir.X * d, edge.EntryPos.Y + rDir.Y * d);
                                        if (IsRayBlockedBySolidLine(world, player, probeStart, farPt, fromSec.Floor.Z, lockDefs))
                                            break;
                                        var farSec = world.ToSubsector(farPt.X, farPt.Y).Sector;
                                        if (farSec.Floor.Z < toSec.Floor.Z - MaxStepUpHeight ||
                                            (farSec.SectorDamageSpecial != null && toSec.SectorDamageSpecial == null) ||
                                            (ray == 0 && farSec.Id != fromSec.Id &&
                                             farSec.Floor.Z > toSec.Floor.Z + MaxStepUpHeight &&
                                             farSec.Floor.Z < fromSec.Floor.Z))
                                        {
                                            overshootsPit = true;
                                            break;
                                        }
                                    }
                                }
                                if (overshootsPit)
                                {
                                    m_bfsUnsafeDropEdges.Add(edge);
                                    continue;
                                }
                            }
                        }

                        m_visitStamp[edge.PartnerId] = m_currentStamp;
                        m_parentNode[edge.PartnerId] = edge.FromId;
                        m_parentSeg[edge.PartnerId] = edge.SegIdx;
                        m_entryPos[edge.PartnerId] = edge.EntryPos;
                        m_parentJumpKind[edge.PartnerId] = (byte)WaypointKind.Walk;
                        m_parentLiftPlanIdx[edge.PartnerId] = -1;
                        m_enteredDoorLine[edge.PartnerId] = edge.DoorLine;
                        m_reachedViaDrop[edge.PartnerId] = true;
                        m_bfsQueue.Enqueue(edge.PartnerId);
                    }
                    m_bfsDropEdges.Clear();
                }

                if (drainUnsafeDrops && m_bfsQueue.Count == 0 && m_bfsUnsafeDropEdges.Count > 0)
                {
                    for (int di = 0; di < m_bfsUnsafeDropEdges.Count; di++)
                    {
                        var edge = m_bfsUnsafeDropEdges[di];
                        if (m_visitStamp[edge.PartnerId] == m_currentStamp)
                            continue;

                        m_visitStamp[edge.PartnerId] = m_currentStamp;
                        m_parentNode[edge.PartnerId] = edge.FromId;
                        m_parentSeg[edge.PartnerId] = edge.SegIdx;
                        m_entryPos[edge.PartnerId] = edge.EntryPos;
                        m_parentJumpKind[edge.PartnerId] = (byte)WaypointKind.Walk;
                        m_parentLiftPlanIdx[edge.PartnerId] = -1;
                        m_enteredDoorLine[edge.PartnerId] = edge.DoorLine;
                        m_reachedViaDrop[edge.PartnerId] = true;
                        m_bfsQueue.Enqueue(edge.PartnerId);
                    }
                    m_bfsUnsafeDropEdges.Clear();
                }

                if (m_bfsQueue.Count == 0)
                    break;
            }

            int curId = m_bfsQueue.Dequeue();
            if (recordSeeds)
                m_jumpSeedNodes.Add(curId);

            var curSs = subsectors[curId];
            var curSec = curSs.Sector;
            var curDoorLine = m_enteredDoorLine[curId];
            bool curViaDrop = m_reachedViaDrop[curId];
            int segStart = curSs.SegIndex;
            int segEnd = segStart + curSs.SegCount;
            double curCx = 0.0, curCy = 0.0;
            int curSegCount = segEnd - segStart;
            for (int cs = segStart; cs < segEnd; cs++)
            {
                curCx += segments[cs].Start.X;
                curCy += segments[cs].Start.Y;
            }
            Vec2D curInterior = curSegCount > 0
                ? new Vec2D(curCx / curSegCount, curCy / curSegCount)
                : m_entryPos[curId];

            for (int s = segStart; s < segEnd; s++)
            {
                int partnerId = partners[s];
                if ((uint)partnerId >= (uint)ssCount)
                    continue;
                if (m_visitStamp[partnerId] == m_currentStamp && (curViaDrop || !m_reachedViaDrop[partnerId]))
                    continue;

                ref var seg = ref segments[s];
                var partnerSs = subsectors[partnerId];
                var partnerSec = partnerSs.Sector;
                Line? nextDoorLine = null;

                // Block re-entering recent stuck zones during Pass 1 so the bot stays on alternative routes!
                if (blockAvoidZonesInBfs)
                {
                    var pBox = partnerSs.BoundingBox;
                    Vec2D pCenter = new((pBox.Min.X + pBox.Max.X) * 0.5, (pBox.Min.Y + pBox.Max.Y) * 0.5);
                    if (IsSubsectorInAvoidZone(partnerId, pCenter, world.Gametick))
                        continue;
                }

                if (seg.LineId >= 0 && (uint)seg.LineId < (uint)allLines.Count)
                {
                    var line = allLines[seg.LineId];
                    if (line.Back == null)
                        continue;
                    if (line.Flags.Blocking.Players || line.Flags.Blocking.Everything ||
                        line.Flags.Blocking.PlayersMbf21 || line.Flags.Blocking.LegacyImpassible)
                        continue;

                    if (curSec.Id != partnerSec.Id)
                    {
                        if (IsLineClosedDoor(line, player) &&
                            m_skipLineUntilTick.TryGetValue(line.Id, out int skipDoorUntil) &&
                            world.Gametick < skipDoorUntil)
                            continue;

                        if (!CanTraverseSectorEdge(player, curSec, partnerSec, line, curDoorLine, lockDefs))
                            continue;

                        // Do not casually route across flush walk-on sinking lift traps in Phase 1 (e.g. MAP05 s119/s120/s121/s98);
                        // Phase 2 Downward LiftRide intentionally descends them whenever progression lies below!
                        if (IsSinkingLiftTrapEntry(line, curSec, partnerSec))
                            continue;

                        if (IsLineClosedDoor(line, player) && IsOpenableDoorLineFromSide(player, line, curSec.Id, lockDefs))
                            nextDoorLine = line;
                    }
                    else
                    {
                        nextDoorLine = curDoorLine;
                    }
                }
                else
                {
                    // Internal BSP miniseg between convex subsectors of the same sector (or adjacent open portal)
                    if (curSec.Id != partnerSec.Id)
                    {
                        double reqH = Math.Max(MinPassClearance, player.Height);
                        if (partnerSec.Floor.Z - curSec.Floor.Z > MaxStepUpHeight)
                            continue;
                        double openCeil = Math.Min(curSec.Ceiling.Z, partnerSec.Ceiling.Z);
                        double openFloor = Math.Max(curSec.Floor.Z, partnerSec.Floor.Z);
                        if (openCeil - openFloor < reqH && curSec.ActiveCeilingMove == null && partnerSec.ActiveCeilingMove == null)
                            continue;
                    }
                    else
                    {
                        nextDoorLine = curDoorLine;
                    }
                }

                // Verify a player-width body (> 2*Radius) physically fits BOTH through this portal AND
                // across the interior of curSs from entry to exit (blocks exact-32u wall slits even when
                // a single convex BSP subsector spans straight through the slit like MAP02's L202/L203!).
                Vec2D portalClearPt = new((seg.Start.X + seg.End.X) * 0.5, (seg.Start.Y + seg.End.Y) * 0.5);
                if (nextDoorLine == null && curDoorLine == null)
                {
                    double edgeFloorZ = Math.Max(curSec.Floor.Z, partnerSec.Floor.Z);
                    if (!HasSegmentPlayerClearance(world, player, in seg, edgeFloorZ, lockDefs, out portalClearPt, curSec.Id, partnerSec.Floor.Z))
                        continue;

                    if (!HasSubsectorTransitClearance(world, player, m_entryPos[curId], portalClearPt, curInterior, edgeFloorZ, player.Radius + 0.5, lockDefs))
                        continue;
                }

                // Defer >24u cliff drops (including sectors actively lowering >24u below curSec!) into m_bfsDropEdges
                // so zero-drop routes always take precedence and the bot never strolls onto a sinking lava trap floor!
                // When exiting a closed lowering-floor wall-door (e.g. MAP12 s62(144,144) -> s61(80,144)), use its
                // opened floor height (curDoorLine.Front.Sector.Floor.Z) so stepping through the door isn't a fake cliff drop!
                double effectiveCurFloorZ = (curDoorLine != null && IsLocalLoweringFloorDoorLine(curDoorLine))
                    ? curDoorLine.Front.Sector.Floor.Z
                    : curSec.Floor.Z;
                double effectivePartnerFloorZ = (nextDoorLine != null && IsLocalLoweringFloorDoorLine(nextDoorLine))
                    ? nextDoorLine.Front.Sector.Floor.Z
                    : partnerSec.Floor.Z;
                if (nextDoorLine == null && partnerSec.ActiveFloorMove is { MoveDirection: MoveDirection.Down } downFloorMove)
                    effectivePartnerFloorZ = Math.Min(effectivePartnerFloorZ, downFloorMove.DestZ);
                if (!curViaDrop && curSec.Id != partnerSec.Id && effectiveCurFloorZ - effectivePartnerFloorZ > MaxStepUpHeight)
                {
                    m_bfsDropEdges.Add(new DropEdge(curId, s, partnerId, portalClearPt, nextDoorLine));
                    continue;
                }

                m_visitStamp[partnerId] = m_currentStamp;
                m_parentNode[partnerId] = curId;
                m_parentSeg[partnerId] = s;
                m_entryPos[partnerId] = portalClearPt;
                m_parentJumpKind[partnerId] = (byte)WaypointKind.Walk;
                m_parentLiftPlanIdx[partnerId] = -1;
                m_enteredDoorLine[partnerId] = nextDoorLine;
                m_reachedViaDrop[partnerId] = curViaDrop;
                m_bfsQueue.Enqueue(partnerId);
            }
        }
    }

    private static bool CanPlayerJump(WorldBase world, Player player, out double safeJumpUp)
    {
        if (world.MapInfo.HasOption(MapOptions.NoJump))
        {
            safeJumpUp = MaxStepUpHeight;
            return false;
        }
        double jumpZ = player.ScriptJumpZ ?? player.Properties.Player.JumpZ;
        if (jumpZ <= 0.1)
        {
            safeJumpUp = MaxStepUpHeight;
            return false;
        }
        // Apex = jumpZ^2 / (2*g) + safe margin from MaxStepUpHeight (24u); default jumpZ=8 -> 44u
        safeJumpUp = Math.Clamp(jumpZ * jumpZ * 0.5 + 12.0, 28.0, 48.0);
        return true;
    }

    private bool IsExitLineReached(WorldBase world, Line line, int ssCount)
    {
        Vec2D lineMid = line.Segment.FromTime(0.5);
        int frontSecId = line.Front.Sector.Id;
        bool frontReached = false;
        for (int a = 0; a < 3; a++)
        {
            double off = a switch { 0 => 24.0, 1 => 16.0, _ => 32.0 };
            Vec2D standPos = ComputeLineStandPoint(line, frontSecId, offset: off);
            int ssId = world.ToSubsector(standPos.X, standPos.Y).Id;
            if ((uint)ssId < (uint)ssCount && m_visitStamp[ssId] == m_currentStamp &&
                !IsUseRayBlockedByOtherWall(world, standPos, lineMid, line))
            {
                frontReached = true;
                break;
            }
        }

        bool isUse = (line.Flags.Activations & LineActivations.UseLine) != 0;
        bool isCross = !isUse && (line.Flags.Activations & LineActivations.CrossLine) != 0;
        if (!isCross || line.Back == null)
            return frontReached;

        if (!frontReached)
            return false;

        int backSecId = line.Back.Sector.Id;
        for (int a = 0; a < 3; a++)
        {
            double off = a switch { 0 => 24.0, 1 => 12.0, _ => 6.0 };
            Vec2D backPos = ComputeLineStandPoint(line, backSecId, offset: off);
            var backSs = world.ToSubsector(backPos.X, backPos.Y);
            if (backSs.Sector.Id == backSecId && (uint)backSs.Id < (uint)ssCount &&
                m_visitStamp[backSs.Id] == m_currentStamp &&
                !IsUseRayBlockedByOtherWall(world, backPos, lineMid, line))
                return true;
        }

        return TryFindReachableSectorCenter(world, backSecId, ssCount, blockAvoidZonesInBfs: false, out _, out _);
    }

    private bool HasNoReachedExit(WorldBase world, int ssCount)
    {
        var allLines = world.Lines;
        for (int i = 0; i < allLines.Count; i++)
        {
            var line = allLines[i];
            if (!line.Special.IsExitSpecial())
                continue;
            if (IsExitLineReached(world, line, ssCount))
                return false;
        }

        return true;
    }

    private bool HasUnreachedKeyOrExit(WorldBase world, Player player, int ssCount)
    {
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || !e.Flags.Special() || !e.Definition.IsType(Inventory.KeyClassName))
                continue;
            if (player.Inventory.HasItem(e.Definition))
                continue;
            int ssId = world.ToSubsector(e.Position.X, e.Position.Y).Id;
            if ((uint)ssId >= (uint)ssCount || m_visitStamp[ssId] != m_currentStamp)
                return true;
        }

        var allLines = world.Lines;
        for (int i = 0; i < allLines.Count; i++)
        {
            var line = allLines[i];
            if (!line.Special.IsExitSpecial())
                continue;
            if (!IsExitLineReached(world, line, ssCount))
                return true;
        }

        return false;
    }

    /// <summary>
    /// General-purpose reverse sector scan from any unreachable Exit special line: walks backward across
    /// same-elevation portals and doors the player already holds keys for, collecting sector tags of any
    /// lowered pits/bridges, raised walls, or closed switch-only barriers blocking the Exit!
    /// </summary>
    private void CollectUnreachedExitBarrierTags(
        WorldBase world,
        Player player,
        int ssCount,
        double requiredHeight,
        Resources.Definitions.Locks.LockDefinitions lockDefs)
    {
        m_revSecQueue.Clear();
        m_revSecVisited.Clear();

        var allLines = world.Lines;
        for (int i = 0; i < allLines.Count; i++)
        {
            var line = allLines[i];
            if (!line.Special.IsExitSpecial())
                continue;
            if (IsExitLineReached(world, line, ssCount))
                continue;

            int exitSecId = line.Front.Sector.Id;
            if (m_revSecVisited.Add(exitSecId))
                m_revSecQueue.Enqueue(exitSecId);
        }

        int expansions = 0;
        while (m_revSecQueue.Count > 0 && expansions < 128)
        {
            expansions++;
            var curSec = world.Sectors[m_revSecQueue.Dequeue()];
            if (curSec.Tag != 0 && curSec.Ceiling.Z - curSec.Floor.Z < requiredHeight)
                m_exitBarrierTags.Add(curSec.Tag);

            var lines = curSec.Lines;
            for (int i = 0; i < lines.Length; i++)
            {
                var l = lines[i];
                if (l.Back == null)
                    continue;
                if (l.Flags.Blocking.Players || l.Flags.Blocking.Everything ||
                    l.Flags.Blocking.PlayersMbf21 || l.Flags.Blocking.LegacyImpassible)
                    continue;

                var adj = l.Front.Sector.Id == curSec.Id ? l.Back.Sector : l.Front.Sector;
                if (adj.Id == curSec.Id)
                    continue;

                bool curIsTaggedClosedDoor = curSec.Tag != 0 && curSec.Ceiling.Z <= curSec.Floor.Z + 8.0;
                bool adjIsTaggedClosedDoor = adj.Tag != 0 && adj.Ceiling.Z <= adj.Floor.Z + 8.0;
                bool stepBlocked = Math.Abs(adj.Floor.Z - curSec.Floor.Z) > MaxStepUpHeight;
                bool heightBlocked = Math.Min(curSec.Ceiling.Z, adj.Ceiling.Z) - Math.Max(curSec.Floor.Z, adj.Floor.Z) < requiredHeight;
                bool canOpenDoor = IsOpenableDoorLine(player, l, lockDefs) ||
                                   IsClosedOpenableDoorSector(world, adj, player, requiredHeight, lockDefs) ||
                                   IsClosedOpenableDoorSector(world, curSec, player, requiredHeight, lockDefs);

                if (stepBlocked || (heightBlocked && !canOpenDoor))
                {
                    if (adj.Tag != 0)
                        m_exitBarrierTags.Add(adj.Tag);
                    // Continue scanning through chained same-elevation tagged closed doors (e.g. MAP12's 5 sequential
                    // switch-opened doors s24->s22->s20->s16->s14 blocking the exit corridor) so all barrier tags are found!
                    if (!stepBlocked && (adjIsTaggedClosedDoor || (curIsTaggedClosedDoor && adj.Ceiling.Z - adj.Floor.Z >= requiredHeight)) &&
                        m_revSecVisited.Add(adj.Id))
                    {
                        m_revSecQueue.Enqueue(adj.Id);
                    }
                    continue;
                }

                if (m_revSecVisited.Add(adj.Id))
                    m_revSecQueue.Enqueue(adj.Id);
            }
        }
    }

    /// <summary>
    /// General-purpose Phase 2 BFS expansion: discovers jumpable raised ledges (24u &lt; dZ &lt;= safeJumpUp)
    /// and sprint-gap / chasm-jump bridges across pits (works both with and without Jump, honoring ceiling lintels),
    /// then continues walkable BFS across the newly reached elevated areas.
    /// </summary>
    private void ExpandBfsWithJumpsAndGaps(
        WorldBase world,
        Player player,
        Subsector[] subsectors,
        SubsectorSegment[] segments,
        int[] partners,
        List<Line> allLines,
        Resources.Definitions.Locks.LockDefinitions lockDefs,
        bool blockAvoidZonesInBfs)
    {
        int ssCount = subsectors.Length;
        bool canJump = CanPlayerJump(world, player, out double safeJumpUp);
        double requiredHeight = Math.Max(MinPassClearance, player.Height);

        // Bounded multi-hop frontier expansion: up to 4 general hops, extending up to 8 hops specifically when
        // chaining across compact stepping-stone islands (e.g. MAP08's 6-stone lava bridge s41..s88 -> s85 -> Exit).
        for (int hop = 0; hop < 8 && m_jumpSeedNodes.Count > 0; hop++)
        {
            if (hop >= 4)
            {
                if (!HasUnreachedKeyOrExit(world, player, ssCount))
                    break;
                bool hasSteppingStoneSeed = false;
                for (int si = 0; si < m_jumpSeedNodes.Count; si++)
                {
                    int sid = m_jumpSeedNodes[si];
                    if (m_parentJumpKind[sid] is (byte)WaypointKind.GapSprint or (byte)WaypointKind.GapJump)
                    {
                        hasSteppingStoneSeed = true;
                        break;
                    }
                }
                if (!hasSteppingStoneSeed)
                    break;
            }
            m_hopSeedBuffer.Clear();
            for (int si = 0; si < m_jumpSeedNodes.Count; si++)
                m_hopSeedBuffer.Add(m_jumpSeedNodes[si]);
            m_jumpSeedNodes.Clear();

            // 2A. On multi-hop chains (hop >= 1), expand safe player teleporters FIRST (up to 3 hops so
            //     Lift -> Teleport -> KeyDoor -> Teleport chains like MAP13 Red Key resolve cleanly) BEFORE
            //     multi-hop descending tower leaps (e.g. MAP13 NE-teleport -> s240 -> 288u leap -> s116).
            //     At hop == 0, direct walkable-region jumps (e.g. MAP06 s122 -> s120) still run before teleporters!
            if (hop >= 1 && hop < 3 && HasNoReachedExit(world, ssCount))
            {
                TryDiscoverTeleportBridges(world, player, subsectors, allLines, lockDefs, requiredHeight, blockAvoidZonesInBfs);
                if (m_bfsQueue.Count > 0)
                    RunWalkableBfsExpansion(world, player, subsectors, segments, partners, allLines, lockDefs, blockAvoidZonesInBfs, recordSeeds: true, drainUnsafeDrops: false);
            }

            // 2B. Ledge jump-ups & gap sprints/jumps across pits (flat, upward, and descending shelves)
            for (int seedIdx = 0; seedIdx < m_hopSeedBuffer.Count; seedIdx++)
            {
                int curId = m_hopSeedBuffer[seedIdx];
                var curSs = subsectors[curId];
                var curSec = curSs.Sector;
                double curFloorZ = (m_parentJumpKind[curId] == (byte)WaypointKind.LiftRide &&
                                    (uint)m_parentLiftPlanIdx[curId] < (uint)m_bfsLiftPlans.Count &&
                                    m_bfsLiftPlans[m_parentLiftPlanIdx[curId]].IsIslandTop)
                    ? m_bfsLiftPlans[m_parentLiftPlanIdx[curId]].TargetTopZ
                    : (m_parentNode[curId] == -1 &&
                       curSec.ActiveFloorMove is { MoveDirection: MoveDirection.Up } curUp &&
                       curUp.DestZ > curSec.Floor.Z + MaxStepUpHeight
                        ? curUp.DestZ
                        : curSec.Floor.Z);
                if (curSec.Ceiling.Z - curFloorZ < requiredHeight)
                    continue;

                int segStart = curSs.SegIndex;
                int segEnd = segStart + curSs.SegCount;

                for (int s = segStart; s < segEnd; s++)
                {
                    int partnerId = partners[s];
                    if ((uint)partnerId >= (uint)ssCount)
                        continue;

                    ref var seg = ref segments[s];
                    if (seg.LineId >= 0 && (uint)seg.LineId < (uint)allLines.Count)
                    {
                        var line = allLines[seg.LineId];
                        if (line.Back == null)
                            continue;
                        if (line.Flags.Blocking.Players || line.Flags.Blocking.Everything ||
                            line.Flags.Blocking.PlayersMbf21 || line.Flags.Blocking.LegacyImpassible)
                            continue;
                    }

                    var partnerSs = subsectors[partnerId];
                    var partnerSec = partnerSs.Sector;
                    double dz = partnerSec.Floor.Z - curFloorZ;

                    // Direct Ledge Jump-Up: raised platform 24u < dz <= safeJumpUp with full headroom
                    if (canJump && dz > MaxStepUpHeight && dz <= safeJumpUp &&
                        (m_visitStamp[partnerId] != m_currentStamp || (!m_reachedViaDrop[curId] && m_reachedViaDrop[partnerId])))
                    {
                        double openCeil = Math.Min(curSec.Ceiling.Z, partnerSec.Ceiling.Z);
                        if (openCeil - partnerSec.Floor.Z >= requiredHeight)
                        {
                            if (blockAvoidZonesInBfs)
                            {
                                var pBox = partnerSs.BoundingBox;
                                Vec2D pCenter = new((pBox.Min.X + pBox.Max.X) * 0.5, (pBox.Min.Y + pBox.Max.Y) * 0.5);
                                if (IsSubsectorInAvoidZone(partnerId, pCenter, world.Gametick))
                                    continue;
                            }

                            if (HasSegmentPlayerClearance(world, player, in seg, partnerSec.Floor.Z, lockDefs, out Vec2D clearPt))
                            {
                                Vec2D dir = ComputeOutwardSegNormal(world, in seg, curSec.Id, clearPt);
                                if (dir.X != 0 || dir.Y != 0)
                                {
                                    Vec2D approach = new(clearPt.X - dir.X * 28.0, clearPt.Y - dir.Y * 28.0);
                                    Vec2D land = new(clearPt.X + dir.X * 24.0, clearPt.Y + dir.Y * 24.0);
                                    if (!IsPointBlockedBySolidWall(world, player, approach, curFloorZ, player.Radius - 1.0, lockDefs) &&
                                        !IsPointBlockedBySolidWall(world, player, land, partnerSec.Floor.Z, player.Radius - 1.0, lockDefs))
                                    {
                                        m_visitStamp[partnerId] = m_currentStamp;
                                        m_parentNode[partnerId] = curId;
                                        m_parentSeg[partnerId] = s;
                                        m_entryPos[partnerId] = land;
                                        m_parentJumpKind[partnerId] = (byte)WaypointKind.LedgeJump;
                                        m_parentRunwayPos[partnerId] = approach;
                                        m_parentLaunchEdge[partnerId] = clearPt;
                                        m_enteredDoorLine[partnerId] = null;
                                        m_reachedViaDrop[partnerId] = m_reachedViaDrop[curId];
                                        m_bfsQueue.Enqueue(partnerId);
                                    }
                                }
                            }
                        }
                        continue;
                    }

                    // Gap Sprint / Gap Jump across pits & descending ballistic shelves
                    if (dz < -MaxStepUpHeight)
                    {
                        TryDiscoverGapJumpsFromCliffSeg(
                            world, player, curId, curSec, curFloorZ, in seg, subsectors, lockDefs,
                            canJump, safeJumpUp, requiredHeight, blockAvoidZonesInBfs);
                    }
                }
            }

            // 2C. Direct hop-0 player teleporters (run after hop-0 direct jumps so nearby bridge/chasm jumps like
            //     MAP06 s122 -> s120 beat distant teleporter detours like L671!)
            if (hop == 0 && HasNoReachedExit(world, ssCount))
                TryDiscoverTeleportBridges(world, player, subsectors, allLines, lockDefs, requiredHeight, blockAvoidZonesInBfs);

            // 2D. Switch-triggered, CrossLine floor-pad, & direct-use elevator / lift-box bridges (kept after bridge
            //     hops at hop < 2 so safe upper bridges like MAP09 s12->s6->s4 beat toxic pit escape lifts!)
            if (hop < 2)
                TryDiscoverLiftRideBridges(world, player, subsectors, segments, partners, allLines, lockDefs, requiredHeight, blockAvoidZonesInBfs);

            // 2E. Propagate normal walkable BFS from all newly reached platforms & seed the next hop!
            if (m_bfsQueue.Count > 0)
                RunWalkableBfsExpansion(world, player, subsectors, segments, partners, allLines, lockDefs, blockAvoidZonesInBfs, recordSeeds: true, drainUnsafeDrops: false);
            else if (m_jumpSeedNodes.Count == 0)
                break;
        }
    }

    private void TryDiscoverTeleportBridges(
        WorldBase world,
        Player player,
        Subsector[] subsectors,
        List<Line> allLines,
        Resources.Definitions.Locks.LockDefinitions lockDefs,
        double requiredHeight,
        bool blockAvoidZonesInBfs)
    {
        if (world.EntityManager.TeleportSpots.Count == 0)
            return;

        int ssCount = subsectors.Length;
        for (int i = 0; i < allLines.Count; i++)
        {
            var line = allLines[i];
            if (!line.HasSpecial || !line.Special.IsTeleport() || line.Back == null)
                continue;
            if ((line.Flags.Activations & LineActivations.CrossLine) == 0 ||
                !line.Special.CanActivate(player, line, ActivationContext.CrossLine, lockDefs, out _))
                continue;
            if (line.Activated && !line.Flags.Repeat)
                continue;
            if (line.Flags.Blocking.Players || line.Flags.Blocking.Everything ||
                line.Flags.Blocking.PlayersMbf21 || line.Flags.Blocking.LegacyImpassible)
                continue;
            if (m_skipLineUntilTick.TryGetValue(line.Id, out int skipUntil) && world.Gametick < skipUntil)
                continue;

            int destTid = line.Args.Arg0;
            int destTag = line.Special.LineSpecialType switch
            {
                ZDoomLineSpecialType.Teleport or ZDoomLineSpecialType.TeleportNoStop => line.Args.Arg1,
                ZDoomLineSpecialType.TeleportNoFog => line.Args.Arg2,
                _ => line.SectorTag,
            };
            if (destTid == 0 && destTag == 0)
                continue;

            var frontSec = line.Front.Sector;
            var backSec = line.Back.Sector;
            if (Math.Min(frontSec.Ceiling.Z, backSec.Ceiling.Z) - Math.Max(frontSec.Floor.Z, backSec.Floor.Z) < requiredHeight)
                continue;
            if (backSec.Floor.Z - frontSec.Floor.Z > MaxStepUpHeight)
                continue;

            // Doom walk-over teleporters trigger ONLY when crossed Front -> Back: find a reachable approach on Front!
            Vec2D frontPos = Vec2D.Zero;
            int crossSsId = -1;
            int frontSecId = frontSec.Id;
            for (int k = 0; k < 3; k++)
            {
                double off = k switch { 0 => 28.0, 1 => 20.0, _ => 12.0 };
                Vec2D cand = ComputeLineStandPoint(line, frontSecId, offset: off);
                int cid = world.ToSubsector(cand.X, cand.Y).Id;
                if ((uint)cid < (uint)ssCount && m_visitStamp[cid] == m_currentStamp &&
                    (!blockAvoidZonesInBfs || !IsInAvoidZone(cand, world.Gametick)))
                {
                    frontPos = cand;
                    crossSsId = cid;
                    break;
                }
            }
            if (crossSsId < 0)
                continue;

            Vec2D backPos = ComputeLineStandPoint(line, backSec.Id, offset: 24.0);
            if (world.ToSubsector(backPos.X, backPos.Y).Sector.Id != backSec.Id)
                backPos = ComputeLineStandPoint(line, backSec.Id, offset: 14.0);

            // Locate the TeleportDest landing spot in EntityManager.TeleportSpots (non-ticking entities aren't in Head!)
            for (var node = world.EntityManager.TeleportSpots.First; node != null; node = node.Next)
            {
                var e = node.Value;
                if (e.IsDisposed)
                    continue;
                bool match = destTid != 0
                    ? (e.ThingId == destTid && (destTag == 0 || e.Sector.Tag == destTag))
                    : (destTag != 0 && e.Sector.Tag == destTag);
                if (!match)
                    continue;

                var destSs = world.ToSubsector(e.Position.X, e.Position.Y);
                int destSsId = destSs.Id;
                if ((uint)destSsId >= (uint)ssCount || m_visitStamp[destSsId] == m_currentStamp)
                    break;
                if (destSs.Sector.Ceiling.Z - destSs.Sector.Floor.Z < requiredHeight)
                    break;

                if (blockAvoidZonesInBfs && IsSubsectorInAvoidZone(destSsId, e.Position.XY, world.Gametick))
                    break;

                m_visitStamp[destSsId] = m_currentStamp;
                m_parentNode[destSsId] = crossSsId;
                m_parentSeg[destSsId] = -1;
                m_entryPos[destSsId] = e.Position.XY;
                m_parentJumpKind[destSsId] = (byte)WaypointKind.TeleportCross;
                m_parentRunwayPos[destSsId] = frontPos;
                m_parentLaunchEdge[destSsId] = backPos;
                m_parentLiftPlanIdx[destSsId] = -1;
                m_enteredDoorLine[destSsId] = null;
                m_reachedViaDrop[destSsId] = m_reachedViaDrop[crossSsId];
                m_bfsQueue.Enqueue(destSsId);
                break;
            }
        }
    }

    private bool TryFindReachableSectorCenter(WorldBase world, int sectorId, int ssCount, bool blockAvoidZonesInBfs, out Vec2D center, out int ssId)
    {
        var subsectors = world.BspTree.Subsectors;
        center = Vec2D.Zero;
        ssId = -1;
        for (int i = 0; i < ssCount; i++)
        {
            if (m_visitStamp[i] != m_currentStamp || subsectors[i].Sector.Id != sectorId)
                continue;
            var box = subsectors[i].BoundingBox;
            Vec2D c = new((box.Min.X + box.Max.X) * 0.5, (box.Min.Y + box.Max.Y) * 0.5);
            if (world.ToSubsector(c.X, c.Y).Sector.Id == sectorId &&
                (!blockAvoidZonesInBfs || !IsInAvoidZone(c, world.Gametick)))
            {
                center = c;
                ssId = i;
                return true;
            }
        }
        return false;
    }

    // =========================================================================
    // General-Purpose Switch-Triggered & Direct Elevator / Lift Controller
    // (Call -> Wait for Drop -> Board -> Ride Up/Down -> Exit Clear -> Continue Level)
    // =========================================================================

    private static bool IsLiftLineSpecial(ZDoomLineSpecialType st)
    {
        return st is
            ZDoomLineSpecialType.PlatDownWaitUpStayLip or
            ZDoomLineSpecialType.LiftDownWaitUpStay or
            ZDoomLineSpecialType.LiftDownValueTimes8 or
            ZDoomLineSpecialType.LiftUpWaitDownStay or
            ZDoomLineSpecialType.LiftPerpetual or
            ZDoomLineSpecialType.PlatPerpetualRaiseLip or
            ZDoomLineSpecialType.GenericLift or
            ZDoomLineSpecialType.ElevatorLowerToNearest or
            ZDoomLineSpecialType.ElevatorRaiseToNearest or
            ZDoomLineSpecialType.ElevatorMoveToFloor;
    }

    private static bool IsLoweringLiftLineSpecial(ZDoomLineSpecialType st)
    {
        return st is
            ZDoomLineSpecialType.PlatDownWaitUpStayLip or
            ZDoomLineSpecialType.LiftDownWaitUpStay or
            ZDoomLineSpecialType.LiftDownValueTimes8 or
            ZDoomLineSpecialType.LiftPerpetual or
            ZDoomLineSpecialType.PlatPerpetualRaiseLip or
            ZDoomLineSpecialType.GenericLift or
            ZDoomLineSpecialType.ElevatorLowerToNearest or
            ZDoomLineSpecialType.ElevatorMoveToFloor;
    }

    private static bool IsSinkingLiftTrapEntry(Line line, Sector curSec, Sector partnerSec)
    {
        if (!line.HasSpecial ||
            (line.Flags.Activations & (LineActivations.CrossLine | LineActivations.Player)) != (LineActivations.CrossLine | LineActivations.Player))
            return false;
        if (!IsLoweringLiftLineSpecial(line.Special.LineSpecialType))
            return false;
        if (partnerSec.Tag == 0 || line.SectorTag != partnerSec.Tag)
            return false;
        if (curSec.Id == partnerSec.Id || curSec.Tag == line.SectorTag)
            return false;
        if (Math.Abs(partnerSec.Floor.Z - curSec.Floor.Z) > MaxStepUpHeight)
            return false;

        var pLines = partnerSec.Lines;
        for (int i = 0; i < pLines.Length; i++)
        {
            var pl = pLines[i];
            if (pl.Back == null)
                continue;
            var adj = pl.Front.Sector.Id == partnerSec.Id ? pl.Back.Sector : pl.Front.Sector;
            if (adj.Id != partnerSec.Id && adj.Floor.Z < partnerSec.Floor.Z - MaxStepUpHeight)
                return true;
        }
        return false;
    }

    private void TryDiscoverLiftRideBridges(
        WorldBase world,
        Player player,
        Subsector[] subsectors,
        SubsectorSegment[] segments,
        int[] partners,
        List<Line> allLines,
        Resources.Definitions.Locks.LockDefinitions lockDefs,
        double requiredHeight,
        bool blockAvoidZonesInBfs)
    {
        int ssCount = subsectors.Length;

        // 0. Actively lowering/waiting returning lifts AND active perpetual platforms/drawbridges boardable directly
        //    from a visited floor WITHOUT re-calling a remote switch (e.g. MAP11 L780->s125, MAP12 tag=29 s6/s9/s17/s38/s41).
        var sectors = world.Sectors;
        for (int sIdx = 0; sIdx < sectors.Count; sIdx++)
        {
            var liftSec = sectors[sIdx];
            if (liftSec.ActiveFloorMove is not { } fm)
                continue;
            bool isActivePerpetual = fm.MoveData.MoveRepetition == MoveRepetition.Perpetual;
            bool isActiveReturning = fm.MoveData.MoveRepetition == MoveRepetition.DelayReturn &&
                                     fm.MoveData.StartDirection == MoveDirection.Down &&
                                     (fm.MoveDirection == MoveDirection.Down || liftSec.Floor.Z <= fm.MinZ + MaxStepUpHeight);
            if (!isActivePerpetual && !isActiveReturning)
                continue;

            double liftTopZ = Math.Max(liftSec.Floor.Z, fm.MaxZ);
            if (liftTopZ <= fm.MinZ + MaxStepUpHeight)
                continue;

            int bestLowerSs = -1;
            Vec2D bestLowerWait = Vec2D.Zero;
            double bestLowerDistSq = double.MaxValue;
            for (int ssId = 0; ssId < ssCount; ssId++)
            {
                var ss = subsectors[ssId];
                if (ss.Sector.Id != liftSec.Id)
                    continue;
                int segEnd = ss.SegIndex + ss.SegCount;
                for (int s = ss.SegIndex; s < segEnd; s++)
                {
                    int partnerId = partners[s];
                    if ((uint)partnerId >= (uint)ssCount || m_visitStamp[partnerId] != m_currentStamp)
                        continue;
                    var partnerSec = subsectors[partnerId].Sector;
                    if (partnerSec.Id == liftSec.Id ||
                        partnerSec.Ceiling.Z - partnerSec.Floor.Z < requiredHeight)
                        continue;

                    bool validBoardZ = isActivePerpetual
                        ? (partnerSec.Floor.Z >= fm.MinZ - MaxStepUpHeight && partnerSec.Floor.Z <= liftTopZ + MaxStepUpHeight)
                        : (partnerSec.Floor.Z <= fm.MinZ + MaxStepUpHeight);
                    if (!validBoardZ)
                        continue;

                    ref var seg = ref segments[s];
                    Line? portalLine = (seg.LineId >= 0 && (uint)seg.LineId < (uint)allLines.Count) ? allLines[seg.LineId] : null;
                    if (portalLine != null && (portalLine.Back == null ||
                        portalLine.Flags.Blocking.Players || portalLine.Flags.Blocking.Everything ||
                        portalLine.Flags.Blocking.PlayersMbf21 || portalLine.Flags.Blocking.LegacyImpassible))
                        continue;

                    Vec2D segMid = new((seg.Start.X + seg.End.X) * 0.5, (seg.Start.Y + seg.End.Y) * 0.5);
                    Vec2D dirOut = ComputeOutwardSegNormal(world, in seg, liftSec.Id, segMid);
                    if (dirOut.X == 0 && dirOut.Y == 0)
                        continue;
                    if (!TryFindClearLiftEdgePoint(world, player, in seg, dirOut, liftSec.Id, partnerSec.Floor.Z, outDist: 36.0, lockDefs, out Vec2D waitPt, out _))
                        continue;
                    if (blockAvoidZonesInBfs && IsInAvoidZone(waitPt, world.Gametick))
                        continue;
                    double dSq = player.Position.XY.DistanceSquared(waitPt);
                    if (dSq < bestLowerDistSq)
                    {
                        bestLowerDistSq = dSq;
                        bestLowerSs = partnerId;
                        bestLowerWait = waitPt;
                    }
                }
            }

            if (bestLowerSs >= 0)
            {
                bool enqueuedPassThrough = isActiveReturning &&
                    TryEnqueueLoweringBarrierPassThroughBridges(
                        world, player, callLine: null, bestLowerWait, bestLowerWait, bestLowerSs, liftSec,
                        subsectors, segments, partners, allLines, lockDefs, requiredHeight, blockAvoidZonesInBfs);

                if (TryBuildLiftRidePlan(
                        world, player, callLine: null, bestLowerWait, bestLowerWait, bestLowerSs, liftSec,
                        subsectors, segments, partners, allLines, lockDefs, requiredHeight,
                        requirePhase1Boardable: true, requireUnvisitedUpper: true,
                        out LiftPlan activePlan, out int activeUpperSsId,
                        out LiftPlan activeLaunchPlan, out int activeLaunchSsId))
                {
                    if (activeUpperSsId >= 0 && (!enqueuedPassThrough || !activePlan.IsIslandTop))
                        EnqueueResolvedLiftPlan(world, subsectors, bestLowerSs, activeUpperSsId, in activePlan, blockAvoidZonesInBfs);
                    if (activeLaunchSsId >= 0 && (!enqueuedPassThrough || !activeLaunchPlan.IsIslandTop))
                        EnqueueResolvedLiftPlan(world, subsectors, bestLowerSs, activeLaunchSsId, in activeLaunchPlan, blockAvoidZonesInBfs, allowOverwriteLowerLift: true);
                }
            }
        }

        for (int i = 0; i < allLines.Count; i++)
        {
            var line = allLines[i];
            if (!line.HasSpecial || !IsLiftLineSpecial(line.Special.LineSpecialType))
                continue;
            if (m_skipLineUntilTick.TryGetValue(line.Id, out int skipUntil) && world.Gametick < skipUntil)
                continue;

            bool isUse = (line.Flags.Activations & LineActivations.UseLine) != 0 &&
                         line.Special.CanActivate(player, line, ActivationContext.UseLine, lockDefs, out _);
            bool isCross = !isUse && (line.Flags.Activations & LineActivations.CrossLine) != 0 &&
                           line.Special.CanActivate(player, line, ActivationContext.CrossLine, lockDefs, out _);
            if (!isUse && !isCross)
                continue;

            Vec2D callPos;
            Vec2D callAltPos;
            int callSsId;
            if (isUse)
            {
                callPos = ComputeLineStandPoint(line, line.Front.Sector.Id, offset: 26.0);
                var callSsObj = world.ToSubsector(callPos.X, callPos.Y);
                callSsId = callSsObj.Id;
                bool ok = (uint)callSsId < (uint)ssCount && m_visitStamp[callSsId] == m_currentStamp &&
                          callSsObj.Sector.Ceiling.Z - callSsObj.Sector.Floor.Z >= requiredHeight &&
                          (!blockAvoidZonesInBfs || !IsInAvoidZone(callPos, world.Gametick));
                if (!ok && !TryComputeSwitchStandPoint(
                        world, player, line, isUse: true, isCross: false, isShoot: false, ssCount, requiredHeight,
                        wallClearRadius: 0.0, lockDefs, out callPos, out callSsId))
                {
                    continue;
                }
                callAltPos = callPos;
            }
            else
            {
                // CrossLine lift trigger (compact 16x16 floor pads, closet exit lines, & walk-on sinking drop-lifts):
                if (line.Back == null)
                    continue;
                int frontSecId = line.Front.Sector.Id;
                int backSecId = line.Back.Sector.Id;
                bool sameSec = frontSecId == backSecId;
                Vec2D lMid = line.Segment.FromTime(0.5);
                Vec2D lDelta = line.Segment.Delta;
                double lLen = Math.Sqrt(lDelta.X * lDelta.X + lDelta.Y * lDelta.Y);
                Vec2D lNorm = lLen > 1e-4 ? new Vec2D(lDelta.Y / lLen, -lDelta.X / lLen) : new Vec2D(1.0, 0.0);

                bool hasBack = false;
                Vec2D backPt = Vec2D.Zero;
                int backSs = -1;
                for (int a = 0; a < 4; a++)
                {
                    double off = a switch { 0 => 20.0, 1 => 12.0, 2 => 8.0, _ => 5.0 };
                    Vec2D cand = sameSec
                        ? new Vec2D(lMid.X - lNorm.X * off, lMid.Y - lNorm.Y * off)
                        : ComputeLineStandPoint(line, backSecId, offset: off);
                    var candSs = world.ToSubsector(cand.X, cand.Y);
                    if (candSs.Sector.Id == backSecId && (uint)candSs.Id < (uint)ssCount &&
                        m_visitStamp[candSs.Id] == m_currentStamp &&
                        (!blockAvoidZonesInBfs || !IsInAvoidZone(cand, world.Gametick)))
                    {
                        hasBack = true;
                        backPt = cand;
                        backSs = candSs.Id;
                        break;
                    }
                }
                if (!hasBack && !sameSec && TryFindReachableSectorCenter(world, backSecId, ssCount, blockAvoidZonesInBfs, out Vec2D padCenter, out int padSs))
                {
                    hasBack = true;
                    backPt = padCenter;
                    backSs = padSs;
                }

                bool hasFront = false;
                Vec2D frontPt = Vec2D.Zero;
                int frontSs = -1;
                for (int a = 0; a < 3; a++)
                {
                    double off = a switch { 0 => 26.0, 1 => 16.0, _ => 10.0 };
                    Vec2D cand = sameSec
                        ? new Vec2D(lMid.X + lNorm.X * off, lMid.Y + lNorm.Y * off)
                        : ComputeLineStandPoint(line, frontSecId, offset: off);
                    var candSs = world.ToSubsector(cand.X, cand.Y);
                    if (candSs.Sector.Id == frontSecId && (uint)candSs.Id < (uint)ssCount &&
                        m_visitStamp[candSs.Id] == m_currentStamp &&
                        (!blockAvoidZonesInBfs || !IsInAvoidZone(cand, world.Gametick)))
                    {
                        hasFront = true;
                        frontPt = cand;
                        frontSs = candSs.Id;
                        break;
                    }
                }

                // Walk-on sinking lift boundary (e.g. MAP05 L1/2/3 on s120, L51/52/53 on s98):
                // the approach side is visited in Phase 1 while the lift sector itself was intentionally
                // skipped by IsSinkingLiftTrapEntry. Allow crossing from the visited side onto the flush lift!
                if (hasBack && !hasFront && !sameSec &&
                    IsSinkingLiftTrapEntry(line, line.Back.Sector, line.Front.Sector))
                {
                    callPos = backPt;
                    callAltPos = ComputeLineStandPoint(line, frontSecId, offset: 24.0);
                    callSsId = backSs;
                }
                else if (hasFront && !hasBack && !sameSec &&
                         IsSinkingLiftTrapEntry(line, line.Front.Sector, line.Back.Sector))
                {
                    callPos = frontPt;
                    callAltPos = ComputeLineStandPoint(line, backSecId, offset: 24.0);
                    callSsId = frontSs;
                }
                else if (hasBack && hasFront)
                {
                    bool useFront = sameSec
                        ? player.Position.XY.DistanceSquared(frontPt) > player.Position.XY.DistanceSquared(backPt)
                        : player.Sector.Id == backSecId;
                    if (useFront)
                    {
                        callPos = frontPt;
                        callAltPos = backPt;
                        callSsId = frontSs;
                    }
                    else
                    {
                        callPos = backPt;
                        callAltPos = frontPt;
                        callSsId = backSs;
                    }
                }
                else
                {
                    continue;
                }
            }

            if (line.SectorTag != 0)
            {
                var tagged = world.FindBySectorTag(line.SectorTag);
                for (int t = 0; t < tagged.Count; t++)
                {
                    TryEnqueueLiftBridgeForSector(
                        world, player, line, callPos, callAltPos, callSsId, tagged[t],
                        subsectors, segments, partners, allLines, lockDefs, requiredHeight, blockAvoidZonesInBfs);
                }
            }
            else if (line.Back != null)
            {
                TryEnqueueLiftBridgeForSector(
                    world, player, line, callPos, callAltPos, callSsId, line.Back.Sector,
                    subsectors, segments, partners, allLines, lockDefs, requiredHeight, blockAvoidZonesInBfs);
            }
        }
    }

    private void TryEnqueueLiftBridgeForSector(
        WorldBase world,
        Player player,
        Line callLine,
        Vec2D callPos,
        Vec2D callAltPos,
        int callSsId,
        Sector liftSec,
        Subsector[] subsectors,
        SubsectorSegment[] segments,
        int[] partners,
        List<Line> allLines,
        Resources.Definitions.Locks.LockDefinitions lockDefs,
        double requiredHeight,
        bool blockAvoidZonesInBfs)
    {
        // 0. Lowering-barrier pass-through bridge (lower approach -> lowering floor wall at liftMinZ -> unvisited
        //    lower room on the far side, e.g. MAP16 s16 -> L609/s17(128->0) -> L544/s13(0) & L599/s7(0..120)).
        bool enqueuedPassThrough = IsLoweringLiftLineSpecial(callLine.Special.LineSpecialType) &&
            TryEnqueueLoweringBarrierPassThroughBridges(
                world, player, callLine, callPos, callAltPos, callSsId, liftSec,
                subsectors, segments, partners, allLines, lockDefs, requiredHeight, blockAvoidZonesInBfs);

        // 1. Upward elevator / lift-box bridge (lower approach -> lift -> unvisited upper landing or island top)
        if (TryBuildLiftRidePlan(
                world, player, callLine, callPos, callAltPos, callSsId, liftSec,
                subsectors, segments, partners, allLines, lockDefs, requiredHeight,
                requirePhase1Boardable: true, requireUnvisitedUpper: true,
                out LiftPlan plan, out int upperSsId,
                out LiftPlan launchTopPlan, out int launchTopSsId))
        {
            if (upperSsId >= 0 && (!enqueuedPassThrough || !plan.IsIslandTop))
                EnqueueResolvedLiftPlan(world, subsectors, callSsId, upperSsId, in plan, blockAvoidZonesInBfs);
            if (launchTopSsId >= 0 && (!enqueuedPassThrough || !launchTopPlan.IsIslandTop))
                EnqueueResolvedLiftPlan(world, subsectors, callSsId, launchTopSsId, in launchTopPlan, blockAvoidZonesInBfs, allowOverwriteLowerLift: true);
        }

        // 2. Downward drop-lift / sinking-floor bridge (upper approach -> sinking lift -> unvisited lower tunnel/closet
        //    whose low ceiling seals it shut while the lift is raised, e.g. MAP05 s120->s138, s98->s104, s119->s116)
        if (IsLoweringLiftLineSpecial(callLine.Special.LineSpecialType) &&
            TryBuildDownwardLiftRidePlan(
                world, player, callLine, callPos, callAltPos, callSsId, liftSec,
                subsectors, segments, partners, allLines, lockDefs, requiredHeight,
                requireBfsBoardable: true,
                out LiftPlan downPlan, out int lowerSsId))
        {
            EnqueueResolvedLiftPlan(world, subsectors, callSsId, lowerSsId, in downPlan, blockAvoidZonesInBfs);
        }
    }

    private void EnqueueResolvedLiftPlan(
        WorldBase world,
        Subsector[] subsectors,
        int callSsId,
        int targetSsId,
        in LiftPlan plan,
        bool blockAvoidZonesInBfs,
        bool allowOverwriteLowerLift = false)
    {
        if ((uint)targetSsId >= (uint)subsectors.Length)
            return;
        bool boardDrop = !plan.IsDownward &&
                         world.ToSubsector(plan.BoardWaitPos.X, plan.BoardWaitPos.Y).Sector.Floor.Z <
                         subsectors[callSsId].Sector.Floor.Z - MaxStepUpHeight;
        bool callViaDrop = m_reachedViaDrop[callSsId] || boardDrop;
        bool alreadyVisited = m_visitStamp[targetSsId] == m_currentStamp;
        if (alreadyVisited && (callViaDrop || !m_reachedViaDrop[targetSsId]))
        {
            // When a lift is temporarily lowered during Phase 1, its subsector was stamped at the lower floor.
            // Allow an upward IsIslandTop lift plan to re-seed it at TargetTopZ (never overwriting the start node or another LiftRide!).
            bool canElevateLowerLift = allowOverwriteLowerLift &&
                                       plan.IsIslandTop &&
                                       m_parentNode[targetSsId] != -1 &&
                                       m_parentJumpKind[targetSsId] != (byte)WaypointKind.LiftRide &&
                                       subsectors[targetSsId].Sector.Floor.Z < plan.TargetTopZ - MaxStepUpHeight;
            if (!canElevateLowerLift)
                return;
        }

        if (blockAvoidZonesInBfs)
        {
            var box = subsectors[targetSsId].BoundingBox;
            Vec2D c = new((box.Min.X + box.Max.X) * 0.5, (box.Min.Y + box.Max.Y) * 0.5);
            if (IsSubsectorInAvoidZone(targetSsId, c, world.Gametick))
                return;
        }

        int planIdx = m_bfsLiftPlans.Count;
        m_bfsLiftPlans.Add(plan);

        m_visitStamp[targetSsId] = m_currentStamp;
        m_parentNode[targetSsId] = callSsId;
        m_parentSeg[targetSsId] = -1;
        m_entryPos[targetSsId] = plan.ExitPos;
        m_parentJumpKind[targetSsId] = (byte)WaypointKind.LiftRide;
        m_parentLiftPlanIdx[targetSsId] = planIdx;
        m_enteredDoorLine[targetSsId] = plan.TopDoorLine;
        m_reachedViaDrop[targetSsId] = callViaDrop;
        m_bfsQueue.Enqueue(targetSsId);
    }

    /// <summary>
    /// Returns true if two BFS-visited subsectors lie in the same walkable component without crossing any
    /// LiftRide, Teleport, or Jump/Gap bridge (and optionally without >24u cliff drops). Prevents a remote
    /// lift switch on one ledge from pairing with a boarding edge in a disconnected room reached via another lift.
    /// </summary>
    private bool ShareBfsWalkComponent(Subsector[] subsectors, int nodeA, int nodeB, bool allowDrops)
    {
        int ssCount = subsectors.Length;
        if ((uint)nodeA >= (uint)ssCount || (uint)nodeB >= (uint)ssCount)
            return false;
        if (m_visitStamp[nodeA] != m_currentStamp || m_visitStamp[nodeB] != m_currentStamp)
            return false;
        int rootA = FindBfsWalkComponentRoot(subsectors, nodeA, allowDrops);
        int rootB = FindBfsWalkComponentRoot(subsectors, nodeB, allowDrops);
        return rootA >= 0 && rootA == rootB;
    }

    private int FindBfsWalkComponentRoot(Subsector[] subsectors, int node, bool allowDrops)
    {
        int cur = node;
        for (int guard = 0; guard < 2048; guard++)
        {
            int parent = m_parentNode[cur];
            if (parent < 0 || m_parentJumpKind[cur] != (byte)WaypointKind.Walk)
                return cur;
            if (!allowDrops &&
                Math.Abs(subsectors[parent].Sector.Floor.Z - subsectors[cur].Sector.Floor.Z) > MaxStepUpHeight)
            {
                return cur;
            }
            cur = parent;
        }
        return cur;
    }

    private bool TryEnqueueLoweringBarrierPassThroughBridges(
        WorldBase world,
        Player player,
        Line? callLine,
        Vec2D callPos,
        Vec2D callAltPos,
        int callSsId,
        Sector liftSec,
        Subsector[] subsectors,
        SubsectorSegment[] segments,
        int[] partners,
        List<Line> allLines,
        Resources.Definitions.Locks.LockDefinitions lockDefs,
        double requiredHeight,
        bool blockAvoidZonesInBfs)
    {
        double liftTopZ = liftSec.ActiveFloorMove != null
            ? Math.Max(liftSec.Floor.Z, liftSec.ActiveFloorMove.MaxZ)
            : liftSec.Floor.Z;
        double liftMinZ = liftSec.ActiveFloorMove != null
            ? Math.Min(liftSec.Floor.Z, liftSec.ActiveFloorMove.MinZ)
            : liftSec.Floor.Z;
        if (liftSec.ActiveFloorMove == null)
        {
            var sLines = liftSec.Lines;
            for (int li = 0; li < sLines.Length; li++)
            {
                var sl = sLines[li];
                if (sl.Back == null)
                    continue;
                var adj = sl.Front.Sector.Id == liftSec.Id ? sl.Back.Sector : sl.Front.Sector;
                if (adj.Id != liftSec.Id && adj.Floor.Z < liftMinZ)
                    liftMinZ = adj.Floor.Z;
            }
        }

        if (liftTopZ <= liftMinZ + MaxStepUpHeight)
            return false;
        // Only bridge open-headroom raised floor partition barriers (e.g. MAP16 s17 128..256 separating
        // s16(0) from s13(0) & s7(0..120)); sealed flush-to-ceiling remote wall-doors (e.g. MAP15 s68 120..120,
        // s8 232..232, MAP16 s106 192..192) are opened on demand by Priority 1.2/1.15 so they never expose
        // exit-tower triggers ahead of unowned keys!
        if (liftSec.Ceiling.Z - liftTopZ < requiredHeight)
            return false;

        int ssCount = subsectors.Length;
        var boardCandidates = new List<(int SecId, Vec2D WaitPt, Vec2D EdgePt)>();

        for (int ssId = 0; ssId < ssCount; ssId++)
        {
            var ss = subsectors[ssId];
            if (ss.Sector.Id != liftSec.Id)
                continue;
            int segEnd = ss.SegIndex + ss.SegCount;
            for (int s = ss.SegIndex; s < segEnd; s++)
            {
                int partnerId = partners[s];
                if ((uint)partnerId >= (uint)ssCount)
                    continue;
                var partnerSec = subsectors[partnerId].Sector;
                if (partnerSec.Id == liftSec.Id)
                    continue;
                if (Math.Abs(partnerSec.Floor.Z - liftMinZ) > MaxStepUpHeight)
                    continue;
                if (Math.Min(liftSec.Ceiling.Z, partnerSec.Ceiling.Z) - Math.Max(liftMinZ, partnerSec.Floor.Z) < requiredHeight)
                    continue;

                ref var seg = ref segments[s];
                Line? portalLine = (seg.LineId >= 0 && (uint)seg.LineId < (uint)allLines.Count) ? allLines[seg.LineId] : null;
                if (portalLine != null && (portalLine.Back == null ||
                    portalLine.Flags.Blocking.Players || portalLine.Flags.Blocking.Everything ||
                    portalLine.Flags.Blocking.PlayersMbf21 || portalLine.Flags.Blocking.LegacyImpassible ||
                    portalLine.Segment.Length() < 28.0))
                    continue;

                double segLenSq = (seg.End.X - seg.Start.X) * (seg.End.X - seg.Start.X) +
                                  (seg.End.Y - seg.Start.Y) * (seg.End.Y - seg.Start.Y);
                if (segLenSq < 16.0)
                    continue;

                Vec2D segMid = new((seg.Start.X + seg.End.X) * 0.5, (seg.Start.Y + seg.End.Y) * 0.5);
                Vec2D dirOut = ComputeOutwardSegNormal(world, in seg, liftSec.Id, segMid);
                if (dirOut.X == 0 && dirOut.Y == 0)
                    continue;

                if (!TryFindClearLiftEdgePoint(world, player, in seg, dirOut, liftSec.Id, partnerSec.Floor.Z, outDist: 36.0, lockDefs, out Vec2D waitPt, out Vec2D clearEdgePt))
                    continue;
                if (callPos.DistanceSquared(waitPt) > 640.0 * 640.0)
                    continue;

                int waitSsId = world.ToSubsector(waitPt.X, waitPt.Y).Id;
                bool boardReachable = ShareBfsWalkComponent(subsectors, callSsId, partnerId, allowDrops: true) ||
                                      ((uint)waitSsId < (uint)ssCount &&
                                       ShareBfsWalkComponent(subsectors, callSsId, waitSsId, allowDrops: true) &&
                                       Math.Abs(subsectors[waitSsId].Sector.Floor.Z - partnerSec.Floor.Z) <= MaxStepUpHeight);
                if (boardReachable)
                    boardCandidates.Add((partnerSec.Id, waitPt, clearEdgePt));
            }
        }

        if (boardCandidates.Count == 0)
            return false;

        // Pick the cleanest lowering pass-through crossing for each distinct unvisited lower-side sector
        var bestByExitSec = new Dictionary<int, (double Score, int TargetSsId, LiftPlan Plan)>();

        for (int ssId = 0; ssId < ssCount; ssId++)
        {
            var ss = subsectors[ssId];
            if (ss.Sector.Id != liftSec.Id)
                continue;
            int segStart = ss.SegIndex;
            int segEnd = segStart + ss.SegCount;
            for (int s = segStart; s < segEnd; s++)
            {
                int partnerId = partners[s];
                if ((uint)partnerId >= (uint)ssCount)
                    continue;
                var partnerSec = subsectors[partnerId].Sector;
                if (partnerSec.Id == liftSec.Id)
                    continue;
                if (Math.Abs(partnerSec.Floor.Z - liftMinZ) > MaxStepUpHeight)
                    continue;

                ref var seg = ref segments[s];
                Line? portalLine = (seg.LineId >= 0 && (uint)seg.LineId < (uint)allLines.Count) ? allLines[seg.LineId] : null;
                if (portalLine != null && (portalLine.Back == null ||
                    portalLine.Flags.Blocking.Players || portalLine.Flags.Blocking.Everything ||
                    portalLine.Flags.Blocking.PlayersMbf21 || portalLine.Flags.Blocking.LegacyImpassible ||
                    portalLine.Segment.Length() < 28.0))
                    continue;

                double segLenSq = (seg.End.X - seg.Start.X) * (seg.End.X - seg.Start.X) +
                                  (seg.End.Y - seg.Start.Y) * (seg.End.Y - seg.Start.Y);
                if (segLenSq < 16.0)
                    continue;

                bool isDoor = portalLine != null && IsWalkThroughDoorLineFromSide(player, portalLine, liftSec.Id, lockDefs);
                double openAtBottom = Math.Min(liftSec.Ceiling.Z, partnerSec.Ceiling.Z) - Math.Max(liftMinZ, partnerSec.Floor.Z);
                if (openAtBottom < requiredHeight && !isDoor)
                    continue;

                Vec2D segMid = new((seg.Start.X + seg.End.X) * 0.5, (seg.Start.Y + seg.End.Y) * 0.5);
                Vec2D dirOut = ComputeOutwardSegNormal(world, in seg, liftSec.Id, segMid);
                if (dirOut.X == 0 && dirOut.Y == 0)
                    continue;

                Vec2D exitPt;
                Vec2D exitEdgePt;
                if (isDoor)
                {
                    exitEdgePt = segMid;
                    exitPt = new Vec2D(segMid.X + dirOut.X * 34.0, segMid.Y + dirOut.Y * 34.0);
                }
                else if (!TryFindClearLiftEdgePoint(world, player, in seg, dirOut, liftSec.Id, partnerSec.Floor.Z, outDist: 36.0, lockDefs, out exitPt, out exitEdgePt))
                {
                    continue;
                }

                var exitSs = world.ToSubsector(exitPt.X, exitPt.Y);
                int targetSsId = (exitSs.Sector.Id != liftSec.Id &&
                                  (uint)exitSs.Id < (uint)ssCount &&
                                  Math.Abs(exitSs.Sector.Floor.Z - partnerSec.Floor.Z) <= MaxStepUpHeight &&
                                  exitSs.Sector.Ceiling.Z - exitSs.Sector.Floor.Z >= requiredHeight)
                    ? exitSs.Id
                    : partnerId;

                bool isUnvisited = m_visitStamp[targetSsId] != m_currentStamp ||
                                   (m_reachedViaDrop[targetSsId] && !m_reachedViaDrop[callSsId]);
                if (!isUnvisited)
                    continue;
                if (callPos.DistanceSquared(exitPt) > 640.0 * 640.0)
                    continue;

                // Pair with the nearest visited boarding edge belonging to a DIFFERENT sector than partnerSec
                int bestBoardIdx = -1;
                double bestCrossDistSq = 420.0 * 420.0;
                for (int bi = 0; bi < boardCandidates.Count; bi++)
                {
                    if (boardCandidates[bi].SecId == partnerSec.Id)
                        continue;
                    double cdSq = boardCandidates[bi].WaitPt.DistanceSquared(exitPt);
                    if (cdSq < bestCrossDistSq)
                    {
                        bestCrossDistSq = cdSq;
                        bestBoardIdx = bi;
                    }
                }
                if (bestBoardIdx < 0)
                    continue;

                var board = boardCandidates[bestBoardIdx];
                Vec2D platPt = new((board.EdgePt.X + exitEdgePt.X) * 0.5, (board.EdgePt.Y + exitEdgePt.Y) * 0.5);
                if (world.ToSubsector(platPt.X, platPt.Y).Sector.Id != liftSec.Id)
                    platPt = new Vec2D(exitEdgePt.X - dirOut.X * 16.0, exitEdgePt.Y - dirOut.Y * 16.0);
                if (world.ToSubsector(platPt.X, platPt.Y).Sector.Id != liftSec.Id)
                    platPt = new Vec2D(exitEdgePt.X - dirOut.X * 24.0, exitEdgePt.Y - dirOut.Y * 24.0);
                if (world.ToSubsector(platPt.X, platPt.Y).Sector.Id != liftSec.Id)
                    platPt = new Vec2D(exitEdgePt.X - dirOut.X * 10.0, exitEdgePt.Y - dirOut.Y * 10.0);
                if (world.ToSubsector(platPt.X, platPt.Y).Sector.Id != liftSec.Id && ss.SegCount > 0)
                {
                    double sx = 0, sy = 0;
                    for (int k = segStart; k < segEnd; k++)
                    {
                        sx += segments[k].Start.X;
                        sy += segments[k].Start.Y;
                    }
                    platPt = new Vec2D(sx / ss.SegCount, sy / ss.SegCount);
                }

                double score = 1000.0 - Math.Sqrt(bestCrossDistSq) + Math.Min(Math.Sqrt(segLenSq), 128.0) * 0.5;
                if (!bestByExitSec.TryGetValue(partnerSec.Id, out var prev) || score > prev.Score)
                {
                    var passPlan = new LiftPlan(
                        callLine, callPos, callAltPos, liftSec.Id,
                        board.WaitPt, platPt, exitPt,
                        isDoor ? portalLine : null,
                        liftMinZ, isIslandTop: false, isDownward: true);
                    bestByExitSec[partnerSec.Id] = (score, targetSsId, passPlan);
                }
            }
        }

        if (bestByExitSec.Count == 0)
            return false;

        bool enqueuedAny = false;
        foreach (var entry in bestByExitSec.Values)
        {
            EnqueueResolvedLiftPlan(world, subsectors, callSsId, entry.TargetSsId, in entry.Plan, blockAvoidZonesInBfs);
            enqueuedAny = true;
        }
        return enqueuedAny;
    }

    private bool TryBuildDownwardLiftRidePlan(
        WorldBase world,
        Player player,
        Line callLine,
        Vec2D callPos,
        Vec2D callAltPos,
        int callSsId,
        Sector liftSec,
        Subsector[] subsectors,
        SubsectorSegment[] segments,
        int[] partners,
        List<Line> allLines,
        Resources.Definitions.Locks.LockDefinitions lockDefs,
        double requiredHeight,
        bool requireBfsBoardable,
        out LiftPlan plan,
        out int bestLowerSsId)
    {
        plan = default;
        bestLowerSsId = -1;
        int ssCount = subsectors.Length;

        double liftTopZ = liftSec.ActiveFloorMove != null
            ? Math.Max(liftSec.Floor.Z, liftSec.ActiveFloorMove.MaxZ)
            : liftSec.Floor.Z;

        if (liftSec.Ceiling.Z - liftTopZ < requiredHeight)
            return false;

        // Caller must stand at the upper elevation (within +-24u of liftTopZ) to step onto the sinking floor.
        // For CrossLine triggers bordering an already-descending lift (e.g. MAP11 L741 on s134 or L744 on s125),
        // callPos may lie on the lowering lift itself while callAltPos lies on the upper landing!
        var callSec = world.ToSubsector(callPos.X, callPos.Y).Sector;
        Vec2D callDistOrigin = callPos;
        int effectiveCallSsId = callSsId;
        bool callAtTop = Math.Abs(callSec.Floor.Z - liftTopZ) <= MaxStepUpHeight;
        if (!callAtTop && callSec.Id == liftSec.Id)
        {
            var altSs = world.ToSubsector(callAltPos.X, callAltPos.Y);
            if (Math.Abs(altSs.Sector.Floor.Z - liftTopZ) <= MaxStepUpHeight)
            {
                callAtTop = true;
                callDistOrigin = callAltPos;
                effectiveCallSsId = altSs.Id;
            }
        }
        if (!callAtTop)
            return false;

        // Doom lowering lifts drop to the lowest adjacent floor; determine that destination elevation first
        double minAdjFloor = liftTopZ;
        var sLines = liftSec.Lines;
        for (int i = 0; i < sLines.Length; i++)
        {
            var sl = sLines[i];
            if (sl.Back == null)
                continue;
            var adj = sl.Front.Sector.Id == liftSec.Id ? sl.Back.Sector : sl.Front.Sector;
            if (adj.Id != liftSec.Id && adj.Floor.Z < minAdjFloor)
                minAdjFloor = adj.Floor.Z;
        }
        if (minAdjFloor >= liftTopZ - MaxStepUpHeight)
            return false;

        bool foundUpperBoard = false;
        double bestBoardDistSq = double.MaxValue;
        Vec2D bestBoardWait = Vec2D.Zero;
        Vec2D bestPlatformPos = Vec2D.Zero;

        int bestLowerScore = int.MinValue;
        double bestLowerFloorZ = minAdjFloor;
        Vec2D bestLowerExit = Vec2D.Zero;
        Line? bestLowerDoor = null;

        for (int ssId = 0; ssId < ssCount; ssId++)
        {
            var ss = subsectors[ssId];
            if (ss.Sector.Id != liftSec.Id)
                continue;

            int segStart = ss.SegIndex;
            int segEnd = segStart + ss.SegCount;

            // Sealed ceiling-pocket / already-aboard fallback (e.g. trapped atop MAP06 s98 at Z=184):
            // keep bestBoardDistSq at MaxValue so any reachable upper boarding edge closer to callPos still wins
            // (e.g. MAP06 L570 -> L561 -> s149 uses the near edge rather than the far center of a wide lift!).
            if (!foundUpperBoard &&
                (requireBfsBoardable
                    ? ShareBfsWalkComponent(subsectors, effectiveCallSsId, ssId, allowDrops: false)
                    : player.Sector.Id == liftSec.Id) &&
                ss.SegCount > 0)
            {
                double sx = 0, sy = 0;
                for (int k = segStart; k < segEnd; k++)
                {
                    sx += segments[k].Start.X;
                    sy += segments[k].Start.Y;
                }
                Vec2D center = new(sx / ss.SegCount, sy / ss.SegCount);
                bestBoardWait = center;
                bestPlatformPos = center;
                foundUpperBoard = true;
            }

            for (int s = segStart; s < segEnd; s++)
            {
                int partnerId = partners[s];
                if ((uint)partnerId >= (uint)ssCount)
                    continue;

                var partnerSec = subsectors[partnerId].Sector;
                if (partnerSec.Id == liftSec.Id)
                    continue;

                ref var seg = ref segments[s];
                Line? portalLine = (seg.LineId >= 0 && (uint)seg.LineId < (uint)allLines.Count) ? allLines[seg.LineId] : null;
                if (portalLine != null)
                {
                    if (portalLine.Back == null)
                        continue;
                    if (portalLine.Flags.Blocking.Players || portalLine.Flags.Blocking.Everything ||
                        portalLine.Flags.Blocking.PlayersMbf21 || portalLine.Flags.Blocking.LegacyImpassible)
                        continue;
                }

                double segLen = Math.Sqrt(
                    (seg.End.X - seg.Start.X) * (seg.End.X - seg.Start.X) +
                    (seg.End.Y - seg.Start.Y) * (seg.End.Y - seg.Start.Y));
                if (segLen < 4.0 || (portalLine != null && portalLine.Segment.Length() < 28.0))
                    continue;

                Vec2D segMid = new((seg.Start.X + seg.End.X) * 0.5, (seg.Start.Y + seg.End.Y) * 0.5);
                Vec2D dirOut = ComputeOutwardSegNormal(world, in seg, liftSec.Id, segMid);
                if (dirOut.X == 0 && dirOut.Y == 0)
                    continue;

                // Candidate 1: Upper boarding edge reachable in Phase 1 (within +-24u of liftTopZ;
                // also accept when a thin <=16u trim subsector sits between the visited approach floor and the lift)
                if (Math.Abs(partnerSec.Floor.Z - liftTopZ) <= MaxStepUpHeight &&
                    Math.Min(liftSec.Ceiling.Z, partnerSec.Ceiling.Z) - Math.Max(liftTopZ, partnerSec.Floor.Z) >= requiredHeight)
                {
                    Vec2D waitPt = new(segMid.X + dirOut.X * 26.0, segMid.Y + dirOut.Y * 26.0);
                    int waitSsId = world.ToSubsector(waitPt.X, waitPt.Y).Id;
                    bool upperBoardReachable = requireBfsBoardable
                        ? (ShareBfsWalkComponent(subsectors, effectiveCallSsId, partnerId, allowDrops: false) ||
                           ((uint)waitSsId < (uint)ssCount &&
                            ShareBfsWalkComponent(subsectors, effectiveCallSsId, waitSsId, allowDrops: false) &&
                            Math.Abs(subsectors[waitSsId].Sector.Floor.Z - partnerSec.Floor.Z) <= MaxStepUpHeight))
                        : Math.Abs(partnerSec.Floor.Z - player.Position.Z) <= MaxStepUpHeight;
                    double distSq = callDistOrigin.DistanceSquared(waitPt);
                    if (upperBoardReachable && distSq <= 800.0 * 800.0 && distSq < bestBoardDistSq)
                    {
                        Vec2D platPt = new(segMid.X - dirOut.X * 40.0, segMid.Y - dirOut.Y * 40.0);
                        if (world.ToSubsector(platPt.X, platPt.Y).Sector.Id != liftSec.Id)
                            platPt = new Vec2D(segMid.X - dirOut.X * 28.0, segMid.Y - dirOut.Y * 28.0);
                        if (world.ToSubsector(platPt.X, platPt.Y).Sector.Id != liftSec.Id)
                        {
                            double sx = 0, sy = 0;
                            for (int k = segStart; k < segEnd; k++)
                            {
                                sx += segments[k].Start.X;
                                sy += segments[k].Start.Y;
                            }
                            platPt = ss.SegCount > 0 ? new Vec2D(sx / ss.SegCount, sy / ss.SegCount) : segMid;
                        }
                        bestBoardDistSq = distSq;
                        bestBoardWait = waitPt;
                        bestPlatformPos = platPt;
                        foundUpperBoard = true;
                    }
                    continue;
                }

                // Candidate 2: Unvisited (or drop-only) lower tunnel/room/shaft exit edge that opens cleanly
                // once lift lowers to minAdjFloor (handles both sealed ceiling-lip lifts like MAP05 s120->s138
                // and open-shaft descending elevators like MAP06 s122->s103!)
                if (partnerSec.Floor.Z < liftTopZ - MaxStepUpHeight &&
                    partnerSec.Floor.Z <= minAdjFloor + MaxStepUpHeight)
                {
                    bool isDoor = portalLine != null && IsWalkThroughDoorLineFromSide(player, portalLine, liftSec.Id, lockDefs);
                    double openAtBottom = Math.Min(liftSec.Ceiling.Z, partnerSec.Ceiling.Z) - Math.Max(minAdjFloor, partnerSec.Floor.Z);
                    bool openClearAtBottom = openAtBottom >= requiredHeight;
                    if (!openClearAtBottom && !isDoor)
                        continue;

                    // Verify a player-width body can actually pass clear out through this lower edge
                    // (rejects exact-32u pillar cages like MAP06 s122's West/South edges and picks open North s118!)
                    Vec2D exitPt;
                    if (isDoor)
                    {
                        exitPt = new Vec2D(segMid.X + dirOut.X * 34.0, segMid.Y + dirOut.Y * 34.0);
                    }
                    else if (!TryFindClearLiftEdgePoint(world, player, in seg, dirOut, liftSec.Id, partnerSec.Floor.Z, outDist: 40.0, lockDefs, out exitPt, out _))
                    {
                        continue;
                    }

                    // Anchor BFS at the actual open subsector containing exitPt (past thin 8u-16u threshold strips
                    // wedged against the raised lift wall, e.g. MAP06 L359 -> s118 -> open s103 at Y=744!).
                    var exitSs = world.ToSubsector(exitPt.X, exitPt.Y);
                    int targetLowerSsId = (exitSs.Sector.Id != liftSec.Id &&
                                           (uint)exitSs.Id < (uint)ssCount &&
                                           Math.Abs(exitSs.Sector.Floor.Z - partnerSec.Floor.Z) <= MaxStepUpHeight &&
                                           exitSs.Sector.Ceiling.Z - exitSs.Sector.Floor.Z >= requiredHeight)
                        ? exitSs.Id
                        : partnerId;

                    bool isUnvisitedOrDropOnly = m_currentStamp > 0 && (uint)targetLowerSsId < (uint)m_visitStamp.Length &&
                                                 (m_visitStamp[targetLowerSsId] != m_currentStamp || m_reachedViaDrop[targetLowerSsId]);
                    if (!isUnvisitedOrDropOnly)
                        continue;

                    bool isUnexplored = (uint)targetLowerSsId < (uint)m_exploredStamp.Length && m_exploredStamp[targetLowerSsId] != m_currentExploreEpoch;
                    int score = (isUnexplored ? 500 : 0) + (openClearAtBottom ? 100 : 50) + (int)Math.Min(segLen, 128.0);
                    if (score > bestLowerScore)
                    {
                        bestLowerScore = score;
                        bestLowerSsId = targetLowerSsId;
                        // Target Z is always the lift's actual lowered floor (minAdjFloor), NEVER a lower step
                        // beyond exitPt (e.g. MAP06 s9 lowers to s8=56 while exitPt crosses into s5=40: using 40
                        // would make liftSec.Floor.Z <= targetZ + 12 permanently false and trap the bot on s9!).
                        bestLowerFloorZ = minAdjFloor;
                        bestLowerExit = exitPt;
                        bestLowerDoor = isDoor ? portalLine : null;
                    }
                }
            }
        }

        if (!foundUpperBoard || bestLowerSsId < 0)
            return false;

        plan = new LiftPlan(callLine, callPos, callAltPos, liftSec.Id, bestBoardWait, bestPlatformPos, bestLowerExit, bestLowerDoor, bestLowerFloorZ, isIslandTop: false, isDownward: true);
        return true;
    }

    private bool TryBuildLiftRidePlan(
        WorldBase world,
        Player player,
        Line? callLine,
        Vec2D callPos,
        Vec2D callAltPos,
        int callSsId,
        Sector liftSec,
        Subsector[] subsectors,
        SubsectorSegment[] segments,
        int[] partners,
        List<Line> allLines,
        Resources.Definitions.Locks.LockDefinitions lockDefs,
        double requiredHeight,
        bool requirePhase1Boardable,
        bool requireUnvisitedUpper,
        out LiftPlan plan,
        out int bestUpperSsId,
        out LiftPlan launchTopPlan,
        out int launchTopSsId)
    {
        plan = default;
        bestUpperSsId = -1;
        launchTopPlan = default;
        launchTopSsId = -1;
        int ssCount = subsectors.Length;

        // Determine the elevator's travel range (current floor, active MinZ/MaxZ, or adjacent floor extremes for perpetual platforms)
        bool isPerpetual = liftSec.ActiveFloorMove?.MoveData.MoveRepetition == MoveRepetition.Perpetual ||
                           (callLine != null && callLine.Special.LineSpecialType is
                               ZDoomLineSpecialType.LiftPerpetual or ZDoomLineSpecialType.PlatPerpetualRaiseLip);
        double liftTopZ = liftSec.ActiveFloorMove != null
            ? Math.Max(liftSec.Floor.Z, liftSec.ActiveFloorMove.MaxZ)
            : liftSec.Floor.Z;
        double liftMinZ = liftSec.ActiveFloorMove != null
            ? Math.Min(liftSec.Floor.Z, liftSec.ActiveFloorMove.MinZ)
            : liftSec.Floor.Z;
        if (isPerpetual && liftSec.ActiveFloorMove == null)
        {
            var sLines = liftSec.Lines;
            for (int li = 0; li < sLines.Length; li++)
            {
                var sl = sLines[li];
                if (sl.Back == null)
                    continue;
                var adj = sl.Front.Sector.Id == liftSec.Id ? sl.Back.Sector : sl.Front.Sector;
                if (adj.Id == liftSec.Id)
                    continue;
                if (adj.Floor.Z > liftTopZ)
                    liftTopZ = adj.Floor.Z;
                if (adj.Floor.Z < liftMinZ)
                    liftMinZ = adj.Floor.Z;
            }
        }
        else if (liftSec.ActiveFloorMove == null)
        {
            var sLines = liftSec.Lines;
            for (int li = 0; li < sLines.Length; li++)
            {
                var sl = sLines[li];
                if (sl.Back == null)
                    continue;
                var adj = sl.Front.Sector.Id == liftSec.Id ? sl.Back.Sector : sl.Front.Sector;
                if (adj.Id != liftSec.Id && adj.Floor.Z < liftMinZ)
                    liftMinZ = adj.Floor.Z;
            }
        }

        if (liftSec.Ceiling.Z - liftTopZ < requiredHeight)
            return false;

        var callSec = world.ToSubsector(callPos.X, callPos.Y).Sector;

        bool foundBoard = false;
        double bestBoardDistSq = double.MaxValue;
        double bestBoardFloorZ = 0.0;
        int bestBoardSecId = -1;
        Vec2D bestBoardWait = Vec2D.Zero;
        Vec2D bestPlatformPos = Vec2D.Zero;

        int bestUpperScore = int.MinValue;
        double bestUpperTargetZ = liftTopZ;
        Vec2D bestUpperExit = Vec2D.Zero;
        Line? bestTopDoor = null;

        for (int ssId = 0; ssId < ssCount; ssId++)
        {
            var ss = subsectors[ssId];
            if (ss.Sector.Id != liftSec.Id)
                continue;

            int segStart = ss.SegIndex;
            int segEnd = segStart + ss.SegCount;
            for (int s = segStart; s < segEnd; s++)
            {
                int partnerId = partners[s];
                if ((uint)partnerId >= (uint)ssCount)
                    continue;

                var partnerSs = subsectors[partnerId];
                var partnerSec = partnerSs.Sector;
                if (partnerSec.Id == liftSec.Id)
                    continue;

                ref var seg = ref segments[s];
                Line? portalLine = (seg.LineId >= 0 && (uint)seg.LineId < (uint)allLines.Count) ? allLines[seg.LineId] : null;
                if (portalLine != null)
                {
                    if (portalLine.Back == null)
                        continue;
                    if (portalLine.Flags.Blocking.Players || portalLine.Flags.Blocking.Everything ||
                        portalLine.Flags.Blocking.PlayersMbf21 || portalLine.Flags.Blocking.LegacyImpassible)
                        continue;
                }

                double segLen = Math.Sqrt(
                    (seg.End.X - seg.Start.X) * (seg.End.X - seg.Start.X) +
                    (seg.End.Y - seg.Start.Y) * (seg.End.Y - seg.Start.Y));
                if (segLen < 4.0 || (portalLine != null && portalLine.Segment.Length() < 28.0))
                    continue;

                Vec2D segMid = new((seg.Start.X + seg.End.X) * 0.5, (seg.Start.Y + seg.End.Y) * 0.5);
                Vec2D dirOut = ComputeOutwardSegNormal(world, in seg, liftSec.Id, segMid);
                if (dirOut.X == 0 && dirOut.Y == 0)
                    continue;

                // Candidate 1: Boarding edge — strictly lower than liftTopZ by > 24u (normal lift),
                // OR same-height perpetual drawbridge edge (e.g. MAP12 s2(40) <-> s6(-24..40) <-> s8(40))
                // when the drawbridge is currently lowered below partnerSec.Floor.Z!
                bool isLowerBoard = partnerSec.Floor.Z < liftTopZ - MaxStepUpHeight;
                bool isPerpetualDrawbridgeBoard = !isLowerBoard && isPerpetual &&
                                                  liftTopZ > liftMinZ + MaxStepUpHeight &&
                                                  partnerSec.Floor.Z <= liftTopZ + MaxStepUpHeight &&
                                                  partnerSec.Floor.Z >= liftMinZ - MaxStepUpHeight &&
                                                  liftSec.Floor.Z < partnerSec.Floor.Z - MaxStepUpHeight;
                if ((isLowerBoard || isPerpetualDrawbridgeBoard) &&
                    partnerSec.Ceiling.Z - partnerSec.Floor.Z >= requiredHeight)
                {
                    // Do not construct an upward lift plan that calls from a dry upper rim (e.g. MAP09 s18 Z=0 L235)
                    // and then expects to drop >24u into a damaging slime pit (s15 Z=-64) just to ride back up to the
                    // SAME elevation; DO allow dropping across a basin to board a lift climbing to a STRICTLY HIGHER tier
                    // (e.g. MAP09 s115 Z=-136 L403 -> s125 Z=-72, and s125 Z=-72 L428 -> s123 Z=-8)!
                    if (partnerSec.SectorDamageSpecial != null && callSec.SectorDamageSpecial == null &&
                        partnerSec.Floor.Z < callSec.Floor.Z - MaxStepUpHeight &&
                        liftTopZ <= callSec.Floor.Z + MaxStepUpHeight)
                        continue;

                    if (TryFindClearLiftEdgePoint(world, player, in seg, dirOut, liftSec.Id, partnerSec.Floor.Z, outDist: 36.0, lockDefs, out Vec2D waitPt, out Vec2D clearEdgePt))
                    {
                        int waitSsId = world.ToSubsector(waitPt.X, waitPt.Y).Id;
                        bool boardReachable = requirePhase1Boardable
                            ? (callSsId >= 0
                                ? (ShareBfsWalkComponent(subsectors, callSsId, partnerId, allowDrops: true) ||
                                   ((uint)waitSsId < (uint)ssCount &&
                                    ShareBfsWalkComponent(subsectors, callSsId, waitSsId, allowDrops: true) &&
                                    Math.Abs(subsectors[waitSsId].Sector.Floor.Z - partnerSec.Floor.Z) <= MaxStepUpHeight))
                                : (m_visitStamp[partnerId] == m_currentStamp ||
                                   ((uint)waitSsId < (uint)ssCount && m_visitStamp[waitSsId] == m_currentStamp &&
                                    Math.Abs(subsectors[waitSsId].Sector.Floor.Z - partnerSec.Floor.Z) <= MaxStepUpHeight)))
                            : Math.Abs(partnerSec.Floor.Z - player.Position.Z) <= MaxStepUpHeight;

                        if (boardReachable)
                        {
                            double maxCallToBoardDist = (callLine != null && callLine.SectorTag != 0) ? 1200.0 : 800.0;
                            double distSq = callPos.DistanceSquared(waitPt);
                            if (distSq <= maxCallToBoardDist * maxCallToBoardDist && distSq < bestBoardDistSq)
                            {
                                // Compute safe platform center well inside liftSec AND clear of any bordering
                                // low-ceiling sectors (< liftTopZ + requiredHeight) so the rising lift never bonks
                                // the player's head and reverses (e.g. MAP16 s17 rising next to s7 Ceiling=120!).
                                Vec2D platPt = new(clearEdgePt.X - dirOut.X * 40.0, clearEdgePt.Y - dirOut.Y * 40.0);
                                if (world.ToSubsector(platPt.X, platPt.Y).Sector.Id != liftSec.Id)
                                    platPt = new Vec2D(clearEdgePt.X - dirOut.X * 28.0, clearEdgePt.Y - dirOut.Y * 28.0);
                                if (world.ToSubsector(platPt.X, platPt.Y).Sector.Id != liftSec.Id)
                                {
                                    double sx = 0, sy = 0;
                                    for (int k = segStart; k < segEnd; k++)
                                    {
                                        sx += segments[k].Start.X;
                                        sy += segments[k].Start.Y;
                                    }
                                    platPt = ss.SegCount > 0 ? new Vec2D(sx / ss.SegCount, sy / ss.SegCount) : clearEdgePt;
                                }
                                platPt = AdjustLiftPlatformClearOfLowCeilings(
                                    world, player, liftSec, platPt, liftTopZ, requiredHeight, subsectors, segments);

                                bestBoardDistSq = distSq;
                                bestBoardFloorZ = partnerSec.Floor.Z;
                                bestBoardSecId = partnerSec.Id;
                                bestBoardWait = waitPt;
                                bestPlatformPos = platPt;
                                foundBoard = true;
                            }
                        }
                    }

                    // Lower boarding edges (strictly below liftTopZ - 24u) may also be mid-height exit landings
                    // ONLY when strictly above liftMinZ + 24u (e.g. MAP12 s41(40..168) -> mid-height alcove s42(104)!).
                    if (isLowerBoard && partnerSec.Floor.Z <= liftMinZ + MaxStepUpHeight)
                        continue;
                }

                // Candidate 2: Upper or mid-height landing exit edge (within (liftMinZ + 24u, liftTopZ + 24u],
                // open OR walk-through door; supports standard top landings, same-height perpetual drawbridge far sides,
                // and mid-height elevator landings like MAP12 s41(40..168) -> s42(104)!).
                bool isTopLanding = partnerSec.Floor.Z >= liftTopZ - MaxStepUpHeight &&
                                    partnerSec.Floor.Z <= liftTopZ + MaxStepUpHeight;
                bool isMidLanding = !isTopLanding &&
                                    partnerSec.Floor.Z > liftMinZ + MaxStepUpHeight &&
                                    partnerSec.Floor.Z < liftTopZ - MaxStepUpHeight;
                if (isTopLanding || isMidLanding)
                {
                    if (bestBoardSecId >= 0 && partnerSec.Id == bestBoardSecId && !requireUnvisitedUpper)
                        continue;

                    bool isDoor = portalLine != null && IsWalkThroughDoorLineFromSide(player, portalLine, liftSec.Id, lockDefs);
                    double edgeTargetZ = isMidLanding ? partnerSec.Floor.Z : liftTopZ;
                    double openCeil = Math.Min(liftSec.Ceiling.Z, partnerSec.Ceiling.Z);
                    double openFloor = Math.Max(edgeTargetZ, partnerSec.Floor.Z);
                    bool openClear = openCeil - openFloor >= requiredHeight;
                    if (!openClear && !isDoor)
                        continue;

                    bool isUnvisited = m_currentStamp > 0 && (uint)partnerId < (uint)m_visitStamp.Length && m_visitStamp[partnerId] != m_currentStamp;
                    if (requireUnvisitedUpper && !isUnvisited)
                        continue;

                    Vec2D exitPt;
                    if (isDoor)
                        exitPt = new Vec2D(segMid.X + dirOut.X * 34.0, segMid.Y + dirOut.Y * 34.0);
                    else if (!TryFindClearLiftEdgePoint(world, player, in seg, dirOut, liftSec.Id, openFloor, outDist: 34.0, lockDefs, out exitPt, out _))
                        continue;

                    bool isUnexplored = (uint)partnerId < (uint)m_exploredStamp.Length && m_exploredStamp[partnerId] != m_currentExploreEpoch;
                    int score = (isUnvisited ? 1000 : 0) + (isUnexplored ? 400 : 0) + (openClear ? 100 : 50) + (int)Math.Min(segLen, 128.0);
                    if (score > bestUpperScore)
                    {
                        bestUpperScore = score;
                        bestUpperSsId = partnerId;
                        bestUpperTargetZ = edgeTargetZ;
                        bestUpperExit = exitPt;
                        bestTopDoor = isDoor ? portalLine : null;
                    }
                }
            }
        }

        // Candidate 2b: Freestanding lift box OR elevated launch-top elevator (e.g. MAP04 crate lift s38,
        // or MAP06 main elevator s122 whose top overlooks lift-adjacent pillar s123 and chasm ledge s120!).
        // ONLY accepted when the top has open horizontal air clearance (rejects sealed ceiling pockets like MAP06 s98!)
        // AND either holds an unowned Key or has a reachable elevated platform across the open chasm.
        if (foundBoard && liftTopZ > bestBoardFloorZ + MaxStepUpHeight &&
            HasUsefulIslandDestination(world, player, liftSec, liftTopZ, bestBoardFloorZ, requiredHeight))
        {
            var liftSs = world.ToSubsector(bestPlatformPos.X, bestPlatformPos.Y);
            if (liftSs.Sector.Id == liftSec.Id && (uint)liftSs.Id < (uint)ssCount)
            {
                bool isUnvisitedAtTop = m_currentStamp > 0 && (uint)liftSs.Id < (uint)m_visitStamp.Length &&
                                        (m_visitStamp[liftSs.Id] != m_currentStamp ||
                                         liftSec.Floor.Z < liftTopZ - MaxStepUpHeight);
                if (!requireUnvisitedUpper || isUnvisitedAtTop)
                {
                    if (bestUpperSsId < 0)
                    {
                        bestUpperSsId = liftSs.Id;
                        plan = new LiftPlan(callLine, callPos, callAltPos, liftSec.Id, bestBoardWait, bestPlatformPos, bestPlatformPos, null, liftTopZ, isIslandTop: true);
                        return true;
                    }

                    // Also emit a secondary "stay on top to launch" plan alongside the side-room exit ONLY for tall
                    // open-shaft chasm elevators (deltaZ >= 192u, e.g. MAP06 s122's 552u shaft overlooking s123/s120),
                    // so standard single-story elevators with normal upper exits (e.g. MAP03 s14) always step off cleanly!
                    if (liftTopZ - bestBoardFloorZ >= 192.0)
                    {
                        launchTopSsId = liftSs.Id;
                        launchTopPlan = new LiftPlan(callLine, callPos, callAltPos, liftSec.Id, bestBoardWait, bestPlatformPos, bestPlatformPos, null, liftTopZ, isIslandTop: true);
                    }
                }
            }
        }

        if (!foundBoard || (bestUpperSsId < 0 && launchTopSsId < 0))
            return false;

        if (bestUpperSsId >= 0)
            plan = new LiftPlan(callLine, callPos, callAltPos, liftSec.Id, bestBoardWait, bestPlatformPos, bestUpperExit, bestTopDoor, bestUpperTargetZ, isIslandTop: false);
        return true;
    }

    private static bool IsLiftPointClearOfLowCeilings(
        Sector liftSec,
        Vec2D pt,
        double liftTopZ,
        double requiredHeight,
        double lowCeilRadius,
        double wallRadius)
    {
        double lowCeilSq = lowCeilRadius * lowCeilRadius;
        double wallSq = wallRadius * wallRadius;
        double needCeilZ = liftTopZ + requiredHeight;
        var sLines = liftSec.Lines;
        for (int i = 0; i < sLines.Length; i++)
        {
            var l = sLines[i];
            if (l.Back == null)
            {
                if (DistSqPointToSegment(pt, l.Segment) < wallSq)
                    return false;
                continue;
            }
            var adj = l.Front.Sector.Id == liftSec.Id ? l.Back.Sector : l.Front.Sector;
            if (adj.Id != liftSec.Id && adj.Ceiling.Z < needCeilZ &&
                DistSqPointToSegment(pt, l.Segment) < lowCeilSq)
            {
                return false;
            }
        }
        return true;
    }

    private static Vec2D AdjustLiftPlatformClearOfLowCeilings(
        WorldBase world,
        Player player,
        Sector liftSec,
        Vec2D preferredPt,
        double liftTopZ,
        double requiredHeight,
        Subsector[] subsectors,
        SubsectorSegment[] segments)
    {
        double lowCeilClear = player.Radius + 4.0;
        double wallClear = player.Radius + 1.0;
        if (world.ToSubsector(preferredPt.X, preferredPt.Y).Sector.Id == liftSec.Id &&
            IsLiftPointClearOfLowCeilings(liftSec, preferredPt, liftTopZ, requiredHeight, lowCeilClear, wallClear))
            return preferredPt;

        // First try pushing away from the closest low-ceiling edge of liftSec
        double needCeilZ = liftTopZ + requiredHeight;
        var sLines = liftSec.Lines;
        for (int i = 0; i < sLines.Length; i++)
        {
            var l = sLines[i];
            if (l.Back == null)
                continue;
            var adj = l.Front.Sector.Id == liftSec.Id ? l.Back.Sector : l.Front.Sector;
            if (adj.Id == liftSec.Id || adj.Ceiling.Z >= needCeilZ)
                continue;
            Vec2D cp = ClosestPointOnSegment(preferredPt, l.Segment);
            double dx = preferredPt.X - cp.X;
            double dy = preferredPt.Y - cp.Y;
            double d = Math.Sqrt(dx * dx + dy * dy);
            if (d >= lowCeilClear)
                continue;
            double nx, ny;
            if (d > 1e-4)
            {
                nx = dx / d;
                ny = dy / d;
            }
            else
            {
                double len = l.Segment.Delta.Length();
                if (len < 1e-4)
                    continue;
                nx = l.Segment.Delta.Y / len;
                ny = -l.Segment.Delta.X / len;
                if (l.Back.Sector.Id == liftSec.Id)
                {
                    nx = -nx;
                    ny = -ny;
                }
            }
            for (int step = 0; step < 3; step++)
            {
                double dist = lowCeilClear + 4.0 + step * 12.0;
                Vec2D cand = new(cp.X + nx * dist, cp.Y + ny * dist);
                if (world.ToSubsector(cand.X, cand.Y).Sector.Id == liftSec.Id &&
                    IsLiftPointClearOfLowCeilings(liftSec, cand, liftTopZ, requiredHeight, lowCeilClear, wallClear))
                    return cand;
            }
        }

        // Fallback: closest safe subsector centroid (or centroid-offset) inside liftSec
        double bestDistSq = double.MaxValue;
        Vec2D bestPt = preferredPt;
        bool found = false;
        for (int si = 0; si < subsectors.Length; si++)
        {
            var ss = subsectors[si];
            if (ss.Sector.Id != liftSec.Id || ss.SegCount <= 0)
                continue;
            double sx = 0.0, sy = 0.0;
            int segEnd = ss.SegIndex + ss.SegCount;
            for (int k = ss.SegIndex; k < segEnd; k++)
            {
                sx += segments[k].Start.X;
                sy += segments[k].Start.Y;
            }
            Vec2D c = new(sx / ss.SegCount, sy / ss.SegCount);
            if (world.ToSubsector(c.X, c.Y).Sector.Id == liftSec.Id &&
                IsLiftPointClearOfLowCeilings(liftSec, c, liftTopZ, requiredHeight, lowCeilClear, wallClear))
            {
                double dSq = preferredPt.DistanceSquared(c);
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestPt = c;
                    found = true;
                }
            }
        }
        return found ? bestPt : preferredPt;
    }

    private void StartLiftRideFromPlan(WorldBase world, Player player, in LiftPlan plan)
    {
        m_liftCallLine = plan.CallLine;
        m_liftCallPos = plan.CallPos;
        m_liftCallAltPos = plan.CallAltPos;
        m_liftCrossFlip = false;
        m_liftIsIslandTop = plan.IsIslandTop;
        m_liftIsDownward = plan.IsDownward;
        m_liftSectorId = plan.LiftSectorId;
        m_liftBoardWaitPos = plan.BoardWaitPos;
        m_liftPlatformPos = plan.PlatformPos;
        m_liftExitPos = plan.ExitPos;
        m_liftTopDoorLine = plan.TopDoorLine;
        m_liftTargetTopZ = plan.TargetTopZ;
        m_liftStateTicks = 0;
        m_liftRetries = 0;
        m_liftApproachWaypoints.Clear();
        m_liftApproachIndex = 0;
        m_liftApproachTick = -100;

        var liftSec = (uint)m_liftSectorId < (uint)world.Sectors.Count ? world.Sectors[m_liftSectorId] : null;
        if (liftSec == null)
        {
            m_liftState = LiftRideState.None;
            return;
        }

        if (m_liftIsDownward)
        {
            if (player.Sector.Id == m_liftSectorId)
            {
                if (liftSec.Floor.Z <= m_liftTargetTopZ + 12.0)
                    m_liftState = LiftRideState.ExitingTop;
                else if (liftSec.ActiveFloorMove is { MoveDirection: MoveDirection.Down })
                    m_liftState = LiftRideState.RidingUp;
                else
                    m_liftState = LiftRideState.CallingSwitch;
            }
            else if (liftSec.Floor.Z <= Math.Min(player.Position.Z, m_liftTargetTopZ) + MaxStepUpHeight)
            {
                m_liftState = LiftRideState.Boarding;
            }
            else if (liftSec.ActiveFloorMove is { MoveDirection: MoveDirection.Down })
            {
                m_liftState = liftSec.Floor.Z <= player.Position.Z + MaxStepUpHeight
                    ? LiftRideState.Boarding
                    : LiftRideState.WaitingForDrop;
            }
            else if (liftSec.Floor.Z <= player.Position.Z + MaxStepUpHeight &&
                     m_liftCallLine != null &&
                     (m_liftCallLine.Flags.Activations & LineActivations.CrossLine) != 0 &&
                     (m_liftCallLine.Front.Sector.Id == m_liftSectorId || m_liftCallLine.Back?.Sector.Id == m_liftSectorId))
            {
                // Walk directly onto the sinking lift (crossing its boundary trigger automatically drops it!)
                m_liftState = LiftRideState.Boarding;
            }
            else
            {
                m_liftState = LiftRideState.CallingSwitch;
            }
            return;
        }

        double boardFloorZ = world.ToSubsector(m_liftBoardWaitPos.X, m_liftBoardWaitPos.Y).Sector.Floor.Z;
        double boardRefZ = Math.Min(player.Position.Z, boardFloorZ);
        bool isPerpetual = liftSec.ActiveFloorMove?.MoveData.MoveRepetition == MoveRepetition.Perpetual;
        bool isDrawbridge = isPerpetual && boardFloorZ >= m_liftTargetTopZ - MaxStepUpHeight;
        if (player.Sector.Id == m_liftSectorId)
            m_liftState = LiftRideState.RidingUp;
        else if (isDrawbridge)
            m_liftState = liftSec.Floor.Z >= boardFloorZ - MaxStepUpHeight ? LiftRideState.Boarding : LiftRideState.WaitingForDrop;
        else if (liftSec.Floor.Z <= boardRefZ + MaxStepUpHeight)
            m_liftState = LiftRideState.Boarding;
        else if (liftSec.ActiveFloorMove is { MoveDirection: MoveDirection.Down } || isPerpetual)
            m_liftState = LiftRideState.WaitingForDrop;
        else if (m_liftCallLine != null)
            m_liftState = LiftRideState.CallingSwitch;
        else
            m_liftState = LiftRideState.None;
    }

    private bool TryEngageLiftFromActivatedLine(WorldBase world, Player player, Line liftLine)
    {
        var lockDefs = world.ArchiveCollection.Definitions.LockDefinitions;
        double requiredHeight = Math.Max(MinPassClearance, player.Height);
        var bsp = world.BspTree;
        bool isLoweringLift = IsLoweringLiftLineSpecial(liftLine.Special.LineSpecialType);
        bool staysAtTop = liftLine.Special.LineSpecialType is not (
            ZDoomLineSpecialType.LiftPerpetual or
            ZDoomLineSpecialType.PlatPerpetualRaiseLip or
            ZDoomLineSpecialType.LiftUpWaitDownStay);

        bool TryEngageForSector(Sector sec)
        {
            if (sec.ActiveFloorMove == null)
                return false;
            if (TryBuildLiftRidePlan(
                    world, player, liftLine, player.Position.XY, player.Position.XY, callSsId: -1, sec,
                    bsp.Subsectors, bsp.Segments, bsp.PartnerSegmentSubsectors, world.Lines, lockDefs, requiredHeight,
                    requirePhase1Boardable: false, requireUnvisitedUpper: false,
                    out LiftPlan plan, out int upperSs, out LiftPlan launchTopPlan, out int launchTopSs))
            {
                LiftPlan chosen = (launchTopSs >= 0 && (upperSs < 0 || staysAtTop)) ? launchTopPlan : plan;
                if (player.Sector.Id != sec.Id &&
                    player.Position.XY.DistanceSquared(chosen.BoardWaitPos) > 48.0 * 48.0)
                {
                    BuildLiftApproachPath(world, player, chosen.BoardWaitPos, allowDropIntoLift: false);
                    if (m_liftApproachWaypoints.Count == 0)
                        return false;
                }
                StartLiftRideFromPlan(world, player, in chosen);
                return m_liftState != LiftRideState.None;
            }
            if (isLoweringLift && TryBuildDownwardLiftRidePlan(
                    world, player, liftLine, player.Position.XY, player.Position.XY, callSsId: -1, sec,
                    bsp.Subsectors, bsp.Segments, bsp.PartnerSegmentSubsectors, world.Lines, lockDefs, requiredHeight,
                    requireBfsBoardable: false,
                    out LiftPlan downPlan, out _))
            {
                if (player.Sector.Id != sec.Id &&
                    player.Position.XY.DistanceSquared(downPlan.BoardWaitPos) > 48.0 * 48.0)
                {
                    BuildLiftApproachPath(world, player, downPlan.BoardWaitPos, allowDropIntoLift: false);
                    if (m_liftApproachWaypoints.Count == 0)
                        return false;
                }
                StartLiftRideFromPlan(world, player, in downPlan);
                return m_liftState != LiftRideState.None;
            }
            return false;
        }

        if (liftLine.SectorTag != 0)
        {
            var tagged = world.FindBySectorTag(liftLine.SectorTag);
            for (int i = 0; i < tagged.Count; i++)
            {
                if (TryEngageForSector(tagged[i]))
                    return true;
            }
        }
        else if (liftLine.Back != null)
        {
            if (TryEngageForSector(liftLine.Back.Sector))
                return true;
        }

        return false;
    }

    private void TryEngageOpportunisticActiveLiftRide(WorldBase world, Player player)
    {
        var sec = player.Sector;
        var fm = sec.ActiveFloorMove;
        if (fm == null || fm.MoveDirection != MoveDirection.Up || fm.DestZ <= player.Position.Z + MaxStepUpHeight)
            return;

        double topZ = fm.DestZ;

        // Never hijack while an explicit Gemini Assist goto is routing the bot to a different elevation
        if (m_assistNavGoalActive && world.Gametick < m_assistNavGoalUntilTick)
        {
            var assistSec = world.ToSubsector(m_assistNavGoalPos.X, m_assistNavGoalPos.Y).Sector;
            if (assistSec.Floor.Z < topZ - MaxStepUpHeight)
                return;
        }

        // If the bot already has an active walkable path heading off this lift at the current elevation
        // onto safe non-damaging ground (e.g. exiting a lowered drop-lift into a lower corridor), never hijack it back up!
        if (m_pathIndex < m_path.Count)
        {
            var curWp = m_path[m_pathIndex];
            var curWpSec = world.ToSubsector(curWp.Position.X, curWp.Position.Y).Sector;
            if (curWp.Kind == WaypointKind.Walk &&
                Math.Abs(curWp.TargetFloorZ - player.Position.Z) <= MaxStepUpHeight &&
                curWpSec.Id != sec.Id &&
                curWpSec.SectorDamageSpecial == null)
            {
                return;
            }
        }

        // Player is standing on an elevator platform that is waiting at bottom or actively rising to a higher floor!
        var bsp = world.BspTree;
        var subsectors = bsp.Subsectors;
        var segments = bsp.Segments;
        var partners = bsp.PartnerSegmentSubsectors;
        var allLines = world.Lines;
        var lockDefs = world.ArchiveCollection.Definitions.LockDefinitions;
        double requiredHeight = Math.Max(MinPassClearance, player.Height);

        bool hasOpenLowerExit = false;
        bool hasSafeDropExit = false;
        int bestScore = int.MinValue;
        bool bestUpperUnexplored = false;
        Vec2D bestExit = Vec2D.Zero;
        Line? bestTopDoor = null;
        Vec2D platCenter = player.Position.XY;

        int curSsId = world.ToSubsector(player.Position.X, player.Position.Y).Id;
        if ((uint)curSsId < (uint)subsectors.Length)
        {
            var curSs = subsectors[curSsId];
            if (curSs.SegCount > 0)
            {
                double sx = 0, sy = 0;
                for (int k = curSs.SegIndex; k < curSs.SegIndex + curSs.SegCount; k++)
                {
                    sx += segments[k].Start.X;
                    sy += segments[k].Start.Y;
                }
                platCenter = new Vec2D(sx / curSs.SegCount, sy / curSs.SegCount);
            }
        }

        for (int ssId = 0; ssId < subsectors.Length; ssId++)
        {
            var ss = subsectors[ssId];
            if (ss.Sector.Id != sec.Id)
                continue;
            int segEnd = ss.SegIndex + ss.SegCount;
            for (int s = ss.SegIndex; s < segEnd; s++)
            {
                int partnerId = partners[s];
                if ((uint)partnerId >= (uint)subsectors.Length)
                    continue;
                var pSec = subsectors[partnerId].Sector;
                if (pSec.Id == sec.Id)
                    continue;

                ref var seg = ref segments[s];
                Line? portalLine = (seg.LineId >= 0 && (uint)seg.LineId < (uint)allLines.Count) ? allLines[seg.LineId] : null;
                if (portalLine != null && (portalLine.Back == null ||
                    portalLine.Flags.Blocking.Players || portalLine.Flags.Blocking.Everything ||
                    portalLine.Flags.Blocking.PlayersMbf21 || portalLine.Flags.Blocking.LegacyImpassible))
                    continue;

                // Track whether an open safe lower/drop exit currently exists from this lift
                // (never treat a damaging lava/slime death pit flanking a rising bridge like MAP09 s108 as a safe exit!)
                if (pSec.SectorDamageSpecial == null &&
                    pSec.Floor.Z <= sec.Floor.Z + MaxStepUpHeight &&
                    Math.Min(sec.Ceiling.Z, pSec.Ceiling.Z) - Math.Max(sec.Floor.Z, pSec.Floor.Z) >= requiredHeight)
                {
                    Vec2D lowerMid = new((seg.Start.X + seg.End.X) * 0.5, (seg.Start.Y + seg.End.Y) * 0.5);
                    Vec2D lowerOut = ComputeOutwardSegNormal(world, in seg, sec.Id, lowerMid);
                    if ((lowerOut.X != 0 || lowerOut.Y != 0) &&
                        TryFindClearLiftEdgePoint(world, player, in seg, lowerOut, sec.Id, pSec.Floor.Z, outDist: 36.0, lockDefs, out _, out _))
                    {
                        hasSafeDropExit = true;
                        if (Math.Abs(pSec.Floor.Z - sec.Floor.Z) <= MaxStepUpHeight)
                            hasOpenLowerExit = true;
                    }
                }

                if (pSec.Floor.Z < topZ - MaxStepUpHeight || pSec.Floor.Z > topZ + MaxStepUpHeight)
                    continue;

                bool isDoor = portalLine != null && IsWalkThroughDoorLineFromSide(player, portalLine, sec.Id, lockDefs);
                bool openClear = Math.Min(sec.Ceiling.Z, pSec.Ceiling.Z) - Math.Max(topZ, pSec.Floor.Z) >= requiredHeight;
                if (!openClear && !isDoor)
                    continue;

                Vec2D segMid = new((seg.Start.X + seg.End.X) * 0.5, (seg.Start.Y + seg.End.Y) * 0.5);
                Vec2D dirOut = ComputeOutwardSegNormal(world, in seg, sec.Id, segMid);
                if (dirOut.X == 0 && dirOut.Y == 0)
                    continue;

                Vec2D exitPt;
                if (isDoor)
                    exitPt = new Vec2D(segMid.X + dirOut.X * 34.0, segMid.Y + dirOut.Y * 34.0);
                else if (!TryFindClearLiftEdgePoint(world, player, in seg, dirOut, sec.Id, Math.Max(topZ, pSec.Floor.Z), outDist: 34.0, lockDefs, out exitPt, out _))
                    continue;

                bool unexplored = (uint)partnerId < (uint)m_exploredStamp.Length && m_exploredStamp[partnerId] != m_currentExploreEpoch;
                int score = (unexplored ? 500 : 0) + (openClear ? 100 : 50);
                if (score > bestScore)
                {
                    bestScore = score;
                    bestUpperUnexplored = unexplored;
                    bestExit = exitPt;
                    bestTopDoor = isDoor ? portalLine : null;
                }
            }
        }

        // Critical guard against lowering-floor / lift-closet infinite loops (e.g. MAP05 s119/s120/s121/s98):
        // If we stepped onto a sinking lift from ABOVE (or just finished riding this lift) while an open lower
        // corridor/closet exists at the bottom, do NOT freeze and ride it straight back up!
        bool enteredFromBelow = m_sectorEntryFromZ < topZ - MaxStepUpHeight;
        bool recentlyRodeThisLift = m_recentLiftSectorId == sec.Id && world.Gametick < m_recentLiftUntilTick;
        bool tallChasmStayTop = topZ - sec.Floor.Z >= 192.0 &&
                                fm.MoveData.MoveRepetition == MoveRepetition.DelayReturn &&
                                fm.MoveData.StartDirection == MoveDirection.Down &&
                                sec.Ceiling.Z - topZ >= requiredHeight &&
                                HasUsefulIslandDestination(world, player, sec, topZ, sec.Floor.Z, requiredHeight);
        if ((hasSafeDropExit && !enteredFromBelow) ||
            (hasOpenLowerExit && recentlyRodeThisLift && !bestUpperUnexplored && !tallChasmStayTop))
            return;

        bool stayOnLaunchPad = tallChasmStayTop ||
                               (sec.Ceiling.Z - topZ >= requiredHeight &&
                                HasUsefulIslandDestination(world, player, sec, topZ, sec.Floor.Z, requiredHeight) &&
                                (bestScore == int.MinValue || !bestUpperUnexplored));

        if (bestScore > int.MinValue && !stayOnLaunchPad)
        {
            m_liftCallLine = null;
            m_liftCallPos = player.Position.XY;
            m_liftCallAltPos = player.Position.XY;
            m_liftCrossFlip = false;
            m_liftIsIslandTop = false;
            m_liftIsDownward = false;
            m_liftSectorId = sec.Id;
            m_liftBoardWaitPos = player.Position.XY;
            m_liftPlatformPos = platCenter;
            m_liftExitPos = bestExit;
            m_liftTopDoorLine = bestTopDoor;
            m_liftTargetTopZ = topZ;
            m_liftStateTicks = 0;
            m_liftRetries = 0;
            m_liftState = LiftRideState.RidingUp;
        }
        else if (stayOnLaunchPad && (!hasOpenLowerExit || !recentlyRodeThisLift || bestScore > int.MinValue))
        {
            // Freestanding lift box (e.g. MAP04 s38) or chasm launch-pad elevator (e.g. MAP06 s122):
            // stay centered on top until topZ, then replan directly into the jump/launch!
            m_liftCallLine = null;
            m_liftCallPos = player.Position.XY;
            m_liftCallAltPos = player.Position.XY;
            m_liftCrossFlip = false;
            m_liftIsIslandTop = true;
            m_liftIsDownward = false;
            m_liftSectorId = sec.Id;
            m_liftBoardWaitPos = player.Position.XY;
            m_liftPlatformPos = platCenter;
            m_liftExitPos = platCenter;
            m_liftTopDoorLine = null;
            m_liftTargetTopZ = topZ;
            m_liftStateTicks = 0;
            m_liftRetries = 0;
            m_liftState = LiftRideState.RidingUp;
        }
    }

    private static bool HasOpenAirExitAtTop(Sector liftSec, double liftTopZ, double requiredHeight)
    {
        var lines = liftSec.Lines;
        for (int i = 0; i < lines.Length; i++)
        {
            var l = lines[i];
            if (l.Back == null)
                continue;
            if (l.Flags.Blocking.Players || l.Flags.Blocking.Everything ||
                l.Flags.Blocking.PlayersMbf21 || l.Flags.Blocking.LegacyImpassible)
                continue;
            var adj = l.Front.Sector.Id == liftSec.Id ? l.Back.Sector : l.Front.Sector;
            if (adj.Id == liftSec.Id)
                continue;
            if (Math.Min(liftSec.Ceiling.Z, adj.Ceiling.Z) - liftTopZ >= requiredHeight)
                return true;
        }
        return false;
    }

    private static bool HasUsefulIslandDestination(
        WorldBase world,
        Player player,
        Sector liftSec,
        double liftTopZ,
        double lowerFloorZ,
        double requiredHeight)
    {
        // Reject sealed ceiling pockets (like MAP06 Megasphere pillar s98 where bordering ceiling == liftTopZ!)
        if (!HasOpenAirExitAtTop(liftSec, liftTopZ, requiredHeight))
            return false;

        // 1. Always useful if an unowned Key sits directly on this lift pillar
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || !e.Flags.Special() || !e.Definition.IsType(Inventory.KeyClassName))
                continue;
            if (player.Inventory.HasItem(e.Definition))
                continue;
            if (e.Sector.Id == liftSec.Id)
                return true;
        }

        // 2. Useful if another open-air elevated platform/crate exists within gap-jump reach
        //    (<= 192u for flat crate chains like MAP04 s38 -> s42 -> s44, or <= 360u when overlooking a deep >= 96u chasm
        //    like MAP06 s122 -> s123 -> s120), while rejecting isolated dead-end powerup pillars!
        double searchRange = (liftTopZ - lowerFloorZ >= 192.0) ? 360.0 : 192.0;
        var liftBox = liftSec.GetBoundingBox();
        double minX = liftBox.Min.X - searchRange;
        double maxX = liftBox.Max.X + searchRange;
        double minY = liftBox.Min.Y - searchRange;
        double maxY = liftBox.Max.Y + searchRange;

        var subsectors = world.BspTree.Subsectors;
        for (int i = 0; i < subsectors.Length; i++)
        {
            var otherSec = subsectors[i].Sector;
            if (otherSec.Id == liftSec.Id)
                continue;
            if (otherSec.Floor.Z <= lowerFloorZ + MaxStepUpHeight || otherSec.Floor.Z > liftTopZ + 48.0)
                continue;
            if (otherSec.Ceiling.Z - otherSec.Floor.Z < requiredHeight)
                continue;
            if (Math.Min(liftSec.Ceiling.Z, otherSec.Ceiling.Z) - Math.Max(liftTopZ, otherSec.Floor.Z) < requiredHeight)
                continue;

            var ob = subsectors[i].BoundingBox;
            if (ob.Max.X < minX || ob.Min.X > maxX || ob.Max.Y < minY || ob.Min.Y > maxY)
                continue;

            if (HasOpenAirExitAtTop(otherSec, otherSec.Floor.Z, requiredHeight))
                return true;
        }

        return false;
    }

    private bool TryFindClearLiftEdgePoint(
        WorldBase world,
        Player player,
        in SubsectorSegment seg,
        Vec2D dirOut,
        int liftSecId,
        double refFloorZ,
        double outDist,
        Resources.Definitions.Locks.LockDefinitions lockDefs,
        out Vec2D clearExitPt,
        out Vec2D clearSegPt)
    {
        clearExitPt = Vec2D.Zero;
        clearSegPt = Vec2D.Zero;
        double gateRadius = player.Radius + 0.25;
        double standRadius = player.Radius - 1.0;

        // Sample the full portal linedef first (so ZDBSP splitting a 64u elevator exit into two 32u sub-segments
        // doesn't put segMid only 16u from the side wall and falsely reject an open doorway!), then fall back to seg.
        bool hasFullLine = seg.LineId >= 0 && (uint)seg.LineId < (uint)world.Lines.Count;
        int passCount = hasFullLine ? 2 : 1;
        for (int pass = 0; pass < passCount; pass++)
        {
            Vec2D startPt;
            Vec2D endPt;
            if (hasFullLine && pass == 0)
            {
                var lineSeg = world.Lines[seg.LineId].Segment;
                startPt = lineSeg.Start;
                endPt = lineSeg.End;
            }
            else
            {
                startPt = seg.Start;
                endPt = seg.End;
            }

            double dx = endPt.X - startPt.X;
            double dy = endPt.Y - startPt.Y;
            double segLen = Math.Sqrt(dx * dx + dy * dy);

            for (int sample = 0; sample < 3; sample++)
            {
                if (sample > 0 && segLen < 48.0)
                    break;

                double t = sample switch { 0 => 0.5, 1 => 0.25, _ => 0.75 };
                Vec2D basePt = new(startPt.X + dx * t, startPt.Y + dy * t);

                // Verify a player-width body (> 2*Radius) clears external walls/pillars outside liftSecId at refFloorZ
                // (ignores liftSecId's own boundary lines since liftSecId itself moves to refFloorZ, while rejecting
                // external exact-32u pillar cages like MAP06 s122's West/South edges!).
                Vec2D gatePt = new(basePt.X + dirOut.X * 16.0, basePt.Y + dirOut.Y * 16.0);
                if (IsPointBlockedIgnoringSector(world, player, basePt, liftSecId, refFloorZ, gateRadius, lockDefs) ||
                    IsPointBlockedIgnoringSector(world, player, gatePt, liftSecId, refFloorZ, gateRadius, lockDefs))
                    continue;

                Vec2D inPt = new(basePt.X - dirOut.X * 14.0, basePt.Y - dirOut.Y * 14.0);
                if (IsStepBlockedIgnoringSector(world, player, inPt, gatePt, liftSecId, refFloorZ, gateRadius, lockDefs))
                    continue;

                // Choose the farthest unobstructed standing/exit point past the threshold (handles shallow perpendicular halls!)
                for (int dTry = 0; dTry < 3; dTry++)
                {
                    double d = dTry switch { 0 => outDist, 1 => 26.0, _ => 18.0 };
                    Vec2D cand = new(basePt.X + dirOut.X * d, basePt.Y + dirOut.Y * d);
                    if (!IsPointBlockedIgnoringSector(world, player, cand, liftSecId, refFloorZ, standRadius, lockDefs) &&
                        !IsStepBlockedIgnoringSector(world, player, gatePt, cand, liftSecId, refFloorZ, standRadius, lockDefs))
                    {
                        clearSegPt = basePt;
                        clearExitPt = cand;
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private bool IsPointBlockedIgnoringSector(
        WorldBase world,
        Player player,
        Vec2D pt,
        int ignoreSecId,
        double refFloorZ,
        double radius,
        Resources.Definitions.Locks.LockDefinitions lockDefs)
    {
        double radSq = radius * radius;
        double requiredHeight = Math.Max(MinPassClearance, player.Height);
        var bm = world.Blockmap;
        var it = bm.CreateBoxIteration(pt.X, pt.Y, radius);

        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            int rowOff = by * it.Width;
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                ref var block = ref bm.Lines[rowOff + bx];
                int endIdx = block.BlockLineIndex + block.BlockLineCount;
                for (int i = block.BlockLineIndex; i < endIdx; i++)
                {
                    ref var line = ref bm.BlockLines[i];
                    if (line.FrontSector.Id == ignoreSecId || line.BackSector?.Id == ignoreSecId)
                        continue;
                    if (!IsBlockLineSolidForNav(in line, player, refFloorZ, requiredHeight, world, lockDefs))
                        continue;
                    if (DistSqPointToSegment(pt, line.Segment) < radSq)
                        return true;
                }
            }
        }
        return false;
    }

    private bool IsStepBlockedIgnoringSector(
        WorldBase world,
        Player player,
        Vec2D p0,
        Vec2D p1,
        int ignoreSecId,
        double refFloorZ,
        double radius,
        Resources.Definitions.Locks.LockDefinitions lockDefs)
    {
        double minX = Math.Min(p0.X, p1.X) - radius;
        double minY = Math.Min(p0.Y, p1.Y) - radius;
        double maxX = Math.Max(p0.X, p1.X) + radius;
        double maxY = Math.Max(p0.Y, p1.Y) + radius;
        double radSq = radius * radius;
        double requiredHeight = Math.Max(MinPassClearance, player.Height);
        var bm = world.Blockmap;
        var it = bm.CreateBoxIteration(minX, minY, maxX, maxY);
        var stepSeg = new Seg2D(p0, p1);

        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            int rowOff = by * it.Width;
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                ref var block = ref bm.Lines[rowOff + bx];
                int endIdx = block.BlockLineIndex + block.BlockLineCount;
                for (int i = block.BlockLineIndex; i < endIdx; i++)
                {
                    ref var line = ref bm.BlockLines[i];
                    if (line.FrontSector.Id == ignoreSecId || line.BackSector?.Id == ignoreSecId)
                        continue;
                    if (!IsBlockLineSolidForNav(in line, player, refFloorZ, requiredHeight, world, lockDefs))
                        continue;
                    if (DistSqPointToSegment(p1, line.Segment) < radSq)
                        return true;
                    if (stepSeg.IntersectionAsLine(line.Segment, out double tA, out double tB) &&
                        tA >= 0.0 && tA <= 1.0 && tB >= 0.0 && tB <= 1.0)
                        return true;
                }
            }
        }
        return false;
    }

    private void DeferLiftLineGroup(WorldBase world, Line liftLine, int untilTick, bool sameElevationOnly)
    {
        m_skipLineUntilTick[liftLine.Id] = untilTick;
        if (liftLine.SectorTag != 0)
        {
            double refZ = liftLine.Front.Sector.Floor.Z;
            var allLines = world.Lines;
            for (int i = 0; i < allLines.Count; i++)
            {
                var other = allLines[i];
                if (other.HasSpecial && other.SectorTag == liftLine.SectorTag &&
                    IsLiftLineSpecial(other.Special.LineSpecialType) &&
                    (!sameElevationOnly || Math.Abs(other.Front.Sector.Floor.Z - refZ) <= MaxStepUpHeight))
                {
                    m_skipLineUntilTick[other.Id] = untilTick;
                }
            }
        }
    }

    private void ClearLiftRideState(WorldBase world, bool completed)
    {
        if (completed && m_liftSectorId >= 0)
        {
            m_recentLiftSectorId = m_liftSectorId;
            m_recentLiftUntilTick = world.Gametick + 35 * 6;
        }
        if (m_liftCallLine != null)
        {
            // A completed IsIslandTop ride leaves the player on the upper launch pad (different elevation from
            // the lower call switch): no need to lock out the lower call switch if the bot ever falls back down!
            if (!(completed && m_liftIsIslandTop))
            {
                int cdSec = m_liftIsIslandTop ? 5 : (completed ? 8 : 12);
                DeferLiftLineGroup(world, m_liftCallLine, world.Gametick + 35 * cdSec, sameElevationOnly: completed);
            }
        }
        m_liftState = LiftRideState.None;
        m_liftCallLine = null;
        m_liftCrossFlip = false;
        m_liftIsIslandTop = false;
        m_liftIsDownward = false;
        m_liftSectorId = -1;
        m_liftTopDoorLine = null;
        m_liftStateTicks = 0;
        m_liftRetries = 0;
        m_liftApproachWaypoints.Clear();
        m_liftApproachIndex = 0;
        m_liftApproachTick = -100;
        m_replanCooldown = 0;
    }

    private Vec2D SteerLiftApproach(WorldBase world, Player player, Vec2D targetPos, bool allowDropIntoLift = false)
    {
        bool avoidDrop = !allowDropIntoLift;
        Vec2D start = player.Position.XY;
        double dist = start.Distance(targetPos);
        if (dist <= 96.0)
        {
            m_liftApproachWaypoints.Clear();
            return ResolveLocalObstacleDetour(world, player, targetPos, null, avoidDropOff: avoidDrop);
        }

        if (dist <= 200.0 &&
            IsSegmentClearOfBarriers(world, player, start, targetPos, player.Position.Z, DirectClearRadius, null, avoidDropOff: avoidDrop))
        {
            m_liftApproachWaypoints.Clear();
            return targetPos;
        }

        while (m_liftApproachIndex < m_liftApproachWaypoints.Count &&
               start.DistanceSquared(m_liftApproachWaypoints[m_liftApproachIndex]) < 36.0 * 36.0)
        {
            m_liftApproachIndex++;
        }

        bool needsBuild = m_liftApproachIndex >= m_liftApproachWaypoints.Count ||
                          world.Gametick - m_liftApproachTick >= 12 ||
                          m_liftApproachTarget.DistanceSquared(targetPos) > 40.0 * 40.0;
        if (needsBuild)
        {
            BuildLiftApproachPath(world, player, targetPos, allowDropIntoLift);
            m_liftApproachTick = world.Gametick;
            m_liftApproachTarget = targetPos;
        }

        Vec2D nextPt = m_liftApproachIndex < m_liftApproachWaypoints.Count
            ? m_liftApproachWaypoints[m_liftApproachIndex]
            : targetPos;
        return ResolveLocalObstacleDetour(world, player, nextPt, null, avoidDropOff: avoidDrop);
    }

    private void BuildLiftApproachPath(WorldBase world, Player player, Vec2D targetPos, bool allowDropIntoLift = false)
    {
        m_liftApproachWaypoints.Clear();
        m_liftApproachIndex = 0;

        var bsp = world.BspTree;
        var subsectors = bsp.Subsectors;
        int ssCount = subsectors.Length;
        if (ssCount == 0)
            return;

        if (m_liftBfsParent.Length < ssCount)
        {
            m_liftBfsParent = new int[ssCount];
            m_liftBfsStamp = new int[ssCount];
        }

        m_liftBfsCurStamp++;
        if (m_liftBfsCurStamp == int.MaxValue)
        {
            Array.Clear(m_liftBfsStamp);
            m_liftBfsCurStamp = 1;
        }

        int startId = world.ToSubsector(player.Position.X, player.Position.Y).Id;
        int goalId = world.ToSubsector(targetPos.X, targetPos.Y).Id;
        if ((uint)startId >= (uint)ssCount || (uint)goalId >= (uint)ssCount)
            return;
        if (startId == goalId)
        {
            m_liftApproachWaypoints.Add(targetPos);
            return;
        }

        var segments = bsp.Segments;
        var partners = bsp.PartnerSegmentSubsectors;
        var allLines = world.Lines;
        var lockDefs = world.ArchiveCollection.Definitions.LockDefinitions;
        double requiredHeight = Math.Max(MinPassClearance, player.Height);

        m_liftBfsQueue.Clear();
        m_liftBfsStamp[startId] = m_liftBfsCurStamp;
        m_liftBfsParent[startId] = -1;
        m_liftBfsQueue.Enqueue(startId);

        double goalFloorZ = subsectors[goalId].Sector.Floor.Z;
        bool found = false;
        while (m_liftBfsQueue.Count > 0)
        {
            int curId = m_liftBfsQueue.Dequeue();
            if (curId == goalId)
            {
                found = true;
                break;
            }

            var curSs = subsectors[curId];
            var curSec = curSs.Sector;
            int segEnd = curSs.SegIndex + curSs.SegCount;

            for (int s = curSs.SegIndex; s < segEnd; s++)
            {
                int partnerId = partners[s];
                if ((uint)partnerId >= (uint)ssCount || m_liftBfsStamp[partnerId] == m_liftBfsCurStamp)
                    continue;

                var partnerSec = subsectors[partnerId].Sector;
                bool allowLiftDrop = allowDropIntoLift &&
                                     (partnerSec.Id == m_liftSectorId || partnerSec.Floor.Z >= goalFloorZ - MaxStepUpHeight);
                if (partnerSec.Floor.Z - curSec.Floor.Z > MaxStepUpHeight ||
                    (!allowLiftDrop && curSec.Floor.Z - partnerSec.Floor.Z > MaxStepUpHeight))
                    continue;

                ref var seg = ref segments[s];
                if (seg.LineId >= 0 && (uint)seg.LineId < (uint)allLines.Count)
                {
                    var line = allLines[seg.LineId];
                    if (line.Back == null)
                        continue;
                    if (line.Flags.Blocking.Players || line.Flags.Blocking.Everything ||
                        line.Flags.Blocking.PlayersMbf21 || line.Flags.Blocking.LegacyImpassible)
                        continue;
                }

                double openCeil = Math.Min(curSec.Ceiling.Z, partnerSec.Ceiling.Z);
                double openFloor = Math.Max(curSec.Floor.Z, partnerSec.Floor.Z);
                if (openCeil - openFloor < requiredHeight &&
                    curSec.ActiveCeilingMove == null && partnerSec.ActiveCeilingMove == null)
                    continue;

                if (!HasSegmentPlayerClearance(world, player, in seg, Math.Max(curSec.Floor.Z, partnerSec.Floor.Z), lockDefs, out _))
                    continue;

                m_liftBfsStamp[partnerId] = m_liftBfsCurStamp;
                m_liftBfsParent[partnerId] = curId;
                m_liftBfsQueue.Enqueue(partnerId);
            }
        }

        if (!found)
            return;

        int walk = goalId;
        while (walk != -1 && walk != startId)
        {
            var box = subsectors[walk].BoundingBox;
            m_liftApproachWaypoints.Add(new Vec2D((box.Min.X + box.Max.X) * 0.5, (box.Min.Y + box.Max.Y) * 0.5));
            walk = m_liftBfsParent[walk];
        }
        m_liftApproachWaypoints.Reverse();
        m_liftApproachWaypoints.Add(targetPos);
    }

    private Vec2D UpdateLiftRideMovementOnly(WorldBase world, Player player, out bool waitingForLift)
    {
        waitingForLift = false;
        if ((uint)m_liftSectorId >= (uint)world.Sectors.Count)
        {
            ClearLiftRideState(world, completed: false);
            return Vec2D.Zero;
        }

        var liftSec = world.Sectors[m_liftSectorId];
        m_liftStateTicks++;

        switch (m_liftState)
        {
            case LiftRideState.WaitingForDrop:
            {
                double boardFloorZ = world.ToSubsector(m_liftBoardWaitPos.X, m_liftBoardWaitPos.Y).Sector.Floor.Z;
                if (liftSec.Floor.Z <= Math.Min(player.Position.Z, boardFloorZ) + MaxStepUpHeight)
                {
                    m_liftState = LiftRideState.Boarding;
                    m_liftStateTicks = 0;
                    break;
                }
                if (player.Position.XY.Distance(m_liftBoardWaitPos) > 26.0)
                {
                    bool dropToBoard = boardFloorZ < player.Position.Z - MaxStepUpHeight;
                    Vec2D steer = SteerLiftApproach(world, player, m_liftBoardWaitPos, allowDropIntoLift: dropToBoard);
                    Vec2D toWait = steer - player.Position.XY;
                    double d = toWait.Length();
                    return d > 1.0 ? new Vec2D(toWait.X / d, toWait.Y / d) : Vec2D.Zero;
                }
                waitingForLift = true;
                return Vec2D.Zero;
            }

            case LiftRideState.Boarding:
                if (player.Sector.Id == m_liftSectorId)
                {
                    if (m_liftIsDownward)
                    {
                        if (liftSec.Floor.Z <= m_liftTargetTopZ + 12.0)
                        {
                            m_liftState = LiftRideState.ExitingTop;
                            m_liftStateTicks = 0;
                            break;
                        }
                        if (liftSec.ActiveFloorMove is { MoveDirection: MoveDirection.Down })
                        {
                            m_liftState = LiftRideState.RidingUp;
                            m_liftStateTicks = 0;
                            return Vec2D.Zero;
                        }
                    }
                    else
                    {
                        m_liftState = LiftRideState.RidingUp;
                        m_liftStateTicks = 0;
                        return Vec2D.Zero;
                    }
                }
                {
                    double boardFloorZ = world.ToSubsector(m_liftBoardWaitPos.X, m_liftBoardWaitPos.Y).Sector.Floor.Z;
                    bool dropToBoard = boardFloorZ < player.Position.Z - MaxStepUpHeight;
                    Vec2D boardTarget = (!m_liftIsDownward && dropToBoard) ? m_liftBoardWaitPos : m_liftPlatformPos;
                    Vec2D steer = SteerLiftApproach(world, player, boardTarget, allowDropIntoLift: m_liftIsDownward || dropToBoard);
                    Vec2D toPlat = steer - player.Position.XY;
                    double d = toPlat.Length();
                    return d > 1.0 ? new Vec2D(toPlat.X / d, toPlat.Y / d) : Vec2D.Zero;
                }

            case LiftRideState.RidingUp:
                waitingForLift = true;
                if (m_liftIsDownward)
                {
                    if (liftSec.Floor.Z <= m_liftTargetTopZ + 12.0)
                    {
                        m_liftState = LiftRideState.ExitingTop;
                        m_liftStateTicks = 0;
                        break;
                    }
                }
                else if (liftSec.Floor.Z >= m_liftTargetTopZ - 12.0 &&
                         (liftSec.ActiveFloorMove == null || liftSec.Floor.Z >= m_liftTargetTopZ - 6.0))
                {
                    if (m_liftIsIslandTop)
                    {
                        ClearLiftRideState(world, completed: true);
                        return Vec2D.Zero;
                    }
                    m_liftState = LiftRideState.ExitingTop;
                    m_liftStateTicks = 0;
                    break;
                }
                {
                    Vec2D toCenter = m_liftPlatformPos - player.Position.XY;
                    Vec2D pd = new(toCenter.X - player.Velocity.X * 4.5, toCenter.Y - player.Velocity.Y * 4.5);
                    double pdLen = pd.Length();
                    double vLenSq = player.Velocity.X * player.Velocity.X + player.Velocity.Y * player.Velocity.Y;
                    if (pdLen > 8.0 && (toCenter.LengthSquared() > 14.0 * 14.0 || vLenSq > 4.0))
                        return new Vec2D(pd.X / pdLen, pd.Y / pdLen);
                    return Vec2D.Zero;
                }

            case LiftRideState.ExitingTop:
            {
                bool atTargetZ = m_liftIsDownward
                    ? player.Position.Z <= m_liftTargetTopZ + MaxStepUpHeight
                    : player.Position.Z >= m_liftTargetTopZ - MaxStepUpHeight;
                if (player.Sector.Id != m_liftSectorId && atTargetZ &&
                    (player.Position.XY.DistanceSquared(m_liftExitPos) <= 22.0 * 22.0 || m_liftStateTicks >= 20))
                {
                    ClearLiftRideState(world, completed: true);
                    return Vec2D.Zero;
                }
                Vec2D toExit = m_liftExitPos - player.Position.XY;
                double d = toExit.Length();
                return d > 1.0 ? new Vec2D(toExit.X / d, toExit.Y / d) : Vec2D.Zero;
            }
        }

        return Vec2D.Zero;
    }

    private void ExecuteLiftRideStateMachine(
        WorldBase world,
        Player player,
        TickCommand cmd,
        out Vec2D moveGoalDir,
        out bool waitingForLift)
    {
        moveGoalDir = Vec2D.Zero;
        waitingForLift = false;

        if ((uint)m_liftSectorId >= (uint)world.Sectors.Count)
        {
            ClearLiftRideState(world, completed: false);
            return;
        }

        var liftSec = world.Sectors[m_liftSectorId];
        m_liftStateTicks++;
        double targetAngle = player.AngleRadians;

        switch (m_liftState)
        {
            case LiftRideState.CallingSwitch:
            {
                if (m_liftIsDownward)
                {
                    if (player.Sector.Id == m_liftSectorId)
                    {
                        if (liftSec.Floor.Z <= m_liftTargetTopZ + 12.0)
                        {
                            m_liftState = LiftRideState.ExitingTop;
                            m_liftStateTicks = 0;
                            break;
                        }
                        if (liftSec.ActiveFloorMove is { MoveDirection: MoveDirection.Down })
                        {
                            m_liftState = LiftRideState.RidingUp;
                            m_liftStateTicks = 0;
                            break;
                        }
                    }
                    else if (liftSec.Floor.Z <= Math.Min(player.Position.Z, m_liftTargetTopZ) + MaxStepUpHeight)
                    {
                        m_liftState = LiftRideState.Boarding;
                        m_liftStateTicks = 0;
                        break;
                    }
                    else if (liftSec.ActiveFloorMove is { MoveDirection: MoveDirection.Down })
                    {
                        m_liftState = liftSec.Floor.Z <= player.Position.Z + MaxStepUpHeight
                            ? LiftRideState.Boarding
                            : LiftRideState.WaitingForDrop;
                        m_liftStateTicks = 0;
                        break;
                    }
                }
                else
                {
                    double boardFloorZ = world.ToSubsector(m_liftBoardWaitPos.X, m_liftBoardWaitPos.Y).Sector.Floor.Z;
                    if (player.Sector.Id == m_liftSectorId)
                    {
                        m_liftState = LiftRideState.RidingUp;
                        m_liftStateTicks = 0;
                        break;
                    }
                    if (liftSec.Floor.Z <= Math.Min(player.Position.Z, boardFloorZ) + MaxStepUpHeight)
                    {
                        m_liftState = LiftRideState.Boarding;
                        m_liftStateTicks = 0;
                        break;
                    }
                    if (liftSec.ActiveFloorMove is { MoveDirection: MoveDirection.Down })
                    {
                        m_liftState = LiftRideState.WaitingForDrop;
                        m_liftStateTicks = 0;
                        break;
                    }
                }
                if (m_liftCallLine == null || m_liftStateTicks > 180)
                {
                    ClearLiftRideState(world, completed: false);
                    return;
                }

                bool isUse = (m_liftCallLine.Flags.Activations & LineActivations.UseLine) != 0;
                Vec2D aimPt = ClosestPointOnSegmentInset(player.Position.XY, m_liftCallLine.Segment);
                double lineDist = player.Position.XY.Distance(aimPt);
                bool canUseLiftSide = (m_liftCallLine.Flags.Activations & LineActivations.UseLineBack) != 0 ||
                                      m_liftCallLine.Segment.OnRight(player.Position.XY);
                if (isUse && canUseLiftSide && lineDist <= UseTriggerDistance &&
                    !IsUseRayBlockedByOtherWall(world, player.Position.XY, aimPt, m_liftCallLine))
                {
                    targetAngle = Math.Atan2(aimPt.Y - player.Position.Y, aimPt.X - player.Position.X);
                    double faceDiff = NormalizeAngle(targetAngle - player.AngleRadians);
                    double useRange = player.Properties.Player.UseRange > 0 ? player.Properties.Player.UseRange : 64.0;
                    double nextYaw = player.AngleRadians + Math.Clamp(faceDiff, -MaxYawStep, MaxYawStep);
                    var useRay = new Seg2D(player.Position.XY,
                        player.Position.XY + Vec2D.UnitCircle(nextYaw) * useRange);
                    bool useRayHitsLift = useRay.IntersectionAsLine(m_liftCallLine.Segment, out double uT, out double lT) &&
                                          uT >= 0.0 && uT <= 1.0 && lT >= 0.0 && lT <= 1.0;
                    bool groundedForLiftUse = player.OnGround || player.Position.Z <= player.Sector.Floor.Z + 0.5;
                    if (groundedForLiftUse && useRayHitsLift && Math.Abs(faceDiff) < 0.55 && world.Gametick - m_lastUseTick >= 8)
                    {
                        cmd.Add(TickCommands.Use);
                        m_lastUseTick = world.Gametick;
                    }
                    if (lineDist > 34.0)
                        moveGoalDir = new Vec2D(Math.Cos(targetAngle), Math.Sin(targetAngle));
                }
                else
                {
                    Vec2D callGoal = (!isUse && m_liftCrossFlip) ? m_liftCallAltPos : m_liftCallPos;
                    if (!isUse && player.Position.XY.DistanceSquared(callGoal) <= 14.0 * 14.0)
                    {
                        // Reached one side of a CrossLine pad without triggering (e.g. entered from a non-special edge):
                        // flip across the trigger line to guarantee crossing it!
                        m_liftCrossFlip = !m_liftCrossFlip;
                        callGoal = m_liftCrossFlip ? m_liftCallAltPos : m_liftCallPos;
                    }
                    Vec2D steer = SteerLiftApproach(world, player, callGoal);
                    Vec2D to = steer - player.Position.XY;
                    double d = to.Length();
                    if (d > 1.0)
                    {
                        targetAngle = Math.Atan2(to.Y, to.X);
                        moveGoalDir = new Vec2D(to.X / d, to.Y / d);
                    }
                }
                break;
            }

            case LiftRideState.WaitingForDrop:
            {
                double boardFloorZ = world.ToSubsector(m_liftBoardWaitPos.X, m_liftBoardWaitPos.Y).Sector.Floor.Z;
                bool isPerpetual = liftSec.ActiveFloorMove?.MoveData.MoveRepetition == MoveRepetition.Perpetual;
                bool isDrawbridge = isPerpetual && boardFloorZ >= m_liftTargetTopZ - MaxStepUpHeight;
                if (player.Sector.Id == m_liftSectorId)
                {
                    m_liftState = (m_liftIsDownward && liftSec.Floor.Z <= m_liftTargetTopZ + 12.0)
                        ? LiftRideState.ExitingTop
                        : LiftRideState.RidingUp;
                    m_liftStateTicks = 0;
                    break;
                }
                bool readyToBoard = isDrawbridge
                    ? liftSec.Floor.Z >= boardFloorZ - MaxStepUpHeight
                    : liftSec.Floor.Z <= Math.Min(player.Position.Z, boardFloorZ) + MaxStepUpHeight;
                if (readyToBoard)
                {
                    m_liftState = LiftRideState.Boarding;
                    m_liftStateTicks = 0;
                    break;
                }
                if ((liftSec.ActiveFloorMove == null && m_liftStateTicks > 12) ||
                    (m_liftCallLine == null && !isPerpetual && liftSec.ActiveFloorMove is { MoveDirection: MoveDirection.Up }))
                {
                    if (m_liftCallLine != null && m_liftRetries < 2)
                    {
                        m_liftRetries++;
                        m_liftState = LiftRideState.CallingSwitch;
                        m_liftStateTicks = 0;
                        break;
                    }
                    ClearLiftRideState(world, completed: false);
                    return;
                }
                if (m_liftStateTicks > (isPerpetual ? 490 : 350))
                {
                    ClearLiftRideState(world, completed: false);
                    return;
                }

                double distToWait = player.Position.XY.Distance(m_liftBoardWaitPos);
                if (distToWait > 24.0)
                {
                    bool dropToBoard = boardFloorZ < player.Position.Z - MaxStepUpHeight;
                    Vec2D steer = SteerLiftApproach(world, player, m_liftBoardWaitPos, allowDropIntoLift: dropToBoard);
                    Vec2D to = steer - player.Position.XY;
                    double d = to.Length();
                    if (d > 1.0)
                    {
                        targetAngle = Math.Atan2(to.Y, to.X);
                        moveGoalDir = new Vec2D(to.X / d, to.Y / d);
                    }
                    if (distToWait <= 44.0)
                        waitingForLift = true;
                }
                else
                {
                    waitingForLift = true;
                    // Stand ready at the boarding lip facing the descending elevator platform
                    Vec2D toPlat = m_liftPlatformPos - player.Position.XY;
                    if (toPlat.LengthSquared() > 1.0)
                        targetAngle = Math.Atan2(toPlat.Y, toPlat.X);
                    moveGoalDir = Vec2D.Zero;
                }
                break;
            }

            case LiftRideState.Boarding:
            {
                if (m_liftIsDownward && player.Sector.Id != m_liftSectorId &&
                    player.Position.Z <= m_liftTargetTopZ + MaxStepUpHeight &&
                    player.Position.XY.DistanceSquared(m_liftExitPos) <= 28.0 * 28.0)
                {
                    ClearLiftRideState(world, completed: true);
                    return;
                }
                if (player.Sector.Id == m_liftSectorId)
                {
                    if (m_liftIsDownward)
                    {
                        if (liftSec.Floor.Z <= m_liftTargetTopZ + 12.0)
                        {
                            m_liftState = LiftRideState.ExitingTop;
                            m_liftStateTicks = 0;
                            break;
                        }
                        if (liftSec.ActiveFloorMove is { MoveDirection: MoveDirection.Down })
                        {
                            m_liftState = LiftRideState.RidingUp;
                            m_liftStateTicks = 0;
                            break;
                        }
                        if (m_liftStateTicks > 15 && m_liftCallLine != null)
                        {
                            m_liftState = LiftRideState.CallingSwitch;
                            m_liftStateTicks = 0;
                            break;
                        }
                    }
                    else
                    {
                        m_liftState = LiftRideState.RidingUp;
                        m_liftStateTicks = 0;
                        break;
                    }
                }
                if (liftSec.Floor.Z > player.Position.Z + MaxStepUpHeight)
                {
                    // Lift rose before we got onto it: only retry CallingSwitch if the switch is still reachable
                    // at our current elevation (if we already dropped into a pit below the switch ledge, release
                    // immediately so BFS routes back up to the switch ledge instead of pushing against the cliff!)
                    if (m_liftCallLine != null && m_liftRetries < 2 &&
                        m_liftCallLine.Front.Sector.Floor.Z <= player.Position.Z + MaxStepUpHeight)
                    {
                        m_liftRetries++;
                        m_liftState = LiftRideState.CallingSwitch;
                        m_liftStateTicks = 0;
                        break;
                    }
                    ClearLiftRideState(world, completed: false);
                    return;
                }
                if (m_liftStateTicks > 140)
                {
                    ClearLiftRideState(world, completed: false);
                    return;
                }

                double distToPlat = player.Position.XY.Distance(m_liftPlatformPos);
                double boardFloorZ = world.ToSubsector(m_liftBoardWaitPos.X, m_liftBoardWaitPos.Y).Sector.Floor.Z;
                bool dropToBoard = boardFloorZ < player.Position.Z - MaxStepUpHeight;
                Vec2D boardTarget = (!m_liftIsDownward && dropToBoard) ? m_liftBoardWaitPos : m_liftPlatformPos;
                Vec2D steer = (dropToBoard || distToPlat > 72.0)
                    ? SteerLiftApproach(world, player, boardTarget, allowDropIntoLift: m_liftIsDownward || dropToBoard)
                    : m_liftPlatformPos;
                Vec2D to = steer - player.Position.XY;
                double d = to.Length();
                if (d > 1.0)
                {
                    targetAngle = Math.Atan2(to.Y, to.X);
                    moveGoalDir = new Vec2D(to.X / d, to.Y / d);
                }
                break;
            }

            case LiftRideState.RidingUp:
            {
                waitingForLift = true;
                if (m_liftIsDownward)
                {
                    if (player.Sector.Id != m_liftSectorId)
                    {
                        if (player.Position.Z <= m_liftTargetTopZ + MaxStepUpHeight)
                        {
                            ClearLiftRideState(world, completed: true);
                            return;
                        }
                        m_liftState = LiftRideState.Boarding;
                        m_liftStateTicks = 0;
                        break;
                    }
                    if (liftSec.Floor.Z <= m_liftTargetTopZ + 12.0)
                    {
                        m_liftState = LiftRideState.ExitingTop;
                        m_liftStateTicks = 0;
                        break;
                    }
                    if (liftSec.ActiveFloorMove == null && liftSec.Floor.Z > m_liftTargetTopZ + 12.0)
                    {
                        if (m_liftCallLine != null && m_liftRetries < 2)
                        {
                            m_liftRetries++;
                            m_liftState = LiftRideState.CallingSwitch;
                            m_liftStateTicks = 0;
                            break;
                        }
                        ClearLiftRideState(world, completed: false);
                        return;
                    }
                }
                else
                {
                    if (player.Sector.Id != m_liftSectorId)
                    {
                        if (player.Position.Z >= m_liftTargetTopZ - MaxStepUpHeight)
                        {
                            ClearLiftRideState(world, completed: true);
                            return;
                        }
                        if (liftSec.Floor.Z <= player.Position.Z + MaxStepUpHeight)
                        {
                            m_liftState = LiftRideState.Boarding;
                            m_liftStateTicks = 0;
                            break;
                        }
                        if (m_liftCallLine != null && m_liftRetries < 2)
                        {
                            m_liftRetries++;
                            m_liftState = LiftRideState.CallingSwitch;
                            m_liftStateTicks = 0;
                            break;
                        }
                        ClearLiftRideState(world, completed: false);
                        return;
                    }

                    // Reached the top (or mid-height) landing with sufficient doorway headroom!
                    var exitSec = world.ToSubsector(m_liftExitPos.X, m_liftExitPos.Y).Sector;
                    double curExitClear = Math.Min(liftSec.Ceiling.Z, exitSec.Ceiling.Z) - Math.Max(liftSec.Floor.Z, exitSec.Floor.Z);
                    if (liftSec.Floor.Z >= m_liftTargetTopZ - 12.0 &&
                        (liftSec.ActiveFloorMove == null || liftSec.Floor.Z >= m_liftTargetTopZ - 6.0) &&
                        (m_liftIsIslandTop || m_liftTopDoorLine != null || curExitClear >= Math.Max(MinPassClearance, player.Height)))
                    {
                        if (m_liftIsIslandTop)
                        {
                            ClearLiftRideState(world, completed: true);
                            return;
                        }
                        m_liftState = LiftRideState.ExitingTop;
                        m_liftStateTicks = 0;
                        break;
                    }

                    // If the floor stopped moving permanently while still low (e.g. a non-returning lowered floor), release cleanly
                    if (liftSec.ActiveFloorMove == null && liftSec.Floor.Z < m_liftTargetTopZ - MaxStepUpHeight)
                    {
                        ClearLiftRideState(world, completed: false);
                        return;
                    }
                }

                if (m_liftStateTicks > 420)
                {
                    ClearLiftRideState(world, completed: false);
                    return;
                }

                // Stay safely centered on the elevator while waiting/moving, facing the target exit.
                // Use critically-damped PD centering (toCenter - 4.5 * vel) so incoming boarding sprint momentum
                // brakes to a dead stop on the platform instead of slingshotting back off the lift edge (MAP05 s98 / MAP06 s9)!
                bool straddlingUpperLip = m_liftIsDownward && player.Position.Z > liftSec.Floor.Z + MaxStepUpHeight;
                Vec2D toCenter = m_liftPlatformPos - player.Position.XY;
                double centerDist = toCenter.Length();
                if (straddlingUpperLip)
                {
                    if (centerDist > 4.0)
                    {
                        moveGoalDir = new Vec2D(toCenter.X / centerDist, toCenter.Y / centerDist);
                        targetAngle = Math.Atan2(toCenter.Y, toCenter.X);
                    }
                    else
                    {
                        Vec2D toEx = m_liftExitPos - player.Position.XY;
                        double exD = toEx.Length();
                        if (exD > 1.0)
                        {
                            moveGoalDir = new Vec2D(toEx.X / exD, toEx.Y / exD);
                            targetAngle = Math.Atan2(toEx.Y, toEx.X);
                        }
                    }
                }
                else
                {
                    Vec2D toExit = m_liftExitPos - player.Position.XY;
                    if (toExit.LengthSquared() > 1.0)
                        targetAngle = Math.Atan2(toExit.Y, toExit.X);

                    Vec2D pd = new(toCenter.X - player.Velocity.X * 4.5, toCenter.Y - player.Velocity.Y * 4.5);
                    double pdLen = pd.Length();
                    double vLenSq = player.Velocity.X * player.Velocity.X + player.Velocity.Y * player.Velocity.Y;
                    bool nearLowCeilLip = !m_liftIsDownward &&
                                          !IsLiftPointClearOfLowCeilings(liftSec, player.Position.XY, m_liftTargetTopZ,
                                              Math.Max(MinPassClearance, player.Height), player.Radius + 2.0, player.Radius - 1.0);
                    if (nearLowCeilLip && centerDist > 4.0)
                    {
                        // Actively step clear of any adjacent low-ceiling lip (e.g. MAP16 s7 Ceiling=120 beside s17)
                        // so the rising lift never head-bonks and reverses!
                        moveGoalDir = new Vec2D(toCenter.X / centerDist, toCenter.Y / centerDist);
                        targetAngle = Math.Atan2(toCenter.Y, toCenter.X);
                    }
                    else if (pdLen > 8.0 && (centerDist > 14.0 || vLenSq > 4.0))
                        moveGoalDir = new Vec2D(pd.X / pdLen, pd.Y / pdLen);
                    else
                        moveGoalDir = Vec2D.Zero;
                }
                break;
            }

            case LiftRideState.ExitingTop:
            {
                bool atTargetZ = m_liftIsDownward
                    ? player.Position.Z <= m_liftTargetTopZ + MaxStepUpHeight
                    : player.Position.Z >= m_liftTargetTopZ - MaxStepUpHeight;
                if (player.Sector.Id != m_liftSectorId && atTargetZ &&
                    (player.Position.XY.DistanceSquared(m_liftExitPos) <= 22.0 * 22.0 || m_liftStateTicks >= 20))
                {
                    ClearLiftRideState(world, completed: true);
                    return;
                }
                if (m_liftIsDownward && player.Sector.Id == m_liftSectorId &&
                    liftSec.Floor.Z > m_liftTargetTopZ + MaxStepUpHeight)
                {
                    // Lift rose back up before we exited at the bottom: retry calling it down!
                    if (m_liftCallLine != null && m_liftRetries < 2)
                    {
                        m_liftRetries++;
                        m_liftState = LiftRideState.CallingSwitch;
                        m_liftStateTicks = 0;
                        break;
                    }
                    ClearLiftRideState(world, completed: false);
                    return;
                }
                if (m_liftStateTicks > 95)
                {
                    ClearLiftRideState(world, completed: player.Sector.Id != m_liftSectorId && atTargetZ);
                    return;
                }

                // If there is a closed door right at the lift exit, open it cleanly before stepping off!
                if (m_liftTopDoorLine != null && IsLineClosedDoor(m_liftTopDoorLine, player))
                {
                    waitingForLift = true;
                    Vec2D doorPt = ClosestPointOnSegmentInset(player.Position.XY, m_liftTopDoorLine.Segment);
                    double doorDist = player.Position.XY.Distance(doorPt);
                    targetAngle = Math.Atan2(doorPt.Y - player.Position.Y, doorPt.X - player.Position.X);
                    double faceDiff = NormalizeAngle(targetAngle - player.AngleRadians);
                    if (doorDist <= UseTriggerDistance && Math.Abs(faceDiff) < 0.55 &&
                        !IsDoorCurrentlyRising(m_liftTopDoorLine) && world.Gametick - m_lastUseTick >= 8)
                    {
                        cmd.Add(TickCommands.Use);
                        m_lastUseTick = world.Gametick;
                    }
                    if (doorDist > 38.0)
                        moveGoalDir = new Vec2D(Math.Cos(targetAngle), Math.Sin(targetAngle));
                    break;
                }

                // Step briskly off the elevator clear of the lip onto the destination floor!
                // If descending a blazing downward lift and still standing above it on the upper ledge (e.g. MAP06 s13 -> s149),
                // step onto m_liftPlatformPos first so we drop cleanly into the lift shaft before exiting into the lower tunnel!
                Vec2D exitGoal = (m_liftIsDownward && player.Sector.Id != m_liftSectorId &&
                                  player.Position.Z > m_liftTargetTopZ + MaxStepUpHeight &&
                                  liftSec.Floor.Z <= m_liftTargetTopZ + MaxStepUpHeight)
                    ? m_liftPlatformPos
                    : m_liftExitPos;
                Vec2D toExit = exitGoal - player.Position.XY;
                double d = toExit.Length();
                if (d > 1.0)
                {
                    targetAngle = Math.Atan2(toExit.Y, toExit.X);
                    moveGoalDir = new Vec2D(toExit.X / d, toExit.Y / d);
                }
                break;
            }
        }

        double yawDiff = NormalizeAngle(targetAngle - player.AngleRadians);
        double pitchDiff = -player.PitchRadians;
        cmd.MouseAngle = Math.Clamp(yawDiff, -MaxYawStep, MaxYawStep);
        cmd.MousePitch = Math.Clamp(pitchDiff, -MaxPitchStep * 0.5, MaxPitchStep * 0.5);
    }

    private static Vec2D ComputeOutwardSegNormal(WorldBase world, in SubsectorSegment seg, int curSecId, Vec2D samplePt)
    {
        double dx = seg.End.X - seg.Start.X;
        double dy = seg.End.Y - seg.Start.Y;
        double len = Math.Sqrt(dx * dx + dy * dy);
        if (len < 1e-3)
            return Vec2D.Zero;

        Vec2D perp = new(dy / len, -dx / len);
        var probeSec = world.ToSubsector(samplePt.X + perp.X * 6.0, samplePt.Y + perp.Y * 6.0).Sector;
        return probeSec.Id == curSecId ? new Vec2D(-perp.X, -perp.Y) : perp;
    }

    private void TryDiscoverGapJumpsFromCliffSeg(
        WorldBase world,
        Player player,
        int curId,
        Sector curSec,
        double zA,
        in SubsectorSegment seg,
        Subsector[] subsectors,
        Resources.Definitions.Locks.LockDefinitions lockDefs,
        bool canJump,
        double safeJumpUp,
        double requiredHeight,
        bool blockAvoidZonesInBfs)
    {
        double dx = seg.End.X - seg.Start.X;
        double dy = seg.End.Y - seg.Start.Y;
        double segLen = Math.Sqrt(dx * dx + dy * dy);
        if (segLen < 4.0)
            return;

        Vec2D midPt = new((seg.Start.X + seg.End.X) * 0.5, (seg.Start.Y + seg.End.Y) * 0.5);
        Vec2D baseDir = ComputeOutwardSegNormal(world, in seg, curSec.Id, midPt);
        if (baseDir.X == 0 && baseDir.Y == 0)
            return;

        const double DiagCos = 0.8191520442889918; // cos(35 deg)
        const double DiagSin = 0.5735764363510460; // sin(35 deg)
        const double WideCos = 0.5299192642332049; // cos(58 deg)
        const double WideSin = 0.8480480961564260; // sin(58 deg)
        double flatMaxGap = canJump ? 160.0 : 112.0;
        double jumpZ = player.ScriptJumpZ ?? player.Properties.Player.JumpZ;
        bool projectedLiftTop = Math.Abs(zA - curSec.Floor.Z) > MaxStepUpHeight;
        int ssCount = subsectors.Length;

        // Sample launch positions center-first (t = 0.5 first, then symmetric pairs every 24u inset 18u from ends,
        // or +-14u inset on medium 36..84u edges) followed by 2 convex-corner diagonal probes at seg.Start / seg.End
        // so both grid-aligned openings (MAP06 s123) and angled corner-to-edge sprints (MAP09 s12 -> s6) are discovered!
        int halfSteps = Math.Max(0, (int)Math.Floor(Math.Max(0.0, segLen * 0.5 - 18.0) / 24.0));
        bool addMediumEnds = halfSteps == 0 && segLen >= 36.0;
        int interiorSamples = 1 + (addMediumEnds ? 2 : halfSteps * 2);
        int totalSamples = interiorSamples + 2;
        Vec2D tangentDir = new(dx / segLen, dy / segLen);

        for (int si = 0; si < totalSamples; si++)
        {
            bool isCorner = si >= interiorSamples;
            bool nearSegEnd = false;
            Vec2D edgePt;
            if (!isCorner)
            {
                double along;
                if (si == 0)
                {
                    along = segLen * 0.5;
                }
                else if (addMediumEnds)
                {
                    along = si == 1 ? 14.0 : segLen - 14.0;
                }
                else
                {
                    int k = (si + 1) / 2;
                    double sign = (si & 1) == 1 ? -1.0 : 1.0;
                    along = segLen * 0.5 + sign * k * 24.0;
                }
                nearSegEnd = segLen >= 72.0 && (along <= 52.0 || segLen - along <= 52.0);
                double t = along / segLen;
                edgePt = new Vec2D(seg.Start.X + dx * t, seg.Start.Y + dy * t);
            }
            else
            {
                edgePt = si == interiorSamples ? seg.Start : seg.End;
            }

            // Test straight (0 deg) plus +-35 deg diagonal hops on short/end samples, plus +-58 deg wide-angle
            // corner-clearing probes near long cliff ends (discovers vertex-touching bridge jumps like MAP09
            // s6 -> s4 around (512, 1152) and s2/s33 -> s34 around (192, 1728)), plus convex vertex corner probes!
            int angCount = isCorner ? 1 : (nearSegEnd ? 5 : (segLen <= 96.0 ? 3 : 1));
            for (int angIdx = 0; angIdx < angCount; angIdx++)
            {
                Vec2D dir;
                if (isCorner)
                {
                    double cornerSign = si == interiorSamples ? -1.0 : 1.0;
                    Vec2D rawCorner = new(baseDir.X + tangentDir.X * (0.90 * cornerSign),
                                          baseDir.Y + tangentDir.Y * (0.90 * cornerSign));
                    double cLen = rawCorner.Length();
                    if (cLen < 1e-4)
                        continue;
                    dir = new Vec2D(rawCorner.X / cLen, rawCorner.Y / cLen);
                }
                else
                {
                    dir = angIdx switch
                    {
                        0 => baseDir,
                        1 => new Vec2D(baseDir.X * DiagCos - baseDir.Y * DiagSin, baseDir.X * DiagSin + baseDir.Y * DiagCos),
                        2 => new Vec2D(baseDir.X * DiagCos + baseDir.Y * DiagSin, -baseDir.X * DiagSin + baseDir.Y * DiagCos),
                        3 => new Vec2D(baseDir.X * WideCos - baseDir.Y * WideSin, baseDir.X * WideSin + baseDir.Y * WideCos),
                        _ => new Vec2D(baseDir.X * WideCos + baseDir.Y * WideSin, -baseDir.X * WideSin + baseDir.Y * WideCos),
                    };
                }
                bool isDiagonalProbe = isCorner || angIdx > 0;
                double rayMaxGap = isDiagonalProbe ? 240.0 : 384.0;

                // Ensure clear standing lip on curSec right before the cliff
                double lipInset = isCorner ? 18.0 : 16.0;
                Vec2D lipBack = new(edgePt.X - dir.X * lipInset, edgePt.Y - dir.Y * lipInset);
                var lipSec = world.ToSubsector(lipBack.X, lipBack.Y).Sector;
                double lipFloorZ = (projectedLiftTop && lipSec.Id == curSec.Id) ? zA : lipSec.Floor.Z;
                if (lipFloorZ < zA - MaxStepUpHeight)
                    continue;
                if (IsPointBlockedBySolidWall(world, player, lipBack, zA, player.Radius - 0.5, lockDefs))
                    continue;
                // On wide platforms (>= 96x96) for straight launches, never choose a takeoff lip hugging one
                // perpendicular side cliff (< 20u margin); skip on compact crates (< 96u, e.g. MAP04 64x64 s38..s40)
                // and diagonal/corner launches so crate chains and convex corner leaps always work!
                var curSecBox = curSec.GetBoundingBox();
                bool isWidePlatform = (curSecBox.Max.X - curSecBox.Min.X) >= 96.0 &&
                                      (curSecBox.Max.Y - curSecBox.Min.Y) >= 96.0;
                if (!projectedLiftTop && !isDiagonalProbe && isWidePlatform)
                {
                    Vec2D perp = new(-dir.Y, dir.X);
                    bool lipPosDrop = world.ToSubsector(lipBack.X + perp.X * 20.0, lipBack.Y + perp.Y * 20.0).Sector.Floor.Z < zA - MaxStepUpHeight;
                    bool lipNegDrop = world.ToSubsector(lipBack.X - perp.X * 20.0, lipBack.Y - perp.Y * 20.0).Sector.Floor.Z < zA - MaxStepUpHeight;
                    if (lipPosDrop ^ lipNegDrop)
                        continue;
                }

                // Cast clear air ray across the chasm looking for:
                //  (a) Narrow-crack same-elevation bridge/pillar extensions right past the lip (e.g. MAP06 s122 -> s123!),
                //  (b) Unvisited flat/upward platforms across pits (within flatMaxGap), OR
                //  (c) Unvisited lower elevated shelves strictly above a deeper chasm (ballistic drop-run/drop-jump,
                //      e.g. MAP06 s122/s123 Z=40 -> s120 Z=-192 over Z=-512/-568, and s120 Z=-192 -> s119 Z=-256!).
                Vec2D prevPt = lipBack;
                Vec2D effLaunchEdge = edgePt;
                double effLaunchDist = 0.0;
                double minCeil = curSec.Ceiling.Z;
                double pitMinFloorZ = zA;
                bool sawPit = false;

                for (double dist = 10.0; dist <= rayMaxGap; dist += dist < 32.0 ? 8.0 : 12.0)
                {
                    Vec2D pt = new(edgePt.X + dir.X * dist, edgePt.Y + dir.Y * dist);
                    if (IsAirStepBlockedByWall(world, player, prevPt, pt, zA, requiredHeight, lockDefs, useAabbCheck: isDiagonalProbe))
                        break;

                    var ss = world.ToSubsector(pt.X, pt.Y);
                    var sec = ss.Sector;
                    double zB = sec.Floor.Z;
                    double secCeil = sec.ActiveCeilingMove is { MoveDirection: MoveDirection.Up } upCeil
                        ? Math.Max(sec.Ceiling.Z, upCeil.DestZ)
                        : sec.Ceiling.Z;
                    minCeil = Math.Min(minCeil, secCeil);
                    if (minCeil < zA + requiredHeight)
                        break;

                    if (zB > zA + (canJump ? safeJumpUp : MaxStepUpHeight))
                        break;

                    // Narrow-crack same-elevation pillar/bridge extension right past the lip (<= 24u crack):
                    // a 16u-radius player glides smoothly over <= 24u cracks onto lift-adjacent pillars like MAP06 s123!
                    if (zB >= zA - MaxStepUpHeight && zB <= zA + 8.0 && (dist - effLaunchDist) <= 24.0)
                    {
                        bool narrowBridge = !sawPit ||
                            world.ToSubsector(pt.X + dir.X * 24.0, pt.Y + dir.Y * 24.0).Sector.Floor.Z < zA - MaxStepUpHeight;
                        if (narrowBridge)
                        {
                            effLaunchDist = dist;
                            effLaunchEdge = pt;
                            pitMinFloorZ = zA;
                            sawPit = false;
                            prevPt = pt;
                            continue;
                        }
                    }

                    bool allowDiagDesc = !isDiagonalProbe || ((isCorner || angIdx <= 2) && (zA - zB) <= 144.0);
                    bool isFlatOrUpLanding = sawPit && zB >= zA - MaxStepUpHeight;
                    bool isDescendingShelfLanding = allowDiagDesc && sawPit &&
                                                    zB < zA - MaxStepUpHeight &&
                                                    zB > pitMinFloorZ + MaxStepUpHeight;

                    if (!isFlatOrUpLanding && !isDescendingShelfLanding)
                    {
                        if (zB < zA - MaxStepUpHeight)
                        {
                            sawPit = true;
                            pitMinFloorZ = Math.Min(pitMinFloorZ, zB);
                        }
                        prevPt = pt;
                        continue;
                    }

                    double airDist = dist - effLaunchDist;
                    double maxFlatSpan = isDiagonalProbe ? Math.Min(flatMaxGap, 128.0) : flatMaxGap;
                    if (isFlatOrUpLanding && airDist > maxFlatSpan)
                        break;

                    // A descending floor below takeoff never blocks an airborne ballistic arc flying ABOVE it
                    // (e.g. MAP06 s102 at Z=-512 sits 320u below s120 at Z=-192 right behind it!): always continue
                    // scanning past lower shelves so higher elevated ledges further along the trajectory are discovered!
                    int landId = ss.Id;
                    if ((uint)landId >= (uint)ssCount)
                    {
                        if (isDescendingShelfLanding) { prevPt = pt; continue; }
                        break;
                    }
                    bool alreadyVisitedLand = m_visitStamp[landId] == m_currentStamp;
                    bool upgradesDropToNonDrop = alreadyVisitedLand &&
                                                 m_reachedViaDrop[landId] &&
                                                 !m_reachedViaDrop[curId] &&
                                                 !isDescendingShelfLanding;
                    bool canImproveJump = alreadyVisitedLand &&
                                          !upgradesDropToNonDrop &&
                                          (uint)m_parentNode[landId] < (uint)ssCount &&
                                          subsectors[m_parentNode[landId]].Sector.Id == curSec.Id &&
                                          (m_parentJumpKind[landId] == (byte)WaypointKind.GapJump ||
                                           m_parentJumpKind[landId] == (byte)WaypointKind.GapSprint);
                    if (alreadyVisitedLand && !upgradesDropToNonDrop && !canImproveJump)
                    {
                        if (isDescendingShelfLanding) { prevPt = pt; continue; }
                        break;
                    }

                    if (isDiagonalProbe && !isDescendingShelfLanding && Math.Abs(zB - zA) > 16.0)
                        break;
                    if (secCeil - zB < requiredHeight)
                    {
                        if (isDescendingShelfLanding) { prevPt = pt; continue; }
                        break;
                    }
                    // Do not target a transient mid-travel floor elevation of an actively lowering or rising lift/pedestal
                    // (e.g. MAP06 s135 traveling between -128 and -512): it will be elsewhere by arrival and causes mid-rush flips!
                    if (sec.ActiveFloorMove is { } movingFloor &&
                        Math.Abs(zB - movingFloor.DestZ) > MaxStepUpHeight)
                    {
                        if (isDescendingShelfLanding) { prevPt = pt; continue; }
                        break;
                    }

                    if (blockAvoidZonesInBfs)
                    {
                        var lBox = ss.BoundingBox;
                        Vec2D lCenter = new((lBox.Min.X + lBox.Max.X) * 0.5, (lBox.Min.Y + lBox.Max.Y) * 0.5);
                        if (IsSubsectorInAvoidZone(landId, lCenter, world.Gametick))
                        {
                            if (isDescendingShelfLanding) { prevPt = pt; continue; }
                            break;
                        }
                    }

                    // Verify an unobstructed sprint runway behind edgePt:
                    //  - For wide (> 56u) or descending ballistic jumps, prefer long 72..104u runways with >= 52u of open floor
                    //    behind them so the bot reaches full takeoff speed without cliff-deflection (e.g. MAP06 s122 -> s120).
                    //  - For short flat gaps (<= 56u, e.g. doorway pits & stepping-stone bridges), prefer compact 36..56u runways
                    //    centered safely away from back cliffs so the bot doesn't retreat 104u out of doorways or onto back edges!
                    Vec2D runwayPt = lipBack;
                    double chosenRunwayLen = 0.0;
                    bool hasRunway = false;
                    bool shortFlatGap = !isDescendingShelfLanding && airDist <= 56.0;
                    int runwayTries = shortFlatGap ? 5 : 6;
                    for (int r = 0; r < runwayTries; r++)
                    {
                        double rLen = shortFlatGap
                            ? (r switch { 0 => 56.0, 1 => 44.0, 2 => 36.0, 3 => 28.0, _ => 22.0 })
                            : (r switch { 0 => 104.0, 1 => 88.0, 2 => 72.0, 3 => 56.0, 4 => 44.0, _ => 34.0 });
                        Vec2D cand = new(edgePt.X - dir.X * rLen, edgePt.Y - dir.Y * rLen);
                        bool runwayClear;
                        if (projectedLiftTop)
                        {
                            runwayClear = world.ToSubsector(cand.X, cand.Y).Sector.Id == curSec.Id &&
                                          IsSegmentClearOfBarriers(world, player, lipBack, cand, curSec.Floor.Z, player.Radius - 1.0, null, avoidDropOff: false) &&
                                          !IsPointBlockedBySolidWall(world, player, cand, zA, player.Radius - 1.0, lockDefs);
                        }
                        else
                        {
                            runwayClear = IsSegmentClearOfBarriers(world, player, lipBack, cand, zA, player.Radius - 1.0, null, avoidDropOff: true);
                        }
                        if (runwayClear)
                        {
                            bool hasBackCliff = false;
                            double backCheckMax = isWidePlatform ? (rLen >= 56.0 ? 52.0 : 0.0) : (shortFlatGap && rLen >= 40.0 ? 24.0 : 0.0);
                            if (backCheckMax > 0.0)
                            {
                                for (double bd = Math.Min(24.0, backCheckMax); bd <= backCheckMax + 0.1; bd += 26.0)
                                {
                                    Vec2D backPt = new(cand.X - dir.X * bd, cand.Y - dir.Y * bd);
                                    if (IsRayBlockedBySolidLine(world, player, cand, backPt, zA, lockDefs))
                                        break;
                                    var backSec = world.ToSubsector(backPt.X, backPt.Y).Sector;
                                    double backFloorZ = (projectedLiftTop && backSec.Id == curSec.Id) ? zA : backSec.Floor.Z;
                                    if (backFloorZ < zA - MaxStepUpHeight)
                                    {
                                        hasBackCliff = true;
                                        break;
                                    }
                                }
                            }
                            if (!hasBackCliff)
                            {
                                runwayPt = cand;
                                chosenRunwayLen = rLen;
                                hasRunway = true;
                                break;
                            }
                            if (!hasRunway)
                            {
                                runwayPt = cand;
                                chosenRunwayLen = rLen;
                                hasRunway = true;
                            }
                        }
                    }
                    if (!hasRunway)
                        break;

                    bool canPureSprint;
                    bool canAirJump;
                    bool useJump;
                    double jumpMargin;
                    if (isFlatOrUpLanding)
                    {
                        double maxFloor = Math.Max(zA, zB);
                        double sprintSpeed = chosenRunwayLen >= 72.0 ? 14.5 : (chosenRunwayLen >= 48.0 ? 12.0 : 10.0);
                        double airTicks = Math.Max(0.0, (airDist - player.Radius * 1.5) / sprintSpeed);
                        double maxSprintStepUp = Math.Clamp(MaxStepUpHeight - 0.5 * airTicks * airTicks - 3.0, 8.0, 18.0);
                        double maxPureSprintDist = chosenRunwayLen >= 72.0 ? 112.0 : 104.0;
                        canPureSprint = airDist <= maxPureSprintDist && zB <= zA + maxSprintStepUp && minCeil >= maxFloor + requiredHeight;
                        canAirJump = canJump && airDist <= 160.0 && zB <= zA + safeJumpUp && minCeil >= maxFloor + 28.0 + requiredHeight;
                        if (!canPureSprint && !canAirJump)
                            break;
                        // Prefer flat sprint through low-ceiling windows (avoids bonking head on lintels like MAP02 s74 c=72!)
                        // and across short <= 56u gaps from an actively sinking stone with slight <= 10u sink (avoids 176u jump-arc overshoot);
                        // use GapJump when ascending onto static raised ledges/crates (zB > zA) or spanning wide open-ceiling chasms (> 104u).
                        bool curSinking = curSec.ActiveFloorMove is { MoveDirection: MoveDirection.Down };
                        bool needClimbJump = (shortFlatGap && curSinking) ? (zB > zA + 10.0) : (zB > zA);
                        useJump = !canPureSprint || (canAirJump && (needClimbJump || airDist > 104.0));
                        jumpMargin = (useJump ? 160.0 : maxPureSprintDist) - airDist + effLaunchDist;
                    }
                    else
                    {
                        // Ballistic descending drop-run / drop-jump onto a raised shelf across a deeper chasm
                        double dropH = zA - zB;
                        double totalRunway = chosenRunwayLen + effLaunchDist;
                        double vTakeoff = Math.Clamp(5.0 + totalRunway * 0.06, 7.0, 12.2);
                        double netAirDist = Math.Max(0.0, airDist - player.Radius * 1.8);
                        double reachNoJump = vTakeoff * Math.Sqrt(2.0 * dropH) * 1.02;
                        double tJump = jumpZ + Math.Sqrt(jumpZ * jumpZ + 2.0 * dropH);
                        double reachJump = vTakeoff * tJump * 0.92;
                        canPureSprint = netAirDist <= reachNoJump && minCeil >= zA + requiredHeight;
                        canAirJump = canJump && netAirDist <= reachJump && minCeil >= zA + 28.0 + requiredHeight;
                        if (!canPureSprint && !canAirJump)
                        {
                            prevPt = pt;
                            continue;
                        }
                        useJump = !canPureSprint || (canAirJump && airDist > 104.0);
                        jumpMargin = (useJump ? reachJump : reachNoJump) - netAirDist + effLaunchDist;
                    }

                    // Also ensure runwayPt itself doesn't hug one perpendicular side cliff on a wide platform
                    if (!projectedLiftTop && !isDiagonalProbe && isWidePlatform)
                    {
                        Vec2D perp = new(-dir.Y, dir.X);
                        bool runPosDrop = world.ToSubsector(runwayPt.X + perp.X * 20.0, runwayPt.Y + perp.Y * 20.0).Sector.Floor.Z < zA - MaxStepUpHeight;
                        bool runNegDrop = world.ToSubsector(runwayPt.X - perp.X * 20.0, runwayPt.Y - perp.Y * 20.0).Sector.Floor.Z < zA - MaxStepUpHeight;
                        if (runPosDrop ^ runNegDrop)
                        {
                            if (isDescendingShelfLanding) { prevPt = pt; continue; }
                            break;
                        }
                    }

                    var landBox = ss.BoundingBox;
                    var secBox = sec.GetBoundingBox();
                    double secW = secBox.Max.X - secBox.Min.X;
                    double secH = secBox.Max.Y - secBox.Min.Y;
                    bool isCompactLanding = secW >= 40.0 && secW <= 84.0 && secH >= 40.0 && secH <= 84.0;
                    Vec2D ssCenter = new((landBox.Min.X + landBox.Max.X) * 0.5, (landBox.Min.Y + landBox.Max.Y) * 0.5);
                    Vec2D secCenter = new((secBox.Min.X + secBox.Max.X) * 0.5, (secBox.Min.Y + secBox.Max.Y) * 0.5);
                    if (isCompactLanding)
                    {
                        // Reward launch rays that line up squarely with the center of a compact 64x64 stepping stone
                        double latOffCenter = Math.Abs((secCenter.X - edgePt.X) * dir.Y - (secCenter.Y - edgePt.Y) * dir.X);
                        jumpMargin -= latOffCenter * 0.5;
                    }

                    if (canImproveJump && jumpMargin <= m_parentJumpMargin[landId] + 4.0)
                    {
                        if (isDescendingShelfLanding) { prevPt = pt; continue; }
                        break;
                    }

                    // Find a clear landing point inside the platform:
                    //  - On compact 64x64 stepping stones/crates, strongly prefer secCenter so every launch tracks
                    //    dead-center with full 32u lateral margin on all four edges!
                    //  - On wide rooms & thin window sills (e.g. MAP02 16u-deep s74 -> s72), step +26u past landing edge
                    //    while never overshooting thin door ledges (MAP08 24u-deep s85) into a closed door sector!
                    Vec2D landPt;
                    if (isCompactLanding &&
                        world.ToSubsector(secCenter.X, secCenter.Y).Sector.Id == sec.Id &&
                        !IsPointBlockedBySolidWall(world, player, secCenter, zB, player.Radius - 1.0, lockDefs))
                    {
                        landPt = secCenter;
                    }
                    else
                    {
                        landPt = new Vec2D(edgePt.X + dir.X * (dist + 26.0), edgePt.Y + dir.Y * (dist + 26.0));
                        var landCandSec = world.ToSubsector(landPt.X, landPt.Y).Sector;
                        bool landCandOpen = landCandSec.Ceiling.Z - landCandSec.Floor.Z >= requiredHeight ||
                                            landCandSec.ActiveCeilingMove is { MoveDirection: MoveDirection.Up };
                        if (landCandSec.Floor.Z < zB - MaxStepUpHeight ||
                            !landCandOpen ||
                            IsPointBlockedBySolidWall(world, player, landPt, zB, player.Radius - 1.0, lockDefs))
                        {
                            landPt = new Vec2D(edgePt.X + dir.X * (dist + 16.0), edgePt.Y + dir.Y * (dist + 16.0));
                            landCandSec = world.ToSubsector(landPt.X, landPt.Y).Sector;
                            landCandOpen = landCandSec.Ceiling.Z - landCandSec.Floor.Z >= requiredHeight ||
                                           landCandSec.ActiveCeilingMove is { MoveDirection: MoveDirection.Up };
                            if (landCandSec.Floor.Z < zB - MaxStepUpHeight ||
                                !landCandOpen ||
                                IsPointBlockedBySolidWall(world, player, landPt, zB, player.Radius - 1.0, lockDefs))
                            {
                                if (world.ToSubsector(ssCenter.X, ssCenter.Y).Sector.Id == sec.Id &&
                                    !IsPointBlockedBySolidWall(world, player, ssCenter, zB, player.Radius - 1.0, lockDefs))
                                {
                                    landPt = ssCenter;
                                }
                                else if (!IsPointBlockedBySolidWall(world, player, pt, zB, player.Radius - 1.0, lockDefs))
                                {
                                    landPt = pt;
                                }
                                else
                                {
                                    if (isDescendingShelfLanding) { prevPt = pt; continue; }
                                    break;
                                }
                            }
                        }
                    }

                    m_visitStamp[landId] = m_currentStamp;
                    m_parentNode[landId] = curId;
                    m_parentSeg[landId] = -1;
                    m_entryPos[landId] = landPt;
                    m_parentJumpKind[landId] = (byte)(useJump ? WaypointKind.GapJump : WaypointKind.GapSprint);
                    m_parentRunwayPos[landId] = runwayPt;
                    m_parentLaunchEdge[landId] = effLaunchEdge;
                    m_parentJumpMargin[landId] = jumpMargin;
                    m_enteredDoorLine[landId] = null;
                    m_reachedViaDrop[landId] = m_reachedViaDrop[curId] || isDescendingShelfLanding;
                    if (!canImproveJump)
                        m_bfsQueue.Enqueue(landId);
                    if (isDescendingShelfLanding)
                    {
                        prevPt = pt;
                        continue;
                    }
                    break;
                }
            }
        }
    }

    private bool IsAirStepBlockedByWall(
        WorldBase world,
        Player player,
        Vec2D p0,
        Vec2D p1,
        double takeoffFloorZ,
        double requiredHeight,
        Resources.Definitions.Locks.LockDefinitions lockDefs,
        bool useAabbCheck = false)
    {
        double radius = useAabbCheck ? player.Radius : (player.Radius - 1.0);
        double minX = Math.Min(p0.X, p1.X) - radius;
        double minY = Math.Min(p0.Y, p1.Y) - radius;
        double maxX = Math.Max(p0.X, p1.X) + radius;
        double maxY = Math.Max(p0.Y, p1.Y) + radius;
        double radSq = radius * radius;
        int p0SecId = world.ToSubsector(p0.X, p0.Y).Sector.Id;
        Vec2D midPt = new((p0.X + p1.X) * 0.5, (p0.Y + p1.Y) * 0.5);

        var bm = world.Blockmap;
        var it = bm.CreateBoxIteration(minX, minY, maxX, maxY);
        var stepSeg = new Seg2D(p0, p1);

        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            int rowOff = by * it.Width;
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                ref var block = ref bm.Lines[rowOff + bx];
                int endIdx = block.BlockLineIndex + block.BlockLineCount;
                for (int i = block.BlockLineIndex; i < endIdx; i++)
                {
                    ref var line = ref bm.BlockLines[i];
                    bool blocksAir = line.OneSided || line.BackSector == null ||
                                     line.BlockFlags.Players || line.BlockFlags.Everything ||
                                     line.BlockFlags.PlayersMbf21 || line.BlockFlags.LegacyImpassible;
                    if (!blocksAir)
                    {
                        var front = line.FrontSector;
                        var back = line.BackSector!;
                        double openCeil = Math.Min(front.Ceiling.Z, back.Ceiling.Z);
                        if (openCeil < takeoffFloorZ + requiredHeight &&
                            front.ActiveCeilingMove == null && back.ActiveCeilingMove == null &&
                            !IsClosedOpenableDoorSector(world, front, player, requiredHeight, lockDefs, p0, p0SecId) &&
                            !IsClosedOpenableDoorSector(world, back, player, requiredHeight, lockDefs, p0, p0SecId))
                        {
                            blocksAir = true;
                        }
                    }

                    if (!blocksAir)
                        continue;

                    if (useAabbCheck)
                    {
                        if (SegmentIntersectsAabb(in line.Segment, p1, radius) ||
                            SegmentIntersectsAabb(in line.Segment, midPt, radius))
                            return true;
                    }
                    else if (DistSqPointToSegment(p1, line.Segment) < radSq)
                    {
                        return true;
                    }

                    if (stepSeg.IntersectionAsLine(line.Segment, out double tA, out double tB) &&
                        tA >= 0.0 && tA <= 1.0 && tB >= 0.0 && tB <= 1.0)
                        return true;
                }
            }
        }

        return false;
    }

    private static bool SegmentIntersectsAabb(in Seg2D seg, Vec2D center, double halfSize)
    {
        double minX = center.X - halfSize;
        double maxX = center.X + halfSize;
        double minY = center.Y - halfSize;
        double maxY = center.Y + halfSize;

        double dx = seg.Delta.X;
        double dy = seg.Delta.Y;
        double t0 = 0.0;
        double t1 = 1.0;

        if (!ClipSlab(minX - seg.Start.X, maxX - seg.Start.X, dx, ref t0, ref t1))
            return false;
        if (!ClipSlab(minY - seg.Start.Y, maxY - seg.Start.Y, dy, ref t0, ref t1))
            return false;
        return t0 <= t1;
    }

    private static bool ClipSlab(double pMin, double pMax, double d, ref double t0, ref double t1)
    {
        if (Math.Abs(d) < 1e-9)
            return pMin <= 0.0 && pMax >= 0.0;

        double invD = 1.0 / d;
        double a = pMin * invD;
        double b = pMax * invD;
        if (a > b)
            (a, b) = (b, a);
        if (a > t0)
            t0 = a;
        if (b < t1)
            t1 = b;
        return t0 <= t1;
    }

    private static bool CanTraverseSectorEdge(
        Player player,
        Sector fromSec,
        Sector toSec,
        Line line,
        Line? enteredViaLine,
        Resources.Definitions.Locks.LockDefinitions lockDefs)
    {
        double requiredHeight = Math.Max(MinPassClearance, player.Height);
        double minDoorWidth = Math.Max(34.0, player.Radius * 2.1);

        // Local lowering-floor wall-doors (e.g. MAP12 L609/L612 -> s62(144,144), L224 -> s133(176,176), L79 -> s119(192,192)):
        // floor starts flush with ceiling (>24u above fromSec) and drops down to fromSec.Floor.Z when activated.
        if (toSec.Floor.Z - fromSec.Floor.Z > MaxStepUpHeight)
        {
            if (line.Segment.Length() < minDoorWidth)
                return false;
            if (IsLocalLoweringFloorDoorLine(line, requiredHeight) &&
                IsOpenableDoorLineFromSide(player, line, fromSec.Id, lockDefs))
                return true;
            if (toSec.ActiveFloorMove is { MoveDirection: MoveDirection.Down } fm &&
                fm.DestZ <= fromSec.Floor.Z + MaxStepUpHeight &&
                Math.Min(fromSec.Ceiling.Z, toSec.Ceiling.Z) - Math.Max(fromSec.Floor.Z, fm.DestZ) >= requiredHeight)
                return true;
            return false;
        }

        double openingCeil = Math.Min(fromSec.Ceiling.Z, toSec.Ceiling.Z);
        double openingFloor = Math.Max(fromSec.Floor.Z, toSec.Floor.Z);
        if (openingCeil - openingFloor >= requiredHeight)
            return true;

        // Closed/moving door portals skip HasSegmentPlayerClearance, so enforce full player width here
        if (line.Segment.Length() < minDoorWidth)
            return false;

        // Allow traversing closed doors that the player can open by Use (or already opening)
        if (toSec.ActiveCeilingMove != null || fromSec.ActiveCeilingMove != null)
            return true;

        if (IsOpenableDoorLineFromSide(player, line, fromSec.Id, lockDefs))
            return true;

        // Exiting the far side of a closed Doom door sector (ceiling-raising OR floor-lowering) we entered through an openable door line
        if (enteredViaLine != null && IsOpenableDoorLine(player, enteredViaLine, lockDefs))
        {
            if (IsLocalLoweringFloorDoorLine(enteredViaLine, requiredHeight))
            {
                double openedFloorZ = enteredViaLine.Front.Sector.Floor.Z;
                if (toSec.Floor.Z - openedFloorZ <= MaxStepUpHeight &&
                    Math.Min(fromSec.Ceiling.Z, toSec.Ceiling.Z) - Math.Max(openedFloorZ, toSec.Floor.Z) >= requiredHeight)
                    return true;
            }
            else if (fromSec.Ceiling.Z <= fromSec.Floor.Z + 8.0 &&
                     toSec.Ceiling.Z - Math.Max(fromSec.Floor.Z, toSec.Floor.Z) >= requiredHeight)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsPointOnLineFrontSide(Vec2D pt, Line line)
    {
        Vec2D delta = line.Segment.Delta;
        double cross = (pt.X - line.Segment.Start.X) * delta.Y - (pt.Y - line.Segment.Start.Y) * delta.X;
        return cross >= -1.0;
    }

    private static bool IsLocalDoorCeilingLine(Line line)
    {
        if (!line.HasSpecial || line.Back == null || !line.Special.IsCeilingMove())
            return false;
        if (line.Special.LineSpecialType is ZDoomLineSpecialType.DoorClose or ZDoomLineSpecialType.DoorWaitClose)
            return false;

        // A true local door targets its own Back (or Front) sector (SectorTag == 0 for D1/DR doors, or matching tag
        // for tagged doors on the door face itself like MAP09 L329). Two-sided remote switches on pedestals/railings
        // (e.g. MAP09 L358..L360 on 64u pedestal s99, or L635..L638/L304 walk triggers) target a DIFFERENT tagged sector!
        return line.SectorTag == 0 ||
               line.Back.Sector.Tag == line.SectorTag ||
               line.Front.Sector.Tag == line.SectorTag;
    }

    private static bool IsLocalLoweringFloorDoorLine(Line line, double requiredHeight = MinPassClearance)
    {
        if (!line.HasSpecial || line.Back == null)
            return false;
        var st = line.Special.LineSpecialType;
        bool isFloorLower = IsLoweringLiftLineSpecial(st) ||
                            st is ZDoomLineSpecialType.FloorLowerToLowest or
                                  ZDoomLineSpecialType.FloorLowerToHighest or
                                  ZDoomLineSpecialType.FloorLowerToNearest or
                                  ZDoomLineSpecialType.FloorLowerToLowestTxTy;
        if (!isFloorLower)
            return false;

        var doorSec = line.Back.Sector;
        var appSec = line.Front.Sector;
        if (doorSec.Id == appSec.Id)
            return false;
        if (line.SectorTag != 0 && doorSec.Tag != line.SectorTag)
            return false;

        // Distinguish lowering-floor wall-doors (sealed flush with ceiling at rest, e.g. MAP12 s62(144,144),
        // s133(176,176), s119(192,192)) from riding elevators that have headroom at rest (e.g. s50(96,208))!
        double restFloorZ = doorSec.ActiveFloorMove != null
            ? Math.Max(doorSec.Floor.Z, doorSec.ActiveFloorMove.MaxZ)
            : doorSec.Floor.Z;
        if (doorSec.Ceiling.Z - restFloorZ >= requiredHeight)
            return false;
        if (restFloorZ <= appSec.Floor.Z + MaxStepUpHeight)
            return false;
        return Math.Min(appSec.Ceiling.Z, doorSec.Ceiling.Z) - appSec.Floor.Z >= requiredHeight;
    }

    private static bool IsLocalDoorLine(Line line) =>
        IsLocalDoorCeilingLine(line) || IsLocalLoweringFloorDoorLine(line);

    private static bool IsOpenableDoorLineFromPoint(Player player, Line line, Vec2D approachPt, Resources.Definitions.Locks.LockDefinitions lockDefs)
    {
        if (!IsLocalDoorLine(line))
            return false;

        if ((line.Flags.Activations & LineActivations.UseLine) != 0 &&
            IsPointOnLineFrontSide(approachPt, line) &&
            line.Special.CanActivate(player, line, ActivationContext.UseLine, lockDefs, out _))
            return true;

        return (line.Flags.Activations & LineActivations.CrossLine) != 0 &&
               line.Special.CanActivate(player, line, ActivationContext.CrossLine, lockDefs, out _);
    }

    private static bool IsOpenableDoorLineFromSide(Player player, Line line, int fromSecId, Resources.Definitions.Locks.LockDefinitions lockDefs)
    {
        if (!IsLocalDoorLine(line))
            return false;

        // In Doom, UseLine doors activate ONLY from line.Front (never through the back/sp=0 face of a one-way door!)
        if ((line.Flags.Activations & LineActivations.UseLine) != 0 &&
            (fromSecId < 0 || line.Front.Sector.Id == fromSecId) &&
            line.Special.CanActivate(player, line, ActivationContext.UseLine, lockDefs, out _))
            return true;

        return (line.Flags.Activations & LineActivations.CrossLine) != 0 &&
               line.Special.CanActivate(player, line, ActivationContext.CrossLine, lockDefs, out _);
    }

    private static bool IsOpenableDoorLine(Player player, Line line, Resources.Definitions.Locks.LockDefinitions lockDefs)
    {
        return IsOpenableDoorLineFromSide(player, line, -1, lockDefs);
    }

    private static bool IsLineClosedDoor(Line line, Player player)
    {
        if (line.Back == null)
            return false;
        var front = line.Front.Sector;
        var back = line.Back.Sector;
        double clearance = Math.Min(front.Ceiling.Z, back.Ceiling.Z) - Math.Max(front.Floor.Z, back.Floor.Z);
        if (clearance < Math.Max(MinPassClearance, player.Height))
            return true;
        return IsLocalLoweringFloorDoorLine(line) && back.Floor.Z > front.Floor.Z + MaxStepUpHeight;
    }

    private static bool IsDoorCurrentlyRising(Line line)
    {
        if (line.Back == null)
            return false;
        if ((line.Back.Sector.ActiveCeilingMove is { MoveDirection: MoveDirection.Up }) ||
            (line.Front.Sector.ActiveCeilingMove is { MoveDirection: MoveDirection.Up }))
            return true;
        return IsLocalLoweringFloorDoorLine(line) &&
               line.Back.Sector.ActiveFloorMove is { MoveDirection: MoveDirection.Down };
    }

    private static Vec2D ComputeLineStandPoint(Line line, int targetSectorId, double offset = 28.0)
    {
        Vec2D mid = line.Segment.FromTime(0.5);
        Vec2D delta = line.Segment.Delta;
        double len = delta.Length();
        if (len < 1e-3)
            return mid;

        // In Doom, the right-hand normal of segment (Start -> End) points to the Front side: (dy, -dx)
        Vec2D frontNormal = new(delta.Y / len, -delta.X / len);
        double sign = (line.Back != null && line.Back.Sector.Id == targetSectorId && line.Front.Sector.Id != targetSectorId)
            ? -1.0
            : 1.0;

        return new Vec2D(mid.X + frontNormal.X * sign * offset, mid.Y + frontNormal.Y * sign * offset);
    }

    private static double NormalizeAngle(double angle)
    {
        return Math.IEEERemainder(angle, MathHelper.TwoPi);
    }

    // =========================================================================
    // General-Purpose Ledge / Cliff-Drop Safety & Quantization-Exact WASD Clamping
    // (Preserves <=24u stairs & fenced balconies while stopping accidental >24u cliff drops)
    // =========================================================================

    private static readonly int[] WasdFwd = [1, 1, 0, -1, -1, -1, 0, 1];
    private static readonly int[] WasdRight = [0, 1, 1, 1, 0, -1, -1, -1];
    private const double WhiskerCos = 0.9271838545667874; // cos(22 deg)
    private const double WhiskerSin = 0.3746065934159120; // sin(22 deg)

    private void EmitMovementCommands(
        WorldBase world,
        Player player,
        TickCommand cmd,
        Vec2D moveGoalDir,
        bool enforceLedgeSafety,
        bool inCombat,
        double maxLookDistOverride = double.PositiveInfinity)
    {
        double effectiveYaw = player.AngleRadians + cmd.MouseAngle;
        double cosA = Math.Cos(effectiveYaw);
        double sinA = Math.Sin(effectiveYaw);

        if (!enforceLedgeSafety)
        {
            if (moveGoalDir.X == 0 && moveGoalDir.Y == 0)
                return;

            double fwdDot = moveGoalDir.X * cosA + moveGoalDir.Y * sinA;
            double rightDot = moveGoalDir.X * sinA - moveGoalDir.Y * cosA;
            if (fwdDot > 0.25)
                cmd.Add(TickCommands.Forward);
            else if (fwdDot < -0.25)
                cmd.Add(TickCommands.Backward);
            if (rightDot > 0.25)
                cmd.Add(TickCommands.Right);
            else if (rightDot < -0.25)
                cmd.Add(TickCommands.Left);
            return;
        }

        var lockDefs = world.ArchiveCollection.Definitions.LockDefinitions;
        Vec2D pPos = player.Position.XY;
        double pZ = player.Position.Z;

        // 0. Cliff-overhang rescue: in Doom, a player's 16u-radius box can keep OnGround==true even after
        //    knockback or momentum pushes their center 1..15u past a cliff edge. Immediately pull straight
        //    back onto the nearest high-ground direction instead of letting normal ray probes reject all 8 moves!
        if (world.ToSubsector(pPos.X, pPos.Y).Sector.Floor.Z < pZ - MaxStepUpHeight)
        {
            int rescueChoice = -1;
            double bestRescueScore = double.NegativeInfinity;
            for (int k = 0; k < 8; k++)
            {
                int f = WasdFwd[k];
                int r = WasdRight[k];
                double wx = f * cosA + r * 0.8 * sinA;
                double wy = f * sinA - r * 0.8 * cosA;
                double wLen = Math.Sqrt(wx * wx + wy * wy);
                if (wLen < 1e-4)
                    continue;
                Vec2D candDir = new(wx / wLen, wy / wLen);

                double firstSafeDist = -1.0;
                int safeCount = 0;
                for (double d = 8.0; d <= 48.0; d += 8.0)
                {
                    Vec2D pt = new(pPos.X + candDir.X * d, pPos.Y + candDir.Y * d);
                    var sec = world.ToSubsector(pt.X, pt.Y).Sector;
                    if (sec.Floor.Z >= pZ - MaxStepUpHeight && sec.Floor.Z <= pZ + MaxStepUpHeight &&
                        !IsRayBlockedBySolidLine(world, player, pPos, pt, pZ, lockDefs))
                    {
                        if (firstSafeDist < 0.0)
                            firstSafeDist = d;
                        safeCount++;
                    }
                }

                if (safeCount > 0)
                {
                    double score = safeCount * 100.0 - firstSafeDist;
                    if (score > bestRescueScore)
                    {
                        bestRescueScore = score;
                        rescueChoice = k;
                    }
                }
            }

            if (rescueChoice >= 0)
            {
                if (WasdFwd[rescueChoice] > 0)
                    cmd.Add(TickCommands.Forward);
                else if (WasdFwd[rescueChoice] < 0)
                    cmd.Add(TickCommands.Backward);
                if (WasdRight[rescueChoice] > 0)
                    cmd.Add(TickCommands.Right);
                else if (WasdRight[rescueChoice] < 0)
                    cmd.Add(TickCommands.Left);
                if (inCombat)
                    m_strafeDir = -m_strafeDir;
            }
            return;
        }

        Vec2D vel = player.Velocity.XY;
        double speed = vel.Length();
        bool brakingCliff = false;
        Vec2D desiredDir = moveGoalDir;
        double maxWhisker = inCombat ? 40.0 : 30.0;

        // 1. Momentum safety: if current Doom sliding/knockback velocity will carry the player off an open >24u cliff,
        //    actively counter-brake back onto the ledge even when moveGoalDir is zero!
        //    During chaotic combat strafing/dodging use the wider hitbox-whisker brake envelope; during normal
        //    navigation check only the center velocity ray so parallel runs along canals never false-brake.
        //    Only avoid walk-on lowering-lift lines during free combat strafing (never while intentionally boarding/exiting a lift!).
        bool avoidLiftCross = inCombat &&
                              m_liftState != LiftRideState.Boarding &&
                              m_liftState != LiftRideState.ExitingTop;
        if (speed > (inCombat ? 2.2 : 2.5))
        {
            Vec2D velDir = new(vel.X / speed, vel.Y / speed);
            double highSpeedExtra = (!inCombat && maxLookDistOverride < double.PositiveInfinity && speed > 14.8) ? (speed - 14.8) * 9.0 : 0.0;
            double brakeDist = inCombat
                ? Math.Clamp(speed * 5.2 + 16.0, 30.0, 80.0)
                : Math.Clamp(Math.Min(speed * 3.8, 54.0) + highSpeedExtra, 22.0, 74.0);
            bool velUnsafe = !IsDirectionCliffSafe(world, player, velDir, brakeDist, useWhiskers: false, maxWhisker, lockDefs, avoidCrossLiftTriggers: avoidLiftCross, avoidTeleports: avoidLiftCross, allowNarrowCrackBridge: !inCombat) ||
                             (inCombat && !IsDirectionCliffSafe(world, player, velDir, Math.Min(brakeDist, 38.0), useWhiskers: true, maxWhisker, lockDefs, avoidCrossLiftTriggers: avoidLiftCross, avoidTeleports: avoidLiftCross, allowNarrowCrackBridge: false));
            if (velUnsafe)
            {
                brakingCliff = true;
                desiredDir = new Vec2D(-velDir.X, -velDir.Y);
            }
        }

        double desLen = desiredDir.Length();
        if (desLen < 1e-4)
            return;
        desiredDir = new Vec2D(desiredDir.X / desLen, desiredDir.Y / desLen);

        double lookDist = inCombat
            ? Math.Clamp(48.0 + speed * 2.2, 48.0, 72.0)
            : Math.Clamp(36.0 + speed * 1.4, 36.0, 50.0);
        if (maxLookDistOverride < lookDist)
        {
            lookDist = Math.Max(18.0, maxLookDistOverride);
            maxWhisker = Math.Min(maxWhisker, Math.Max(16.0, lookDist - 4.0));
        }

        // 2. Zero-intervention fast path: when NOT braking for a cliff and the standard quantized WASD move
        //    is already cliff-safe (with +-22 deg hitbox whiskers), emit it directly with zero distortion on flat floors!
        if (!brakingCliff)
        {
            double fwdDot = desiredDir.X * cosA + desiredDir.Y * sinA;
            double rightDot = desiredDir.X * sinA - desiredDir.Y * cosA;
            int stdF = fwdDot > 0.25 ? 1 : (fwdDot < -0.25 ? -1 : 0);
            int stdR = rightDot > 0.25 ? 1 : (rightDot < -0.25 ? -1 : 0);
            if (stdF != 0 || stdR != 0)
            {
                double swx = stdF * cosA + stdR * 0.8 * sinA;
                double swy = stdF * sinA - stdR * 0.8 * cosA;
                double swLen = Math.Sqrt(swx * swx + swy * swy);
                Vec2D stdDir = new(swx / swLen, swy / swLen);
                if (IsDirectionCliffSafe(world, player, stdDir, lookDist, useWhiskers: true, maxWhisker, lockDefs, avoidCrossLiftTriggers: avoidLiftCross, avoidTeleports: avoidLiftCross, allowNarrowCrackBridge: !inCombat))
                {
                    if (stdF > 0)
                        cmd.Add(TickCommands.Forward);
                    else if (stdF < 0)
                        cmd.Add(TickCommands.Backward);
                    if (stdR > 0)
                        cmd.Add(TickCommands.Right);
                    else if (stdR < 0)
                        cmd.Add(TickCommands.Left);
                    return;
                }
            }
        }

        // 3. Standard WASD would approach an open >24u cliff (or active momentum braking):
        //    evaluate all 8 discrete WASD combinations using their EXACT world acceleration direction
        //    so Forward/Right quantization can never lean +-22.5 deg off an elevated walkway!
        int bestChoice = -1;
        double bestScore = double.NegativeInfinity;
        double bestDot = -2.0;

        for (int pass = 0; pass < 2 && bestChoice < 0; pass++)
        {
            bool useWhiskers = pass == 0;
            double probeDist = pass == 0 ? lookDist : Math.Min(28.0, lookDist);

            for (int k = 0; k < 8; k++)
            {
                int f = WasdFwd[k];
                int r = WasdRight[k];
                double wx = f * cosA + r * 0.8 * sinA;
                double wy = f * sinA - r * 0.8 * cosA;
                double wLen = Math.Sqrt(wx * wx + wy * wy);
                if (wLen < 1e-4)
                    continue;

                Vec2D candDir = new(wx / wLen, wy / wLen);
                if (!IsDirectionCliffSafe(world, player, candDir, probeDist, useWhiskers, maxWhisker, lockDefs, avoidCrossLiftTriggers: avoidLiftCross, avoidTeleports: avoidLiftCross, allowNarrowCrackBridge: !inCombat))
                    continue;

                double dot = candDir.X * desiredDir.X + candDir.Y * desiredDir.Y;
                if (brakingCliff && dot < 0.05)
                    continue;

                // Small tiebreaker preferring directions not immediately pressing into a solid wall
                Vec2D wallProbeEnd = new(pPos.X + candDir.X * 22.0, pPos.Y + candDir.Y * 22.0);
                double wallBonus = IsRayBlockedBySolidLine(world, player, pPos, wallProbeEnd, pZ, lockDefs) ? 0.0 : 0.06;
                double score = dot + wallBonus;

                if (score > bestScore)
                {
                    bestScore = score;
                    bestDot = dot;
                    bestChoice = k;
                }
            }
        }

        if (bestChoice < 0)
            return;

        // If combat strafe or wall-evade pushed directly toward a cliff, flip its side immediately
        // so subsequent tics strafe/slide smoothly parallel to the elevated walkway!
        if (!brakingCliff && bestDot < 0.25)
        {
            if (inCombat)
                m_strafeDir = -m_strafeDir;
            else if (m_evadeTicks > 0)
                m_evadeDir = -m_evadeDir;
        }

        // During normal waypoint navigation, stand firm rather than walking backwards away from the goal
        if (!brakingCliff && !inCombat && m_evadeTicks == 0 && bestDot < -0.15)
            return;

        int chosenF = WasdFwd[bestChoice];
        int chosenR = WasdRight[bestChoice];
        if (chosenF > 0)
            cmd.Add(TickCommands.Forward);
        else if (chosenF < 0)
            cmd.Add(TickCommands.Backward);
        if (chosenR > 0)
            cmd.Add(TickCommands.Right);
        else if (chosenR < 0)
            cmd.Add(TickCommands.Left);
    }

    private bool IsDirectionCliffSafe(
        WorldBase world,
        Player player,
        Vec2D dir,
        double lookDist,
        bool useWhiskers,
        double maxWhiskerDist,
        Resources.Definitions.Locks.LockDefinitions lockDefs,
        bool avoidCrossLiftTriggers = false,
        bool avoidTeleports = false,
        bool allowNarrowCrackBridge = false)
    {
        Vec2D origin = player.Position.XY;
        double originZ = player.Position.Z;
        if (!IsRayCliffSafe(world, player, origin, originZ, dir, lookDist, lockDefs, avoidCrossLiftTriggers, avoidTeleports, allowNarrowCrackBridge))
            return false;

        if (!useWhiskers)
            return true;

        double whiskerDist = Math.Min(lookDist, maxWhiskerDist);
        Vec2D leftDir = new(dir.X * WhiskerCos - dir.Y * WhiskerSin, dir.X * WhiskerSin + dir.Y * WhiskerCos);
        if (!IsRayCliffSafe(world, player, origin, originZ, leftDir, whiskerDist, lockDefs, avoidCrossLiftTriggers, avoidTeleports, allowNarrowCrackBridge))
            return false;

        Vec2D rightDir = new(dir.X * WhiskerCos + dir.Y * WhiskerSin, -dir.X * WhiskerSin + dir.Y * WhiskerCos);
        return IsRayCliffSafe(world, player, origin, originZ, rightDir, whiskerDist, lockDefs, avoidCrossLiftTriggers, avoidTeleports, allowNarrowCrackBridge);
    }

    private bool IsRayCliffSafe(
        WorldBase world,
        Player player,
        Vec2D origin,
        double originZ,
        Vec2D dir,
        double maxDist,
        Resources.Definitions.Locks.LockDefinitions lockDefs,
        bool avoidCrossLiftTriggers = false,
        bool avoidTeleports = false,
        bool allowNarrowCrackBridge = false)
    {
        double requiredHeight = Math.Max(MinPassClearance, player.Height);
        double prevZ = originZ;
        Vec2D prevPt = origin;
        int prevSecId = world.ToSubsector(origin.X, origin.Y).Sector.Id;

        // During combat strafing, avoid accidentally crossing walk-on lowering-lift triggers
        // (e.g. MAP06 L183 between s17 & s122 or MAP05 sinking lifts) or walk-over teleporters (e.g. MAP03 L525)!
        if ((avoidCrossLiftTriggers || avoidTeleports) &&
            RayCrossesLoweringLiftTrigger(world, origin, new Vec2D(origin.X + dir.X * maxDist, origin.Y + dir.Y * maxDist), originZ, avoidCrossLiftTriggers, avoidTeleports))
        {
            return false;
        }

        for (double d = 8.0; d <= maxDist + 0.1; d += 8.0)
        {
            double dist = Math.Min(d, maxDist);
            Vec2D pt = new(origin.X + dir.X * dist, origin.Y + dir.Y * dist);
            var sec = world.ToSubsector(pt.X, pt.Y).Sector;
            double nextZ = sec.Floor.Z;

            // Step-up wall (>24u) or low solid wall/ceiling blocks forward motion before any drop behind it
            if (nextZ - prevZ > MaxStepUpHeight)
                return true;
            if (sec.Ceiling.Z - nextZ < requiredHeight &&
                sec.ActiveCeilingMove == null &&
                !IsClosedOpenableDoorSector(world, sec, player, requiredHeight, lockDefs, prevPt, prevSecId))
                return true;

            // Step-to-step drop >24u (normal <=24u Doom downward stairs satisfy prevZ - nextZ <= 24!)
            if (prevZ - nextZ > MaxStepUpHeight)
            {
                // A solid wall, player-blocking railing, or solid pillar within < player.Radius past a narrow crack
                // (e.g. an 8u gap before a solid wall/pillar like MAP06 s122->s118) acts as a physical guardrail.
                if (IsRayBlockedBySolidLine(world, player, origin, pt, prevZ, lockDefs) ||
                    IsPointBlockedBySolidWall(world, player, pt, prevZ, player.Radius - 1.0, lockDefs))
                    return true;

                // A narrow <= 20u floor crack (< 1.25 * player.Radius) immediately bridged by deep solid ground
                // (e.g. MAP08's 17u lava crack s79 behind Yellow Door L111 -> wide s80) cannot catch a 32u-wide player,
                // while thin 16u cliff pillars (MAP06 s123 -> -512 chasm), >= 32u gaps, and combat strafing stay protected!
                bool bridgedCrack = false;
                if (allowNarrowCrackBridge)
                {
                    for (double span = 8.0; span <= 16.0; span += 8.0)
                    {
                        Vec2D acrossPt = new(pt.X + dir.X * span, pt.Y + dir.Y * span);
                        if (IsRayBlockedBySolidLine(world, player, pt, acrossPt, prevZ, lockDefs))
                            break;
                        var acrossSec = world.ToSubsector(acrossPt.X, acrossPt.Y).Sector;
                        double acrossZ = acrossSec.Floor.Z;
                        if (acrossZ >= prevZ - MaxStepUpHeight && acrossZ <= prevZ + MaxStepUpHeight &&
                            acrossSec.Ceiling.Z - acrossZ >= requiredHeight)
                        {
                            Vec2D deepPt = new(acrossPt.X + dir.X * 16.0, acrossPt.Y + dir.Y * 16.0);
                            var deepSec = world.ToSubsector(deepPt.X, deepPt.Y).Sector;
                            if (deepSec.Floor.Z >= acrossZ - MaxStepUpHeight &&
                                deepSec.Ceiling.Z - deepSec.Floor.Z >= requiredHeight &&
                                !IsRayBlockedBySolidLine(world, player, acrossPt, deepPt, acrossZ, lockDefs))
                            {
                                prevZ = acrossZ;
                                prevPt = acrossPt;
                                prevSecId = acrossSec.Id;
                                d += span;
                                bridgedCrack = true;
                                break;
                            }
                        }
                    }
                }
                if (bridgedCrack)
                    continue;

                return false;
            }

            prevZ = nextZ;
            prevPt = pt;
            prevSecId = sec.Id;
            if (dist >= maxDist)
                break;
        }

        return true;
    }

    private static bool IsRayCrossingClosedDoor(WorldBase world, Player player, Vec2D start, Vec2D end)
    {
        double minX = Math.Min(start.X, end.X) - 2.0;
        double minY = Math.Min(start.Y, end.Y) - 2.0;
        double maxX = Math.Max(start.X, end.X) + 2.0;
        double maxY = Math.Max(start.Y, end.Y) + 2.0;
        double requiredHeight = Math.Max(MinPassClearance, player.Height);

        var bm = world.Blockmap;
        var it = bm.CreateBoxIteration(minX, minY, maxX, maxY);
        var ray = new Seg2D(start, end);

        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            int rowOff = by * it.Width;
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                ref var block = ref bm.Lines[rowOff + bx];
                int endIdx = block.BlockLineIndex + block.BlockLineCount;
                for (int i = block.BlockLineIndex; i < endIdx; i++)
                {
                    ref var line = ref bm.BlockLines[i];
                    if (line.OneSided || line.BackSector == null)
                        continue;

                    double clearance = Math.Min(line.FrontSector.Ceiling.Z, line.BackSector.Ceiling.Z) -
                                       Math.Max(line.FrontSector.Floor.Z, line.BackSector.Floor.Z);
                    if (clearance >= requiredHeight)
                        continue;

                    if (ray.IntersectionAsLine(line.Segment, out double tA, out double tB) &&
                        tA >= 0.0 && tA <= 1.0 && tB >= 0.0 && tB <= 1.0)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private bool IsRayBlockedBySolidLine(
        WorldBase world,
        Player player,
        Vec2D start,
        Vec2D end,
        double refFloorZ,
        Resources.Definitions.Locks.LockDefinitions lockDefs)
    {
        double minX = Math.Min(start.X, end.X) - 2.0;
        double minY = Math.Min(start.Y, end.Y) - 2.0;
        double maxX = Math.Max(start.X, end.X) + 2.0;
        double maxY = Math.Max(start.Y, end.Y) + 2.0;
        double requiredHeight = Math.Max(MinPassClearance, player.Height);

        var bm = world.Blockmap;
        var it = bm.CreateBoxIteration(minX, minY, maxX, maxY);
        var ray = new Seg2D(start, end);

        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            int rowOff = by * it.Width;
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                ref var block = ref bm.Lines[rowOff + bx];
                int endIdx = block.BlockLineIndex + block.BlockLineCount;
                for (int i = block.BlockLineIndex; i < endIdx; i++)
                {
                    ref var line = ref bm.BlockLines[i];
                    if (!IsBlockLineSolidForNav(in line, player, refFloorZ, requiredHeight, world, lockDefs))
                        continue;

                    if (ray.IntersectionAsLine(line.Segment, out double tA, out double tB) &&
                        tA >= 0.0 && tA <= 1.0 && tB >= 0.0 && tB <= 1.0)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool RayCrossesLoweringLiftTrigger(WorldBase world, Vec2D start, Vec2D end, double refFloorZ, bool checkLifts, bool checkTeleports)
    {
        double minX = Math.Min(start.X, end.X) - 2.0;
        double minY = Math.Min(start.Y, end.Y) - 2.0;
        double maxX = Math.Max(start.X, end.X) + 2.0;
        double maxY = Math.Max(start.Y, end.Y) + 2.0;
        var bm = world.Blockmap;
        var it = bm.CreateBoxIteration(minX, minY, maxX, maxY);
        var ray = new Seg2D(start, end);
        var allLines = world.Lines;

        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            int rowOff = by * it.Width;
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                ref var block = ref bm.Lines[rowOff + bx];
                int endIdx = block.BlockLineIndex + block.BlockLineCount;
                for (int i = block.BlockLineIndex; i < endIdx; i++)
                {
                    ref var bLine = ref bm.BlockLines[i];
                    if (!bLine.HasSpecial || bLine.OneSided || bLine.BackSector == null)
                        continue;
                    if ((uint)bLine.LineId >= (uint)allLines.Count)
                        continue;

                    var line = allLines[bLine.LineId];
                    if (line.Back == null)
                        continue;
                    if (Math.Abs(line.Front.Sector.Floor.Z - refFloorZ) > MaxStepUpHeight ||
                        Math.Abs(line.Back.Sector.Floor.Z - refFloorZ) > MaxStepUpHeight)
                        continue;
                    bool isTeleportCross = checkTeleports && line.Special.IsTeleport() &&
                                           (line.Flags.Activations & (LineActivations.CrossLine | LineActivations.Player)) == (LineActivations.CrossLine | LineActivations.Player) &&
                                           (!line.Activated || line.Flags.Repeat);
                    bool isSinkingLift = checkLifts &&
                                         (IsSinkingLiftTrapEntry(line, line.Front.Sector, line.Back.Sector) ||
                                          IsSinkingLiftTrapEntry(line, line.Back.Sector, line.Front.Sector));
                    if (!isTeleportCross && !isSinkingLift)
                        continue;

                    if (ray.IntersectionAsLine(bLine.Segment, out double tA, out double tB) &&
                        tA >= 0.0 && tA <= 1.0 && tB >= 0.0 && tB <= 1.0)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    // =========================================================================
    // Zero-Allocation 2D Local Grid Detour (Interior Barrier / Pillar Avoidance)
    // =========================================================================

    private static readonly int[] NeighborDx = [1, -1, 0, 0, 1, 1, -1, -1];
    private static readonly int[] NeighborDy = [0, 0, 1, -1, 1, -1, 1, -1];

    private Vec2D ResolveLocalObstacleDetour(WorldBase world, Player player, Vec2D navTarget, Line? triggerLine, bool avoidDropOff = false)
    {
        Vec2D start = player.Position.XY;
        double dist = start.Distance(navTarget);
        if (dist <= 20.0)
        {
            m_localDetour.Clear();
            return navTarget;
        }

        // Fast path: straight segment ahead (capped at 200u, stopping short of trigger line) is clear
        double probeLen = triggerLine != null ? Math.Max(0.0, Math.Min(dist - 24.0, 200.0)) : Math.Min(dist, 200.0);
        Vec2D probeEnd = probeLen < dist
            ? new Vec2D(start.X + (navTarget.X - start.X) * (probeLen / dist), start.Y + (navTarget.Y - start.Y) * (probeLen / dist))
            : navTarget;

        if (probeLen <= 16.0 || IsSegmentClearOfBarriers(world, player, start, probeEnd, player.Position.Z, DirectClearRadius, triggerLine, avoidDropOff))
        {
            m_localDetour.Clear();
            return navTarget;
        }

        // Advance cached local detour if still valid
        while (m_localDetourIndex < m_localDetour.Count &&
               start.DistanceSquared(m_localDetour[m_localDetourIndex]) < 18.0 * 18.0)
        {
            m_localDetourIndex++;
        }

        bool needsReplan = m_localDetourIndex >= m_localDetour.Count ||
                           world.Gametick - m_localDetourTick >= 10 ||
                           m_localDetourTarget.DistanceSquared(navTarget) > 32.0 * 32.0;

        if (needsReplan)
        {
            ComputeLocal2DDetour(world, player, navTarget, triggerLine, avoidDropOff);
            m_localDetourTick = world.Gametick;
            m_localDetourTarget = navTarget;
        }

        if (m_localDetourIndex < m_localDetour.Count)
        {
            // String-pull: skip ahead to the farthest detour node with a clear straight path
            int bestIdx = m_localDetourIndex;
            int maxLook = Math.Min(m_localDetour.Count - 1, m_localDetourIndex + 6);
            for (int i = maxLook; i > m_localDetourIndex; i--)
            {
                if (IsSegmentClearOfBarriers(world, player, start, m_localDetour[i], player.Position.Z, LocalProbeRadius, triggerLine, avoidDropOff))
                {
                    bestIdx = i;
                    break;
                }
            }
            m_localDetourIndex = bestIdx;
            return m_localDetour[m_localDetourIndex];
        }

        return navTarget;
    }

    private void ComputeLocal2DDetour(WorldBase world, Player player, Vec2D navTarget, Line? triggerLine, bool avoidDropOff = false)
    {
        m_localDetour.Clear();
        m_localDetourIndex = 0;

        m_localStamp++;
        if (m_localStamp == int.MaxValue)
        {
            Array.Clear(m_localVisit);
            m_localStamp = 1;
        }

        Vec2D origin = player.Position.XY;
        int startCell = LocalGridHalf * LocalGridSize + LocalGridHalf;
        int goalGx = Math.Clamp(LocalGridHalf + (int)Math.Round((navTarget.X - origin.X) / LocalGridCell), 1, LocalGridSize - 2);
        int goalGy = Math.Clamp(LocalGridHalf + (int)Math.Round((navTarget.Y - origin.Y) / LocalGridCell), 1, LocalGridSize - 2);
        int goalCell = goalGy * LocalGridSize + goalGx;

        var lockDefs = world.ArchiveCollection.Definitions.LockDefinitions;
        double requiredHeight = Math.Max(MinPassClearance, player.Height);

        m_localQueue.Clear();
        m_localVisit[startCell] = m_localStamp;
        m_localParent[startCell] = -1;
        m_localFloorZ[startCell] = player.Position.Z;
        m_localQueue.Enqueue(startCell);

        int bestCell = -1;
        double bestDistSq = double.MaxValue;
        bool reachedGoal = false;

        while (m_localQueue.Count > 0)
        {
            int cur = m_localQueue.Dequeue();
            if (cur == goalCell)
            {
                bestCell = cur;
                reachedGoal = true;
                break;
            }

            int cx = cur % LocalGridSize;
            int cy = cur / LocalGridSize;
            double curX = origin.X + (cx - LocalGridHalf) * LocalGridCell;
            double curY = origin.Y + (cy - LocalGridHalf) * LocalGridCell;
            double curZ = m_localFloorZ[cur];

            if (cur != startCell)
            {
                double dSq = navTarget.DistanceSquared(new Vec2D(curX, curY));
                if (dSq < bestDistSq)
                {
                    bestDistSq = dSq;
                    bestCell = cur;
                }
            }

            for (int d = 0; d < 8; d++)
            {
                int nx = cx + NeighborDx[d];
                int ny = cy + NeighborDy[d];
                if ((uint)nx >= LocalGridSize || (uint)ny >= LocalGridSize)
                    continue;

                int next = ny * LocalGridSize + nx;
                if (m_localVisit[next] == m_localStamp)
                    continue;

                // Prevent diagonal corner clipping through walls
                if (d >= 4)
                {
                    int ox1 = cx + NeighborDx[d];
                    int oy1 = cy;
                    int ox2 = cx;
                    int oy2 = cy + NeighborDy[d];
                    if (m_localVisit[oy1 * LocalGridSize + ox1] != m_localStamp &&
                        m_localVisit[oy2 * LocalGridSize + ox2] != m_localStamp)
                        continue;
                }

                double nextX = origin.X + (nx - LocalGridHalf) * LocalGridCell;
                double nextY = origin.Y + (ny - LocalGridHalf) * LocalGridCell;

                Vec2D curPt = new(curX, curY);
                int curSecId = world.ToSubsector(curX, curY).Sector.Id;
                var nextSec = world.ToSubsector(nextX, nextY).Sector;
                double nextZ = nextSec.Floor.Z;
                if (nextZ - curZ > MaxStepUpHeight)
                    continue;
                if (avoidDropOff && curZ - nextZ > MaxStepUpHeight)
                    continue;

                if (nextSec.Ceiling.Z - nextZ < requiredHeight &&
                    nextSec.ActiveCeilingMove == null &&
                    !IsClosedOpenableDoorSector(world, nextSec, player, requiredHeight, lockDefs, curPt, curSecId))
                    continue;

                if (IsLocalStepBlocked(world, player, new Vec2D(curX, curY), new Vec2D(nextX, nextY),
                        Math.Max(curZ, nextZ), LocalProbeRadius, triggerLine, lockDefs))
                    continue;

                m_localVisit[next] = m_localStamp;
                m_localParent[next] = cur;
                m_localFloorZ[next] = nextZ;
                m_localQueue.Enqueue(next);
            }
        }

        if (bestCell < 0 || (!reachedGoal && bestCell == startCell))
            return;

        // Backtrack cell chain into m_localDetour
        int walk = bestCell;
        while (walk != -1 && walk != startCell)
        {
            int wx = walk % LocalGridSize;
            int wy = walk / LocalGridSize;
            m_localDetour.Add(new Vec2D(
                origin.X + (wx - LocalGridHalf) * LocalGridCell,
                origin.Y + (wy - LocalGridHalf) * LocalGridCell));
            walk = m_localParent[walk];
        }
        m_localDetour.Reverse();
    }

    private static bool IsWalkThroughDoorLineFromSide(Player player, Line line, int fromSecId, Resources.Definitions.Locks.LockDefinitions lockDefs)
    {
        if (line.Back == null ||
            line.Segment.Length() < Math.Max(34.0, player.Radius * 2.1) ||
            !IsOpenableDoorLineFromSide(player, line, fromSecId, lockDefs))
        {
            return false;
        }

        // Reject impassable high pedestals/ledges (>24u step-up) even if they carry a ceiling special
        // (exempt local lowering-floor wall-doors whose floor drops down to srcSec.Floor.Z when opened!)
        if (!IsLocalLoweringFloorDoorLine(line))
        {
            if (fromSecId >= 0)
            {
                var srcSec = line.Front.Sector.Id == fromSecId ? line.Front.Sector : line.Back.Sector;
                var dstSec = line.Front.Sector.Id == fromSecId ? line.Back.Sector : line.Front.Sector;
                if (dstSec.Floor.Z - srcSec.Floor.Z > MaxStepUpHeight)
                    return false;
            }
            else if (line.Back.Sector.Floor.Z - line.Front.Sector.Floor.Z > MaxStepUpHeight)
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsWalkThroughDoorLine(Player player, Line line, Resources.Definitions.Locks.LockDefinitions lockDefs)
    {
        // Only wide (>= 34u) two-sided openable doors can be walked straight through; narrow key-locked bars
        // (e.g. 16u bar rows like MAP02's L111..L126) remain solid until explicitly activated via Use!
        return IsWalkThroughDoorLineFromSide(player, line, -1, lockDefs);
    }

    private static bool IsKeyLockedLine(Line line)
    {
        if (line.LockNumber != ZDoomKeyType.None)
            return true;
        var st = line.Special.LineSpecialType;
        return st == ZDoomLineSpecialType.DoorLockedRaise ||
               (st == ZDoomLineSpecialType.DoorGeneric && line.Args.Arg4 != 0);
    }

    private static bool HasUnopenedLockTarget(WorldBase world, Line line, double requiredHeight)
    {
        if (line.Special.IsCeilingMove())
        {
            if (line.SectorTag != 0)
            {
                var tagged = world.FindBySectorTag(line.SectorTag);
                for (int i = 0; i < tagged.Count; i++)
                {
                    var sec = tagged[i];
                    double restFloorZ = sec.ActiveFloorMove != null
                        ? Math.Max(sec.Floor.Z, sec.ActiveFloorMove.MaxZ)
                        : sec.Floor.Z;
                    if (sec.Ceiling.Z - restFloorZ < requiredHeight && sec.ActiveCeilingMove == null)
                        return true;
                }
                return false;
            }
            if (line.Back != null)
            {
                var b = line.Back.Sector;
                return b.Ceiling.Z - b.Floor.Z < requiredHeight && b.ActiveCeilingMove == null;
            }
        }
        else if (line.SectorTag != 0)
        {
            if (line.Activated)
                return false;
            var tagged = world.FindBySectorTag(line.SectorTag);
            for (int i = 0; i < tagged.Count; i++)
            {
                if (tagged[i].ActiveFloorMove == null && tagged[i].ActiveCeilingMove == null)
                    return true;
            }
            return false;
        }
        return !line.Activated;
    }

    private bool IsClosedOpenableDoorSector(
        WorldBase world,
        Sector sec,
        Player player,
        double requiredHeight,
        Resources.Definitions.Locks.LockDefinitions lockDefs,
        Vec2D? approachPt = null,
        int approachFromSecId = -1)
    {
        // Only a currently-closed sector opened by a wide walk-through door line pointing into it
        // (l.Back.Sector == sec, len >= 34u) is exempted from solid-wall checks. When approachPt is known,
        // one-way UseLine doors (e.g. MAP09 L329 on s101, L97 on s77) are ONLY openable if the approach point
        // lies on the door's geometric front half-plane (handles decorative trim strips like MAP01 s35!),
        // or the approach is already inside sec, or the door's Front sector is already visited in BFS
        // (handles backward jump runways through an already-reachable one-way door like MAP08 L111 s83->s84->s82!).
        if (sec.Ceiling.Z - sec.Floor.Z >= requiredHeight)
            return false;

        var lines = sec.Lines;
        for (int i = 0; i < lines.Length; i++)
        {
            var l = lines[i];
            if (l.Back != null && l.Back.Sector.Id == sec.Id && IsWalkThroughDoorLine(player, l, lockDefs))
            {
                if (approachPt == null || approachFromSecId == sec.Id ||
                    IsOpenableDoorLineFromPoint(player, l, approachPt.Value, lockDefs))
                    return true;

                if (m_currentStamp > 0)
                {
                    Vec2D frontNear = ComputeLineStandPoint(l, l.Front.Sector.Id, offset: 6.0);
                    var nearSs = world.ToSubsector(frontNear.X, frontNear.Y);
                    if (nearSs.Sector.Id == l.Front.Sector.Id &&
                        (uint)nearSs.Id < (uint)m_visitStamp.Length &&
                        m_visitStamp[nearSs.Id] == m_currentStamp)
                        return true;

                    Vec2D frontStand = ComputeLineStandPoint(l, l.Front.Sector.Id, offset: 24.0);
                    var frontSs = world.ToSubsector(frontStand.X, frontStand.Y);
                    if ((uint)frontSs.Id < (uint)m_visitStamp.Length &&
                        m_visitStamp[frontSs.Id] == m_currentStamp &&
                        (frontSs.Sector.Id == l.Front.Sector.Id ||
                         !IsUseRayBlockedByOtherWall(world, frontStand, l.Segment.FromTime(0.5), l)))
                        return true;
                }
            }
        }
        return false;
    }

    private bool IsSegmentClearOfBarriers(
        WorldBase world,
        Player player,
        Vec2D start,
        Vec2D end,
        double startZ,
        double radius,
        Line? allowDoorLine,
        bool avoidDropOff = false)
    {
        double len = start.Distance(end);
        int steps = Math.Max(1, (int)Math.Ceiling(len / LocalGridCell));
        var lockDefs = world.ArchiveCollection.Definitions.LockDefinitions;
        double requiredHeight = Math.Max(MinPassClearance, player.Height);
        Vec2D prev = start;
        double prevZ = startZ;
        int prevSecId = world.ToSubsector(start.X, start.Y).Sector.Id;

        for (int s = 1; s <= steps; s++)
        {
            double t = (double)s / steps;
            Vec2D pt = new(start.X + (end.X - start.X) * t, start.Y + (end.Y - start.Y) * t);
            var sec = world.ToSubsector(pt.X, pt.Y).Sector;
            bool isOpenableClosedDoor = sec.Ceiling.Z - sec.Floor.Z < requiredHeight &&
                                        IsClosedOpenableDoorSector(world, sec, player, requiredHeight, lockDefs, prev, prevSecId);
            if (sec.Floor.Z - prevZ > MaxStepUpHeight && !isOpenableClosedDoor)
                return false;
            if (avoidDropOff && prevZ - sec.Floor.Z > MaxStepUpHeight)
                return false;
            if (sec.Ceiling.Z - sec.Floor.Z < requiredHeight &&
                sec.ActiveCeilingMove == null &&
                !isOpenableClosedDoor)
                return false;
            double stepZ = isOpenableClosedDoor ? prevZ : Math.Max(prevZ, sec.Floor.Z);
            if (IsLocalStepBlocked(world, player, prev, pt, stepZ, radius, allowDoorLine, lockDefs))
                return false;

            prev = pt;
            prevZ = isOpenableClosedDoor ? prevZ : sec.Floor.Z;
            prevSecId = sec.Id;
        }

        return true;
    }

    private bool HasSegmentPlayerClearance(
        WorldBase world,
        Player player,
        in SubsectorSegment seg,
        double refFloorZ,
        Resources.Definitions.Locks.LockDefinitions lockDefs,
        out Vec2D clearPt,
        int fromSecId = -1,
        double partnerFloorZ = double.NaN)
    {
        // Doom's 2*Radius player box cannot squeeze through an exact 32-unit wall slit (needs strictly > 2*Radius)
        double clearRadius = player.Radius + 0.5;
        double dx = seg.End.X - seg.Start.X;
        double dy = seg.End.Y - seg.Start.Y;
        double lenSq = dx * dx + dy * dy;

        Vec2D mid = new((seg.Start.X + seg.End.X) * 0.5, (seg.Start.Y + seg.End.Y) * 0.5);
        if (!IsPointBlockedBySolidWall(world, player, mid, refFloorZ, clearRadius, lockDefs))
        {
            clearPt = mid;
            return true;
        }

        if (lenSq < 8.0 * 8.0)
        {
            clearPt = mid;
            return false;
        }

        // Short segments (<= 64u): test quarter-points (handles 64u doorways split by BSP and 16u corner floor pads like
        // MAP04 s78 where mid sits 16u from a corner wall while q1/q3 lies 20u out in the room;
        // true <=32u wall slits still fail at mid, q1, and q3 alike!)
        if (lenSq <= 64.0 * 64.0)
        {
            Vec2D q1 = new(seg.Start.X + dx * 0.25, seg.Start.Y + dy * 0.25);
            if (!IsPointBlockedBySolidWall(world, player, q1, refFloorZ, clearRadius, lockDefs))
            {
                clearPt = q1;
                return true;
            }

            Vec2D q3 = new(seg.Start.X + dx * 0.75, seg.Start.Y + dy * 0.75);
            if (!IsPointBlockedBySolidWall(world, player, q3, refFloorZ, clearRadius, lockDefs))
            {
                clearPt = q3;
                return true;
            }

            clearPt = mid;
            return false;
        }

        // Long partially-obstructed portals (> 64u, e.g. MAP06's 576u L179 whose middle 448u is backed by 8u-away
        // raised stairs L171..L174 while its 64u East end opens cleanly into hallway s141!):
        // scan center-outward every 28u plus explicit 24u end-openings, preferring a clear point whose 20u step
        // into partnerSec is also unobstructed (avoids dead-end step pockets like West L179!).
        double len = Math.Sqrt(lenSq);
        Vec2D outDir = fromSecId >= 0 ? ComputeOutwardSegNormal(world, in seg, fromSecId, mid) : Vec2D.Zero;
        bool checkPartnerStep = (outDir.X != 0 || outDir.Y != 0) && !double.IsNaN(partnerFloorZ);
        double inset = Math.Min(20.0, len * 0.2);
        double halfSpan = Math.Max(0.0, len * 0.5 - inset);
        int halfSteps = Math.Max(1, (int)Math.Ceiling(halfSpan / 28.0));

        bool foundFallback = false;
        Vec2D fallbackPt = mid;

        for (int step = 1; step <= halfSteps + 1; step++)
        {
            double offsetFromCenter = step <= halfSteps
                ? Math.Min(halfSpan, step * 28.0)
                : Math.Max(0.0, len * 0.5 - 24.0);
            for (int dirSign = -1; dirSign <= 1; dirSign += 2)
            {
                double along = len * 0.5 + dirSign * offsetFromCenter;
                if (along < inset - 0.1 || along > len - inset + 0.1)
                    continue;
                double t = along / len;
                Vec2D cand = new(seg.Start.X + dx * t, seg.Start.Y + dy * t);
                if (IsPointBlockedBySolidWall(world, player, cand, refFloorZ, clearRadius, lockDefs))
                    continue;

                if (!checkPartnerStep)
                {
                    clearPt = cand;
                    return true;
                }

                Vec2D stepIntoPartner = new(cand.X + outDir.X * 20.0, cand.Y + outDir.Y * 20.0);
                if (!IsPointBlockedBySolidWall(world, player, stepIntoPartner, partnerFloorZ, clearRadius, lockDefs))
                {
                    clearPt = cand;
                    return true;
                }

                if (!foundFallback)
                {
                    foundFallback = true;
                    fallbackPt = cand;
                }
            }
        }

        clearPt = fallbackPt;
        return foundFallback;
    }

    private bool HasSubsectorTransitClearance(
        WorldBase world,
        Player player,
        Vec2D a,
        Vec2D b,
        Vec2D interiorHint,
        double refFloorZ,
        double clearRadius,
        Resources.Definitions.Locks.LockDefinitions lockDefs)
    {
        double len = a.Distance(b);
        if (len <= 12.0)
            return true;

        int steps = Math.Max(2, (int)Math.Ceiling(len / 12.0));
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        for (int s = 1; s < steps; s++)
        {
            double t = (double)s / steps;
            Vec2D pt = new(a.X + dx * t, a.Y + dy * t);
            if (!CanRelaxPointClearOfSolidWalls(world, player, pt, interiorHint, refFloorZ, clearRadius, lockDefs))
                return false;
        }
        return true;
    }

    /// <summary>
    /// 2-iteration Minkowski-sum pinch detector: passes wide corners/wall-hugging triangles and collinear
    /// boundary portals (relaxing inward toward the convex subsector centroid when a chord grazes a wall at d=0),
    /// while still rejecting any &lt;= 2*Radius wall pinch (e.g. exact-32u slits).
    /// </summary>
    private bool CanRelaxPointClearOfSolidWalls(
        WorldBase world,
        Player player,
        Vec2D origin,
        Vec2D interiorHint,
        double refFloorZ,
        double radius,
        Resources.Definitions.Locks.LockDefinitions lockDefs)
    {
        Vec2D pt = origin;
        double radSq = radius * radius;
        double requiredHeight = Math.Max(MinPassClearance, player.Height);
        var bm = world.Blockmap;

        for (int iter = 0; iter < 3; iter++)
        {
            double minDistSq = radSq;
            Vec2D closestWallPt = Vec2D.Zero;
            Seg2D closestWallSeg = default;
            bool hit = false;

            var it = bm.CreateBoxIteration(pt.X, pt.Y, radius);
            for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
            {
                int rowOff = by * it.Width;
                for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
                {
                    ref var block = ref bm.Lines[rowOff + bx];
                    int endIdx = block.BlockLineIndex + block.BlockLineCount;
                    for (int i = block.BlockLineIndex; i < endIdx; i++)
                    {
                        ref var line = ref bm.BlockLines[i];
                        if (!IsBlockLineSolidForNav(in line, player, refFloorZ, requiredHeight, world, lockDefs))
                            continue;

                        Vec2D cp = ClosestPointOnSegment(pt, line.Segment);
                        double dSq = pt.DistanceSquared(cp);
                        if (dSq < minDistSq)
                        {
                            minDistSq = dSq;
                            closestWallPt = cp;
                            closestWallSeg = line.Segment;
                            hit = true;
                        }
                    }
                }
            }

            if (!hit)
            {
                if (iter > 0)
                {
                    var sec = world.ToSubsector(pt.X, pt.Y).Sector;
                    if (sec.Floor.Z > refFloorZ + MaxStepUpHeight)
                        return false;
                    if (sec.Ceiling.Z - sec.Floor.Z < requiredHeight &&
                        sec.ActiveCeilingMove == null &&
                        !IsClosedOpenableDoorSector(world, sec, player, requiredHeight, lockDefs))
                        return false;
                }
                return true;
            }

            if (iter == 2)
                return false;

            double dx = pt.X - closestWallPt.X;
            double dy = pt.Y - closestWallPt.Y;
            double d = Math.Sqrt(dx * dx + dy * dy);
            double pushDirX, pushDirY;
            if (d < 1e-4)
            {
                // Chord between two collinear portals on the same convex subsector grazed a boundary wall at d == 0
                // (e.g. MAP15 s139 along y=-2624 toward Yellow Door L1621): push orthogonally into the subsector interior!
                double toInX = interiorHint.X - pt.X;
                double toInY = interiorHint.Y - pt.Y;
                double wDx = closestWallSeg.Delta.X;
                double wDy = closestWallSeg.Delta.Y;
                double wLen = Math.Sqrt(wDx * wDx + wDy * wDy);
                if (wLen >= 1e-4)
                {
                    double nx = -wDy / wLen;
                    double ny = wDx / wLen;
                    double dot = nx * toInX + ny * toInY;
                    if (Math.Abs(dot) >= 1e-4)
                    {
                        if (dot < 0.0)
                        {
                            nx = -nx;
                            ny = -ny;
                        }
                        pushDirX = nx;
                        pushDirY = ny;
                    }
                    else
                    {
                        double inLen = Math.Sqrt(toInX * toInX + toInY * toInY);
                        if (inLen < 1e-4)
                            return false;
                        pushDirX = toInX / inLen;
                        pushDirY = toInY / inLen;
                    }
                }
                else
                {
                    double inLen = Math.Sqrt(toInX * toInX + toInY * toInY);
                    if (inLen < 1e-4)
                        return false;
                    pushDirX = toInX / inLen;
                    pushDirY = toInY / inLen;
                }
            }
            else
            {
                pushDirX = dx / d;
                pushDirY = dy / d;
            }

            double push = (radius + 0.1) - d;
            pt = new Vec2D(pt.X + pushDirX * push, pt.Y + pushDirY * push);

            if (pt.DistanceSquared(origin) > 22.0 * 22.0)
                return false;
        }

        return false;
    }

    private static Vec2D ClosestPointOnSegment(Vec2D p, in Seg2D seg)
    {
        double dx = seg.Delta.X;
        double dy = seg.Delta.Y;
        double lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-6)
            return seg.Start;

        double t = Math.Clamp(((p.X - seg.Start.X) * dx + (p.Y - seg.Start.Y) * dy) / lenSq, 0.0, 1.0);
        return new Vec2D(seg.Start.X + dx * t, seg.Start.Y + dy * t);
    }

    private bool IsPointBlockedBySolidWall(
        WorldBase world,
        Player player,
        Vec2D pt,
        double refFloorZ,
        double radius,
        Resources.Definitions.Locks.LockDefinitions lockDefs)
    {
        double radSq = radius * radius;
        double requiredHeight = Math.Max(MinPassClearance, player.Height);
        int ptSecId = world.ToSubsector(pt.X, pt.Y).Sector.Id;
        var bm = world.Blockmap;
        var it = bm.CreateBoxIteration(pt.X, pt.Y, radius);

        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            int rowOff = by * it.Width;
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                ref var block = ref bm.Lines[rowOff + bx];
                int endIdx = block.BlockLineIndex + block.BlockLineCount;
                for (int i = block.BlockLineIndex; i < endIdx; i++)
                {
                    ref var line = ref bm.BlockLines[i];
                    if (!IsBlockLineSolidForNav(in line, player, refFloorZ, requiredHeight, world, lockDefs, pt, ptSecId))
                        continue;

                    if (DistSqPointToSegment(pt, line.Segment) < radSq)
                        return true;
                }
            }
        }

        return false;
    }

    private bool IsLocalStepBlocked(
        WorldBase world,
        Player player,
        Vec2D p0,
        Vec2D p1,
        double refFloorZ,
        double radius,
        Line? allowDoorLine,
        Resources.Definitions.Locks.LockDefinitions lockDefs)
    {
        double minX = Math.Min(p0.X, p1.X) - radius;
        double minY = Math.Min(p0.Y, p1.Y) - radius;
        double maxX = Math.Max(p0.X, p1.X) + radius;
        double maxY = Math.Max(p0.Y, p1.Y) + radius;
        double radSq = radius * radius;
        double requiredHeight = Math.Max(MinPassClearance, player.Height);
        int p0SecId = world.ToSubsector(p0.X, p0.Y).Sector.Id;

        var bm = world.Blockmap;
        var it = bm.CreateBoxIteration(minX, minY, maxX, maxY);
        var stepSeg = new Seg2D(p0, p1);

        for (int by = it.BlockStartY; by <= it.BlockEndY; by++)
        {
            int rowOff = by * it.Width;
            for (int bx = it.BlockStartX; bx <= it.BlockEndX; bx++)
            {
                ref var block = ref bm.Lines[rowOff + bx];
                int endIdx = block.BlockLineIndex + block.BlockLineCount;
                for (int i = block.BlockLineIndex; i < endIdx; i++)
                {
                    ref var line = ref bm.BlockLines[i];
                    if (allowDoorLine != null && line.LineId == allowDoorLine.Id)
                        continue;

                    if (!IsBlockLineSolidForNav(in line, player, refFloorZ, requiredHeight, world, lockDefs, p0, p0SecId))
                        continue;

                    if (DistSqPointToSegment(p1, line.Segment) < radSq)
                        return true;

                    if (stepSeg.IntersectionAsLine(line.Segment, out double tA, out double tB) &&
                        tA >= 0.0 && tA <= 1.0 && tB >= 0.0 && tB <= 1.0)
                        return true;
                }
            }
        }

        return false;
    }

    private bool IsBlockLineSolidForNav(
        in BlockLine line,
        Player player,
        double refFloorZ,
        double requiredHeight,
        WorldBase world,
        Resources.Definitions.Locks.LockDefinitions lockDefs,
        Vec2D? approachPt = null,
        int approachFromSecId = -1)
    {
        if (line.OneSided || line.BackSector == null)
            return true;

        if (line.BlockFlags.Players || line.BlockFlags.Everything ||
            line.BlockFlags.PlayersMbf21 || line.BlockFlags.LegacyImpassible)
            return true;

        if (line.HasSpecial && (uint)line.LineId < (uint)world.Lines.Count)
        {
            var worldLine = world.Lines[line.LineId];
            if (worldLine.Back != null && worldLine.Segment.Length() >= Math.Max(34.0, player.Radius * 2.1) &&
                (approachPt == null
                    ? IsOpenableDoorLine(player, worldLine, lockDefs)
                    : IsOpenableDoorLineFromPoint(player, worldLine, approachPt.Value, lockDefs)))
                return false;
        }

        var front = line.FrontSector;
        var back = line.BackSector;
        double stepDelta = Math.Abs(front.Floor.Z - back.Floor.Z);
        if (stepDelta > MaxStepUpHeight &&
            (front.Floor.Z > refFloorZ + MaxStepUpHeight || back.Floor.Z > refFloorZ + MaxStepUpHeight) &&
            !IsClosedOpenableDoorSector(world, front, player, requiredHeight, lockDefs, approachPt, approachFromSecId) &&
            !IsClosedOpenableDoorSector(world, back, player, requiredHeight, lockDefs, approachPt, approachFromSecId))
            return true;

        double openingCeil = Math.Min(front.Ceiling.Z, back.Ceiling.Z);
        double openingFloor = Math.Max(refFloorZ, Math.Max(front.Floor.Z, back.Floor.Z));
        if (openingCeil - openingFloor < requiredHeight &&
            front.ActiveCeilingMove == null && back.ActiveCeilingMove == null &&
            !IsClosedOpenableDoorSector(world, front, player, requiredHeight, lockDefs, approachPt, approachFromSecId) &&
            !IsClosedOpenableDoorSector(world, back, player, requiredHeight, lockDefs, approachPt, approachFromSecId))
            return true;

        return false;
    }

    private static Vec2D ClosestPointOnSegmentInset(Vec2D p, in Seg2D seg)
    {
        double dx = seg.Delta.X;
        double dy = seg.Delta.Y;
        double lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-6)
            return seg.Start;

        double len = Math.Sqrt(lenSq);
        double insetT = Math.Min(16.0 / len, 0.45);
        double t = ((p.X - seg.Start.X) * dx + (p.Y - seg.Start.Y) * dy) / lenSq;
        t = Math.Clamp(t, insetT, 1.0 - insetT);
        return new Vec2D(seg.Start.X + dx * t, seg.Start.Y + dy * t);
    }

    private static double DistSqPointToSegment(Vec2D p, in Seg2D seg)
    {
        double dx = seg.Delta.X;
        double dy = seg.Delta.Y;
        double lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-6)
            return p.DistanceSquared(seg.Start);

        double t = ((p.X - seg.Start.X) * dx + (p.Y - seg.Start.Y) * dy) / lenSq;
        t = Math.Clamp(t, 0.0, 1.0);
        double cx = seg.Start.X + dx * t;
        double cy = seg.Start.Y + dy * t;
        double ox = p.X - cx;
        double oy = p.Y - cy;
        return ox * ox + oy * oy;
    }

    // =========================================================================
    // Native 35 Hz <-> Gemini Assist Bridge (Zero Reflection, AOT/Trimmer Safe)
    // =========================================================================

    private void ClearAssistDirective()
    {
        m_assistTicksRemaining = 0;
        m_assistIsGoto = false;
        m_assistGotoUseOnArrive = false;
        m_assistGotoJumpOnEdge = false;
        m_assistHasPitch = false;
        m_assistForward = 0;
        m_assistStrafe = 0;
        m_assistJump = false;
        m_assistUse = false;
        m_assistFire = false;
        m_assistAllowCombatInterrupt = true;
    }

    private void ResetMacroProgress(WorldBase world, Player player)
    {
        m_progressAnchorPos = player.Position.XY;
        m_progressAnchorTick = world.Gametick;
        m_lastMeaningfulProgressTick = world.Gametick;
        m_lastObservedKills = world.LevelStats.KillCount;
        m_lastObservedKeys = CountOwnedKeys(player);
        StuckSeconds = 0.0;
    }

    private static int CountOwnedKeys(Player player)
    {
        int count = 0;
        var items = player.Inventory.GetInventoryItems();
        for (int i = 0; i < items.Count; i++)
        {
            if (items[i].Amount > 0 && items[i].Definition.IsType(Inventory.KeyClassName))
                count++;
        }
        return count;
    }

    private int m_lastExitGoalLineId = -1;
    private double m_bestExitGoalDistSq = double.MaxValue;
    private int m_bestExitRemainingWps = int.MaxValue;

    private void UpdateMacroProgressAndMode(WorldBase world, Player player, bool inCombat, bool waitingForDoor, bool hasPath)
    {
        int keys = CountOwnedKeys(player);
        int kills = world.LevelStats.KillCount;

        bool makingExitCommuteProgress = false;
        if (hasPath && m_currentGoalType == "exit" && m_currentGoalLineId != -1)
        {
            double exitDistSq = player.Position.XY.DistanceSquared(m_currentGoalPos);
            int remWps = Math.Max(0, m_path.Count - m_pathIndex);
            if (m_currentGoalLineId != m_lastExitGoalLineId)
            {
                m_lastExitGoalLineId = m_currentGoalLineId;
                m_bestExitGoalDistSq = exitDistSq;
                m_bestExitRemainingWps = remWps;
                makingExitCommuteProgress = true;
            }
            else if (exitDistSq < m_bestExitGoalDistSq - 48.0 * 48.0 || remWps < m_bestExitRemainingWps)
            {
                if (exitDistSq < m_bestExitGoalDistSq)
                    m_bestExitGoalDistSq = exitDistSq;
                if (remWps < m_bestExitRemainingWps)
                    m_bestExitRemainingWps = remWps;
                makingExitCommuteProgress = true;
            }
        }
        else
        {
            m_lastExitGoalLineId = -1;
            m_bestExitGoalDistSq = double.MaxValue;
            m_bestExitRemainingWps = int.MaxValue;
        }

        bool activeDamagingCombat = inCombat && world.Gametick - m_lastCombatDamageTick < 90;
        if (m_lastMeaningfulProgressTick < 0 || activeDamagingCombat || makingExitCommuteProgress ||
            kills != m_lastObservedKills || keys != m_lastObservedKeys)
            m_lastMeaningfulProgressTick = world.Gametick;

        bool productiveCombat = inCombat && (activeDamagingCombat || m_currentAimSolution.HasClearShot);
        if (m_progressAnchorTick < 0 ||
            productiveCombat ||
            waitingForDoor ||
            kills != m_lastObservedKills ||
            keys != m_lastObservedKeys ||
            player.Position.XY.DistanceSquared(m_progressAnchorPos) > 96.0 * 96.0)
        {
            m_progressAnchorPos = player.Position.XY;
            m_progressAnchorTick = world.Gametick;
            m_lastObservedKills = kills;
            m_lastObservedKeys = keys;
            StuckSeconds = 0.0;
        }
        else
        {
            StuckSeconds = Math.Max(0.0, (world.Gametick - m_progressAnchorTick) / 35.0);
        }

        // Detect true zero-progress hall-pacing loops (moving back & forth > 96u inside already-visited rooms
        // with zero ever-new subsectors, kills, or keys) WITHOUT false-triggering during legitimate cross-map
        // commutes along a valid BFS path toward a concrete key/bridge-switch/exit/timed-door objective!
        double noNewAreaSec = Math.Max(0.0, (world.Gametick - m_lastMeaningfulProgressTick) / 35.0);
        bool concreteGoalCommute = hasPath &&
                                   m_currentGoalType is "key" or "key_lowering" or "key_switch" or "key_cross"
                                       or "key_shoot" or "key_bar" or "exit" or "switch" or "cross_trigger"
                                       or "door" or "monster" or "assist_goto" or "timed_door" or "waiting_floor";
        double pacingThresholdSec = concreteGoalCommute ? 20.0 : 8.0;
        if (!inCombat && !waitingForDoor && m_currentGoalType != "timed_door" && noNewAreaSec >= pacingThresholdSec)
            StuckSeconds = Math.Max(StuckSeconds, noNewAreaSec - (pacingThresholdSec - 4.0));

        if (inCombat)
            m_currentMode = "combat";
        else if (waitingForDoor)
            m_currentMode = "waiting_door";
        else if (!hasPath)
            m_currentMode = "no_path";
        else if (StuckSeconds >= 3.0)
            m_currentMode = "stuck";
        else
            m_currentMode = "navigating";
    }

    private void ExecuteAssistDirective(WorldBase world, Player player, TickCommand cmd, Vec2D dodgeVec)
    {
        m_assistTicksRemaining--;
        if (m_assistTicksRemaining < 0)
            m_assistTicksRemaining = 0;

        if (m_assistIsGoto)
        {
            Vec2D toGoal = m_assistGotoPos - player.Position.XY;
            double dist = toGoal.Length();
            if (dist <= 32.0)
            {
                if (m_assistGotoUseOnArrive)
                {
                    cmd.Add(TickCommands.Use);
                    m_lastUseTick = world.Gametick;
                }
                ClearAssistDirective();
                m_replanCooldown = 0;
                return;
            }

            double desiredYaw = Math.Atan2(toGoal.Y, toGoal.X);
            double yawDiff = NormalizeAngle(desiredYaw - player.AngleRadians);
            cmd.MouseAngle = Math.Clamp(yawDiff, -MaxYawStep, MaxYawStep);
            cmd.MousePitch = Math.Clamp(-player.PitchRadians, -MaxPitchStep * 0.5, MaxPitchStep * 0.5);

            Vec2D dir = (dodgeVec.X != 0 || dodgeVec.Y != 0)
                ? dodgeVec
                : new Vec2D(toGoal.X / dist, toGoal.Y / dist);

            // Auto sprint-jump across floor drop-off gaps when jumpOnEdge is requested
            if (m_assistGotoJumpOnEdge && dist > 36.0 && Math.Abs(yawDiff) < 0.35)
            {
                Vec2D ahead = new(player.Position.X + dir.X * 28.0, player.Position.Y + dir.Y * 28.0);
                var aheadSec = world.ToSubsector(ahead.X, ahead.Y).Sector;
                if (player.Position.Z - aheadSec.Floor.Z > MaxStepUpHeight)
                    cmd.Add(TickCommands.Jump);
            }

            ApplyWorldMoveDir(player, cmd, dir);
            if (m_assistUse && world.Gametick - m_lastUseTick >= 6)
            {
                cmd.Add(TickCommands.Use);
                m_lastUseTick = world.Gametick;
            }
            return;
        }

        // Direct 35 Hz maneuver override (smooth turn, walk/strafe, optional jump/use/fire)
        double yawErr = NormalizeAngle(m_assistTargetYaw - player.AngleRadians);
        cmd.MouseAngle = Math.Clamp(yawErr, -MaxYawStep, MaxYawStep);
        if (m_assistHasPitch)
        {
            double pitchErr = m_assistTargetPitch - player.PitchRadians;
            cmd.MousePitch = Math.Clamp(pitchErr, -MaxPitchStep, MaxPitchStep);
        }
        else
        {
            cmd.MousePitch = Math.Clamp(-player.PitchRadians, -MaxPitchStep * 0.5, MaxPitchStep * 0.5);
        }

        // Wait until mostly aligned before sprinting/jumping/shooting for crisp accuracy
        bool aligned = Math.Abs(yawErr) < 0.35;
        if (aligned || (!m_assistJump && !m_assistFire))
        {
            if (m_assistForward > 0.2)
                cmd.Add(TickCommands.Forward);
            else if (m_assistForward < -0.2)
                cmd.Add(TickCommands.Backward);

            if (m_assistStrafe > 0.2)
                cmd.Add(TickCommands.Right);
            else if (m_assistStrafe < -0.2)
                cmd.Add(TickCommands.Left);
        }

        if (m_assistJump && aligned && (m_assistTicksRemaining % 6) == 0)
            cmd.Add(TickCommands.Jump);

        if (m_assistUse && world.Gametick - m_lastUseTick >= 6)
        {
            cmd.Add(TickCommands.Use);
            m_lastUseTick = world.Gametick;
        }

        if (m_assistFire && Math.Abs(yawErr) < AimFireToleranceYaw)
        {
            bool semiAuto = IsSemiAutoWeapon(player.Weapon);
            if (!semiAuto || (world.Gametick & 1) == 0)
                cmd.Add(TickCommands.Attack);
        }

        if (m_assistTicksRemaining <= 0)
        {
            ClearAssistDirective();
            m_replanCooldown = 0;
        }
    }

    private static void ApplyWorldMoveDir(Player player, TickCommand cmd, Vec2D moveGoalDir)
    {
        double effectiveYaw = player.AngleRadians + cmd.MouseAngle;
        double cosA = Math.Cos(effectiveYaw);
        double sinA = Math.Sin(effectiveYaw);
        double fwdDot = moveGoalDir.X * cosA + moveGoalDir.Y * sinA;
        double rightDot = moveGoalDir.X * sinA - moveGoalDir.Y * cosA;

        if (fwdDot > 0.25)
            cmd.Add(TickCommands.Forward);
        else if (fwdDot < -0.25)
            cmd.Add(TickCommands.Backward);

        if (rightDot > 0.25)
            cmd.Add(TickCommands.Right);
        else if (rightDot < -0.25)
            cmd.Add(TickCommands.Left);
    }

    private void MaybeUpdateAssistBridge(WorldBase world, Player player, bool forceTelemetry)
    {
        if (string.IsNullOrWhiteSpace(AssistDirectory))
            return;

        bool hasNewSave = m_lastSaveNotification != null && !ReferenceEquals(m_lastSaveNotification, m_exportedSaveNotification);
        bool urgent = forceTelemetry || hasNewSave ||
                      ((m_currentMode == "stuck" || m_currentMode == "no_path") && world.Gametick - m_lastTelemetryTick >= 10);

        if (urgent || world.Gametick - m_lastTelemetryTick >= 18)
        {
            m_lastTelemetryTick = world.Gametick;
            WriteAssistTelemetry(world, player);
        }
    }

    private void PollAssistCommand(WorldBase world, Player player)
    {
        if (string.IsNullOrWhiteSpace(AssistDirectory))
            return;

        string cmdPath = Path.Combine(AssistDirectory, "bot_cmd.json");
        if (!File.Exists(cmdPath))
            return;

        byte[] raw;
        try
        {
            raw = File.ReadAllBytes(cmdPath);
            File.Delete(cmdPath);
        }
        catch (IOException)
        {
            return;
        }
        catch (UnauthorizedAccessException)
        {
            return;
        }

        if (raw.Length == 0)
            return;

        try
        {
            using var doc = JsonDocument.Parse(raw);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            int seq = root.TryGetProperty("seq", out var seqEl) && seqEl.TryGetInt32(out int s) ? s : (m_lastAssistSeq + 1);
            if (seq <= m_lastAssistSeq)
                return;
            m_lastAssistSeq = seq;

            string action = root.TryGetProperty("action", out var actEl) && actEl.ValueKind == JsonValueKind.String
                ? (actEl.GetString() ?? "override_move")
                : "override_move";

            int dur = root.TryGetProperty("durationTicks", out var durEl) && durEl.TryGetInt32(out int dt)
                ? Math.Clamp(dt, 5, 175)
                : 35;

            if (action.Equals("clear", StringComparison.OrdinalIgnoreCase))
            {
                ClearAssistDirective();
                ClearAssistNavCommitment();
                m_replanCooldown = 0;
                return;
            }

            if (action.Equals("avoid_goal", StringComparison.OrdinalIgnoreCase))
            {
                ClearAssistDirective();
                ClearAssistNavCommitment();
                RecordStuckAvoidance(world, player, addStuckZone: true, deferSeconds: 60);
                if (root.TryGetProperty("lineId", out var skipLineEl) && skipLineEl.TryGetInt32(out int lid))
                    m_skipLineUntilTick[lid] = world.Gametick + 35 * 60;
                m_evadeDir = -m_evadeDir;
                m_evadeTicks = 18;
                m_replanCooldown = 0;
                ResetMacroProgress(world, player);
                return;
            }

            if (action.Equals("goto", StringComparison.OrdinalIgnoreCase) &&
                root.TryGetProperty("x", out var xEl) && xEl.TryGetDouble(out double gx) &&
                root.TryGetProperty("y", out var yEl) && yEl.TryGetDouble(out double gy))
            {
                bool jumpOnEdge = GetJsonBool(root, "jumpOnEdge", defaultValue: false);
                bool useOnArrive = GetJsonBool(root, "useOnArrive", defaultValue: false);
                bool deferOld = GetJsonBool(root, "deferCurrentGoal", defaultValue: true);
                Line? targetLine = null;
                if (root.TryGetProperty("targetLineId", out var tlEl) && tlEl.TryGetInt32(out int tlId) &&
                    (uint)tlId < (uint)world.Lines.Count)
                {
                    targetLine = world.Lines[tlId];
                }
                else if (useOnArrive)
                {
                    // Auto-bind to the nearest active/openable UseLine special (exit/switch/door) within 56u of (gx, gy)
                    // while skipping already-spent switches and already-open doors (e.g. open Blue Door L446 sitting 4u
                    // in front of alcove switch L455's stand point (292, 1888)!). Prefer exact stand-point matches!
                    Vec2D reqPt = new(gx, gy);
                    double bestScore = 56.0 * 56.0;
                    double requiredHeight = Math.Max(MinPassClearance, player.Height);
                    var lockDefs = world.ArchiveCollection.Definitions.LockDefinitions;
                    var lines = world.Lines;
                    for (int li = 0; li < lines.Count; li++)
                    {
                        var l = lines[li];
                        if (!l.HasSpecial || (l.Flags.Activations & LineActivations.UseLine) == 0)
                            continue;
                        bool isExitLine = l.Special.IsExitSpecial();
                        if (!isExitLine && !l.Special.IsSectorMove())
                            continue;
                        if (!isExitLine)
                        {
                            if (l.Activated && !l.Flags.Repeat)
                                continue;
                            if (l.Special.IsCeilingMove() && !HasUnopenedLockTarget(world, l, requiredHeight))
                                continue;
                            if (!l.Special.CanActivate(player, l, ActivationContext.UseLine, lockDefs, out _))
                                continue;
                        }
                        double segSq = DistSqPointToSegment(reqPt, l.Segment);
                        Vec2D standPt = ComputeLineStandPoint(l, l.Front.Sector.Id, offset: 28.0);
                        double standSq = reqPt.DistanceSquared(standPt);
                        double score = Math.Min(segSq, standSq);
                        if (score < bestScore)
                        {
                            bestScore = score;
                            targetLine = l;
                        }
                    }
                }

                if (deferOld)
                {
                    // Only blacklist the player's current spot as an avoidZone for non-line corridor reroutes;
                    // when navigating to an explicit exit/switch/door line, deferring the old goal without
                    // walling off the player's corridor guarantees Pass 1 can walk cleanly toward targetLine!
                    bool leaveSpot = targetLine == null &&
                                     player.Position.XY.DistanceSquared(new Vec2D(gx, gy)) > 96.0 * 96.0;
                    RecordStuckAvoidance(world, player, addStuckZone: leaveSpot, deferSeconds: 60);
                }

                // Never let a stale local skip timer block Gemini's explicit target line!
                if (targetLine != null)
                {
                    m_skipLineUntilTick.Remove(targetLine.Id);
                    if (targetLine.SectorTag != 0)
                    {
                        var lines = world.Lines;
                        for (int li = 0; li < lines.Count; li++)
                        {
                            if (lines[li].SectorTag == targetLine.SectorTag)
                                m_skipLineUntilTick.Remove(lines[li].Id);
                        }
                    }
                }

                ClearAssistDirective();
                ClearAssistNavCommitment();

                if (jumpOnEdge)
                {
                    // Direct gap-jump maneuver (sprints across pit and auto-jumps off ledge)
                    m_assistIsGoto = true;
                    m_assistGotoPos = new Vec2D(gx, gy);
                    m_assistTicksRemaining = Math.Clamp(dur, 25, 245);
                    m_assistGotoUseOnArrive = useOnArrive;
                    m_assistGotoJumpOnEdge = true;
                    m_assistUse = GetJsonBool(root, "use", defaultValue: false);
                    m_assistAllowCombatInterrupt = GetJsonBool(root, "allowCombatInterrupt", defaultValue: true);
                    m_currentGoalType = "assist_goto";
                    m_currentGoalPos = m_assistGotoPos;
                }
                else
                {
                    // Full Subsector-BFS + 2D detour pathfound navigation all the way to Gemini's door/switch/exit/room!
                    // Timer pauses automatically during combat & door waits, and scales with straight-line distance for
                    // explicit line targets so multi-room routes never expire 1 second before pressing the final switch!
                    Vec2D navGoalPos = targetLine != null
                        ? ComputeLineStandPoint(targetLine, targetLine.Front.Sector.Id, offset: 28.0)
                        : new Vec2D(gx, gy);
                    int requestedDur = root.TryGetProperty("durationTicks", out var navDurEl) && navDurEl.TryGetInt32(out int ndt)
                        ? ndt
                        : 420;
                    int minDistDur = targetLine != null ? (int)(player.Position.XY.Distance(navGoalPos) * 0.9) : 0;
                    int navDur = Math.Clamp(Math.Max(requestedDur, minDistDur), 245, 700);
                    m_assistNavGoalActive = true;
                    m_assistNavGoalPos = navGoalPos;
                    m_assistNavGoalLine = targetLine;
                    m_assistNavGoalUseOnArrive = useOnArrive || targetLine != null;
                    m_assistNavGoalUntilTick = world.Gametick + navDur;
                    if (targetLine == null)
                    {
                        Vec2D toTarget = m_assistNavGoalPos - player.Position.XY;
                        double len = toTarget.Length();
                        if (len > 1.0)
                        {
                            m_assistPreferredDir = new Vec2D(toTarget.X / len, toTarget.Y / len);
                            m_assistPreferredUntilTick = world.Gametick + navDur + 35 * 10;
                        }
                    }
                    m_replanCooldown = 0;
                    m_localDetour.Clear();
                }

                ResetMacroProgress(world, player);
                return;
            }

            // Default: "override_move" or "face_and_shoot"
            bool faceAndShoot = action.Equals("face_and_shoot", StringComparison.OrdinalIgnoreCase);
            bool useAtSpot = GetJsonBool(root, "use", defaultValue: false);
            bool deferPrev = GetJsonBool(root, "deferCurrentGoal", defaultValue: !faceAndShoot && !useAtSpot);
            if (deferPrev)
            {
                // Blacklist the stuck spot & old failing goal for 60 non-combat seconds!
                RecordStuckAvoidance(world, player, addStuckZone: true, deferSeconds: 60);
            }

            ClearAssistDirective();
            ClearAssistNavCommitment();

            // Note: yawDeltaDeg uses camera convention: negative = LEFT, positive = RIGHT
            double yawDeltaDeg = GetJsonDouble(root, "yawDeltaDeg", 0.0);
            if (root.TryGetProperty("targetYawDeg", out var absYawEl) && absYawEl.TryGetDouble(out double absYawDeg))
                m_assistTargetYaw = absYawDeg * (Math.PI / 180.0);
            else
                m_assistTargetYaw = player.AngleRadians - yawDeltaDeg * (Math.PI / 180.0);

            if (root.TryGetProperty("pitchDeltaDeg", out var pDeltaEl) && pDeltaEl.TryGetDouble(out double pDeltaDeg))
            {
                m_assistHasPitch = true;
                m_assistTargetPitch = Math.Clamp(player.PitchRadians + pDeltaDeg * (Math.PI / 180.0), -0.65, 0.65);
            }

            m_assistForward = GetJsonDouble(root, "forward", faceAndShoot ? 0.0 : 1.0);
            m_assistStrafe = GetJsonDouble(root, "strafe", 0.0);
            m_assistJump = GetJsonBool(root, "jump", defaultValue: false);
            m_assistUse = useAtSpot;
            m_assistFire = GetJsonBool(root, "fire", defaultValue: faceAndShoot);
            m_assistAllowCombatInterrupt = GetJsonBool(root, "allowCombatInterrupt", defaultValue: !faceAndShoot);
            m_assistTicksRemaining = dur;

            // Commit to exploring down Gemini's chosen direction for 18 non-combat seconds after turning away,
            // EXCEPT when we were only sidestepping an obstacle en route to an active Exit goal!
            if (!faceAndShoot && m_assistForward >= 0.2 && m_currentGoalType != "exit")
            {
                m_assistPreferredDir = new Vec2D(Math.Cos(m_assistTargetYaw), Math.Sin(m_assistTargetYaw));
                m_assistPreferredUntilTick = world.Gametick + dur + 35 * 18;
            }
            m_replanCooldown = 0;
            m_localDetour.Clear();
            ResetMacroProgress(world, player);
        }
        catch (JsonException)
        {
            // Ignore malformed command files safely
        }
    }

    private static double GetJsonDouble(JsonElement obj, string prop, double defaultValue)
    {
        if (!obj.TryGetProperty(prop, out var el))
            return defaultValue;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out double val))
            return val;
        if (el.ValueKind == JsonValueKind.True)
            return 1.0;
        if (el.ValueKind == JsonValueKind.False)
            return 0.0;
        return defaultValue;
    }

    private static bool GetJsonBool(JsonElement obj, string prop, bool defaultValue)
    {
        if (!obj.TryGetProperty(prop, out var el))
            return defaultValue;
        return el.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => el.TryGetDouble(out double v) && v != 0.0,
            _ => defaultValue,
        };
    }

    private void WriteAssistTelemetry(WorldBase world, Player player)
    {
        if (string.IsNullOrWhiteSpace(AssistDirectory))
            return;

        try
        {
            Directory.CreateDirectory(AssistDirectory);
            m_jsonBuffer.SetLength(0);
            using (var w = new Utf8JsonWriter(m_jsonBuffer))
            {
                w.WriteStartObject();
                w.WriteNumber("tick", world.Gametick);
                w.WriteNumber("levelSeconds", Math.Round(world.LevelTime / 35.0, 2));
                w.WriteString("map", world.MapName);
                w.WriteString("worldState", world.WorldState.ToString());
                w.WriteString("mode", m_currentMode);
                w.WriteNumber("stuckSeconds", Math.Round(StuckSeconds, 2));
                w.WriteNumber("assistSeqApplied", m_lastAssistSeq);
                w.WriteNumber("assistActiveTicks", m_assistTicksRemaining);
                w.WriteBoolean("assistNavActive", m_assistNavGoalActive);
                w.WriteNumber("avoidZonesCount", m_avoidZones.Count);
                w.WriteNumber("deaths", m_deathCount);

                w.WriteStartArray("pos");
                w.WriteNumberValue(Math.Round(player.Position.X, 1));
                w.WriteNumberValue(Math.Round(player.Position.Y, 1));
                w.WriteNumberValue(Math.Round(player.Position.Z, 1));
                w.WriteEndArray();

                double normYawDeg = NormalizeAngle(player.AngleRadians) * (180.0 / Math.PI);
                w.WriteNumber("yawDeg", Math.Round(normYawDeg, 1));
                w.WriteNumber("pitchDeg", Math.Round(player.PitchRadians * (180.0 / Math.PI), 1));
                w.WriteNumber("sectorId", player.Sector.Id);
                w.WriteNumber("health", player.Health);
                w.WriteNumber("armor", player.Armor);
                w.WriteNumber("kills", world.LevelStats.KillCount);
                w.WriteNumber("totalMonsters", world.LevelStats.TotalMonsters);
                w.WriteNumber("secrets", world.LevelStats.SecretCount);
                w.WriteNumber("totalSecrets", world.LevelStats.TotalSecrets);
                w.WriteNumber("items", world.LevelStats.ItemCount);
                w.WriteNumber("totalItems", world.LevelStats.TotalItems);
                w.WriteNumber("weaponsCount", player.Inventory.Weapons.GetOwnedWeapons().Count);
                w.WriteNumber("ammoTotal", CountTotalCarriedAmmo(player));
                w.WriteString("weapon", player.Weapon?.Definition.Name ?? "None");
                if (TryGetModResources(world, player, out int modXp, out int modNodes, out int modKeys, out int modLives))
                {
                    w.WriteNumber("xp", modXp);
                    w.WriteNumber("powerNodes", modNodes);
                    w.WriteNumber("lootKeys", modKeys);
                    w.WriteNumber("extraLives", modLives);
                }
                w.WriteNumber("upgradesOwned", m_purchasedStoreCommands.Count);
                if (m_totalPurchases > 0)
                {
                    w.WriteNumber("purchases", m_totalPurchases);
                    w.WriteString("lastPurchase", m_lastPurchasedLabel);
                }
                var lastSave = m_lastSaveNotification;
                if (lastSave != null)
                {
                    w.WriteString("lastSaveFile", lastSave.FileName);
                    w.WriteString("lastSaveMap", lastSave.MapName);
                    m_exportedSaveNotification = lastSave;
                }

                w.WriteStartArray("keys");
                var items = player.Inventory.GetInventoryItems();
                for (int i = 0; i < items.Count; i++)
                {
                    if (items[i].Amount > 0 && items[i].Definition.IsType(Inventory.KeyClassName))
                        w.WriteStringValue(items[i].Definition.Name);
                }
                w.WriteEndArray();

                w.WriteStartObject("goal");
                w.WriteString("type", m_currentGoalType);
                w.WriteNumber("x", Math.Round(m_currentGoalPos.X, 1));
                w.WriteNumber("y", Math.Round(m_currentGoalPos.Y, 1));
                w.WriteNumber("dist", m_currentGoalType == "none" ? 0 : Math.Round(player.Position.XY.Distance(m_currentGoalPos), 1));
                w.WriteEndObject();

                CollectNearbyInteractables(world, player);
                w.WriteStartArray("nearby");
                int maxNearby = Math.Min(10, m_nearbyCache.Count);
                for (int i = 0; i < maxNearby; i++)
                {
                    var n = m_nearbyCache[i];
                    w.WriteStartObject();
                    w.WriteString("kind", n.Kind);
                    w.WriteNumber("id", n.Id);
                    w.WriteNumber("dist", Math.Round(n.Dist, 1));
                    w.WriteNumber("relYawDeg", Math.Round(n.RelYawDeg, 1));
                    w.WriteNumber("zDelta", Math.Round(n.ZDelta, 1));
                    w.WriteBoolean("activated", n.Activated);
                    w.WriteBoolean("reachable", n.Reachable);
                    w.WriteString("special", n.Special);
                    w.WriteNumber("x", Math.Round(n.Pos.X, 1));
                    w.WriteNumber("y", Math.Round(n.Pos.Y, 1));
                    w.WriteEndObject();
                }
                w.WriteEndArray();

                CollectExploreTargets(world, player);
                w.WriteStartArray("exploreTargets");
                for (int i = 0; i < m_exploreTargetsCache.Count; i++)
                {
                    var t = m_exploreTargetsCache[i];
                    w.WriteStartObject();
                    w.WriteNumber("x", Math.Round(t.Pos.X, 1));
                    w.WriteNumber("y", Math.Round(t.Pos.Y, 1));
                    w.WriteNumber("dist", Math.Round(t.Dist, 1));
                    w.WriteNumber("relYawDeg", Math.Round(t.RelYawDeg, 1));
                    w.WriteEndObject();
                }
                w.WriteEndArray();

                w.WriteEndObject();
            }

            string tmpPath = Path.Combine(AssistDirectory, "bot_state.tmp");
            string dstPath = Path.Combine(AssistDirectory, "bot_state.json");
            using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                fs.Write(m_jsonBuffer.GetBuffer(), 0, (int)m_jsonBuffer.Length);
            }
            File.Move(tmpPath, dstPath, overwrite: true);
        }
        catch (IOException)
        {
            // Non-fatal: external reader may momentarily hold the file
        }
        catch (UnauthorizedAccessException)
        {
            // Non-fatal
        }
    }

    private void CollectNearbyInteractables(WorldBase world, Player player)
    {
        m_nearbyCache.Clear();
        Vec2D pPos = player.Position.XY;
        double pZ = player.Position.Z;
        var lockDefs = world.ArchiveCollection.Definitions.LockDefinitions;

        // Unowned keys anywhere on the map (at most 3-6 keys; Gemini needs map-wide awareness to avoid locked-door loops)
        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || !e.Flags.Special() || !e.Definition.IsType(Inventory.KeyClassName))
                continue;
            if (player.Inventory.HasItem(e.Definition))
                continue;

            double d = pPos.Distance(e.Position.XY);
            double relYawDeg = -NormalizeAngle(Math.Atan2(e.Position.Y - pPos.Y, e.Position.X - pPos.X) - player.AngleRadians) * (180.0 / Math.PI);
            int keySs = world.ToSubsector(e.Position.X, e.Position.Y).Id;
            bool keyReachable = m_currentStamp > 0 && (uint)keySs < (uint)m_visitStamp.Length && m_visitStamp[keySs] == m_currentStamp;
            m_nearbyCache.Add((d, "key", e.Id, relYawDeg, e.Position.Z - pZ, false, keyReachable, e.Definition.Name, e.Position.XY));
        }

        // Notable lines (exits up to 2400u, switches, closed doors, shootable switches, player teleporters within 800u)
        var lines = world.Lines;
        double requiredHeight = Math.Max(MinPassClearance, player.Height);
        for (int i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (!line.HasSpecial)
                continue;

            bool isExit = line.Special.IsExitSpecial();
            bool isTele = line.Special.IsTeleport();
            bool isMove = line.Special.IsSectorMove();
            if (!isExit && !isTele && !isMove)
                continue;

            // Never report monster-only / projectile-only lines (e.g. Doom Special 125/126 monster teleports)
            // or already-spent one-shot teleporters as player-usable interactables!
            bool playerActivatable = (line.Flags.Activations & LineActivations.Player) != 0;
            bool shootActivatable = !isTele &&
                                    (line.Flags.Activations & (LineActivations.ImpactLine | LineActivations.Hitscan)) ==
                                    (LineActivations.ImpactLine | LineActivations.Hitscan);
            if (!playerActivatable && !shootActivatable)
                continue;
            if (isTele && line.Activated && !line.Flags.Repeat)
                continue;

            Vec2D mid = line.Segment.FromTime(0.5);
            double d = pPos.Distance(mid);
            if (d > (isExit ? 2400.0 : 800.0))
                continue;

            string kind;
            if (isExit)
            {
                kind = "exit";
            }
            else if (isTele)
            {
                kind = "teleport";
            }
            else if ((line.Flags.Activations & LineActivations.ImpactLine) != 0)
            {
                kind = "shoot_switch";
            }
            else if ((line.Special.IsCeilingMove() || IsLocalLoweringFloorDoorLine(line, requiredHeight)) &&
                     (line.Flags.Activations & LineActivations.UseLine) != 0)
            {
                // Skip already-open doors/bars/remote walls so Gemini never routes back to already-opened targets!
                if (line.Special.IsCeilingMove() && !HasUnopenedLockTarget(world, line, requiredHeight))
                    continue;
                if (!line.Special.IsCeilingMove() && !IsLineClosedDoor(line, player))
                    continue;
                bool canOpen = line.Special.CanActivate(player, line, ActivationContext.UseLine, lockDefs, out _);
                bool isRemoteWallSwitch = !IsLocalDoorLine(line);
                kind = !canOpen ? "locked_door" : (isRemoteWallSwitch ? "switch" : "door");
            }
            else if ((line.Flags.Activations & LineActivations.UseLine) != 0)
            {
                kind = "switch";
            }
            else
            {
                kind = "trigger";
            }

            double relYawDeg = -NormalizeAngle(Math.Atan2(mid.Y - pPos.Y, mid.X - pPos.X) - player.AngleRadians) * (180.0 / Math.PI);
            double zDelta = line.Front.Sector.Floor.Z - pZ;
            Vec2D exportPos = mid;
            bool reachable = false;
            bool isCrossLine = (line.Flags.Activations & LineActivations.CrossLine) != 0;
            int frontSecId = line.Front.Sector.Id;
            for (int attempt = 0; attempt < 3 && !reachable; attempt++)
            {
                double off = attempt switch { 0 => 28.0, 1 => 36.0, _ => 20.0 };
                Vec2D standPos = ComputeLineStandPoint(line, frontSecId, offset: off);
                var standSs = world.ToSubsector(standPos.X, standPos.Y);
                if (m_currentStamp > 0 && (uint)standSs.Id < (uint)m_visitStamp.Length && m_visitStamp[standSs.Id] == m_currentStamp &&
                    (standSs.Sector.Id == frontSecId ||
                     (standSs.Sector.Ceiling.Z - standSs.Sector.Floor.Z >= requiredHeight &&
                      !IsUseRayBlockedByOtherWall(world, standPos, mid, line))))
                {
                    reachable = true;
                    exportPos = standPos;
                }
            }
            // Only CrossLine triggers can activate from line.Back; UseLine / ImpactLine doors & switches
            // strictly activate from line.Front (prevents reporting unreachable one-way doors like MAP09
            // L329 on s101 or L97 on s77 as reachable from their unopenable sp=0 back walls!).
            if (!reachable && isCrossLine && line.Back != null)
            {
                Vec2D backStand = ComputeLineStandPoint(line, line.Back.Sector.Id, offset: 28.0);
                int backSs = world.ToSubsector(backStand.X, backStand.Y).Id;
                if (m_currentStamp > 0 && (uint)backSs < (uint)m_visitStamp.Length && m_visitStamp[backSs] == m_currentStamp)
                {
                    reachable = true;
                    exportPos = backStand;
                }
            }
            m_nearbyCache.Add((d, kind, line.Id, relYawDeg, zDelta, line.Activated, reachable, line.Special.LineSpecialType.ToString(), exportPos));
        }

        m_nearbyCache.Sort(static (a, b) =>
        {
            int pa = a.Kind is "exit" or "key" ? 0 : 1;
            int pb = b.Kind is "exit" or "key" ? 0 : 1;
            int cmp = pa.CompareTo(pb);
            return cmp != 0 ? cmp : a.Dist.CompareTo(b.Dist);
        });
    }

    private void CollectExploreTargets(WorldBase world, Player player)
    {
        m_exploreTargetsCache.Clear();
        if (m_currentStamp <= 0)
            return;

        var subsectors = world.BspTree.Subsectors;
        int ssCount = Math.Min(subsectors.Length, m_visitStamp.Length);
        Vec2D pPos = player.Position.XY;

        // Pick up to 4 reachable points in distinct 90-degree directional quadrants outside avoidZones
        Span<double> bestScore = stackalloc double[4];
        Span<int> bestIdx = stackalloc int[4];
        Span<Vec2D> bestPos = stackalloc Vec2D[4];
        for (int q = 0; q < 4; q++)
        {
            bestScore[q] = double.MinValue;
            bestIdx[q] = -1;
        }

        bool playerInDamage = player.Sector.SectorDamageSpecial != null;
        for (int i = 0; i < ssCount; i++)
        {
            if (m_visitStamp[i] != m_currentStamp)
                continue;
            // Never recommend damaging lava/slime pits (e.g. MAP09 s104/s107) to Gemini Assist as explore targets!
            if (!playerInDamage && subsectors[i].Sector.SectorDamageSpecial != null)
                continue;
            var box = subsectors[i].BoundingBox;
            Vec2D c = new((box.Min.X + box.Max.X) * 0.5, (box.Min.Y + box.Max.Y) * 0.5);
            if (IsInAvoidZone(c, world.Gametick))
                continue;

            double dist = pPos.Distance(c);
            if (dist < 160.0 || dist > 950.0)
                continue;

            double relRad = -NormalizeAngle(Math.Atan2(c.Y - pPos.Y, c.X - pPos.X) - player.AngleRadians);
            int q = relRad switch
            {
                >= -Math.PI * 0.25 and < Math.PI * 0.25 => 0, // Ahead
                >= Math.PI * 0.25 and < Math.PI * 0.75 => 1,  // Right
                >= -Math.PI * 0.75 and < -Math.PI * 0.25 => 2, // Left
                _ => 3, // Behind
            };
            bool unvisited = m_exploredStamp[i] != m_currentExploreEpoch;
            double score = (unvisited ? 400.0 : 0.0) + Math.Min(dist, 550.0);
            if (score > bestScore[q])
            {
                bestScore[q] = score;
                bestIdx[q] = i;
                bestPos[q] = c;
            }
        }

        for (int q = 0; q < 4; q++)
        {
            if (bestIdx[q] < 0)
                continue;
            Vec2D c = bestPos[q];
            double dist = pPos.Distance(c);
            double relYawDeg = -NormalizeAngle(Math.Atan2(c.Y - pPos.Y, c.X - pPos.X) - player.AngleRadians) * (180.0 / Math.PI);
            m_exploreTargetsCache.Add((dist, relYawDeg, c));
        }
    }

    // =========================================================================
    // General-Purpose Mod-Aware BuyMenu Discovery, Autonomous Spending & Abilities
    // (Driven purely by MENUDEF + KEYCONF + Weapon properties — zero mod hardcoding!)
    // =========================================================================

    private void DiscoverModMetadata(WorldBase world)
    {
        m_modMetadataScanned = true;
        m_storeItems.Clear();
        m_bladeAbilityCmd = null;
        m_shoulderAbilityCmd = null;
        m_shoulderModeCmd = null;
        m_weaponModeCmd = null;
        m_hasUser1Ability = false;
        m_hasUser2Ability = false;
        m_hasUser3Ability = false;

        var defs = world.ArchiveCollection.Definitions;
        var menuDef = defs.MenuDef;
        var keyConf = defs.KeyConf;
        if (menuDef.OptionMenus.Count == 0 && keyConf.DefaultBinds.Count == 0)
            return;

        // 0. Discover boolean Option toggles in MENUDEF (e.g. Option "P2W", "xp_p2w", "OnOff") so any
        //    CVar-gated store submenus (like P2Wmenu / "PAY 2 WIN MENU") are automatically skipped when disabled!
        var optionToggles = new List<(string Label, string CVarName)>();
        foreach (var menu in menuDef.OptionMenus.Values)
        {
            for (int i = 0; i < menu.Items.Count; i++)
            {
                var item = menu.Items[i];
                if (item.Kind != MenuDefItemKind.Option || string.IsNullOrWhiteSpace(item.CommandOrCVar))
                    continue;
                string lbl = MenuModRowComponent.NormalizeWhitespace(ResolveMenuLabel(world, item.Label));
                if (!string.IsNullOrEmpty(lbl))
                    optionToggles.Add((lbl, item.CommandOrCVar.Trim()));
            }
        }

        // 1. Discover any MENUDEF store/buy menu trees (starting from Buy/Store/Shop roots or any menu with priced items)
        var visitedMenus = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenCommands = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var menuQueue = new Queue<string>();

        foreach (var kv in menuDef.OptionMenus)
        {
            string name = kv.Key;
            var menu = kv.Value;
            bool looksLikeStoreRoot = name.Contains("Buy", StringComparison.OrdinalIgnoreCase) ||
                                      name.Contains("Store", StringComparison.OrdinalIgnoreCase) ||
                                      name.Contains("Shop", StringComparison.OrdinalIgnoreCase);
            if (!looksLikeStoreRoot)
            {
                for (int i = 0; i < menu.Items.Count; i++)
                {
                    var item = menu.Items[i];
                    if (item.Kind is MenuDefItemKind.Command or MenuDefItemKind.SafeCommand)
                    {
                        string lbl = ResolveMenuLabel(world, item.Label);
                        if (MenuModRowComponent.TryParsePricedLabel(MenuModRowComponent.NormalizeWhitespace(lbl),
                                out _, out _, out _, out _, out _, out _, out _))
                        {
                            looksLikeStoreRoot = true;
                            break;
                        }
                    }
                }
            }

            if (looksLikeStoreRoot && visitedMenus.Add(name))
                menuQueue.Enqueue(name);
        }

        while (menuQueue.Count > 0)
        {
            string menuName = menuQueue.Dequeue();
            if (!menuDef.OptionMenus.TryGetValue(menuName, out var menu))
                continue;

            string menuTitle = ResolveMenuLabel(world, string.IsNullOrEmpty(menu.Title) ? menu.Name : menu.Title);
            string gateCvar = FindMatchingSubmenuGateCVar(menu.Name, menuTitle, optionToggles);
            for (int i = 0; i < menu.Items.Count; i++)
            {
                var item = menu.Items[i];
                if (item.Kind == MenuDefItemKind.Submenu && !string.IsNullOrWhiteSpace(item.CommandOrCVar))
                {
                    if (visitedMenus.Add(item.CommandOrCVar))
                        menuQueue.Enqueue(item.CommandOrCVar);
                    continue;
                }

                if (item.Kind is not (MenuDefItemKind.Command or MenuDefItemKind.SafeCommand))
                    continue;

                string rawCmd = item.CommandOrCVar.Trim();
                if (string.IsNullOrEmpty(rawCmd) || !seenCommands.Add(rawCmd))
                    continue;

                string normalized = MenuModRowComponent.NormalizeWhitespace(ResolveMenuLabel(world, item.Label));
                if (!MenuModRowComponent.TryParsePricedLabel(
                        normalized,
                        out string itemName,
                        out string costBadge,
                        out bool isSell,
                        out int xpCost,
                        out int nodeCost,
                        out int keyCost,
                        out int extraLifeCost))
                {
                    continue;
                }

                var entry = ClassifyStoreItem(menu.Name, menuTitle, itemName, costBadge, rawCmd,
                    isSell, xpCost, nodeCost, keyCost, extraLifeCost);
                if (entry == null)
                    continue;

                entry.GateCVarName = gateCvar;
                if (entry.IsOneTime && m_purchasedStoreCommands.Contains(entry.RawCommand))
                    entry.Purchased = true;

                m_storeItems.Add(entry);
            }
        }

        // 2. Discover active mod abilities generically from MENUDEF Control rows & KEYCONF default binds
        foreach (var menu in menuDef.OptionMenus.Values)
        {
            for (int i = 0; i < menu.Items.Count; i++)
            {
                var item = menu.Items[i];
                if (item.Kind != MenuDefItemKind.Control || string.IsNullOrWhiteSpace(item.CommandOrCVar))
                    continue;

                string lbl = ResolveMenuLabel(world, item.Label);
                string cmdText = item.CommandOrCVar.Trim();
                RegisterDiscoveredControl(lbl, cmdText);
            }
        }

        foreach (var kv in keyConf.DefaultBinds)
            RegisterDiscoveredControl(kv.Value, kv.Value);
    }

    private void RegisterDiscoveredControl(string label, string command)
    {
        if (string.IsNullOrWhiteSpace(command))
            return;

        if (command.Equals("+User1", StringComparison.OrdinalIgnoreCase))
        {
            m_hasUser1Ability = true;
            return;
        }
        if (command.Equals("+User2", StringComparison.OrdinalIgnoreCase))
        {
            m_hasUser2Ability = true;
            return;
        }
        if (command.Equals("+User3", StringComparison.OrdinalIgnoreCase))
        {
            m_hasUser3Ability = true;
            return;
        }

        // Melee / Blade / Kick / Glory Kill active ability (prefer combined glory_kill + kick bind!)
        if (label.Contains("glory", StringComparison.OrdinalIgnoreCase) ||
            label.Contains("blade", StringComparison.OrdinalIgnoreCase) ||
            command.Contains("glory_kill", StringComparison.OrdinalIgnoreCase) ||
            command.Contains("KickAbility", StringComparison.OrdinalIgnoreCase))
        {
            if (m_bladeAbilityCmd == null ||
                command.Contains("glory_kill", StringComparison.OrdinalIgnoreCase))
            {
                m_bladeAbilityCmd = command;
            }
            return;
        }

        // Weapon mode toggle (e.g. "Change Weapon Mode" -> "ChangeWepMode": switches between primary/secondary
        // weapon modes such as Shotgun Burst/Grenade, CryoBow Bolt/Cluster, Plasma Rail/Stun, Chaingun Burst/Shield!)
        if (label.Contains("weapon mode", StringComparison.OrdinalIgnoreCase) ||
            command.Contains("ChangeWepMode", StringComparison.OrdinalIgnoreCase) ||
            command.Contains("WepMode", StringComparison.OrdinalIgnoreCase))
        {
            m_weaponModeCmd ??= command;
            return;
        }

        // Shoulder / mounted secondary weapon mode toggle (e.g. "Cannon Fire Mode" -> "CannonMode")
        if ((label.Contains("cannon", StringComparison.OrdinalIgnoreCase) ||
             label.Contains("shoulder", StringComparison.OrdinalIgnoreCase) ||
             command.Contains("CannonMode", StringComparison.OrdinalIgnoreCase)) &&
            (label.Contains("mode", StringComparison.OrdinalIgnoreCase) ||
             command.Contains("mode", StringComparison.OrdinalIgnoreCase)))
        {
            m_shoulderModeCmd ??= command;
            return;
        }

        // Shoulder / mounted secondary weapon ability (exclude mode-switch toggles)
        if ((label.Contains("shoulder", StringComparison.OrdinalIgnoreCase) ||
             command.Contains("FlameAbility", StringComparison.OrdinalIgnoreCase) ||
             command.Contains("shoulder", StringComparison.OrdinalIgnoreCase)) &&
            !label.Contains("mode", StringComparison.OrdinalIgnoreCase) &&
            !command.Contains("mode", StringComparison.OrdinalIgnoreCase))
        {
            m_shoulderAbilityCmd ??= command;
        }
    }

    private static string ResolveMenuLabel(WorldBase world, string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return string.Empty;
        return raw.StartsWith('$') ? world.ArchiveCollection.Language.GetMessage(raw) : raw;
    }

    private static string FindMatchingSubmenuGateCVar(
        string menuName,
        string menuTitle,
        List<(string Label, string CVarName)> optionToggles)
    {
        for (int i = 0; i < optionToggles.Count; i++)
        {
            var (label, cvar) = optionToggles[i];
            if (label.Length < 3 || label.Contains(' '))
                continue;

            // Match concise mode-toggle option labels (e.g. "P2W" -> "P2Wmenu" / "PAY 2 WIN MENU")
            if (menuName.StartsWith(label, StringComparison.OrdinalIgnoreCase) ||
                menuTitle.Contains(label, StringComparison.OrdinalIgnoreCase))
            {
                return cvar;
            }
        }
        return string.Empty;
    }

    private static bool IsModGateCVarEnabled(WorldBase world, string cvarName)
    {
        var zcvar = world.ZScriptRuntime?.GetCVar(cvarName);
        if (zcvar != null)
            return zcvar.IntValue != 0 || zcvar.BoolValue;

        if (world.ArchiveCollection.Definitions.CVarInfo.Entries.TryGetValue(cvarName, out var entry))
        {
            string val = entry.DefaultValue.Trim();
            if (val.Equals("true", StringComparison.OrdinalIgnoreCase))
                return true;
            if (int.TryParse(val, out int iv))
                return iv != 0;
            return false;
        }

        return true;
    }

    private static StoreItem? ClassifyStoreItem(
        string menuName,
        string menuTitle,
        string itemName,
        string costBadge,
        string rawCommand,
        bool isSell,
        int xpCost,
        int nodeCost,
        int keyCost,
        int extraLifeCost)
    {
        // Never spend Extra Lives, never run reset/menu-navigation/pistol-start-only items
        if (extraLifeCost > 0)
            return null;
        if (rawCommand.StartsWith("openmenu", StringComparison.OrdinalIgnoreCase) ||
            rawCommand.StartsWith("CloseMenu", StringComparison.OrdinalIgnoreCase) ||
            rawCommand.StartsWith("Reset", StringComparison.OrdinalIgnoreCase))
            return null;
        if (menuTitle.Contains("Pistol Start", StringComparison.OrdinalIgnoreCase) ||
            itemName.StartsWith("Keep ", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("Store Token", StringComparison.OrdinalIgnoreCase))
            return null;
        // Never burn precious Power Nodes on a temporary powerup (e.g. "Sell 3 Power Nodes - Invulnerability")
        if (isSell && nodeCost > 0)
            return null;

        var entry = new StoreItem
        {
            MenuName = menuName,
            MenuTitle = menuTitle,
            ItemName = itemName,
            CostBadge = costBadge,
            RawCommand = rawCommand,
            XpCost = xpCost,
            PowerNodeCost = nodeCost,
            KeyCost = keyCost,
            ExtraLifeCost = extraLifeCost,
            IsSell = isSell,
            WeaponHint = ExtractWeaponHint(itemName),
        };

        // 1. Utility currency conversions (e.g. Sell Key -> +3 Power Nodes / +10000 XP, or XP -> +1 Power Node)
        if (isSell && keyCost > 0)
        {
            entry.Category = StoreCategory.UtilityConversion;
            entry.IsOneTime = false;
            entry.BasePriority = itemName.Contains("Power Node", StringComparison.OrdinalIgnoreCase) ? 360 : 320;
            return entry;
        }
        if (itemName.Contains("+1 Power Node", StringComparison.OrdinalIgnoreCase) ||
            (itemName.Contains("Power Node", StringComparison.OrdinalIgnoreCase) && xpCost > 0 && nodeCost == 0))
        {
            entry.Category = StoreCategory.UtilityConversion;
            entry.IsOneTime = false;
            entry.BasePriority = 260;
            return entry;
        }

        // 2. Emergency Ammo (Infinite Ammo works in all modes; P2W ammo packs work when P2W CVar is enabled)
        if (itemName.Contains("Infinite Ammo", StringComparison.OrdinalIgnoreCase))
        {
            entry.Category = StoreCategory.EmergencyAmmo;
            entry.IsOneTime = false;
            entry.BasePriority = 950;
            return entry;
        }
        bool isP2WMenu = menuTitle.Contains("Pay 2 Win", StringComparison.OrdinalIgnoreCase) ||
                         menuName.Contains("P2W", StringComparison.OrdinalIgnoreCase);
        if (isP2WMenu && (itemName.Equals("Bullets", StringComparison.OrdinalIgnoreCase) ||
                          itemName.Equals("Shells", StringComparison.OrdinalIgnoreCase) ||
                          itemName.Equals("Rockets", StringComparison.OrdinalIgnoreCase) ||
                          itemName.Equals("Cells", StringComparison.OrdinalIgnoreCase) ||
                          itemName.Equals("Fuel", StringComparison.OrdinalIgnoreCase)))
        {
            entry.Category = StoreCategory.EmergencyAmmo;
            entry.IsOneTime = false;
            entry.BasePriority = 980;
            return entry;
        }

        // 3. Emergency Health / Armor refills (P2W mode)
        if (itemName.Equals("Medikit", StringComparison.OrdinalIgnoreCase) ||
            itemName.Equals("Soulsphere", StringComparison.OrdinalIgnoreCase))
        {
            entry.Category = StoreCategory.EmergencyHealth;
            entry.IsOneTime = false;
            entry.BasePriority = itemName.Equals("Medikit", StringComparison.OrdinalIgnoreCase) ? 940 : 910;
            return entry;
        }
        if (itemName.Equals("Green Armor", StringComparison.OrdinalIgnoreCase) ||
            itemName.Equals("Blue Armor", StringComparison.OrdinalIgnoreCase))
        {
            entry.Category = StoreCategory.EmergencyArmor;
            entry.IsOneTime = false;
            entry.BasePriority = 720;
            return entry;
        }

        // 4. Direct weapon purchase (P2W Weapons section)
        if (isP2WMenu && !string.IsNullOrEmpty(entry.WeaponHint))
        {
            entry.Category = StoreCategory.WeaponAcquire;
            entry.IsOneTime = true;
            entry.BasePriority = 860;
            return entry;
        }

        // 5. Temporary Combat Power-Ups & Lootboxes
        if (menuTitle.Contains("Power Up", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("Double Damage", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("Quad Damage", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("Fast Weapons", StringComparison.OrdinalIgnoreCase) ||
            itemName.Equals("Haste", StringComparison.OrdinalIgnoreCase) ||
            itemName.Equals("Invulnerability", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("Time Freeze", StringComparison.OrdinalIgnoreCase) ||
            itemName.Equals("Lootbox", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("Map Scanner", StringComparison.OrdinalIgnoreCase))
        {
            entry.Category = StoreCategory.CombatPowerup;
            entry.IsOneTime = false;
            entry.BasePriority = itemName.Contains("Double Damage", StringComparison.OrdinalIgnoreCase) ? 560
                : itemName.Contains("Fast Weapons", StringComparison.OrdinalIgnoreCase) ? 550
                : itemName.Contains("Quad Damage", StringComparison.OrdinalIgnoreCase) ? 540
                : itemName.Equals("Invulnerability", StringComparison.OrdinalIgnoreCase) ? 520
                : itemName.Equals("Lootbox", StringComparison.OrdinalIgnoreCase) ? 480
                : itemName.Equals("Haste", StringComparison.OrdinalIgnoreCase) ? 420
                : itemName.Contains("Time Freeze", StringComparison.OrdinalIgnoreCase) ? 360
                : 180;
            return entry;
        }

        // 6. Permanent Upgrades & Repeatable Capacity Upgrades (Abilities, Equipment, Weapon Altfire, Ammo, Defensive, Useful)
        entry.Category = StoreCategory.PermanentUpgrade;
        bool isCapacity = itemName.Contains("+25", StringComparison.OrdinalIgnoreCase) ||
                          itemName.Contains("Max Health", StringComparison.OrdinalIgnoreCase) ||
                          itemName.Contains("Max Ammo", StringComparison.OrdinalIgnoreCase);
        entry.IsOneTime = !isCapacity;

        entry.IsAltfireUnlock = menuTitle.Contains("Altfire", StringComparison.OrdinalIgnoreCase) ||
                                itemName.Contains("Altfire", StringComparison.OrdinalIgnoreCase) ||
                                itemName.Contains("Akimbo", StringComparison.OrdinalIgnoreCase) ||
                                itemName.Contains("Grenade", StringComparison.OrdinalIgnoreCase) ||
                                itemName.Contains("Dragon Breath", StringComparison.OrdinalIgnoreCase) ||
                                itemName.Contains("Chaingun Shield", StringComparison.OrdinalIgnoreCase) ||
                                itemName.Contains("Stunbomb", StringComparison.OrdinalIgnoreCase) ||
                                itemName.Contains("Mini Nuke", StringComparison.OrdinalIgnoreCase) ||
                                itemName.Contains("Tracking", StringComparison.OrdinalIgnoreCase) ||
                                itemName.Contains("Pistol SD", StringComparison.OrdinalIgnoreCase);

        entry.IsModeUnlock = menuTitle.Contains("Secondary Altfire", StringComparison.OrdinalIgnoreCase) ||
                             itemName.Contains("Grenade Launcher", StringComparison.OrdinalIgnoreCase) ||
                             itemName.Contains("Dragon Breath", StringComparison.OrdinalIgnoreCase) ||
                             itemName.Contains("Chaingun Shield", StringComparison.OrdinalIgnoreCase) ||
                             itemName.Contains("Stunbomb", StringComparison.OrdinalIgnoreCase) ||
                             itemName.Contains("Mini Nuke", StringComparison.OrdinalIgnoreCase) ||
                             itemName.Contains("Tracking", StringComparison.OrdinalIgnoreCase) ||
                             itemName.Contains("Pistol SD", StringComparison.OrdinalIgnoreCase) ||
                             itemName.Contains("Cluster", StringComparison.OrdinalIgnoreCase);

        entry.IsAmmoUpgrade = menuTitle.Contains("Ammo", StringComparison.OrdinalIgnoreCase) ||
                              itemName.Contains("Piercing", StringComparison.OrdinalIgnoreCase) ||
                              itemName.Contains("Pulse Rounds", StringComparison.OrdinalIgnoreCase) ||
                              itemName.Contains("Incendiary", StringComparison.OrdinalIgnoreCase) ||
                              itemName.Contains("Uranium", StringComparison.OrdinalIgnoreCase) ||
                              itemName.Contains("Heatseeking", StringComparison.OrdinalIgnoreCase) ||
                              itemName.Contains("Cluster", StringComparison.OrdinalIgnoreCase) ||
                              itemName.Contains("Ballista", StringComparison.OrdinalIgnoreCase) ||
                              itemName.Contains("Argent Powered Plasma", StringComparison.OrdinalIgnoreCase);

        entry.IsBladeUpgrade = itemName.Contains("Blade", StringComparison.OrdinalIgnoreCase) ||
                               itemName.Contains("Waveslash", StringComparison.OrdinalIgnoreCase);
        entry.IsShoulderUnlock = itemName.Contains("Shoulder", StringComparison.OrdinalIgnoreCase);
        entry.IsHookUnlock = itemName.Contains("Hook", StringComparison.OrdinalIgnoreCase);
        entry.IsDashUpgrade = itemName.Contains("Dash", StringComparison.OrdinalIgnoreCase);

        if (itemName.Contains("Magnet", StringComparison.OrdinalIgnoreCase))
            entry.BasePriority = 930;
        else if (entry.IsBladeUpgrade && !itemName.Contains("Fast", StringComparison.OrdinalIgnoreCase))
            entry.BasePriority = 890;
        else if (menuTitle.Contains("Primary Altfire", StringComparison.OrdinalIgnoreCase))
            entry.BasePriority = 880;
        else if (entry.IsShoulderUnlock && !itemName.Contains("Fast", StringComparison.OrdinalIgnoreCase))
            entry.BasePriority = 870;
        else if (itemName.Contains("Crucible", StringComparison.OrdinalIgnoreCase))
            entry.BasePriority = 865;
        else if (entry.IsAmmoUpgrade)
            entry.BasePriority = 855;
        else if (itemName.Contains("Regeneration", StringComparison.OrdinalIgnoreCase) ||
                 itemName.Contains("100% Armor", StringComparison.OrdinalIgnoreCase) ||
                 itemName.Contains("Flak Shield", StringComparison.OrdinalIgnoreCase) ||
                 itemName.Contains("Asbestos", StringComparison.OrdinalIgnoreCase))
            entry.BasePriority = 835;
        else if (itemName.Contains("Fuel", StringComparison.OrdinalIgnoreCase))
            entry.BasePriority = 815;
        else if (menuTitle.Contains("Secondary Altfire", StringComparison.OrdinalIgnoreCase))
            entry.BasePriority = 795;
        else if (isCapacity)
            entry.BasePriority = itemName.Contains("Max Ammo", StringComparison.OrdinalIgnoreCase) ? 650 : 620;
        else
            entry.BasePriority = 720;

        return entry;
    }

    private static string ExtractWeaponHint(string itemName)
    {
        if (itemName.Contains("SuperShotgun", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("Super Shotgun", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("SSG", StringComparison.OrdinalIgnoreCase))
            return "supershotgun";
        if (itemName.Contains("Shotgun", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("SG ", StringComparison.OrdinalIgnoreCase))
            return "shotgun";
        if (itemName.Contains("Chaingun", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("Longer Shield", StringComparison.OrdinalIgnoreCase))
            return "chaingun";
        if (itemName.Contains("Rocket", StringComparison.OrdinalIgnoreCase))
            return "rocket";
        if (itemName.Contains("Plasma", StringComparison.OrdinalIgnoreCase))
            return "plasma";
        if (itemName.Contains("BFG", StringComparison.OrdinalIgnoreCase))
            return "bfg";
        if (itemName.Contains("Chainsaw", StringComparison.OrdinalIgnoreCase))
            return "chainsaw";
        if (itemName.Contains("Cryo", StringComparison.OrdinalIgnoreCase) ||
            itemName.Contains("Ballista", StringComparison.OrdinalIgnoreCase))
            return "cryo";
        if (itemName.Contains("Pistol", StringComparison.OrdinalIgnoreCase))
            return "pistol";
        return string.Empty;
    }

    private static bool PlayerOwnsWeaponMatchingHint(Player player, string hint)
    {
        if (string.IsNullOrEmpty(hint))
            return false;

        var owned = player.Inventory.Weapons.GetOwnedWeapons();
        for (int i = 0; i < owned.Count; i++)
        {
            if (WeaponMatchesHint(owned[i], hint))
                return true;
        }
        return false;
    }

    private static bool WeaponMatchesHint(Weapon? weapon, string hint)
    {
        if (weapon == null || string.IsNullOrEmpty(hint))
            return false;

        string name = weapon.Definition.Name;
        if (hint.Equals("supershotgun", StringComparison.OrdinalIgnoreCase))
            return name.Contains("SuperShotgun", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains("SSG", StringComparison.OrdinalIgnoreCase);
        if (hint.Equals("shotgun", StringComparison.OrdinalIgnoreCase))
            return name.Contains("Shotgun", StringComparison.OrdinalIgnoreCase) &&
                   !name.Contains("SuperShotgun", StringComparison.OrdinalIgnoreCase);
        return name.Contains(hint, StringComparison.OrdinalIgnoreCase);
    }

    private static bool TryGetModResources(
        WorldBase world,
        Player player,
        out int xp,
        out int powerNodes,
        out int keys,
        out int extraLives)
    {
        xp = 0;
        powerNodes = 0;
        keys = 0;
        extraLives = 0;

        var composer = world.EntityManager.DefinitionComposer;
        if (composer.GetByName("PointDummy") == null && composer.GetByName("WeaponToken") == null)
            return false;

        var inv = player.Inventory;
        xp = inv.Amount("PointDummy");
        powerNodes = inv.Amount("WeaponToken");
        keys = inv.Amount("LootboxKey");
        extraLives = inv.Amount("ExtraLife");
        return true;
    }

    private void UpdateModStorePurchasing(WorldBase world, Player player, Entity? combatTarget)
    {
        if (!TryGetModResources(world, player, out int xp, out int nodes, out int keys, out int lives))
            return;

        // 1. Resolve any in-flight purchase transaction (wait 3 ticks for ACS script execution to settle)
        if (m_pendingStoreIdx >= 0)
        {
            if (world.Gametick - m_pendingStoreTick < 3)
                return;

            if (m_pendingStoreIdx < m_storeItems.Count)
            {
                var item = m_storeItems[m_pendingStoreIdx];
                bool currencySpent =
                    (item.XpCost > 0 && xp < m_pendingXp) ||
                    (item.PowerNodeCost > 0 && nodes < m_pendingNodes) ||
                    (item.KeyCost > 0 && keys < m_pendingKeys) ||
                    (item.ExtraLifeCost > 0 && lives < m_pendingLives);
                bool effectObserved =
                    item.ItemName.Contains("Infinite Ammo", StringComparison.OrdinalIgnoreCase) &&
                    player.Inventory.IsPowerupActive(PowerupType.InfiniteAmmo);
                if (currencySpent || effectObserved)
                {
                    m_totalPurchases++;
                    m_lastPurchasedLabel = $"{item.ItemName} ({item.CostBadge})";
                    m_menuSuccessCounts[item.MenuName] = m_menuSuccessCounts.GetValueOrDefault(item.MenuName) + 1;
                    m_menuRejectCounts[item.MenuName] = 0;
                    if (item.IsOneTime)
                    {
                        item.Purchased = true;
                        m_purchasedStoreCommands.Add(item.RawCommand);
                    }
                    else
                    {
                        int cdSec = item.Category == StoreCategory.EmergencyAmmo ? 12
                            : item.Category == StoreCategory.EmergencyHealth ? 6
                            : item.Category == StoreCategory.CombatPowerup ? 45
                            : 18;
                        item.CooldownUntilTick = world.Gametick + 35 * cdSec;
                    }

                    if (item.IsAltfireUnlock)
                        m_unlockedAltKeywords.Add(string.IsNullOrEmpty(item.WeaponHint) ? "any" : item.WeaponHint);
                    if (item.IsModeUnlock)
                        m_unlockedModeKeywords.Add(string.IsNullOrEmpty(item.WeaponHint) ? "any" : item.WeaponHint);
                    if (item.IsAmmoUpgrade)
                        m_unlockedAmmoKeywords.Add(string.IsNullOrEmpty(item.WeaponHint) ? "any" : item.WeaponHint);
                    if (item.IsBladeUpgrade)
                        m_ownsBladeUpgrade = true;
                    if (item.IsShoulderUnlock)
                        m_ownsShoulderEquipment = true;
                    if (item.IsHookUnlock)
                        m_ownsHookEquipment = true;
                    if (item.IsDashUpgrade)
                        m_ownsDashUpgrade = true;

                    // Promptly persist session & publish telemetry when Assist bridge is active so live log shows the purchase!
                    m_sessionDirty = true;
                    SaveSessionStateToAssistDir();
                    MaybeUpdateAssistBridge(world, player, forceTelemetry: true);
                }
                else
                {
                    // Rejected by mod ACS ("Already have", "Only in P2W mode", "Primary Upgrade Required", "Full on ammo")
                    m_storeRejectionsCount++;
                    item.RejectCount++;
                    item.RejectedAtPurchaseTotal = m_totalPurchases;
                    item.LastRejectTick = world.Gametick;
                    int backoffSec = item.RejectCount >= 2 ? 180 : 60;
                    item.CooldownUntilTick = world.Gametick + 35 * backoffSec;

                    // General-purpose submenu lockout: if a submenu with zero successes rejects >= 2 non-prerequisite
                    // items (e.g. a mode-gated menu like Pay-2-Win when disabled), stop polling that submenu!
                    if (m_menuSuccessCounts.GetValueOrDefault(item.MenuName) == 0 &&
                        item.Category is StoreCategory.EmergencyAmmo or StoreCategory.EmergencyHealth
                            or StoreCategory.EmergencyArmor or StoreCategory.WeaponAcquire)
                    {
                        int rejects = m_menuRejectCounts.GetValueOrDefault(item.MenuName) + 1;
                        m_menuRejectCounts[item.MenuName] = rejects;
                        if (rejects >= 2)
                            m_disabledStoreMenus.Add(item.MenuName);
                    }
                }
            }

            m_pendingStoreIdx = -1;
            return;
        }

        int rangedShots = CountRangedAmmoShots(world, player);
        bool ammoEmergency = rangedShots <= 10 && !player.Inventory.IsPowerupActive(PowerupType.InfiniteAmmo);
        bool healthEmergency = player.Health < 45;
        bool armorLow = player.Armor < 35;
        bool emergency = ammoEmergency || healthEmergency;
        bool busyInstantSwitch = (player.ScriptCheatsMask & 1024) != 0;

        // Allow urgent ammo/health purchases right away (even during map-entry weapon animations like Start_Blade);
        // wait for map startup & instant-switch animations to finish before buying non-emergency upgrades.
        if (emergency)
        {
            if (world.Gametick < 4)
                return;
        }
        else if (world.Gametick < 18 || busyInstantSwitch)
        {
            return;
        }

        int evalInterval = emergency ? 6 : 28;
        if (world.Gametick - m_lastStoreEvalTick < evalInterval)
            return;
        m_lastStoreEvalTick = world.Gametick;

        // Avoid non-emergency shopping right in the middle of intense low-HP combat
        if (!emergency && combatTarget != null && player.Health < 70)
            return;

        // Compute XP & Power Node savings targets for unpurchased one-time permanent weapon/equipment upgrades
        // so repeatable capacity upgrades (+25 Max Ammo for 3 PN) and temporary combat powerups NEVER starve
        // permanent weapon/ammo/altfire upgrades!
        ComputePendingUpgradeReserves(world, player, nodes, out bool hasPendingNodeUpgrade, out int nextNodeTarget, out int xpReserve);

        int bestIdx = -1;
        int bestScore = int.MinValue;

        for (int i = 0; i < m_storeItems.Count; i++)
        {
            var item = m_storeItems[i];
            if (item.Purchased)
                continue;
            if (m_disabledStoreMenus.Contains(item.MenuName))
                continue;
            if (!string.IsNullOrEmpty(item.GateCVarName) && !IsModGateCVarEnabled(world, item.GateCVarName))
                continue;
            if (busyInstantSwitch && item.Category == StoreCategory.WeaponAcquire)
                continue;
            if (world.Gametick < item.CooldownUntilTick)
            {
                // Allow retrying prerequisite-gated permanent upgrades (e.g. Secondary Altfire, Vortex Grenade,
                // High Powered Ballista) once another purchase succeeds and a short settle delay has elapsed.
                bool canRetryPrereq = item.Category == StoreCategory.PermanentUpgrade && item.IsOneTime &&
                                      item.RejectCount < 8 && item.RejectedAtPurchaseTotal >= 0 &&
                                      m_totalPurchases > item.RejectedAtPurchaseTotal &&
                                      world.Gametick - item.LastRejectTick >= 35 * 8;
                if (!canRetryPrereq)
                    continue;
            }
            if (xp < item.XpCost || nodes < item.PowerNodeCost || keys < item.KeyCost || lives < item.ExtraLifeCost)
                continue;

            int score = ScoreStoreCandidate(player, item, xp, nodes, keys, ammoEmergency, healthEmergency, armorLow,
                combatTarget != null, hasPendingNodeUpgrade, nextNodeTarget, xpReserve);
            if (score > bestScore)
            {
                bestScore = score;
                bestIdx = i;
            }
        }

        if (bestIdx < 0)
            return;

        var chosen = m_storeItems[bestIdx];
        m_pendingStoreIdx = bestIdx;
        m_pendingStoreTick = world.Gametick;
        m_pendingXp = xp;
        m_pendingNodes = nodes;
        m_pendingKeys = keys;
        m_pendingLives = lives;

        ExecuteModCommandInWorld(world, player, chosen.RawCommand);
    }

    private void ComputePendingUpgradeReserves(
        WorldBase world,
        Player player,
        int currentNodes,
        out bool hasPendingNodeUpgrade,
        out int nextNodeTarget,
        out int xpReserve)
    {
        hasPendingNodeUpgrade = false;
        nextNodeTarget = int.MaxValue;
        xpReserve = 0;

        for (int i = 0; i < m_storeItems.Count; i++)
        {
            var item = m_storeItems[i];
            if (item.Purchased || !item.IsOneTime || item.Category != StoreCategory.PermanentUpgrade)
                continue;
            if (m_disabledStoreMenus.Contains(item.MenuName))
                continue;
            if (!string.IsNullOrEmpty(item.GateCVarName) && !IsModGateCVarEnabled(world, item.GateCVarName))
                continue;
            if (item.RejectCount >= 5)
                continue;

            // Focus savings targets on upgrades for weapons we actually own (or weapon-agnostic abilities/equipment)
            bool relevantToCurrentLoadout = string.IsNullOrEmpty(item.WeaponHint) ||
                                            PlayerOwnsWeaponMatchingHint(player, item.WeaponHint);
            if (!relevantToCurrentLoadout)
                continue;

            if (item.PowerNodeCost > 0)
            {
                hasPendingNodeUpgrade = true;
                if (item.PowerNodeCost > currentNodes && item.PowerNodeCost < nextNodeTarget)
                    nextNodeTarget = item.PowerNodeCost;
            }

            if (item.XpCost > 0 && item.PowerNodeCost <= currentNodes + 8)
            {
                if (item.XpCost > xpReserve)
                    xpReserve = item.XpCost;
            }
        }

        if (nextNodeTarget == int.MaxValue)
            nextNodeTarget = hasPendingNodeUpgrade ? 10 : 0;
        if (xpReserve > 20000)
            xpReserve = 20000;
    }

    private static int ScoreStoreCandidate(
        Player player,
        StoreItem item,
        int xp,
        int nodes,
        int keys,
        bool ammoEmergency,
        bool healthEmergency,
        bool armorLow,
        bool inCombat,
        bool hasPendingNodeUpgrade,
        int nextNodeTarget,
        int xpReserve)
    {
        switch (item.Category)
        {
            case StoreCategory.EmergencyAmmo:
                if (!ammoEmergency)
                    return int.MinValue;
                // Prefer Infinite Ammo (works in ALL modes & gives minutes of unlimited firepower!)
                // over single P2W ammo packs (used when XP < 2500, matched to owned weapon ammo types).
                if (item.ItemName.Contains("Infinite", StringComparison.OrdinalIgnoreCase))
                    return 1200;
                if (!PlayerOwnsAmmoPackWeapon(player, item.ItemName))
                    return int.MinValue;
                return 1100;

            case StoreCategory.EmergencyHealth:
                if (!healthEmergency)
                    return int.MinValue;
                return item.BasePriority + (player.Health < 25 ? 100 : 0);

            case StoreCategory.EmergencyArmor:
                if (!armorLow || ammoEmergency || healthEmergency)
                    return int.MinValue;
                return item.BasePriority;

            case StoreCategory.WeaponAcquire:
                if (ammoEmergency && !PlayerOwnsWeaponMatchingHint(player, item.WeaponHint))
                    return item.BasePriority + 60;
                if (PlayerOwnsWeaponMatchingHint(player, item.WeaponHint))
                    return int.MinValue;
                return item.BasePriority;

            case StoreCategory.PermanentUpgrade:
            {
                bool isMaxAmmo = item.ItemName.Contains("Max Ammo", StringComparison.OrdinalIgnoreCase);
                if (ammoEmergency && isMaxAmmo)
                    return 920; // Raises ammo cap and grants bonus ammo/BFG core!
                if (ammoEmergency || healthEmergency)
                    return item.ItemName.Contains("Regeneration", StringComparison.OrdinalIgnoreCase) && healthEmergency
                        ? 900
                        : int.MinValue;

                // Protect Power Nodes and XP from repeatable capacity upgrades (+25 Max Ammo / +25 Max Health)
                // whenever unpurchased one-time weapon/ammo/altfire/ability upgrades are still waiting!
                if (!item.IsOneTime)
                {
                    if (item.PowerNodeCost > 0 && hasPendingNodeUpgrade && nodes < nextNodeTarget + 6)
                        return int.MinValue;
                    if (item.XpCost > 0 && xp - item.XpCost < xpReserve + 5000)
                        return int.MinValue;
                }

                int score = item.BasePriority;
                if (!string.IsNullOrEmpty(item.WeaponHint))
                {
                    if (PlayerOwnsWeaponMatchingHint(player, item.WeaponHint))
                        score += 120;
                    else
                        score -= 180; // Strongly prefer upgrading weapons we currently carry!
                }
                if (!item.IsOneTime)
                    score -= 180;
                return score;
            }

            case StoreCategory.CombatPowerup:
            {
                if (healthEmergency && item.ItemName.Equals("Invulnerability", StringComparison.OrdinalIgnoreCase))
                    return 930;
                if (ammoEmergency || healthEmergency)
                    return int.MinValue;

                // Preserve XP for unpurchased permanent weapon/ammo/altfire upgrades first!
                // Only spend on temporary powerups / lootboxes out of genuine surplus above xpReserve.
                int minNeededXp = Math.Max(4000, xpReserve + item.XpCost);
                if (xp < minNeededXp && xp < 25000)
                    return int.MinValue;
                if (item.ItemName.Contains("Damage", StringComparison.OrdinalIgnoreCase) ||
                    item.ItemName.Contains("Fast Weapons", StringComparison.OrdinalIgnoreCase))
                    return inCombat ? item.BasePriority + 60 : int.MinValue;
                if (item.ItemName.Equals("Lootbox", StringComparison.OrdinalIgnoreCase))
                    return xp >= Math.Max(10000, xpReserve + 5000) ? item.BasePriority : int.MinValue;
                return xp >= Math.Max(15000, xpReserve + item.XpCost) ? item.BasePriority : int.MinValue;
            }

            case StoreCategory.UtilityConversion:
            {
                if (item.IsSell && item.KeyCost > 0)
                {
                    // Emergency: sell a spare LootboxKey for +10,000 XP if out of ammo and short on XP!
                    if (ammoEmergency && xp < 2500 && item.ItemName.Contains("Xp", StringComparison.OrdinalIgnoreCase))
                        return 940;
                    // Convert spare LootboxKeys into Power Nodes to unlock weapon upgrades much faster!
                    if (item.ItemName.Contains("Power Node", StringComparison.OrdinalIgnoreCase) &&
                        ((hasPendingNodeUpgrade && nodes < nextNodeTarget && keys >= 1) || (keys >= 2 && nodes < 20)))
                        return item.BasePriority + 500;
                    return int.MinValue;
                }
                // Convert surplus XP into Power Nodes whenever saving for an unpurchased Power Node weapon upgrade
                if (hasPendingNodeUpgrade && nodes < nextNodeTarget &&
                    xp >= Math.Max(15000, Math.Min(20000, xpReserve) + item.XpCost))
                    return item.BasePriority + 520;
                if (xp >= 24000 && nodes < 25)
                    return item.BasePriority + 460;
                return int.MinValue;
            }

            default:
                return int.MinValue;
        }
    }

    private static bool PlayerOwnsAmmoPackWeapon(Player player, string packName)
    {
        var owned = player.Inventory.Weapons.GetOwnedWeapons();
        for (int i = 0; i < owned.Count; i++)
        {
            string at = owned[i].Definition.Properties.Weapons.AmmoType;
            if (string.IsNullOrEmpty(at))
                continue;
            if (packName.Equals("Bullets", StringComparison.OrdinalIgnoreCase) && at.Contains("Clip", StringComparison.OrdinalIgnoreCase))
                return true;
            if (packName.Equals("Shells", StringComparison.OrdinalIgnoreCase) && at.Contains("Shell", StringComparison.OrdinalIgnoreCase))
                return true;
            if (packName.Equals("Rockets", StringComparison.OrdinalIgnoreCase) && at.Contains("Rocket", StringComparison.OrdinalIgnoreCase))
                return true;
            if (packName.Equals("Cells", StringComparison.OrdinalIgnoreCase) && at.Contains("Cell", StringComparison.OrdinalIgnoreCase))
                return true;
            if (packName.Equals("Fuel", StringComparison.OrdinalIgnoreCase) && at.Contains("Fuel", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private void ApplyModAbilitiesAndAltFire(
        WorldBase world,
        Player player,
        TickCommand cmd,
        Entity? combatTarget,
        bool hasDodge,
        Vec2D dodgeVec,
        bool inJumpManeuver)
    {
        // Emit any in-progress multi-tic +User1..3 button pulses cleanly
        if (m_user1PulseTicks > 0)
        {
            cmd.Add(TickCommands.User1);
            m_user1PulseTicks--;
        }
        if (m_user2PulseTicks > 0)
        {
            cmd.Add(TickCommands.User2);
            m_user2PulseTicks--;
        }
        if (m_user3PulseTicks > 0)
        {
            cmd.Add(TickCommands.User3);
            m_user3PulseTicks--;
        }

        // Continue any active AltAttack charge/burst cleanly, cancelling immediately if weapon changed or player died/switched
        if (m_altFireHoldTicks > 0)
        {
            bool altAborted = player.IsDead() || player.IsFrozen() || player.PendingWeapon != null ||
                              (player.ScriptCheatsMask & (1024 | 2048)) != 0 || player.Weapon == null ||
                              (m_pendingAltOriginWeapon != null &&
                               !player.Weapon.Definition.Name.Equals(m_pendingAltOriginWeapon, StringComparison.OrdinalIgnoreCase));
            if (altAborted)
            {
                m_altFireHoldTicks = 0;
            }
            else
            {
                cmd.Remove(TickCommands.Attack);
                cmd.Add(TickCommands.AltAttack);
                m_altFireHoldTicks--;
                if (m_altFireHoldTicks == 0)
                    m_lastAltFireTick = world.Gametick;
            }
        }

        // Detect weapon-transform AltFires (e.g. PerkPistol -> DualPistol) so we stay transformed instead of toggling back!
        if (m_pendingAltOriginWeapon != null && player.Weapon != null)
        {
            if (world.Gametick - m_pendingAltOriginTick <= 24)
            {
                if (!player.Weapon.Definition.Name.Equals(m_pendingAltOriginWeapon, StringComparison.OrdinalIgnoreCase) &&
                    player.WeaponSlot == m_pendingAltOriginSlot)
                {
                    m_altTransformedWeapons.Add(player.Weapon.Definition.Name);
                    m_pendingAltOriginWeapon = null;
                    m_sessionDirty = true;
                }
            }
            else
            {
                m_pendingAltOriginWeapon = null;
            }
        }

        // Self-detect shoulder cannon unlock if an earlier probe triggered instant-switch (ScriptCheatsMask bit 1024)
        if (!m_ownsShoulderEquipment && world.Gametick - m_lastShoulderProbeTick <= 4 && (player.ScriptCheatsMask & 1024) != 0)
        {
            m_ownsShoulderEquipment = true;
            m_sessionDirty = true;
        }

        bool busySwitching = player.PendingWeapon != null || (player.ScriptCheatsMask & (1024 | 2048)) != 0;
        if (busySwitching || player.IsDead() || player.IsFrozen())
            return;

        // 1. Special Ammo Type (+User2):
        //    Do NOT blindly toggle newly-purchased upgrades OFF (mods like Doom EXP already enable Heatseeking
        //    Rockets, Blackhole Grenades, and High Powered Ballista at purchase!). Only pulse +User2 if the weapon's
        //    live Fire/AltFire states do NOT yet take an upgraded inventory branch, OR to occasionally alternate ammo
        //    types interchangeably during extended combat.
        if (m_hasUser2Ability && m_unlockedAmmoKeywords.Count > 0 && player.Weapon != null && m_user2PulseTicks == 0 &&
            world.Gametick - m_lastUser2ToggleTick >= 35 * 4)
        {
            string wName = player.Weapon.Definition.Name;
            if (WeaponMatchesAnyKeyword(player.Weapon, m_unlockedAmmoKeywords))
            {
                var pEval = EvaluateWeaponFireState(world, player, player.Weapon, altFire: false);
                var aEval = player.Weapon.HasAltFire ? EvaluateWeaponFireState(world, player, player.Weapon, altFire: true) : default;
                bool upgradedActive = pEval.HasActiveUpgradeBranch || aEval.HasActiveUpgradeBranch;
                if (!upgradedActive && !m_ammoToggledWeapons.Contains(wName))
                {
                    m_ammoToggledWeapons.Add(wName);
                    m_user2PulseTicks = 2;
                    m_lastUser2ToggleTick = world.Gametick;
                    cmd.Add(TickCommands.User2);
                    m_weaponModeChangesCount++;
                    m_abilitiesUsedCount++;
                }
                else if (upgradedActive)
                {
                    m_ammoToggledWeapons.Add(wName);
                }
            }
        }

        bool weaponBusyAltFire = m_altFireHoldTicks > 0 ||
                                 (player.Weapon != null && player.Weapon.IsAltFire && !(player.Weapon.ReadyToFire && player.Weapon.ReadyToAltFire));

        // 2. Auto-transform base Slot-2 pistol once via AltAttack ONLY if we don't already own a higher-subslot
        //    upgraded pistol (e.g. DualPistol is SubSlot 1 and already selected by TrySelectBestWeapon — never toggle it back!)
        if (player.Weapon != null && player.WeaponSlot == 2 && player.Weapon.HasAltFire &&
            player.Weapon.ReadyToFire && player.Weapon.ReadyToAltFire && !weaponBusyAltFire &&
            player.Inventory.Weapons.GetWeaponSlot(player.Weapon.Definition).SubSlot == 0 &&
            !OwnsHigherSubSlotInSlot(player, 2) &&
            !m_altTransformedWeapons.Contains(player.Weapon.Definition.Name) &&
            WeaponMatchesAnyKeyword(player.Weapon, m_unlockedAltKeywords) &&
            world.Gametick - m_lastAltFireTick >= 40)
        {
            m_pendingAltOriginWeapon = player.Weapon.Definition.Name;
            m_pendingAltOriginSlot = player.WeaponSlot;
            m_pendingAltOriginTick = world.Gametick;
            m_lastAltFireTick = world.Gametick;
            m_altFireHoldTicks = 1;
            cmd.Remove(TickCommands.Attack);
            cmd.Add(TickCommands.AltAttack);
            m_abilitiesUsedCount++;
            return;
        }

        // 3. Mod Dash (+User3): use once Dash Attack is unlocked or as a low-HP emergency evade,
        //    ONLY on wide flat open ground with zero cliffs, walls, or explosive barrels in the thrust envelope!
        if (m_hasUser3Ability && hasDodge && (m_ownsDashUpgrade || player.Health < 55) &&
            player.OnGround && !inJumpManeuver &&
            m_user3PulseTicks == 0 && world.Gametick - m_lastDashTick >= 140)
        {
            var lockDefs = world.ArchiveCollection.Definitions.LockDefinitions;
            Vec2D fwd = new(Math.Cos(player.AngleRadians), Math.Sin(player.AngleRadians));
            Vec2D right = new(fwd.Y, -fwd.X);
            Vec2D dashFwd = new(player.Position.X + fwd.X * 160.0, player.Position.Y + fwd.Y * 160.0);
            Vec2D dashDodge = new(player.Position.X + dodgeVec.X * 160.0, player.Position.Y + dodgeVec.Y * 160.0);
            bool wideSafeFloor =
                IsDirectionCliffSafe(world, player, dodgeVec, lookDist: 180.0, useWhiskers: true, maxWhiskerDist: 48.0, lockDefs) &&
                IsDirectionCliffSafe(world, player, fwd, lookDist: 180.0, useWhiskers: true, maxWhiskerDist: 48.0, lockDefs) &&
                IsDirectionCliffSafe(world, player, new Vec2D(-fwd.X, -fwd.Y), lookDist: 140.0, useWhiskers: false, maxWhiskerDist: 32.0, lockDefs) &&
                IsDirectionCliffSafe(world, player, right, lookDist: 140.0, useWhiskers: false, maxWhiskerDist: 32.0, lockDefs) &&
                IsDirectionCliffSafe(world, player, new Vec2D(-right.X, -right.Y), lookDist: 140.0, useWhiskers: false, maxWhiskerDist: 32.0, lockDefs) &&
                !IsRayBlockedBySolidLine(world, player, player.Position.XY, dashDodge, player.Position.Z, lockDefs);
            if (wideSafeFloor &&
                !IsNearExplosiveBarrel(world, player.Position.XY, 200.0) &&
                !IsNearExplosiveBarrel(world, dashFwd, 160.0) &&
                !IsNearExplosiveBarrel(world, dashDodge, 160.0))
            {
                m_user3PulseTicks = 2;
                cmd.Add(TickCommands.User3);
                m_lastDashTick = world.Gametick;
                m_abilitiesUsedCount++;
            }
        }

        if (combatTarget == null || m_liftState == LiftRideState.RidingUp)
            return;

        Vec2D toEnemy = combatTarget.Position.XY - player.Position.XY;
        double dist = Math.Max(1.0, toEnemy.Length());
        bool hasClearShot = m_currentAimSolution.HasClearShot;
        Vec2D toAim = hasClearShot ? (m_currentAimSolution.AimPoint.XY - player.Position.XY) : toEnemy;
        double yawDiff = Math.Abs(NormalizeAngle(Math.Atan2(toAim.Y, toAim.X) - player.AngleRadians));
        double dz = Math.Abs(combatTarget.Position.Z - player.Position.Z);
        bool holdingMelee = IsMeleeWeapon(player.Weapon);

        // 3b. Shotgun Grapple Hook (+User1) once unlocked, on safe flat ground with clear target ahead
        if (m_hasUser1Ability && m_ownsHookEquipment && player.WeaponSlot == 3 && hasClearShot &&
            m_user1PulseTicks == 0 && world.Gametick - m_lastHookTick >= 210 &&
            yawDiff <= 0.22 && dist >= 200.0 && dist <= 420.0 && dz <= MaxStepUpHeight &&
            !IsNearExplosiveBarrel(world, combatTarget.Position.XY, 140.0))
        {
            Vec2D toEnemyDir = new(toEnemy.X / dist, toEnemy.Y / dist);
            if (IsDirectionCliffSafe(world, player, toEnemyDir, lookDist: Math.Min(dist, 220.0), useWhiskers: true, maxWhiskerDist: 40.0,
                    world.ArchiveCollection.Definitions.LockDefinitions))
            {
                m_user1PulseTicks = 2;
                cmd.Add(TickCommands.User1);
                m_lastHookTick = world.Gametick;
                m_abilitiesUsedCount++;
                return;
            }
        }

        // 4. Glory Kill / Doom Blade / Waveslash active ability
        //    - Fires immediately on staggered close targets for Glory Kill finishers
        //    - Fires ranged Waveslash (zero ammo!) once Doom Blade upgrade is purchased
        //    - Fires close blade kick when in melee mode (never interrupting loaded gunfire next to explosive barrels!)
        if (m_bladeAbilityCmd != null && yawDiff <= 0.30 && m_pendingStoreIdx < 0)
        {
            bool nearBarrel = IsNearExplosiveBarrel(world, player.Position.XY, 150.0) ||
                              IsNearExplosiveBarrel(world, combatTarget.Position.XY, 150.0);
            bool staggeredClose = !nearBarrel && dist <= 84.0 && dz <= MaxStepUpHeight &&
                                  yawDiff <= 0.22 && world.Gametick - m_lastBladeTick >= 70 &&
                                  IsTargetStaggered(combatTarget);
            bool closeMeleeBlade = holdingMelee && !nearBarrel && dist <= 84.0 && dz <= MaxStepUpHeight && world.Gametick - m_lastBladeTick >= 105;
            bool rangedWave = m_ownsBladeUpgrade && hasClearShot && !nearBarrel && dist <= 340.0 && world.Gametick - m_lastBladeTick >= 120;
            if (staggeredClose || closeMeleeBlade || rangedWave)
            {
                ExecuteModCommandInWorld(world, player, m_bladeAbilityCmd);
                m_lastBladeTick = world.Gametick;
                m_abilitiesUsedCount++;
                return;
            }
        }

        // 5. Shoulder Cannon / secondary mounted ability (with periodic CannonMode cycling across Flame/Grenade/Ice)
        if (m_shoulderAbilityCmd != null && hasClearShot && yawDiff <= 0.25 && dist <= 340.0 && m_pendingStoreIdx < 0)
        {
            bool readyOwned = m_ownsShoulderEquipment && world.Gametick - m_lastShoulderTick >= 140;
            bool periodicProbe = !m_ownsShoulderEquipment && m_storeItems.Count > 0 && world.Gametick - m_lastShoulderProbeTick >= 35 * 45;
            if (readyOwned || periodicProbe)
            {
                if (readyOwned && m_shoulderModeCmd != null && ++m_shoulderFiresSinceModeCycle >= 2 && dist >= 190.0)
                {
                    m_shoulderFiresSinceModeCycle = 0;
                    ExecuteModCommandInWorld(world, player, m_shoulderModeCmd);
                    m_weaponModeChangesCount++;
                }
                ExecuteModCommandInWorld(world, player, m_shoulderAbilityCmd);
                m_lastShoulderTick = world.Gametick;
                m_lastShoulderProbeTick = world.Gametick;
                if (m_ownsShoulderEquipment)
                    m_abilitiesUsedCount++;
                return;
            }
        }

        // 6. State-driven Mod Weapon AltFire & Interchangeable Weapon Mode switching (ChangeWepMode):
        //    - Evaluates live AltFire state against player inventory so unlocked upgrades work automatically
        //      (even on loaded savegames!), never spamming locked/dry/already-active AltFires.
        //    - Automatically toggles ChangeWepMode when an AltFire mode is out of ammo (e.g. Rocket Mini Nuke
        //      < 25 rockets, Plasma Stunbomb < 10 cells, Chaingun Shield < 20 clips) or unsafe at close range
        //      (e.g. Shotgun Grenade Launcher < 190u, Rocket Mini Nuke < 360u).
        //    - Periodically alternates modes via ChangeWepMode on multi-mode weapons so both Primary & Secondary
        //      weapon modes (and CryoBow Cluster vs Single Bolt) are used interchangeably!
        if (player.Weapon != null && player.WeaponSlot != 2 && !IsMeleeWeapon(player.Weapon) &&
            player.Weapon.HasAltFire && !weaponBusyAltFire &&
            !m_altTransformedWeapons.Contains(player.Weapon.Definition.Name))
        {
            var altEval = player.CheckAltAmmo()
                ? EvaluateWeaponFireState(world, player, player.Weapon, altFire: true)
                : default;

            bool nearBarrel = IsNearExplosiveBarrel(world, player.Position.XY, 140.0);
            bool unsafeCloseNuke = altEval.CanFire && altEval.IsExplosive && altEval.EffectiveAmmoCost >= 20 && dist < 360.0;
            bool unsafeCloseGrenade = altEval.CanFire && altEval.IsExplosive && player.WeaponSlot == 3 && (dist < 190.0 || nearBarrel);

            // Auto-recover mode via ChangeWepMode if current AltFire mode lacks ammo or is unsafe at close range
            if (m_weaponModeCmd != null && m_pendingStoreIdx < 0 &&
                world.Gametick - m_lastWeaponModeToggleTick >= 70 &&
                (altEval.FailedDueToAmmoPrint || unsafeCloseNuke || unsafeCloseGrenade))
            {
                ExecuteModCommandInWorld(world, player, m_weaponModeCmd);
                m_lastWeaponModeToggleTick = world.Gametick;
                m_weaponModeChangesCount++;
                m_abilitiesUsedCount++;
                return;
            }

            // Proactive interchangeable mode cycling on weapons with unlocked secondary modes (e.g. Burst <-> Grenade,
            // 12-Shell <-> Dragon Breath, 10Rn <-> Shield, Railgun <-> Stunbomb, CryoBow Bolt <-> Cluster)
            if (m_weaponModeCmd != null && m_pendingStoreIdx < 0 &&
                world.Gametick - m_lastWeaponModeToggleTick >= 35 * 7 &&
                WeaponMatchesAnyKeyword(player.Weapon, m_unlockedModeKeywords) &&
                (m_altFireUsesOnWeapon >= 2 || m_weaponContinuousUseTicks >= 35 * 6))
            {
                string ammoType = player.Weapon.Definition.Properties.Weapons.AmmoType;
                int ammoAmt = !string.IsNullOrEmpty(ammoType) ? player.Inventory.Amount(ammoType) : 999;
                bool safeToAlternate = dist >= 220.0 && !nearBarrel &&
                                       (player.Inventory.IsPowerupActive(PowerupType.InfiniteAmmo) || ammoAmt >= 25);
                if (safeToAlternate)
                {
                    m_altFireUsesOnWeapon = 0;
                    ExecuteModCommandInWorld(world, player, m_weaponModeCmd);
                    m_lastWeaponModeToggleTick = world.Gametick;
                    m_weaponModeChangesCount++;
                    m_abilitiesUsedCount++;
                    return;
                }
            }

            // Fire AltFire only from an idle ready weapon (never hijacking mid-reload WRF_NOPRIMARY frames!),
            // clearing primary Attack on the same tick so A_WeaponReady enters AltFire cleanly instead of colliding.
            int altCooldown = altEval.IsChargeRelease ? 180 : 70;
            bool chargeWindowOk = !altEval.IsChargeRelease ||
                                  (m_weaponContinuousUseTicks >= 28 && m_weaponContinuousUseTicks < 165);
            if (altEval.CanFire && player.Weapon.ReadyToFire && player.Weapon.ReadyToAltFire &&
                chargeWindowOk && world.Gametick - m_lastAltFireTick >= altCooldown)
            {
                bool safeFromSplash = !altEval.IsExplosive ||
                                      (altEval.EffectiveAmmoCost >= 20
                                          ? (dist >= 380.0 && !nearBarrel)
                                          : (dist >= 190.0 && !nearBarrel));
                bool aimedOrDefensive = altEval.IsDefensive || (hasClearShot && yawDiff <= AimFireToleranceYaw);
                bool goodTarget = altEval.IsDefensive
                    ? (player.Health < 120 || combatTarget.Health >= 100)
                    : altEval.IsChargeRelease
                        ? (combatTarget.Health >= 180 && dist >= 180.0)
                        : (combatTarget.Health >= 90 || player.Health < 70 || dist >= 220.0);

                if (aimedOrDefensive && safeFromSplash && goodTarget)
                {
                    m_pendingAltOriginWeapon = player.Weapon.Definition.Name;
                    m_pendingAltOriginSlot = player.WeaponSlot;
                    m_pendingAltOriginTick = world.Gametick;
                    m_lastAltFireTick = world.Gametick;
                    // Charge-release AltFires (e.g. CryoBow Charge1) hold AltAttack across their windup (~34 tics)
                    // before releasing; instant AltFires pulse 2 tics.
                    m_altFireHoldTicks = altEval.IsChargeRelease ? 34 : 2;
                    m_altFireUsesOnWeapon++;
                    cmd.Remove(TickCommands.Attack);
                    cmd.Add(TickCommands.AltAttack);
                    m_abilitiesUsedCount++;
                }
            }
        }
    }

    private static bool OwnsHigherSubSlotInSlot(Player player, int targetSlot)
    {
        var owned = player.Inventory.Weapons.GetOwnedWeapons();
        for (int i = 0; i < owned.Count; i++)
        {
            var slotInfo = player.Inventory.Weapons.GetWeaponSlot(owned[i].Definition);
            if (slotInfo.Slot == targetSlot && slotInfo.SubSlot > 0)
                return true;
        }
        return false;
    }

    private static bool WeaponMatchesAnyKeyword(Weapon weapon, HashSet<string> keywords)
    {
        if (keywords.Count == 0)
            return false;
        if (keywords.Contains("any"))
            return true;

        foreach (string kw in keywords)
        {
            if (WeaponMatchesHint(weapon, kw))
                return true;
        }
        return false;
    }

    private static bool IsNearExplosiveBarrel(WorldBase world, Vec2D pos, double radius) =>
        TryGetNearestExplosiveBarrel(world, pos, radius, out _);

    private static bool TryGetNearestExplosiveBarrel(WorldBase world, Vec2D pos, double radius, out Vec2D nearestBarrelPos)
    {
        double bestDistSq = radius * radius;
        nearestBarrelPos = Vec2D.Zero;
        bool found = false;

        for (var e = world.EntityManager.Head; e != null; e = e.Next)
        {
            if (e.IsDisposed || e.IsDead() || !e.Flags.Shootable() || e.Flags.CountKill() || e.IsPlayer)
                continue;
            if (e.Definition.Name.Contains("Barrel", StringComparison.OrdinalIgnoreCase))
            {
                double dSq = pos.DistanceSquared(e.Position.XY);
                if (dSq <= bestDistSq)
                {
                    bestDistSq = dSq;
                    nearestBarrelPos = e.Position.XY;
                    found = true;
                }
            }
        }
        return found;
    }

    private static bool IsTargetStaggered(Entity target)
    {
        var list = target.ScriptInventory;
        if (list == null || list.Count == 0)
            return false;

        for (int i = 0; i < list.Count; i++)
        {
            var obj = list[i];
            if (!obj.IsDestroyed && obj.Class.Name.Contains("Stagger", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static void ExecuteModCommandInWorld(WorldBase world, Player player, string rawCommand)
    {
        if (string.IsNullOrWhiteSpace(rawCommand))
            return;

        var expanded = world.ArchiveCollection.Definitions.KeyConf.ExpandCommands(rawCommand);
        for (int i = 0; i < expanded.Count; i++)
        {
            string cmd = expanded[i];
            if (string.IsNullOrWhiteSpace(cmd))
                continue;

            int space = cmd.IndexOf(' ');
            string verb = space >= 0 ? cmd[..space] : cmd;
            string rest = space >= 0 ? cmd[(space + 1)..].Trim() : string.Empty;

            if (verb.Equals("pukename", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(rest))
            {
                string[] parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length == 0)
                    continue;

                string scriptName = parts[0].Trim('"');
                uint[] scriptArgs = parts.Length > 1 ? ParseScriptArgs(parts, 1) : [];
                var threadInfo = WorldExecutor.CreateThreadInfoData(player, null, true);
                world.AcsExecutor.ScriptStart(scriptName, 0, (uint)world.MapInfo.LevelNumber, scriptArgs, threadInfo);
            }
            else if (verb.Equals("puke", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(rest))
            {
                string[] parts = rest.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length > 0 && int.TryParse(parts[0], out int scriptNum))
                {
                    uint[] scriptArgs = parts.Length > 1 ? ParseScriptArgs(parts, 1) : [];
                    var threadInfo = WorldExecutor.CreateThreadInfoData(player, null, true);
                    world.AcsExecutor.ScriptStart(unchecked((uint)scriptNum), 0, (uint)world.MapInfo.LevelNumber, scriptArgs, threadInfo);
                }
            }
            else if (verb.Equals("netevent", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(rest))
            {
                int argEnd = rest.IndexOf(' ');
                string evName = (argEnd >= 0 ? rest[..argEnd] : rest).Trim('"');
                world.ZScriptRuntime?.Events.OnNetworkEvent(player.PlayerNumber, evName, isManual: true);
            }
        }
    }

    private static uint[] ParseScriptArgs(string[] parts, int startIdx)
    {
        int count = Math.Min(4, Math.Max(0, parts.Length - startIdx));
        if (count == 0)
            return [];

        uint[] args = new uint[count];
        for (int i = 0; i < count; i++)
        {
            if (int.TryParse(parts[startIdx + i], out int val))
                args[i] = unchecked((uint)val);
        }
        return args;
    }
}
