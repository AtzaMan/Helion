using System;
using System.Collections.Generic;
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
    public bool DontCorpse;
    public bool NoExplodeFloor;
    public bool InventoryNoScreenBlink;
    public string? BaseInventoryName;
    public EntityDefinition? BaseInventoryDefinition;
    public string DehackedName = string.Empty;
    public bool DefinitionSet;
    public bool IgnoreVanillaSpriteLookup;
    public bool ValidForMonsterCloset;
    public bool ValidForConditionalMonsterCloset;
    public bool ValidForSingleFrameIdleLook;
    public bool ExplicitAllowRadiusDmg;

    public EntityFrame? HealFrame;

    public EntityDefinition? MonsterSpeciesDefinition;
    public EntityDefinition BloodDefinition = Default;

    public ZScriptClass? ScriptClass;
    public VmFunction? ScriptDamageFunction;
    public string? DamageExpression;
    public Dictionary<string, double>? DecorateConstants;
    public Dictionary<string, double>? DefaultUserVariables;
    public ZScriptMethodInfo? ScriptTickMethod;
    public ZScriptFieldInfo[]? ScriptActorRefFields;
    public bool IsSpotlight;
    public bool IsDynamicLight;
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
    public bool HasScriptTouch;
    public bool HasScriptUsed;
    public bool HasScriptCanRaise;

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
        IsPlayerPawn = IsType("PlayerPawn");
        IsRandomSpawner = IsType("RandomSpawner");
        IsSpotlight = IsType("Spotlight");
        IsDynamicLight = IsSpotlight || IsType("DynamicLight");
        if (ClassToType.TryGetValue(Name, out var type))
            Type = type;
    }

    /// <summary>
    /// Checks if the definition is a descendant or class of the type
    /// provided.
    /// </summary>
    /// <param name="className">The name of the class, which is case
    /// insensitive.</param>
    /// <returns>True if it is the type, false if not.</returns>
    public bool IsType(string className) => ParentClassLookup.Contains(className);

    public override string ToString() => $"{(string.IsNullOrEmpty(DehackedName) ? Name : DehackedName)} (id = {Id}, editorId = {EditorId})";
}
