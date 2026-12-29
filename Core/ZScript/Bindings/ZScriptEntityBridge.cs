using System;
using System.Collections.Generic;
using System.Linq;
using Helion.Geometry.Vectors;
using Helion.Resources.Definitions.Decorate.Properties.Enums;
using Helion.Resources.Definitions.Decorate.States;
using Helion.Util;
using Helion.World.Entities.Definition;
using Helion.World.Entities.Definition.Composer;
using Helion.World.Entities.Definition.Flags;
using Helion.World.Entities.Definition.Properties;
using Helion.World.Entities.Definition.Properties.Components;
using Helion.World.Entities.Definition.States;
using Helion.ZScript.Compiler;
using Helion.ZScript.Compiler.Ast;
using Helion.ZScript.Runtime;

namespace Helion.ZScript.Bindings;

/// <summary>
/// Compiles ZScript Actor subclasses (Default {} properties/flags + States {} frames/labels/anonymous functions
/// + replaces chains) into Helion EntityDefinitions registered inside EntityDefinitionComposer.
/// </summary>
public static class ZScriptEntityBridge
{
    public static void RegisterZScriptActors(
        ZScriptCompiledProgram program,
        EntityDefinitionComposer composer,
        EntityFrameTable frameTable,
        ZScriptCompiler compiler)
    {
        foreach (var cls in program.OrderedClasses)
        {
            if (!cls.IsActor || cls.IsNative)
                continue;

            var parentDef = cls.Parent != null ? composer.GetByExactName(cls.Parent.Name) : composer.GetByExactName("Actor");

            var parentNames = new List<string> { cls.Name };
            for (var pCls = cls.Parent; pCls != null; pCls = pCls.Parent)
            {
                if (!parentNames.Contains(pCls.Name, StringComparer.OrdinalIgnoreCase))
                    parentNames.Add(pCls.Name);
            }
            if (parentDef != null)
            {
                foreach (var p in parentDef.ParentClassNames)
                    if (!parentNames.Contains(p, StringComparer.OrdinalIgnoreCase))
                        parentNames.Add(p);
            }

            int? editorId = null;
            bool hasScriptRandomSpawnerLogic = cls.IsDescendantOf("RandomSpawner") &&
                (cls.HasCustomBeginPlay || cls.HasCustomPostBeginPlay || cls.HasCustomTick ||
                 HasScriptMethodOverride(cls, "ChooseSpawn") || HasScriptMethodOverride(cls, "PostSpawn"));
            var def = new EntityDefinition(-1, cls.Name, editorId, parentNames)
            {
                ScriptClass = cls,
                HasScriptTickOverride = cls.HasCustomTick,
                HasScriptDoEffect = cls.HasCustomDoEffect,
                HasScriptModifyDamage = cls.HasCustomModifyDamage,
                HasScriptPostBeginPlay = cls.HasCustomPostBeginPlay,
                HasScriptBeginPlay = cls.HasCustomBeginPlay,
                HasScriptOnDestroy = cls.HasCustomOnDestroy,
                HasScriptDamageMobj = cls.HasCustomDamageMobj,
                HasScriptDie = cls.HasCustomDie,
                HasScriptCanCollideWith = cls.HasCustomCanCollideWith,
                HasScriptSpecialMissileHit = cls.HasCustomSpecialMissileHit,
                HasScriptSpecialBounceHit = cls.HasCustomSpecialBounceHit,
                HasScriptTouch = cls.HasCustomTouch,
                HasScriptUsed = cls.HasCustomUsed,
                HasScriptCanRaise = cls.HasCustomCanRaise,
                HasScriptRandomSpawnerLogic = hasScriptRandomSpawnerLogic
            };

            if (parentDef != null)
                CopyBaseDefinition(parentDef, def);
            def.IgnoreVanillaSpriteLookup = true;

            if (cls.IsDescendantOf("FastProjectile"))
            {
                ApplyFlag(def, "projectile", true);
                def.ZDoomFlags |= ZDoomEntityFlags.FastProjectile;
            }

            if (cls.IsDescendantOf("Spotlight") || def.IsType("Spotlight"))
                def.IsSpotlight = true;

            if (def.IsSpotlight || cls.IsDescendantOf("DynamicLight") || def.IsType("DynamicLight"))
            {
                def.IsDynamicLight = true;
                ApplyFlag(def, "noblockmap", true);
                ApplyFlag(def, "nogravity", true);
            }

            if (def.IsSpotlight)
            {
                List<ZScriptFieldInfo>? actorRefFields = null;
                foreach (var f in cls.AllFields)
                {
                    if (!f.IsNative && !f.IsStatic && f.Type.Kind == ZScriptTypeKind.Object &&
                        f.Type.ClassDef != null &&
                        (f.Type.ClassDef.IsActor || f.Type.ClassDef.Name.Equals("Object", StringComparison.OrdinalIgnoreCase)))
                    {
                        actorRefFields ??= [];
                        actorRefFields.Add(f);
                    }
                }
                if (actorRefFields != null)
                    def.ScriptActorRefFields = actorRefFields.ToArray();
            }

            if (cls.IsInventory)
                def.IsInventory = true;
            if (cls.IsDescendantOf("Ammo"))
                def.IsAmmo = true;

            ApplyDefaultItems(def, cls, compiler);
            if (cls.DamageFunction != null)
                def.ScriptDamageFunction = cls.DamageFunction;
            ApplyStatesBlocks(def, cls, parentDef, composer, frameTable, compiler);

            composer.Add(def);

            if (!string.IsNullOrEmpty(cls.ReplacesName) && !composer.HasReplacement(cls.ReplacesName))
            {
                var replaced = composer.GetByExactName(cls.ReplacesName);
                if (replaced != null && def.EditorId == null && replaced.EditorId != null)
                    composer.ChangeEntityEditorID(def, replaced.EditorId.Value);

                // Register replacement name lookup so Spawn/Create(replacesName) spawns the ZScript subclass
                composer.RegisterReplacement(cls.ReplacesName, def);
            }
        }

        // Also link native base classes (Actor, DoomImp, etc.) to existing EntityDefinitions when present
        LinkScriptClasses(program, composer);
        ResolveZScriptAmmoBaseNames(program, composer);
    }

    public static void FinalizeZScriptAfterDecorate(ZScriptCompiledProgram program, EntityDefinitionComposer composer)
    {
        // Complete any ZScript `replaces` whose target actor was defined in mod DECORATE (loaded after ZScript)
        foreach (var cls in program.OrderedClasses)
        {
            if (!cls.IsActor || cls.IsNative || string.IsNullOrEmpty(cls.ReplacesName))
                continue;
            if (composer.HasReplacement(cls.ReplacesName))
                continue;
            var def = composer.GetByExactName(cls.Name);
            var replaced = composer.GetByExactName(cls.ReplacesName);
            if (def == null || replaced == null)
                continue;
            if (def.EditorId == null && replaced.EditorId != null)
                composer.ChangeEntityEditorID(def, replaced.EditorId.Value);
            composer.RegisterReplacement(cls.ReplacesName, def);
        }

        LinkScriptClasses(program, composer);
        SynthesizeDecorateScriptSubclasses(program, composer);
        ResolveZScriptAmmoBaseNames(program, composer);
    }

    private static void ResolveZScriptAmmoBaseNames(ZScriptCompiledProgram program, EntityDefinitionComposer composer)
    {
        var ammoDefs = composer.GetAmmoDefinitions();
        if (ammoDefs.Count == 0)
            return;

        ZScriptVm? vm = null;
        for (int i = 0; i < ammoDefs.Count; i++)
        {
            var def = ammoDefs[i];
            if (def.ScriptClass is not { } cls || cls.IsNative)
                continue;

            ZScriptClass? parentAmmoCls = null;
            if (cls.FindMethod("GetParentAmmo") is { NativeImpl: null } customGetParentAmmo)
            {
                try
                {
                    vm ??= new ZScriptVm(program);
                    var res = vm.InvokeMethod(customGetParentAmmo, cls.CreateInstance(0), ReadOnlySpan<ZScriptValue>.Empty);
                    if (res.RefVal is ZScriptClass resolvedCls && resolvedCls.IsDescendantOf("Ammo"))
                        parentAmmoCls = resolvedCls;
                }
                catch
                {
                    // Fall back to standard direct-child-of-Ammo resolution below if custom method fails at load time.
                }
            }
            else
            {
                var cur = cls;
                while (cur.Parent != null && !cur.Parent.Name.Equals("Ammo", StringComparison.OrdinalIgnoreCase))
                    cur = cur.Parent;
                if (cur.IsDescendantOf("Ammo") && !cur.Name.Equals("Ammo", StringComparison.OrdinalIgnoreCase))
                    parentAmmoCls = cur;
            }

            if (parentAmmoCls != null && composer.GetByExactName(parentAmmoCls.Name) is { } baseDef)
            {
                def.BaseInventoryName = baseDef.Name;
                def.BaseInventoryDefinition = baseDef;
            }
            else
            {
                def.BaseInventoryName = def.Name;
                def.BaseInventoryDefinition = def;
            }
        }
    }

