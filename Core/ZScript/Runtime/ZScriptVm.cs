using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Entities.Definition.States;
using Helion.World.Entities.Inventories;

namespace Helion.ZScript.Runtime;

/// <summary>
/// High-performance managed register VM executing ZScript bytecode (modeled after UZDoom vmexec.cpp).
/// Uses pre-allocated contiguous typed register pools (RegD, RegF, RegS, RegA) for zero-allocation call frames.
/// </summary>
public sealed partial class ZScriptVm
{
    private const int DefaultRegisterPoolSize = 4096;
    private const int MaxCallDepth = 256;
    private const int MaxReturnSlots = 16;

    public const int DefaultInstructionLimit = 2_000_000;

    private const int PooledStructsPerDepth = 8;
    private readonly ZScriptObject?[] m_localStructPool = new ZScriptObject?[MaxCallDepth * PooledStructsPerDepth];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ZScriptObject RentPooledStruct(ZScriptPooledStructSpec spec, int slotOffset = 0)
    {
        int depth = m_callDepth;
        int slot = spec.SlotIndex + slotOffset;
        if ((uint)depth >= (uint)MaxCallDepth || (uint)slot >= (uint)PooledStructsPerDepth)
            return spec.Class.CreateInstance(0);
        int idx = (depth * PooledStructsPerDepth) + slot;
        var obj = m_localStructPool[idx];
        if (obj == null || !ReferenceEquals(obj.Class, spec.Class))
        {
            obj = spec.Class.CreateInstance(0);
            obj.IsPooledLocalStruct = true;
            m_localStructPool[idx] = obj;
            return obj;
        }
        spec.Class.ResetStructForReuse(obj);
        return obj;
    }

    public ZScriptCompiledProgram Program { get; }
    public ZScriptThinkerManager Thinkers { get; }
    public object? WorldContext { get; set; }
    public object? UiContext { get; set; }
    public Action<string>? PrintHandler { get; set; }
    public Func<ZScriptObject, string, ZScriptValue?>? DefaultNativeFieldResolver { get; set; }
    public IReadOnlyDictionary<ZScriptFieldInfo, ZScriptValue> StaticFields => m_staticFields;
    public int InstructionLimit { get; set; } = DefaultInstructionLimit;
    public ZScriptObject? CurrentInvoker { get; set; }
    public object? PendingStateJump { get; set; }
    public int CurrentStateFrameIndex { get; set; } = -1;
    internal ZScriptObject? TransientTrackedObject;
    internal bool TransientObjectEscaped;
    internal ZScriptObject? TrackedIterationToken;
    internal bool TrackedIterationMutated;

    // Pre-allocated typed register pools sliced by call frame
    private readonly long[] m_regD = new long[DefaultRegisterPoolSize];
    private readonly double[] m_regF = new double[DefaultRegisterPoolSize];
    private readonly string[] m_regS = new string[DefaultRegisterPoolSize];
    private readonly object?[] m_regA = new object?[DefaultRegisterPoolSize];
    private int m_topD, m_topF, m_topS, m_topA;
    private int m_highWaterA;

    // Staging buffers for arguments & multi-return values
    private const int MaxParamStackSize = 65536;
    private ZScriptValue[] m_paramStack = new ZScriptValue[1024];
    private int m_paramTop;

    private readonly ZScriptValue[] m_returnValues = new ZScriptValue[MaxReturnSlots];
    private readonly ZScriptValue[] m_invokeResults = new ZScriptValue[MaxReturnSlots];
    private readonly ZScriptValue[] m_nestedInvokeResults = new ZScriptValue[(MaxCallDepth + 4) * MaxReturnSlots];
    private readonly ZScriptValue[] m_savedReturnsStack = new ZScriptValue[(MaxCallDepth + 4) * MaxReturnSlots];
    private int m_returnCount;

    public int CallDepth => m_callDepth;

    // Pure-tick quiescence probe state (zero allocations; opt-in allowlisted reads only).
    internal bool TraceTickPurity;
    internal bool TraceAllowEventWrite;
    internal bool TraceAllowVisualOrientation;
    internal bool TraceWroteVisualOrientation;
    internal bool TraceImpure;
    internal bool TraceReadCurState;
    internal bool TraceReadPosition;
    internal bool TraceReadInventory;
    public bool TraceCaptureReason;
    public string? TraceImpureReason;
    public int TraceSuperTickCalls;
    internal Helion.World.Entities.Entity? TraceSelfEntity;
    internal Helion.World.Entities.Entity? TraceWatchedChild;
    internal ZScriptObject? TraceReadEventHandler;
    internal ZScriptObject? TraceSelfObject;
    internal ZScriptObject? TraceLevelObject;
    internal Action<ZScriptObject>? OnWakeTickQuiescent;
    internal Action? OnWakeAllTickQuiescent;
    internal Action? OnInvalidateCheckReplacementCache;
    internal readonly List<ZScriptCVar> TraceReadCVars = [];
    internal bool TraceMissedCVarLookup;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void RecordTraceCVarRead(ZScriptCVar? cvar)
    {
        if (!TraceTickPurity || TraceImpure)
            return;
        if (cvar == null)
        {
            TraceMissedCVarLookup = true;
            return;
        }
        for (int i = 0; i < TraceReadCVars.Count; i++)
        {
            if (ReferenceEquals(TraceReadCVars[i], cvar))
                return;
        }
        TraceReadCVars.Add(cvar);
    }

    internal void CommitTraceCVarReaders(bool isCheckReplacement, bool isIdleLook, ref bool missedLookupFlag)
    {
        if (isCheckReplacement)
        {
            for (int i = 0; i < TraceReadCVars.Count; i++)
                TraceReadCVars[i].HasCheckReplacementReaders = true;
        }
        else if (isIdleLook)
        {
            for (int i = 0; i < TraceReadCVars.Count; i++)
                TraceReadCVars[i].HasIdleLookReaders = true;
        }
        else
        {
            for (int i = 0; i < TraceReadCVars.Count; i++)
                TraceReadCVars[i].HasQuiescentReaders = true;
        }
        if (TraceMissedCVarLookup)
            missedLookupFlag = true;
    }

