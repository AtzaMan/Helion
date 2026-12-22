using System;
using System.Collections.Generic;
using System.Linq;
using Helion.Resources.Archives.Collection;
using Helion.Resources.Definitions.Decorate;
using Helion.Util;
using Helion.Util.Container;
using Helion.World.Entities.Inventories;
using NLog;

namespace Helion.World.Entities.Definition.Composer;

/// <summary>
/// Responsible for building up entity definitions from existing decorate
/// definitions.
/// </summary>
/// <remarks>
/// We cannot use the decorate definitions directly because they may be
/// missing important data we need, and the performance hit of checking
/// for nulls or missing values frequently would add up. Further, they
/// lack the information from parent to child (they only hold their own
/// data and leave it up to someone else to piece everything together).
/// All of the inheritance data needs to be compiled into one final class.
/// This type is the one responsible for that.
/// </remarks>
public class EntityDefinitionComposer
{
    private const int RecursiveDefinitionOverflow = 10000;
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    private readonly ArchiveCollection m_archiveCollection;
    private readonly AvailableIndexTracker m_indexTracker = new();
    private readonly Dictionary<string, EntityDefinition> m_definitions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, EntityDefinition> m_definitionsByExactName = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, EntityDefinition> m_ammoReplacementDefinitions = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> m_parentClassNames = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, EntityDefinition>.AlternateLookup<ReadOnlySpan<char>> m_definitionsBySpan;
    private readonly Dictionary<string, EntityDefinition>.AlternateLookup<ReadOnlySpan<char>> m_ammoReplacementDefinitionsBySpan;
    private readonly HashSet<string>.AlternateLookup<ReadOnlySpan<char>> m_parentClassNamesBySpan;
    private readonly List<EntityDefinition> m_listDefinitions = new();
    private readonly List<EntityDefinition> m_ammoDefinitions = new();
    private readonly List<EntityDefinition> m_keyDefinitions = new();
    private readonly Dictionary<int, EntityDefinition> m_editorNumToDefinition = new();
    private readonly DefinitionStateApplier m_definitionStateApplier = new();

    public EntityDefinition? BulletPuffDefinition;

    public EntityDefinitionComposer(ArchiveCollection archiveCollection)
    {
        m_archiveCollection = archiveCollection;
        m_definitionsBySpan = m_definitions.GetAlternateLookup<ReadOnlySpan<char>>();
        m_ammoReplacementDefinitionsBySpan = m_ammoReplacementDefinitions.GetAlternateLookup<ReadOnlySpan<char>>();
        m_parentClassNamesBySpan = m_parentClassNames.GetAlternateLookup<ReadOnlySpan<char>>();
    }

    public bool HasDerivedDefinitions(ReadOnlySpan<char> className) => m_parentClassNamesBySpan.Contains(className);

    private void RecordParentClassNames(EntityDefinition definition)
    {
        var parents = definition.ParentClassNames;
        for (int i = 0; i < parents.Count; i++)
        {
            string parent = parents[i];
            if (!parent.Equals(definition.Name, StringComparison.OrdinalIgnoreCase))
                m_parentClassNames.Add(parent);
        }
    }

    public void LoadAllDefinitions()
    {
        LoadAssetsDefinitions();
        LoadModDefinitions();
    }

    public void LoadAssetsDefinitions()
    {
        List<ActorDefinition> actorDefinitions = m_archiveCollection.Definitions.Decorate.GetActorDefinitions();
        var assetDefs = actorDefinitions.Where(x => x.IsFromAssets);
        ComposeDefinitionBatch(assetDefs);
        ResolveWeaponAmmoAndBulletPuff();
    }

    public void LoadModDefinitions()
    {
        List<ActorDefinition> actorDefinitions = m_archiveCollection.Definitions.Decorate.GetActorDefinitions();
        var modDefs = actorDefinitions.Where(x => !x.IsFromAssets);
        ComposeDefinitionBatch(modDefs);
        ResolveWeaponAmmoAndBulletPuff();
    }

    private void ComposeDefinitionBatch(IEnumerable<ActorDefinition> actorDefinitions)
    {
        var normalDefinitions = new List<ActorDefinition>();
        var replaceDefinitions = new List<ActorDefinition>();
        foreach (var def in actorDefinitions)
        {
            if (string.IsNullOrEmpty(def.Replaces))
                normalDefinitions.Add(def);
            else
                replaceDefinitions.Add(def);
        }

        foreach (var definition in normalDefinitions)
            GetByName(definition.Name);

        foreach (var definition in replaceDefinitions)
            GetByName(definition.Name);
    }

