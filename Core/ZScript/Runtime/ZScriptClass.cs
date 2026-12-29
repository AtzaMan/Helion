using System;
using System.Collections.Generic;
using Helion.ZScript.Compiler;
using Helion.ZScript.Compiler.Ast;

namespace Helion.ZScript.Runtime;

public delegate ZScriptValue ZScriptNativeGetter(ZScriptVm vm, ZScriptObject? instance);
public delegate void ZScriptNativeSetter(ZScriptVm vm, ZScriptObject? instance, ZScriptValue value);
public delegate void ZScriptNativeMethod(ZScriptVm vm, ZScriptObject? self, ReadOnlySpan<ZScriptValue> args, Span<ZScriptValue> results, out int resultCount);

public enum ZScriptNativeFieldFastKind : byte
{
    None = 0,
    InventoryOwner,
    ObjectDestroyed,
    ActorFlags1Bit,
    ActorFlags2Bit,
    ActorFlags3Bit,
    ActorAngle,
    ActorPitch,
    ActorHealth,
    ActorMoveDir,
    ActorCurState,
    ActorSpawnState,
    ActorSeeState,
    ActorZDoomFlagBit,
    ActorRenderFlagBit,
    ActorTarget,
    ActorHeight,
    StateSprite,
    StateFrame,
    StateTics,
    StateNextState,
    CVarInt,
    CVarBool,
    CVarFloat,
    ActorPosX,
    ActorPosY,
    ActorPosZ,
    ActorVelX,
    ActorVelY,
    ActorVelZ,
    ActorScaleX,
    ActorScaleY,
    ActorAlpha,
    ActorRoll,
    ActorTics,
    ActorSpeed,
    ActorWaterLevel,
    ActorRadius,
    ActorMaster,
    ActorTracer,
    ActorCeilingPic,
    ActorFloorPic,
    GlobalSkyFlatNum,
    LevelMapTime,
    ActorPos,
    ActorVel,
    ActorSprite,
}

public sealed class ZScriptFieldInfo
{
    public string Name { get; }
    public ZScriptType Type { get; }
    public ZScriptModifiers Modifiers { get; }
    public ZScriptScope Scope { get; }
    public ZScriptClass Owner { get; }

    // Script storage slot (-1 when native or static)
    public int SlotIndex { get; set; } = -1;
    public bool IsNative => NativeGetter != null || Modifiers.HasFlag(ZScriptModifiers.Native);
    public bool IsStatic => Modifiers.HasFlag(ZScriptModifiers.Static);
    public bool IsTransient => Modifiers.HasFlag(ZScriptModifiers.Transient);
    public bool IsReadOnly => Modifiers.HasFlag(ZScriptModifiers.ReadOnly);
    public int FixedArrayLength { get; set; } // 0 = scalar
    public int[]? FixedArrayDimensions { get; set; } // multi-dimensional fixed array dimensions
    public ZScriptValue? InitialStaticValue { get; set; }

    // Optional bitflag mapping (for ZScript flagdef like `flagdef SOLID : flags1, 1;`)
    public string? FlagTargetField { get; set; }
    public int FlagBitIndex { get; set; } = -1;

    // AOT-safe native engine accessors
    public ZScriptNativeGetter? NativeGetter { get; set; }
    public ZScriptNativeSetter? NativeSetter { get; set; }
    public ZScriptNativeFieldFastKind FastKind { get; set; }
    public bool IsTickQuiescencePure { get; set; }
    public int FastFlagMask { get; set; }
    internal ZScriptWorldRuntime? CachedCVarRuntime;
    internal ZScriptCVar? CachedCVar;

    public ZScriptFieldInfo(string name, ZScriptType type, ZScriptModifiers modifiers, ZScriptScope scope, ZScriptClass owner)
    {
        Name = name;
        Type = type;
        Modifiers = modifiers;
        Scope = scope;
        Owner = owner;
    }
}

public sealed class ZScriptParamInfo(string name, ZScriptType type, ZScriptModifiers modifiers, ZScriptValue? defaultValue)
{
    public string Name { get; } = name;
    public ZScriptType Type { get; } = type;
    public ZScriptModifiers Modifiers { get; } = modifiers;
    public ZScriptValue? DefaultValue { get; } = defaultValue;
    public bool IsOut => Modifiers.HasFlag(ZScriptModifiers.Out);
}