    internal void ClearTraceCVarReads()
    {
        if (TraceReadCVars.Count > 0)
            TraceReadCVars.Clear();
        TraceMissedCVarLookup = false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal void MarkTraceImpure(string reason)
    {
        TraceImpure = true;
        if (TraceCaptureReason && TraceImpureReason == null)
            TraceImpureReason = reason;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsTraceOwnedObject(ZScriptObject? obj) =>
        obj != null &&
        (ReferenceEquals(obj, TraceSelfObject) ||
         (TraceSelfEntity != null && ReferenceEquals(obj.NativeHost, TraceSelfEntity)));

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsTraceAllowedTarget(ZScriptObject? obj)
    {
        if (obj == null || obj.IsDefaultObject || IsTraceOwnedObject(obj) || ReferenceEquals(obj, TraceLevelObject))
            return true;
        if (obj.NativeHost is ZScriptCVar)
            return true;
        if (obj.NativeHost is Helion.World.Geometry.Sectors.Sector or Helion.World.Geometry.Sectors.SectorPlane)
        {
            TraceReadPosition = true;
            return true;
        }
        if (TraceAllowVisualOrientation && obj.NativeHost is Helion.World.Entities.Players.Player)
            return true;
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool TryTrackTraceFieldRead(ZScriptObject fldObj)
    {
        if (IsTraceOwnedObject(fldObj))
            return true;
        if (fldObj.Class.IsDescendantOf("StaticEventHandler"))
        {
            if (TraceAllowEventWrite)
            {
                fldObj.HasCheckReplacementReaders = true;
                return true;
            }
            if (TraceReadEventHandler == null || ReferenceEquals(TraceReadEventHandler, fldObj))
            {
                TraceReadEventHandler = fldObj;
                return true;
            }
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool IsTracePureArrayRead(ZScriptArray arr)
    {
        if (arr.IsConst)
            return true;
        if (TraceAllowVisualOrientation &&
            WorldContext is ZScriptWorldRuntime visRt &&
            ReferenceEquals(arr, visRt.PlayersArray))
            return true;
        if (!TraceAllowEventWrite || arr.IsShared)
            return false;
        if (arr.OwnerObject is { } owner && owner.Class.IsDescendantOf("StaticEventHandler"))
        {
            owner.HasCheckReplacementReaders = true;
            return true;
        }
        return false;
    }

    // Per-VM static script field values & default prototype objects
    private readonly Dictionary<ZScriptFieldInfo, ZScriptValue> m_staticFields = [];
    private readonly Dictionary<ZScriptClass, ZScriptObject> m_defaultObjects = [];

    private readonly string[] m_activeFrameNames = new string[MaxCallDepth + 4];
    private readonly Dictionary<string, Dictionary<int, bool>> m_namedEntityTypeCache = new(StringComparer.Ordinal);
    private readonly (string? Src, int Len, string? Result)[] m_strLeftCache = new (string?, int, string?)[64];
    private readonly (string? Name, ZScriptClass? TargetBase, ZScriptClass? Result)[] m_castStrToClassCache = new (string?, ZScriptClass?, ZScriptClass?)[64];

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal ZScriptClass? CastStringToClassFast(string? clsName, ZScriptClass? targetCls)
    {
        if (string.IsNullOrEmpty(clsName))
            return null;
        int hash = RuntimeHelpers.GetHashCode(clsName) ^ (targetCls != null ? RuntimeHelpers.GetHashCode(targetCls) * 31 : 0);
        int slot = hash & 63;
        ref var entry = ref m_castStrToClassCache[slot];
        if (ReferenceEquals(entry.Name, clsName) && ReferenceEquals(entry.TargetBase, targetCls))
            return entry.Result;
        var found = Program.FindClass(clsName);
        ZScriptClass? result;
        if (found != null)
            result = targetCls == null || found.IsDescendantOf(targetCls) ? found : null;
        else if (WorldContext is ZScriptWorldRuntime rt)
            result = rt.ResolveDynamicActorClass(clsName, targetCls);
        else
            result = null;
        entry = (clsName, targetCls, result);
        return result;
    }
    private int m_callDepth;
    private int m_instructionCounter;

    // Built-in container method IDs (matching ZScriptBytecodeEmitter)
    public const byte ArrSize = 0, ArrPush = 1, ArrPop = 2, ArrClear = 3, ArrReserve = 4, ArrResize = 5,
        ArrInsert = 6, ArrDelete = 7, ArrFind = 8, ArrCopy = 9, ArrPushV = 10, ArrAppend = 11,
        ArrMove = 12, ArrGrow = 13, ArrShrinkToFit = 14, ArrMax = 15;
    public const byte MapInsert = 0, MapGet = 1, MapGetIfExists = 2, MapCheckKey = 3, MapRemove = 4,
        MapClear = 5, MapCountUsed = 6, MapCopy = 7, MapMove = 8;
    public const byte StrLength = 0, StrMid = 1, StrLeft = 2, StrRight = 3, StrIndexOf = 4,
        StrToUpper = 5, StrToLower = 6, StrReplace = 7, StrByteAt = 8, StrToInt = 9, StrToDouble = 10,
        StrFormat = 11, StrLastIndexOf = 12, StrCharAt = 13, StrCharCodeAt = 14, StrCodePointCount = 15,
        StrGetNextCodePoint = 16, StrAppendFormat = 17, StrAppendCharacter = 18, StrTruncate = 19,
        StrRemove = 20, StrStripLeft = 21, StrStripRight = 22, StrStripLeftRight = 23,
        StrSplit = 24, StrFilter = 25, StrCompareNoCase = 26, StrDeleteLastCharacter = 27;

    private readonly int m_meleeNameId;
    private readonly int m_missileNameId;
    private readonly int m_nullNameId;
    private readonly int m_noneNameId;
    private readonly int m_chaseDefaultNameId;

    public ZScriptVm(ZScriptCompiledProgram program, ZScriptThinkerManager? thinkers = null)
    {
        Program = program;
        Thinkers = thinkers ?? new ZScriptThinkerManager();
        m_meleeNameId = program.Names.Intern("Melee");
        m_missileNameId = program.Names.Intern("Missile");
        m_nullNameId = program.Names.Intern("Null");
        m_noneNameId = program.Names.Intern("None");
        m_chaseDefaultNameId = program.Names.Intern("_a_chase_default");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal int? ResolveChaseStateArgFast(Entity entity, in ZScriptValue arg, int? defaultState)
    {
        if (arg.Kind == ZScriptRegKind.Int)
        {
            int id = (int)arg.IntVal;
            if (id == ZScriptNameTable.NoneId || id == m_noneNameId || id == m_nullNameId)
                return null;
            if (id == m_meleeNameId)
                return entity.Definition.MeleeState;
            if (id == m_missileNameId)
                return entity.Definition.MissileState;
            if (id == m_chaseDefaultNameId)
                return defaultState;
            if (id >= ZScriptNameTable.NameIdBase)
            {
                int idx = entity.Definition.ResolveStateFrameIndexByNameId(Program.Names, id, isResolveState: false);
                return idx >= 0 ? idx : null;
            }
            if (id == 0)
                return null;
        }
        else if (arg.Kind == ZScriptRegKind.Ref && arg.RefVal == null)
        {
            return null;
        }
        else if (arg.Kind == ZScriptRegKind.String)
        {
            string? s = arg.StringVal;
            if (string.IsNullOrEmpty(s))
                return null;
            if (s.Equals("Melee", StringComparison.OrdinalIgnoreCase))
                return entity.Definition.MeleeState;
            if (s.Equals("Missile", StringComparison.OrdinalIgnoreCase))
                return entity.Definition.MissileState;
            if (s.Equals("_a_chase_default", StringComparison.OrdinalIgnoreCase))
                return defaultState;
            return EntityActionFunctions.ResolveChaseStateArg(entity, s, defaultState);
        }

        string? resolved = Bindings.ZScriptNativeRegistry.ResolveStateLabelArg(this, arg);
        return EntityActionFunctions.ResolveChaseStateArg(entity, resolved ?? string.Empty, defaultState);
    }

    public ZScriptValue GetStaticField(ZScriptFieldInfo field)
    {
        if (m_staticFields.TryGetValue(field, out var existing))
            return existing;
        ZScriptValue initial;
        if (field.FixedArrayDimensions is { Length: > 1 })
            initial = ZScriptValue.FromRef(ZScriptArray.CreateFixed(field.Type, field.FixedArrayDimensions));
        else if (field.FixedArrayLength > 0)
        {
            var arr = new ZScriptArray(field.Type);
            arr.Resize(field.FixedArrayLength);
            initial = ZScriptValue.FromRef(arr);
        }
        else if (field.InitialStaticValue.HasValue)
            initial = field.InitialStaticValue.Value;
        else if (field.Type.Kind == ZScriptTypeKind.Array)
            initial = ZScriptValue.FromRef(new ZScriptArray(field.Type.ElementType ?? ZScriptType.Int));
        else if (field.Type.Kind == ZScriptTypeKind.Map)
            initial = ZScriptValue.FromRef(new ZScriptMap(field.Type.KeyType ?? ZScriptType.String, field.Type.ElementType ?? ZScriptType.Int));
        else
            initial = ZScriptArray.DefaultValueFor(field.Type);
        m_staticFields[field] = initial;
        return initial;
    }

    public void SetStaticField(ZScriptFieldInfo field, ZScriptValue val)
    {
        m_staticFields[field] = ZScriptValuePools.EnsureMutableVecValue(in val);
    }

    public ZScriptObject GetDefaultObject(ZScriptClass cls)
    {
        if (m_defaultObjects.TryGetValue(cls, out var existing))
            return existing;
        var def = cls.CreateInstance(0);
        def.IsDefaultObject = true;
        m_defaultObjects[cls] = def;
        return def;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void PushParamValue(in ZScriptValue val, VmFunction fn, int pc, int frameIdx)
    {
        if (m_paramTop >= m_paramStack.Length)
        {
            if (m_paramStack.Length >= MaxParamStackSize)
                throw AbortAt(fn, pc, frameIdx, "ZScript parameter stack overflow");
            Array.Resize(ref m_paramStack, Math.Min(MaxParamStackSize, m_paramStack.Length * 2));
        }
        m_paramStack[m_paramTop++] = val;
    }

    public void InvokeVoidNoArgs(ZScriptMethodInfo method, ZScriptObject? self)
    {
        if (method.IsNoOp)
            return;

        if (m_callDepth == 0 && method.Bytecode is { } fn)
        {
            m_instructionCounter = 0;
            m_paramTop = 0;
#if !AOT
            var jit = System.Threading.Volatile.Read(ref fn.JitCode);
            if (jit != null && (!TraceTickPurity || TraceImpure))
            {
                try
                {
                    jit(this, self, ReadOnlySpan<ZScriptValue>.Empty, m_invokeResults, null);
                }
                finally
                {
                    m_callDepth = 0;
                    m_paramTop = 0;
                    m_topD = m_topF = m_topS = m_topA = 0;
                    if (m_highWaterA > 0)
                    {
                        Array.Clear(m_regA, 0, m_highWaterA);
                        m_highWaterA = 0;
                    }
                    CurrentInvoker = null;
                    TrackedIterationToken = null;
                    TrackedIterationMutated = false;
                }
                return;
            }
#endif
            m_topD = m_topF = m_topS = m_topA = 0;
            try
            {
                ExecuteBytecode(fn, self, ReadOnlySpan<ZScriptValue>.Empty, m_invokeResults, 0, 0, 0, 0, invoker: null);
            }
            finally
            {
                m_callDepth = 0;
                m_paramTop = 0;
                m_topD = m_topF = m_topS = m_topA = 0;
                if (m_highWaterA > 0)
                {
                    Array.Clear(m_regA, 0, m_highWaterA);
                    m_highWaterA = 0;
                }
                CurrentInvoker = null;
                TrackedIterationToken = null;
                TrackedIterationMutated = false;
            }
            return;
        }

        InvokeMethod(method, self, ReadOnlySpan<ZScriptValue>.Empty);
    }

    public ZScriptValue InvokeMethod(ZScriptMethodInfo method, ZScriptObject? self, ReadOnlySpan<ZScriptValue> args, ZScriptObject? invoker = null)
    {
        if (method.IsNoOp)
            return ZScriptValue.Null;
        Span<ZScriptValue> results = m_callDepth == 0
            ? m_invokeResults.AsSpan()
            : m_nestedInvokeResults.AsSpan(Math.Min(m_callDepth, MaxCallDepth + 3) * MaxReturnSlots, MaxReturnSlots);
        int count = InvokeMethodMulti(method, self, args, results, invoker);
        return count > 0 ? results[0] : ZScriptValue.Null;
    }

    public int InvokeMethodMulti(ZScriptMethodInfo method, ZScriptObject? self, ReadOnlySpan<ZScriptValue> args, Span<ZScriptValue> results, ZScriptObject? invoker = null)
    {
        if (method.IsNoOp)
            return 0;

        if (!TraceTickPurity && self != null && self.IsTickQuiescent)
            OnWakeTickQuiescent?.Invoke(self);

        bool isRoot = m_callDepth == 0;
        if (isRoot)
        {
            m_instructionCounter = 0;
            m_topD = m_topF = m_topS = m_topA = 0;
            m_paramTop = 0;
        }

        if (m_callDepth >= MaxCallDepth)
            throw CreateAbort($"ZScript stack overflow calling {method.Owner.Name}.{method.Name}");

        if (method.NativeImpl != null)
        {
            var prevInvoker = CurrentInvoker;
            int prevDepth = m_callDepth;
            if (invoker != null)
                CurrentInvoker = invoker;
            m_activeFrameNames[m_callDepth] = method.NativeFrameName;
            m_callDepth++;
            try
            {
                method.NativeImpl(this, self, args, results, out int count);
                return count;
            }
            finally
            {
                m_callDepth = prevDepth;
                CurrentInvoker = prevInvoker;
                if (isRoot)
                {
                    m_paramTop = 0;
                    m_topD = m_topF = m_topS = m_topA = 0;
                }
            }
        }

        if (method.Bytecode != null)
            return InvokeBytecodeReentrantSafe(method.Bytecode, self, args, results, invoker, isRoot);

        return 0;
    }

    public ZScriptValue InvokeFunction(VmFunction fn, ZScriptObject? self, ReadOnlySpan<ZScriptValue> args, ZScriptObject? invoker = null)
    {
        bool isRoot = m_callDepth == 0;
        if (isRoot)
        {
            m_instructionCounter = 0;
            m_topD = m_topF = m_topS = m_topA = 0;
            m_paramTop = 0;
        }

        Span<ZScriptValue> results = isRoot
            ? m_invokeResults.AsSpan()
            : m_nestedInvokeResults.AsSpan(Math.Min(m_callDepth, MaxCallDepth + 3) * MaxReturnSlots, MaxReturnSlots);
#if !AOT
        if (!isRoot && !TraceTickPurity && m_callDepth < MaxCallDepth)
        {
            var jit = System.Threading.Volatile.Read(ref fn.JitCode);
            if (jit != null)
            {
                int savedDepth = m_callDepth;
                int savedInstrCount = m_instructionCounter;
                var savedInvoker = CurrentInvoker;
                int savedParamTop = m_paramTop;
                int savedReturnCount = m_returnCount;
                int savedRetOffset = Math.Min(savedDepth, MaxCallDepth + 3) * MaxReturnSlots;
                if (savedReturnCount > 0)
                    Array.Copy(m_returnValues, 0, m_savedReturnsStack, savedRetOffset, savedReturnCount);
                // Give each independent native-to-ZScript callback (e.g. A_Explode -> victim Death state,
                // A_SpawnItemEx -> BeginPlay/QueueGore) its own watchdog budget while charging a bounded
                // cost to the outer caller so runaway outer loops still abort cleanly.
                m_instructionCounter = 0;
                try
                {
                    int jitCount = jit(this, self, args, results, invoker);
                    return jitCount > 0 ? results[0] : ZScriptValue.Null;
                }
                finally
                {
                    int childCost = m_instructionCounter;
                    m_instructionCounter = savedInstrCount + Math.Min(Math.Max(childCost, 1), 64);
                    m_callDepth = savedDepth;
                    CurrentInvoker = savedInvoker;
                    m_paramTop = savedParamTop;
                    m_returnCount = savedReturnCount;
                    if (savedReturnCount > 0)
                        Array.Copy(m_savedReturnsStack, savedRetOffset, m_returnValues, 0, savedReturnCount);
                }
            }
        }
#endif
        int count = InvokeBytecodeReentrantSafe(fn, self, args, results, invoker, isRoot);
        return count > 0 ? results[0] : ZScriptValue.Null;
    }

    private int InvokeBytecodeReentrantSafe(
        VmFunction fn,
        ZScriptObject? self,
        ReadOnlySpan<ZScriptValue> args,
        Span<ZScriptValue> results,
        ZScriptObject? invoker,
        bool isRoot)
    {
        if (isRoot)
        {
            try
            {
                return ExecuteBytecode(fn, self, args, results, 0, 0, 0, 0, invoker);
            }
            finally
            {
                m_callDepth = 0;
                m_paramTop = 0;
                m_topD = m_topF = m_topS = m_topA = 0;
                if (m_highWaterA > 0)
                {
                    Array.Clear(m_regA, 0, m_highWaterA);
                    m_highWaterA = 0;
                }
                CurrentInvoker = null;
                TrackedIterationToken = null;
                TrackedIterationMutated = false;
            }
        }

        // Re-entrant entry from native code (e.g. Spawn -> BeginPlay/WorldThingSpawned, GiveInventory -> AttachToOwner,
        // A_Explode -> victim Death state): allocate frame above the caller's live registers, preserve outer
        // param/return staging buffers, and give each independent callback its own watchdog instruction budget.
        int savedDepth = m_callDepth;
        int savedInstrCount = m_instructionCounter;
        var savedInvoker = CurrentInvoker;
        int savedTopD = m_topD, savedTopF = m_topF, savedTopS = m_topS, savedTopA = m_topA;
        int savedParamTop = m_paramTop;
        int savedReturnCount = m_returnCount;
        int savedRetOffset = Math.Min(savedDepth, MaxCallDepth + 3) * MaxReturnSlots;
        if (savedReturnCount > 0)
            Array.Copy(m_returnValues, 0, m_savedReturnsStack, savedRetOffset, savedReturnCount);

        m_instructionCounter = 0;
        try
        {
            return ExecuteBytecode(fn, self, args, results, m_topD, m_topF, m_topS, m_topA, invoker);
        }
        finally
        {
            int childCost = m_instructionCounter;
            m_instructionCounter = savedInstrCount + Math.Min(Math.Max(childCost, 1), 64);
            m_callDepth = savedDepth;
            CurrentInvoker = savedInvoker;
            m_topD = savedTopD;
            m_topF = savedTopF;
            m_topS = savedTopS;
            m_topA = savedTopA;
            m_paramTop = savedParamTop;
            m_returnCount = savedReturnCount;
            if (savedReturnCount > 0)
                Array.Copy(m_savedReturnsStack, savedRetOffset, m_returnValues, 0, savedReturnCount);
        }
    }

    private int ExecuteBytecode(
        VmFunction fn,
        ZScriptObject? self,
        ReadOnlySpan<ZScriptValue> args,
        Span<ZScriptValue> outResults,
        int baseD, int baseF, int baseS, int baseA,
        ZScriptObject? invoker = null)
    {
        if (m_callDepth >= MaxCallDepth)
            throw CreateAbort($"ZScript stack overflow in {fn.FullName}");

#if !AOT
        if ((!TraceTickPurity || TraceImpure) && TransientTrackedObject == null)
        {
            var jit = Volatile.Read(ref fn.JitCode);
            if (jit != null)
                return jit(this, self, args, outResults, invoker);
            if (Volatile.Read(ref fn.JitQueued) == 0 && ++fn.CallCount >= 8)
                EnqueueJitCompilation(fn);
        }
#endif

        int numD = fn.NumRegD;
        int numF = fn.NumRegF;
        int numS = fn.NumRegS;
        int numA = fn.NumRegA;
        int nextBaseD = baseD + numD;
        int nextBaseF = baseF + numF;
        int nextBaseS = baseS + numS;
        int nextBaseA = baseA + numA;

        if (nextBaseD > m_regD.Length ||
            nextBaseF > m_regF.Length ||
            nextBaseS > m_regS.Length ||
            nextBaseA > m_regA.Length)
        {
            throw CreateAbort($"ZScript register stack exhausted in {fn.FullName}");
        }

        // Clear only pinned local/param registers (temp registers are always written before read).
        int clearD = fn.NumLocalD;
        if (clearD > 0)
        {
            if (clearD <= 8)
                for (int i = baseD; i < baseD + clearD; i++) m_regD[i] = 0;
            else
                Array.Clear(m_regD, baseD, clearD);
        }
        int clearF = fn.NumLocalF;
        if (clearF > 0)
        {
            if (clearF <= 8)
                for (int i = baseF; i < baseF + clearF; i++) m_regF[i] = 0.0;
            else
                Array.Clear(m_regF, baseF, clearF);
        }
        int clearS = fn.NumLocalS;
        if (clearS > 0)
        {
            if (clearS <= 8)
                for (int i = baseS; i < baseS + clearS; i++) m_regS[i] = string.Empty;
            else
                Array.Fill(m_regS, string.Empty, baseS, clearS);
        }
        int clearA = fn.NumLocalA;
        if (clearA > 0 && !(clearA == 1 && fn.HasSelf && fn.SelfRegA == 0))
        {
            if (clearA <= 8)
                for (int i = baseA; i < baseA + clearA; i++) m_regA[i] = null;
            else
                Array.Clear(m_regA, baseA, clearA);
        }
        if (nextBaseA > m_highWaterA)
            m_highWaterA = nextBaseA;

        var prevInvoker = CurrentInvoker;
        var activeInvoker = invoker ?? CurrentInvoker ?? self;
        CurrentInvoker = activeInvoker;
        ref long rD = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(m_regD), baseD);
        ref double rF = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(m_regF), baseF);
        ref string rS = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(m_regS), baseS);
        ref object? rA = ref Unsafe.Add(ref MemoryMarshal.GetArrayDataReference(m_regA), baseA);
        if (fn.HasSelf)
            Unsafe.Add(ref rA, fn.SelfRegA) = self;
        if (fn.HasInvoker)
            Unsafe.Add(ref rA, fn.InvokerRegA) = activeInvoker;

        // Bind incoming arguments to parameter registers
        int argLen = args.Length;
        if (argLen > 0)
        {
            var bindings = fn.ParamBindings;
            int bindCount = Math.Min(argLen, bindings.Length);
            for (int i = 0; i < bindCount; i++)
            {
                var (kind, regIdx) = bindings[i];
                ref readonly var arg = ref args[i];
                switch (kind)
                {
                    case ZScriptRegKind.Int: Unsafe.Add(ref rD, regIdx) = arg.AsLong(); break;
                    case ZScriptRegKind.Float: Unsafe.Add(ref rF, regIdx) = arg.AsDouble(); break;
                    case ZScriptRegKind.String: Unsafe.Add(ref rS, regIdx) = arg.AsString(); break;
                    case ZScriptRegKind.Ref: Unsafe.Add(ref rA, regIdx) = arg.RefVal; break;
                }
            }
        }

        int prevTopD = m_topD, prevTopF = m_topF, prevTopS = m_topS, prevTopA = m_topA;
        m_topD = nextBaseD;
        m_topF = nextBaseF;
        m_topS = nextBaseS;
        m_topA = nextBaseA;

        var code = fn.Code;
        int codeLen = code.Length;
        ref VmInstruction code0 = ref MemoryMarshal.GetArrayDataReference(code);
        var intConsts = fn.IntConsts;
        var floatConsts = fn.FloatConsts;
        var stringConsts = fn.StringConsts;
        var refConsts = fn.RefConsts;
        int instrCount = m_instructionCounter;
        int instrLimit = InstructionLimit;
        int blockStartPc = 0;

        int pc = 0;
        int frameTraceIdx = m_callDepth;
        m_activeFrameNames[frameTraceIdx] = fn.FullName;
        m_callDepth = frameTraceIdx + 1;

        while ((uint)pc < (uint)codeLen)
        {
            var ins = Unsafe.Add(ref code0, pc++);
            switch (ins.Op)
            {
                case VmOpcode.Nop:
                    break;

                // Loads
                case VmOpcode.LoadIntImm:
                    Unsafe.Add(ref rD, ins.A) = ins.S16;
                    break;
                case VmOpcode.LoadIntConst:
                    Unsafe.Add(ref rD, ins.A) = intConsts[ins.U16];
                    break;
                case VmOpcode.LoadFloatConst:
                    Unsafe.Add(ref rF, ins.A) = floatConsts[ins.U16];
                    break;
                case VmOpcode.LoadStringConst:
                    Unsafe.Add(ref rS, ins.A) = stringConsts[ins.U16];
                    break;
                case VmOpcode.LoadRefConst:
                    Unsafe.Add(ref rA, ins.A) = refConsts[ins.U16];
                    break;
                case VmOpcode.LoadNull:
                    Unsafe.Add(ref rA, ins.A) = null;
                    break;

                // Moves
                case VmOpcode.MoveD: Unsafe.Add(ref rD, ins.A) = Unsafe.Add(ref rD, ins.B); break;
                case VmOpcode.MoveF: Unsafe.Add(ref rF, ins.A) = Unsafe.Add(ref rF, ins.B); break;
                case VmOpcode.MoveS: Unsafe.Add(ref rS, ins.A) = Unsafe.Add(ref rS, ins.B); break;
                case VmOpcode.MoveA: Unsafe.Add(ref rA, ins.A) = Unsafe.Add(ref rA, ins.B); break;

                // Conversions & RTTI
                case VmOpcode.IntToFloat: Unsafe.Add(ref rF, ins.A) = Unsafe.Add(ref rD, ins.B); break;
                case VmOpcode.FloatToInt: Unsafe.Add(ref rD, ins.A) = (long)Unsafe.Add(ref rF, ins.B); break;
                case VmOpcode.IntToBool: Unsafe.Add(ref rD, ins.A) = Unsafe.Add(ref rD, ins.B) != 0 ? 1 : 0; break;
                case VmOpcode.FloatToBool: Unsafe.Add(ref rD, ins.A) = Unsafe.Add(ref rF, ins.B) != 0.0 ? 1 : 0; break;
                case VmOpcode.StringToBool: Unsafe.Add(ref rD, ins.A) = !string.IsNullOrEmpty(Unsafe.Add(ref rS, ins.B)) ? 1 : 0; break;
                case VmOpcode.RefToBool:
                {
                    var r = Unsafe.Add(ref rA, ins.B);
                    Unsafe.Add(ref rD, ins.A) = (r != null && (r is not ZScriptObject zo || !zo.IsDestroyed)) ? 1 : 0;
                    break;
                }
                case VmOpcode.IntToString:
                    Unsafe.Add(ref rS, ins.A) = ZScriptValuePools.FormatInt(Unsafe.Add(ref rD, ins.B));
                    break;
                case VmOpcode.FloatToString:
                    Unsafe.Add(ref rS, ins.A) = Unsafe.Add(ref rF, ins.B).ToString("G", CultureInfo.InvariantCulture);
                    break;
                case VmOpcode.NameToString:
                    Unsafe.Add(ref rS, ins.A) = Program.Names.GetString((int)Unsafe.Add(ref rD, ins.B));
                    break;
                case VmOpcode.StringToName:
                    Unsafe.Add(ref rD, ins.A) = Program.Names.Intern(Unsafe.Add(ref rS, ins.B));
                    break;
                case VmOpcode.StringToColor:
                    Unsafe.Add(ref rD, ins.A) = ZScriptColor.Parse(Unsafe.Add(ref rS, ins.B));
                    break;
                case VmOpcode.StringToChar:
                {
                    var sc = Unsafe.Add(ref rS, ins.B);
                    Unsafe.Add(ref rD, ins.A) = !string.IsNullOrEmpty(sc) ? sc[0] : 0;
                    break;
                }
                case VmOpcode.RefToString:
                    Unsafe.Add(ref rS, ins.A) = Unsafe.Add(ref rA, ins.B)?.ToString() ?? "null";
                    break;
                case VmOpcode.RefToName:
                {
                    var rObj = Unsafe.Add(ref rA, ins.B);
                    Unsafe.Add(ref rD, ins.A) = rObj switch
                    {
                        ZScriptClass rCls => Program.Names.Intern(rCls.Name),
                        null => 0,
                        _ => Program.Names.Intern(rObj.ToString() ?? string.Empty)
                    };
                    break;
                }
                case VmOpcode.VecClone:
                    Unsafe.Add(ref rA, ins.A) = Unsafe.Add(ref rA, ins.B) switch
                    {
                        ZScriptVec2 v2 => ReferenceEquals(v2, ZScriptVec2.SharedZero) ? v2 : v2.Clone(),
                        ZScriptVec3 v3 => ReferenceEquals(v3, ZScriptVec3.SharedZero) ? v3 : v3.Clone(),
                        ZScriptVec4 v4 => ReferenceEquals(v4, ZScriptVec4.SharedZero) ? v4 : v4.Clone(),
                        ZScriptQuat q => q.Clone(),
                        ZScriptObject so when so.Class.IsStruct => so.CloneStruct(),
                        var other => other
                    };
                    break;
                case VmOpcode.DynCastObj:
                {
                    var targetCls = (ZScriptClass?)refConsts[ins.C];
                    Unsafe.Add(ref rA, ins.A) = Unsafe.Add(ref rA, ins.B) is ZScriptObject obj && !obj.IsDestroyed && obj.Class.IsDescendantOf(targetCls)
                        ? obj : null;
                    break;
                }
                case VmOpcode.DynCastClass:
                {
                    var targetCls = (ZScriptClass?)refConsts[ins.C];
                    Unsafe.Add(ref rA, ins.A) = Unsafe.Add(ref rA, ins.B) is ZScriptClass cls && (targetCls == null || cls.IsDescendantOf(targetCls))
                        ? cls : null;
                    break;
                }
                case VmOpcode.CastStrToClass:
                {
                    var targetCls = (ZScriptClass?)refConsts[ins.C];
                    Unsafe.Add(ref rA, ins.A) = CastStringToClassFast(Unsafe.Add(ref rS, ins.B), targetCls);
                    break;
                }
                case VmOpcode.IsType:
                {
                    var targetRef = refConsts[ins.C];
                    var val = Unsafe.Add(ref rA, ins.B);
                    Unsafe.Add(ref rD, ins.A) = MatchesTypeRef(val, targetRef) ? 1 : 0;
                    break;
                }
                case VmOpcode.IsTypeDyn:
                {
                    var targetRef = Unsafe.Add(ref rA, ins.C);
                    var val = Unsafe.Add(ref rA, ins.B);
                    Unsafe.Add(ref rD, ins.A) = MatchesTypeRef(val, targetRef) ? 1 : 0;
                    break;
                }

                // Integer Math
                case VmOpcode.AddI: Unsafe.Add(ref rD, ins.A) = Unsafe.Add(ref rD, ins.B) + Unsafe.Add(ref rD, ins.C); break;
                case VmOpcode.SubI: Unsafe.Add(ref rD, ins.A) = Unsafe.Add(ref rD, ins.B) - Unsafe.Add(ref rD, ins.C); break;
                case VmOpcode.MulI: Unsafe.Add(ref rD, ins.A) = Unsafe.Add(ref rD, ins.B) * Unsafe.Add(ref rD, ins.C); break;
                case VmOpcode.DivI:
                {
                    long rhs = Unsafe.Add(ref rD, ins.C);
                    if (rhs == 0) throw AbortAt(fn, pc - 1, frameTraceIdx, "Integer division by zero");
                    Unsafe.Add(ref rD, ins.A) = Unsafe.Add(ref rD, ins.B) / rhs;
                    break;
                }
                case VmOpcode.DivU:
                {
                    ulong rhs = unchecked((ulong)(uint)Unsafe.Add(ref rD, ins.C));
                    if (rhs == 0) throw AbortAt(fn, pc - 1, frameTraceIdx, "Unsigned division by zero");
                    Unsafe.Add(ref rD, ins.A) = unchecked((long)((uint)Unsafe.Add(ref rD, ins.B) / rhs));
                    break;
                }
                case VmOpcode.ModI:
                {
                    long rhs = Unsafe.Add(ref rD, ins.C);
                    if (rhs == 0) throw AbortAt(fn, pc - 1, frameTraceIdx, "Integer modulo by zero");
                    Unsafe.Add(ref rD, ins.A) = Unsafe.Add(ref rD, ins.B) % rhs;
                    break;
                }
                case VmOpcode.ModU:
                {
                    ulong rhs = unchecked((ulong)(uint)Unsafe.Add(ref rD, ins.C));
                    if (rhs == 0) throw AbortAt(fn, pc - 1, frameTraceIdx, "Unsigned modulo by zero");
                    Unsafe.Add(ref rD, ins.A) = unchecked((long)((uint)Unsafe.Add(ref rD, ins.B) % rhs));
                    break;
                }
                case VmOpcode.NegI: Unsafe.Add(ref rD, ins.A) = -Unsafe.Add(ref rD, ins.B); break;
                case VmOpcode.AbsI: Unsafe.Add(ref rD, ins.A) = Math.Abs(Unsafe.Add(ref rD, ins.B)); break;
                case VmOpcode.NotI: Unsafe.Add(ref rD, ins.A) = ~Unsafe.Add(ref rD, ins.B); break;
                case VmOpcode.AndI: Unsafe.Add(ref rD, ins.A) = Unsafe.Add(ref rD, ins.B) & Unsafe.Add(ref rD, ins.C); break;
                case VmOpcode.OrI: Unsafe.Add(ref rD, ins.A) = Unsafe.Add(ref rD, ins.B) | Unsafe.Add(ref rD, ins.C); break;
                case VmOpcode.XorI: Unsafe.Add(ref rD, ins.A) = Unsafe.Add(ref rD, ins.B) ^ Unsafe.Add(ref rD, ins.C); break;
                case VmOpcode.ShlI: Unsafe.Add(ref rD, ins.A) = (int)Unsafe.Add(ref rD, ins.B) << ((int)Unsafe.Add(ref rD, ins.C) & 31); break;
                case VmOpcode.ShrI: Unsafe.Add(ref rD, ins.A) = (int)Unsafe.Add(ref rD, ins.B) >> ((int)Unsafe.Add(ref rD, ins.C) & 31); break;
                case VmOpcode.UShrI: Unsafe.Add(ref rD, ins.A) = (uint)Unsafe.Add(ref rD, ins.B) >> ((int)Unsafe.Add(ref rD, ins.C) & 31); break;
                case VmOpcode.MinI: Unsafe.Add(ref rD, ins.A) = Math.Min(Unsafe.Add(ref rD, ins.B), Unsafe.Add(ref rD, ins.C)); break;
                case VmOpcode.MaxI: Unsafe.Add(ref rD, ins.A) = Math.Max(Unsafe.Add(ref rD, ins.B), Unsafe.Add(ref rD, ins.C)); break;

                // Double Math
                case VmOpcode.AddF: Unsafe.Add(ref rF, ins.A) = Unsafe.Add(ref rF, ins.B) + Unsafe.Add(ref rF, ins.C); break;
                case VmOpcode.SubF: Unsafe.Add(ref rF, ins.A) = Unsafe.Add(ref rF, ins.B) - Unsafe.Add(ref rF, ins.C); break;
                case VmOpcode.MulF: Unsafe.Add(ref rF, ins.A) = Unsafe.Add(ref rF, ins.B) * Unsafe.Add(ref rF, ins.C); break;
                case VmOpcode.DivF: Unsafe.Add(ref rF, ins.A) = Unsafe.Add(ref rF, ins.B) / Unsafe.Add(ref rF, ins.C); break;
                case VmOpcode.ModF: Unsafe.Add(ref rF, ins.A) = Unsafe.Add(ref rF, ins.B) % Unsafe.Add(ref rF, ins.C); break;
                case VmOpcode.PowF: Unsafe.Add(ref rF, ins.A) = Math.Pow(Unsafe.Add(ref rF, ins.B), Unsafe.Add(ref rF, ins.C)); break;
                case VmOpcode.NegF: Unsafe.Add(ref rF, ins.A) = -Unsafe.Add(ref rF, ins.B); break;
                case VmOpcode.AbsF: Unsafe.Add(ref rF, ins.A) = Math.Abs(Unsafe.Add(ref rF, ins.B)); break;
                case VmOpcode.MinF: Unsafe.Add(ref rF, ins.A) = Math.Min(Unsafe.Add(ref rF, ins.B), Unsafe.Add(ref rF, ins.C)); break;
                case VmOpcode.MaxF: Unsafe.Add(ref rF, ins.A) = Math.Max(Unsafe.Add(ref rF, ins.B), Unsafe.Add(ref rF, ins.C)); break;
                case VmOpcode.Atan2Deg: Unsafe.Add(ref rF, ins.A) = Math.Atan2(Unsafe.Add(ref rF, ins.B), Unsafe.Add(ref rF, ins.C)) * (180.0 / Math.PI); break;
                case VmOpcode.Flop:
                    Unsafe.Add(ref rF, ins.A) = EvalFlop((VmFlop)ins.C, Unsafe.Add(ref rF, ins.B));
                    break;

                // Vector & Quaternion Math
                case VmOpcode.MakeVec2:
                {
                    double vx = Unsafe.Add(ref rF, ins.B);
                    double vy = Unsafe.Add(ref rF, ins.C);
                    Unsafe.Add(ref rA, ins.A) = vx == 0.0 && vy == 0.0 ? ZScriptVec2.SharedZero : new ZScriptVec2(vx, vy);
                    break;
                }
                case VmOpcode.MakeVec3:
                {
                    double vx = Unsafe.Add(ref rF, ins.B);
                    double vy = Unsafe.Add(ref rF, ins.B + 1);
                    double vz = Unsafe.Add(ref rF, ins.C);
                    Unsafe.Add(ref rA, ins.A) = vx == 0.0 && vy == 0.0 && vz == 0.0 ? ZScriptVec3.SharedZero : new ZScriptVec3(vx, vy, vz);
                    break;
                }
                case VmOpcode.MakeVec4:
                {
                    double vx = Unsafe.Add(ref rF, ins.B);
                    double vy = Unsafe.Add(ref rF, ins.B + 1);
                    double vz = Unsafe.Add(ref rF, ins.B + 2);
                    double vw = Unsafe.Add(ref rF, ins.C);
                    Unsafe.Add(ref rA, ins.A) = vx == 0.0 && vy == 0.0 && vz == 0.0 && vw == 0.0 ? ZScriptVec4.SharedZero : new ZScriptVec4(vx, vy, vz, vw);
                    break;
                }
                case VmOpcode.VecGetComp:
                    Unsafe.Add(ref rF, ins.A) = GetVectorComponent(Unsafe.Add(ref rA, ins.B), ins.C);
                    break;
                case VmOpcode.VecSetComp:
                    if (TraceTickPurity) MarkTraceImpure("VecSetComp");
                    Unsafe.Add(ref rA, ins.A) = SetVectorComponent(Unsafe.Add(ref rA, ins.A), ins.C, Unsafe.Add(ref rF, ins.B));
                    break;
                case VmOpcode.VecAdd:
                    Unsafe.Add(ref rA, ins.A) = AddVectors(Unsafe.Add(ref rA, ins.B), Unsafe.Add(ref rA, ins.C));
                    break;
                case VmOpcode.VecSub:
                    Unsafe.Add(ref rA, ins.A) = SubVectors(Unsafe.Add(ref rA, ins.B), Unsafe.Add(ref rA, ins.C));
                    break;
                case VmOpcode.VecMulScalar:
                    Unsafe.Add(ref rA, ins.A) = ScaleVector(Unsafe.Add(ref rA, ins.B), Unsafe.Add(ref rF, ins.C));
                    break;
                case VmOpcode.VecDivScalar:
                    Unsafe.Add(ref rA, ins.A) = ScaleVector(Unsafe.Add(ref rA, ins.B), 1.0 / Unsafe.Add(ref rF, ins.C));
                    break;
                case VmOpcode.VecNeg:
                    Unsafe.Add(ref rA, ins.A) = ScaleVector(Unsafe.Add(ref rA, ins.B), -1.0);
                    break;
                case VmOpcode.VecDot:
                    Unsafe.Add(ref rF, ins.A) = DotVectors(Unsafe.Add(ref rA, ins.B), Unsafe.Add(ref rA, ins.C));
                    break;
                case VmOpcode.VecCross:
                    Unsafe.Add(ref rA, ins.A) = CrossVectors(Unsafe.Add(ref rA, ins.B), Unsafe.Add(ref rA, ins.C));
                    break;
                case VmOpcode.VecLen:
                    Unsafe.Add(ref rF, ins.A) = VectorLength(Unsafe.Add(ref rA, ins.B));
                    break;
                case VmOpcode.VecUnit:
                    Unsafe.Add(ref rA, ins.A) = VectorUnit(Unsafe.Add(ref rA, ins.B));
                    break;
                case VmOpcode.VecEq:
                    Unsafe.Add(ref rD, ins.A) = VectorsEqual(Unsafe.Add(ref rA, ins.B), Unsafe.Add(ref rA, ins.C)) ? 1 : 0;
                    break;
                case VmOpcode.QuatMul:
                    Unsafe.Add(ref rA, ins.A) = (Unsafe.Add(ref rA, ins.B) is ZScriptQuat qa && Unsafe.Add(ref rA, ins.C) is ZScriptQuat qb)
                        ? ZScriptQuat.Multiply(qa, qb)
                        : new ZScriptQuat();
                    break;
                case VmOpcode.QuatMulVec3:
                    Unsafe.Add(ref rA, ins.A) = (Unsafe.Add(ref rA, ins.B) is ZScriptQuat qm && Unsafe.Add(ref rA, ins.C) is ZScriptVec3 vm3)
                        ? ZScriptQuat.RotateVector(qm, vm3)
                        : new ZScriptVec3();
                    break;
                case VmOpcode.QuatConj:
                    Unsafe.Add(ref rA, ins.A) = Unsafe.Add(ref rA, ins.B) is ZScriptQuat qc
                        ? qc.Conjugate()
                        : new ZScriptQuat();
                    break;

                // Strings
                case VmOpcode.ConcatS: Unsafe.Add(ref rS, ins.A) = (Unsafe.Add(ref rS, ins.B) ?? string.Empty) + (Unsafe.Add(ref rS, ins.C) ?? string.Empty); break;
                case VmOpcode.LenS: Unsafe.Add(ref rD, ins.A) = (Unsafe.Add(ref rS, ins.B) ?? string.Empty).Length; break;
                case VmOpcode.EqS: Unsafe.Add(ref rD, ins.A) = string.Equals(Unsafe.Add(ref rS, ins.B), Unsafe.Add(ref rS, ins.C), StringComparison.Ordinal) ? 1 : 0; break;
                case VmOpcode.EqSNoCase: Unsafe.Add(ref rD, ins.A) = string.Equals(Unsafe.Add(ref rS, ins.B), Unsafe.Add(ref rS, ins.C), StringComparison.OrdinalIgnoreCase) ? 1 : 0; break;
                case VmOpcode.LtS: Unsafe.Add(ref rD, ins.A) = string.CompareOrdinal(Unsafe.Add(ref rS, ins.B), Unsafe.Add(ref rS, ins.C)) < 0 ? 1 : 0; break;
                case VmOpcode.LeS: Unsafe.Add(ref rD, ins.A) = string.CompareOrdinal(Unsafe.Add(ref rS, ins.B), Unsafe.Add(ref rS, ins.C)) <= 0 ? 1 : 0; break;
                case VmOpcode.Cmp3S: Unsafe.Add(ref rD, ins.A) = Math.Sign(string.CompareOrdinal(Unsafe.Add(ref rS, ins.B), Unsafe.Add(ref rS, ins.C))); break;

                // Comparisons
                case VmOpcode.EqI: Unsafe.Add(ref rD, ins.A) = Unsafe.Add(ref rD, ins.B) == Unsafe.Add(ref rD, ins.C) ? 1 : 0; break;
                case VmOpcode.NeI: Unsafe.Add(ref rD, ins.A) = Unsafe.Add(ref rD, ins.B) != Unsafe.Add(ref rD, ins.C) ? 1 : 0; break;
                case VmOpcode.LtI: Unsafe.Add(ref rD, ins.A) = Unsafe.Add(ref rD, ins.B) < Unsafe.Add(ref rD, ins.C) ? 1 : 0; break;
                case VmOpcode.LeI: Unsafe.Add(ref rD, ins.A) = Unsafe.Add(ref rD, ins.B) <= Unsafe.Add(ref rD, ins.C) ? 1 : 0; break;
                case VmOpcode.LtU: Unsafe.Add(ref rD, ins.A) = (uint)Unsafe.Add(ref rD, ins.B) < (uint)Unsafe.Add(ref rD, ins.C) ? 1 : 0; break;
                case VmOpcode.LeU: Unsafe.Add(ref rD, ins.A) = (uint)Unsafe.Add(ref rD, ins.B) <= (uint)Unsafe.Add(ref rD, ins.C) ? 1 : 0; break;
                case VmOpcode.Cmp3I:
                {
                    long l = Unsafe.Add(ref rD, ins.B), r = Unsafe.Add(ref rD, ins.C);
                    Unsafe.Add(ref rD, ins.A) = l < r ? -1 : (l > r ? 1 : 0);
                    break;
                }
                case VmOpcode.EqF: Unsafe.Add(ref rD, ins.A) = Unsafe.Add(ref rF, ins.B) == Unsafe.Add(ref rF, ins.C) ? 1 : 0; break;
                case VmOpcode.NeF: Unsafe.Add(ref rD, ins.A) = Unsafe.Add(ref rF, ins.B) != Unsafe.Add(ref rF, ins.C) ? 1 : 0; break;
                case VmOpcode.ApproxEqF: Unsafe.Add(ref rD, ins.A) = Math.Abs(Unsafe.Add(ref rF, ins.B) - Unsafe.Add(ref rF, ins.C)) < 1e-6 ? 1 : 0; break;
                case VmOpcode.LtF: Unsafe.Add(ref rD, ins.A) = Unsafe.Add(ref rF, ins.B) < Unsafe.Add(ref rF, ins.C) ? 1 : 0; break;
                case VmOpcode.LeF: Unsafe.Add(ref rD, ins.A) = Unsafe.Add(ref rF, ins.B) <= Unsafe.Add(ref rF, ins.C) ? 1 : 0; break;
                case VmOpcode.Cmp3F:
                {
                    double l = Unsafe.Add(ref rF, ins.B), r = Unsafe.Add(ref rF, ins.C);
                    Unsafe.Add(ref rD, ins.A) = l < r ? -1 : (l > r ? 1 : 0);
                    break;
                }
                case VmOpcode.OrderedF:
                    Unsafe.Add(ref rD, ins.A) = (!double.IsNaN(Unsafe.Add(ref rF, ins.B)) && !double.IsNaN(Unsafe.Add(ref rF, ins.C))) ? 1 : 0;
                    break;
                case VmOpcode.EqA: Unsafe.Add(ref rD, ins.A) = RefsEqual(Unsafe.Add(ref rA, ins.B), Unsafe.Add(ref rA, ins.C)) ? 1 : 0; break;
                case VmOpcode.NeA: Unsafe.Add(ref rD, ins.A) = !RefsEqual(Unsafe.Add(ref rA, ins.B), Unsafe.Add(ref rA, ins.C)) ? 1 : 0; break;

                // Control Flow
                case VmOpcode.Jmp:
                    instrCount += pc - blockStartPc;
                    pc += ins.S24;
                    blockStartPc = pc;
                    if (ins.S24 <= 0)
                    {
#if !AOT
                        if (Volatile.Read(ref fn.JitQueued) == 0 && ++fn.CallCount >= 16)
                            EnqueueJitCompilation(fn);
#endif
                        if (instrCount > instrLimit)
                        {
                            m_instructionCounter = instrCount;
                            m_activeFrameNames[frameTraceIdx] = $"{fn.FullName} at {fn.Location.FileName}:{fn.GetLineAt(pc)}";
                            throw CreateAbort($"ZScript execution exceeded instruction limit ({instrLimit})");
                        }
                    }
                    break;
                case VmOpcode.JmpIfFalse:
                    if (Unsafe.Add(ref rD, ins.A) == 0)
                    {
                        instrCount += pc - blockStartPc;
                        pc += ins.S16;
                        blockStartPc = pc;
                        if (ins.S16 <= 0)
                        {
#if !AOT
                            if (Volatile.Read(ref fn.JitQueued) == 0 && ++fn.CallCount >= 16)
                                EnqueueJitCompilation(fn);
#endif
                            if (instrCount > instrLimit)
                            {
                                m_instructionCounter = instrCount;
                                m_activeFrameNames[frameTraceIdx] = $"{fn.FullName} at {fn.Location.FileName}:{fn.GetLineAt(pc)}";
                                throw CreateAbort($"ZScript execution exceeded instruction limit ({instrLimit})");
                            }
                        }
                    }
                    break;
                case VmOpcode.JmpIfTrue:
                    if (Unsafe.Add(ref rD, ins.A) != 0)
                    {
                        instrCount += pc - blockStartPc;
                        pc += ins.S16;
                        blockStartPc = pc;
                        if (ins.S16 <= 0)
                        {
#if !AOT
                            if (Volatile.Read(ref fn.JitQueued) == 0 && ++fn.CallCount >= 16)
                                EnqueueJitCompilation(fn);
#endif
                            if (instrCount > instrLimit)
                            {
                                m_instructionCounter = instrCount;
                                m_activeFrameNames[frameTraceIdx] = $"{fn.FullName} at {fn.Location.FileName}:{fn.GetLineAt(pc)}";
                                throw CreateAbort($"ZScript execution exceeded instruction limit ({instrLimit})");
                            }
                        }
                    }
                    break;
                case VmOpcode.NullCheck:
                {
                    var r = Unsafe.Add(ref rA, ins.A);
                    if (r == null || (r is ZScriptObject zo && zo.IsDestroyed))
                        throw AbortAt(fn, pc - 1, frameTraceIdx, "Tried to read from address zero (null reference)");
                    break;
                }
                case VmOpcode.ThrowAbort:
                    throw AbortAt(fn, pc - 1, frameTraceIdx, stringConsts[ins.U16]);

                // Objects & Fields
                case VmOpcode.NewObj:
                {
                    if (TraceTickPurity) MarkTraceImpure("NewObj");
                    var desc = refConsts[ins.U16];
                    if (desc is ZScriptFixedArraySpec fixedSpec)
                    {
                        if (fixedSpec.Dimensions is { Length: > 1 })
                        {
                            Unsafe.Add(ref rA, ins.A) = ZScriptArray.CreateFixed(fixedSpec.ElementType, fixedSpec.Dimensions);
                        }
                        else
                        {
                            var arr = new ZScriptArray(fixedSpec.ElementType);
                            arr.Resize(fixedSpec.Length);
                            Unsafe.Add(ref rA, ins.A) = arr;
                        }
                    }
                    else if (desc is ZScriptType t)
                    {
                        Unsafe.Add(ref rA, ins.A) = t.Kind == ZScriptTypeKind.Array
                            ? new ZScriptArray(t.ElementType ?? ZScriptType.Int)
                            : new ZScriptMap(t.KeyType ?? ZScriptType.String, t.ElementType ?? ZScriptType.Int);
                    }
                    else if (desc is ZScriptPooledStructSpec pooledSpec)
                    {
                        Unsafe.Add(ref rA, ins.A) = RentPooledStruct(pooledSpec);
                    }
                    else if (desc is ZScriptClass cls)
                    {
                        Unsafe.Add(ref rA, ins.A) = CreateClassObject(cls);
                    }
                    break;
                }
                case VmOpcode.NewObjDyn:
                {
                    if (TraceTickPurity) MarkTraceImpure("NewObjDyn");
                    ZScriptClass? cls = ins.C == 1
                        ? Program.FindClass(Unsafe.Add(ref rS, ins.B) ?? string.Empty)
                        : Unsafe.Add(ref rA, ins.B) as ZScriptClass;
                    Unsafe.Add(ref rA, ins.A) = cls != null ? CreateClassObject(cls) : null;
                    break;
                }
                case VmOpcode.LoadDefaultObj:
                {
                    var fallbackCls = refConsts[ins.U16] as ZScriptClass;
                    var targetCls = (self != null && !self.IsDestroyed) ? self.Class : fallbackCls;
                    Unsafe.Add(ref rA, ins.A) = targetCls != null ? GetDefaultObject(targetCls) : null;
                    break;
                }
                case VmOpcode.GetFieldI:
                {
                    var fldObj = RequireObj(Unsafe.Add(ref rA, ins.B), self, fn, pc - 1, frameTraceIdx);
                    if (TraceTickPurity && !TryTrackTraceFieldRead(fldObj))
                    {
                        if (TraceCaptureReason) MarkTraceImpure($"GetFieldI:{fldObj.Class.Name}");
                        else TraceImpure = true;
                    }
                    if ((uint)ins.C >= (uint)fldObj.IntFields.Length)
                        throw AbortAt(fn, pc - 1, frameTraceIdx, $"Int field slot {ins.C} out of range for '{fldObj.Class.Name}' ({fldObj.IntFields.Length})");
                    Unsafe.Add(ref rD, ins.A) = fldObj.IntFields[ins.C];
                    break;
                }
                case VmOpcode.GetFieldF:
                {
                    var fldObj = RequireObj(Unsafe.Add(ref rA, ins.B), self, fn, pc - 1, frameTraceIdx);
                    if (TraceTickPurity && !TryTrackTraceFieldRead(fldObj))
                    {
                        if (TraceCaptureReason) MarkTraceImpure($"GetFieldF:{fldObj.Class.Name}");
                        else TraceImpure = true;
                    }
                    if ((uint)ins.C >= (uint)fldObj.FloatFields.Length)
                        throw AbortAt(fn, pc - 1, frameTraceIdx, $"Float field slot {ins.C} out of range for '{fldObj.Class.Name}' ({fldObj.FloatFields.Length})");
                    Unsafe.Add(ref rF, ins.A) = fldObj.FloatFields[ins.C];
                    break;
                }
                case VmOpcode.GetFieldS:
                {
                    var fldObj = RequireObj(Unsafe.Add(ref rA, ins.B), self, fn, pc - 1, frameTraceIdx);
                    if (TraceTickPurity && !TryTrackTraceFieldRead(fldObj))
                    {
                        if (TraceCaptureReason) MarkTraceImpure($"GetFieldS:{fldObj.Class.Name}");
                        else TraceImpure = true;
                    }
                    if ((uint)ins.C >= (uint)fldObj.StringFields.Length)
                        throw AbortAt(fn, pc - 1, frameTraceIdx, $"String field slot {ins.C} out of range for '{fldObj.Class.Name}' ({fldObj.StringFields.Length})");
                    Unsafe.Add(ref rS, ins.A) = fldObj.StringFields[ins.C];
                    break;
                }
                case VmOpcode.GetFieldA:
                {
                    var fldObj = RequireObj(Unsafe.Add(ref rA, ins.B), self, fn, pc - 1, frameTraceIdx);
                    if (TraceTickPurity && !TryTrackTraceFieldRead(fldObj))
                    {
                        if (TraceCaptureReason) MarkTraceImpure($"GetFieldA:{fldObj.Class.Name}");
                        else TraceImpure = true;
                    }
                    if ((uint)ins.C >= (uint)fldObj.RefFields.Length)
                        throw AbortAt(fn, pc - 1, frameTraceIdx, $"Ref field slot {ins.C} out of range for '{fldObj.Class.Name}' ({fldObj.RefFields.Length})");
                    Unsafe.Add(ref rA, ins.A) = fldObj.RefFields[ins.C];
                    break;
                }
                case VmOpcode.SetFieldI:
                {
                    var fldObj = RequireObj(Unsafe.Add(ref rA, ins.A), self, fn, pc - 1, frameTraceIdx);
                    if ((uint)ins.C >= (uint)fldObj.IntFields.Length)
                        throw AbortAt(fn, pc - 1, frameTraceIdx, $"Int field slot {ins.C} out of range for '{fldObj.Class.Name}' ({fldObj.IntFields.Length})");
                    long newVal = Unsafe.Add(ref rD, ins.B);
                    bool changed = fldObj.IntFields[ins.C] != newVal;
                    if (TraceTickPurity && !((TraceAllowEventWrite && ReferenceEquals(fldObj, TraceSelfObject)) || (!changed && IsTraceOwnedObject(fldObj))))
                    {
                        if (TraceCaptureReason) MarkTraceImpure($"SetFieldI:{fldObj.Class.Name}#{ins.C}");
                        else TraceImpure = true;
                    }
                    if (ReferenceEquals(fldObj, TrackedIterationToken) && changed)
                        TrackedIterationMutated = true;
                    fldObj.IntFields[ins.C] = newVal;
                    if (changed)
                    {
                        if (fldObj.IsTickQuiescent)
                            OnWakeTickQuiescent?.Invoke(fldObj);
                        if (fldObj.HasQuiescentFieldReaders)
                        {
                            fldObj.HasQuiescentFieldReaders = false;
                            OnWakeAllTickQuiescent?.Invoke();
                        }
                        if (fldObj.HasCheckReplacementReaders)
                        {
                            fldObj.HasCheckReplacementReaders = false;
                            OnInvalidateCheckReplacementCache?.Invoke();
                        }
                    }
                    break;
                }
                case VmOpcode.SetFieldF:
                {
                    var fldObj = RequireObj(Unsafe.Add(ref rA, ins.A), self, fn, pc - 1, frameTraceIdx);
                    if ((uint)ins.C >= (uint)fldObj.FloatFields.Length)
                        throw AbortAt(fn, pc - 1, frameTraceIdx, $"Float field slot {ins.C} out of range for '{fldObj.Class.Name}' ({fldObj.FloatFields.Length})");
                    double newVal = Unsafe.Add(ref rF, ins.B);
                    bool changed = BitConverter.DoubleToInt64Bits(fldObj.FloatFields[ins.C]) != BitConverter.DoubleToInt64Bits(newVal);
                    if (TraceTickPurity && !((TraceAllowEventWrite && ReferenceEquals(fldObj, TraceSelfObject)) || (!changed && IsTraceOwnedObject(fldObj))))
                    {
                        if (TraceCaptureReason) MarkTraceImpure($"SetFieldF:{fldObj.Class.Name}#{ins.C}");
                        else TraceImpure = true;
                    }
                    if (ReferenceEquals(fldObj, TrackedIterationToken) && changed)
                        TrackedIterationMutated = true;
                    fldObj.FloatFields[ins.C] = newVal;
                    if (changed)
                    {
                        if (fldObj.IsTickQuiescent)
                            OnWakeTickQuiescent?.Invoke(fldObj);
                        if (fldObj.HasQuiescentFieldReaders)
                        {
                            fldObj.HasQuiescentFieldReaders = false;
                            OnWakeAllTickQuiescent?.Invoke();
                        }
                        if (fldObj.HasCheckReplacementReaders)
                        {
                            fldObj.HasCheckReplacementReaders = false;
                            OnInvalidateCheckReplacementCache?.Invoke();
                        }
                    }
                    break;
                }
                case VmOpcode.SetFieldS:
                {
                    var fldObj = RequireObj(Unsafe.Add(ref rA, ins.A), self, fn, pc - 1, frameTraceIdx);
                    if ((uint)ins.C >= (uint)fldObj.StringFields.Length)
                        throw AbortAt(fn, pc - 1, frameTraceIdx, $"String field slot {ins.C} out of range for '{fldObj.Class.Name}' ({fldObj.StringFields.Length})");
                    string newVal = Unsafe.Add(ref rS, ins.B);
                    bool changed = !string.Equals(fldObj.StringFields[ins.C], newVal, StringComparison.Ordinal);
                    if (TraceTickPurity && !((TraceAllowEventWrite && ReferenceEquals(fldObj, TraceSelfObject)) || (!changed && IsTraceOwnedObject(fldObj))))
                    {
                        if (TraceCaptureReason) MarkTraceImpure($"SetFieldS:{fldObj.Class.Name}#{ins.C}");
                        else TraceImpure = true;
                    }
                    if (ReferenceEquals(fldObj, TrackedIterationToken) && changed)
                        TrackedIterationMutated = true;
                    fldObj.StringFields[ins.C] = newVal;
                    if (changed)
                    {
                        if (fldObj.IsTickQuiescent)
                            OnWakeTickQuiescent?.Invoke(fldObj);
                        if (fldObj.HasQuiescentFieldReaders)
                        {
                            fldObj.HasQuiescentFieldReaders = false;
                            OnWakeAllTickQuiescent?.Invoke();
                        }
                        if (fldObj.HasCheckReplacementReaders)
                        {
                            fldObj.HasCheckReplacementReaders = false;
                            OnInvalidateCheckReplacementCache?.Invoke();
                        }
                    }
                    break;
                }
                case VmOpcode.SetFieldA:
                {
                    var fldObj = RequireObj(Unsafe.Add(ref rA, ins.A), self, fn, pc - 1, frameTraceIdx);
                    if ((uint)ins.C >= (uint)fldObj.RefFields.Length)
                        throw AbortAt(fn, pc - 1, frameTraceIdx, $"Ref field slot {ins.C} out of range for '{fldObj.Class.Name}' ({fldObj.RefFields.Length})");
                    var existingRef = fldObj.RefFields[ins.C];
                    var refVal = Unsafe.Add(ref rA, ins.B);
                    bool changed = !ReferenceEquals(existingRef, refVal);
                    if (changed && existingRef is ZScriptVec3 oldV3 && refVal is ZScriptVec3 newV3 &&
                        oldV3.X == newV3.X && oldV3.Y == newV3.Y && oldV3.Z == newV3.Z)
                    {
                        changed = false;
                        refVal = oldV3;
                    }
                    else if (changed && existingRef is ZScriptVec2 oldV2 && refVal is ZScriptVec2 newV2 &&
                             oldV2.X == newV2.X && oldV2.Y == newV2.Y)
                    {
                        changed = false;
                        refVal = oldV2;
                    }
                    if (TraceTickPurity && !((TraceAllowEventWrite && ReferenceEquals(fldObj, TraceSelfObject)) || (!changed && IsTraceOwnedObject(fldObj))))
                    {
                        if (TraceCaptureReason) MarkTraceImpure($"SetFieldA:{fldObj.Class.Name}#{ins.C}");
                        else TraceImpure = true;
                    }
                    if (TransientTrackedObject != null && ReferenceEquals(refVal, TransientTrackedObject))
                        TransientObjectEscaped = true;
                    if (ReferenceEquals(fldObj, TrackedIterationToken) && changed)
                        TrackedIterationMutated = true;
                    if (changed)
                    {
                        if (fldObj.IsPooledLocalStruct)
                        {
                            if (existingRef is ZScriptVec3 dstV3 && !dstV3.IsShared && refVal is ZScriptVec3 srcV3)
                            {
                                dstV3.X = srcV3.X; dstV3.Y = srcV3.Y; dstV3.Z = srcV3.Z;
                                break;
                            }
                            if (existingRef is ZScriptVec2 dstV2 && !dstV2.IsShared && refVal is ZScriptVec2 srcV2)
                            {
                                dstV2.X = srcV2.X; dstV2.Y = srcV2.Y;
                                break;
                            }
                            if (existingRef is ZScriptVec4 dstV4 && !dstV4.IsShared && refVal is ZScriptVec4 srcV4)
                            {
                                dstV4.X = srcV4.X; dstV4.Y = srcV4.Y; dstV4.Z = srcV4.Z; dstV4.W = srcV4.W;
                                break;
                            }
                        }
                        refVal = ZScriptValuePools.EnsureMutableVec(refVal);
                        if (refVal is ZScriptArray assignedArr)
                            assignedArr.AssignOwner(fldObj);
                        fldObj.RefFields[ins.C] = refVal;
                        if (fldObj.IsTickQuiescent)
                            OnWakeTickQuiescent?.Invoke(fldObj);
                        if (fldObj.HasQuiescentFieldReaders)
                        {
                            fldObj.HasQuiescentFieldReaders = false;
                            OnWakeAllTickQuiescent?.Invoke();
                        }
                        if (fldObj.HasCheckReplacementReaders)
                        {
                            fldObj.HasCheckReplacementReaders = false;
                            OnInvalidateCheckReplacementCache?.Invoke();
                        }
                    }
                    break;
                }

                case VmOpcode.GetNativeField:
                {
                    var field = (ZScriptFieldInfo)refConsts[ins.C]!;
                    var rawTarget = Unsafe.Add(ref rA, ins.B);
                    var targetObj = rawTarget as ZScriptObject;
                    if (TraceTickPurity)
                    {
                        if (field.FastKind is ZScriptNativeFieldFastKind.ActorCurState or ZScriptNativeFieldFastKind.ActorSprite)
                            TraceReadCurState = true;
                        else if (field.FastKind is ZScriptNativeFieldFastKind.ActorPos or ZScriptNativeFieldFastKind.ActorPosX or
                                 ZScriptNativeFieldFastKind.ActorPosY or ZScriptNativeFieldFastKind.ActorPosZ or
                                 ZScriptNativeFieldFastKind.ActorVel or ZScriptNativeFieldFastKind.ActorVelX or
                                 ZScriptNativeFieldFastKind.ActorVelY or ZScriptNativeFieldFastKind.ActorVelZ or
                                 ZScriptNativeFieldFastKind.ActorAngle or ZScriptNativeFieldFastKind.ActorPitch or
                                 ZScriptNativeFieldFastKind.ActorRoll or
                                 ZScriptNativeFieldFastKind.ActorWaterLevel or ZScriptNativeFieldFastKind.ActorCeilingPic or
                                 ZScriptNativeFieldFastKind.ActorFloorPic)
                            TraceReadPosition = true;
                        bool isGlobalCVarField = field.FastKind is ZScriptNativeFieldFastKind.CVarInt or
                            ZScriptNativeFieldFastKind.CVarBool or ZScriptNativeFieldFastKind.CVarFloat;
                        bool isVisualCameraRead = TraceAllowVisualOrientation &&
                            ((field.Owner.Name.Equals("Object", StringComparison.OrdinalIgnoreCase) &&
                              field.Name.Equals("players", StringComparison.OrdinalIgnoreCase)) ||
                             (field.Owner.Name.Equals("PlayerInfo", StringComparison.OrdinalIgnoreCase) &&
                              (field.Name.Equals("camera", StringComparison.OrdinalIgnoreCase) ||
                               field.Name.Equals("mo", StringComparison.OrdinalIgnoreCase))));
                        bool isPureField = field.FastKind != ZScriptNativeFieldFastKind.None || field.IsTickQuiescencePure || isVisualCameraRead;
                        if (field.FastKind == ZScriptNativeFieldFastKind.ActorTarget &&
                            targetObj is { IsDestroyed: false, NativeHost: Entity tgtCheckEnt } &&
                            tgtCheckEnt.Target() != null)
                        {
                            // A non-null target pointer can become null externally if that target is disposed
                            // (e.g. NashGoreCorpseBlood polling `if (!target) Destroy()`), so do not quiesce.
                            isPureField = false;
                        }
                        bool targetAllowed = isGlobalCVarField || isVisualCameraRead || IsTraceAllowedTarget(targetObj) ||
                            (TraceAllowEventWrite && targetObj != null && targetObj.Class.IsDescendantOf("StaticEventHandler"));
                        if (!isPureField || !targetAllowed)
                        {
                            if (TraceCaptureReason) MarkTraceImpure($"GetNativeField:{field.Owner.Name}.{field.Name}@{targetObj?.Class.Name ?? "null"}");
                            else TraceImpure = true;
                        }
                    }
                    if (targetObj != null && targetObj.IsDefaultObject)
                    {
                        WriteRegValue(field.Type.RegKind, ins.A, GetDefaultNativeFieldValue(field, targetObj), baseD, baseF, baseS, baseA);
                        break;
                    }

                    switch (field.FastKind)
                    {
                        case ZScriptNativeFieldFastKind.InventoryOwner:
                        {
                            object? host = targetObj?.NativeHost;
                            Entity? ownerEnt = host is ZScriptAttachedInventory att ? att.Owner
                                : host is Weapon w ? (w.IsDetached ? null : w.Owner)
                                : host is Helion.World.Entities.Inventories.Powerups.PowerupBase pb ? pb.Owner
                                : host is ZScriptPlayerAmmoProxy ap ? ap.Owner
                                : host is Entity ent ? ent.Owner() : null;
                            Unsafe.Add(ref rA, ins.A) = ownerEnt != null && !ownerEnt.IsDisposed
                                ? (ownerEnt.ScriptInstance ?? (WorldContext as ZScriptWorldRuntime)?.GetOrWrapEntity(ownerEnt))
                                : null;
                            break;
                        }
                        case ZScriptNativeFieldFastKind.ObjectDestroyed:
                            Unsafe.Add(ref rD, ins.A) = targetObj == null || targetObj.IsDestroyed || (targetObj.NativeHost is Entity ed && ed.IsDisposed) ? 1L : 0L;
                            break;
                        case ZScriptNativeFieldFastKind.ActorFlags1Bit:
                            Unsafe.Add(ref rD, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity ef1 } && !ef1.IsDisposed && ef1.Definition != null && (ef1.Flags.Flags1 & field.FastFlagMask) != 0 ? 1L : 0L;
                            break;
                        case ZScriptNativeFieldFastKind.ActorFlags2Bit:
                            Unsafe.Add(ref rD, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity ef2 } && !ef2.IsDisposed && ef2.Definition != null && (ef2.Flags.Flags2 & field.FastFlagMask) != 0 ? 1L : 0L;
                            break;
                        case ZScriptNativeFieldFastKind.ActorFlags3Bit:
                            Unsafe.Add(ref rD, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity ef3 } && !ef3.IsDisposed && ef3.Definition != null && (ef3.Flags.Flags3 & field.FastFlagMask) != 0 ? 1L : 0L;
                            break;
                        case ZScriptNativeFieldFastKind.ActorAngle:
                            Unsafe.Add(ref rF, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity ea } && !ea.IsDisposed && ea.Definition != null ? ea.AngleRadians * ZScriptMath.RadToDeg : 0.0;
                            break;
                        case ZScriptNativeFieldFastKind.ActorPitch:
                            Unsafe.Add(ref rF, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity ep } && !ep.IsDisposed && ep.Definition != null ? -ep.PitchRadians * ZScriptMath.RadToDeg : 0.0;
                            break;
                        case ZScriptNativeFieldFastKind.ActorHealth:
                            Unsafe.Add(ref rD, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity eh } && !eh.IsDisposed && eh.Definition != null ? eh.Health : 0L;
                            break;
                        case ZScriptNativeFieldFastKind.ActorMoveDir:
                            Unsafe.Add(ref rD, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity em } && !em.IsDisposed && em.Definition != null ? em.MoveDirInt : 8L;
                            break;
                        case ZScriptNativeFieldFastKind.ActorCurState:
                            Unsafe.Add(ref rA, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity ecs } && !ecs.IsDisposed && ecs.Definition != null ? ecs.FrameState.Frame : null;
                            break;
                        case ZScriptNativeFieldFastKind.ActorSpawnState:
                        {
                            Helion.World.Entities.Definition.EntityDefinition? spawnDef = targetObj is { IsDestroyed: false }
                                ? targetObj.NativeHost switch
                                {
                                    Entity ess when !ess.IsDisposed => ess.Definition,
                                    ZScriptPlayerAmmoProxy ap => ap.Definition,
                                    Weapon wp => wp.Definition,
                                    Helion.World.Entities.Inventories.Powerups.IPowerup pw => pw.PowerupDefinition,
                                    _ => null
                                }
                                : null;
                            Unsafe.Add(ref rA, ins.A) = spawnDef?.SpawnState is int spIdx ? WorldStatic.Frames[spIdx] : null;
                            break;
                        }
                        case ZScriptNativeFieldFastKind.ActorSeeState:
                            Unsafe.Add(ref rA, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity esee } && !esee.IsDisposed && esee.Definition?.SeeState is int seeIdx ? WorldStatic.Frames[seeIdx] : null;
                            break;
                        case ZScriptNativeFieldFastKind.ActorZDoomFlagBit:
                            Unsafe.Add(ref rD, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity ezd } && !ezd.IsDisposed && ezd.Definition != null && ((int)ezd.ZDoomFlags & field.FastFlagMask) != 0 ? 1L : 0L;
                            break;
                        case ZScriptNativeFieldFastKind.ActorRenderFlagBit:
                            Unsafe.Add(ref rD, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity erf } && !erf.IsDisposed && erf.Definition != null && (erf.RenderFlags & field.FastFlagMask) != 0 ? 1L : 0L;
                            break;
                        case ZScriptNativeFieldFastKind.ActorTarget:
                        {
                            Entity? tgt = targetObj is { IsDestroyed: false, NativeHost: Entity et } && !et.IsDisposed ? et.Target() : null;
                            Unsafe.Add(ref rA, ins.A) = tgt != null && !tgt.IsDisposed
                                ? (tgt.ScriptInstance ?? (WorldContext as ZScriptWorldRuntime)?.GetOrWrapEntity(tgt))
                                : null;
                            break;
                        }
                        case ZScriptNativeFieldFastKind.ActorHeight:
                            Unsafe.Add(ref rF, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity eht } && !eht.IsDisposed ? eht.Height : 0.0;
                            break;
                        case ZScriptNativeFieldFastKind.StateSprite:
                            Unsafe.Add(ref rD, ins.A) = rawTarget is EntityFrame fs ? fs.SpriteIndex : -1L;
                            break;
                        case ZScriptNativeFieldFastKind.StateFrame:
                            Unsafe.Add(ref rD, ins.A) = rawTarget is EntityFrame ff ? ff.Frame : 0L;
                            break;
                        case ZScriptNativeFieldFastKind.StateTics:
                            Unsafe.Add(ref rD, ins.A) = rawTarget is EntityFrame ft ? ft.Ticks : 0L;
                            break;
                        case ZScriptNativeFieldFastKind.StateNextState:
                            Unsafe.Add(ref rA, ins.A) = rawTarget is EntityFrame fnSt &&
                                !fnSt.IsNullFrame &&
                                fnSt.BranchType != Helion.Resources.Definitions.Decorate.States.ActorStateBranch.Stop &&
                                fnSt.BranchType != Helion.Resources.Definitions.Decorate.States.ActorStateBranch.Fail &&
                                !fnSt.NextFrame.IsNullFrame
                                ? fnSt.NextFrame
                                : null;
                            break;
                        case ZScriptNativeFieldFastKind.CVarInt:
                        {
                            var cv = GetCachedCVar(field);
                            Unsafe.Add(ref rD, ins.A) = cv != null ? cv.IntValue : 0L;
                            break;
                        }
                        case ZScriptNativeFieldFastKind.CVarBool:
                        {
                            var cv = GetCachedCVar(field);
                            Unsafe.Add(ref rD, ins.A) = cv != null && cv.BoolValue ? 1L : 0L;
                            break;
                        }
                        case ZScriptNativeFieldFastKind.CVarFloat:
                        {
                            var cv = GetCachedCVar(field);
                            Unsafe.Add(ref rF, ins.A) = cv != null ? cv.FloatValue : 0.0;
                            break;
                        }
                        case ZScriptNativeFieldFastKind.ActorPosX:
                            Unsafe.Add(ref rF, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity epx } && !epx.IsDisposed ? epx.Position.X : 0.0;
                            break;
                        case ZScriptNativeFieldFastKind.ActorPosY:
                            Unsafe.Add(ref rF, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity epy } && !epy.IsDisposed ? epy.Position.Y : 0.0;
                            break;
                        case ZScriptNativeFieldFastKind.ActorPosZ:
                            Unsafe.Add(ref rF, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity epz } && !epz.IsDisposed ? epz.Position.Z : 0.0;
                            break;
                        case ZScriptNativeFieldFastKind.ActorVelX:
                            Unsafe.Add(ref rF, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity evx } && !evx.IsDisposed ? evx.Velocity.X : 0.0;
                            break;
                        case ZScriptNativeFieldFastKind.ActorVelY:
                            Unsafe.Add(ref rF, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity evy } && !evy.IsDisposed ? evy.Velocity.Y : 0.0;
                            break;
                        case ZScriptNativeFieldFastKind.ActorVelZ:
                            Unsafe.Add(ref rF, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity evz } && !evz.IsDisposed ? evz.Velocity.Z : 0.0;
                            break;
                        case ZScriptNativeFieldFastKind.ActorScaleX:
                            Unsafe.Add(ref rF, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity esx } && !esx.IsDisposed ? esx.Scale.X : 1.0;
                            break;
                        case ZScriptNativeFieldFastKind.ActorScaleY:
                            Unsafe.Add(ref rF, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity esy } && !esy.IsDisposed ? esy.Scale.Y : 1.0;
                            break;
                        case ZScriptNativeFieldFastKind.ActorAlpha:
                            Unsafe.Add(ref rF, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity eal } && !eal.IsDisposed ? eal.Alpha : 1.0;
                            break;
                        case ZScriptNativeFieldFastKind.ActorRoll:
                            Unsafe.Add(ref rF, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity erl } && !erl.IsDisposed ? erl.RollRadians * ZScriptMath.RadToDeg : 0.0;
                            break;
                        case ZScriptNativeFieldFastKind.ActorTics:
                            Unsafe.Add(ref rD, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity etc } && !etc.IsDisposed ? etc.GetEffectiveCurrentTick() : 0L;
                            break;
                        case ZScriptNativeFieldFastKind.ActorSpeed:
                            Unsafe.Add(ref rF, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity esp } && !esp.IsDisposed ? esp.MonsterMovementSpeed : 0.0;
                            break;
                        case ZScriptNativeFieldFastKind.ActorWaterLevel:
                            Unsafe.Add(ref rD, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity ewl } && !ewl.IsDisposed ? (long)ewl.WaterSubmersionLevel : 0L;
                            break;
                        case ZScriptNativeFieldFastKind.ActorRadius:
                            Unsafe.Add(ref rF, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity erad } && !erad.IsDisposed ? erad.Radius : 0.0;
                            break;
                        case ZScriptNativeFieldFastKind.ActorMaster:
                        {
                            Entity? m = targetObj is { IsDestroyed: false, NativeHost: Entity ems } && !ems.IsDisposed ? ems.Master() : null;
                            Unsafe.Add(ref rA, ins.A) = m != null && !m.IsDisposed
                                ? (m.ScriptInstance ?? (WorldContext as ZScriptWorldRuntime)?.GetOrWrapEntity(m))
                                : null;
                            break;
                        }
                        case ZScriptNativeFieldFastKind.ActorTracer:
                        {
                            Entity? tr = targetObj is { IsDestroyed: false, NativeHost: Entity etr } && !etr.IsDisposed ? etr.Tracer() : null;
                            Unsafe.Add(ref rA, ins.A) = tr != null && !tr.IsDisposed
                                ? (tr.ScriptInstance ?? (WorldContext as ZScriptWorldRuntime)?.GetOrWrapEntity(tr))
                                : null;
                            break;
                        }
                        case ZScriptNativeFieldFastKind.ActorCeilingPic:
                        {
                            var rt = WorldContext as ZScriptWorldRuntime;
                            int texIdx = targetObj is { IsDestroyed: false, NativeHost: Entity ecp } && !ecp.IsDisposed ? (ecp.LowestCeilingSector ?? ecp.Sector).Ceiling.TextureHandle : 0;
                            Unsafe.Add(ref rA, ins.A) = rt?.CreateTextureId(texIdx);
                            break;
                        }
                        case ZScriptNativeFieldFastKind.ActorFloorPic:
                        {
                            var rt = WorldContext as ZScriptWorldRuntime;
                            int texIdx = targetObj is { IsDestroyed: false, NativeHost: Entity efp } && !efp.IsDisposed ? (efp.HighestFloorSector ?? efp.Sector).Floor.TextureHandle : 0;
                            Unsafe.Add(ref rA, ins.A) = rt?.CreateTextureId(texIdx);
                            break;
                        }
                        case ZScriptNativeFieldFastKind.GlobalSkyFlatNum:
                            Unsafe.Add(ref rA, ins.A) = (WorldContext as ZScriptWorldRuntime)?.GetSkyFlatTextureId();
                            break;
                        case ZScriptNativeFieldFastKind.LevelMapTime:
                            Unsafe.Add(ref rD, ins.A) = (WorldContext as ZScriptWorldRuntime)?.World.LevelTime ?? 0L;
                            break;
                        case ZScriptNativeFieldFastKind.ActorPos:
                            Unsafe.Add(ref rA, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity epv } && !epv.IsDisposed
                                ? epv.GetCachedScriptPos()
                                : ZScriptVec3.SharedZero;
                            break;
                        case ZScriptNativeFieldFastKind.ActorVel:
                            Unsafe.Add(ref rA, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity evv } && !evv.IsDisposed
                                ? evv.GetCachedScriptVel()
                                : ZScriptVec3.SharedZero;
                            break;
                        case ZScriptNativeFieldFastKind.ActorSprite:
                            Unsafe.Add(ref rD, ins.A) = targetObj is { IsDestroyed: false, NativeHost: Entity espr } && !espr.IsDisposed
                                ? (espr.ScriptSpriteIndex >= 0 ? espr.ScriptSpriteIndex : espr.FrameState.Frame.SpriteIndex)
                                : 0L;
                            break;
                        default:
                        {
                            ZScriptValue val = field.NativeGetter != null ? field.NativeGetter(this, targetObj) : ZScriptValue.Null;
                            WriteRegValue(field.Type.RegKind, ins.A, val, baseD, baseF, baseS, baseA);
                            break;
                        }
                    }
                    break;
                }
                case VmOpcode.SetNativeField:
                {
                    var field = (ZScriptFieldInfo)refConsts[ins.C]!;
                    var targetObj = Unsafe.Add(ref rA, ins.A) as ZScriptObject;
                    if (TraceTickPurity)
                    {
                        bool idempotent = false;
                        if (IsTraceOwnedObject(targetObj) && targetObj is { IsDestroyed: false, NativeHost: Entity eth } && !eth.IsDisposed)
                        {
                            idempotent = field.FastKind switch
                            {
                                ZScriptNativeFieldFastKind.ActorHeight => Math.Abs(eth.Height - Unsafe.Add(ref rF, ins.B)) < 1e-6,
                                ZScriptNativeFieldFastKind.ActorAngle => Math.Abs(eth.AngleRadians - ZScriptMath.Normalize360(Unsafe.Add(ref rF, ins.B)) * ZScriptMath.DegToRad) < 1e-6,
                                ZScriptNativeFieldFastKind.ActorPitch => Math.Abs(eth.PitchRadians - (-Unsafe.Add(ref rF, ins.B) * ZScriptMath.DegToRad)) < 1e-6,
                                ZScriptNativeFieldFastKind.ActorRoll => Math.Abs(eth.RollRadians - Unsafe.Add(ref rF, ins.B) * ZScriptMath.DegToRad) < 1e-6,
                                ZScriptNativeFieldFastKind.ActorVelX => eth.Velocity.X == Unsafe.Add(ref rF, ins.B),
                                ZScriptNativeFieldFastKind.ActorVelY => eth.Velocity.Y == Unsafe.Add(ref rF, ins.B),
                                ZScriptNativeFieldFastKind.ActorVelZ => eth.Velocity.Z == Unsafe.Add(ref rF, ins.B),
                                ZScriptNativeFieldFastKind.ActorVel => Unsafe.Add(ref rA, ins.B) is ZScriptVec3 sv &&
                                    eth.Velocity.X == sv.X && eth.Velocity.Y == sv.Y && eth.Velocity.Z == sv.Z,
                                ZScriptNativeFieldFastKind.ActorFlags1Bit => ((eth.Flags.Flags1 & field.FastFlagMask) != 0) == (Unsafe.Add(ref rD, ins.B) != 0),
                                ZScriptNativeFieldFastKind.ActorFlags2Bit => ((eth.Flags.Flags2 & field.FastFlagMask) != 0) == (Unsafe.Add(ref rD, ins.B) != 0),
                                ZScriptNativeFieldFastKind.ActorFlags3Bit => ((eth.Flags.Flags3 & field.FastFlagMask) != 0) == (Unsafe.Add(ref rD, ins.B) != 0),
                                ZScriptNativeFieldFastKind.ActorZDoomFlagBit => (((int)eth.ZDoomFlags & field.FastFlagMask) != 0) == (Unsafe.Add(ref rD, ins.B) != 0),
                                ZScriptNativeFieldFastKind.ActorRenderFlagBit => ((eth.RenderFlags & field.FastFlagMask) != 0) == (Unsafe.Add(ref rD, ins.B) != 0),
                                _ => field.IsTickQuiescencePure && field.NativeGetter != null &&
                                     ((field.Type.RegKind == ZScriptRegKind.Int &&
                                       field.NativeGetter(this, targetObj).IntVal == Unsafe.Add(ref rD, ins.B)) ||
                                      (field.Type.RegKind == ZScriptRegKind.Float &&
                                       Math.Abs(field.NativeGetter(this, targetObj).FloatVal - Unsafe.Add(ref rF, ins.B)) < 1e-9))
                            };
                        }
                        if (!idempotent)
                        {
                            bool allowedVisualOrient = TraceAllowVisualOrientation &&
                                IsTraceOwnedObject(targetObj) &&
                                targetObj is { IsDestroyed: false, NativeHost: Entity evo } &&
                                !evo.IsDisposed && evo is not Helion.World.Entities.Players.Player &&
                                (field.FastKind is ZScriptNativeFieldFastKind.ActorAngle or ZScriptNativeFieldFastKind.ActorPitch or ZScriptNativeFieldFastKind.ActorRoll ||
                                 (field.FastKind == ZScriptNativeFieldFastKind.ActorRenderFlagBit &&
                                  field.FastFlagMask == (int)ZScriptRenderFlags.InterpolateAngles));
                            if (allowedVisualOrient)
                            {
                                TraceWroteVisualOrientation = true;
                            }
                            else if (TraceCaptureReason)
                            {
                                MarkTraceImpure($"SetNativeField:{field.Owner.Name}.{field.Name}");
                            }
                            else
                            {
                                TraceImpure = true;
                            }
                        }
                    }
                    switch (field.FastKind)
                    {
                        case ZScriptNativeFieldFastKind.ActorRenderFlagBit:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity erf } && !erf.IsDisposed)
                            {
                                if (Unsafe.Add(ref rD, ins.B) != 0) erf.RenderFlags |= field.FastFlagMask;
                                else erf.RenderFlags &= ~field.FastFlagMask;
                            }
                            break;
                        case ZScriptNativeFieldFastKind.ActorPosX:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity epx } && !epx.IsDisposed) { epx.Position.X = Unsafe.Add(ref rF, ins.B); epx.WakeForTick(); }
                            break;
                        case ZScriptNativeFieldFastKind.ActorPosY:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity epy } && !epy.IsDisposed) { epy.Position.Y = Unsafe.Add(ref rF, ins.B); epy.WakeForTick(); }
                            break;
                        case ZScriptNativeFieldFastKind.ActorPosZ:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity epz } && !epz.IsDisposed) { epz.Position.Z = Unsafe.Add(ref rF, ins.B); epz.WakeForTick(); }
                            break;
                        case ZScriptNativeFieldFastKind.ActorVelX:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity evx } && !evx.IsDisposed)
                            {
                                double nv = Unsafe.Add(ref rF, ins.B);
                                if (evx.Velocity.X != nv) { evx.Velocity.X = nv; evx.WakeForTick(); }
                            }
                            break;
                        case ZScriptNativeFieldFastKind.ActorVelY:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity evy } && !evy.IsDisposed)
                            {
                                double nv = Unsafe.Add(ref rF, ins.B);
                                if (evy.Velocity.Y != nv) { evy.Velocity.Y = nv; evy.WakeForTick(); }
                            }
                            break;
                        case ZScriptNativeFieldFastKind.ActorVelZ:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity evz } && !evz.IsDisposed)
                            {
                                double nv = Unsafe.Add(ref rF, ins.B);
                                if (evz.Velocity.Z != nv) { evz.Velocity.Z = nv; evz.WakeForTick(); }
                            }
                            break;
                        case ZScriptNativeFieldFastKind.ActorScaleX:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity esx } && !esx.IsDisposed) esx.Scale.X = Unsafe.Add(ref rF, ins.B);
                            break;
                        case ZScriptNativeFieldFastKind.ActorScaleY:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity esy } && !esy.IsDisposed) esy.Scale.Y = Unsafe.Add(ref rF, ins.B);
                            break;
                        case ZScriptNativeFieldFastKind.ActorAlpha:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity eal } && !eal.IsDisposed) eal.Alpha = (float)Unsafe.Add(ref rF, ins.B);
                            break;
                        case ZScriptNativeFieldFastKind.ActorRoll:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity erl } && !erl.IsDisposed)
                            {
                                double rad = Unsafe.Add(ref rF, ins.B) * ZScriptMath.DegToRad;
                                if (erl.RollRadians != rad)
                                {
                                    erl.EnsureAngleInterpolationCurrent();
                                    erl.RollRadians = rad;
                                    erl.WakeForTick();
                                }
                            }
                            break;
                        case ZScriptNativeFieldFastKind.ActorAngle:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity eang } && !eang.IsDisposed)
                            {
                                double rad = ZScriptMath.Normalize360(Unsafe.Add(ref rF, ins.B)) * ZScriptMath.DegToRad;
                                if (eang.AngleRadians != rad)
                                {
                                    eang.EnsureAngleInterpolationCurrent();
                                    eang.AngleRadians = rad;
                                    eang.WakeForTick();
                                }
                            }
                            break;
                        case ZScriptNativeFieldFastKind.ActorPitch:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity epit } && !epit.IsDisposed)
                            {
                                double rad = -Unsafe.Add(ref rF, ins.B) * ZScriptMath.DegToRad;
                                if (epit.PitchRadians != rad)
                                {
                                    epit.EnsureAngleInterpolationCurrent();
                                    epit.PitchRadians = rad;
                                    epit.WakeForTick();
                                }
                            }
                            break;
                        case ZScriptNativeFieldFastKind.ActorTics:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity etc } && !etc.IsDisposed) { etc.WakeForTick(); etc.FrameState.CurrentTick = (int)Unsafe.Add(ref rD, ins.B); }
                            break;
                        case ZScriptNativeFieldFastKind.ActorSpeed:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity esp } && !esp.IsDisposed) esp.MonsterMovementSpeed = Unsafe.Add(ref rF, ins.B);
                            break;
                        case ZScriptNativeFieldFastKind.ActorHeight:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity eht } && !eht.IsDisposed) eht.Height = Unsafe.Add(ref rF, ins.B);
                            break;
                        case ZScriptNativeFieldFastKind.ActorRadius:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity erad } && !erad.IsDisposed) erad.Radius = Unsafe.Add(ref rF, ins.B);
                            break;
                        case ZScriptNativeFieldFastKind.ActorHealth:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity ehl } && !ehl.IsDisposed) ehl.Health = (int)Unsafe.Add(ref rD, ins.B);
                            break;
                        case ZScriptNativeFieldFastKind.ActorMoveDir:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity emd } && !emd.IsDisposed) emd.MoveDirInt = (int)Unsafe.Add(ref rD, ins.B);
                            break;
                        case ZScriptNativeFieldFastKind.ActorSprite:
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity espr } && !espr.IsDisposed) espr.ScriptSpriteIndex = (int)Unsafe.Add(ref rD, ins.B);
                            break;
                        default:
                        {
                            var val = ReadRegValue(field.Type.RegKind, ins.B, baseD, baseF, baseS, baseA);
                            if (TransientTrackedObject != null && ReferenceEquals(val.RefVal, TransientTrackedObject))
                                TransientObjectEscaped = true;
                            field.NativeSetter?.Invoke(this, targetObj, val);
                            break;
                        }
                    }
                    break;
                }

                // Dynamic Array indexing (null-safe)
                case VmOpcode.ArrayGetD:
                {
                    var getArr = RequireArray(Unsafe.Add(ref rA, ins.B), fn, pc - 1, frameTraceIdx);
                    if (TraceTickPurity && !IsTracePureArrayRead(getArr)) TraceImpure = true;
                    Unsafe.Add(ref rD, ins.A) = getArr.Get((int)Unsafe.Add(ref rD, ins.C)).AsLong();
                    break;
                }
                case VmOpcode.ArrayGetF:
                {
                    var getArr = RequireArray(Unsafe.Add(ref rA, ins.B), fn, pc - 1, frameTraceIdx);
                    if (TraceTickPurity && !IsTracePureArrayRead(getArr)) TraceImpure = true;
                    Unsafe.Add(ref rF, ins.A) = getArr.Get((int)Unsafe.Add(ref rD, ins.C)).AsDouble();
                    break;
                }
                case VmOpcode.ArrayGetS:
                {
                    var getArr = RequireArray(Unsafe.Add(ref rA, ins.B), fn, pc - 1, frameTraceIdx);
                    if (TraceTickPurity && !IsTracePureArrayRead(getArr)) TraceImpure = true;
                    Unsafe.Add(ref rS, ins.A) = getArr.Get((int)Unsafe.Add(ref rD, ins.C)).AsString();
                    break;
                }
                case VmOpcode.ArrayGetA:
                {
                    var getArr = RequireArray(Unsafe.Add(ref rA, ins.B), fn, pc - 1, frameTraceIdx);
                    if (TraceTickPurity && !IsTracePureArrayRead(getArr)) TraceImpure = true;
                    Unsafe.Add(ref rA, ins.A) = getArr.Get((int)Unsafe.Add(ref rD, ins.C)).RefVal;
                    break;
                }
                case VmOpcode.ArraySetD:
                {
                    if (TraceTickPurity) TraceImpure = true;
                    var setArr = RequireArray(Unsafe.Add(ref rA, ins.A), fn, pc - 1, frameTraceIdx);
                    setArr.Set((int)Unsafe.Add(ref rD, ins.B), ZScriptValue.FromInt(Unsafe.Add(ref rD, ins.C)));
                    if (setArr.OwnerObject is { IsTickQuiescent: true } setOwner)
                        OnWakeTickQuiescent?.Invoke(setOwner);
                    if (setArr.OwnerObject is { HasCheckReplacementReaders: true } setCr)
                    {
                        setCr.HasCheckReplacementReaders = false;
                        OnInvalidateCheckReplacementCache?.Invoke();
                    }
                    break;
                }
                case VmOpcode.ArraySetF:
                {
                    if (TraceTickPurity) TraceImpure = true;
                    var setArr = RequireArray(Unsafe.Add(ref rA, ins.A), fn, pc - 1, frameTraceIdx);
                    setArr.Set((int)Unsafe.Add(ref rD, ins.B), ZScriptValue.FromFloat(Unsafe.Add(ref rF, ins.C)));
                    if (setArr.OwnerObject is { IsTickQuiescent: true } setOwner)
                        OnWakeTickQuiescent?.Invoke(setOwner);
                    if (setArr.OwnerObject is { HasCheckReplacementReaders: true } setCr)
                    {
                        setCr.HasCheckReplacementReaders = false;
                        OnInvalidateCheckReplacementCache?.Invoke();
                    }
                    break;
                }
                case VmOpcode.ArraySetS:
                {
                    if (TraceTickPurity) TraceImpure = true;
                    var setArr = RequireArray(Unsafe.Add(ref rA, ins.A), fn, pc - 1, frameTraceIdx);
                    setArr.Set((int)Unsafe.Add(ref rD, ins.B), ZScriptValue.FromString(Unsafe.Add(ref rS, ins.C)));
                    if (setArr.OwnerObject is { IsTickQuiescent: true } setOwner)
                        OnWakeTickQuiescent?.Invoke(setOwner);
                    if (setArr.OwnerObject is { HasCheckReplacementReaders: true } setCr)
                    {
                        setCr.HasCheckReplacementReaders = false;
                        OnInvalidateCheckReplacementCache?.Invoke();
                    }
                    break;
                }
                case VmOpcode.ArraySetA:
                {
                    if (TraceTickPurity) TraceImpure = true;
                    var arrRefVal = Unsafe.Add(ref rA, ins.C);
                    if (TransientTrackedObject != null && ReferenceEquals(arrRefVal, TransientTrackedObject))
                        TransientObjectEscaped = true;
                    var setArr = RequireArray(Unsafe.Add(ref rA, ins.A), fn, pc - 1, frameTraceIdx);
                    setArr.Set((int)Unsafe.Add(ref rD, ins.B), ZScriptValue.FromRef(arrRefVal));
                    if (setArr.OwnerObject is { IsTickQuiescent: true } setOwner)
                        OnWakeTickQuiescent?.Invoke(setOwner);
                    if (setArr.OwnerObject is { HasCheckReplacementReaders: true } setCr)
                    {
                        setCr.HasCheckReplacementReaders = false;
                        OnInvalidateCheckReplacementCache?.Invoke();
                    }
                    break;
                }

                // Parameters & Calls
                case VmOpcode.PushParamD:
                {
                    int pt = m_paramTop;
                    if ((uint)pt < (uint)m_paramStack.Length)
                    {
                        m_paramStack[pt] = ZScriptValue.FromInt(Unsafe.Add(ref rD, ins.A));
                        m_paramTop = pt + 1;
                    }
                    else
                    {
                        PushParamValue(ZScriptValue.FromInt(Unsafe.Add(ref rD, ins.A)), fn, pc - 1, frameTraceIdx);
                    }
                    break;
                }
                case VmOpcode.PushParamF:
                {
                    int pt = m_paramTop;
                    if ((uint)pt < (uint)m_paramStack.Length)
                    {
                        m_paramStack[pt] = ZScriptValue.FromFloat(Unsafe.Add(ref rF, ins.A));
                        m_paramTop = pt + 1;
                    }
                    else
                    {
                        PushParamValue(ZScriptValue.FromFloat(Unsafe.Add(ref rF, ins.A)), fn, pc - 1, frameTraceIdx);
                    }
                    break;
                }
                case VmOpcode.PushParamS:
                {
                    int pt = m_paramTop;
                    if ((uint)pt < (uint)m_paramStack.Length)
                    {
                        m_paramStack[pt] = ZScriptValue.FromString(Unsafe.Add(ref rS, ins.A));
                        m_paramTop = pt + 1;
                    }
                    else
                    {
                        PushParamValue(ZScriptValue.FromString(Unsafe.Add(ref rS, ins.A)), fn, pc - 1, frameTraceIdx);
                    }
                    break;
                }
                case VmOpcode.PushParamA:
                {
                    int pt = m_paramTop;
                    if ((uint)pt < (uint)m_paramStack.Length)
                    {
                        m_paramStack[pt] = ZScriptValue.FromRef(Unsafe.Add(ref rA, ins.A));
                        m_paramTop = pt + 1;
                    }
                    else
                    {
                        PushParamValue(ZScriptValue.FromRef(Unsafe.Add(ref rA, ins.A)), fn, pc - 1, frameTraceIdx);
                    }
                    break;
                }

                case VmOpcode.CallStatic:
                {
                    var method = (ZScriptMethodInfo)refConsts[ins.A]!;
                    int argCount = ins.B;
                    int argStart = Math.Max(0, m_paramTop - argCount);
                    if (method.IsNoOp)
                    {
                        m_returnCount = 0;
                        m_paramTop = argStart;
                        break;
                    }
                    int actualCount = m_paramTop - argStart;
                    ZScriptObject? receiver = method.IsStatic ? null : Unsafe.Add(ref rA, ins.C) as ZScriptObject;
                    var callArgs = m_paramStack.AsSpan(argStart, actualCount);
                    if (method.NativeImpl != null)
                    {
                        if (TraceTickPurity)
                        {
                            bool targetAllowed = IsTraceAllowedTarget(receiver) ||
                                (method.FastKind == ZScriptNativeMethodFastKind.ActorSetOrigin &&
                                 receiver is { IsDestroyed: false, NativeHost: Entity esChild } &&
                                 !esChild.IsDisposed && !esChild.IsPlayer &&
                                 (TraceWatchedChild == null || ReferenceEquals(TraceWatchedChild, esChild)) &&
                                 (esChild.ScriptTickQuiescentWatcher == null || ReferenceEquals(esChild.ScriptTickQuiescentWatcher, TraceSelfEntity)));
                            if (!method.IsTickQuiescencePure || !targetAllowed)
                            {
                                if (TraceCaptureReason) MarkTraceImpure($"CallStatic:{method.Owner.Name}.{method.Name}@{receiver?.Class.Name ?? "null"}");
                                else TraceImpure = true;
                            }
                        }
                        if (TransientTrackedObject == null && method.FastKind != ZScriptNativeMethodFastKind.None)
                        {
                            if (TryExecuteFastNativeMethod(method.FastKind, receiver, callArgs, m_returnValues, out m_returnCount))
                            {
                                m_paramTop = argStart;
                                break;
                            }
                        }
                        if (TransientTrackedObject != null && !method.IsTransientSafe &&
                            (ReferenceEquals(receiver, TransientTrackedObject) || ArgsContainTransient(callArgs)))
                            TransientObjectEscaped = true;
                        instrCount += pc - blockStartPc;
                        blockStartPc = pc;
                        m_instructionCounter = instrCount;
                        var savedInv = CurrentInvoker;
                        if (method.IsAction && activeInvoker != null)
                            CurrentInvoker = activeInvoker;
                        int depth = m_callDepth;
                        m_activeFrameNames[depth] = method.NativeFrameName;
                        m_callDepth = depth + 1;
                        method.NativeImpl(this, receiver, callArgs, m_returnValues, out m_returnCount);
                        m_callDepth = depth;
                        CurrentInvoker = savedInv;
                        instrCount = m_instructionCounter;
                        m_paramTop = argStart;
                        break;
                    }
                    bool allowNullConstCall = receiver == null && !method.IsVirtual && method.Modifiers.HasFlag(Compiler.Ast.ZScriptModifiers.ReadOnly);
                    if (!method.IsStatic && method.Bytecode != null && !allowNullConstCall && (receiver == null || (receiver.IsDestroyed && !ReferenceEquals(receiver, self))))
                        throw AbortAt(fn, pc - 1, frameTraceIdx, $"Attempted to call '{method.Owner.Name}.{method.Name}' on null or destroyed object");
                    instrCount += pc - blockStartPc;
                    blockStartPc = pc;
                    if (instrCount > instrLimit)
                    {
                        m_instructionCounter = instrCount;
                        m_activeFrameNames[frameTraceIdx] = $"{fn.FullName} at {fn.Location.FileName}:{fn.GetLineAt(pc)}";
                        throw CreateAbort($"ZScript execution exceeded instruction limit ({instrLimit})");
                    }
                    ZScriptObject? callInvoker = method.IsAction ? activeInvoker : null;
                    m_instructionCounter = instrCount;
                    m_returnCount = DispatchMethod(method, receiver, callArgs, m_returnValues, nextBaseD, nextBaseF, nextBaseS, nextBaseA, callInvoker);
                    instrCount = m_instructionCounter;
                    m_paramTop = argStart;
                    break;
                }
                case VmOpcode.CallVirtual:
                {
                    int vtableIdx = ins.A;
                    int argCount = ins.C;
                    int argStart = Math.Max(0, m_paramTop - argCount);
                    int actualCount = m_paramTop - argStart;
                    var receiver = RequireObj(Unsafe.Add(ref rA, ins.B), self, fn, pc - 1, frameTraceIdx);
                    if ((uint)vtableIdx >= (uint)receiver.Class.VTable.Count)
                        throw AbortAt(fn, pc - 1, frameTraceIdx, $"Invalid vtable index {vtableIdx} on '{receiver.Class.Name}'");
                    var method = receiver.Class.VTable[vtableIdx];
                    if (method.IsNoOp)
                    {
                        m_returnCount = 0;
                        m_paramTop = argStart;
                        break;
                    }
                    instrCount += pc - blockStartPc;
                    blockStartPc = pc;
                    if (instrCount > instrLimit)
                    {
                        m_instructionCounter = instrCount;
                        m_activeFrameNames[frameTraceIdx] = $"{fn.FullName} at {fn.Location.FileName}:{fn.GetLineAt(pc)}";
                        throw CreateAbort($"ZScript execution exceeded instruction limit ({instrLimit})");
                    }
                    ZScriptObject? callInvoker = method.IsAction ? activeInvoker : null;
                    var callArgs = m_paramStack.AsSpan(argStart, actualCount);
                    m_instructionCounter = instrCount;
                    m_returnCount = DispatchMethod(method, receiver, callArgs, m_returnValues, nextBaseD, nextBaseF, nextBaseS, nextBaseA, callInvoker);
                    instrCount = m_instructionCounter;
                    m_paramTop = argStart;
                    break;
                }
                case VmOpcode.CallSuper:
                {
                    var method = (ZScriptMethodInfo)refConsts[ins.A]!;
                    int argCount = ins.C;
                    int argStart = Math.Max(0, m_paramTop - argCount);
                    if (method.IsNoOp)
                    {
                        m_returnCount = 0;
                        m_paramTop = argStart;
                        break;
                    }
                    int actualCount = m_paramTop - argStart;
                    var receiver = RequireObj(Unsafe.Add(ref rA, ins.B), self, fn, pc - 1, frameTraceIdx);
                    instrCount += pc - blockStartPc;
                    blockStartPc = pc;
                    if (instrCount > instrLimit)
                    {
                        m_instructionCounter = instrCount;
                        m_activeFrameNames[frameTraceIdx] = $"{fn.FullName} at {fn.Location.FileName}:{fn.GetLineAt(pc)}";
                        throw CreateAbort($"ZScript execution exceeded instruction limit ({instrLimit})");
                    }
                    ZScriptObject? callInvoker = method.IsAction ? activeInvoker : null;
                    var callArgs = m_paramStack.AsSpan(argStart, actualCount);
                    m_instructionCounter = instrCount;
                    m_returnCount = DispatchMethod(method, receiver, callArgs, m_returnValues, nextBaseD, nextBaseF, nextBaseS, nextBaseA, callInvoker);
                    instrCount = m_instructionCounter;
                    m_paramTop = argStart;
                    break;
                }
                case VmOpcode.CallArrayMethod:
                {
                    int argCount = ins.A;
                    int argStart = Math.Max(0, m_paramTop - argCount);
                    int actualCount = m_paramTop - argStart;
                    var arr = RequireArray(Unsafe.Add(ref rA, ins.B), fn, pc - 1, frameTraceIdx);
                    var callArgs = m_paramStack.AsSpan(argStart, actualCount);
                    bool isReadOnlyArrOp = ins.C is ArrSize or ArrMax or ArrFind || (ins.C == ArrShrinkToFit && arr.Size == 0);
                    if (TraceTickPurity)
                    {
                        bool pureArrOp = isReadOnlyArrOp && !arr.IsShared &&
                            (IsTraceOwnedObject(arr.OwnerObject) || IsTracePureArrayRead(arr));
                        if (!pureArrOp)
                        {
                            if (TraceCaptureReason) MarkTraceImpure($"CallArrayMethod:{ins.C}");
                            else TraceImpure = true;
                        }
                    }
                    if (TransientTrackedObject != null && ArgsContainTransient(callArgs))
                        TransientObjectEscaped = true;
                    m_returnCount = ExecuteArrayMethod(arr, ins.C, callArgs, m_returnValues);
                    if (!isReadOnlyArrOp)
                    {
                        if (arr.OwnerObject is { IsTickQuiescent: true } mutOwner)
                            OnWakeTickQuiescent?.Invoke(mutOwner);
                        if (arr.OwnerObject is { HasCheckReplacementReaders: true } mutCr)
                        {
                            mutCr.HasCheckReplacementReaders = false;
                            OnInvalidateCheckReplacementCache?.Invoke();
                        }
                    }
                    m_paramTop = argStart;
                    break;
                }
                case VmOpcode.CallMapMethod:
                {
                    if (TraceTickPurity)
                    {
                        if (TraceCaptureReason) MarkTraceImpure($"CallMapMethod:{ins.C}");
                        else TraceImpure = true;
                    }
                    int argCount = ins.A;
                    int argStart = Math.Max(0, m_paramTop - argCount);
                    int actualCount = m_paramTop - argStart;
                    var map = RequireMap(Unsafe.Add(ref rA, ins.B), fn, pc - 1, frameTraceIdx);
                    var callArgs = m_paramStack.AsSpan(argStart, actualCount);
                    if (TransientTrackedObject != null && ArgsContainTransient(callArgs))
                        TransientObjectEscaped = true;
                    m_returnCount = ExecuteMapMethod(map, ins.C, callArgs, m_returnValues);
                    m_paramTop = argStart;
                    break;
                }
                case VmOpcode.CallStringMethod:
                {
                    int argCount = ins.A;
                    string str = Unsafe.Add(ref rS, ins.B) ?? string.Empty;
                    int argStart = Math.Max(0, m_paramTop - argCount);
                    int actualCount = m_paramTop - argStart;
                    var callArgs = m_paramStack.AsSpan(argStart, actualCount);
                    m_returnCount = ExecuteStringMethod(str, ins.C, callArgs, m_returnValues);
                    m_paramTop = argStart;
                    break;
                }

                // Return staging & retrieval (ins.C != 0 preserves destination register when slot missing)
                case VmOpcode.SetRetD: outResults[ins.A] = ZScriptValue.FromInt(Unsafe.Add(ref rD, ins.B)); break;
                case VmOpcode.SetRetF: outResults[ins.A] = ZScriptValue.FromFloat(Unsafe.Add(ref rF, ins.B)); break;
                case VmOpcode.SetRetS: outResults[ins.A] = ZScriptValue.FromString(Unsafe.Add(ref rS, ins.B)); break;
                case VmOpcode.SetRetA: outResults[ins.A] = ZScriptValue.FromRef(Unsafe.Add(ref rA, ins.B)); break;

                case VmOpcode.GetRetD:
                    if (ins.B < m_returnCount) Unsafe.Add(ref rD, ins.A) = m_returnValues[ins.B].AsLong();
                    else if (ins.C == 0) Unsafe.Add(ref rD, ins.A) = 0;
                    break;
                case VmOpcode.GetRetF:
                    if (ins.B < m_returnCount) Unsafe.Add(ref rF, ins.A) = m_returnValues[ins.B].AsDouble();
                    else if (ins.C == 0) Unsafe.Add(ref rF, ins.A) = 0.0;
                    break;
                case VmOpcode.GetRetS:
                    if (ins.B < m_returnCount) Unsafe.Add(ref rS, ins.A) = m_returnValues[ins.B].AsString();
                    else if (ins.C == 0) Unsafe.Add(ref rS, ins.A) = string.Empty;
                    break;
                case VmOpcode.GetRetA:
                    if (ins.B < m_returnCount) Unsafe.Add(ref rA, ins.A) = m_returnValues[ins.B].RefVal;
                    else if (ins.C == 0) Unsafe.Add(ref rA, ins.A) = null;
                    break;

                case VmOpcode.Ret:
                    instrCount += pc - blockStartPc;
                    m_instructionCounter = instrCount;
                    m_topD = prevTopD;
                    m_topF = prevTopF;
                    m_topS = prevTopS;
                    m_topA = prevTopA;
                    m_callDepth = frameTraceIdx;
                    CurrentInvoker = prevInvoker;
                    return ins.A;

                default:
                    m_instructionCounter = instrCount;
                    throw AbortAt(fn, pc - 1, frameTraceIdx, $"Unimplemented VM opcode {ins.Op}");
            }
        }

        instrCount += pc - blockStartPc;
        m_instructionCounter = instrCount;
        m_topD = prevTopD;
        m_topF = prevTopF;
        m_topS = prevTopS;
        m_topA = prevTopA;
        m_callDepth = frameTraceIdx;
        CurrentInvoker = prevInvoker;
        return 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ZScriptCVar? GetCachedCVar(ZScriptFieldInfo field)
    {
        if (WorldContext is not ZScriptWorldRuntime rt)
            return null;
        ZScriptCVar? cv;
        if (ReferenceEquals(field.CachedCVarRuntime, rt))
        {
            cv = field.CachedCVar;
        }
        else
        {
            rt.TryGetCVar(field.Name, out cv);
            field.CachedCVarRuntime = rt;
            field.CachedCVar = cv;
        }
        if (TraceTickPurity)
            RecordTraceCVarRead(cv);
        return cv;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private bool ArgsContainTransient(ReadOnlySpan<ZScriptValue> args)
    {
        var tracked = TransientTrackedObject;
        for (int i = 0; i < args.Length; i++)
        {
            if (ReferenceEquals(args[i].RefVal, tracked))
                return true;
        }
        return false;
    }

    private int DispatchMethod(
        ZScriptMethodInfo method,
        ZScriptObject? receiver,
        ReadOnlySpan<ZScriptValue> args,
        Span<ZScriptValue> results,
        int nextBaseD, int nextBaseF, int nextBaseS, int nextBaseA,
        ZScriptObject? invoker = null)
    {
        if (method.IsNoOp)
            return 0;

        if (!TraceTickPurity && receiver != null && receiver.IsTickQuiescent)
            OnWakeTickQuiescent?.Invoke(receiver);

        if (method.NativeImpl != null)
        {
            if (TraceTickPurity)
            {
                bool targetAllowed = IsTraceAllowedTarget(receiver) ||
                    (method.FastKind == ZScriptNativeMethodFastKind.ActorSetOrigin &&
                     receiver is { IsDestroyed: false, NativeHost: Entity esChild } &&
                     !esChild.IsDisposed && !esChild.IsPlayer &&
                     (TraceWatchedChild == null || ReferenceEquals(TraceWatchedChild, esChild)) &&
                     (esChild.ScriptTickQuiescentWatcher == null || ReferenceEquals(esChild.ScriptTickQuiescentWatcher, TraceSelfEntity)));
                if (!method.IsTickQuiescencePure || !targetAllowed)
                {
                    if (TraceCaptureReason) MarkTraceImpure($"Dispatch:{method.Owner.Name}.{method.Name}@{receiver?.Class.Name ?? "null"}");
                    else TraceImpure = true;
                }
            }
            if (TransientTrackedObject == null && method.FastKind != ZScriptNativeMethodFastKind.None)
            {
                if (TryExecuteFastNativeMethod(method.FastKind, receiver, args, results, out int fastCount))
                    return fastCount;
            }
            if (TransientTrackedObject != null && !method.IsTransientSafe &&
                (ReferenceEquals(receiver, TransientTrackedObject) || ArgsContainTransient(args)))
                TransientObjectEscaped = true;
            var prevInvoker = CurrentInvoker;
            if (invoker != null)
                CurrentInvoker = invoker;
            int depth = m_callDepth;
            m_activeFrameNames[depth] = method.NativeFrameName;
            m_callDepth = depth + 1;
            method.NativeImpl(this, receiver, args, results, out int count);
            m_callDepth = depth;
            CurrentInvoker = prevInvoker;
            return count;
        }

        if (method.Bytecode != null)
            return ExecuteBytecode(method.Bytecode, receiver, args, results, nextBaseD, nextBaseF, nextBaseS, nextBaseA, invoker);

        return 0;
    }

    private ZScriptObject CreateClassObject(ZScriptClass cls)
    {
        var obj = cls.CreateInstance(Thinkers.AllocateObjectId());
        if (obj is ZScriptThinker thinker)
            Thinkers.Register(thinker);
        return obj;
    }

    private static int ExecuteArrayMethod(ZScriptArray arr, byte methodId, ReadOnlySpan<ZScriptValue> args, Span<ZScriptValue> results)
    {
        switch (methodId)
        {
            case ArrSize: results[0] = ZScriptValue.FromInt(arr.Size); return 1;
            case ArrPush: if (args.Length > 0) arr.Push(args[0]); results[0] = ZScriptValue.FromInt(arr.Size - 1); return 1;
            case ArrPushV:
                for (int i = 0; i < args.Length; i++)
                    arr.Push(args[i]);
                results[0] = ZScriptValue.FromInt(arr.Size);
                return 1;
            case ArrPop: arr.Pop(); return 0;
            case ArrClear: arr.Clear(); return 0;
            case ArrReserve: if (args.Length > 0) arr.Reserve(args[0].AsInt()); return 0;
            case ArrResize: if (args.Length > 0) arr.Resize(args[0].AsInt()); return 0;
            case ArrInsert: if (args.Length >= 2) arr.Insert(args[0].AsInt(), args[1]); return 0;
            case ArrDelete: if (args.Length >= 1) arr.Delete(args[0].AsInt(), args.Length >= 2 ? args[1].AsInt() : 1); return 0;
            case ArrFind: results[0] = ZScriptValue.FromInt(args.Length > 0 ? arr.Find(args[0]) : arr.Size); return 1;
            case ArrCopy: if (args.Length > 0 && args[0].RefVal is ZScriptArray other) arr.CopyFrom(other); return 0;
            case ArrAppend: if (args.Length > 0 && args[0].RefVal is ZScriptArray app) arr.AppendFrom(app); return 0;
            case ArrMove: if (args.Length > 0 && args[0].RefVal is ZScriptArray mov) arr.MoveFrom(mov); return 0;
            case ArrGrow: results[0] = ZScriptValue.FromInt(args.Length > 0 ? arr.Grow(args[0].AsInt()) : arr.Size); return 1;
            case ArrShrinkToFit: arr.ShrinkToFit(); return 0;
            case ArrMax: results[0] = ZScriptValue.FromInt(arr.Max); return 1;
            default: return 0;
        }
    }

    private static int ExecuteMapMethod(ZScriptMap map, byte methodId, ReadOnlySpan<ZScriptValue> args, Span<ZScriptValue> results)
    {
        switch (methodId)
        {
            case MapInsert: if (args.Length >= 2) map.Insert(args[0], args[1]); return 0;
            case MapGet: results[0] = args.Length >= 1 ? map.Get(args[0]) : ZScriptValue.Null; return 1;
            case MapGetIfExists:
                if (args.Length >= 1)
                {
                    bool found = map.TryGetIfExists(args[0], out var foundVal);
                    results[0] = foundVal;
                    results[1] = ZScriptValue.FromBool(found);
                    return 2;
                }
                results[0] = ZScriptArray.DefaultValueFor(map.ValueType);
                results[1] = ZScriptValue.FromBool(false);
                return 2;
            case MapCheckKey: results[0] = ZScriptValue.FromBool(args.Length >= 1 && map.CheckKey(args[0])); return 1;
            case MapRemove: if (args.Length >= 1) map.Remove(args[0]); return 0;
            case MapClear: map.Clear(); return 0;
            case MapCountUsed: results[0] = ZScriptValue.FromInt(map.CountUsed); return 1;
            case MapCopy: if (args.Length > 0 && args[0].RefVal is ZScriptMap other) map.CopyFrom(other); return 0;
            case MapMove: if (args.Length > 0 && args[0].RefVal is ZScriptMap mov) map.MoveFrom(mov); return 0;
            default: return 0;
        }
    }

    private bool TryExecuteFastNativeMethod(
        ZScriptNativeMethodFastKind fastKind,
        ZScriptObject? receiver,
        ReadOnlySpan<ZScriptValue> args,
        Span<ZScriptValue> results,
        out int resultCount)
    {
        switch (fastKind)
        {
            case ZScriptNativeMethodFastKind.InStateSequence:
                results[0] = ZScriptValue.FromBool(
                    args.Length >= 2 &&
                    args[0].RefVal is EntityFrame cur &&
                    args[1].RefVal is EntityFrame baseSt &&
                    baseSt.ContainsInSequence(cur, WorldStatic.Frames));
                resultCount = 1;
                return true;
            case ZScriptNativeMethodFastKind.DeltaAngle:
                results[0] = ZScriptValue.FromFloat(ZScriptMath.DeltaAngle(
                    args.Length > 0 ? args[0].AsDouble() : 0.0,
                    args.Length > 1 ? args[1].AsDouble() : 0.0));
                resultCount = 1;
                return true;
            case ZScriptNativeMethodFastKind.Normalize180:
                results[0] = ZScriptValue.FromFloat(ZScriptMath.Normalize180(
                    args.Length > 0 ? args[0].AsDouble() : 0.0));
                resultCount = 1;
                return true;
            case ZScriptNativeMethodFastKind.ActorIsFrozen:
                results[0] = ZScriptValue.FromBool(
                    receiver is { IsDestroyed: false, NativeHost: Entity ef } && !ef.IsDisposed && ef.IsFrozen());
                resultCount = 1;
                return true;
            case ZScriptNativeMethodFastKind.ActorSetAngle:
                resultCount = 0;
                if (args.Length > 2 && args[2].AsInt() != 0)
                    return false;
                if (receiver is { IsDestroyed: false, NativeHost: Entity ea } && !ea.IsDisposed && args.Length > 0)
                {
                    double rad = ZScriptMath.Normalize360(args[0].AsDouble()) * ZScriptMath.DegToRad;
                    int flags = args.Length > 1 ? args[1].AsInt() : 0;
                    if (TraceTickPurity)
                    {
                        if (!ReferenceEquals(ea, TraceSelfEntity))
                        {
                            if (TraceCaptureReason) MarkTraceImpure("ActorSetAngle:otherTarget");
                            else TraceImpure = true;
                        }
                        else if (Math.Abs(ea.AngleRadians - rad) > 1e-6)
                        {
                            if (TraceAllowVisualOrientation && ea is not Helion.World.Entities.Players.Player)
                                TraceWroteVisualOrientation = true;
                            else if (TraceCaptureReason)
                                MarkTraceImpure("ActorSetAngle:changed");
                            else
                                TraceImpure = true;
                        }
                    }
                    ea.SetInterpolatedAngle(rad, interpolate: (flags & 2) != 0);
                }
                return true;
            case ZScriptNativeMethodFastKind.ActorSetPitch:
                resultCount = 0;
                if (args.Length > 2 && args[2].AsInt() != 0)
                    return false;
                if (receiver is { IsDestroyed: false, NativeHost: Entity ep } && !ep.IsDisposed && args.Length > 0)
                {
                    double rad = -args[0].AsDouble() * ZScriptMath.DegToRad;
                    int flags = args.Length > 1 ? args[1].AsInt() : 0;
                    bool clamp = (flags & 1) != 0;
                    bool interp = (flags & 2) != 0;
                    double targetRad = clamp ? Math.Clamp(rad, -1.55, 1.55) : rad;
                    if (TraceTickPurity)
                    {
                        if (!ReferenceEquals(ep, TraceSelfEntity))
                        {
                            if (TraceCaptureReason) MarkTraceImpure("ActorSetPitch:otherTarget");
                            else TraceImpure = true;
                        }
                        else if (Math.Abs(ep.PitchRadians - targetRad) > 1e-6)
                        {
                            if (TraceAllowVisualOrientation && ep is not Helion.World.Entities.Players.Player)
                                TraceWroteVisualOrientation = true;
                            else if (TraceCaptureReason)
                                MarkTraceImpure("ActorSetPitch:changed");
                            else
                                TraceImpure = true;
                        }
                    }
                    if (ep is Helion.World.Entities.Players.Player p)
                        p.SetScriptPitch(rad, interp, clamp);
                    else
                        ep.SetInterpolatedPitch(targetRad, interp);
                }
                return true;
            case ZScriptNativeMethodFastKind.ObjectGetClassName:
                if (receiver is { NativeHost: Entity ecn } && ecn.Definition != null && WorldContext is ZScriptWorldRuntime rt)
                {
                    results[0] = ZScriptValue.FromInt(rt.GetEntityDefNameId(ecn.Definition));
                    resultCount = 1;
                    return true;
                }
                resultCount = 0;
                return false;
            case ZScriptNativeMethodFastKind.ActorTick:
                resultCount = 0;
                if (receiver is { IsDestroyed: false, NativeHost: Entity etk } && !etk.IsDisposed)
                {
                    if (TraceTickPurity)
                    {
                        if (ReferenceEquals(etk, TraceSelfEntity))
                        {
                            TraceSuperTickCalls++;
                            TraceTickPurity = false;
                            try
                            {
                                etk.TickBaseFromScript();
                            }
                            finally
                            {
                                TraceTickPurity = true;
                            }
                        }
                        else
                        {
                            TraceImpure = true;
                            etk.TickBaseFromScript();
                        }
                    }
                    else
                    {
                        etk.TickBaseFromScript();
                    }
                }
                return true;
            case ZScriptNativeMethodFastKind.ActorCheckInventory:
                if (args.Length >= 3 && args[2].AsInt() != 0)
                {
                    resultCount = 0;
                    return false;
                }
                resultCount = 1;
                if (receiver is { IsDestroyed: false, NativeHost: Entity eci } && !eci.IsDisposed && args.Length > 0)
                {
                    if (TraceTickPurity)
                    {
                        TraceReadInventory = true;
                        if (!ReferenceEquals(eci, TraceSelfEntity))
                            TraceImpure = true;
                    }
                    if (eci is not Helion.World.Entities.Players.Player && eci.ActorInventory == null && eci.ScriptInventory == null)
                    {
                        results[0] = ZScriptValue.FromBool(false);
                        return true;
                    }
                    int reqCount = args.Length > 1 ? Math.Max(1, args[1].AsInt()) : 1;
                    if (args[0].Kind == ZScriptRegKind.Int && WorldContext is ZScriptWorldRuntime rtCi)
                    {
                        results[0] = ZScriptValue.FromBool(rtCi.CountScriptInventoryByNameId(eci, (int)args[0].IntVal) >= reqCount);
                        return true;
                    }
                    string typeName = args[0].Kind == ZScriptRegKind.String
                        ? (args[0].StringVal ?? string.Empty)
                        : (args[0].Kind == ZScriptRegKind.Int ? Program.Names.GetString((int)args[0].IntVal) : args[0].AsString());
                    results[0] = ZScriptValue.FromBool(ZScriptWorldRuntime.CountScriptInventory(eci, typeName) >= reqCount);
                }
                else
                {
                    results[0] = ZScriptValue.FromBool(false);
                }
                return true;
            case ZScriptNativeMethodFastKind.ThinkerIteratorNext:
                resultCount = 1;
                results[0] = ZScriptValue.FromRef(Bindings.ZScriptNativeRegistry.ExecuteThinkerIteratorNext(this, receiver));
                return true;
            case ZScriptNativeMethodFastKind.ThinkerIteratorReinit:
                resultCount = 0;
                Bindings.ZScriptNativeRegistry.ExecuteThinkerIteratorReinit(receiver);
                return true;
            case ZScriptNativeMethodFastKind.ThinkerIteratorCountRemaining:
                resultCount = 1;
                results[0] = ZScriptValue.FromInt(Bindings.ZScriptNativeRegistry.ExecuteThinkerIteratorCountRemaining(
                    this, receiver, args.Length > 0 ? args[0].RefVal as ZScriptClass : null));
                return true;
            case ZScriptNativeMethodFastKind.BlockThingsIteratorNext:
                resultCount = 1;
                results[0] = ZScriptValue.FromBool(Bindings.ZScriptNativeRegistry.ExecuteBlockThingsIteratorNext(receiver));
                return true;
            case ZScriptNativeMethodFastKind.ActorCheckSight:
                resultCount = 1;
                if (receiver is { IsDestroyed: false, NativeHost: Entity ecsA } && !ecsA.IsDisposed &&
                    args.Length > 0 && args[0].RefVal is ZScriptObject { IsDestroyed: false, NativeHost: Entity ecsB } && !ecsB.IsDisposed)
                    results[0] = ZScriptValue.FromBool(ecsA.World.CheckLineOfSight(ecsA, ecsB));
                else
                    results[0] = ZScriptValue.FromBool(false);
                return true;
            case ZScriptNativeMethodFastKind.ActorDistance3DSquared:
                resultCount = 1;
                if (receiver is { IsDestroyed: false, NativeHost: Entity ed3sA } && !ed3sA.IsDisposed &&
                    args.Length > 0 && args[0].RefVal is ZScriptObject { IsDestroyed: false, NativeHost: Entity ed3sB } && !ed3sB.IsDisposed)
                {
                    double dx = ed3sA.Position.X - ed3sB.Position.X;
                    double dy = ed3sA.Position.Y - ed3sB.Position.Y;
                    double dz = ed3sA.Position.Z - ed3sB.Position.Z;
                    results[0] = ZScriptValue.FromFloat(dx * dx + dy * dy + dz * dz);
                }
                else
                {
                    results[0] = ZScriptValue.FromFloat(0.0);
                }
                return true;
            case ZScriptNativeMethodFastKind.ActorDistance3D:
                resultCount = 1;
                if (receiver is { IsDestroyed: false, NativeHost: Entity ed3A } && !ed3A.IsDisposed &&
                    args.Length > 0 && args[0].RefVal is ZScriptObject { IsDestroyed: false, NativeHost: Entity ed3B } && !ed3B.IsDisposed)
                    results[0] = ZScriptValue.FromFloat(ed3A.Position.Distance(ed3B.Position));
                else
                    results[0] = ZScriptValue.FromFloat(0.0);
                return true;
            case ZScriptNativeMethodFastKind.ActorDistance2D:
                resultCount = 1;
                if (receiver is { IsDestroyed: false, NativeHost: Entity ed2A } && !ed2A.IsDisposed &&
                    args.Length > 0 && args[0].RefVal is ZScriptObject { IsDestroyed: false, NativeHost: Entity ed2B } && !ed2B.IsDisposed)
                {
                    double dx = ed2A.Position.X - ed2B.Position.X;
                    double dy = ed2A.Position.Y - ed2B.Position.Y;
                    results[0] = ZScriptValue.FromFloat(Math.Sqrt(dx * dx + dy * dy));
                }
                else
                {
                    results[0] = ZScriptValue.FromFloat(0.0);
                }
                return true;
            case ZScriptNativeMethodFastKind.ActorIsFriend:
                resultCount = 1;
                if (receiver is { IsDestroyed: false, NativeHost: Entity efrA } && !efrA.IsDisposed &&
                    args.Length > 0 && args[0].RefVal is ZScriptObject { IsDestroyed: false, NativeHost: Entity efrB } && !efrB.IsDisposed)
                {
                    bool aGood = efrA.PlayerObj != null || efrA.Flags.Friendly();
                    bool bGood = efrB.PlayerObj != null || efrB.Flags.Friendly();
                    results[0] = ZScriptValue.FromBool(aGood && bGood);
                }
                else
                {
                    results[0] = ZScriptValue.FromBool(false);
                }
                return true;
            case ZScriptNativeMethodFastKind.ActorResolveState:
            case ZScriptNativeMethodFastKind.ActorFindState:
            {
                if (CurrentInvoker != null && CurrentInvoker.NativeHost is not Entity)
                {
                    resultCount = 0;
                    return false;
                }
                if (receiver is not { IsDestroyed: false, NativeHost: Entity ers } || ers.IsDisposed)
                {
                    resultCount = 0;
                    return false;
                }
                resultCount = 1;
                results[0] = ZScriptValue.Null;
                if (args.Length == 0 || (args[0].Kind == ZScriptRegKind.Ref && args[0].RefVal == null))
                    return true;
                bool isResolve = fastKind == ZScriptNativeMethodFastKind.ActorResolveState;
                if (args[0].Kind == ZScriptRegKind.Int)
                {
                    int cachedIdx = ers.Definition.ResolveStateFrameIndexByNameId(Program.Names, (int)args[0].IntVal, isResolve);
                    if (cachedIdx >= 0)
                        results[0] = ZScriptValue.FromRef(WorldStatic.Frames[cachedIdx]);
                    return true;
                }
                string label = args[0].Kind == ZScriptRegKind.String
                    ? (args[0].StringVal ?? string.Empty)
                    : args[0].AsString();
                if (string.IsNullOrEmpty(label) || (isResolve && label.Equals("None", StringComparison.OrdinalIgnoreCase)))
                    return true;
                if (isResolve && label.Equals("Null", StringComparison.OrdinalIgnoreCase))
                {
                    results[0] = ZScriptValue.FromRef(WorldStatic.Frames[Helion.Util.Constants.NullFrameIndex]);
                    return true;
                }
                if (ers.Definition.States.Labels.TryGetValue(label, out int frameIdx))
                    results[0] = ZScriptValue.FromRef(WorldStatic.Frames[frameIdx]);
                return true;
            }
            case ZScriptNativeMethodFastKind.ActorSetState:
                resultCount = 1;
                if (receiver is { IsDestroyed: false, NativeHost: Entity est } && !est.IsDisposed && args.Length > 0)
                {
                    var targetFrame = args[0].RefVal as EntityFrame;
                    bool noFunction = args.Length > 1 && args[1].AsBool();
                    results[0] = ZScriptValue.FromBool(ExecuteActorSetState(est, targetFrame, noFunction));
                }
                else
                {
                    results[0] = ZScriptValue.FromBool(false);
                }
                return true;
            case ZScriptNativeMethodFastKind.ActorGetAge:
                resultCount = 1;
                results[0] = ZScriptValue.FromInt(receiver is { IsDestroyed: false, NativeHost: Entity eage } && !eage.IsDisposed ? eage.GetScriptAge() : 0);
                return true;
            case ZScriptNativeMethodFastKind.ActorCheckNoDelay:
                resultCount = 1;
                results[0] = ZScriptValue.FromBool(true);
                return true;
            case ZScriptNativeMethodFastKind.ActorFadeOut:
                resultCount = 0;
                if (receiver is { IsDestroyed: false, NativeHost: Entity efo } && !efo.IsDisposed)
                {
                    double step = args.Length > 0 ? args[0].AsDouble() : 0.1;
                    int flags = args.Length > 1 ? args[1].AsInt() : 1;
                    EntityActionFunctions.ApplyFadeOut(efo, step, flags);
                }
                return true;
            case ZScriptNativeMethodFastKind.ActorSetOriginOffset:
                resultCount = 0;
                if (receiver is { IsDestroyed: false, NativeHost: Entity eso } && !eso.IsDisposed && args.Length >= 3)
                {
                    double dx = args[0].AsDouble();
                    double dy = args[1].AsDouble();
                    double dz = args[2].AsDouble();
                    bool moving = args.Length > 3 && args[3].AsBool();
                    if (TraceTickPurity)
                    {
                        TraceReadPosition = true;
                        if (!ReferenceEquals(eso, TraceSelfEntity) || Math.Abs(dx) > 1e-6 || Math.Abs(dy) > 1e-6 || Math.Abs(dz) > 1e-6)
                        {
                            if (TraceCaptureReason) MarkTraceImpure("ActorSetOriginOffset:moved");
                            else TraceImpure = true;
                        }
                    }
                    if (dx == 0.0 && dy == 0.0 && dz == 0.0)
                    {
                        if (!moving) eso.PrevPosition = eso.Position;
                        return true;
                    }
                    FastSetOrigin(eso, new Helion.Geometry.Vectors.Vec3D(eso.Position.X + dx, eso.Position.Y + dy, eso.Position.Z + dz), moving);
                }
                return true;
            case ZScriptNativeMethodFastKind.ActorSetOrigin:
                resultCount = 0;
                if (receiver is { IsDestroyed: false, NativeHost: Entity esor } && !esor.IsDisposed && args.Length > 0 && args[0].RefVal is ZScriptVec3 vOrigin)
                {
                    bool moving = args.Length > 1 && args[1].AsBool();
                    var targetPos = vOrigin.ToVec3D();
                    if (TraceTickPurity)
                    {
                        bool samePos = esor.Position == targetPos && (moving || esor.PrevPosition == targetPos);
                        if (!samePos)
                        {
                            if (TraceCaptureReason) MarkTraceImpure("SetOrigin:moved");
                            else TraceImpure = true;
                        }
                        else
                        {
                            TraceReadPosition = true;
                            if (!ReferenceEquals(esor, TraceSelfEntity))
                            {
                                if (esor.IsPlayer ||
                                    (TraceWatchedChild != null && !ReferenceEquals(TraceWatchedChild, esor)) ||
                                    (esor.ScriptTickQuiescentWatcher != null && !ReferenceEquals(esor.ScriptTickQuiescentWatcher, TraceSelfEntity)))
                                {
                                    if (TraceCaptureReason) MarkTraceImpure("SetOrigin:multiChild");
                                    else TraceImpure = true;
                                }
                                else
                                {
                                    TraceWatchedChild = esor;
                                }
                            }
                        }
                    }
                    FastSetOrigin(esor, targetPos, moving);
                }
                return true;
            case ZScriptNativeMethodFastKind.LevelIsFrozen:
                resultCount = 1;
                results[0] = ZScriptValue.FromBool((WorldContext as ZScriptWorldRuntime)?.GlobalFreeze ?? false);
                return true;
            case ZScriptNativeMethodFastKind.ActorSetScale:
                resultCount = 0;
                if (receiver is { IsDestroyed: false, NativeHost: Entity essc } && !essc.IsDisposed && args.Length > 0)
                {
                    double sx = args[0].AsDouble();
                    double sy = args.Length > 1 ? args[1].AsDouble() : 0.0;
                    if (sy == 0.0) sy = sx;
                    if (TraceTickPurity && (!ReferenceEquals(essc, TraceSelfEntity) || Math.Abs(essc.Scale.X - sx) > 1e-6 || Math.Abs(essc.Scale.Y - sy) > 1e-6))
                    {
                        if (TraceCaptureReason) MarkTraceImpure("A_SetScale:changed");
                        else TraceImpure = true;
                    }
                    essc.Scale = new Helion.Geometry.Vectors.Vec2D(sx, sy);
                }
                return true;
            case ZScriptNativeMethodFastKind.ActorSetShade:
                resultCount = 0;
                if (receiver is { IsDestroyed: false, NativeHost: Entity eshd } && !eshd.IsDisposed && args.Length > 0)
                {
                    eshd.ScriptShadeColor = unchecked((uint)args[0].AsInt());
                    eshd.HasStencilColor = true;
                }
                return true;
            case ZScriptNativeMethodFastKind.ActorSetRoll:
                resultCount = 0;
                if (args.Length > 2 && args[2].AsInt() != 0)
                    return false;
                if (receiver is { IsDestroyed: false, NativeHost: Entity esrl } && !esrl.IsDisposed && args.Length > 0)
                {
                    double rad = args[0].AsDouble() * ZScriptMath.DegToRad;
                    int flags = args.Length > 1 ? args[1].AsInt() : 0;
                    if (TraceTickPurity)
                    {
                        if (!ReferenceEquals(esrl, TraceSelfEntity))
                        {
                            if (TraceCaptureReason) MarkTraceImpure("ActorSetRoll:otherTarget");
                            else TraceImpure = true;
                        }
                        else if (Math.Abs(esrl.RollRadians - rad) > 1e-6)
                        {
                            if (TraceAllowVisualOrientation && esrl is not Helion.World.Entities.Players.Player)
                                TraceWroteVisualOrientation = true;
                            else if (TraceCaptureReason)
                                MarkTraceImpure("ActorSetRoll:changed");
                            else
                                TraceImpure = true;
                        }
                    }
                    esrl.SetInterpolatedRoll(rad, interpolate: (flags & 2) != 0);
                }
                return true;
            case ZScriptNativeMethodFastKind.ActorGetSpriteIndex:
                resultCount = 1;
                if (args.Length > 0 && WorldContext is ZScriptWorldRuntime rtSpr)
                {
                    if (args[0].Kind == ZScriptRegKind.Int)
                    {
                        results[0] = ZScriptValue.FromInt(rtSpr.GetSpriteIndexByNameId((int)args[0].IntVal));
                        return true;
                    }
                    string sName = args[0].Kind == ZScriptRegKind.String ? (args[0].StringVal ?? string.Empty) : args[0].AsString();
                    results[0] = ZScriptValue.FromInt(!string.IsNullOrEmpty(sName)
                        ? rtSpr.World.ArchiveCollection.EntityFrameTable.GetSpriteIndex(sName)
                        : -1);
                    return true;
                }
                results[0] = ZScriptValue.FromInt(-1);
                return true;
            case ZScriptNativeMethodFastKind.CVarFindCVar:
                resultCount = 1;
                if (args.Length > 0 && WorldContext is ZScriptWorldRuntime rtCv)
                {
                    if (args[0].Kind == ZScriptRegKind.Int)
                    {
                        var wrapper = rtCv.FindCVarWrapperByNameId((int)args[0].IntVal, null, out var foundCv);
                        if (TraceTickPurity)
                            RecordTraceCVarRead(foundCv);
                        results[0] = ZScriptValue.FromRef(wrapper);
                        return true;
                    }
                    string cName = args[0].Kind == ZScriptRegKind.String ? (args[0].StringVal ?? string.Empty) : args[0].AsString();
                    var strWrapper = rtCv.FindCVarWrapperByName(cName, out var foundStrCv);
                    if (TraceTickPurity)
                        RecordTraceCVarRead(foundStrCv);
                    results[0] = ZScriptValue.FromRef(strWrapper);
                    return true;
                }
                if (TraceTickPurity)
                    RecordTraceCVarRead(null);
                results[0] = ZScriptValue.Null;
                return true;
            case ZScriptNativeMethodFastKind.CVarGetBool:
                resultCount = 1;
                {
                    var cv = receiver?.NativeHost as ZScriptCVar;
                    if (TraceTickPurity && cv != null) RecordTraceCVarRead(cv);
                    results[0] = ZScriptValue.FromBool(cv?.BoolValue ?? false);
                }
                return true;
            case ZScriptNativeMethodFastKind.CVarGetInt:
                resultCount = 1;
                {
                    var cv = receiver?.NativeHost as ZScriptCVar;
                    if (TraceTickPurity && cv != null) RecordTraceCVarRead(cv);
                    results[0] = ZScriptValue.FromInt(cv?.IntValue ?? 0);
                }
                return true;
            case ZScriptNativeMethodFastKind.CVarGetFloat:
                resultCount = 1;
                {
                    var cv = receiver?.NativeHost as ZScriptCVar;
                    if (TraceTickPurity && cv != null) RecordTraceCVarRead(cv);
                    results[0] = ZScriptValue.FromFloat(cv?.FloatValue ?? 0.0);
                }
                return true;
            case ZScriptNativeMethodFastKind.ActorVec2Angle:
                resultCount = 1;
                {
                    if (TraceTickPurity)
                        TraceReadPosition = true;
                    double len = args.Length > 0 ? args[0].AsDouble() : 0.0;
                    double angRad = (args.Length > 1 ? args[1].AsDouble() : 0.0) * ZScriptMath.DegToRad;
                    Entity? ev2a = receiver is { IsDestroyed: false, NativeHost: Entity eTmp } && !eTmp.IsDisposed ? eTmp : null;
                    double ox = ev2a != null ? ev2a.Position.X : 0.0;
                    double oy = ev2a != null ? ev2a.Position.Y : 0.0;
                    results[0] = ZScriptValue.FromRef(new ZScriptVec2(ox + Math.Cos(angRad) * len, oy + Math.Sin(angRad) * len));
                }
                return true;
            case ZScriptNativeMethodFastKind.ActorCountInv:
                if (args.Length >= 2 && args[1].AsInt() != 0)
                {
                    resultCount = 0;
                    return false;
                }
                resultCount = 1;
                if (receiver is { IsDestroyed: false, NativeHost: Entity ecinv } && !ecinv.IsDisposed && args.Length > 0)
                {
                    if (TraceTickPurity)
                    {
                        TraceReadInventory = true;
                        if (!ReferenceEquals(ecinv, TraceSelfEntity))
                            TraceImpure = true;
                    }
                    if (ecinv is not Helion.World.Entities.Players.Player && ecinv.ActorInventory == null && ecinv.ScriptInventory == null)
                    {
                        results[0] = ZScriptValue.Zero;
                        return true;
                    }
                    if (args[0].Kind == ZScriptRegKind.Int && WorldContext is ZScriptWorldRuntime rtCinv)
                    {
                        results[0] = ZScriptValue.FromInt(rtCinv.CountScriptInventoryByNameId(ecinv, (int)args[0].IntVal));
                        return true;
                    }
                    string typeName = args[0].Kind == ZScriptRegKind.String
                        ? (args[0].StringVal ?? string.Empty)
                        : (args[0].Kind == ZScriptRegKind.Int ? Program.Names.GetString((int)args[0].IntVal) : args[0].AsString());
                    results[0] = ZScriptValue.FromInt(ZScriptWorldRuntime.CountScriptInventory(ecinv, typeName));
                }
                else
                {
                    results[0] = ZScriptValue.Zero;
                }
                return true;
            case ZScriptNativeMethodFastKind.ObjectRandom:
                resultCount = 1;
                {
                    int lo = args.Length > 0 ? args[0].AsInt() : 0;
                    int hi = args.Length > 1 ? args[1].AsInt() : 255;
                    if (hi < lo) (lo, hi) = (hi, lo);
                    int r = (WorldContext as ZScriptWorldRuntime)?.World.Random.NextByte() ?? Random.Shared.Next(0, 256);
                    int range = hi - lo + 1;
                    results[0] = ZScriptValue.FromInt(range > 0 ? lo + (r % range) : lo);
                }
                return true;
            case ZScriptNativeMethodFastKind.ObjectFRandom:
                resultCount = 1;
                {
                    double lo = args.Length > 0 ? args[0].AsDouble() : 0.0;
                    double hi = args.Length > 1 ? args[1].AsDouble() : 1.0;
                    double t = ((WorldContext as ZScriptWorldRuntime)?.World.Random.NextByte() ?? Random.Shared.Next(0, 256)) / 255.0;
                    results[0] = ZScriptValue.FromFloat(lo + (hi - lo) * t);
                }
                return true;
            case ZScriptNativeMethodFastKind.EventHandlerFind:
                resultCount = 1;
                if (WorldContext is ZScriptWorldRuntime rtEv && args.Length > 0)
                {
                    string clsName = args[0].RefVal is ZScriptClass cEv
                        ? cEv.Name
                        : (args[0].Kind == ZScriptRegKind.String
                            ? (args[0].StringVal ?? string.Empty)
                            : (args[0].Kind == ZScriptRegKind.Int ? Program.Names.GetString((int)args[0].IntVal) : args[0].AsString()));
                    results[0] = ZScriptValue.FromRef(rtEv.Events.FindHandler(clsName));
                }
                else
                {
                    results[0] = ZScriptValue.Null;
                }
                return true;
            case ZScriptNativeMethodFastKind.ActorChase:
                resultCount = 0;
                if (receiver is { IsDestroyed: false, NativeHost: Entity eChase } && !eChase.IsDisposed)
                {
                    if (args.Length == 0)
                    {
                        EntityActionFunctions.A_Chase(eChase);
                    }
                    else
                    {
                        int? meleeState = ResolveChaseStateArgFast(eChase, args[0], eChase.Definition.MeleeState);
                        int? missileState = args.Length > 1
                            ? ResolveChaseStateArgFast(eChase, args[1], eChase.Definition.MissileState)
                            : eChase.Definition.MissileState;
                        int flags = args.Length > 2 ? args[2].AsInt() : 0;
                        EntityActionFunctions.A_Chase(eChase, meleeState, missileState, flags);
                    }
                }
                return true;
            case ZScriptNativeMethodFastKind.ActorWander:
                resultCount = 0;
                if (receiver is { IsDestroyed: false, NativeHost: Entity eWander } && !eWander.IsDisposed)
                    EntityActionFunctions.A_Wander(eWander, args.Length > 0 ? args[0].AsInt() : 0);
                return true;
            case ZScriptNativeMethodFastKind.ActorFaceTarget:
                resultCount = 0;
                if (receiver is { IsDestroyed: false, NativeHost: Entity eFace } && !eFace.IsDisposed)
                {
                    double maxTurn = args.Length > 0 ? args[0].AsDouble() * ZScriptMath.DegToRad : 0.0;
                    double maxPitch = args.Length > 1 ? args[1].AsDouble() * ZScriptMath.DegToRad : 270.0 * ZScriptMath.DegToRad;
                    double angOfs = args.Length > 2 ? args[2].AsDouble() * ZScriptMath.DegToRad : 0.0;
                    double pitchOfs = args.Length > 3 ? -args[3].AsDouble() * ZScriptMath.DegToRad : 0.0;
                    EntityActionFunctions.FaceTarget(eFace, maxTurn, maxPitch, angOfs, pitchOfs);
                }
                return true;
            case ZScriptNativeMethodFastKind.ClassMetaGetClassName:
                resultCount = 1;
                if (args.Length > 0 && args[0].RefVal is ZScriptClass cmCls)
                {
                    int nameId = cmCls.CachedNameId;
                    if (nameId == 0)
                    {
                        nameId = Program.Names.Intern(cmCls.Name);
                        cmCls.CachedNameId = nameId;
                    }
                    results[0] = ZScriptValue.FromInt(nameId);
                }
                else
                {
                    results[0] = ZScriptValue.FromInt(Program.Names.Intern(string.Empty));
                }
                return true;
            case ZScriptNativeMethodFastKind.ObjectRotateVector:
                resultCount = 1;
                if (args.Length >= 2 && args[0].RefVal is ZScriptVec2 rv)
                {
                    double rad = args[1].AsDouble() * ZScriptMath.DegToRad;
                    double c = Math.Cos(rad), s = Math.Sin(rad);
                    results[0] = ZScriptValue.FromRef(new ZScriptVec2(rv.X * c - rv.Y * s, rv.X * s + rv.Y * c));
                }
                else
                {
                    results[0] = ZScriptValue.FromRef(new ZScriptVec2());
                }
                return true;
            case ZScriptNativeMethodFastKind.ObjectRandomPick:
                resultCount = 1;
                results[0] = args.Length > 0 ? args[Random.Shared.Next(args.Length)] : ZScriptValue.Zero;
                return true;
            case ZScriptNativeMethodFastKind.ActorAimTarget:
                resultCount = 1;
                if (WorldContext is ZScriptWorldRuntime rtAim && receiver is { IsDestroyed: false, NativeHost: Entity eAim } && !eAim.IsDisposed)
                {
                    var hit = Bindings.ZScriptNativeRegistry.FindAimTarget(eAim, 2048.0);
                    results[0] = hit != null ? ZScriptValue.FromRef(rtAim.GetOrWrapEntity(hit)) : ZScriptValue.Null;
                }
                else
                {
                    results[0] = ZScriptValue.Null;
                }
                return true;
            case ZScriptNativeMethodFastKind.ActorCopyBloodColor:
                resultCount = 0;
                if (receiver is { IsDestroyed: false, NativeHost: Entity dstBc } && !dstBc.IsDisposed &&
                    args.Length > 0 && args[0].RefVal is ZScriptObject { IsDestroyed: false, NativeHost: Entity srcBc } && !srcBc.IsDisposed)
                {
                    dstBc.Properties.BloodColor = srcBc.Properties.BloodColor;
                    dstBc.Properties.BloodPaletteColor = srcBc.Properties.BloodPaletteColor;
                    dstBc.Properties.ColormapIndex = srcBc.Properties.ColormapIndex;
                }
                return true;
            case ZScriptNativeMethodFastKind.ActorAddZ:
                resultCount = 0;
                if (receiver is { IsDestroyed: false, NativeHost: Entity eaz } && !eaz.IsDisposed && args.Length > 0)
                {
                    double dz = args[0].AsDouble();
                    if (TraceTickPurity && (!ReferenceEquals(eaz, TraceSelfEntity) || dz != 0.0))
                        TraceImpure = true;
                    eaz.Position.Z += dz;
                    bool moving = args.Length <= 1 || args[1].AsBool();
                    if (!moving)
                        eaz.PrevPosition.Z = eaz.Position.Z;
                }
                return true;
            case ZScriptNativeMethodFastKind.ActorReturnFalse:
                resultCount = 1;
                results[0] = ZScriptValue.FromBool(false);
                return true;
            case ZScriptNativeMethodFastKind.ActorVec3Offset:
                resultCount = 1;
                {
                    Entity? ev3o = receiver is { IsDestroyed: false, NativeHost: Entity eTmp } && !eTmp.IsDisposed ? eTmp : null;
                    double dx = args.Length > 0 ? args[0].AsDouble() : 0.0;
                    double dy = args.Length > 1 ? args[1].AsDouble() : 0.0;
                    double dz = args.Length > 2 ? args[2].AsDouble() : 0.0;
                    results[0] = ZScriptValue.FromRef(ev3o != null
                        ? new ZScriptVec3(ev3o.Position.X + dx, ev3o.Position.Y + dy, ev3o.Position.Z + dz)
                        : new ZScriptVec3(dx, dy, dz));
                }
                return true;
            case ZScriptNativeMethodFastKind.LevelSpawnParticle:
                resultCount = 0;
                if (WorldContext is ZScriptWorldRuntime rtSp && args.Length > 0 && args[0].RefVal is ZScriptObject spObj)
                    rtSp.FastSpawnParticle(spObj);
                return true;
            case ZScriptNativeMethodFastKind.TexManCheckForTexture:
                resultCount = 1;
                if (WorldContext is ZScriptWorldRuntime rtTex)
                {
                    string texName = args.Length > 0 ? args[0].AsString() : string.Empty;
                    results[0] = ZScriptValue.FromRef(rtTex.ResolveTextureIdFast(texName));
                }
                else
                {
                    results[0] = ZScriptValue.Null;
                }
                return true;
            default:
                resultCount = 0;
                return false;
        }
    }

    private static void FastSetOrigin(Entity e, in Helion.Geometry.Vectors.Vec3D newPos, bool moving)
    {
        if (e.Position == newPos)
        {
            if (!moving) e.PrevPosition = e.Position;
            return;
        }

        e.World.PhysicsManager.SetOriginFast(e, newPos, moving);
    }

    private int ExecuteStringMethod(string str, byte methodId, ReadOnlySpan<ZScriptValue> args, Span<ZScriptValue> results)
    {
        switch (methodId)
        {
            case StrLength: results[0] = ZScriptValue.FromInt(str.Length); return 1;
            case StrCodePointCount:
            {
                int cpCount = 0;
                foreach (var _ in str.EnumerateRunes())
                    cpCount++;
                results[0] = ZScriptValue.FromInt(cpCount);
                return 1;
            }
            case StrMid:
            {
                int pos = args.Length > 0 ? Math.Clamp(args[0].AsInt(), 0, str.Length) : 0;
                int len = args.Length > 1 ? Math.Clamp(args[1].AsInt(), 0, str.Length - pos) : str.Length - pos;
                results[0] = ZScriptValue.FromString(str.Substring(pos, len));
                return 1;
            }
            case StrLeft:
            {
                int len = args.Length > 0 ? Math.Clamp(args[0].AsInt(), 0, str.Length) : 0;
                if (len == 0)
                {
                    results[0] = ZScriptValue.FromString(string.Empty);
                    return 1;
                }
                if (len >= str.Length)
                {
                    results[0] = ZScriptValue.FromString(str);
                    return 1;
                }
                int slot = (System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(str) ^ (len * 31)) & 63;
                ref var entry = ref m_strLeftCache[slot];
                if (ReferenceEquals(entry.Src, str) && entry.Len == len && entry.Result != null)
                {
                    results[0] = ZScriptValue.FromString(entry.Result);
                    return 1;
                }
                string sub = str[..len];
                entry = (str, len, sub);
                results[0] = ZScriptValue.FromString(sub);
                return 1;
            }
            case StrRight:
            {
                int len = args.Length > 0 ? Math.Clamp(args[0].AsInt(), 0, str.Length) : 0;
                results[0] = ZScriptValue.FromString(str[(str.Length - len)..]);
                return 1;
            }
            case StrIndexOf:
            {
                string sub = args.Length > 0 ? args[0].AsString() : string.Empty;
                int start = args.Length > 1 ? Math.Clamp(args[1].AsInt(), 0, str.Length) : 0;
                results[0] = ZScriptValue.FromInt(str.IndexOf(sub, start, StringComparison.Ordinal));
                return 1;
            }
            case StrLastIndexOf:
            {
                string sub = args.Length > 0 ? args[0].AsString() : string.Empty;
                int end = args.Length > 1 ? Math.Clamp(args[1].AsInt(), 0, str.Length) : str.Length;
                if (end <= 0 || str.Length == 0)
                {
                    results[0] = ZScriptValue.FromInt(sub.Length == 0 ? 0 : -1);
                    return 1;
                }
                int searchFrom = Math.Min(end, str.Length) - 1;
                results[0] = ZScriptValue.FromInt(str.LastIndexOf(sub, searchFrom, StringComparison.Ordinal));
                return 1;
            }
            case StrToUpper: results[0] = ZScriptValue.FromString(str.ToUpperInvariant()); return 1;
            case StrToLower: results[0] = ZScriptValue.FromString(str.ToLowerInvariant()); return 1;
            case StrReplace:
            {
                if (args.Length >= 2)
                {
                    string oldVal = args[0].AsString();
                    results[0] = ZScriptValue.FromString(oldVal.Length > 0
                        ? str.Replace(oldVal, args[1].AsString(), StringComparison.Ordinal)
                        : str);
                }
                else
                {
                    results[0] = ZScriptValue.FromString(str);
                }
                return 1;
            }
            case StrByteAt:
            {
                int idx = args.Length > 0 ? args[0].AsInt() : 0;
                results[0] = ZScriptValue.FromInt((uint)idx < (uint)str.Length ? str[idx] : 0);
                return 1;
            }
            case StrCharAt:
            {
                int idx = args.Length > 0 ? args[0].AsInt() : 0;
                results[0] = ZScriptValue.FromString((uint)idx < (uint)str.Length ? str.Substring(idx, 1) : string.Empty);
                return 1;
            }
            case StrCharCodeAt:
            {
                int idx = args.Length > 0 ? args[0].AsInt() : 0;
                if ((uint)idx < (uint)str.Length)
                {
                    int cp = char.IsHighSurrogate(str[idx]) && idx + 1 < str.Length && char.IsLowSurrogate(str[idx + 1])
                        ? char.ConvertToUtf32(str[idx], str[idx + 1])
                        : str[idx];
                    results[0] = ZScriptValue.FromInt(cp);
                }
                else
                {
                    results[0] = ZScriptValue.Zero;
                }
                return 1;
            }
            case StrGetNextCodePoint:
            {
                int pos = args.Length > 0 ? args[0].AsInt() : 0;
                if ((uint)pos < (uint)str.Length)
                {
                    if (char.IsHighSurrogate(str[pos]) && pos + 1 < str.Length && char.IsLowSurrogate(str[pos + 1]))
                    {
                        results[0] = ZScriptValue.FromInt(char.ConvertToUtf32(str[pos], str[pos + 1]));
                        results[1] = ZScriptValue.FromInt(pos + 2);
                    }
                    else
                    {
                        results[0] = ZScriptValue.FromInt(str[pos]);
                        results[1] = ZScriptValue.FromInt(pos + 1);
                    }
                }
                else
                {
                    results[0] = ZScriptValue.Zero;
                    results[1] = ZScriptValue.FromInt(pos);
                }
                return 2;
            }
            case StrToInt:
            {
                int numBase = args.Length > 0 ? args[0].AsInt() : 10;
                results[0] = ZScriptValue.FromInt(ParseZScriptInt(str, numBase));
                return 1;
            }
            case StrToDouble:
                results[0] = ZScriptValue.FromFloat(double.TryParse(str.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double dv) ? dv : 0.0);
                return 1;
            case StrFormat:
                results[0] = ZScriptValue.FromString(FormatZScriptString(args.Length > 0 ? args[0].AsString() : string.Empty, args.Length > 1 ? args[1..] : ReadOnlySpan<ZScriptValue>.Empty));
                return 1;
            case StrAppendFormat:
            {
                string fmt = args.Length > 0 ? args[0].AsString() : string.Empty;
                string suffix = FormatZScriptString(fmt, args.Length > 1 ? args[1..] : ReadOnlySpan<ZScriptValue>.Empty);
                results[0] = ZScriptValue.FromString(str + suffix);
                return 1;
            }
            case StrAppendCharacter:
            {
                int cp = args.Length > 0 ? args[0].AsInt() : 0;
                string ch = cp > 0 && cp <= 0x10FFFF ? char.ConvertFromUtf32(cp) : string.Empty;
                results[0] = ZScriptValue.FromString(str + ch);
                return 1;
            }
            case StrTruncate:
            {
                int newLen = args.Length > 0 ? Math.Clamp(args[0].AsInt(), 0, str.Length) : 0;
                results[0] = ZScriptValue.FromString(str[..newLen]);
                return 1;
            }
            case StrDeleteLastCharacter:
            {
                results[0] = ZScriptValue.FromString(str.Length > 0 ? str[..^1] : str);
                return 1;
            }
            case StrRemove:
            {
                int pos = args.Length > 0 ? Math.Clamp(args[0].AsInt(), 0, str.Length) : 0;
                int len = args.Length > 1 ? Math.Clamp(args[1].AsInt(), 0, str.Length - pos) : str.Length - pos;
                results[0] = ZScriptValue.FromString(str.Remove(pos, len));
                return 1;
            }
            case StrStripLeft:
            {
                string chars = args.Length > 0 ? args[0].AsString() : " \t\r\n";
                results[0] = ZScriptValue.FromString(chars.Length > 0 ? str.TrimStart(chars.ToCharArray()) : str.TrimStart());
                return 1;
            }
            case StrStripRight:
            {
                string chars = args.Length > 0 ? args[0].AsString() : " \t\r\n";
                results[0] = ZScriptValue.FromString(chars.Length > 0 ? str.TrimEnd(chars.ToCharArray()) : str.TrimEnd());
                return 1;
            }
            case StrStripLeftRight:
            {
                string chars = args.Length > 0 ? args[0].AsString() : " \t\r\n";
                results[0] = ZScriptValue.FromString(chars.Length > 0 ? str.Trim(chars.ToCharArray()) : str.Trim());
                return 1;
            }
            case StrSplit:
            {
                if (args.Length >= 2 && args[0].RefVal is ZScriptArray outArr)
                {
                    string sep = args[1].AsString();
                    bool keepEmpty = args.Length < 3 || args[2].AsInt() != 0;
                    outArr.Clear();
                    if (sep.Length == 0)
                    {
                        if (str.Length > 0 || keepEmpty)
                            outArr.Push(ZScriptValue.FromString(str));
                    }
                    else
                    {
                        var opts = keepEmpty ? StringSplitOptions.None : StringSplitOptions.RemoveEmptyEntries;
                        string[] parts = str.Split(sep, opts);
                        for (int i = 0; i < parts.Length; i++)
                            outArr.Push(ZScriptValue.FromString(parts[i]));
                    }
                }
                return 0;
            }
            case StrFilter:
            {
                var sb = new System.Text.StringBuilder(str.Length);
                for (int i = 0; i < str.Length; i++)
                {
                    if (str[i] == '\\' && i + 1 < str.Length)
                    {
                        char next = str[++i];
                        switch (next)
                        {
                            case 'n': sb.Append('\n'); break;
                            case 'r': sb.Append('\r'); break;
                            case 't': sb.Append('\t'); break;
                            case 'c': case 'C': sb.Append('\x1c'); break;
                            case '\\': sb.Append('\\'); break;
                            default: sb.Append(next); break;
                        }
                    }
                    else
                    {
                        sb.Append(str[i]);
                    }
                }
                results[0] = ZScriptValue.FromString(sb.ToString());
                return 1;
            }
            case StrCompareNoCase:
            {
                string other = args.Length > 0 ? args[0].AsString() : string.Empty;
                results[0] = ZScriptValue.FromInt(string.Compare(str, other, StringComparison.OrdinalIgnoreCase));
                return 1;
            }
            default:
                return 0;
        }
    }

    private static long ParseZScriptInt(string str, int numBase)
    {
        ReadOnlySpan<char> s = str.AsSpan().Trim();
        if (s.IsEmpty) return 0;
        bool neg = false;
        if (s[0] == '-') { neg = true; s = s[1..]; }
        else if (s[0] == '+') { s = s[1..]; }

        if (numBase == 0)
        {
            if (s.Length >= 2 && s[0] == '0' && (s[1] == 'x' || s[1] == 'X')) { numBase = 16; s = s[2..]; }
            else if (s.Length >= 2 && s[0] == '0' && (s[1] == 'b' || s[1] == 'B')) { numBase = 2; s = s[2..]; }
            else if (s.Length >= 1 && s[0] == '0') { numBase = 8; }
            else { numBase = 10; }
        }
        else if (numBase == 16 && s.Length >= 2 && s[0] == '0' && (s[1] == 'x' || s[1] == 'X'))
        {
            s = s[2..];
        }
        else if (numBase == 2 && s.Length >= 2 && s[0] == '0' && (s[1] == 'b' || s[1] == 'B'))
        {
            s = s[2..];
        }

        if (numBase < 2 || numBase > 36) numBase = 10;
        long acc = 0;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            int d = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= 'a' and <= 'z' => c - 'a' + 10,
                >= 'A' and <= 'Z' => c - 'A' + 10,
                _ => -1
            };
            if (d < 0 || d >= numBase) break;
            acc = acc * numBase + d;
        }
        return neg ? -acc : acc;
    }

    public static string FormatZScriptString(string format, ReadOnlySpan<ZScriptValue> args)
    {
        var sb = new System.Text.StringBuilder(format.Length + 16);
        int argIdx = 0;
        for (int i = 0; i < format.Length; i++)
        {
            if (format[i] != '%' || i + 1 >= format.Length)
            {
                sb.Append(format[i]);
                continue;
            }

            if (format[i + 1] == '%')
            {
                sb.Append('%');
                i++;
                continue;
            }

            int j = i + 1;
            bool leftAlign = false, forceSign = false, spaceSign = false, altForm = false, zeroPad = false;
            while (j < format.Length)
            {
                char f = format[j];
                if (f == '-') { leftAlign = true; j++; }
                else if (f == '+') { forceSign = true; j++; }
                else if (f == ' ') { spaceSign = true; j++; }
                else if (f == '#') { altForm = true; j++; }
                else if (f == '0') { zeroPad = true; j++; }
                else break;
            }

            int width = 0;
            if (j < format.Length && format[j] == '*')
            {
                j++;
                if (argIdx < args.Length)
                {
                    width = args[argIdx++].AsInt();
                    if (width < 0) { leftAlign = true; width = -width; }
                }
            }
            else
            {
                while (j < format.Length && format[j] >= '0' && format[j] <= '9')
                    width = width * 10 + (format[j++] - '0');
            }

            int precision = -1;
            if (j < format.Length && format[j] == '.')
            {
                j++;
                precision = 0;
                if (j < format.Length && format[j] == '*')
                {
                    j++;
                    if (argIdx < args.Length)
                        precision = args[argIdx++].AsInt();
                }
                else
                {
                    while (j < format.Length && format[j] >= '0' && format[j] <= '9')
                        precision = precision * 10 + (format[j++] - '0');
                }
            }

            // Skip optional length modifiers (l, ll, h, hh, z)
            while (j < format.Length && format[j] is 'l' or 'h' or 'z' or 'j' or 't')
                j++;

            if (j >= format.Length)
            {
                sb.Append(format[i]);
                continue;
            }

            char spec = format[j];
            i = j;
            if (argIdx >= args.Length)
                continue;

            var val = args[argIdx++];
            string prefix = string.Empty;
            string body;
            bool isNumeric = true;

            switch (spec)
            {
                case 'd':
                case 'i':
                {
                    long v = val.AsLong();
                    if (v < 0) { prefix = "-"; body = (-v).ToString(CultureInfo.InvariantCulture); }
                    else
                    {
                        if (forceSign) prefix = "+";
                        else if (spaceSign) prefix = " ";
                        body = v.ToString(CultureInfo.InvariantCulture);
                    }
                    if (precision >= 0)
                    {
                        zeroPad = false;
                        if (precision == 0 && v == 0) body = string.Empty;
                        else if (body.Length < precision) body = body.PadLeft(precision, '0');
                    }
                    break;
                }
                case 'u':
                {
                    ulong v = unchecked((uint)val.AsInt());
                    body = v.ToString(CultureInfo.InvariantCulture);
                    if (precision >= 0)
                    {
                        zeroPad = false;
                        if (precision == 0 && v == 0) body = string.Empty;
                        else if (body.Length < precision) body = body.PadLeft(precision, '0');
                    }
                    break;
                }
                case 'o':
                {
                    uint v = unchecked((uint)val.AsInt());
                    body = Convert.ToString(v, 8);
                    if (altForm && v != 0) prefix = "0";
                    if (precision >= 0)
                    {
                        zeroPad = false;
                        if (body.Length < precision) body = body.PadLeft(precision, '0');
                    }
                    break;
                }
                case 'x':
                case 'X':
                {
                    uint v = unchecked((uint)val.AsInt());
                    body = v.ToString(spec == 'x' ? "x" : "X", CultureInfo.InvariantCulture);
                    if (altForm && v != 0) prefix = spec == 'x' ? "0x" : "0X";
                    if (precision >= 0)
                    {
                        zeroPad = false;
                        if (precision == 0 && v == 0) body = string.Empty;
                        else if (body.Length < precision) body = body.PadLeft(precision, '0');
                    }
                    break;
                }
                case 'f':
                case 'F':
                case 'e':
                case 'E':
                case 'g':
                case 'G':
                {
                    double dv = val.AsDouble();
                    if (double.IsNegative(dv) && !double.IsNaN(dv)) { prefix = "-"; dv = -dv; }
                    else if (forceSign) prefix = "+";
                    else if (spaceSign) prefix = " ";
                    int p = precision >= 0 ? precision : 6;
                    string fmtStr = spec switch
                    {
                        'f' or 'F' => "F" + p.ToString(CultureInfo.InvariantCulture),
                        'e' => "e" + p.ToString(CultureInfo.InvariantCulture),
                        'E' => "E" + p.ToString(CultureInfo.InvariantCulture),
                        'g' => precision >= 0 ? "g" + Math.Max(1, p).ToString(CultureInfo.InvariantCulture) : "G",
                        _ => precision >= 0 ? "G" + Math.Max(1, p).ToString(CultureInfo.InvariantCulture) : "G"
                    };
                    body = dv.ToString(fmtStr, CultureInfo.InvariantCulture);
                    break;
                }
                case 's':
                {
                    isNumeric = false;
                    body = val.AsString();
                    if (precision >= 0 && body.Length > precision)
                        body = body[..precision];
                    break;
                }
                case 'c':
                {
                    isNumeric = false;
                    body = ((char)val.AsInt()).ToString();
                    break;
                }
                case 'p':
                {
                    isNumeric = false;
                    body = val.RefVal != null ? $"0x{RuntimeHelpers.GetHashCode(val.RefVal):x}" : "0x0";
                    break;
                }
                default:
                    isNumeric = false;
                    body = val.AsString();
                    break;
            }

            int totalLen = prefix.Length + body.Length;
            int pad = Math.Max(0, width - totalLen);
            if (pad == 0)
            {
                sb.Append(prefix).Append(body);
            }
            else if (leftAlign)
            {
                sb.Append(prefix).Append(body).Append(' ', pad);
            }
            else if (zeroPad && isNumeric)
            {
                sb.Append(prefix).Append('0', pad).Append(body);
            }
            else
            {
                sb.Append(' ', pad).Append(prefix).Append(body);
            }
        }
        return sb.ToString();
    }

    private static double EvalFlop(VmFlop flop, double v) => flop switch
    {
        VmFlop.Abs => Math.Abs(v),
        VmFlop.Sqrt => Math.Sqrt(v),
        VmFlop.SinDeg => Math.Sin(v * (Math.PI / 180.0)),
        VmFlop.CosDeg => Math.Cos(v * (Math.PI / 180.0)),
        VmFlop.TanDeg => Math.Tan(v * (Math.PI / 180.0)),
        VmFlop.ASinDeg => Math.Asin(Math.Clamp(v, -1.0, 1.0)) * (180.0 / Math.PI),
        VmFlop.ACosDeg => Math.Acos(Math.Clamp(v, -1.0, 1.0)) * (180.0 / Math.PI),
        VmFlop.ATanDeg => Math.Atan(v) * (180.0 / Math.PI),
        VmFlop.SinRad => Math.Sin(v),
        VmFlop.CosRad => Math.Cos(v),
        VmFlop.Floor => Math.Floor(v),
        VmFlop.Ceil => Math.Ceiling(v),
        VmFlop.Round => Math.Round(v, MidpointRounding.AwayFromZero),
        VmFlop.Exp => Math.Exp(v),
        VmFlop.Log => Math.Log(v),
        VmFlop.Log10 => Math.Log10(v),
        _ => v
    };

    private static double GetVectorComponent(object? vec, byte comp) => vec switch
    {
        ZScriptVec2 v2 => comp == 0 ? v2.X : v2.Y,
        ZScriptVec3 v3 => comp == 0 ? v3.X : comp == 1 ? v3.Y : v3.Z,
        ZScriptVec4 v4 => comp == 0 ? v4.X : comp == 1 ? v4.Y : comp == 2 ? v4.Z : v4.W,
        ZScriptQuat q => comp == 0 ? q.X : comp == 1 ? q.Y : comp == 2 ? q.Z : q.W,
        _ => 0.0
    };

    private static object? SetVectorComponent(object? vec, byte comp, double val)
    {
        switch (vec)
        {
            case ZScriptVec2 v2:
                if (v2.IsShared)
                    v2 = new ZScriptVec2(v2.X, v2.Y);
                if (comp == 0) v2.X = val; else v2.Y = val;
                return v2;
            case ZScriptVec3 v3:
                if (v3.IsShared)
                    v3 = new ZScriptVec3(v3.X, v3.Y, v3.Z);
                if (comp == 0) v3.X = val; else if (comp == 1) v3.Y = val; else v3.Z = val;
                return v3;
            case ZScriptVec4 v4:
                if (v4.IsShared)
                    v4 = new ZScriptVec4(v4.X, v4.Y, v4.Z, v4.W);
                if (comp == 0) v4.X = val; else if (comp == 1) v4.Y = val; else if (comp == 2) v4.Z = val; else v4.W = val;
                return v4;
            case ZScriptQuat q:
                if (comp == 0) q.X = val; else if (comp == 1) q.Y = val; else if (comp == 2) q.Z = val; else q.W = val;
                return q;
            default:
                return vec;
        }
    }

    private static object? AddVectors(object? a, object? b)
    {
        switch (a)
        {
            case ZScriptVec2 x when b is ZScriptVec2 y:
            {
                double rx = x.X + y.X, ry = x.Y + y.Y;
                return rx == 0.0 && ry == 0.0 ? ZScriptVec2.SharedZero : new ZScriptVec2(rx, ry);
            }
            case ZScriptVec3 x when b is ZScriptVec3 y:
            {
                double rx = x.X + y.X, ry = x.Y + y.Y, rz = x.Z + y.Z;
                return rx == 0.0 && ry == 0.0 && rz == 0.0 ? ZScriptVec3.SharedZero : new ZScriptVec3(rx, ry, rz);
            }
            case ZScriptVec4 x when b is ZScriptVec4 y:
            {
                double rx = x.X + y.X, ry = x.Y + y.Y, rz = x.Z + y.Z, rw = x.W + y.W;
                return rx == 0.0 && ry == 0.0 && rz == 0.0 && rw == 0.0 ? ZScriptVec4.SharedZero : new ZScriptVec4(rx, ry, rz, rw);
            }
            default:
                return a;
        }
    }

    private static object? SubVectors(object? a, object? b)
    {
        switch (a)
        {
            case ZScriptVec2 x when b is ZScriptVec2 y:
            {
                double rx = x.X - y.X, ry = x.Y - y.Y;
                return rx == 0.0 && ry == 0.0 ? ZScriptVec2.SharedZero : new ZScriptVec2(rx, ry);
            }
            case ZScriptVec3 x when b is ZScriptVec3 y:
            {
                double rx = x.X - y.X, ry = x.Y - y.Y, rz = x.Z - y.Z;
                return rx == 0.0 && ry == 0.0 && rz == 0.0 ? ZScriptVec3.SharedZero : new ZScriptVec3(rx, ry, rz);
            }
            case ZScriptVec4 x when b is ZScriptVec4 y:
            {
                double rx = x.X - y.X, ry = x.Y - y.Y, rz = x.Z - y.Z, rw = x.W - y.W;
                return rx == 0.0 && ry == 0.0 && rz == 0.0 && rw == 0.0 ? ZScriptVec4.SharedZero : new ZScriptVec4(rx, ry, rz, rw);
            }
            default:
                return a;
        }
    }

    private static object? ScaleVector(object? a, double s)
    {
        switch (a)
        {
            case ZScriptVec2 x:
            {
                double rx = x.X * s, ry = x.Y * s;
                return rx == 0.0 && ry == 0.0 ? ZScriptVec2.SharedZero : new ZScriptVec2(rx, ry);
            }
            case ZScriptVec3 x:
            {
                double rx = x.X * s, ry = x.Y * s, rz = x.Z * s;
                return rx == 0.0 && ry == 0.0 && rz == 0.0 ? ZScriptVec3.SharedZero : new ZScriptVec3(rx, ry, rz);
            }
            case ZScriptVec4 x:
            {
                double rx = x.X * s, ry = x.Y * s, rz = x.Z * s, rw = x.W * s;
                return rx == 0.0 && ry == 0.0 && rz == 0.0 && rw == 0.0 ? ZScriptVec4.SharedZero : new ZScriptVec4(rx, ry, rz, rw);
            }
            case ZScriptQuat q:
                return new ZScriptQuat(q.X * s, q.Y * s, q.Z * s, q.W * s);
            default:
                return a;
        }
    }

    private static double DotVectors(object? a, object? b) => (a, b) switch
    {
        (ZScriptVec2 x, ZScriptVec2 y) => x.X * y.X + x.Y * y.Y,
        (ZScriptVec3 x, ZScriptVec3 y) => x.X * y.X + x.Y * y.Y + x.Z * y.Z,
        (ZScriptVec4 x, ZScriptVec4 y) => x.X * y.X + x.Y * y.Y + x.Z * y.Z + x.W * y.W,
        (ZScriptQuat x, ZScriptQuat y) => ZScriptQuat.DotProduct(x, y),
        _ => 0.0
    };

    private static ZScriptVec3 CrossVectors(object? a, object? b) => (a, b) switch
    {
        (ZScriptVec3 x, ZScriptVec3 y) => new ZScriptVec3(
            x.Y * y.Z - x.Z * y.Y,
            x.Z * y.X - x.X * y.Z,
            x.X * y.Y - x.Y * y.X),
        _ => new ZScriptVec3()
    };

    private static double VectorLength(object? a) => a switch
    {
        ZScriptVec2 x => x.Length(),
        ZScriptVec3 x => x.Length(),
        ZScriptVec4 x => x.Length(),
        ZScriptQuat q => q.Length(),
        _ => 0.0
    };

    private static object? VectorUnit(object? a) => a switch
    {
        ZScriptVec2 x => x.Unit(),
        ZScriptVec3 x => x.Unit(),
        ZScriptVec4 x => x.Unit(),
        ZScriptQuat q => q.Unit(),
        _ => a
    };

    private static bool VectorsEqual(object? a, object? b) => (a, b) switch
    {
        (ZScriptVec2 x, ZScriptVec2 y) => Math.Abs(x.X - y.X) < 1e-9 && Math.Abs(x.Y - y.Y) < 1e-9,
        (ZScriptVec3 x, ZScriptVec3 y) => Math.Abs(x.X - y.X) < 1e-9 && Math.Abs(x.Y - y.Y) < 1e-9 && Math.Abs(x.Z - y.Z) < 1e-9,
        (ZScriptVec4 x, ZScriptVec4 y) => Math.Abs(x.X - y.X) < 1e-9 && Math.Abs(x.Y - y.Y) < 1e-9 && Math.Abs(x.Z - y.Z) < 1e-9 && Math.Abs(x.W - y.W) < 1e-9,
        (ZScriptQuat x, ZScriptQuat y) => Math.Abs(x.X - y.X) < 1e-9 && Math.Abs(x.Y - y.Y) < 1e-9 && Math.Abs(x.Z - y.Z) < 1e-9 && Math.Abs(x.W - y.W) < 1e-9,
        _ => ReferenceEquals(a, b)
    };

    private static bool RefsEqual(object? a, object? b)
    {
        if (a is ZScriptObject ao && ao.IsDestroyed) a = null;
        if (b is ZScriptObject bo && bo.IsDestroyed) b = null;
        if (ReferenceEquals(a, b))
            return true;
        if (a is ZScriptClass aCls && b is ZScriptClass bCls)
            return aCls.Name.Equals(bCls.Name, StringComparison.OrdinalIgnoreCase);
        // Value equality for ZScript struct wrappers like TextureId (backed by boxed int texture handle).
        if (a is ZScriptObject aObj && b is ZScriptObject bObj &&
            ReferenceEquals(aObj.Class, bObj.Class) &&
            aObj.NativeHost is int aInt && bObj.NativeHost is int bInt)
        {
            return aInt == bInt;
        }
        return false;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ZScriptObject RequireObj(object? r, ZScriptObject? currentSelf, VmFunction fn, int pc, int frameIdx)
    {
        if (r is ZScriptObject obj && (!obj.IsDestroyed || ReferenceEquals(obj, currentSelf)))
            return obj;
        throw AbortAt(fn, pc, frameIdx, "Attempted to access member of null or destroyed ZScript object");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ZScriptArray RequireArray(object? r, VmFunction fn, int pc, int frameIdx)
    {
        if (r is ZScriptArray arr)
            return arr;
        throw AbortAt(fn, pc, frameIdx, "Attempted to access null ZScript array");
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ZScriptMap RequireMap(object? r, VmFunction fn, int pc, int frameIdx)
    {
        if (r is ZScriptMap map)
            return map;
        throw AbortAt(fn, pc, frameIdx, "Attempted to access null ZScript map");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private ZScriptValue GetDefaultNativeFieldValue(ZScriptFieldInfo field, ZScriptObject targetObj)
    {
        if (targetObj.Class.TryFindDefaultFieldValue(field.Name, out var defVal))
            return defVal;
        if (DefaultNativeFieldResolver?.Invoke(targetObj, field.Name) is { } resolvedDefVal)
            return resolvedDefVal;
        return field.NativeGetter != null ? field.NativeGetter(this, targetObj) : ZScriptValue.Null;
    }

    private bool MatchesTypeRef(object? val, object? targetRef)
    {
        if (targetRef is ZScriptClass targetCls)
        {
            if (val is ZScriptObject o)
            {
                return !o.IsDestroyed &&
                       (o.Class.IsDescendantOf(targetCls) ||
                        (o.NativeHost is Helion.World.Entities.Entity ent && !ent.IsDisposed && ent.Definition != null && targetCls.IsEntityDefMatch(ent.Definition)));
            }
            if (val is ZScriptClass c)
                return c.IsDescendantOf(targetCls);
        }
        else if (targetRef is string targetName)
        {
            if (val is ZScriptObject o)
            {
                return !o.IsDestroyed &&
                       (o.Class.IsDescendantOf(targetName) ||
                        (o.NativeHost is Helion.World.Entities.Entity ent && !ent.IsDisposed && ent.Definition != null && IsEntityDefNamedMatch(ent.Definition, targetName)));
            }
            if (val is ZScriptClass c)
                return c.IsDescendantOf(targetName);
        }
        return false;
    }

    private bool IsEntityDefNamedMatch(Helion.World.Entities.Definition.EntityDefinition def, string targetName)
    {
        if (!m_namedEntityTypeCache.TryGetValue(targetName, out var inner))
        {
            inner = [];
            m_namedEntityTypeCache[targetName] = inner;
        }
        if (inner.TryGetValue(def.Id, out bool cached))
            return cached;
        bool match = def.IsType(targetName);
        inner[def.Id] = match;
        return match;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal static bool ExecuteActorSetState(Entity est, EntityFrame? targetFrame, bool noFunction)
    {
        if (targetFrame == null || targetFrame.IsNullFrame)
        {
            if ((est.FrameState.Options & Helion.World.Entities.Definition.States.FrameStateOptions.DestroyOnStop) != 0 && !est.IsPlayer)
                est.World.EntityManager.Destroy(est);
            return false;
        }

        if (noFunction)
            est.FrameState.SetFrameIndexNoAction(est, targetFrame.MasterFrameIndex);
        else
            est.FrameState.SetState(est, targetFrame);
        return !est.IsDisposed && !targetFrame.IsNullFrame;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void WriteRegValue(ZScriptRegKind kind, byte reg, ZScriptValue val, int baseD, int baseF, int baseS, int baseA)
    {
        switch (kind)
        {
            case ZScriptRegKind.Int: m_regD[baseD + reg] = val.AsLong(); break;
            case ZScriptRegKind.Float: m_regF[baseF + reg] = val.AsDouble(); break;
            case ZScriptRegKind.String: m_regS[baseS + reg] = val.AsString(); break;
            case ZScriptRegKind.Ref: m_regA[baseA + reg] = val.RefVal; break;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private ZScriptValue ReadRegValue(ZScriptRegKind kind, byte reg, int baseD, int baseF, int baseS, int baseA) => kind switch
    {
        ZScriptRegKind.Int => ZScriptValue.FromInt(m_regD[baseD + reg]),
        ZScriptRegKind.Float => ZScriptValue.FromFloat(m_regF[baseF + reg]),
        ZScriptRegKind.String => ZScriptValue.FromString(m_regS[baseS + reg]),
        ZScriptRegKind.Ref => ZScriptValue.FromRef(m_regA[baseA + reg]),
        _ => ZScriptValue.Null
    };

    private ZScriptVmAbortException AbortAt(VmFunction fn, int pc, int frameIdx, string message)
    {
        m_activeFrameNames[frameIdx] = $"{fn.FullName} at {fn.Location.FileName}:{fn.GetLineAt(pc)}";
        return CreateAbort(message);
    }

    private ZScriptVmAbortException CreateAbort(string message)
    {
        var trace = new List<string>(m_callDepth);
        for (int i = m_callDepth - 1; i >= 0; i--)
            trace.Add(m_activeFrameNames[i]);
        return new ZScriptVmAbortException(message, trace);
    }
}