    private void ResolveWeaponAmmoAndBulletPuff()
    {
        foreach (var def in m_listDefinitions)
        {
            string ammoType = !string.IsNullOrEmpty(def.Properties.Weapons.AmmoType)
                ? def.Properties.Weapons.AmmoType
                : def.Properties.Weapons.AmmoType1;
            if (!string.IsNullOrEmpty(ammoType))
            {
                if (string.IsNullOrEmpty(def.Properties.Weapons.AmmoType))
                    def.Properties.Weapons.AmmoType = ammoType;
                def.Properties.Weapons.AmmoTypeDef = GetAmmoDefinition(ammoType);
            }
        }

        BulletPuffDefinition = GetByName("BulletPuff");
    }

    public EntityDefinition GetByNameOrDefault(ReadOnlySpan<char> name) =>
        GetByName(name) ?? EntityDefinition.Default;

    public EntityDefinition? GetByName(ReadOnlySpan<char> name)
    {
        if (m_definitionsBySpan.TryGetValue(name, out EntityDefinition? definition))
            return definition;

        var actorDefinition = m_archiveCollection.Definitions.Decorate[name];
        if (actorDefinition == null)
            return null;

        definition = ComposeNewDefinition(actorDefinition);
        if (definition == null)
            return null;

        AddDefinitionToProperties(definition, actorDefinition.Replaces);

        return definition;
    }

    private void AddDefinitionToProperties(EntityDefinition definition, string? replacesName)
    {
        if (definition.IsType(Inventory.AmmoClassName))
            m_ammoDefinitions.Add(definition);
        else if (definition.IsType(Inventory.KeyClassName))
            m_keyDefinitions.Add(definition);
        m_definitions[definition.Name] = definition;
        m_definitionsByExactName[definition.Name] = definition;
        RecordParentClassNames(definition);
        if (!string.IsNullOrEmpty(replacesName))
        {
            definition.ReplacesName = replacesName;
            m_definitions[replacesName] = definition;
            if (definition.IsAmmo)
                m_ammoReplacementDefinitions[replacesName] = definition;
            var replaced = GetByExactName(replacesName);
            if (replaced != null)
            {
                if (replaced.EditorId != null || replaced.IsMapPlaceable)
                    definition.IsMapPlaceable = true;
                if (replaced.IsBossBrain)
                    definition.IsBossBrain = true;
                if (replaced.IsExplosiveBarrel)
                    definition.IsExplosiveBarrel = true;
            }
            if (definition.EditorId == null && replaced?.EditorId != null)
                m_editorNumToDefinition[replaced.EditorId.Value] = definition;
        }

        m_listDefinitions.Add(definition);

        if (definition.EditorId != null)
        {
            definition.IsMapPlaceable = true;
            m_editorNumToDefinition[definition.EditorId.Value] = definition;
        }
    }

    public EntityDefinition? GetByExactName(string name) =>
        m_definitionsByExactName.TryGetValue(name, out var def) ? def : GetByName(name);

    public EntityDefinition? GetAmmoDefinition(ReadOnlySpan<char> name)
    {
        var definition = GetByName(name);
        if (definition?.IsAmmo == true)
            return definition;

        if (m_ammoReplacementDefinitionsBySpan.TryGetValue(name, out var ammoReplacement))
            return ammoReplacement;

        var exactDefinition = GetByExactName(name.ToString());
        return exactDefinition?.IsAmmo == true ? exactDefinition : definition;
    }

    /// <summary>
    /// Resolves an inventory/pickup class name while skipping RandomSpawner replacements
    /// (e.g. a RandomSpawner replacing RocketAmmo must not be added to player inventory or
    /// returned as a pickup definition).
    /// </summary>
    public EntityDefinition? ResolveInventoryDefinition(ReadOnlySpan<char> name)
    {
        var def = GetByName(name);
        if (def != null && def.IsType("RandomSpawner"))
        {
            var ammoDef = GetAmmoDefinition(name);
            if (ammoDef != null && !ammoDef.IsType("RandomSpawner"))
                return ammoDef;
            return GetByExactName(name.ToString());
        }

        return def;
    }

    public bool HasReplacement(string name) =>
        m_definitions.TryGetValue(name, out var active) &&
        m_definitionsByExactName.TryGetValue(name, out var exact) &&
        !ReferenceEquals(active, exact);

    public EntityDefinition? GetNewDefinition(string name)
    {
        ActorDefinition? actorDefinition = m_archiveCollection.Definitions.Decorate[name];
        return actorDefinition != null ? ComposeNewDefinition(actorDefinition) : null;
    }

    public void Add(EntityDefinition definition)
    {
        definition.Id = m_indexTracker.Next();
        AddDefinitionToProperties(definition, null);
    }

