using System;
using System.Collections.Generic;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Resources.Definitions.Zdoom;
using Helion.Util;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Entities.Definition.Properties;
using Helion.World.Entities.Definition.States;
using Helion.World.Entities.Inventories;
using Helion.ZScript.Runtime;
using static Helion.Util.Assertion.Assert;

namespace Helion.World.Entities.Definition;

public class EntityDefinition
{
    private static readonly Dictionary<string, EntityType> ClassToType = new(StringComparer.OrdinalIgnoreCase)
    {
        { "BulletPuff", EntityType.BulletPuff },
        { "Blood", EntityType.Blood },
        { Constants.AmbientSound, EntityType.AmbientSound },
        { Constants.MusicChanger, EntityType.MusicChanger },
        { Constants.MapSpot, EntityType.MapSpot },
        { Constants.TeleportDest, EntityType.TeleporDest }
    };

    public static readonly EntityDefinition Default = new(-1, "DEFAULT-NULL", null, []);

    public int Id;
    public int? EditorId;
    public string Name;
    public EntityFlags Flags;
    public ZDoomEntityFlags ZDoomFlags;
    public int RenderFlags;
    public EntityProperties Properties;
    public readonly EntityStates States;
    public readonly IList<string> ParentClassNames;
    public bool IsInventory;
    public bool IsAmmo;
    public bool IsMapPlaceable;
    public readonly bool IsPlayerPawn;
    public readonly bool IsRandomSpawner;
    public EntityType Type;
    public int? SpawnState;
    public int? MissileState;
    public int? MeleeState;
    public int? DeathState;
    public int? XDeathState;
    public int? RaiseState;
    public int? SeeState;
    public int? PainState;
    public int? HealState;
    public int? CrashState;
    public int? XCrashState;
    public bool HasTypedCrashStates;
    public bool HasQueueCorpseState;
    public bool HasCasingCleanupState;
    public bool HasExplodeState;
    internal sbyte SameSpeciesBlockedMeleeState;
    public bool DontCorpse;
    public bool BossDeath;
    public bool NoExplodeFloor;
    public bool BounceOnCeilings;
    public bool UseBounceState;
    public bool CeilingHugger;
    public bool FloorHugger;
    public bool InventoryNoScreenBlink;
    public string? ReplacesName;
    public string? BaseInventoryName;
    public EntityDefinition? BaseInventoryDefinition;
    public string DehackedName = string.Empty;
    public bool DefinitionSet;
    public bool IgnoreVanillaSpriteLookup;
    public bool ValidForMonsterCloset;
    public bool ValidForConditionalMonsterCloset;
    public bool ValidForSingleFrameIdleLook;
    public bool ExplicitAllowRadiusDmg;
    // Only unique per type (thing, weapon, ammo, etc)
    public int DehackedId;

    public EntityFrame? HealFrame;

    public EntityDefinition? MonsterSpeciesDefinition;
    public EntityDefinition BloodDefinition = Default;

    public ZScriptClass? ScriptClass;
    public VmFunction? ScriptDamageFunction;
    public string? DamageExpression;
    public Dictionary<string, double>? DecorateConstants;
    public Dictionary<string, double>? DefaultUserVariables;
    public Dictionary<string, List<string>>? CustomProperties;
    public ZScriptMethodInfo? ScriptTickMethod;
    public ZScriptFieldInfo[]? ScriptActorRefFields;
    public bool IsSpotlight;
    public bool IsDynamicLight;
    public bool IsBossBrain;
    public bool IsExplosiveBarrel;
    public readonly bool IsBarrelCandidate;
    /// <summary>-1 = unchecked, 0 = no GLDEFS object/frame light, 1 = has GLDEFS object or frame Light().</summary>
    public sbyte HasGldefsLightCache = -1;
    internal GldefsDefinition? CachedGldefsSource;
    internal bool CachedGldefsHasNoObjectLights;
    internal Dictionary<long, DynamicLightDefinition[]?>? CachedGldefsObjectLights;
    private ZScriptNameTable? m_stateNameTable;
    private int m_stateNameId0 = int.MinValue;
    private int m_stateFrameIdx0 = -1;
    private int m_stateNameId1 = int.MinValue;
    private int m_stateFrameIdx1 = -1;
    private Dictionary<int, int>? m_stateNameIdCache;