public enum ZScriptNativeMethodFastKind : byte
{
    None = 0,
    InStateSequence,
    DeltaAngle,
    Normalize180,
    ActorIsFrozen,
    ActorSetAngle,
    ActorSetPitch,
    ObjectGetClassName,
    ActorTick,
    ActorCheckInventory,
    ActorCheckSight,
    ActorDistance3DSquared,
    ActorDistance3D,
    ActorDistance2D,
    ActorIsFriend,
    ActorResolveState,
    ActorFindState,
    ActorSetState,
    ActorGetAge,
    ActorCheckNoDelay,
    ActorFadeOut,
    ActorSetOriginOffset,
    LevelIsFrozen,
    ActorSetScale,
    ActorSetShade,
    ActorSetRoll,
    ActorSetOrigin,
    ActorVec2Angle,
    ActorCountInv,
    ObjectRandom,
    ObjectFRandom,
    EventHandlerFind,
    ActorChase,
    ActorWander,
    ActorFaceTarget,
    ClassMetaGetClassName,
    ObjectRotateVector,
    ObjectRandomPick,
    ActorAimTarget,
    ActorCopyBloodColor,
    ActorAddZ,
    ActorReturnFalse,
    ActorVec3Offset,
    ThinkerIteratorNext,
    ThinkerIteratorReinit,
    ThinkerIteratorCountRemaining,
    BlockThingsIteratorNext,
    LevelSpawnParticle,
    TexManCheckForTexture,
    ActorGetSpriteIndex,
    CVarFindCVar,
    CVarGetBool,
    CVarGetInt,
    CVarGetFloat,
}

public sealed class ZScriptMethodInfo
{
    public string Name { get; }
    public ZScriptClass Owner { get; }
    public List<ZScriptType> ReturnTypes { get; }
    public List<ZScriptParamInfo> Parameters { get; } = [];
    public ZScriptModifiers Modifiers { get; }
    public ZScriptScope Scope { get; }
    public int VTableIndex { get; set; } = -1;
    public bool IsStatic => Modifiers.HasFlag(ZScriptModifiers.Static);
    public bool IsVirtual => Modifiers.HasFlag(ZScriptModifiers.Virtual) || Modifiers.HasFlag(ZScriptModifiers.Override);
    public bool IsFinal => Modifiers.HasFlag(ZScriptModifiers.Final);
    public bool IsNative => NativeImpl != null || Modifiers.HasFlag(ZScriptModifiers.Native);
    public bool IsAction => Modifiers.HasFlag(ZScriptModifiers.Action);
    public bool IsVarArg => Modifiers.HasFlag(ZScriptModifiers.VarArg);

    public VmFunction? Bytecode { get; set; }
    public ZScriptNativeMethod? NativeImpl { get; set; }
    public ZScriptNativeMethodFastKind FastKind { get; set; }
    public bool IsNoOp { get; set; }
    public bool IsTransientSafe { get; set; }
    public bool IsTickQuiescencePure { get; set; }
    public ZScriptMethodDecl? AstDecl { get; set; }
    public string NativeFrameName { get; }

    public ZScriptMethodInfo(string name, ZScriptClass owner, List<ZScriptType> returnTypes, ZScriptModifiers modifiers, ZScriptScope scope)
    {
        Name = name;
        Owner = owner;
        ReturnTypes = returnTypes;
        Modifiers = modifiers;
        Scope = scope;
        NativeFrameName = $"{owner.Name}.{name} [native]";
    }

    public ZScriptType PrimaryReturnType => ReturnTypes.Count > 0 ? ReturnTypes[0] : ZScriptType.Void;
}

public sealed class ZScriptPooledStructSpec(ZScriptClass cls, int slotIndex)
{
    public readonly ZScriptClass Class = cls;
    public readonly int SlotIndex = slotIndex;
}

public sealed class ZScriptClass
{
    public string Name { get; }
    public ZScriptClass? Parent { get; set; }
    public string? ParentName { get; set; }
    public string? ReplacesName { get; set; }
    public ZScriptClass? ReplacedBy { get; set; }
    public ZScriptModifiers Modifiers { get; set; }
    public ZScriptScope Scope { get; set; }
    public bool IsStruct { get; }
    public bool IsAbstract => Modifiers.HasFlag(ZScriptModifiers.Abstract);
    public bool IsFinal => Modifiers.HasFlag(ZScriptModifiers.Final);
    public bool IsNative => Modifiers.HasFlag(ZScriptModifiers.Native);

