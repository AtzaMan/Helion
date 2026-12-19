using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Entities.Definition.States;
using Helion.World.Entities.Inventories;

namespace Helion.ZScript.Runtime;

/// <summary>
/// High-performance managed register VM executing ZScript bytecode (modeled after UZDoom vmexec.cpp).
/// Uses pre-allocated contiguous typed register pools (RegD, RegF, RegS, RegA) for zero-allocation call frames.
/// </summary>
public sealed class ZScriptVm
{
    private const int DefaultRegisterPoolSize = 4096;
    private const int MaxCallDepth = 256;
    private const int MaxReturnSlots = 16;

    public const int DefaultInstructionLimit = 2_000_000;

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

    // Staging buffers for arguments & multi-return values
    private const int MaxParamStackSize = 65536;
    private ZScriptValue[] m_paramStack = new ZScriptValue[1024];
    private int m_paramTop;

    private readonly ZScriptValue[] m_returnValues = new ZScriptValue[MaxReturnSlots];
    private readonly ZScriptValue[] m_invokeResults = new ZScriptValue[MaxReturnSlots];
    private int m_returnCount;

    // Per-VM static script field values & default prototype objects
    private readonly Dictionary<ZScriptFieldInfo, ZScriptValue> m_staticFields = [];
    private readonly Dictionary<ZScriptClass, ZScriptObject> m_defaultObjects = [];

    private readonly string[] m_activeFrameNames = new string[MaxCallDepth + 4];
    private readonly Dictionary<string, Dictionary<int, bool>> m_namedEntityTypeCache = new(StringComparer.Ordinal);
    private readonly (string? Src, int Len, string? Result)[] m_strLeftCache = new (string?, int, string?)[64];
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