    internal int ResolveStateFrameIndexByNameId(ZScriptNameTable names, int nameId, bool isResolveState)
    {
        int key = (nameId << 1) | (isResolveState ? 1 : 0);
        if (ReferenceEquals(m_stateNameTable, names))
        {
            if (m_stateNameId0 == key)
                return m_stateFrameIdx0;
            if (m_stateNameId1 == key)
                return m_stateFrameIdx1;
            if (m_stateNameIdCache != null && m_stateNameIdCache.TryGetValue(key, out int cachedIdx))
                return cachedIdx;
        }
        else
        {
            m_stateNameTable = names;
            m_stateNameId0 = int.MinValue;
            m_stateNameId1 = int.MinValue;
            m_stateNameIdCache?.Clear();
        }

        string label = names.GetString(nameId);
        int resolvedIdx = -1;
        if (!string.IsNullOrEmpty(label) && !(isResolveState && label.Equals("None", StringComparison.OrdinalIgnoreCase)))
        {
            if (isResolveState && label.Equals("Null", StringComparison.OrdinalIgnoreCase))
                resolvedIdx = Constants.NullFrameIndex;
            else if (States.Labels.TryGetValue(label, out int frameIdx))
                resolvedIdx = frameIdx;
        }

        if (m_stateNameId0 == int.MinValue)
        {
            m_stateNameId0 = key;
            m_stateFrameIdx0 = resolvedIdx;
        }
        else if (m_stateNameId1 == int.MinValue)
        {
            m_stateNameId1 = key;
            m_stateFrameIdx1 = resolvedIdx;
        }
        else
        {
            m_stateNameIdCache ??= [];
            m_stateNameIdCache[key] = resolvedIdx;
        }
        return resolvedIdx;
    }
    public bool HasScriptTickOverride;
    public bool HasScriptDoEffect;
    public bool HasScriptModifyDamage;
    public bool HasScriptPostBeginPlay;
    public bool HasScriptBeginPlay;
    public bool HasScriptOnDestroy;
    public bool HasScriptDamageMobj;
    public bool HasScriptDie;
    public bool HasScriptCanCollideWith;
    public bool HasScriptSpecialMissileHit;
    public bool HasScriptSpecialBounceHit;
    public bool HasScriptTouch;
    public bool HasScriptUsed;
    public bool HasScriptCanRaise;
    public bool HasScriptRandomSpawnerLogic;

    private readonly HashSet<string> ParentClassLookup = new(StringComparer.OrdinalIgnoreCase);

    public EntityDefinition(int id, string name, int? editorId, IList<string> parentClassNames)
    {
        Precondition(!string.IsNullOrEmpty(name), "Cannot have an entity definition with an empty name");

        Id = id;
        Name = name;
        EditorId = editorId;
        Properties = new EntityProperties();
        States = new EntityStates();
        ParentClassNames = parentClassNames;
        foreach (var parentClass in ParentClassNames)
            ParentClassLookup.Add(parentClass);
        IsInventory = IsType(EntityDefinitionType.Inventory);
        IsAmmo = IsType(Inventory.AmmoClassName);
        IsMapPlaceable = editorId.HasValue;
        IsPlayerPawn = IsType("PlayerPawn");
        IsRandomSpawner = IsType("RandomSpawner");
        IsSpotlight = IsType("Spotlight");
        IsDynamicLight = IsSpotlight || IsType("DynamicLight");
        IsBossBrain = editorId == 88 || IsType("BossBrain") || Name.Equals("PB_BossBrain", StringComparison.OrdinalIgnoreCase);
        IsExplosiveBarrel = editorId == 2035 || IsType("ExplosiveBarrel");
        IsBarrelCandidate = ContainsBarrelToken(Name, ParentClassNames);
        if (ClassToType.TryGetValue(Name, out var type))
            Type = type;
    }

    private static bool ContainsBarrelToken(string name, IList<string> parentClassNames)
    {
        if (name.Contains("Barrel", StringComparison.OrdinalIgnoreCase))
            return true;
        for (int i = 0; i < parentClassNames.Count; i++)
        {
            if (parentClassNames[i].Contains("Barrel", StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Checks if the definition is a descendant or class of the type
    /// provided.
    /// </summary>
    /// <param name="className">The name of the class, which is case
    /// insensitive.</param>
    /// <returns>True if it is the type, false if not.</returns>
    public bool IsType(string className) => ParentClassLookup.Contains(className);

    public bool IsType(ReadOnlySpan<char> className) =>
        ParentClassLookup.GetAlternateLookup<ReadOnlySpan<char>>().Contains(className);

    public void ApplyBounceType(DecorateBounceType bounceType)
    {
        Properties.BounceType = bounceType;
        switch (bounceType)
        {
            case DecorateBounceType.None:
                ZDoomFlags &= ~(ZDoomEntityFlags.BounceOnFloors | ZDoomEntityFlags.BounceOnWalls);
                BounceOnCeilings = false;
                break;
            case DecorateBounceType.Heretic:
            case DecorateBounceType.HereticCompat:
                ZDoomFlags = (ZDoomFlags | ZDoomEntityFlags.BounceOnFloors) & ~ZDoomEntityFlags.BounceOnWalls;
                BounceOnCeilings = true;
                break;
            default:
                ZDoomFlags |= ZDoomEntityFlags.BounceOnFloors | ZDoomEntityFlags.BounceOnWalls;
                BounceOnCeilings = true;
                break;
        }
    }

    public override string ToString() => $"{(string.IsNullOrEmpty(DehackedName) ? Name : DehackedName)} (id = {Id}, editorId = {EditorId})";
}