    public IList<EntityDefinition> GetEntityDefinitions() => m_listDefinitions;
    public IList<EntityDefinition> GetAmmoDefinitions() => m_ammoDefinitions;
    public IList<EntityDefinition> GetKeyDefinitions() => m_keyDefinitions;

    public EntityDefinition? GetByID(int id)
    {
        if (m_editorNumToDefinition.TryGetValue(id, out EntityDefinition? definition))
            return definition;

        ActorDefinition? actorDefinition = m_archiveCollection.Definitions.Decorate[id];
        return actorDefinition != null ? ComposeNewDefinition(actorDefinition) : null;
    }

    public void ChangeEntityEditorID(EntityDefinition definition, int newID)
    {
        definition.EditorId = newID;
        definition.IsMapPlaceable = true;
        if (newID == 88)
            definition.IsBossBrain = true;
        else if (newID == 2035)
            definition.IsExplosiveBarrel = true;
        m_editorNumToDefinition[newID] = definition;
    }

    public void ApplyDoomEdNums(IReadOnlyDictionary<int, string> doomEdNums)
    {
        foreach (var kv in doomEdNums)
        {
            var def = GetByExactName(kv.Value);
            if (def != null)
                ChangeEntityEditorID(def, kv.Key);
        }
    }

    public void SetEntityDefinition(EntityDefinition definition)
    {
        if (definition.EditorId.HasValue)
        {
            definition.IsMapPlaceable = true;
            m_editorNumToDefinition[definition.EditorId.Value] = definition;
        }
        m_definitions[definition.Name] = definition;
        m_definitionsByExactName[definition.Name] = definition;
        RecordParentClassNames(definition);
    }

    public void RegisterReplacement(string replacesName, EntityDefinition replacement)
    {
        if (!string.IsNullOrEmpty(replacesName))
            replacement.ReplacesName = replacesName;
        var replaced = GetByExactName(replacesName);
        if (replaced != null)
        {
            if (replaced.EditorId != null || replaced.IsMapPlaceable)
                replacement.IsMapPlaceable = true;
            if (replaced.IsBossBrain)
                replacement.IsBossBrain = true;
            if (replaced.IsExplosiveBarrel)
                replacement.IsExplosiveBarrel = true;
        }
        m_definitions[replacesName] = replacement;
        if (replacement.IsAmmo)
            m_ammoReplacementDefinitions[replacesName] = replacement;
    }

    public EntityDefinition? GetStaticReplacee(EntityDefinition definition)
    {
        EntityDefinition current = definition;
        EntityDefinition? lastResolved = null;
        for (int depth = 0; depth < 16 && !string.IsNullOrEmpty(current.ReplacesName); depth++)
        {
            var replaced = GetByExactName(current.ReplacesName);
            if (replaced == null || ReferenceEquals(replaced, current) || ReferenceEquals(replaced, definition))
                break;
            lastResolved = replaced;
            current = replaced;
        }
        return lastResolved;
    }

    private static void ApplyFlagsAndPropertiesFrom(EntityDefinition definition, IList<ActorDefinition> parents)
    {
        // This entire function is needed to support Skip_Super. Thanks
        // ZDoom! In short, skip super is designed to ignore its parent
        // flags/properties, but keep its states. To do this, we create
        // a list of actors and then only take the elements onwards from
        // the latest actor that has Skip_Super on it (or if none have it,
        // then we have the entire list to apply as per normal).
        //
        // The state applier will take care of the states for us in another
        // function, while we take care of the property/flag stuff here to
        // accomodate this very annoying 'feature'.
        List<ActorDefinition> parentsToApply = new List<ActorDefinition>();
        foreach (ActorDefinition parent in parents)
        {
            if (parent.FlagProperties.SkipSuper ?? false)
                parentsToApply.Clear();

            parentsToApply.Add(parent);
        }

        parentsToApply.ForEach(parent => ApplyActorFlagsAndProperties(definition, parent));
    }