    // Dense script field counts (including inherited non-native fields)
    public int IntFieldCount { get; set; }
    public int FloatFieldCount { get; set; }
    public int StringFieldCount { get; set; }
    public int RefFieldCount { get; set; }

    public List<ZScriptFieldInfo> AllFields { get; } = [];
    public Dictionary<string, ZScriptFieldInfo> FieldsByName { get; } = new(StringComparer.OrdinalIgnoreCase);

    public List<ZScriptMethodInfo> VTable { get; } = [];
    public Dictionary<string, ZScriptMethodInfo> MethodsByName { get; } = new(StringComparer.OrdinalIgnoreCase);
    private bool[]? m_overriddenVTableSlots;

    internal void MarkVTableSlotOverridden(int slot)
    {
        m_overriddenVTableSlots ??= new bool[VTable.Count];
        if ((uint)slot < (uint)m_overriddenVTableSlots.Length)
            m_overriddenVTableSlots[slot] = true;
    }

    internal bool IsVTableSlotOverridden(int slot) =>
        m_overriddenVTableSlots != null &&
        (uint)slot < (uint)m_overriddenVTableSlots.Length &&
        m_overriddenVTableSlots[slot];

    public Dictionary<string, ZScriptValue> Constants { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ZScriptDefaultItem> DefaultItems { get; } = [];
    public List<ZScriptStatesBlock> StatesBlocks { get; } = [];

    // Compiled anonymous state functions indexed per frame in this class
    public List<VmFunction> StateActionFunctions { get; } = [];

    // Optional compiled Default { DamageFunction (...); } expression
    public VmFunction? DamageFunction { get; set; }

    // Precomputed hot-path flags for Helion's WorldBase / EntityManager
    public bool IsActor { get; set; }
    public bool IsThinker { get; set; }
    public bool IsInventory { get; set; }
    public bool IsCustomInventory { get; set; }
    public bool IsWeapon { get; set; }
    public bool IsEventHandler { get; set; }
    public bool IsStaticEventHandler { get; set; }
    public bool HasCustomTick { get; set; }
    public bool HasCustomDoEffect { get; set; }
    public ZScriptMethodInfo? CachedTickMethod { get; set; }
    public ZScriptMethodInfo? CachedDoEffectMethod { get; set; }
    internal int CachedNameId;
    private ulong m_ancestorNameBloom;

    internal ulong GetAncestorNameBloom()
    {
        ulong mask = m_ancestorNameBloom;
        if (mask != 0)
            return mask;
        for (var c = this; c != null; c = c.Parent)
            mask |= Helion.World.Entities.Entity.ComputeInventoryBloomMask(c.Name);
        if (mask == 0)
            mask = 1UL;
        m_ancestorNameBloom = mask;
        return mask;
    }
    private Dictionary<int, bool>? m_entityDefMatchCache;

    public bool IsEntityDefMatch(Helion.World.Entities.Definition.EntityDefinition def)
    {
        m_entityDefMatchCache ??= [];
        if (m_entityDefMatchCache.TryGetValue(def.Id, out bool cached))
            return cached;
        bool match = def.IsType(Name);
        m_entityDefMatchCache[def.Id] = match;
        return match;
    }
    public bool HasCustomModifyDamage { get; set; }
    public bool HasCustomAbsorbDamage { get; set; }
    public bool HasCustomPickupMessage { get; set; }
    public bool HasCustomTryPickup { get; set; }
    public bool HasCustomUse { get; set; }
    public bool HasCustomHandlePickup { get; set; }
    public bool HasCustomPostBeginPlay { get; set; }
    public bool HasCustomBeginPlay { get; set; }
    public bool HasCustomOnDestroy { get; set; }
    public bool HasCustomDamageMobj { get; set; }
    public bool HasCustomDie { get; set; }
    public bool HasCustomCanCollideWith { get; set; }
    public bool HasCustomSpecialMissileHit { get; set; }
    public bool HasCustomSpecialBounceHit { get; set; }
    public bool HasCustomTouch { get; set; }
    public bool HasCustomUsed { get; set; }
    public bool HasCustomCanRaise { get; set; }

    // Default field values template (populated from field initializers / Default block)
    public Dictionary<string, ZScriptValue> DefaultFieldValues { get; } = new(StringComparer.OrdinalIgnoreCase);

    // Nested structs declared inside this class/struct
    public ZScriptClass? EnclosingClass { get; set; }
    public Dictionary<string, ZScriptClass> NestedStructs { get; } = new(StringComparer.OrdinalIgnoreCase);

    // ZScript `property Foo: field1, field2;` definitions
    public Dictionary<string, List<string>> Properties { get; } = new(StringComparer.OrdinalIgnoreCase);

    public ZScriptClass(string name, bool isStruct = false)
    {
        Name = name;
        IsStruct = isStruct;
    }

    public bool IsDescendantOf(ZScriptClass? ancestor)
    {
        if (ancestor == null) return false;
        for (var cur = this; cur != null; cur = cur.Parent)
        {
            if (cur == ancestor)
                return true;
        }
        return false;
    }

    public bool IsDescendantOf(string ancestorName)
    {
        for (var cur = this; cur != null; cur = cur.Parent)
        {
            if (cur.Name.Equals(ancestorName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public bool IsDescendantOf(ReadOnlySpan<char> ancestorName)
    {
        for (var cur = this; cur != null; cur = cur.Parent)
        {
            if (cur.Name.AsSpan().Equals(ancestorName, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    public ZScriptFieldInfo? FindField(string name)
    {
        if (FieldsByName.TryGetValue(name, out var f))
            return f;
        return Parent?.FindField(name);
    }

    public ZScriptMethodInfo? FindMethod(string name)
    {
        if (MethodsByName.TryGetValue(name, out var m))
            return m;
        return Parent?.FindMethod(name);
    }

    public ZScriptMethodInfo? FindSuperMethod(string name) => Parent?.FindMethod(name);

    public bool TryFindConstant(string name, out ZScriptValue val)
    {
        if (Constants.TryGetValue(name, out val))
            return true;
        if (Parent != null && Parent.TryFindConstant(name, out val))
            return true;
        if (EnclosingClass != null && EnclosingClass.TryFindConstant(name, out val))
            return true;
        val = default;
        return false;
    }

    public bool TryFindDefaultFieldValue(string name, out ZScriptValue val)
    {
        if (DefaultFieldValues.TryGetValue(name, out val))
            return true;
        if (Parent != null)
            return Parent.TryFindDefaultFieldValue(name, out val);
        val = default;
        return false;
    }

    public ZScriptClass? FindNestedStruct(string name)
    {
        if (NestedStructs.TryGetValue(name, out var nested))
            return nested;
        if (Parent?.FindNestedStruct(name) is { } parentNested)
            return parentNested;
        return EnclosingClass?.FindNestedStruct(name);
    }

    public bool TryFindProperty(string name, out List<string> fieldNames)
    {
        if (Properties.TryGetValue(name, out fieldNames!))
            return true;
        if (Parent != null)
            return Parent.TryFindProperty(name, out fieldNames);
        fieldNames = null!;
        return false;
    }

    public ZScriptObject CreateInstance(int objectId, object? nativeHost = null)
    {
        if (nativeHost == null)
        {
            if (Name.Equals("MapIterator", StringComparison.OrdinalIgnoreCase))
                nativeHost = new ZScriptMapIterator();
            else if (Name.Equals("Shape2D", StringComparison.OrdinalIgnoreCase))
                nativeHost = new ZScriptShape2D();
            else if (Name.Equals("Shape2DTransform", StringComparison.OrdinalIgnoreCase))
                nativeHost = new ZScriptShape2DTransform();
        }
        var obj = IsThinker
            ? new ZScriptThinker(this, objectId, nativeHost)
            : new ZScriptObject(this, objectId, nativeHost);

        InitializeObjectFields(obj);
        return obj;
    }

    private bool? m_isPoolableLocalStruct;

    public bool IsPoolableLocalStruct()
    {
        if (m_isPoolableLocalStruct.HasValue)
            return m_isPoolableLocalStruct.Value;

        bool ok = IsStruct && !IsThinker && !IsActor && Parent == null && DefaultFieldValues.Count == 0 &&
                  !Name.Equals("MapIterator", StringComparison.OrdinalIgnoreCase) &&
                  !Name.Equals("Shape2D", StringComparison.OrdinalIgnoreCase) &&
                  !Name.Equals("Shape2DTransform", StringComparison.OrdinalIgnoreCase);
        if (ok)
        {
            for (int i = 0; i < AllFields.Count; i++)
            {
                var f = AllFields[i];
                if (f.IsNative || f.IsStatic || f.SlotIndex < 0)
                    continue;
                if (f.FixedArrayLength > 0 || f.FixedArrayDimensions != null ||
                    f.Type.Kind is ZScriptTypeKind.Array or ZScriptTypeKind.Map ||
                    (f.Type.Kind == ZScriptTypeKind.Struct &&
                     !(f.Type.ClassDef != null &&
                       (f.Type.ClassDef.Name.Equals("TextureID", StringComparison.OrdinalIgnoreCase) ||
                        f.Type.ClassDef.Name.Equals("F3DFloor", StringComparison.OrdinalIgnoreCase) ||
                        f.Type.ClassDef.Name.Equals("Line", StringComparison.OrdinalIgnoreCase) ||
                        f.Type.ClassDef.Name.Equals("Sector", StringComparison.OrdinalIgnoreCase)))))
                {
                    ok = false;
                    break;
                }
            }
        }
        m_isPoolableLocalStruct = ok;
        return ok;
    }

    public void ResetStructForReuse(ZScriptObject obj)
    {
        if (obj.IntFields.Length > 0)
            Array.Clear(obj.IntFields);
        if (obj.FloatFields.Length > 0)
            Array.Clear(obj.FloatFields);
        for (int i = 0; i < obj.StringFields.Length; i++)
            obj.StringFields[i] = string.Empty;
        if (obj.RefFields.Length == 0)
            return;

        for (int i = 0; i < AllFields.Count; i++)
        {
            var f = AllFields[i];
            if (f.IsNative || f.IsStatic || f.SlotIndex < 0 || f.Type.RegKind != ZScriptRegKind.Ref)
                continue;
            int slot = f.SlotIndex;
            switch (f.Type.Kind)
            {
                case ZScriptTypeKind.Vector2:
                    if (obj.RefFields[slot] is ZScriptVec2 v2 && !v2.IsShared) { v2.X = 0; v2.Y = 0; }
                    else obj.RefFields[slot] = new ZScriptVec2();
                    break;
                case ZScriptTypeKind.Vector3:
                    if (obj.RefFields[slot] is ZScriptVec3 v3 && !v3.IsShared) { v3.X = 0; v3.Y = 0; v3.Z = 0; }
                    else obj.RefFields[slot] = new ZScriptVec3();
                    break;
                case ZScriptTypeKind.Vector4:
                    if (obj.RefFields[slot] is ZScriptVec4 v4 && !v4.IsShared) { v4.X = 0; v4.Y = 0; v4.Z = 0; v4.W = 0; }
                    else obj.RefFields[slot] = new ZScriptVec4();
                    break;
                case ZScriptTypeKind.Quat:
                    if (obj.RefFields[slot] is ZScriptQuat q) { q.X = 0; q.Y = 0; q.Z = 0; q.W = 1; }
                    else obj.RefFields[slot] = new ZScriptQuat();
                    break;
                default:
                    obj.RefFields[slot] = null;
                    break;
            }
        }
    }

    public void InitializeObjectFields(ZScriptObject obj)
    {
        if (IntFieldCount == 0 && FloatFieldCount == 0 && StringFieldCount == 0 && RefFieldCount == 0)
            return;

        // Initialize complex reference fields (Arrays, Maps, Vectors, Fixed arrays) to non-null defaults
        for (int i = 0; i < AllFields.Count; i++)
        {
            var field = AllFields[i];
            if (field.IsNative || field.IsStatic || field.SlotIndex < 0)
                continue;

            if (field.FixedArrayDimensions is { Length: > 1 })
            {
                var arr = ZScriptArray.CreateFixed(field.Type, field.FixedArrayDimensions);
                arr.AssignOwner(obj);
                obj.RefFields[field.SlotIndex] = arr;
            }
            else if (field.FixedArrayLength > 0)
            {
                var arr = new ZScriptArray(field.Type);
                arr.Resize(field.FixedArrayLength);
                arr.AssignOwner(obj);
                obj.RefFields[field.SlotIndex] = arr;
            }
            else if (field.Type.Kind == ZScriptTypeKind.Array)
            {
                var arr = new ZScriptArray(field.Type.ElementType ?? ZScriptType.Int);
                arr.AssignOwner(obj);
                obj.RefFields[field.SlotIndex] = arr;
            }
            else if (field.Type.Kind == ZScriptTypeKind.Map)
            {
                obj.RefFields[field.SlotIndex] = new ZScriptMap(
                    field.Type.KeyType ?? ZScriptType.String,
                    field.Type.ElementType ?? ZScriptType.Int);
            }
            else if (field.Type.Kind == ZScriptTypeKind.Vector2)
            {
                obj.RefFields[field.SlotIndex] = new ZScriptVec2();
            }
            else if (field.Type.Kind == ZScriptTypeKind.Vector3)
            {
                obj.RefFields[field.SlotIndex] = new ZScriptVec3();
            }
            else if (field.Type.Kind == ZScriptTypeKind.Vector4)
            {
                obj.RefFields[field.SlotIndex] = new ZScriptVec4();
            }
            else if (field.Type.Kind == ZScriptTypeKind.Quat)
            {
                obj.RefFields[field.SlotIndex] = new ZScriptQuat();
            }
            else if (field.Type.Kind == ZScriptTypeKind.Struct && field.Type.ClassDef != null)
            {
                obj.RefFields[field.SlotIndex] = field.Type.ClassDef.CreateInstance(0);
            }
            else if (field.Type.RegKind == ZScriptRegKind.String)
            {
                obj.StringFields[field.SlotIndex] = string.Empty;
            }
        }

        // Apply ZScript class/parent default field initializers (base-first so subclass overrides parent)
        ApplyDefaultFieldValues(obj);
    }

    private void ApplyDefaultFieldValues(ZScriptObject obj)
    {
        Parent?.ApplyDefaultFieldValues(obj);
        if (DefaultFieldValues.Count == 0)
            return;

        foreach (var kv in DefaultFieldValues)
        {
            var field = FindField(kv.Key);
            if (field == null || field.IsNative || field.SlotIndex < 0)
                continue;

            var val = kv.Value;
            if (val.Kind == ZScriptRegKind.Ref)
            {
                if (val.RefVal is ZScriptVec2 v2) val = ZScriptValue.FromRef(v2.Clone());
                else if (val.RefVal is ZScriptVec3 v3) val = ZScriptValue.FromRef(v3.Clone());
                else if (val.RefVal is ZScriptVec4 v4) val = ZScriptValue.FromRef(v4.Clone());
                else if (val.RefVal is ZScriptQuat q) val = ZScriptValue.FromRef(q.Clone());
            }
            obj.SetScriptField(field, val);
        }
    }

    public override string ToString() => Name;
}

public class ZScriptObject
{
    public int ObjectId { get; }
    public ZScriptClass Class { get; }
    public bool IsDestroyed { get; set; }
    public bool IsDefaultObject { get; set; }
    internal bool IsTickQuiescent;
    internal bool IsVisualOrientationOnly;
    internal bool HasQuiescentFieldReaders;
    internal bool HasCheckReplacementReaders;
    internal bool IsPooledLocalStruct;
    internal byte TickProbeCooldown;
    public object? NativeHost { get; set; }
    internal ZScriptObject? NextInvChain;

    public long[] IntFields { get; }
    public double[] FloatFields { get; }
    public string[] StringFields { get; }
    public object?[] RefFields { get; }

    public ZScriptObject(ZScriptClass cls, int objectId, object? nativeHost = null)
    {
        Class = cls;
        ObjectId = objectId;
        NativeHost = nativeHost;
        IntFields = cls.IntFieldCount > 0 ? new long[cls.IntFieldCount] : Array.Empty<long>();
        FloatFields = cls.FloatFieldCount > 0 ? new double[cls.FloatFieldCount] : Array.Empty<double>();
        StringFields = cls.StringFieldCount > 0 ? new string[cls.StringFieldCount] : Array.Empty<string>();
        RefFields = cls.RefFieldCount > 0 ? new object?[cls.RefFieldCount] : Array.Empty<object?>();
    }

    public ZScriptObject CloneStruct()
    {
        var copy = new ZScriptObject(Class, 0, NativeHost);
        if (IntFields.Length > 0) Array.Copy(IntFields, copy.IntFields, IntFields.Length);
        if (FloatFields.Length > 0) Array.Copy(FloatFields, copy.FloatFields, FloatFields.Length);
        if (StringFields.Length > 0) Array.Copy(StringFields, copy.StringFields, StringFields.Length);
        for (int i = 0; i < RefFields.Length; i++)
        {
            copy.RefFields[i] = RefFields[i] switch
            {
                ZScriptVec2 v2 => v2.Clone(),
                ZScriptVec3 v3 => v3.Clone(),
                ZScriptVec4 v4 => v4.Clone(),
                ZScriptQuat q => q.Clone(),
                ZScriptObject nested when nested.Class.IsStruct => nested.CloneStruct(),
                ZScriptArray arr => CloneArrayShallow(arr),
                var other => other
            };
        }
        return copy;
    }

    private static ZScriptArray CloneArrayShallow(ZScriptArray src)
    {
        var dst = new ZScriptArray(src.ElementType);
        dst.CopyFrom(src);
        return dst;
    }

    public ZScriptValue GetScriptField(ZScriptFieldInfo field)
    {
        if (field.SlotIndex < 0)
            return ZScriptValue.Null;

        if (field.FixedArrayLength > 0)
            return ZScriptValue.FromRef(RefFields[field.SlotIndex]);

        return field.Type.RegKind switch
        {
            ZScriptRegKind.Int => ZScriptValue.FromInt(IntFields[field.SlotIndex]),
            ZScriptRegKind.Float => ZScriptValue.FromFloat(FloatFields[field.SlotIndex]),
            ZScriptRegKind.String => ZScriptValue.FromString(StringFields[field.SlotIndex]),
            _ => ZScriptValue.FromRef(RefFields[field.SlotIndex])
        };
    }

    public void SetScriptField(ZScriptFieldInfo field, ZScriptValue value)
    {
        if (field.SlotIndex < 0)
            return;

        if (field.FixedArrayLength > 0)
        {
            if (value.RefVal is ZScriptArray fixedArr)
                fixedArr.AssignOwner(this);
            RefFields[field.SlotIndex] = value.RefVal;
            return;
        }

        switch (field.Type.RegKind)
        {
            case ZScriptRegKind.Int:
                IntFields[field.SlotIndex] = value.AsLong();
                break;
            case ZScriptRegKind.Float:
                FloatFields[field.SlotIndex] = value.AsDouble();
                break;
            case ZScriptRegKind.String:
                StringFields[field.SlotIndex] = value.AsString();
                break;
            default:
                if (value.RefVal is ZScriptArray refArr)
                    refArr.AssignOwner(this);
                RefFields[field.SlotIndex] = ZScriptValuePools.EnsureMutableVec(value.RefVal);
                break;
        }
    }

    public override string ToString() => $"{Class.Name}#{ObjectId}";
}

/// <summary>
/// Backing host for an Inventory ZScriptObject attached to an Entity's ScriptInventory list.
/// Separating this from the owner Entity ensures calling Destroy() on an attached Inventory item
/// only removes/destroys the item and never destroys its owning player or monster.
/// </summary>
public sealed class ZScriptAttachedInventory(Helion.World.Entities.Entity owner, int amount, int maxAmount, bool keepDepleted = false)
{
    public Helion.World.Entities.Entity Owner { get; set; } = owner;
    public int Amount { get; set; } = amount;
    public int MaxAmount { get; set; } = Math.Max(1, maxAmount);
    public bool KeepDepleted { get; set; } = keepDepleted;
    public bool PickupGood { get; set; }
    internal int BucketIndex { get; set; } = -1;
    internal bool IsQuiescent { get; set; }
}

public sealed class ZScriptThinker(ZScriptClass cls, int objectId, object? nativeHost = null) : ZScriptObject(cls, objectId, nativeHost)
{
    public const int StatTravelling = 0;
    public const int StatStatic = 1;
    public const int StatFirstThinking = 32;
    public const int StatScroller = 32;
    public const int StatInfo = 32;
    public const int StatPlayer = 33;
    public const int StatBossTarget = 34;
    public const int StatLightning = 35;
    public const int StatLight = 36;
    public const int StatFlash = 37;
    public const int StatLightTransfer = 38;
    public const int StatEarthquake = 39;
    public const int StatMapMarker = 40;
    public const int StatDLight = 41;
    public const int StatUser = 70;
    public const int StatUserMax = 90;
    public const int StatDefault = 100;
    public const int StatSectorEffect = 101;
    public const int StatActorMover = 102;
    public const int StatScripts = 103;
    public const int StatBot = 104;
    public const int StatInventory = 126;
    public const int MaxStatNum = 128;

    public int StatNum { get; set; } = StatDefault;
    public bool PostBeginPlayCalled { get; set; }
}

public sealed class ZScriptThinkerManager
{
    private readonly List<ZScriptThinker> m_thinkers = [];
    private readonly List<ZScriptThinker> m_pendingAdd = [];
    private bool m_iterating;
    private bool m_statOrderDirty;
    private int m_nextObjectId = 1;

    public IReadOnlyList<ZScriptThinker> Thinkers => m_thinkers;

    public int AllocateObjectId() => m_nextObjectId++;
    public void SetNextObjectId(int nextId) { if (nextId > m_nextObjectId) m_nextObjectId = nextId; }
    public void MarkStatOrderDirty() => m_statOrderDirty = true;

    public void Register(ZScriptThinker thinker)
    {
        if (m_iterating)
            m_pendingAdd.Add(thinker);
        else
            m_thinkers.Add(thinker);
        m_statOrderDirty = true;
    }

    public static void Destroy(ZScriptThinker thinker, ZScriptVm? vm = null)
    {
        if (thinker.IsDestroyed)
            return;

        thinker.IsDestroyed = true;
        if (vm != null && thinker.Class.HasCustomOnDestroy)
        {
            var onDestroy = thinker.Class.FindMethod("OnDestroy");
            if (onDestroy != null)
                vm.InvokeMethod(onDestroy, thinker, ReadOnlySpan<ZScriptValue>.Empty);
        }
    }

    public void TickAll(ZScriptVm vm)
    {
        if (m_statOrderDirty && m_thinkers.Count > 1)
        {
            // Insertion sort preserves registration order among thinkers sharing the same StatNum.
            for (int i = 1; i < m_thinkers.Count; i++)
            {
                var key = m_thinkers[i];
                int keyStat = key.StatNum;
                int j = i - 1;
                while (j >= 0 && m_thinkers[j].StatNum > keyStat)
                {
                    m_thinkers[j + 1] = m_thinkers[j];
                    j--;
                }
                m_thinkers[j + 1] = key;
            }
            m_statOrderDirty = false;
        }

        m_iterating = true;
        try
        {
            for (int i = 0; i < m_thinkers.Count; i++)
            {
                var thinker = m_thinkers[i];
                if (thinker.IsDestroyed || (thinker.NativeHost != null && thinker.NativeHost is not ZScriptVisualThinkerHost))
                    continue; // Entity-backed thinkers tick via EntityManager

                if (!thinker.PostBeginPlayCalled)
                {
                    thinker.PostBeginPlayCalled = true;
                    if (thinker.Class.HasCustomPostBeginPlay)
                    {
                        var pbp = thinker.Class.FindMethod("PostBeginPlay");
                        if (pbp != null)
                            vm.InvokeMethod(pbp, thinker, ReadOnlySpan<ZScriptValue>.Empty);
                    }
                }

                if (!thinker.IsDestroyed && thinker.Class.HasCustomTick)
                {
                    var tick = thinker.Class.FindMethod("Tick");
                    if (tick != null)
                        vm.InvokeMethod(tick, thinker, ReadOnlySpan<ZScriptValue>.Empty);
                }
            }
        }
        finally
        {
            m_iterating = false;
        }

        if (m_pendingAdd.Count > 0)
        {
            m_thinkers.AddRange(m_pendingAdd);
            m_pendingAdd.Clear();
            m_statOrderDirty = true;
        }

        // Sweep destroyed thinkers
        for (int i = m_thinkers.Count - 1; i >= 0; i--)
        {
            if (m_thinkers[i].IsDestroyed)
                m_thinkers.RemoveAt(i);
        }
    }

    public void Clear()
    {
        m_thinkers.Clear();
        m_pendingAdd.Clear();
        m_statOrderDirty = false;
    }
}

public sealed class ZScriptCompiledProgram
{
    public ZScriptNameTable Names { get; } = new();
    public Dictionary<string, ZScriptClass> Classes { get; } = new(StringComparer.OrdinalIgnoreCase);
    public Dictionary<string, ZScriptClass> DecorateClassProxies { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ZScriptClass> OrderedClasses { get; } = [];
    public Dictionary<string, ZScriptValue> GlobalConstants { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<ZScriptDiagnostic> Diagnostics { get; } = [];

    public bool HasErrors => Diagnostics.Exists(d => d.Severity == ZScriptDiagnosticSeverity.Error);

    public ZScriptClass? FindClass(string name) =>
        Classes.TryGetValue(name, out var cls) ? cls
        : (DecorateClassProxies.TryGetValue(name, out cls) ? cls : null);

    public static ZScriptClass? ResolveReplacement(ZScriptClass? cls)
    {
        var cur = cls;
        int guard = 0;
        while (cur?.ReplacedBy != null && guard++ < 64)
            cur = cur.ReplacedBy;
        return cur;
    }
}