    public ZScriptVm(ZScriptCompiledProgram program, ZScriptThinkerManager? thinkers = null)
    {
        Program = program;
        Thinkers = thinkers ?? new ZScriptThinkerManager();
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
        m_staticFields[field] = val;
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

        if (m_callDepth == 0 && method.Bytecode != null)
        {
            m_instructionCounter = 0;
            m_topD = m_topF = m_topS = m_topA = 0;
            m_paramTop = 0;
            try
            {
                ExecuteBytecode(method.Bytecode, self, ReadOnlySpan<ZScriptValue>.Empty, m_invokeResults, 0, 0, 0, 0, invoker: null);
            }
            finally
            {
                m_callDepth = 0;
                m_paramTop = 0;
                m_topD = m_topF = m_topS = m_topA = 0;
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
        Span<ZScriptValue> results = m_callDepth == 0 ? m_invokeResults.AsSpan() : new ZScriptValue[MaxReturnSlots];
        int count = InvokeMethodMulti(method, self, args, results, invoker);
        return count > 0 ? results[0] : ZScriptValue.Null;
    }

    public int InvokeMethodMulti(ZScriptMethodInfo method, ZScriptObject? self, ReadOnlySpan<ZScriptValue> args, Span<ZScriptValue> results, ZScriptObject? invoker = null)
    {
        if (method.IsNoOp)
            return 0;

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

        Span<ZScriptValue> results = isRoot ? m_invokeResults.AsSpan() : new ZScriptValue[MaxReturnSlots];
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
                CurrentInvoker = null;
                TrackedIterationToken = null;
                TrackedIterationMutated = false;
            }
        }

        // Re-entrant entry from native code (e.g. Spawn -> BeginPlay/WorldThingSpawned, GiveInventory -> AttachToOwner):
        // allocate frame above the caller's live registers and preserve outer call's param/return staging buffers.
        int savedDepth = m_callDepth;
        var savedInvoker = CurrentInvoker;
        int savedTopD = m_topD, savedTopF = m_topF, savedTopS = m_topS, savedTopA = m_topA;
        int savedParamTop = m_paramTop;
        int savedReturnCount = m_returnCount;
        ZScriptValue[]? savedReturns = null;
        if (savedReturnCount > 0)
        {
            savedReturns = new ZScriptValue[savedReturnCount];
            Array.Copy(m_returnValues, savedReturns, savedReturnCount);
        }

        try
        {
            return ExecuteBytecode(fn, self, args, results, m_topD, m_topF, m_topS, m_topA, invoker);
        }
        finally
        {
            m_callDepth = savedDepth;
            CurrentInvoker = savedInvoker;
            m_topD = savedTopD;
            m_topF = savedTopF;
            m_topS = savedTopS;
            m_topA = savedTopA;
            m_paramTop = savedParamTop;
            m_returnCount = savedReturnCount;
            if (savedReturns != null)
                Array.Copy(savedReturns, m_returnValues, savedReturnCount);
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

        // Clear frame registers (inline tiny loops to avoid Array.Clear/Fill call overhead)
        if (numD > 0)
        {
            if (numD <= 8)
                for (int i = baseD; i < nextBaseD; i++) m_regD[i] = 0;
            else
                Array.Clear(m_regD, baseD, numD);
        }
        if (numF > 0)
        {
            if (numF <= 8)
                for (int i = baseF; i < nextBaseF; i++) m_regF[i] = 0.0;
            else
                Array.Clear(m_regF, baseF, numF);
        }
        if (numS > 0)
        {
            if (numS <= 8)
                for (int i = baseS; i < nextBaseS; i++) m_regS[i] = string.Empty;
            else
                Array.Fill(m_regS, string.Empty, baseS, numS);
        }
        if (numA > 0)
        {
            if (numA <= 8)
                for (int i = baseA; i < nextBaseA; i++) m_regA[i] = null;
            else
                Array.Clear(m_regA, baseA, numA);
        }

        var prevInvoker = CurrentInvoker;
        var activeInvoker = invoker ?? CurrentInvoker ?? self;
        CurrentInvoker = activeInvoker;
        if (fn.HasSelf)
            m_regA[baseA + fn.SelfRegA] = self;
        if (fn.HasInvoker)
            m_regA[baseA + fn.InvokerRegA] = activeInvoker;

        // Bind incoming arguments to parameter registers
        int argLen = args.Length;
        if (argLen > 0)
        {
            int bindCount = Math.Min(argLen, fn.ParamBindings.Length);
            for (int i = 0; i < bindCount; i++)
            {
                var (kind, regIdx) = fn.ParamBindings[i];
                var arg = args[i];
                switch (kind)
                {
                    case ZScriptRegKind.Int: m_regD[baseD + regIdx] = arg.AsLong(); break;
                    case ZScriptRegKind.Float: m_regF[baseF + regIdx] = arg.AsDouble(); break;
                    case ZScriptRegKind.String: m_regS[baseS + regIdx] = arg.AsString(); break;
                    case ZScriptRegKind.Ref: m_regA[baseA + regIdx] = arg.RefVal; break;
                }
            }
        }

        int prevTopD = m_topD, prevTopF = m_topF, prevTopS = m_topS, prevTopA = m_topA;
        m_topD = nextBaseD;
        m_topF = nextBaseF;
        m_topS = nextBaseS;
        m_topA = nextBaseA;

        var code = fn.Code;
        var intConsts = fn.IntConsts;
        var floatConsts = fn.FloatConsts;
        var stringConsts = fn.StringConsts;
        var refConsts = fn.RefConsts;
        var regD = m_regD;
        var regF = m_regF;
        var regS = m_regS;
        var regA = m_regA;
        int instrCount = m_instructionCounter;
        int instrLimit = InstructionLimit;

        int pc = 0;
        int frameTraceIdx = m_callDepth;
        m_activeFrameNames[frameTraceIdx] = fn.FullName;
        m_callDepth = frameTraceIdx + 1;

        while ((uint)pc < (uint)code.Length)
        {
            if (++instrCount > instrLimit)
            {
                m_instructionCounter = instrCount;
                m_activeFrameNames[frameTraceIdx] = $"{fn.FullName} at {fn.Location.FileName}:{fn.GetLineAt(pc)}";
                throw CreateAbort($"ZScript execution exceeded instruction limit ({instrLimit})");
            }

                var ins = code[pc++];
                switch (ins.Op)
                {
                    case VmOpcode.Nop:
                        break;

                    // Loads
                    case VmOpcode.LoadIntImm:
                        regD[baseD + ins.A] = ins.S16;
                        break;
                    case VmOpcode.LoadIntConst:
                        regD[baseD + ins.A] = intConsts[ins.U16];
                        break;
                    case VmOpcode.LoadFloatConst:
                        regF[baseF + ins.A] = floatConsts[ins.U16];
                        break;
                    case VmOpcode.LoadStringConst:
                        regS[baseS + ins.A] = stringConsts[ins.U16];
                        break;
                    case VmOpcode.LoadRefConst:
                        regA[baseA + ins.A] = refConsts[ins.U16];
                        break;
                    case VmOpcode.LoadNull:
                        regA[baseA + ins.A] = null;
                        break;

                    // Moves
                    case VmOpcode.MoveD: regD[baseD + ins.A] = regD[baseD + ins.B]; break;
                    case VmOpcode.MoveF: regF[baseF + ins.A] = regF[baseF + ins.B]; break;
                    case VmOpcode.MoveS: regS[baseS + ins.A] = regS[baseS + ins.B]; break;
                    case VmOpcode.MoveA: regA[baseA + ins.A] = regA[baseA + ins.B]; break;

                    // Conversions & RTTI
                    case VmOpcode.IntToFloat: m_regF[baseF + ins.A] = m_regD[baseD + ins.B]; break;
                    case VmOpcode.FloatToInt: m_regD[baseD + ins.A] = (long)m_regF[baseF + ins.B]; break;
                    case VmOpcode.IntToBool: m_regD[baseD + ins.A] = m_regD[baseD + ins.B] != 0 ? 1 : 0; break;
                    case VmOpcode.FloatToBool: m_regD[baseD + ins.A] = m_regF[baseF + ins.B] != 0.0 ? 1 : 0; break;
                    case VmOpcode.StringToBool: m_regD[baseD + ins.A] = !string.IsNullOrEmpty(m_regS[baseS + ins.B]) ? 1 : 0; break;
                    case VmOpcode.RefToBool:
                    {
                        var r = m_regA[baseA + ins.B];
                        m_regD[baseD + ins.A] = (r != null && (r is not ZScriptObject zo || !zo.IsDestroyed)) ? 1 : 0;
                        break;
                    }
                    case VmOpcode.IntToString:
                        m_regS[baseS + ins.A] = m_regD[baseD + ins.B].ToString(CultureInfo.InvariantCulture);
                        break;
                    case VmOpcode.FloatToString:
                        m_regS[baseS + ins.A] = m_regF[baseF + ins.B].ToString("G", CultureInfo.InvariantCulture);
                        break;
                    case VmOpcode.NameToString:
                        m_regS[baseS + ins.A] = Program.Names.GetString((int)m_regD[baseD + ins.B]);
                        break;
                    case VmOpcode.StringToName:
                        m_regD[baseD + ins.A] = Program.Names.Intern(m_regS[baseS + ins.B]);
                        break;
                    case VmOpcode.StringToColor:
                        m_regD[baseD + ins.A] = ZScriptColor.Parse(m_regS[baseS + ins.B]);
                        break;
                    case VmOpcode.StringToChar:
                    {
                        var sc = m_regS[baseS + ins.B];
                        m_regD[baseD + ins.A] = !string.IsNullOrEmpty(sc) ? sc[0] : 0;
                        break;
                    }
                    case VmOpcode.RefToString:
                        m_regS[baseS + ins.A] = m_regA[baseA + ins.B]?.ToString() ?? "null";
                        break;
                    case VmOpcode.RefToName:
                    {
                        var rObj = m_regA[baseA + ins.B];
                        m_regD[baseD + ins.A] = rObj switch
                        {
                            ZScriptClass rCls => Program.Names.Intern(rCls.Name),
                            null => 0,
                            _ => Program.Names.Intern(rObj.ToString() ?? string.Empty)
                        };
                        break;
                    }
                    case VmOpcode.VecClone:
                        m_regA[baseA + ins.A] = m_regA[baseA + ins.B] switch
                        {
                            ZScriptVec2 v2 => v2.Clone(),
                            ZScriptVec3 v3 => v3.Clone(),
                            ZScriptVec4 v4 => v4.Clone(),
                            ZScriptQuat q => q.Clone(),
                            ZScriptObject so when so.Class.IsStruct => so.CloneStruct(),
                            var other => other
                        };
                        break;
                    case VmOpcode.DynCastObj:
                    {
                        var targetCls = (ZScriptClass?)refConsts[ins.C];
                        m_regA[baseA + ins.A] = m_regA[baseA + ins.B] is ZScriptObject obj && !obj.IsDestroyed && obj.Class.IsDescendantOf(targetCls)
                            ? obj : null;
                        break;
                    }
                    case VmOpcode.DynCastClass:
                    {
                        var targetCls = (ZScriptClass?)refConsts[ins.C];
                        m_regA[baseA + ins.A] = m_regA[baseA + ins.B] is ZScriptClass cls && (targetCls == null || cls.IsDescendantOf(targetCls))
                            ? cls : null;
                        break;
                    }
                    case VmOpcode.CastStrToClass:
                    {
                        var targetCls = (ZScriptClass?)refConsts[ins.C];
                        string clsName = m_regS[baseS + ins.B] ?? string.Empty;
                        var found = Program.FindClass(clsName);
                        if (found != null)
                        {
                            m_regA[baseA + ins.A] = targetCls == null || found.IsDescendantOf(targetCls)
                                ? found : null;
                        }
                        else if (WorldContext is ZScriptWorldRuntime rt)
                        {
                            m_regA[baseA + ins.A] = rt.ResolveDynamicActorClass(clsName, targetCls);
                        }
                        else
                        {
                            m_regA[baseA + ins.A] = null;
                        }
                        break;
                    }
                    case VmOpcode.IsType:
                    {
                        var targetRef = refConsts[ins.C];
                        var val = m_regA[baseA + ins.B];
                        m_regD[baseD + ins.A] = MatchesTypeRef(val, targetRef) ? 1 : 0;
                        break;
                    }
                    case VmOpcode.IsTypeDyn:
                    {
                        var targetRef = m_regA[baseA + ins.C];
                        var val = m_regA[baseA + ins.B];
                        m_regD[baseD + ins.A] = MatchesTypeRef(val, targetRef) ? 1 : 0;
                        break;
                    }

                    // Integer Math
                    case VmOpcode.AddI: m_regD[baseD + ins.A] = m_regD[baseD + ins.B] + m_regD[baseD + ins.C]; break;
                    case VmOpcode.SubI: m_regD[baseD + ins.A] = m_regD[baseD + ins.B] - m_regD[baseD + ins.C]; break;
                    case VmOpcode.MulI: m_regD[baseD + ins.A] = m_regD[baseD + ins.B] * m_regD[baseD + ins.C]; break;
                    case VmOpcode.DivI:
                    {
                        long rhs = m_regD[baseD + ins.C];
                        if (rhs == 0) throw AbortAt(fn, pc - 1, frameTraceIdx, "Integer division by zero");
                        m_regD[baseD + ins.A] = m_regD[baseD + ins.B] / rhs;
                        break;
                    }
                    case VmOpcode.DivU:
                    {
                        ulong rhs = unchecked((ulong)(uint)m_regD[baseD + ins.C]);
                        if (rhs == 0) throw AbortAt(fn, pc - 1, frameTraceIdx, "Unsigned division by zero");
                        m_regD[baseD + ins.A] = unchecked((long)((uint)m_regD[baseD + ins.B] / rhs));
                        break;
                    }
                    case VmOpcode.ModI:
                    {
                        long rhs = m_regD[baseD + ins.C];
                        if (rhs == 0) throw AbortAt(fn, pc - 1, frameTraceIdx, "Integer modulo by zero");
                        m_regD[baseD + ins.A] = m_regD[baseD + ins.B] % rhs;
                        break;
                    }
                    case VmOpcode.ModU:
                    {
                        ulong rhs = unchecked((ulong)(uint)m_regD[baseD + ins.C]);
                        if (rhs == 0) throw AbortAt(fn, pc - 1, frameTraceIdx, "Unsigned modulo by zero");
                        m_regD[baseD + ins.A] = unchecked((long)((uint)m_regD[baseD + ins.B] % rhs));
                        break;
                    }
                    case VmOpcode.NegI: m_regD[baseD + ins.A] = -m_regD[baseD + ins.B]; break;
                    case VmOpcode.AbsI: m_regD[baseD + ins.A] = Math.Abs(m_regD[baseD + ins.B]); break;
                    case VmOpcode.NotI: m_regD[baseD + ins.A] = ~m_regD[baseD + ins.B]; break;
                    case VmOpcode.AndI: m_regD[baseD + ins.A] = m_regD[baseD + ins.B] & m_regD[baseD + ins.C]; break;
                    case VmOpcode.OrI: m_regD[baseD + ins.A] = m_regD[baseD + ins.B] | m_regD[baseD + ins.C]; break;
                    case VmOpcode.XorI: m_regD[baseD + ins.A] = m_regD[baseD + ins.B] ^ m_regD[baseD + ins.C]; break;
                    case VmOpcode.ShlI: m_regD[baseD + ins.A] = (int)m_regD[baseD + ins.B] << ((int)m_regD[baseD + ins.C] & 31); break;
                    case VmOpcode.ShrI: m_regD[baseD + ins.A] = (int)m_regD[baseD + ins.B] >> ((int)m_regD[baseD + ins.C] & 31); break;
                    case VmOpcode.UShrI: m_regD[baseD + ins.A] = (uint)m_regD[baseD + ins.B] >> ((int)m_regD[baseD + ins.C] & 31); break;
                    case VmOpcode.MinI: m_regD[baseD + ins.A] = Math.Min(m_regD[baseD + ins.B], m_regD[baseD + ins.C]); break;
                    case VmOpcode.MaxI: m_regD[baseD + ins.A] = Math.Max(m_regD[baseD + ins.B], m_regD[baseD + ins.C]); break;

                    // Double Math
                    case VmOpcode.AddF: m_regF[baseF + ins.A] = m_regF[baseF + ins.B] + m_regF[baseF + ins.C]; break;
                    case VmOpcode.SubF: m_regF[baseF + ins.A] = m_regF[baseF + ins.B] - m_regF[baseF + ins.C]; break;
                    case VmOpcode.MulF: m_regF[baseF + ins.A] = m_regF[baseF + ins.B] * m_regF[baseF + ins.C]; break;
                    case VmOpcode.DivF: m_regF[baseF + ins.A] = m_regF[baseF + ins.B] / m_regF[baseF + ins.C]; break;
                    case VmOpcode.ModF: m_regF[baseF + ins.A] = m_regF[baseF + ins.B] % m_regF[baseF + ins.C]; break;
                    case VmOpcode.PowF: m_regF[baseF + ins.A] = Math.Pow(m_regF[baseF + ins.B], m_regF[baseF + ins.C]); break;
                    case VmOpcode.NegF: m_regF[baseF + ins.A] = -m_regF[baseF + ins.B]; break;
                    case VmOpcode.AbsF: m_regF[baseF + ins.A] = Math.Abs(m_regF[baseF + ins.B]); break;
                    case VmOpcode.MinF: m_regF[baseF + ins.A] = Math.Min(m_regF[baseF + ins.B], m_regF[baseF + ins.C]); break;
                    case VmOpcode.MaxF: m_regF[baseF + ins.A] = Math.Max(m_regF[baseF + ins.B], m_regF[baseF + ins.C]); break;
                    case VmOpcode.Atan2Deg: m_regF[baseF + ins.A] = Math.Atan2(m_regF[baseF + ins.B], m_regF[baseF + ins.C]) * (180.0 / Math.PI); break;
                    case VmOpcode.Flop:
                        m_regF[baseF + ins.A] = EvalFlop((VmFlop)ins.C, m_regF[baseF + ins.B]);
                        break;

                    // Vector & Quaternion Math
                    case VmOpcode.MakeVec2:
                        m_regA[baseA + ins.A] = new ZScriptVec2(m_regF[baseF + ins.B], m_regF[baseF + ins.C]);
                        break;
                    case VmOpcode.MakeVec3:
                        m_regA[baseA + ins.A] = new ZScriptVec3(m_regF[baseF + ins.B], m_regF[baseF + ins.B + 1], m_regF[baseF + ins.C]);
                        break;
                    case VmOpcode.MakeVec4:
                        m_regA[baseA + ins.A] = new ZScriptVec4(m_regF[baseF + ins.B], m_regF[baseF + ins.B + 1], m_regF[baseF + ins.B + 2], m_regF[baseF + ins.C]);
                        break;
                    case VmOpcode.VecGetComp:
                        m_regF[baseF + ins.A] = GetVectorComponent(m_regA[baseA + ins.B], ins.C);
                        break;
                    case VmOpcode.VecSetComp:
                        SetVectorComponent(m_regA[baseA + ins.A], ins.C, m_regF[baseF + ins.B]);
                        break;
                    case VmOpcode.VecAdd:
                        m_regA[baseA + ins.A] = AddVectors(m_regA[baseA + ins.B], m_regA[baseA + ins.C]);
                        break;
                    case VmOpcode.VecSub:
                        m_regA[baseA + ins.A] = SubVectors(m_regA[baseA + ins.B], m_regA[baseA + ins.C]);
                        break;
                    case VmOpcode.VecMulScalar:
                        m_regA[baseA + ins.A] = ScaleVector(m_regA[baseA + ins.B], m_regF[baseF + ins.C]);
                        break;
                    case VmOpcode.VecDivScalar:
                        m_regA[baseA + ins.A] = ScaleVector(m_regA[baseA + ins.B], 1.0 / m_regF[baseF + ins.C]);
                        break;
                    case VmOpcode.VecNeg:
                        m_regA[baseA + ins.A] = ScaleVector(m_regA[baseA + ins.B], -1.0);
                        break;
                    case VmOpcode.VecDot:
                        m_regF[baseF + ins.A] = DotVectors(m_regA[baseA + ins.B], m_regA[baseA + ins.C]);
                        break;
                    case VmOpcode.VecCross:
                        m_regA[baseA + ins.A] = CrossVectors(m_regA[baseA + ins.B], m_regA[baseA + ins.C]);
                        break;
                    case VmOpcode.VecLen:
                        m_regF[baseF + ins.A] = VectorLength(m_regA[baseA + ins.B]);
                        break;
                    case VmOpcode.VecUnit:
                        m_regA[baseA + ins.A] = VectorUnit(m_regA[baseA + ins.B]);
                        break;
                    case VmOpcode.VecEq:
                        m_regD[baseD + ins.A] = VectorsEqual(m_regA[baseA + ins.B], m_regA[baseA + ins.C]) ? 1 : 0;
                        break;
                    case VmOpcode.QuatMul:
                        m_regA[baseA + ins.A] = (m_regA[baseA + ins.B] is ZScriptQuat qa && m_regA[baseA + ins.C] is ZScriptQuat qb)
                            ? ZScriptQuat.Multiply(qa, qb)
                            : new ZScriptQuat();
                        break;
                    case VmOpcode.QuatMulVec3:
                        m_regA[baseA + ins.A] = (m_regA[baseA + ins.B] is ZScriptQuat qm && m_regA[baseA + ins.C] is ZScriptVec3 vm3)
                            ? ZScriptQuat.RotateVector(qm, vm3)
                            : new ZScriptVec3();
                        break;
                    case VmOpcode.QuatConj:
                        m_regA[baseA + ins.A] = m_regA[baseA + ins.B] is ZScriptQuat qc
                            ? qc.Conjugate()
                            : new ZScriptQuat();
                        break;

                    // Strings
                    case VmOpcode.ConcatS: m_regS[baseS + ins.A] = (m_regS[baseS + ins.B] ?? string.Empty) + (m_regS[baseS + ins.C] ?? string.Empty); break;
                    case VmOpcode.LenS: m_regD[baseD + ins.A] = (m_regS[baseS + ins.B] ?? string.Empty).Length; break;
                    case VmOpcode.EqS: m_regD[baseD + ins.A] = string.Equals(m_regS[baseS + ins.B], m_regS[baseS + ins.C], StringComparison.Ordinal) ? 1 : 0; break;
                    case VmOpcode.EqSNoCase: m_regD[baseD + ins.A] = string.Equals(m_regS[baseS + ins.B], m_regS[baseS + ins.C], StringComparison.OrdinalIgnoreCase) ? 1 : 0; break;
                    case VmOpcode.LtS: m_regD[baseD + ins.A] = string.CompareOrdinal(m_regS[baseS + ins.B], m_regS[baseS + ins.C]) < 0 ? 1 : 0; break;
                    case VmOpcode.LeS: m_regD[baseD + ins.A] = string.CompareOrdinal(m_regS[baseS + ins.B], m_regS[baseS + ins.C]) <= 0 ? 1 : 0; break;
                    case VmOpcode.Cmp3S: m_regD[baseD + ins.A] = Math.Sign(string.CompareOrdinal(m_regS[baseS + ins.B], m_regS[baseS + ins.C])); break;

                    // Comparisons
                    case VmOpcode.EqI: m_regD[baseD + ins.A] = m_regD[baseD + ins.B] == m_regD[baseD + ins.C] ? 1 : 0; break;
                    case VmOpcode.NeI: m_regD[baseD + ins.A] = m_regD[baseD + ins.B] != m_regD[baseD + ins.C] ? 1 : 0; break;
                    case VmOpcode.LtI: m_regD[baseD + ins.A] = m_regD[baseD + ins.B] < m_regD[baseD + ins.C] ? 1 : 0; break;
                    case VmOpcode.LeI: m_regD[baseD + ins.A] = m_regD[baseD + ins.B] <= m_regD[baseD + ins.C] ? 1 : 0; break;
                    case VmOpcode.LtU: m_regD[baseD + ins.A] = (uint)m_regD[baseD + ins.B] < (uint)m_regD[baseD + ins.C] ? 1 : 0; break;
                    case VmOpcode.LeU: m_regD[baseD + ins.A] = (uint)m_regD[baseD + ins.B] <= (uint)m_regD[baseD + ins.C] ? 1 : 0; break;
                    case VmOpcode.Cmp3I:
                    {
                        long l = m_regD[baseD + ins.B], r = m_regD[baseD + ins.C];
                        m_regD[baseD + ins.A] = l < r ? -1 : (l > r ? 1 : 0);
                        break;
                    }
                    case VmOpcode.EqF: m_regD[baseD + ins.A] = m_regF[baseF + ins.B] == m_regF[baseF + ins.C] ? 1 : 0; break;
                    case VmOpcode.NeF: m_regD[baseD + ins.A] = m_regF[baseF + ins.B] != m_regF[baseF + ins.C] ? 1 : 0; break;
                    case VmOpcode.ApproxEqF: m_regD[baseD + ins.A] = Math.Abs(m_regF[baseF + ins.B] - m_regF[baseF + ins.C]) < 1e-6 ? 1 : 0; break;
                    case VmOpcode.LtF: m_regD[baseD + ins.A] = m_regF[baseF + ins.B] < m_regF[baseF + ins.C] ? 1 : 0; break;
                    case VmOpcode.LeF: m_regD[baseD + ins.A] = m_regF[baseF + ins.B] <= m_regF[baseF + ins.C] ? 1 : 0; break;
                    case VmOpcode.Cmp3F:
                    {
                        double l = m_regF[baseF + ins.B], r = m_regF[baseF + ins.C];
                        m_regD[baseD + ins.A] = l < r ? -1 : (l > r ? 1 : 0);
                        break;
                    }
                    case VmOpcode.OrderedF:
                        m_regD[baseD + ins.A] = (!double.IsNaN(m_regF[baseF + ins.B]) && !double.IsNaN(m_regF[baseF + ins.C])) ? 1 : 0;
                        break;
                    case VmOpcode.EqA: m_regD[baseD + ins.A] = RefsEqual(m_regA[baseA + ins.B], m_regA[baseA + ins.C]) ? 1 : 0; break;
                    case VmOpcode.NeA: m_regD[baseD + ins.A] = !RefsEqual(m_regA[baseA + ins.B], m_regA[baseA + ins.C]) ? 1 : 0; break;

                    // Control Flow
                    case VmOpcode.Jmp:
                        pc += ins.S24;
                        break;
                    case VmOpcode.JmpIfFalse:
                        if (m_regD[baseD + ins.A] == 0) pc += ins.S16;
                        break;
                    case VmOpcode.JmpIfTrue:
                        if (m_regD[baseD + ins.A] != 0) pc += ins.S16;
                        break;
                    case VmOpcode.NullCheck:
                    {
                        var r = m_regA[baseA + ins.A];
                        if (r == null || (r is ZScriptObject zo && zo.IsDestroyed))
                            throw AbortAt(fn, pc - 1, frameTraceIdx, "Tried to read from address zero (null reference)");
                        break;
                    }
                    case VmOpcode.ThrowAbort:
                        throw AbortAt(fn, pc - 1, frameTraceIdx, stringConsts[ins.U16]);

                    // Objects & Fields
                    case VmOpcode.NewObj:
                    {
                        var desc = refConsts[ins.U16];
                        if (desc is ZScriptFixedArraySpec fixedSpec)
                        {
                            if (fixedSpec.Dimensions is { Length: > 1 })
                            {
                                m_regA[baseA + ins.A] = ZScriptArray.CreateFixed(fixedSpec.ElementType, fixedSpec.Dimensions);
                            }
                            else
                            {
                                var arr = new ZScriptArray(fixedSpec.ElementType);
                                arr.Resize(fixedSpec.Length);
                                m_regA[baseA + ins.A] = arr;
                            }
                        }
                        else if (desc is ZScriptType t)
                        {
                            m_regA[baseA + ins.A] = t.Kind == ZScriptTypeKind.Array
                                ? new ZScriptArray(t.ElementType ?? ZScriptType.Int)
                                : new ZScriptMap(t.KeyType ?? ZScriptType.String, t.ElementType ?? ZScriptType.Int);
                        }
                        else if (desc is ZScriptClass cls)
                        {
                            m_regA[baseA + ins.A] = CreateClassObject(cls);
                        }
                        break;
                    }
                    case VmOpcode.NewObjDyn:
                    {
                        ZScriptClass? cls = ins.C == 1
                            ? Program.FindClass(m_regS[baseS + ins.B] ?? string.Empty)
                            : m_regA[baseA + ins.B] as ZScriptClass;
                        m_regA[baseA + ins.A] = cls != null ? CreateClassObject(cls) : null;
                        break;
                    }
                    case VmOpcode.LoadDefaultObj:
                    {
                        var fallbackCls = refConsts[ins.U16] as ZScriptClass;
                        var targetCls = (self != null && !self.IsDestroyed) ? self.Class : fallbackCls;
                        m_regA[baseA + ins.A] = targetCls != null ? GetDefaultObject(targetCls) : null;
                        break;
                    }
                    case VmOpcode.GetFieldI:
                    {
                        var fldObj = RequireObj(m_regA[baseA + ins.B], self, fn, pc - 1, frameTraceIdx);
                        if ((uint)ins.C >= (uint)fldObj.IntFields.Length)
                            throw AbortAt(fn, pc - 1, frameTraceIdx, $"Int field slot {ins.C} out of range for '{fldObj.Class.Name}' ({fldObj.IntFields.Length})");
                        m_regD[baseD + ins.A] = fldObj.IntFields[ins.C];
                        break;
                    }
                    case VmOpcode.GetFieldF:
                    {
                        var fldObj = RequireObj(m_regA[baseA + ins.B], self, fn, pc - 1, frameTraceIdx);
                        if ((uint)ins.C >= (uint)fldObj.FloatFields.Length)
                            throw AbortAt(fn, pc - 1, frameTraceIdx, $"Float field slot {ins.C} out of range for '{fldObj.Class.Name}' ({fldObj.FloatFields.Length})");
                        m_regF[baseF + ins.A] = fldObj.FloatFields[ins.C];
                        break;
                    }
                    case VmOpcode.GetFieldS:
                    {
                        var fldObj = RequireObj(m_regA[baseA + ins.B], self, fn, pc - 1, frameTraceIdx);
                        if ((uint)ins.C >= (uint)fldObj.StringFields.Length)
                            throw AbortAt(fn, pc - 1, frameTraceIdx, $"String field slot {ins.C} out of range for '{fldObj.Class.Name}' ({fldObj.StringFields.Length})");
                        m_regS[baseS + ins.A] = fldObj.StringFields[ins.C];
                        break;
                    }
                    case VmOpcode.GetFieldA:
                    {
                        var fldObj = RequireObj(m_regA[baseA + ins.B], self, fn, pc - 1, frameTraceIdx);
                        if ((uint)ins.C >= (uint)fldObj.RefFields.Length)
                            throw AbortAt(fn, pc - 1, frameTraceIdx, $"Ref field slot {ins.C} out of range for '{fldObj.Class.Name}' ({fldObj.RefFields.Length})");
                        m_regA[baseA + ins.A] = fldObj.RefFields[ins.C];
                        break;
                    }
                    case VmOpcode.SetFieldI:
                    {
                        var fldObj = RequireObj(m_regA[baseA + ins.A], self, fn, pc - 1, frameTraceIdx);
                        if ((uint)ins.C >= (uint)fldObj.IntFields.Length)
                            throw AbortAt(fn, pc - 1, frameTraceIdx, $"Int field slot {ins.C} out of range for '{fldObj.Class.Name}' ({fldObj.IntFields.Length})");
                        long newVal = m_regD[baseD + ins.B];
                        if (ReferenceEquals(fldObj, TrackedIterationToken) && fldObj.IntFields[ins.C] != newVal)
                            TrackedIterationMutated = true;
                        fldObj.IntFields[ins.C] = newVal;
                        break;
                    }
                    case VmOpcode.SetFieldF:
                    {
                        var fldObj = RequireObj(m_regA[baseA + ins.A], self, fn, pc - 1, frameTraceIdx);
                        if ((uint)ins.C >= (uint)fldObj.FloatFields.Length)
                            throw AbortAt(fn, pc - 1, frameTraceIdx, $"Float field slot {ins.C} out of range for '{fldObj.Class.Name}' ({fldObj.FloatFields.Length})");
                        double newVal = m_regF[baseF + ins.B];
                        if (ReferenceEquals(fldObj, TrackedIterationToken) && fldObj.FloatFields[ins.C] != newVal)
                            TrackedIterationMutated = true;
                        fldObj.FloatFields[ins.C] = newVal;
                        break;
                    }
                    case VmOpcode.SetFieldS:
                    {
                        var fldObj = RequireObj(m_regA[baseA + ins.A], self, fn, pc - 1, frameTraceIdx);
                        if ((uint)ins.C >= (uint)fldObj.StringFields.Length)
                            throw AbortAt(fn, pc - 1, frameTraceIdx, $"String field slot {ins.C} out of range for '{fldObj.Class.Name}' ({fldObj.StringFields.Length})");
                        string newVal = m_regS[baseS + ins.B];
                        if (ReferenceEquals(fldObj, TrackedIterationToken) && !string.Equals(fldObj.StringFields[ins.C], newVal, StringComparison.Ordinal))
                            TrackedIterationMutated = true;
                        fldObj.StringFields[ins.C] = newVal;
                        break;
                    }
                    case VmOpcode.SetFieldA:
                    {
                        var fldObj = RequireObj(regA[baseA + ins.A], self, fn, pc - 1, frameTraceIdx);
                        if ((uint)ins.C >= (uint)fldObj.RefFields.Length)
                            throw AbortAt(fn, pc - 1, frameTraceIdx, $"Ref field slot {ins.C} out of range for '{fldObj.Class.Name}' ({fldObj.RefFields.Length})");
                        var refVal = regA[baseA + ins.B];
                        if (TransientTrackedObject != null && ReferenceEquals(refVal, TransientTrackedObject))
                            TransientObjectEscaped = true;
                        if (ReferenceEquals(fldObj, TrackedIterationToken) && !ReferenceEquals(fldObj.RefFields[ins.C], refVal))
                            TrackedIterationMutated = true;
                        fldObj.RefFields[ins.C] = refVal;
                        break;
                    }

                    case VmOpcode.GetNativeField:
                    {
                        var field = (ZScriptFieldInfo)refConsts[ins.C]!;
                        var rawTarget = regA[baseA + ins.B];
                        var targetObj = rawTarget as ZScriptObject;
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
                                    : host is Weapon w ? w.Owner
                                    : host is Helion.World.Entities.Inventories.Powerups.PowerupBase pb ? pb.Owner
                                    : host is ZScriptPlayerAmmoProxy ap ? ap.Owner
                                    : host is Entity ent ? ent.Owner() : null;
                                regA[baseA + ins.A] = ownerEnt != null && !ownerEnt.IsDisposed
                                    ? (ownerEnt.ScriptInstance ?? (WorldContext as ZScriptWorldRuntime)?.GetOrWrapEntity(ownerEnt))
                                    : null;
                                break;
                            }
                            case ZScriptNativeFieldFastKind.ObjectDestroyed:
                                regD[baseD + ins.A] = targetObj == null || targetObj.IsDestroyed || (targetObj.NativeHost is Entity ed && ed.IsDisposed) ? 1L : 0L;
                                break;
                            case ZScriptNativeFieldFastKind.ActorFlags1Bit:
                                regD[baseD + ins.A] = targetObj is { IsDestroyed: false, NativeHost: Entity ef1 } && !ef1.IsDisposed && ef1.Definition != null && (ef1.Flags.Flags1 & field.FastFlagMask) != 0 ? 1L : 0L;
                                break;
                            case ZScriptNativeFieldFastKind.ActorFlags2Bit:
                                regD[baseD + ins.A] = targetObj is { IsDestroyed: false, NativeHost: Entity ef2 } && !ef2.IsDisposed && ef2.Definition != null && (ef2.Flags.Flags2 & field.FastFlagMask) != 0 ? 1L : 0L;
                                break;
                            case ZScriptNativeFieldFastKind.ActorFlags3Bit:
                                regD[baseD + ins.A] = targetObj is { IsDestroyed: false, NativeHost: Entity ef3 } && !ef3.IsDisposed && ef3.Definition != null && (ef3.Flags.Flags3 & field.FastFlagMask) != 0 ? 1L : 0L;
                                break;
                            case ZScriptNativeFieldFastKind.ActorAngle:
                                regF[baseF + ins.A] = targetObj is { IsDestroyed: false, NativeHost: Entity ea } && !ea.IsDisposed && ea.Definition != null ? ea.AngleRadians * ZScriptMath.RadToDeg : 0.0;
                                break;
                            case ZScriptNativeFieldFastKind.ActorPitch:
                                regF[baseF + ins.A] = targetObj is { IsDestroyed: false, NativeHost: Entity ep } && !ep.IsDisposed && ep.Definition != null ? -ep.PitchRadians * ZScriptMath.RadToDeg : 0.0;
                                break;
                            case ZScriptNativeFieldFastKind.ActorHealth:
                                regD[baseD + ins.A] = targetObj is { IsDestroyed: false, NativeHost: Entity eh } && !eh.IsDisposed && eh.Definition != null ? eh.Health : 0L;
                                break;
                            case ZScriptNativeFieldFastKind.ActorMoveDir:
                                regD[baseD + ins.A] = targetObj is { IsDestroyed: false, NativeHost: Entity em } && !em.IsDisposed && em.Definition != null ? em.MoveDirInt : 8L;
                                break;
                            case ZScriptNativeFieldFastKind.ActorCurState:
                                regA[baseA + ins.A] = targetObj is { IsDestroyed: false, NativeHost: Entity ecs } && !ecs.IsDisposed && ecs.Definition != null ? ecs.FrameState.Frame : null;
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
                                regA[baseA + ins.A] = spawnDef?.SpawnState is int spIdx ? WorldStatic.Frames[spIdx] : null;
                                break;
                            }
                            case ZScriptNativeFieldFastKind.ActorSeeState:
                                regA[baseA + ins.A] = targetObj is { IsDestroyed: false, NativeHost: Entity esee } && !esee.IsDisposed && esee.Definition?.SeeState is int seeIdx ? WorldStatic.Frames[seeIdx] : null;
                                break;
                            case ZScriptNativeFieldFastKind.ActorZDoomFlagBit:
                                regD[baseD + ins.A] = targetObj is { IsDestroyed: false, NativeHost: Entity ezd } && !ezd.IsDisposed && ezd.Definition != null && ((int)ezd.ZDoomFlags & field.FastFlagMask) != 0 ? 1L : 0L;
                                break;
                            case ZScriptNativeFieldFastKind.ActorRenderFlagBit:
                                regD[baseD + ins.A] = targetObj is { IsDestroyed: false, NativeHost: Entity erf } && !erf.IsDisposed && erf.Definition != null && (erf.RenderFlags & field.FastFlagMask) != 0 ? 1L : 0L;
                                break;
                            case ZScriptNativeFieldFastKind.ActorTarget:
                            {
                                Entity? tgt = targetObj is { IsDestroyed: false, NativeHost: Entity et } && !et.IsDisposed ? et.Target() : null;
                                regA[baseA + ins.A] = tgt != null && !tgt.IsDisposed
                                    ? (tgt.ScriptInstance ?? (WorldContext as ZScriptWorldRuntime)?.GetOrWrapEntity(tgt))
                                    : null;
                                break;
                            }
                            case ZScriptNativeFieldFastKind.ActorHeight:
                                regF[baseF + ins.A] = targetObj is { IsDestroyed: false, NativeHost: Entity eht } && !eht.IsDisposed ? eht.Height : 0.0;
                                break;
                            case ZScriptNativeFieldFastKind.StateSprite:
                                regD[baseD + ins.A] = rawTarget is EntityFrame fs ? fs.SpriteIndex : -1L;
                                break;
                            case ZScriptNativeFieldFastKind.StateFrame:
                                regD[baseD + ins.A] = rawTarget is EntityFrame ff ? ff.Frame : 0L;
                                break;
                            case ZScriptNativeFieldFastKind.StateTics:
                                regD[baseD + ins.A] = rawTarget is EntityFrame ft ? ft.Ticks : 0L;
                                break;
                            case ZScriptNativeFieldFastKind.StateNextState:
                                regA[baseA + ins.A] = rawTarget is EntityFrame fnSt && !fnSt.IsNullFrame ? fnSt.NextFrame : null;
                                break;
                            case ZScriptNativeFieldFastKind.CVarInt:
                            {
                                var cv = GetCachedCVar(field);
                                regD[baseD + ins.A] = cv != null ? cv.IntValue : 0L;
                                break;
                            }
                            case ZScriptNativeFieldFastKind.CVarBool:
                            {
                                var cv = GetCachedCVar(field);
                                regD[baseD + ins.A] = cv != null && cv.BoolValue ? 1L : 0L;
                                break;
                            }
                            case ZScriptNativeFieldFastKind.CVarFloat:
                            {
                                var cv = GetCachedCVar(field);
                                regF[baseF + ins.A] = cv != null ? cv.FloatValue : 0.0;
                                break;
                            }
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
                        var targetObj = regA[baseA + ins.A] as ZScriptObject;
                        if (field.FastKind == ZScriptNativeFieldFastKind.ActorRenderFlagBit)
                        {
                            if (targetObj is { IsDestroyed: false, NativeHost: Entity erf } && !erf.IsDisposed)
                            {
                                if (regD[baseD + ins.B] != 0)
                                    erf.RenderFlags |= field.FastFlagMask;
                                else
                                    erf.RenderFlags &= ~field.FastFlagMask;
                            }
                            break;
                        }
                        var val = ReadRegValue(field.Type.RegKind, ins.B, baseD, baseF, baseS, baseA);
                        if (TransientTrackedObject != null && ReferenceEquals(val.RefVal, TransientTrackedObject))
                            TransientObjectEscaped = true;
                        field.NativeSetter?.Invoke(this, targetObj, val);
                        break;
                    }

                    // Dynamic Array indexing (null-safe)
                    case VmOpcode.ArrayGetD:
                        m_regD[baseD + ins.A] = RequireArray(m_regA[baseA + ins.B], fn, pc - 1, frameTraceIdx).Get((int)m_regD[baseD + ins.C]).AsLong();
                        break;
                    case VmOpcode.ArrayGetF:
                        m_regF[baseF + ins.A] = RequireArray(m_regA[baseA + ins.B], fn, pc - 1, frameTraceIdx).Get((int)m_regD[baseD + ins.C]).AsDouble();
                        break;
                    case VmOpcode.ArrayGetS:
                        m_regS[baseS + ins.A] = RequireArray(m_regA[baseA + ins.B], fn, pc - 1, frameTraceIdx).Get((int)m_regD[baseD + ins.C]).AsString();
                        break;
                    case VmOpcode.ArrayGetA:
                        m_regA[baseA + ins.A] = RequireArray(m_regA[baseA + ins.B], fn, pc - 1, frameTraceIdx).Get((int)m_regD[baseD + ins.C]).RefVal;
                        break;
                    case VmOpcode.ArraySetD:
                        RequireArray(m_regA[baseA + ins.A], fn, pc - 1, frameTraceIdx).Set((int)m_regD[baseD + ins.B], ZScriptValue.FromInt(m_regD[baseD + ins.C]));
                        break;
                    case VmOpcode.ArraySetF:
                        RequireArray(m_regA[baseA + ins.A], fn, pc - 1, frameTraceIdx).Set((int)m_regD[baseD + ins.B], ZScriptValue.FromFloat(m_regF[baseF + ins.C]));
                        break;
                    case VmOpcode.ArraySetS:
                        RequireArray(m_regA[baseA + ins.A], fn, pc - 1, frameTraceIdx).Set((int)m_regD[baseD + ins.B], ZScriptValue.FromString(m_regS[baseS + ins.C]));
                        break;
                    case VmOpcode.ArraySetA:
                    {
                        var arrRefVal = regA[baseA + ins.C];
                        if (TransientTrackedObject != null && ReferenceEquals(arrRefVal, TransientTrackedObject))
                            TransientObjectEscaped = true;
                        RequireArray(regA[baseA + ins.A], fn, pc - 1, frameTraceIdx).Set((int)regD[baseD + ins.B], ZScriptValue.FromRef(arrRefVal));
                        break;
                    }

                    // Parameters & Calls
                    case VmOpcode.PushParamD: PushParamValue(ZScriptValue.FromInt(regD[baseD + ins.A]), fn, pc - 1, frameTraceIdx); break;
                    case VmOpcode.PushParamF: PushParamValue(ZScriptValue.FromFloat(regF[baseF + ins.A]), fn, pc - 1, frameTraceIdx); break;
                    case VmOpcode.PushParamS: PushParamValue(ZScriptValue.FromString(regS[baseS + ins.A]), fn, pc - 1, frameTraceIdx); break;
                    case VmOpcode.PushParamA: PushParamValue(ZScriptValue.FromRef(regA[baseA + ins.A]), fn, pc - 1, frameTraceIdx); break;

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
                        ZScriptObject? receiver = method.IsStatic ? null : regA[baseA + ins.C] as ZScriptObject;
                        var callArgs = m_paramStack.AsSpan(argStart, actualCount);
                        if (method.NativeImpl != null)
                        {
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
                        var receiver = RequireObj(regA[baseA + ins.B], self, fn, pc - 1, frameTraceIdx);
                        if ((uint)vtableIdx >= (uint)receiver.Class.VTable.Count)
                            throw AbortAt(fn, pc - 1, frameTraceIdx, $"Invalid vtable index {vtableIdx} on '{receiver.Class.Name}'");
                        var method = receiver.Class.VTable[vtableIdx];
                        if (method.IsNoOp)
                        {
                            m_returnCount = 0;
                            m_paramTop = argStart;
                            break;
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
                        var receiver = RequireObj(regA[baseA + ins.B], self, fn, pc - 1, frameTraceIdx);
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
                        var arr = RequireArray(regA[baseA + ins.B], fn, pc - 1, frameTraceIdx);
                        var callArgs = m_paramStack.AsSpan(argStart, actualCount);
                        if (TransientTrackedObject != null && ArgsContainTransient(callArgs))
                            TransientObjectEscaped = true;
                        m_returnCount = ExecuteArrayMethod(arr, ins.C, callArgs, m_returnValues);
                        m_paramTop = argStart;
                        break;
                    }
                    case VmOpcode.CallMapMethod:
                    {
                        int argCount = ins.A;
                        int argStart = Math.Max(0, m_paramTop - argCount);
                        int actualCount = m_paramTop - argStart;
                        var map = RequireMap(regA[baseA + ins.B], fn, pc - 1, frameTraceIdx);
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
                        string str = m_regS[baseS + ins.B] ?? string.Empty;
                        int argStart = Math.Max(0, m_paramTop - argCount);
                        int actualCount = m_paramTop - argStart;
                        var callArgs = m_paramStack.AsSpan(argStart, actualCount);
                        m_returnCount = ExecuteStringMethod(str, ins.C, callArgs, m_returnValues);
                        m_paramTop = argStart;
                        break;
                    }

                    // Return staging & retrieval (ins.C != 0 preserves destination register when slot missing)
                    case VmOpcode.SetRetD: outResults[ins.A] = ZScriptValue.FromInt(m_regD[baseD + ins.B]); break;
                    case VmOpcode.SetRetF: outResults[ins.A] = ZScriptValue.FromFloat(m_regF[baseF + ins.B]); break;
                    case VmOpcode.SetRetS: outResults[ins.A] = ZScriptValue.FromString(m_regS[baseS + ins.B]); break;
                    case VmOpcode.SetRetA: outResults[ins.A] = ZScriptValue.FromRef(m_regA[baseA + ins.B]); break;

                    case VmOpcode.GetRetD:
                        if (ins.B < m_returnCount) m_regD[baseD + ins.A] = m_returnValues[ins.B].AsLong();
                        else if (ins.C == 0) m_regD[baseD + ins.A] = 0;
                        break;
                    case VmOpcode.GetRetF:
                        if (ins.B < m_returnCount) m_regF[baseF + ins.A] = m_returnValues[ins.B].AsDouble();
                        else if (ins.C == 0) m_regF[baseF + ins.A] = 0.0;
                        break;
                    case VmOpcode.GetRetS:
                        if (ins.B < m_returnCount) m_regS[baseS + ins.A] = m_returnValues[ins.B].AsString();
                        else if (ins.C == 0) m_regS[baseS + ins.A] = string.Empty;
                        break;
                    case VmOpcode.GetRetA:
                        if (ins.B < m_returnCount) m_regA[baseA + ins.A] = m_returnValues[ins.B].RefVal;
                        else if (ins.C == 0) m_regA[baseA + ins.A] = null;
                        break;

                    case VmOpcode.Ret:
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
        if (ReferenceEquals(field.CachedCVarRuntime, rt))
            return field.CachedCVar;
        rt.TryGetCVar(field.Name, out var cv);
        field.CachedCVarRuntime = rt;
        field.CachedCVar = cv;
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

        if (method.NativeImpl != null)
        {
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
                if (receiver is { IsDestroyed: false, NativeHost: Entity ea } && !ea.IsDisposed && args.Length > 0)
                {
                    double rad = ZScriptMath.Normalize360(args[0].AsDouble()) * ZScriptMath.DegToRad;
                    int flags = args.Length > 1 ? args[1].AsInt() : 0;
                    ea.SetInterpolatedAngle(rad, interpolate: (flags & 1) != 0);
                }
                return true;
            case ZScriptNativeMethodFastKind.ActorSetPitch:
                resultCount = 0;
                if (receiver is { IsDestroyed: false, NativeHost: Entity ep } && !ep.IsDisposed && args.Length > 0)
                {
                    double rad = -args[0].AsDouble() * ZScriptMath.DegToRad;
                    int flags = args.Length > 1 ? args[1].AsInt() : 0;
                    bool interp = (flags & 1) != 0;
                    bool clamp = (flags & 2) != 0;
                    if (ep is Helion.World.Entities.Players.Player p)
                        p.SetScriptPitch(rad, interp, clamp);
                    else
                    {
                        if (clamp) rad = Math.Clamp(rad, -1.55, 1.55);
                        ep.SetInterpolatedPitch(rad, interp);
                    }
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
            default:
                resultCount = 0;
                return false;
        }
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

    private static void SetVectorComponent(object? vec, byte comp, double val)
    {
        switch (vec)
        {
            case ZScriptVec2 v2:
                if (comp == 0) v2.X = val; else v2.Y = val;
                break;
            case ZScriptVec3 v3:
                if (comp == 0) v3.X = val; else if (comp == 1) v3.Y = val; else v3.Z = val;
                break;
            case ZScriptVec4 v4:
                if (comp == 0) v4.X = val; else if (comp == 1) v4.Y = val; else if (comp == 2) v4.Z = val; else v4.W = val;
                break;
            case ZScriptQuat q:
                if (comp == 0) q.X = val; else if (comp == 1) q.Y = val; else if (comp == 2) q.Z = val; else q.W = val;
                break;
        }
    }

    private static object? AddVectors(object? a, object? b) => (a, b) switch
    {
        (ZScriptVec2 x, ZScriptVec2 y) => new ZScriptVec2(x.X + y.X, x.Y + y.Y),
        (ZScriptVec3 x, ZScriptVec3 y) => new ZScriptVec3(x.X + y.X, x.Y + y.Y, x.Z + y.Z),
        (ZScriptVec4 x, ZScriptVec4 y) => new ZScriptVec4(x.X + y.X, x.Y + y.Y, x.Z + y.Z, x.W + y.W),
        _ => a
    };

    private static object? SubVectors(object? a, object? b) => (a, b) switch
    {
        (ZScriptVec2 x, ZScriptVec2 y) => new ZScriptVec2(x.X - y.X, x.Y - y.Y),
        (ZScriptVec3 x, ZScriptVec3 y) => new ZScriptVec3(x.X - y.X, x.Y - y.Y, x.Z - y.Z),
        (ZScriptVec4 x, ZScriptVec4 y) => new ZScriptVec4(x.X - y.X, x.Y - y.Y, x.Z - y.Z, x.W - y.W),
        _ => a
    };

    private static object? ScaleVector(object? a, double s) => a switch
    {
        ZScriptVec2 x => new ZScriptVec2(x.X * s, x.Y * s),
        ZScriptVec3 x => new ZScriptVec3(x.X * s, x.Y * s, x.Z * s),
        ZScriptVec4 x => new ZScriptVec4(x.X * s, x.Y * s, x.Z * s, x.W * s),
        ZScriptQuat q => new ZScriptQuat(q.X * s, q.Y * s, q.Z * s, q.W * s),
        _ => a
    };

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