    private static void ApplyActorFlagsAndProperties(EntityDefinition definition, ActorDefinition actorDefinition)
    {
        DefinitionPropertyApplier.Apply(definition, actorDefinition.Properties);
        DefinitionFlagApplier.Apply(definition, actorDefinition.Flags, actorDefinition.FlagProperties);
        if (!string.IsNullOrEmpty(actorDefinition.Properties.DamageExpression))
        {
            definition.DamageExpression = actorDefinition.Properties.DamageExpression;
            definition.ScriptDamageFunction = null;
        }
        else if (actorDefinition.Properties.Damage.Value != null)
        {
            definition.DamageExpression = null;
            definition.ScriptDamageFunction = null;
        }
        if (actorDefinition.Constants.Count > 0)
        {
            definition.DecorateConstants ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in actorDefinition.Constants)
                definition.DecorateConstants[kv.Key] = kv.Value;
        }
        if (actorDefinition.UserVariables.Count > 0)
        {
            definition.DefaultUserVariables ??= new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in actorDefinition.UserVariables)
                definition.DefaultUserVariables[kv.Key] = kv.Value;
        }
        if (actorDefinition.CustomProperties.Count > 0)
        {
            definition.CustomProperties ??= new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
            foreach (var kv in actorDefinition.CustomProperties)
                definition.CustomProperties[kv.Key] = [.. kv.Value];
        }
    }

    private bool CreateInheritanceOrderedList(ActorDefinition actorDef, out IList<ActorDefinition> actorDefinitions, out EntityDefinition? zscriptBase)
    {
        actorDefinitions = Array.Empty<ActorDefinition>();
        zscriptBase = null;
        LinkedList<ActorDefinition> definitions = new LinkedList<ActorDefinition>();
        definitions.AddLast(actorDef);

        ActorDefinition current = actorDef;
        while (current.Parent != null)
        {
            ActorDefinition? parent = m_archiveCollection.Definitions.Decorate[current.Parent];
            if (parent == null)
            {
                // Support DECORATE actors inheriting from ZScript classes (compiled before mod DECORATE)
                if (m_definitionsByExactName.TryGetValue(current.Parent, out var compiledBase))
                {
                    zscriptBase = compiledBase;
                    actorDefinitions = definitions.ToArray();
                    return true;
                }

                Log.Warn("Cannot find entity definition for parent class '{0}'", current.Parent);
                return false;
            }

            definitions.AddFirst(parent);
            current = parent;

            if (definitions.Count > RecursiveDefinitionOverflow)
            {
                Log.Warn("Infinite recursive parent cycle detected, possible offender: {0}", current.Name);
                return false;
            }
        }

        // The base actor must always come first, but we can do this at
        // the very end. It is a critical error for this not to exist.
        ActorDefinition? baseActorClass = m_archiveCollection.Definitions.Decorate[Constants.BaseActorClass];
        if (baseActorClass == null)
            throw new HelionException($"Missing base decorate actor definition {Constants.BaseActorClass}");
        
        definitions.AddFirst(baseActorClass);
        actorDefinitions = definitions.ToArray();
        return true;
    }

    private EntityDefinition? ComposeNewDefinition(ActorDefinition actorDefinition)
    {
        // We build it up where the front of the list corresponds to the
        // base definition, and each one after that is a child of the
        // previous until we reach the bottom level. This means if we have
        // A inherits from B inherits from C, the list is: [C, B, A]
        if (!CreateInheritanceOrderedList(actorDefinition, out IList<ActorDefinition> definitions, out EntityDefinition? zscriptBase))
        {
            Log.Warn("Unable to create entity '{0}' due to errors with the actor or parents", actorDefinition.Name);
            return null;
        }

        int id = m_indexTracker.Next();
        string[] parentClassNames;
        if (zscriptBase != null)
        {
            var names = new List<string>(zscriptBase.ParentClassNames.Count + definitions.Count);
            foreach (var p in zscriptBase.ParentClassNames)
                names.Add(p);
            foreach (var d in definitions)
            {
                if (!names.Contains(d.Name, StringComparer.OrdinalIgnoreCase))
                    names.Add(d.Name);
            }
            parentClassNames = names.ToArray();
        }
        else
        {
            parentClassNames = definitions.Select(d => d.Name).ToArray();
        }

        EntityDefinition definition = new(id, actorDefinition.Name, actorDefinition.EditorNumber, parentClassNames);

        if (zscriptBase != null)
        {
            bool hasSkipSuper = false;
            for (int i = 0; i < definitions.Count; i++)
            {
                if (definitions[i].FlagProperties.SkipSuper == true)
                {
                    hasSkipSuper = true;
                    break;
                }
            }
            Helion.ZScript.Bindings.ZScriptEntityBridge.CopyBaseDefinition(
                zscriptBase, definition, copyFlagsAndProperties: !hasSkipSuper, copyScriptMetadata: true);
        }

        ApplyFlagsAndPropertiesFrom(definition, definitions);
        // Vanilla DeHackEd sprite-based pickup remapping applies only to built-in actors,
        // never to mod-defined DECORATE actors that happen to reuse a vanilla sprite name.
        if (!actorDefinition.IsFromAssets)
            definition.IgnoreVanillaSpriteLookup = true;
        if (definition.IsType("FastProjectile"))
            definition.ZDoomFlags |= Helion.World.Entities.Definition.Flags.ZDoomEntityFlags.FastProjectile;
        m_definitionStateApplier.Apply(m_archiveCollection.Definitions.EntityFrameTable, definition, definitions, zscriptBase);

        return definition;
    }

    public int GetNextId() => m_indexTracker.Next();
}