    private static void SynthesizeDecorateScriptSubclasses(ZScriptCompiledProgram program, EntityDefinitionComposer composer)
    {
        var allDefs = composer.GetEntityDefinitions();
        var synthesized = new List<(EntityDefinition Def, ZScriptClass Cls, ZScriptClass ParentCls)>();
        // Stage 1: Synthesize all DECORATE ZScriptClass subclasses (parent before child) so chains like
        // PB_WeaponBase -> DecorateBase -> DecorateChild preserve hierarchy and forward class<T> references
        // (e.g. PB_Pistol -> PB_WeaponBase.Upgrade "PB_SMG") resolve to the real synthesized class in Stage 2.
        bool addedAny = true;
        int pass = 0;
        while (addedAny && pass++ < 16)
        {
            addedAny = false;
            foreach (var def in allDefs)
            {
                if (def.ScriptClass == null || def.ScriptClass.IsNative)
                    continue;
                if (program.Classes.ContainsKey(def.Name))
                    continue;

                // Resolve the most-derived parent ZScriptClass across ParentClassNames
                // (ZScript bases are stored leaf-to-root while DECORATE subclasses append root-to-leaf,
                // so picking the deepest inheritance-chain match handles both chains uniformly).
                ZScriptClass? parentCls = null;
                int bestDepth = -1;
                for (int i = 0; i < def.ParentClassNames.Count; i++)
                {
                    string pName = def.ParentClassNames[i];
                    if (pName.Equals(def.Name, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (program.Classes.TryGetValue(pName, out var exactParent))
                    {
                        int depth = GetClassDepth(exactParent);
                        if (depth > bestDepth)
                        {
                            bestDepth = depth;
                            parentCls = exactParent;
                        }
                    }
                }

                // Only defer to the next pass if an intermediate DECORATE parent (NOT already an ancestor of parentCls)
                // is still awaiting synthesis.
                bool waitingForDecorateParent = false;
                if (pass < 12)
                {
                    for (int i = 0; i < def.ParentClassNames.Count; i++)
                    {
                        string pName = def.ParentClassNames[i];
                        if (pName.Equals(def.Name, StringComparison.OrdinalIgnoreCase) || program.Classes.ContainsKey(pName))
                            continue;
                        if (parentCls != null && parentCls.IsDescendantOf(pName))
                            continue;
                        var parentDef = composer.GetByExactName(pName);
                        if (parentDef != null && parentDef.ScriptClass != null && !parentDef.ScriptClass.IsNative)
                        {
                            waitingForDecorateParent = true;
                            break;
                        }
                    }
                }
                if (waitingForDecorateParent)
                    continue;
                parentCls ??= def.ScriptClass;

                var cls = new ZScriptClass(def.Name)
                {
                    Parent = parentCls,
                    ParentName = parentCls.Name,
                    Scope = parentCls.Scope,
                    IntFieldCount = parentCls.IntFieldCount,
                    FloatFieldCount = parentCls.FloatFieldCount,
                    StringFieldCount = parentCls.StringFieldCount,
                    RefFieldCount = parentCls.RefFieldCount,
                    IsActor = parentCls.IsActor,
                    IsThinker = parentCls.IsThinker,
                    IsInventory = parentCls.IsInventory,
                    IsCustomInventory = parentCls.IsCustomInventory,
                    IsWeapon = parentCls.IsWeapon,
                    HasCustomTick = parentCls.HasCustomTick,
                    HasCustomDoEffect = parentCls.HasCustomDoEffect,
                    CachedTickMethod = parentCls.CachedTickMethod,
                    CachedDoEffectMethod = parentCls.CachedDoEffectMethod,
                    HasCustomModifyDamage = parentCls.HasCustomModifyDamage,
                    HasCustomAbsorbDamage = parentCls.HasCustomAbsorbDamage,
                    HasCustomPickupMessage = parentCls.HasCustomPickupMessage,
                    HasCustomTryPickup = parentCls.HasCustomTryPickup,
                    HasCustomUse = parentCls.HasCustomUse,
                    HasCustomHandlePickup = parentCls.HasCustomHandlePickup,
                    HasCustomPostBeginPlay = parentCls.HasCustomPostBeginPlay,
                    HasCustomBeginPlay = parentCls.HasCustomBeginPlay,
                    HasCustomOnDestroy = parentCls.HasCustomOnDestroy,
                    HasCustomDamageMobj = parentCls.HasCustomDamageMobj,
                    HasCustomDie = parentCls.HasCustomDie,
                    HasCustomCanCollideWith = parentCls.HasCustomCanCollideWith,
                    HasCustomSpecialMissileHit = parentCls.HasCustomSpecialMissileHit,
                    HasCustomSpecialBounceHit = parentCls.HasCustomSpecialBounceHit,
                    HasCustomTouch = parentCls.HasCustomTouch,
                    HasCustomUsed = parentCls.HasCustomUsed,
                    HasCustomCanRaise = parentCls.HasCustomCanRaise,
                };
                cls.AllFields.AddRange(parentCls.AllFields);
                cls.VTable.AddRange(parentCls.VTable);

                program.Classes[cls.Name] = cls;
                program.DecorateClassProxies.Remove(cls.Name);
                program.OrderedClasses.Add(cls);
                def.ScriptClass = cls;
                synthesized.Add((def, cls, parentCls));
                addedAny = true;
            }
        }

        // Refresh any ZScript default class-ref fields that previously resolved to a DecorateClassProxy
        // now superseded by a real synthesized DECORATE class.
        foreach (var existingCls in program.OrderedClasses)
        {
            if (existingCls.DefaultFieldValues.Count == 0)
                continue;
            List<(string Key, ZScriptClass RealCls)>? upgrades = null;
            foreach (var kv in existingCls.DefaultFieldValues)
            {
                if (kv.Value.RefVal is ZScriptClass refCls &&
                    program.Classes.TryGetValue(refCls.Name, out var realCls) &&
                    !ReferenceEquals(refCls, realCls))
                {
                    upgrades ??= [];
                    upgrades.Add((kv.Key, realCls));
                }
            }
            if (upgrades != null)
            {
                for (int i = 0; i < upgrades.Count; i++)
                    existingCls.DefaultFieldValues[upgrades[i].Key] = ZScriptValue.FromRef(upgrades[i].RealCls);
            }
        }

        // Stage 2: Copy inherited default field values (in parent-before-child order) and resolve custom
        // DECORATE properties now that all DECORATE subclasses exist in program.Classes.
        for (int s = 0; s < synthesized.Count; s++)
        {
            var (def, cls, parentCls) = synthesized[s];
            foreach (var kv in parentCls.DefaultFieldValues)
                cls.DefaultFieldValues[kv.Key] = kv.Value;

            if (def.CustomProperties != null)
            {
                foreach (var kv in def.CustomProperties)
                {
                    int dotIdx = kv.Key.LastIndexOf('.');
                    string shortName = dotIdx >= 0 ? kv.Key[(dotIdx + 1)..] : kv.Key;
                    if (!cls.TryFindProperty(kv.Key, out var propFields) && !cls.TryFindProperty(shortName, out propFields))
                        continue;

                    int count = Math.Min(propFields.Count, kv.Value.Count);
                    for (int i = 0; i < count; i++)
                    {
                        var field = cls.FindField(propFields[i]);
                        string raw = kv.Value[i];
                        cls.DefaultFieldValues[propFields[i]] = ParseDecorateCustomPropertyValue(raw, field?.Type ?? ZScriptType.String, program, composer);
                    }
                }
            }
        }
    }

    private static int GetClassDepth(ZScriptClass cls)
    {
        int depth = 0;
        var cur = cls.Parent;
        while (cur != null && depth < 64)
        {
            depth++;
            cur = cur.Parent;
        }
        return depth;
    }

    private static ZScriptValue ParseDecorateCustomPropertyValue(
        string raw,
        ZScriptType targetType,
        ZScriptCompiledProgram program,
        EntityDefinitionComposer composer)
    {
        switch (targetType.Kind)
        {
            case ZScriptTypeKind.Bool:
                if (raw.Equals("true", StringComparison.OrdinalIgnoreCase)) return ZScriptValue.FromBool(true);
                if (raw.Equals("false", StringComparison.OrdinalIgnoreCase)) return ZScriptValue.FromBool(false);
                return ZScriptValue.FromBool(double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double b) && b != 0);
            case ZScriptTypeKind.Int:
            case ZScriptTypeKind.UInt:
            case ZScriptTypeKind.Enum:
                if (long.TryParse(raw, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long li))
                    return ZScriptValue.FromInt(li);
                if (double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double di))
                    return ZScriptValue.FromInt((long)di);
                return ZScriptValue.Zero;
            case ZScriptTypeKind.Double:
                return double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double d)
                    ? ZScriptValue.FromFloat(d)
                    : ZScriptValue.FromFloat(0.0);
            case ZScriptTypeKind.Name:
                return ZScriptValue.FromInt(program.Names.Intern(raw));
            case ZScriptTypeKind.ClassRef:
            {
                if (string.IsNullOrEmpty(raw) || raw.Equals("None", StringComparison.OrdinalIgnoreCase))
                    return ZScriptValue.Null;
                if (program.FindClass(raw) is { } refCls)
                    return ZScriptValue.FromRef(refCls);
                var proxy = GetOrCreateDecorateClassProxy(raw, program, composer);
                return proxy != null ? ZScriptValue.FromRef(proxy) : ZScriptValue.Null;
            }
            default:
                return ZScriptValue.FromString(raw);
        }
    }

    private static ZScriptClass? GetOrCreateDecorateClassProxy(
        string raw,
        ZScriptCompiledProgram program,
        EntityDefinitionComposer composer)
    {
        var def = composer.GetByExactName(raw) ?? composer.GetByName(raw);
        if (def == null)
            return null;

        if (program.FindClass(def.Name) is { } existing)
            return existing;

        var proxy = CreateDecorateClassProxy(def, program);
        program.DecorateClassProxies[def.Name] = proxy;
        if (!raw.Equals(def.Name, StringComparison.OrdinalIgnoreCase))
            program.DecorateClassProxies[raw] = proxy;
        return proxy;
    }

    internal static ZScriptClass CreateDecorateClassProxy(EntityDefinition def, ZScriptCompiledProgram program)
    {
        ZScriptClass? parentCls = null;
        int bestDepth = -1;
        for (int i = 0; i < def.ParentClassNames.Count; i++)
        {
            string pName = def.ParentClassNames[i];
            if (pName.Equals(def.Name, StringComparison.OrdinalIgnoreCase))
                continue;
            if (program.Classes.TryGetValue(pName, out var exactParent))
            {
                int depth = GetClassDepth(exactParent);
                if (depth > bestDepth)
                {
                    bestDepth = depth;
                    parentCls = exactParent;
                }
            }
        }

        parentCls ??= ResolveFallbackParentClass(def, program);

        return new ZScriptClass(def.Name, isStruct: false)
        {
            Parent = parentCls,
            ParentName = parentCls?.Name,
            Scope = ZScriptScope.Play,
            Modifiers = ZScriptModifiers.Native,
            IsActor = true,
            IsThinker = true,
            IsInventory = (parentCls?.IsInventory ?? false) || def.IsType("Inventory"),
            IsWeapon = (parentCls?.IsWeapon ?? false) || def.IsType("Weapon"),
            IsCustomInventory = (parentCls?.IsCustomInventory ?? false) || def.IsType("CustomInventory")
        };
    }

    private static ZScriptClass? ResolveFallbackParentClass(EntityDefinition def, ZScriptCompiledProgram program)
    {
        if (def.IsType("Weapon") && program.Classes.TryGetValue("Weapon", out var wCls))
            return wCls;
        if (def.IsType("Ammo") && program.Classes.TryGetValue("Ammo", out var ammoCls))
            return ammoCls;
        if (def.IsType("Powerup") && program.Classes.TryGetValue("Powerup", out var pwrCls))
            return pwrCls;
        if (def.IsType("CustomInventory") && program.Classes.TryGetValue("CustomInventory", out var ciCls))
            return ciCls;
        if (def.IsType("Inventory") && program.Classes.TryGetValue("Inventory", out var invCls))
            return invCls;
        if (def.IsType("PlayerPawn") && program.Classes.TryGetValue("PlayerPawn", out var ppCls))
            return ppCls;
        return program.Classes.TryGetValue("Actor", out var actorCls) ? actorCls : null;
    }

    private static void LinkScriptClasses(ZScriptCompiledProgram program, EntityDefinitionComposer composer)
    {
        foreach (var cls in program.OrderedClasses)
        {
            if (!cls.IsActor)
                continue;
            var existing = composer.GetByExactName(cls.Name);
            if (existing != null)
            {
                if (existing.ScriptClass == null ||
                    !ReferenceEquals(program.FindClass(existing.ScriptClass.Name), existing.ScriptClass))
                    existing.ScriptClass = cls;
                if (cls.IsDescendantOf("Spotlight"))
                    existing.IsSpotlight = true;
                if (existing.IsSpotlight || cls.IsDescendantOf("DynamicLight"))
                    existing.IsDynamicLight = true;
            }
        }
    }

    internal static void CopyBaseDefinition(
        EntityDefinition src,
        EntityDefinition dst,
        bool copyFlagsAndProperties = true,
        bool copyScriptMetadata = false)
    {
        if (copyFlagsAndProperties)
        {
            dst.Flags = src.Flags;
            dst.ZDoomFlags = src.ZDoomFlags;
            dst.RenderFlags = src.RenderFlags;
            dst.Properties = CloneProperties(src.Properties);
            dst.DontCorpse = src.DontCorpse;
            dst.BossDeath = src.BossDeath;
            dst.NoExplodeFloor = src.NoExplodeFloor;
            dst.BounceOnCeilings = src.BounceOnCeilings;
            dst.UseBounceState = src.UseBounceState;
            dst.CeilingHugger = src.CeilingHugger;
            dst.FloorHugger = src.FloorHugger;
            dst.InventoryNoScreenBlink = src.InventoryNoScreenBlink;
            dst.DamageExpression = src.DamageExpression;
            if (src.DecorateConstants != null)
                dst.DecorateConstants = new Dictionary<string, double>(src.DecorateConstants, StringComparer.OrdinalIgnoreCase);
            if (src.DefaultUserVariables != null)
                dst.DefaultUserVariables = new Dictionary<string, double>(src.DefaultUserVariables, StringComparer.OrdinalIgnoreCase);
            if (src.CustomProperties != null)
            {
                dst.CustomProperties = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
                foreach (var kv in src.CustomProperties)
                    dst.CustomProperties[kv.Key] = [.. kv.Value];
            }
        }

        dst.SpawnState = src.SpawnState;
        dst.SeeState = src.SeeState;
        dst.MeleeState = src.MeleeState;
        dst.MissileState = src.MissileState;
        dst.PainState = src.PainState;
        dst.DeathState = src.DeathState;
        dst.XDeathState = src.XDeathState;
        dst.RaiseState = src.RaiseState;
        dst.HealState = src.HealState;
        dst.CrashState = src.CrashState;
        dst.XCrashState = src.XCrashState;
        dst.HasTypedCrashStates = src.HasTypedCrashStates;
        dst.HasQueueCorpseState = src.HasQueueCorpseState;
        dst.HasCasingCleanupState = src.HasCasingCleanupState;
        dst.HasExplodeState = src.HasExplodeState;
        dst.Type = src.Type;
        dst.IsInventory = src.IsInventory;
        dst.IsAmmo = src.IsAmmo;
        dst.ScriptDamageFunction = src.ScriptDamageFunction;
        foreach (var kv in src.States.Labels)
            dst.States.Labels[kv.Key] = kv.Value;

        if (copyScriptMetadata)
        {
            dst.ScriptClass = src.ScriptClass;
            dst.HasScriptTickOverride = src.HasScriptTickOverride;
            dst.HasScriptDoEffect = src.HasScriptDoEffect;
            dst.HasScriptModifyDamage = src.HasScriptModifyDamage;
            dst.HasScriptPostBeginPlay = src.HasScriptPostBeginPlay;
            dst.HasScriptBeginPlay = src.HasScriptBeginPlay;
            dst.HasScriptOnDestroy = src.HasScriptOnDestroy;
            dst.HasScriptDamageMobj = src.HasScriptDamageMobj;
            dst.HasScriptDie = src.HasScriptDie;
            dst.HasScriptCanCollideWith = src.HasScriptCanCollideWith;
            dst.HasScriptSpecialMissileHit = src.HasScriptSpecialMissileHit;
            dst.HasScriptSpecialBounceHit = src.HasScriptSpecialBounceHit;
            dst.HasScriptTouch = src.HasScriptTouch;
            dst.HasScriptUsed = src.HasScriptUsed;
            dst.HasScriptCanRaise = src.HasScriptCanRaise;
            dst.HasScriptRandomSpawnerLogic = src.HasScriptRandomSpawnerLogic;
            dst.ScriptActorRefFields = src.ScriptActorRefFields;
            dst.IsSpotlight = src.IsSpotlight;
            dst.IsDynamicLight = src.IsDynamicLight;
        }
    }

    private static EntityProperties CloneProperties(EntityProperties p) => new()
    {
        ActiveSound = p.ActiveSound,
        RipSound = p.RipSound,
        Alpha = p.Alpha,
        Ammo = p.Ammo,
        Args = p.Args,
        Armor = p.Armor,
        AttackSound = p.AttackSound,
        BloodColor = p.BloodColor,
        BloodType = p.BloodType,
        Damage = p.Damage,
        DamageFactor = p.DamageFactor,
        DamageType = p.DamageType,
        DamageFactors = p.DamageFactors != null ? new Dictionary<string, double>(p.DamageFactors, StringComparer.OrdinalIgnoreCase) : null,
        PainChances = p.PainChances != null ? new Dictionary<string, int>(p.PainChances, StringComparer.OrdinalIgnoreCase) : null,
        ExplosionDamage = p.ExplosionDamage,
        ExplosionRadius = p.ExplosionRadius,
        DeathHeight = p.DeathHeight,
        DeathSound = p.DeathSound,
        DefThreshold = p.DefThreshold,
        DropItem = p.DropItem,
        DropItems = p.DropItems != null ? [.. p.DropItems] : null,
        FastSpeed = p.FastSpeed,
        FloatSpeed = p.FloatSpeed,
        Friction = p.Friction,
        GibHealth = p.GibHealth,
        Gravity = p.Gravity,
        Health = p.Health,
        Height = p.Height,
        HitObituary = p.HitObituary,
        Inventory = CloneInventoryProperty(p.Inventory),
        Mass = p.Mass,
        MaxStepHeight = p.MaxStepHeight,
        MaxTargetRange = p.MaxTargetRange,
        MeleeDamage = p.MeleeDamage,
        MeleeRange = p.MeleeRange,
        MeleeSound = p.MeleeSound,
        MeleeThreshold = p.MeleeThreshold,
        MinMissileChance = p.MinMissileChance,
        Obituary = p.Obituary,
        Tag = p.Tag,
        PainChance = p.PainChance,
        PainSound = p.PainSound,
        Player = ClonePlayerProperty(p.Player),
        Powerup = ClonePowerupProperty(p.Powerup),
        MorphProjectile = CloneMorphProjectileProperty(p.MorphProjectile),
        ProjectileKickBack = p.ProjectileKickBack,
        ProjectilePassHeight = p.ProjectilePassHeight,
        Radius = p.Radius,
        ReactionTime = p.ReactionTime,
        Scale = p.Scale,
        ScaleX = p.ScaleX,
        ScaleY = p.ScaleY,
        BounceType = p.BounceType,
        BounceFactor = p.BounceFactor,
        WallBounceFactor = p.WallBounceFactor,
        BounceCount = p.BounceCount,
        BounceAutoOff = p.BounceAutoOff,
        BounceSound = p.BounceSound,
        WallBounceSound = p.WallBounceSound,
        SeeSound = p.SeeSound,
        Threshold = p.Threshold,
        Weapons = p.Weapons,
        HealthProperty = p.HealthProperty,
        InfightingGroup = p.InfightingGroup,
        ProjectileGroup = p.ProjectileGroup,
        SplashGroup = p.SplashGroup,
        RespawnTicks = p.RespawnTicks,
        RespawnDice = p.RespawnDice,
        SelfDamageFactor = p.SelfDamageFactor,
        Species = p.Species,
        TranslationEntry = p.TranslationEntry,
        ColormapIndex = p.ColormapIndex,
        BloodPaletteColor = p.BloodPaletteColor,
        AutoBloodPaletteColor = p.AutoBloodPaletteColor,
        RenderStyle = p.RenderStyle,
        Activation = p.Activation,
        MissileType = p.MissileType,
        MissileHeight = p.MissileHeight,
        StencilColor = p.StencilColor,
        VSpeed = p.VSpeed,
        FloatBobStrength = p.FloatBobStrength,
        FloatBobPhase = p.FloatBobPhase,
        MaxDropOffHeight = p.MaxDropOffHeight,
        PainThreshold = p.PainThreshold,
        PainType = p.PainType,
        DeathType = p.DeathType,
        Decal = p.Decal,
        CrushPainSound = p.CrushPainSound,
        HowlSound = p.HowlSound,
        Translation = p.Translation != null ? [.. p.Translation] : null,
        SpawnId = p.SpawnId,
        SpriteAngle = p.SpriteAngle,
        SpriteRotation = p.SpriteRotation,
        MonsterMovementSpeed = p.MonsterMovementSpeed,
        MissileMovementSpeed = p.MissileMovementSpeed,
    };

    private static InventoryProperty CloneInventoryProperty(InventoryProperty src) => new()
    {
        AltHUDIcon = src.AltHUDIcon,
        Amount = src.Amount,
        DefMaxAmount = src.DefMaxAmount,
        ForbiddenTo = src.ForbiddenTo,
        GiveQuest = src.GiveQuest,
        InterHubAmount = src.InterHubAmount,
        Icon = src.Icon,
        MaxAmount = src.MaxAmount,
        PickupFlash = src.PickupFlash,
        PickupMessage = src.PickupMessage,
        PickupSound = src.PickupSound,
        RespawnTics = src.RespawnTics,
        RestrictedTo = src.RestrictedTo,
        UseSound = src.UseSound,
        PickupBonusCount = src.PickupBonusCount,
        MessageOnly = src.MessageOnly,
        NoItem = src.NoItem,
        IgnoreAmmoDroppedModifier = src.IgnoreAmmoDroppedModifier,
        AmountModifier = src.AmountModifier,
    };

    private static PowerupProperty ClonePowerupProperty(PowerupProperty src) => new()
    {
        Color = src.Color,
        Colormap = src.Colormap,
        Duration = src.Duration,
        Mode = src.Mode,
        Strength = src.Strength,
        Type = src.Type,
    };

    private static MorphProjectileProperty CloneMorphProjectileProperty(MorphProjectileProperty src) => new()
    {
        DurationTicks = src.DurationTicks,
        MonsterClass = src.MonsterClass,
        MorphStyle = src.MorphStyle,
        MorphFlash = src.MorphFlash,
        PlayerClass = src.PlayerClass,
        UnmorphFlash = src.UnmorphFlash,
    };

    private static PlayerProperty ClonePlayerProperty(PlayerProperty src) => new()
    {
        AirCapacity = src.AirCapacity,
        AttackZOffset = src.AttackZOffset,
        ColorRange = src.ColorRange,
        ColorSet = src.ColorSet,
        ColorSetFile = src.ColorSetFile,
        ClearColorSet = src.ClearColorSet,
        CrouchSprite = src.CrouchSprite,
        DamageScreenColor = src.DamageScreenColor,
        DisplayName = src.DisplayName,
        Face = src.Face,
        FallingScreamSpeed = src.FallingScreamSpeed,
        FlechetteType = src.FlechetteType,
        ForwardMove = src.ForwardMove,
        GruntSpeed = src.GruntSpeed,
        HealRadiusType = src.HealRadiusType,
        HexenArmor = src.HexenArmor,
        InvulnerabilityMode = src.InvulnerabilityMode,
        JumpZ = src.JumpZ,
        MaxHealth = src.MaxHealth,
        MorphWeapon = src.MorphWeapon,
        MugShotMaxHealth = src.MugShotMaxHealth,
        Portrait = src.Portrait,
        RunHealth = src.RunHealth,
        ScoreIcon = src.ScoreIcon,
        SideMove = src.SideMove,
        SoundClass = src.SoundClass,
        SpawnClass = src.SpawnClass,
        StartItem = [.. src.StartItem],
        TeleportFreezeTime = src.TeleportFreezeTime,
        UseRange = src.UseRange,
        WeaponSlot = [.. src.WeaponSlot],
        ViewBob = src.ViewBob,
        ViewHeight = src.ViewHeight,
    };

    private static string EvalConstString(ZScriptExpr expr, ZScriptValue evaluated) =>
        expr is NameLiteralExpr nl ? nl.Value : evaluated.AsString();

    private static bool HasScriptMethodOverride(ZScriptClass cls, string methodName)
    {
        var m = cls.FindMethod(methodName);
        return m != null && m.NativeImpl == null && (m.Bytecode != null || m.AstDecl?.Body != null);
    }

    private static void ApplyDefaultItems(EntityDefinition def, ZScriptClass cls, ZScriptCompiler compiler)
    {
        bool clearedStartItems = false;
        bool clearedDropItems = false;
        foreach (var item in cls.DefaultItems)
        {
            if (item is ZScriptDefaultFlag flag)
            {
                ApplyFlag(def, flag.Name, flag.Set);
            }
            else if (item is ZScriptDefaultProperty prop && prop.Values.Count > 0)
            {
                var v0 = compiler.EvaluateConstExpr(prop.Values[0], cls);
                string v0Str = EvalConstString(prop.Values[0], v0);
                switch (prop.Name.ToLowerInvariant())
                {
                    case "health": def.Properties.Health = v0.AsInt(); break;
                    case "radius": def.Properties.Radius = v0.AsDouble(); break;
                    case "height": def.Properties.Height = v0.AsDouble(); break;
                    case "speed":
                        def.Properties.MonsterMovementSpeed = v0.AsDouble();
                        def.Properties.MissileMovementSpeed = v0.AsDouble();
                        break;
                    case "fastspeed": def.Properties.FastSpeed = v0.AsDouble(); break;
                    case "mass": def.Properties.Mass = v0.AsDouble(); break;
                    case "scale":
                        def.Properties.Scale = v0.AsDouble();
                        def.Properties.ScaleX = null;
                        def.Properties.ScaleY = null;
                        break;
                    case "xscale": def.Properties.ScaleX = v0.AsDouble(); break;
                    case "yscale": def.Properties.ScaleY = v0.AsDouble(); break;
                    case "bouncetype":
                        if (Enum.TryParse<DecorateBounceType>(v0Str, ignoreCase: true, out var bt) && Enum.IsDefined(bt))
                            def.ApplyBounceType(bt);
                        break;
                    case "bouncefactor": def.Properties.BounceFactor = v0.AsDouble(); break;
                    case "wallbouncefactor": def.Properties.WallBounceFactor = v0.AsDouble(); break;
                    case "bouncecount": def.Properties.BounceCount = v0.AsInt(); break;
                    case "bouncesound": def.Properties.BounceSound = v0Str; break;
                    case "wallbouncesound": def.Properties.WallBounceSound = v0Str; break;
                    case "alpha": def.Properties.Alpha = v0.AsDouble(); break;
                    case "gravity": def.Properties.Gravity = v0.AsDouble(); break;
                    case "painchance":
                        if (prop.Values.Count == 1)
                        {
                            def.Properties.PainChance = v0.AsInt();
                        }
                        else if (prop.Values.Count >= 2)
                        {
                            string dmgType = v0Str;
                            int chance = compiler.EvaluateConstExpr(prop.Values[1], cls).AsInt();
                            if (!string.IsNullOrEmpty(dmgType))
                            {
                                def.Properties.PainChances ??= new(StringComparer.OrdinalIgnoreCase);
                                def.Properties.PainChances[dmgType] = chance;
                            }
                        }
                        break;
                    case "damage":
                        def.Properties.Damage = new DamageRangeProperty { Value = v0.AsInt(), Exact = false };
                        if (prop.Values[0] is IntLiteralExpr or FloatLiteralExpr)
                            def.ScriptDamageFunction = null;
                        break;
                    case "damagetype":
                        def.Properties.DamageType = v0Str;
                        break;
                    case "meleedamage": def.Properties.MeleeDamage = v0.AsInt(); break;
                    case "meleerange": def.Properties.MeleeRange = v0.AsDouble(); break;
                    case "reactiontime": def.Properties.ReactionTime = v0.AsInt(); break;
                    case "minmissilechance": def.Properties.MinMissileChance = v0.AsInt(); break;
                    case "projectilekickback": def.Properties.ProjectileKickBack = v0.AsInt(); break;
                    case "maxtargetrange": def.Properties.MaxTargetRange = v0.AsInt(); break;
                    case "gibhealth": def.Properties.GibHealth = v0.AsInt(); break;
                    case "deathheight": def.Properties.DeathHeight = v0.AsDouble(); break;
                    case "damagefactor":
                        if (prop.Values.Count == 1)
                        {
                            def.Properties.DamageFactor = v0.AsDouble();
                        }
                        else if (prop.Values.Count >= 2)
                        {
                            string dmgType = v0.AsString();
                            double factor = compiler.EvaluateConstExpr(prop.Values[1], cls).AsDouble();
                            if (!string.IsNullOrEmpty(dmgType))
                            {
                                def.Properties.DamageFactors ??= new(StringComparer.OrdinalIgnoreCase);
                                def.Properties.DamageFactors[dmgType] = factor;
                            }
                        }
                        break;
                    case "species": def.Properties.Species = v0.AsString(); break;
                    case "tag": def.Properties.Tag = v0.AsString(); break;
                    case "bloodcolor": def.Properties.BloodColor = v0.AsString(); break;
                    case "seesound": def.Properties.SeeSound = v0.AsString(); break;
                    case "attacksound": def.Properties.AttackSound = v0.AsString(); break;
                    case "painsound": def.Properties.PainSound = v0.AsString(); break;
                    case "deathsound": def.Properties.DeathSound = v0.AsString(); break;
                    case "activesound": def.Properties.ActiveSound = v0.AsString(); break;
                    case "obituary": def.Properties.Obituary = v0.AsString(); break;
                    case "hitobituary": def.Properties.HitObituary = v0.AsString(); break;
                    case "inventory.maxamount":
                        def.Properties.Inventory.MaxAmount = v0.AsInt();
                        break;
                    case "inventory.amount":
                        def.Properties.Inventory.Amount = v0.AsInt();
                        break;
                    case "inventory.pickupmessage":
                        def.Properties.Inventory.PickupMessage = v0.AsString();
                        break;
                    case "inventory.pickupsound":
                        def.Properties.Inventory.PickupSound = v0.AsString();
                        break;
                    case "inventory.icon":
                        def.Properties.Inventory.Icon = v0.AsString();
                        break;
                    case "inventory.interhubamount":
                        def.Properties.Inventory.InterHubAmount = v0.AsInt();
                        break;
                    case "inventory.usesound":
                        def.Properties.Inventory.UseSound = v0.AsString();
                        break;
                    case "inventory.respawntics":
                        def.Properties.Inventory.RespawnTics = v0.AsInt();
                        break;
                    case "inventory.althudicon":
                        def.Properties.Inventory.AltHUDIcon = v0.AsString();
                        break;
                    case "floatspeed": def.Properties.FloatSpeed = v0.AsInt(); break;
                    case "friction": def.Properties.Friction = v0.AsDouble(); break;
                    case "maxstepheight": def.Properties.MaxStepHeight = v0.AsDouble(); break;
                    case "maxdropoffheight": def.Properties.MaxDropOffHeight = v0.AsDouble(); break;
                    case "explosiondamage": def.Properties.ExplosionDamage = v0.AsInt(); break;
                    case "explosionradius": def.Properties.ExplosionRadius = v0.AsInt(); break;
                    case "selfdamagefactor": def.Properties.SelfDamageFactor = v0.AsDouble(); break;
                    case "painthreshold": def.Properties.PainThreshold = v0.AsInt(); break;
                    case "threshold": def.Properties.Threshold = v0.AsInt(); break;
                    case "defthreshold": def.Properties.DefThreshold = v0.AsInt(); break;
                    case "meleethreshold": def.Properties.MeleeThreshold = v0.AsInt(); break;
                    case "meleesound": def.Properties.MeleeSound = v0.AsString(); break;
                    case "ripsound": def.Properties.RipSound = v0.AsString(); break;
                    case "bloodtype": def.Properties.BloodType = v0.AsString(); break;
                    case "missiletype": def.Properties.MissileType = v0.AsString(); break;
                    case "missileheight": def.Properties.MissileHeight = v0.AsInt(); break;
                    case "vspeed": def.Properties.VSpeed = v0.AsDouble(); break;
                    case "floatbobstrength": def.Properties.FloatBobStrength = v0.AsDouble(); break;
                    case "floatbobphase": def.Properties.FloatBobPhase = v0.AsInt(); break;
                    case "paintype": def.Properties.PainType = v0.AsString(); break;
                    case "deathtype": def.Properties.DeathType = v0.AsString(); break;
                    case "decal": def.Properties.Decal = v0.AsString(); break;
                    case "crushpainsound": def.Properties.CrushPainSound = v0.AsString(); break;
                    case "howlsound": def.Properties.HowlSound = v0.AsString(); break;
                    case "spawnid": def.Properties.SpawnId = v0.AsInt(); break;
                    case "spriteangle": def.Properties.SpriteAngle = v0.AsInt(); break;
                    case "spriterotation": def.Properties.SpriteRotation = v0.AsInt(); break;
                    case "stencilcolor":
                        def.Properties.StencilColor = v0.Kind == ZScriptRegKind.String
                            ? unchecked((int)ZScriptColor.Parse(v0.StringVal))
                            : v0.AsInt();
                        break;
                    case "infightinggroup": def.Properties.InfightingGroup = v0.AsInt(); break;
                    case "projectilegroup": def.Properties.ProjectileGroup = v0.AsInt(); break;
                    case "splashgroup": def.Properties.SplashGroup = v0.AsInt(); break;
                    case "projectilepassheight": def.Properties.ProjectilePassHeight = v0.AsDouble(); break;
                    case "translation":
                        def.Properties.Translation ??= [];
                        foreach (var expr in prop.Values)
                            def.Properties.Translation.Add(compiler.EvaluateConstExpr(expr, cls).AsString());
                        break;
                    case "weapon.ammotype":
                    case "weapon.ammotype1":
                    {
                        string ammoType1 = v0.AsString();
                        def.Properties.Weapons.AmmoType = ammoType1;
                        def.Properties.Weapons.AmmoType1 = ammoType1;
                        break;
                    }
                    case "weapon.ammotype2":
                        def.Properties.Weapons.AmmoType2 = v0.AsString();
                        break;
                    case "weapon.ammouse":
                    case "weapon.ammouse1":
                        def.Properties.Weapons.AmmoUse = v0.AsInt();
                        break;
                    case "weapon.ammouse2":
                        def.Properties.Weapons.AmmoUse2 = v0.AsInt();
                        break;
                    case "weapon.ammogive":
                    case "weapon.ammogive1":
                        def.Properties.Weapons.AmmoGive = v0.AsInt();
                        break;
                    case "weapon.ammogive2":
                        def.Properties.Weapons.AmmoGive2 = v0.AsInt();
                        break;
                    case "weapon.slotnumber":
                        def.Properties.Weapons.SlotNumber = v0.AsInt();
                        break;
                    case "weapon.selectionorder":
                        def.Properties.Weapons.SelectionOrder = v0.AsInt();
                        break;
                    case "weapon.kickback":
                        def.Properties.Weapons.KickBack = v0.AsInt();
                        break;
                    case "weapon.upsound":
                        def.Properties.Weapons.UpSound = v0.AsString();
                        break;
                    case "weapon.readysound":
                        def.Properties.Weapons.ReadySound = v0.AsString();
                        break;
                    case "weapon.crosshair":
                        def.Properties.Weapons.Crosshair = v0.AsInt();
                        break;
                    case "ammo.backpackamount":
                        def.Properties.Ammo.BackpackAmount = v0.AsInt();
                        break;
                    case "ammo.backpackmaxamount":
                        def.Properties.Ammo.BackpackMaxAmount = v0.AsInt();
                        break;
                    case "armor.savepercent":
                        def.Properties.Armor.SavePercent = v0.AsDouble();
                        break;
                    case "armor.saveamount":
                        def.Properties.Armor.SaveAmount = v0.AsInt();
                        break;
                    case "armor.maxsaveamount":
                        def.Properties.Armor.MaxSaveAmount = v0.AsInt();
                        break;
                    case "health.lowmessage":
                        if (prop.Values.Count >= 2)
                        {
                            def.Properties.HealthProperty = new HealthProperty
                            {
                                LowMessageHealth = v0.AsInt(),
                                LowMessage = compiler.EvaluateConstExpr(prop.Values[1], cls).AsString()
                            };
                        }
                        break;
                    case "powerup.type":
                        def.Properties.Powerup.Type = v0.AsString();
                        break;
                    case "powerup.duration":
                        def.Properties.Powerup.Duration = v0.AsInt();
                        break;
                    case "powerup.color":
                    {
                        if (prop.Values.Count >= 3)
                        {
                            byte r = (byte)Math.Clamp(v0.AsInt(), 0, 255);
                            byte g = (byte)Math.Clamp(compiler.EvaluateConstExpr(prop.Values[1], cls).AsInt(), 0, 255);
                            byte b = (byte)Math.Clamp(compiler.EvaluateConstExpr(prop.Values[2], cls).AsInt(), 0, 255);
                            double pAlpha = prop.Values.Count > 3 ? compiler.EvaluateConstExpr(prop.Values[3], cls).AsDouble() : 1.0;
                            def.Properties.Powerup.Color = new PowerupColor($"{r:X2} {g:X2} {b:X2}", pAlpha);
                        }
                        else
                        {
                            double pAlpha = prop.Values.Count > 1 ? compiler.EvaluateConstExpr(prop.Values[1], cls).AsDouble() : 1.0;
                            def.Properties.Powerup.Color = new PowerupColor(v0.AsString(), pAlpha);
                        }
                        def.Properties.Powerup.Colormap = null;
                        break;
                    }
                    case "powerup.colormap":
                    {
                        if (prop.Values.Count >= 6)
                        {
                            double r1 = Math.Clamp(v0.AsDouble(), 0.0, 1.0);
                            double g1 = Math.Clamp(compiler.EvaluateConstExpr(prop.Values[1], cls).AsDouble(), 0.0, 1.0);
                            double b1 = Math.Clamp(compiler.EvaluateConstExpr(prop.Values[2], cls).AsDouble(), 0.0, 1.0);
                            double r2 = Math.Clamp(compiler.EvaluateConstExpr(prop.Values[3], cls).AsDouble(), 0.0, 1.0);
                            double g2 = Math.Clamp(compiler.EvaluateConstExpr(prop.Values[4], cls).AsDouble(), 0.0, 1.0);
                            double b2 = Math.Clamp(compiler.EvaluateConstExpr(prop.Values[5], cls).AsDouble(), 0.0, 1.0);
                            var start = Helion.Graphics.Color.FromInts(255, (int)(r1 * 255), (int)(g1 * 255), (int)(b1 * 255));
                            var end = Helion.Graphics.Color.FromInts(255, (int)(r2 * 255), (int)(g2 * 255), (int)(b2 * 255));
                            def.Properties.Powerup.Colormap = new PowerupColorMap(end, start);
                            def.Properties.Powerup.Color = null;
                        }
                        else if (prop.Values.Count >= 3)
                        {
                            double r = Math.Clamp(v0.AsDouble(), 0.0, 1.0);
                            double g = Math.Clamp(compiler.EvaluateConstExpr(prop.Values[1], cls).AsDouble(), 0.0, 1.0);
                            double b = Math.Clamp(compiler.EvaluateConstExpr(prop.Values[2], cls).AsDouble(), 0.0, 1.0);
                            var dest = Helion.Graphics.Color.FromInts(255, (int)(r * 255), (int)(g * 255), (int)(b * 255));
                            def.Properties.Powerup.Colormap = new PowerupColorMap(dest);
                            def.Properties.Powerup.Color = null;
                        }
                        break;
                    }
                    case "powerup.strength":
                        def.Properties.Powerup.Strength = v0.AsInt();
                        break;
                    case "powerup.mode":
                        if (Enum.TryParse<PowerupModeType>(v0Str, ignoreCase: true, out var pMode) && Enum.IsDefined(pMode))
                            def.Properties.Powerup.Mode = pMode;
                        break;
                    case "player.displayname":
                        def.Properties.Player.DisplayName = v0.AsString();
                        break;
                    case "player.viewheight":
                        def.Properties.Player.ViewHeight = v0.AsDouble();
                        break;
                    case "player.attackzoffset":
                        def.Properties.Player.AttackZOffset = v0.AsInt();
                        break;
                    case "player.jumpz":
                        def.Properties.Player.JumpZ = v0.AsDouble();
                        break;
                    case "player.maxhealth":
                        def.Properties.Player.MaxHealth = v0.AsInt();
                        break;
                    case "player.forwardmove":
                    {
                        double walk = v0.AsDouble();
                        double run = prop.Values.Count > 1 ? compiler.EvaluateConstExpr(prop.Values[1], cls).AsDouble() : walk;
                        def.Properties.Player.ForwardMove = new PlayerMoveProperty(walk, run);
                        break;
                    }
                    case "player.sidemove":
                    {
                        double walk = v0.AsDouble();
                        double run = prop.Values.Count > 1 ? compiler.EvaluateConstExpr(prop.Values[1], cls).AsDouble() : walk;
                        def.Properties.Player.SideMove = new PlayerMoveProperty(walk, run);
                        break;
                    }
                    case "player.crouchsprite":
                        def.Properties.Player.CrouchSprite = v0.AsString();
                        break;
                    case "player.soundclass":
                        def.Properties.Player.SoundClass = v0.AsString();
                        break;
                    case "player.face":
                        def.Properties.Player.Face = v0.AsString();
                        break;
                    case "player.viewbob":
                        def.Properties.Player.ViewBob = v0.AsDouble();
                        break;
                    case "player.userange":
                        def.Properties.Player.UseRange = v0.AsDouble();
                        break;
                    case "player.aircapacity":
                        def.Properties.Player.AirCapacity = v0.AsDouble();
                        break;
                    case "player.gruntspeed":
                        def.Properties.Player.GruntSpeed = v0.AsDouble();
                        break;
                    case "player.runhealth":
                        def.Properties.Player.RunHealth = v0.AsInt();
                        break;
                    case "player.morphweapon":
                        def.Properties.Player.MorphWeapon = v0.AsString();
                        break;
                    case "powermorph.playerclass":
                    case "morphprojectile.playerclass":
                        def.Properties.MorphProjectile.PlayerClass = v0.AsString();
                        break;
                    case "powermorph.morphflash":
                    case "morphprojectile.morphflash":
                        def.Properties.MorphProjectile.MorphFlash = v0.AsString();
                        break;
                    case "powermorph.unmorphflash":
                    case "morphprojectile.unmorphflash":
                        def.Properties.MorphProjectile.UnmorphFlash = v0.AsString();
                        break;
                    case "morphprojectile.monsterclass":
                        def.Properties.MorphProjectile.MonsterClass = v0.AsString();
                        break;
                    case "morphprojectile.duration":
                        def.Properties.MorphProjectile.DurationTicks = v0.AsInt();
                        break;
                    case "player.mugshotmaxhealth":
                        def.Properties.Player.MugShotMaxHealth = v0.AsInt();
                        break;
                    case "player.teleportfreezetime":
                        def.Properties.Player.TeleportFreezeTime = v0.AsInt();
                        break;
                    case "player.startitem":
                    {
                        // ZDoom semantics: declaring Player.StartItem on a subclass replaces inherited StartItems
                        if (!clearedStartItems)
                        {
                            def.Properties.Player.StartItem.Clear();
                            clearedStartItems = true;
                        }
                        string startItemName = v0.AsString();
                        int startItemAmt = prop.Values.Count > 1
                            ? compiler.EvaluateConstExpr(prop.Values[1], cls).AsInt()
                            : 1;
                        if (!string.IsNullOrEmpty(startItemName))
                            def.Properties.Player.StartItem.Add(new PlayerStartItem(startItemName, startItemAmt));
                        break;
                    }
                    case "player.weaponslot":
                    {
                        string slotStr = v0.AsInt().ToString(System.Globalization.CultureInfo.InvariantCulture);
                        var slotWeapons = new List<string>();
                        for (int wi = 1; wi < prop.Values.Count; wi++)
                        {
                            string wName = compiler.EvaluateConstExpr(prop.Values[wi], cls).AsString();
                            if (!string.IsNullOrEmpty(wName))
                                slotWeapons.Add(wName);
                        }
                        int existingIdx = def.Properties.Player.WeaponSlot.FindIndex(
                            s => s.Slot.Equals(slotStr, StringComparison.OrdinalIgnoreCase));
                        var slotEntry = new PlayerWeaponSlot(slotStr, slotWeapons);
                        if (existingIdx >= 0)
                            def.Properties.Player.WeaponSlot[existingIdx] = slotEntry;
                        else
                            def.Properties.Player.WeaponSlot.Add(slotEntry);
                        break;
                    }
                    case "renderstyle":
                    {
                        string rsStr = v0Str;
                        if (Enum.TryParse<RenderStyle>(rsStr, ignoreCase: true, out var rs) && Enum.IsDefined(rs))
                            def.Properties.RenderStyle = rs;
                        else if (rsStr.Equals("TranslucentStencil", StringComparison.OrdinalIgnoreCase))
                            def.Properties.RenderStyle = RenderStyle.Stencil;
                        else if (rsStr.Equals("SoulTrans", StringComparison.OrdinalIgnoreCase))
                            def.Properties.RenderStyle = RenderStyle.Translucent;
                        else if (rsStr.Equals("OptFuzzy", StringComparison.OrdinalIgnoreCase) || rsStr.Equals("Shadow", StringComparison.OrdinalIgnoreCase))
                            def.Properties.RenderStyle = RenderStyle.Fuzzy;
                        break;
                    }
                    case "dropitem":
                    {
                        if (!clearedDropItems)
                        {
                            def.Properties.DropItem = null;
                            def.Properties.DropItems = null;
                            clearedDropItems = true;
                        }
                        string dropClass = v0Str;
                        if (string.IsNullOrEmpty(dropClass) || dropClass.Equals("none", StringComparison.OrdinalIgnoreCase))
                        {
                            def.Properties.DropItem = null;
                            def.Properties.DropItems = null;
                        }
                        else
                        {
                            byte prob = prop.Values.Count > 1
                                ? (byte)Math.Clamp(compiler.EvaluateConstExpr(prop.Values[1], cls).AsInt(), 0, 255)
                                : DropItemProperty.DefaultProbability;
                            int amt = prop.Values.Count > 2
                                ? compiler.EvaluateConstExpr(prop.Values[2], cls).AsInt()
                                : DropItemProperty.DefaultAmount;
                            var entry = new DropItemProperty(dropClass, prob, amt);
                            def.Properties.DropItem = entry;
                            def.Properties.DropItems ??= [];
                            def.Properties.DropItems.Add(entry);
                        }
                        break;
                    }
                }
            }
        }
    }

    private static void SetZDoomFlag(EntityDefinition def, ZDoomEntityFlags flag, bool set)
    {
        if (set) def.ZDoomFlags |= flag;
        else def.ZDoomFlags &= ~flag;
    }

    private static void SetRenderFlag(EntityDefinition def, ZScriptRenderFlags flag, bool set)
    {
        if (set) def.RenderFlags |= (int)flag;
        else def.RenderFlags &= ~(int)flag;
    }

    private static void ApplyFlag(EntityDefinition def, string flagName, bool set)
    {
        ref EntityFlags flags = ref def.Flags;
        switch (flagName.ToLowerInvariant())
        {
            case "monster":
                flags.SetShootable(set);
                flags.SetCountKill(set);
                flags.SetSolid(set);
                flags.SetIsMonster(set);
                break;
            case "projectile":
                flags.SetNoBlockmap(set);
                flags.SetNoGravity(set);
                flags.SetDropoff(set);
                flags.SetMissile(set);
                break;
            case "solid": flags.SetSolid(set); break;
            case "shootable": flags.SetShootable(set); break;
            case "nonshootable": flags.SetShootable(!set); break;
            case "nosector": flags.SetNoSector(set); break;
            case "noblockmap": flags.SetNoBlockmap(set); break;
            case "ambush": flags.SetAmbush(set); break;
            case "nogravity": flags.SetNoGravity(set); break;
            case "dropoff": flags.SetDropoff(set); break;
            case "pickup": flags.SetPickup(set); break;
            case "noclip": flags.SetNoClip(set); break;
            case "float": flags.SetFloat(set); break;
            case "missile": flags.SetMissile(set); break;
            case "dropped": flags.SetDropped(set); break;
            case "shadow": flags.SetShadow(set); break;
            case "noblood": flags.SetNoBlood(set); break;
            case "corpse": flags.SetCorpse(set); break;
            case "countkill": flags.SetCountKill(set); break;
            case "countitem": flags.SetCountItem(set); break;
            case "invisible": flags.SetInvisible(set); break;
            case "ismonster": flags.SetIsMonster(set); break;
            case "boss":
                flags.SetBoss(set);
                if (set)
                {
                    flags.SetNoRadiusDmg(true);
                    def.ExplicitAllowRadiusDmg = false;
                }
                break;
            case "bossdeath": def.BossDeath = set; break;
            case "map07boss1": flags.SetMap07Boss1(set); break;
            case "map07boss2": flags.SetMap07Boss2(set); break;
            case "e1m8boss": flags.SetE1M8Boss(set); break;
            case "e2m8boss": flags.SetE2M8Boss(set); break;
            case "e3m8boss": flags.SetE3M8Boss(set); break;
            case "e4m6boss": flags.SetE4M6Boss(set); break;
            case "e4m8boss": flags.SetE4M8Boss(set); break;
            case "friendly": flags.SetFriendly(set); break;
            case "dormant": flags.SetDormant(set); break;
            case "bright": flags.SetBright(set); break;
            case "spawnceiling": flags.SetSpawnCeiling(set); break;
            case "nointeraction":
                flags.SetNoBlockmap(set);
                flags.SetNoGravity(set);
                flags.SetNoClip(set);
                SetZDoomFlag(def, ZDoomEntityFlags.NoInteraction, set);
                break;
            case "noradiusdmg":
                flags.SetNoRadiusDmg(set);
                def.ExplicitAllowRadiusDmg = !set;
                break;
            case "noteleport": flags.SetNoTeleport(set); break;
            case "invulnerable": flags.SetInvulnerable(set); break;
            case "missilemore": flags.SetMissileMore(set); break;
            case "missileevenmore": flags.SetMissileEvenMore(set); break;
            case "thruactors": flags.SetThruActors(set); break;
            case "noautofire":
            case "weapon.noautofire": flags.SetWeaponNoAutofire(set); break;
            case "inventory.alwayspickup":
            case "alwayspickup":
                flags.SetInventoryAlwaysPickup(set);
                break;
            case "inventory.ignoreskill":
                flags.SetInventoryIgnoreSkill(set);
                break;
            case "inventory.undroppable":
                SetZDoomFlag(def, ZDoomEntityFlags.InventoryUndroppable, set);
                break;
            case "inventory.untossable":
                SetZDoomFlag(def, ZDoomEntityFlags.InventoryUntossable, set);
                break;
            case "inventory.autoactivate":
                SetZDoomFlag(def, ZDoomEntityFlags.InventoryAutoActivate, set);
                break;
            case "notimefreeze": SetZDoomFlag(def, ZDoomEntityFlags.NoTimeFreeze, set); break;
            case "dontharmclass": SetZDoomFlag(def, ZDoomEntityFlags.DontHarmClass, set); break;
            case "noicedeath": SetZDoomFlag(def, ZDoomEntityFlags.NoIceDeath, set); break;
            case "dontrip": SetZDoomFlag(def, ZDoomEntityFlags.DontRip, set); break;
            case "floorclip": SetZDoomFlag(def, ZDoomEntityFlags.FloorClip, set); break;
            case "bloodsplatter": SetZDoomFlag(def, ZDoomEntityFlags.BloodSplatter, set); break;
            case "nodamagethrust": SetZDoomFlag(def, ZDoomEntityFlags.NoDamageThrust, set); break;
            case "dontthrust": SetZDoomFlag(def, ZDoomEntityFlags.DontThrust, set); break;
            case "cannotpush": SetZDoomFlag(def, ZDoomEntityFlags.CannotPush, set); break;
            case "movewithsector": SetZDoomFlag(def, ZDoomEntityFlags.MoveWithSector, set); break;
            case "noblockmonst": SetZDoomFlag(def, ZDoomEntityFlags.NoBlockMonst, set); break;
            case "notonautomap": SetZDoomFlag(def, ZDoomEntityFlags.NoAutomap, set); break;
            case "hittracer": SetZDoomFlag(def, ZDoomEntityFlags.HitTracer, set); break;
            case "hitmaster": SetZDoomFlag(def, ZDoomEntityFlags.HitMaster, set); break;
            case "hittarget": SetZDoomFlag(def, ZDoomEntityFlags.HitTarget, set); break;
            case "thrughost": SetZDoomFlag(def, ZDoomEntityFlags.ThruGhost, set); break;
            case "nodamage": SetZDoomFlag(def, ZDoomEntityFlags.NoDamage, set); break;
            case "nopain": SetZDoomFlag(def, ZDoomEntityFlags.NoPain, set); break;
            case "frightened": SetZDoomFlag(def, ZDoomEntityFlags.Frightened, set); break;
            case "painless": SetZDoomFlag(def, ZDoomEntityFlags.Painless, set); break;
            case "forcepain": SetZDoomFlag(def, ZDoomEntityFlags.ForcePain, set); break;
            case "icedamage": SetZDoomFlag(def, ZDoomEntityFlags.IceDamage, set); break;
            case "ripper": flags.SetRipper(set); break;
            case "randomize": flags.SetRandomizeProjectile(set); break;
            case "stepmissile": flags.SetStepMissile(set); break;
            case "touchy": flags.SetTouchy(set); break;
            case "special": flags.SetSpecial(set); break;
            case "dontgib": flags.SetDontGib(set); break;
            case "dontcorpse": def.DontCorpse = set; break;
            case "noexplodefloor": def.NoExplodeFloor = set; break;
            case "ceilinghugger": def.CeilingHugger = set; break;
            case "floorhugger": def.FloorHugger = set; break;
            case "fullvolsee": flags.SetFullVolSee(set); break;
            case "fullvoldeath": flags.SetFullVolDeath(set); break;
            case "quicktoretaliate": flags.SetQuickToRetaliate(set); break;
            case "notarget": flags.SetNoTarget(set); break;
            case "justhit": flags.SetJustHit(set); break;
            case "justattacked": flags.SetJustAttacked(set); break;
            case "stealth": flags.SetStealth(set); break;
            case "allowthruflags": SetZDoomFlag(def, ZDoomEntityFlags.AllowThruFlags, set); break;
            case "seekermissile": SetZDoomFlag(def, ZDoomEntityFlags.SeekerMissile, set); break;
            case "puffonactors": SetZDoomFlag(def, ZDoomEntityFlags.PuffOnActors, set); break;
            case "puffgetsowner": SetZDoomFlag(def, ZDoomEntityFlags.PuffGetsOwner, set); break;
            case "thruspecies": SetZDoomFlag(def, ZDoomEntityFlags.ThruSpecies, set); break;
            case "mthruspecies": SetZDoomFlag(def, ZDoomEntityFlags.MThruSpecies, set); break;
            case "forceradiusdmg":
                flags.SetForceRadiusDmg(set);
                SetZDoomFlag(def, ZDoomEntityFlags.ForceRadiusDmg, set);
                break;
            case "flatsprite": SetRenderFlag(def, ZScriptRenderFlags.FlatSprite, set); break;
            case "wallsprite": SetRenderFlag(def, ZScriptRenderFlags.WallSprite, set); break;
            case "rollsprite": SetRenderFlag(def, ZScriptRenderFlags.RollSprite, set); break;
            case "rollcenter": SetRenderFlag(def, ZScriptRenderFlags.RollCenter, set); break;
            case "forcexybillboard": SetRenderFlag(def, ZScriptRenderFlags.ForceXyBillboard, set); break;
            case "forceybillboard": SetRenderFlag(def, ZScriptRenderFlags.ForceYBillboard, set); break;
            case "interpolateangles": SetRenderFlag(def, ZScriptRenderFlags.InterpolateAngles, set); break;
            case "spriteflip":
            case "xflip": SetRenderFlag(def, ZScriptRenderFlags.XFlip, set); break;
            case "yflip": SetRenderFlag(def, ZScriptRenderFlags.YFlip, set); break;
            case "causepain": SetZDoomFlag(def, ZDoomEntityFlags.CausePain, set); break;
            case "dontsplash": SetZDoomFlag(def, ZDoomEntityFlags.DontSplash, set); break;
            case "notautoaimed": SetZDoomFlag(def, ZDoomEntityFlags.NotAutoaimed, set); break;
            case "alwayspuff": SetZDoomFlag(def, ZDoomEntityFlags.AlwaysPuff, set); break;
            case "noextremedeath": SetZDoomFlag(def, ZDoomEntityFlags.NoExtremeDeath, set); break;
            case "extremedeath": SetZDoomFlag(def, ZDoomEntityFlags.ExtremeDeath, set); break;
            case "foilinvul": SetZDoomFlag(def, ZDoomEntityFlags.FoilInvul, set); break;
            case "foilbuddha": SetZDoomFlag(def, ZDoomEntityFlags.FoilBuddha, set); break;
            case "lowgravity":
                SetZDoomFlag(def, ZDoomEntityFlags.LowGravity, set);
                def.Properties.Gravity = set ? 0.125 : 1.0;
                break;
            case "quartergravity":
                SetZDoomFlag(def, ZDoomEntityFlags.QuarterGravity, set);
                def.Properties.Gravity = set ? 0.25 : 1.0;
                break;
            case "floatbob": SetZDoomFlag(def, ZDoomEntityFlags.FloatBob, set); break;
            case "dontharmspecies": SetZDoomFlag(def, ZDoomEntityFlags.DontHarmSpecies, set); break;
            case "bloodlessimpact": SetZDoomFlag(def, ZDoomEntityFlags.BloodlessImpact, set); break;
            case "skyexplode": SetZDoomFlag(def, ZDoomEntityFlags.SkyExplode, set); break;
            case "reflective": SetZDoomFlag(def, ZDoomEntityFlags.Reflective, set); break;
            case "mirrorreflect": SetZDoomFlag(def, ZDoomEntityFlags.MirrorReflect, set); break;
            case "aimreflect": SetZDoomFlag(def, ZDoomEntityFlags.AimReflect, set); break;
            case "ghost": SetZDoomFlag(def, ZDoomEntityFlags.Ghost, set); break;
            case "lookallaround": SetZDoomFlag(def, ZDoomEntityFlags.LookAllAround, set); break;
            case "noinfighting": SetZDoomFlag(def, ZDoomEntityFlags.NoInfighting, set); break;
            case "nodropoff": SetZDoomFlag(def, ZDoomEntityFlags.NoDropoff, set); break;
            case "weapon.noautoaim": SetZDoomFlag(def, ZDoomEntityFlags.WeaponNoAutoaim, set); break;
            case "weapon.ammo_optional": SetZDoomFlag(def, ZDoomEntityFlags.WeaponAmmoOptional, set); break;
            case "weapon.alt_ammo_optional": SetZDoomFlag(def, ZDoomEntityFlags.WeaponAltAmmoOptional, set); break;
            case "weapon.dontbob": SetZDoomFlag(def, ZDoomEntityFlags.WeaponDontBob, set); break;
            case "weapon.meleeweapon": flags.SetWeaponMeleeWeapon(set); break;
            case "weapon.noalert": flags.SetWeaponNoAlert(set); break;
            case "weapon.no_auto_switch":
            case "weapon.noautoswitchto":
                flags.SetWeaponNoAutoSwitch(set);
                break;
            case "weapon.wimpy_weapon": flags.SetWeaponWimpyWeapon(set); break;
            case "inventory.persistentpower": SetZDoomFlag(def, ZDoomEntityFlags.InventoryPersistentPower, set); break;
            case "inventory.quiet": SetZDoomFlag(def, ZDoomEntityFlags.InventoryQuiet, set); break;
            case "inventory.noscreenblink": def.InventoryNoScreenBlink = set; break;
            case "bounceonfloors": SetZDoomFlag(def, ZDoomEntityFlags.BounceOnFloors, set); break;
            case "bounceonwalls": SetZDoomFlag(def, ZDoomEntityFlags.BounceOnWalls, set); break;
            case "bounceonceilings": def.BounceOnCeilings = set; break;
            case "usebouncestate": def.UseBounceState = set; break;
            case "bounceonactors":
            case "allowbounceonactors":
                SetZDoomFlag(def, ZDoomEntityFlags.BounceOnActors, set);
                break;
            case "bounceautooff":
            case "bounceautooffflooronly":
                def.Properties.BounceAutoOff = set;
                break;
            case "doombounce":
                if (set) def.ApplyBounceType(DecorateBounceType.Doom);
                else if (def.Properties.BounceType == DecorateBounceType.Doom) def.ApplyBounceType(DecorateBounceType.None);
                break;
            case "hereticbounce":
                if (set) def.ApplyBounceType(DecorateBounceType.Heretic);
                else if (def.Properties.BounceType == DecorateBounceType.Heretic) def.ApplyBounceType(DecorateBounceType.None);
                break;
            case "hexenbounce":
                if (set) def.ApplyBounceType(DecorateBounceType.Hexen);
                else if (def.Properties.BounceType == DecorateBounceType.Hexen) def.ApplyBounceType(DecorateBounceType.None);
                break;
            case "mbfbouncer":
                flags.SetMbfBouncer(set);
                SetZDoomFlag(def, ZDoomEntityFlags.BounceOnFloors | ZDoomEntityFlags.BounceOnWalls, set);
                break;
        }
    }

    private static void ApplyStatesBlocks(
        EntityDefinition def,
        ZScriptClass cls,
        EntityDefinition? parentDef,
        EntityDefinitionComposer composer,
        EntityFrameTable frameTable,
        ZScriptCompiler compiler)
    {
        int actionFuncIdx = 0;
        var pendingGotos = new List<(EntityFrame Frame, ZScriptStateGoto Goto)>();
        var pendingLabelGotos = new List<(List<string> Labels, ZScriptStateGoto Goto)>();

        foreach (var block in cls.StatesBlocks)
        {
            var pendingLabels = new List<string>();
            int? lastLabelStart = null;
            EntityFrame? prevFrame = null;

            foreach (var item in block.Items)
            {
                switch (item)
                {
                    case ZScriptStateLabel lbl:
                        pendingLabels.Add(lbl.Label);
                        break;

                    case ZScriptStateFrame sf:
                    {
                        int tics;
                        int randMin = -1, randMax = -1;
                        if (sf.DurationExpr is CallExpr durCall &&
                            durCall.Callee is IdentifierExpr durId &&
                            durId.Name.Equals("random", StringComparison.OrdinalIgnoreCase) &&
                            durCall.Arguments.Count >= 2)
                        {
                            int a = compiler.EvaluateConstExpr(durCall.Arguments[0].Value, cls).AsInt();
                            int b = compiler.EvaluateConstExpr(durCall.Arguments[1].Value, cls).AsInt();
                            randMin = Math.Min(a, b);
                            randMax = Math.Max(a, b);
                            tics = randMin;
                        }
                        else
                        {
                            tics = compiler.EvaluateConstExpr(sf.DurationExpr, cls).AsInt();
                        }

                        var props = new EntityFrameProperties
                        {
                            Bright = sf.Bright,
                            Fast = sf.Fast,
                            Slow = sf.Slow,
                            NoDelay = sf.NoDelay,
                            CanRaise = sf.CanRaise,
                            Light = sf.Lights.Count > 0 ? sf.Lights[0] : string.Empty,
                            Offset = sf.OffsetX != null || sf.OffsetY != null
                                ? new Vec2I(
                                    sf.OffsetX != null ? compiler.EvaluateConstExpr(sf.OffsetX, cls).AsInt() : 0,
                                    sf.OffsetY != null ? compiler.EvaluateConstExpr(sf.OffsetY, cls).AsInt() : 0)
                                : Vec2I.Zero
                        };

                        VmFunction? scriptAction = null;
                        EntityActionFunctions.ActionFunction? directAction = null;
                        bool scriptSlowLook = false, scriptSlowChase = false, scriptSlowTracer = false;
                        if (sf.AnonymousBlock != null || sf.ActionCall != null)
                        {
                            if (actionFuncIdx < cls.StateActionFunctions.Count)
                                scriptAction = cls.StateActionFunctions[actionFuncIdx++];

                            // Bind simple 0-arg ZScript state actions (e.g. A_Look(), A_LookEx(), A_Chase(), A_Tracer())
                            // directly to native EntityActionFunctions when not overridden by bytecode, avoiding VM overhead
                            // and enabling FastActionKind + SlowTick throttling automatically.
                            if (sf.AnonymousBlock == null &&
                                sf.ActionCall is CallExpr callExpr &&
                                callExpr.Arguments.Count == 0 &&
                                callExpr.Callee is IdentifierExpr idExpr)
                            {
                                string callName = idExpr.Name;
                                var resolvedMethod = cls.FindMethod(callName);
                                if (resolvedMethod == null || resolvedMethod.NativeImpl != null)
                                {
                                    if (callName.Equals("A_Look", StringComparison.OrdinalIgnoreCase) ||
                                        callName.Equals("A_LookEx", StringComparison.OrdinalIgnoreCase))
                                    {
                                        directAction = EntityActionFunctions.A_Look;
                                        scriptAction = null;
                                    }
                                    else if (callName.Equals("A_Chase", StringComparison.OrdinalIgnoreCase))
                                    {
                                        directAction = EntityActionFunctions.A_Chase;
                                        scriptAction = null;
                                    }
                                    else if (callName.Equals("A_Tracer", StringComparison.OrdinalIgnoreCase))
                                    {
                                        directAction = EntityActionFunctions.A_Tracer;
                                        scriptAction = null;
                                    }
                                }
                            }

                            if (scriptAction != null)
                                ClassifyZScriptSlowTick(scriptAction, out scriptSlowLook, out scriptSlowChase, out scriptSlowTracer);
                        }

                        bool keepSprite = sf.Sprite is "####" or "----";
                        string resolvedSprite = sf.Sprite;
                        if (keepSprite)
                        {
                            if (prevFrame != null)
                                resolvedSprite = prevFrame.Sprite;
                            else if (def.SpawnState.HasValue && (uint)def.SpawnState.Value < (uint)frameTable.Frames.Count)
                                resolvedSprite = frameTable.Frames[def.SpawnState.Value].Sprite;
                            else
                                resolvedSprite = Constants.InvisibleSprite;
                        }

                        string frameChars = sf.Frames.Length > 0 ? sf.Frames : "A";
                        for (int ci = 0; ci < frameChars.Length; ci++)
                        {
                            char fc = char.ToUpperInvariant(frameChars[ci]);
                            bool keepFrame = fc is '#' or '-';
                            int frameNum = keepFrame && prevFrame != null
                                ? prevFrame.Frame
                                : fc - 'A';
                            if (frameNum < 0 || frameNum >= 29) frameNum = 0;

                            int nextPlaceholder = frameTable.Frames.Count + 1;
                            var ef = new EntityFrame(frameTable, resolvedSprite, frameNum, tics, props, directAction, nextPlaceholder, cls.Name)
                            {
                                ScriptAction = scriptAction,
                                RandomTicksMin = randMin,
                                RandomTicksMax = randMax,
                                KeepSprite = keepSprite,
                                KeepFrame = keepFrame
                            };
                            if (scriptSlowLook) ef.IsSlowTickLook = true;
                            if (scriptSlowChase) ef.IsSlowTickChase = true;
                            if (scriptSlowTracer) ef.IsSlowTickTracer = true;
                            frameTable.AddFrame(ef, mapVanillaFrame: false);

                            if (pendingLabels.Count > 0)
                            {
                                lastLabelStart = ef.MasterFrameIndex;
                                foreach (var label in pendingLabels)
                                    AssignStateLabel(def, label, ef.MasterFrameIndex);
                                pendingLabels.Clear();
                            }

                            if (prevFrame != null)
                                prevFrame.NextFrameIndex = ef.MasterFrameIndex;

                            prevFrame = ef;
                        }
                        break;
                    }

                    case ZScriptStateFlow flow:
                    {
                        if (prevFrame == null)
                        {
                            if (flow.Kind == ZScriptStateFlowKind.Stop && pendingLabels.Count > 0)
                            {
                                foreach (var lbl in pendingLabels)
                                    RemoveStateLabel(def, lbl);
                                pendingLabels.Clear();
                            }
                            break;
                        }
                        switch (flow.Kind)
                        {
                            case ZScriptStateFlowKind.Stop:
                                prevFrame.BranchType = ActorStateBranch.Stop;
                                prevFrame.NextFrameIndex = Constants.NullFrameIndex;
                                break;
                            case ZScriptStateFlowKind.Wait:
                                prevFrame.BranchType = ActorStateBranch.Wait;
                                prevFrame.NextFrameIndex = prevFrame.MasterFrameIndex;
                                break;
                            case ZScriptStateFlowKind.Loop:
                                prevFrame.BranchType = ActorStateBranch.Loop;
                                prevFrame.NextFrameIndex = lastLabelStart ?? prevFrame.MasterFrameIndex;
                                break;
                            case ZScriptStateFlowKind.Fail:
                                prevFrame.BranchType = ActorStateBranch.Fail;
                                prevFrame.NextFrameIndex = Constants.NullFrameIndex;
                                break;
                        }
                        prevFrame = null;
                        break;
                    }

                    case ZScriptStateGoto gt:
                    {
                        if (pendingLabels.Count > 0)
                        {
                            pendingLabelGotos.Add((new List<string>(pendingLabels), gt));
                            pendingLabels.Clear();
                        }
                        if (prevFrame != null)
                        {
                            prevFrame.BranchType = ActorStateBranch.Goto;
                            pendingGotos.Add((prevFrame, gt));
                            prevFrame = null;
                        }
                        break;
                    }
                }
            }

            if (prevFrame != null)
            {
                prevFrame.BranchType = ActorStateBranch.Stop;
                prevFrame.NextFrameIndex = Constants.NullFrameIndex;
            }
        }

        // Resolve label-to-goto redirects first (e.g. `AltSee: Goto Super::See;`)
        foreach (var (labels, gt) in pendingLabelGotos)
        {
            int targetIdx = ResolveGotoTarget(def, parentDef, composer, frameTable, gt);
            if (targetIdx >= 0)
            {
                foreach (var lbl in labels)
                    AssignStateLabel(def, lbl, targetIdx);
            }
        }

        // Resolve frame goto branches
        foreach (var (frame, gt) in pendingGotos)
        {
            int targetIdx = ResolveGotoTarget(def, parentDef, composer, frameTable, gt);
            frame.NextFrameIndex = targetIdx >= 0 ? targetIdx : Constants.NullFrameIndex;
        }
    }

    private static int ResolveGotoTarget(
        EntityDefinition def,
        EntityDefinition? parentDef,
        EntityDefinitionComposer composer,
        EntityFrameTable frameTable,
        ZScriptStateGoto gt)
    {
        EntityDefinition? lookupDef = def;
        if (!string.IsNullOrEmpty(gt.Qualifier))
        {
            lookupDef = gt.Qualifier.Equals("Super", StringComparison.OrdinalIgnoreCase)
                ? parentDef
                : composer.GetByExactName(gt.Qualifier);
        }

        if (lookupDef != null && lookupDef.States.Labels.TryGetValue(gt.Label, out int targetIdx))
            return Math.Clamp(targetIdx + gt.Offset, 0, frameTable.Frames.Count - 1);
        return -1;
    }

    private static void RemoveStateLabel(EntityDefinition def, string label)
    {
        def.States.Labels.Remove(label);
        switch (label.ToLowerInvariant())
        {
            case "spawn": def.SpawnState = null; break;
            case "see": def.SeeState = null; break;
            case "melee": def.MeleeState = null; break;
            case "missile": def.MissileState = null; break;
            case "pain": def.PainState = null; break;
            case "death": def.DeathState = null; break;
            case "xdeath": def.XDeathState = null; break;
            case "raise": def.RaiseState = null; break;
            case "heal": def.HealState = null; break;
            case "crash": def.CrashState = null; break;
            case "xcrash": def.XCrashState = null; break;
        }
        if (label.StartsWith("Crash.", StringComparison.OrdinalIgnoreCase) ||
            label.StartsWith("XCrash.", StringComparison.OrdinalIgnoreCase))
        {
            def.HasTypedCrashStates = false;
            foreach (var existing in def.States.Labels.Keys)
            {
                if (existing.StartsWith("Crash.", StringComparison.OrdinalIgnoreCase) ||
                    existing.StartsWith("XCrash.", StringComparison.OrdinalIgnoreCase))
                {
                    def.HasTypedCrashStates = true;
                    break;
                }
            }
        }
    }

    private static void AssignStateLabel(EntityDefinition def, string label, int frameIndex)
    {
        def.States.Labels[label] = frameIndex;
        switch (label.ToLowerInvariant())
        {
            case "spawn": def.SpawnState = frameIndex; break;
            case "see": def.SeeState = frameIndex; break;
            case "melee": def.MeleeState = frameIndex; break;
            case "missile": def.MissileState = frameIndex; break;
            case "pain": def.PainState = frameIndex; break;
            case "death": def.DeathState = frameIndex; break;
            case "xdeath": def.XDeathState = frameIndex; break;
            case "raise": def.RaiseState = frameIndex; break;
            case "heal": def.HealState = frameIndex; break;
            case "crash": def.CrashState = frameIndex; break;
            case "xcrash": def.XCrashState = frameIndex; break;
        }
        if (label.StartsWith("Crash.", StringComparison.OrdinalIgnoreCase) ||
            label.StartsWith("XCrash.", StringComparison.OrdinalIgnoreCase))
        {
            def.HasTypedCrashStates = true;
        }
    }

    internal static void ClassifyZScriptSlowTick(VmFunction fn, out bool isSlowLook, out bool isSlowChase, out bool isSlowTracer, int depth = 0)
    {
        isSlowLook = false;
        isSlowChase = false;
        isSlowTracer = false;
        var refs = fn.RefConsts;
        for (int i = 0; i < refs.Length; i++)
        {
            if (refs[i] is not ZScriptMethodInfo m)
                continue;
            string name = m.Name;
            if (name.Equals("A_Look", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("A_LookEx", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("A_Look2", StringComparison.OrdinalIgnoreCase) ||
                name.Equals("A_TurretLook", StringComparison.OrdinalIgnoreCase))
            {
                isSlowLook = true;
            }
            else if (name.Equals("A_Chase", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("A_VileChase", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("A_HealChase", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("A_Wander", StringComparison.OrdinalIgnoreCase))
            {
                isSlowChase = true;
            }
            else if (name.Equals("A_Tracer", StringComparison.OrdinalIgnoreCase) ||
                     name.Equals("A_SeekTracer", StringComparison.OrdinalIgnoreCase))
            {
                isSlowTracer = true;
            }
            else if (depth == 0 && m.Bytecode != null)
            {
                ClassifyZScriptSlowTick(m.Bytecode, out bool subLook, out bool subChase, out bool subTracer, depth + 1);
                isSlowLook |= subLook;
                isSlowChase |= subChase;
                isSlowTracer |= subTracer;
            }
        }
    }
}
