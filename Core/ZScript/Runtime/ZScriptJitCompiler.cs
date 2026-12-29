using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using System.Threading;
using Helion.Geometry.Vectors;
using Helion.World;
using Helion.World.Entities;
using Helion.World.Entities.Definition.States;
using Helion.World.Entities.Inventories;

namespace Helion.ZScript.Runtime;

internal delegate int ZScriptJitDelegate(
    ZScriptVm vm,
    ZScriptObject? self,
    ReadOnlySpan<ZScriptValue> args,
    Span<ZScriptValue> outResults,
    ZScriptObject? invoker);

#if !AOT
public sealed partial class ZScriptVm
{
    private delegate int SpanLenDelegate(ReadOnlySpan<ZScriptValue> args);
    private delegate long ReadSpanIntDelegate(ReadOnlySpan<ZScriptValue> args, int idx);
    private delegate double ReadSpanFloatDelegate(ReadOnlySpan<ZScriptValue> args, int idx);
    private delegate string ReadSpanStringDelegate(ReadOnlySpan<ZScriptValue> args, int idx);
    private delegate object? ReadSpanRefDelegate(ReadOnlySpan<ZScriptValue> args, int idx);
    private delegate void SetRetDDelegate(Span<ZScriptValue> outRes, int slot, long val);
    private delegate void SetRetFDelegate(Span<ZScriptValue> outRes, int slot, double val);
    private delegate void SetRetSDelegate(Span<ZScriptValue> outRes, int slot, string val);
    private delegate void SetRetADelegate(Span<ZScriptValue> outRes, int slot, object? val);
    private delegate int EnterFrameDelegate(ZScriptVm vm, VmFunction fn, ZScriptObject? self, ZScriptObject? invoker, out ZScriptObject? prevInvoker, out ZScriptObject? activeInvoker);

    private static readonly ConcurrentQueue<VmFunction> s_jitQueue = new();
    private static int s_jitWorkerActive;

    internal static void EnqueueJitCompilation(VmFunction fn)
    {
        if (!RuntimeFeature.IsDynamicCodeCompiled)
            return;
        if (Interlocked.Exchange(ref fn.JitQueued, 1) != 0)
            return;
        s_jitQueue.Enqueue(fn);
        if (Interlocked.CompareExchange(ref s_jitWorkerActive, 1, 0) == 0)
            ThreadPool.UnsafeQueueUserWorkItem(static _ => DrainJitQueue(), null);
    }

    internal static ZScriptJitDelegate? TryCompileJitSync(VmFunction fn)
    {
        if (!RuntimeFeature.IsDynamicCodeCompiled)
            return null;
        var compiled = ZScriptJitCompiler.TryCompile(fn);
        if (compiled != null)
        {
            RuntimeHelpers.PrepareDelegate(compiled);
            Volatile.Write(ref fn.JitCode, compiled);
            Volatile.Write(ref fn.JitQueued, 1);
        }
        return compiled;
    }

    public static bool EnsureJitCompiled(VmFunction fn) =>
        Volatile.Read(ref fn.JitCode) != null || TryCompileJitSync(fn) != null;

    private static void DrainJitQueue()
    {
        while (true)
        {
            while (s_jitQueue.TryDequeue(out var fn))
            {
                var compiled = ZScriptJitCompiler.TryCompile(fn);
                if (compiled != null)
                {
                    RuntimeHelpers.PrepareDelegate(compiled);
                    Volatile.Write(ref fn.JitCode, compiled);
                }
            }
            Volatile.Write(ref s_jitWorkerActive, 0);
            if (s_jitQueue.IsEmpty || Interlocked.CompareExchange(ref s_jitWorkerActive, 1, 0) != 0)
                return;
        }
    }

    // =========================================================================
    // JIT Runtime Helpers (strongly-typed delegate MethodInfo refs — trim-safe)
    // =========================================================================

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static VmFunction JitGetMethodBytecode(object? methodObj) => ((ZScriptMethodInfo)methodObj!).Bytecode!;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ZScriptObject JitRequireObjAndWake(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, ZScriptObject? self, object? recvObj)
    {
        var r = vm.RequireObj(recvObj, self, fn, pc, frameIdx);
        if (r.IsTickQuiescent)
            vm.OnWakeTickQuiescent?.Invoke(r);
        return r;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static ZScriptObject? JitCastObjAndWake(ZScriptVm vm, object? recvObj)
    {
        if (recvObj is ZScriptObject r)
        {
            if (r.IsTickQuiescent)
                vm.OnWakeTickQuiescent?.Invoke(r);
            return r;
        }
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int JitPopParamStart(ZScriptVm vm, int argCount)
    {
        int start = Math.Max(0, vm.m_paramTop - argCount);
        vm.m_paramTop = start;
        return start;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitReadParamD(ZScriptVm vm, int idx) => vm.m_paramStack[idx].AsLong();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double JitReadParamF(ZScriptVm vm, int idx) => vm.m_paramStack[idx].AsDouble();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string JitReadParamS(ZScriptVm vm, int idx) => vm.m_paramStack[idx].AsString();
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object? JitReadParamA(ZScriptVm vm, int idx) => vm.m_paramStack[idx].RefVal;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetVmRetD(ZScriptVm vm, int slot, long val) => vm.m_returnValues[slot] = ZScriptValue.FromInt(val);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetVmRetF(ZScriptVm vm, int slot, double val) => vm.m_returnValues[slot] = ZScriptValue.FromFloat(val);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetVmRetS(ZScriptVm vm, int slot, string val) => vm.m_returnValues[slot] = ZScriptValue.FromString(val);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetVmRetA(ZScriptVm vm, int slot, object? val) => vm.m_returnValues[slot] = ZScriptValue.FromRef(val);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetVmRetCount(ZScriptVm vm, int count) => vm.m_returnCount = count;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object?[] JitGetRefConsts(VmFunction fn) => fn.RefConsts;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int JitGetArgsLen(ReadOnlySpan<ZScriptValue> args) => args.Length;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitReadArgD(ReadOnlySpan<ZScriptValue> args, int idx) => args[idx].AsLong();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double JitReadArgF(ReadOnlySpan<ZScriptValue> args, int idx) => args[idx].AsDouble();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string JitReadArgS(ReadOnlySpan<ZScriptValue> args, int idx) => args[idx].AsString();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object? JitReadArgA(ReadOnlySpan<ZScriptValue> args, int idx) => args[idx].RefVal;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int JitEnterFrame(ZScriptVm vm, VmFunction fn, ZScriptObject? self, ZScriptObject? invoker, out ZScriptObject? prevInvoker, out ZScriptObject? activeInvoker)
    {
        prevInvoker = vm.CurrentInvoker;
        activeInvoker = invoker ?? prevInvoker ?? self;
        vm.CurrentInvoker = activeInvoker;
        int idx = vm.m_callDepth;
        vm.m_activeFrameNames[idx] = fn.FullName;
        vm.m_callDepth = idx + 1;
        return idx;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitExitFrame(ZScriptVm vm, int frameTraceIdx, ZScriptObject? prevInvoker)
    {
        vm.m_callDepth = frameTraceIdx;
        vm.CurrentInvoker = prevInvoker;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitCheckLoopLimit(ZScriptVm vm, VmFunction fn, int targetPc, int frameTraceIdx, int step)
    {
        int next = vm.m_instructionCounter + step;
        vm.m_instructionCounter = next;
        if (next > vm.InstructionLimit)
        {
            vm.m_activeFrameNames[frameTraceIdx] = $"{fn.FullName} at {fn.Location.FileName}:{fn.GetLineAt(targetPc)}";
            throw vm.CreateAbort($"ZScript execution exceeded instruction limit ({vm.InstructionLimit})");
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitRefToBool(object? r) =>
        r != null && (r is not ZScriptObject zo || !zo.IsDestroyed) ? 1L : 0L;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitStringToBool(string? s) => !string.IsNullOrEmpty(s) ? 1L : 0L;

    private static string JitIntToString(long v) => ZScriptValuePools.FormatInt(v);
    private static string JitFloatToString(double v) => v.ToString("G", CultureInfo.InvariantCulture);
    private static string JitNameToString(ZScriptVm vm, long id) => vm.Program.Names.GetString((int)id);
    private static long JitStringToName(ZScriptVm vm, string? s) => vm.Program.Names.Intern(s);
    private static long JitStringToColor(string? s) => ZScriptColor.Parse(s);
    private static long JitStringToChar(string? s) => !string.IsNullOrEmpty(s) ? s[0] : 0L;
    private static string JitRefToString(object? r) => r?.ToString() ?? "null";

    private static long JitRefToName(ZScriptVm vm, object? rObj) => rObj switch
    {
        ZScriptClass rCls => vm.Program.Names.Intern(rCls.Name),
        null => 0L,
        _ => vm.Program.Names.Intern(rObj.ToString() ?? string.Empty)
    };

    private static object? JitVecClone(object? r) => r switch
    {
        ZScriptVec2 v2 => ReferenceEquals(v2, ZScriptVec2.SharedZero) ? v2 : v2.Clone(),
        ZScriptVec3 v3 => ReferenceEquals(v3, ZScriptVec3.SharedZero) ? v3 : v3.Clone(),
        ZScriptVec4 v4 => ReferenceEquals(v4, ZScriptVec4.SharedZero) ? v4 : v4.Clone(),
        ZScriptQuat q => q.Clone(),
        ZScriptObject so when so.Class.IsStruct => so.CloneStruct(),
        var other => other
    };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object? JitDynCastObj(object? val, object? targetClsObj) =>
        val is ZScriptObject obj && !obj.IsDestroyed && obj.Class.IsDescendantOf((ZScriptClass?)targetClsObj) ? obj : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object? JitDynCastClass(object? val, object? targetClsObj)
    {
        var targetCls = (ZScriptClass?)targetClsObj;
        return val is ZScriptClass cls && (targetCls == null || cls.IsDescendantOf(targetCls)) ? cls : null;
    }

    private static object? JitCastStrToClass(ZScriptVm vm, string? clsName, object? targetClsObj) =>
        vm.CastStringToClassFast(clsName, (ZScriptClass?)targetClsObj);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitIsType(ZScriptVm vm, object? val, object? targetRef) =>
        vm.MatchesTypeRef(val, targetRef) ? 1L : 0L;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitDivI(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, long lhs, long rhs)
    {
        if (rhs == 0) throw vm.AbortAt(fn, pc, frameIdx, "Integer division by zero");
        return lhs / rhs;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitDivU(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, long lhs, long rhs)
    {
        ulong ur = unchecked((ulong)(uint)rhs);
        if (ur == 0) throw vm.AbortAt(fn, pc, frameIdx, "Unsigned division by zero");
        return unchecked((long)((uint)lhs / ur));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitModI(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, long lhs, long rhs)
    {
        if (rhs == 0) throw vm.AbortAt(fn, pc, frameIdx, "Integer modulo by zero");
        return lhs % rhs;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitModU(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, long lhs, long rhs)
    {
        ulong ur = unchecked((ulong)(uint)rhs);
        if (ur == 0) throw vm.AbortAt(fn, pc, frameIdx, "Unsigned modulo by zero");
        return unchecked((long)((uint)lhs % ur));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitAbsI(long v) => Math.Abs(v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitMinI(long a, long b) => Math.Min(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitMaxI(long a, long b) => Math.Max(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double JitAbsF(double v) => Math.Abs(v);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double JitMinF(double a, double b) => Math.Min(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double JitMaxF(double a, double b) => Math.Max(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double JitPowF(double a, double b) => Math.Pow(a, b);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double JitAtan2Deg(double y, double x) => Math.Atan2(y, x) * (180.0 / Math.PI);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double JitFlop(int flop, double v) => EvalFlop((VmFlop)flop, v);

    private static object JitMakeVec2(double x, double y) => x == 0.0 && y == 0.0 ? ZScriptVec2.SharedZero : new ZScriptVec2(x, y);
    private static object JitMakeVec3(double x, double y, double z) => x == 0.0 && y == 0.0 && z == 0.0 ? ZScriptVec3.SharedZero : new ZScriptVec3(x, y, z);
    private static object JitMakeVec4(double x, double y, double z, double w) => x == 0.0 && y == 0.0 && z == 0.0 && w == 0.0 ? ZScriptVec4.SharedZero : new ZScriptVec4(x, y, z, w);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double JitVecGetComp(object? v, int c) => GetVectorComponent(v, (byte)c);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object? JitVecSetComp(object? v, int c, double val) => SetVectorComponent(v, (byte)c, val);
    private static object JitVecAdd(object? a, object? b) => AddVectors(a, b);
    private static object JitVecSub(object? a, object? b) => SubVectors(a, b);
    private static object JitVecMulScalar(object? v, double s) => ScaleVector(v, s);
    private static object JitVecDivScalar(object? v, double s) => ScaleVector(v, 1.0 / s);
    private static object JitVecNeg(object? v) => ScaleVector(v, -1.0);
    private static double JitVecDot(object? a, object? b) => DotVectors(a, b);
    private static object JitVecCross(object? a, object? b) => CrossVectors(a, b);
    private static double JitVecLen(object? v) => VectorLength(v);
    private static object JitVecUnit(object? v) => VectorUnit(v);
    private static long JitVecEq(object? a, object? b) => VectorsEqual(a, b) ? 1L : 0L;
    private static object JitQuatMul(object? a, object? b) => a is ZScriptQuat qa && b is ZScriptQuat qb ? ZScriptQuat.Multiply(qa, qb) : new ZScriptQuat();
    private static object JitQuatMulVec3(object? a, object? b) => a is ZScriptQuat qm && b is ZScriptVec3 vm3 ? ZScriptQuat.RotateVector(qm, vm3) : new ZScriptVec3();
    private static object JitQuatConj(object? a) => a is ZScriptQuat qc ? qc.Conjugate() : new ZScriptQuat();

    private static string JitConcatS(string? a, string? b) => (a ?? string.Empty) + (b ?? string.Empty);
    private static long JitLenS(string? s) => (s ?? string.Empty).Length;
    private static long JitEqS(string? a, string? b) => string.Equals(a, b, StringComparison.Ordinal) ? 1L : 0L;
    private static long JitEqSNoCase(string? a, string? b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ? 1L : 0L;
    private static long JitLtS(string? a, string? b) => string.CompareOrdinal(a, b) < 0 ? 1L : 0L;
    private static long JitLeS(string? a, string? b) => string.CompareOrdinal(a, b) <= 0 ? 1L : 0L;
    private static long JitCmp3S(string? a, string? b) => Math.Sign(string.CompareOrdinal(a, b));
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitCmp3I(long l, long r) => l < r ? -1L : (l > r ? 1L : 0L);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitApproxEqF(double l, double r) => Math.Abs(l - r) < 1e-6 ? 1L : 0L;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitCmp3F(double l, double r) => l < r ? -1L : (l > r ? 1L : 0L);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitOrderedF(double l, double r) => (!double.IsNaN(l) && !double.IsNaN(r)) ? 1L : 0L;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitEqA(object? a, object? b) => RefsEqual(a, b) ? 1L : 0L;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitNeA(object? a, object? b) => RefsEqual(a, b) ? 0L : 1L;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitNullCheck(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, object? r)
    {
        if (r == null || (r is ZScriptObject zo && zo.IsDestroyed))
            throw vm.AbortAt(fn, pc, frameIdx, "Tried to read from address zero (null reference)");
    }

    private static void JitThrowAbort(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, string msg) =>
        throw vm.AbortAt(fn, pc, frameIdx, msg);

    private static object? JitNewObj(ZScriptVm vm, object? desc)
    {
        if (desc is ZScriptFixedArraySpec fixedSpec)
        {
            if (fixedSpec.Dimensions is { Length: > 1 })
                return ZScriptArray.CreateFixed(fixedSpec.ElementType, fixedSpec.Dimensions);
            var arr = new ZScriptArray(fixedSpec.ElementType);
            arr.Resize(fixedSpec.Length);
            return arr;
        }
        if (desc is ZScriptType t)
            return t.Kind == ZScriptTypeKind.Array
                ? new ZScriptArray(t.ElementType ?? ZScriptType.Int)
                : new ZScriptMap(t.KeyType ?? ZScriptType.String, t.ElementType ?? ZScriptType.Int);
        if (desc is ZScriptPooledStructSpec pooledSpec)
            return vm.RentPooledStruct(pooledSpec);
        if (desc is ZScriptClass cls)
            return vm.CreateClassObject(cls);
        return null;
    }

    private static object? JitNewObjOffset(ZScriptVm vm, object? desc, int slotOffset)
    {
        if (desc is ZScriptPooledStructSpec pooledSpec)
            return vm.RentPooledStruct(pooledSpec, slotOffset);
        return JitNewObj(vm, desc);
    }

    private static object? JitNewObjDyn(ZScriptVm vm, int byString, object? refVal, string? strVal)
    {
        ZScriptClass? cls = byString == 1
            ? vm.Program.FindClass(strVal ?? string.Empty)
            : refVal as ZScriptClass;
        return cls != null ? vm.CreateClassObject(cls) : null;
    }

    private static object? JitLoadDefaultObj(ZScriptVm vm, ZScriptObject? self, object? fallbackClsObj)
    {
        var targetCls = (self != null && !self.IsDestroyed) ? self.Class : fallbackClsObj as ZScriptClass;
        return targetCls != null ? vm.GetDefaultObject(targetCls) : null;
    }

    // Script Fields
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitGetFieldI(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, ZScriptObject? self, object? obj, int slot)
    {
        var fldObj = vm.RequireObj(obj, self, fn, pc, frameIdx);
        if ((uint)slot >= (uint)fldObj.IntFields.Length)
            throw vm.AbortAt(fn, pc, frameIdx, $"Int field slot {slot} out of range for '{fldObj.Class.Name}' ({fldObj.IntFields.Length})");
        return fldObj.IntFields[slot];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double JitGetFieldF(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, ZScriptObject? self, object? obj, int slot)
    {
        var fldObj = vm.RequireObj(obj, self, fn, pc, frameIdx);
        if ((uint)slot >= (uint)fldObj.FloatFields.Length)
            throw vm.AbortAt(fn, pc, frameIdx, $"Float field slot {slot} out of range for '{fldObj.Class.Name}' ({fldObj.FloatFields.Length})");
        return fldObj.FloatFields[slot];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string JitGetFieldS(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, ZScriptObject? self, object? obj, int slot)
    {
        var fldObj = vm.RequireObj(obj, self, fn, pc, frameIdx);
        if ((uint)slot >= (uint)fldObj.StringFields.Length)
            throw vm.AbortAt(fn, pc, frameIdx, $"String field slot {slot} out of range for '{fldObj.Class.Name}' ({fldObj.StringFields.Length})");
        return fldObj.StringFields[slot];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object? JitGetFieldA(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, ZScriptObject? self, object? obj, int slot)
    {
        var fldObj = vm.RequireObj(obj, self, fn, pc, frameIdx);
        if ((uint)slot >= (uint)fldObj.RefFields.Length)
            throw vm.AbortAt(fn, pc, frameIdx, $"Ref field slot {slot} out of range for '{fldObj.Class.Name}' ({fldObj.RefFields.Length})");
        return fldObj.RefFields[slot];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetFieldI(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, ZScriptObject? self, object? obj, long val, int slot)
    {
        var fldObj = vm.RequireObj(obj, self, fn, pc, frameIdx);
        if ((uint)slot >= (uint)fldObj.IntFields.Length)
            throw vm.AbortAt(fn, pc, frameIdx, $"Int field slot {slot} out of range for '{fldObj.Class.Name}' ({fldObj.IntFields.Length})");
        bool changed = fldObj.IntFields[slot] != val;
        if (ReferenceEquals(fldObj, vm.TrackedIterationToken) && changed)
            vm.TrackedIterationMutated = true;
        fldObj.IntFields[slot] = val;
        if (changed)
        {
            if (fldObj.IsTickQuiescent)
                vm.OnWakeTickQuiescent?.Invoke(fldObj);
            if (fldObj.HasQuiescentFieldReaders)
            {
                fldObj.HasQuiescentFieldReaders = false;
                vm.OnWakeAllTickQuiescent?.Invoke();
            }
            if (fldObj.HasCheckReplacementReaders)
            {
                fldObj.HasCheckReplacementReaders = false;
                vm.OnInvalidateCheckReplacementCache?.Invoke();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetFieldF(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, ZScriptObject? self, object? obj, double val, int slot)
    {
        var fldObj = vm.RequireObj(obj, self, fn, pc, frameIdx);
        if ((uint)slot >= (uint)fldObj.FloatFields.Length)
            throw vm.AbortAt(fn, pc, frameIdx, $"Float field slot {slot} out of range for '{fldObj.Class.Name}' ({fldObj.FloatFields.Length})");
        bool changed = BitConverter.DoubleToInt64Bits(fldObj.FloatFields[slot]) != BitConverter.DoubleToInt64Bits(val);
        if (ReferenceEquals(fldObj, vm.TrackedIterationToken) && changed)
            vm.TrackedIterationMutated = true;
        fldObj.FloatFields[slot] = val;
        if (changed)
        {
            if (fldObj.IsTickQuiescent)
                vm.OnWakeTickQuiescent?.Invoke(fldObj);
            if (fldObj.HasQuiescentFieldReaders)
            {
                fldObj.HasQuiescentFieldReaders = false;
                vm.OnWakeAllTickQuiescent?.Invoke();
            }
            if (fldObj.HasCheckReplacementReaders)
            {
                fldObj.HasCheckReplacementReaders = false;
                vm.OnInvalidateCheckReplacementCache?.Invoke();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetFieldS(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, ZScriptObject? self, object? obj, string val, int slot)
    {
        var fldObj = vm.RequireObj(obj, self, fn, pc, frameIdx);
        if ((uint)slot >= (uint)fldObj.StringFields.Length)
            throw vm.AbortAt(fn, pc, frameIdx, $"String field slot {slot} out of range for '{fldObj.Class.Name}' ({fldObj.StringFields.Length})");
        bool changed = !string.Equals(fldObj.StringFields[slot], val, StringComparison.Ordinal);
        if (ReferenceEquals(fldObj, vm.TrackedIterationToken) && changed)
            vm.TrackedIterationMutated = true;
        fldObj.StringFields[slot] = val;
        if (changed)
        {
            if (fldObj.IsTickQuiescent)
                vm.OnWakeTickQuiescent?.Invoke(fldObj);
            if (fldObj.HasQuiescentFieldReaders)
            {
                fldObj.HasQuiescentFieldReaders = false;
                vm.OnWakeAllTickQuiescent?.Invoke();
            }
            if (fldObj.HasCheckReplacementReaders)
            {
                fldObj.HasCheckReplacementReaders = false;
                vm.OnInvalidateCheckReplacementCache?.Invoke();
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetFieldA(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, ZScriptObject? self, object? obj, object? refVal, int slot)
    {
        var fldObj = vm.RequireObj(obj, self, fn, pc, frameIdx);
        if ((uint)slot >= (uint)fldObj.RefFields.Length)
            throw vm.AbortAt(fn, pc, frameIdx, $"Ref field slot {slot} out of range for '{fldObj.Class.Name}' ({fldObj.RefFields.Length})");
        var existing = fldObj.RefFields[slot];
        if (ReferenceEquals(existing, refVal))
            return;
        if (existing is ZScriptVec3 oldV3 && refVal is ZScriptVec3 newV3 &&
            oldV3.X == newV3.X && oldV3.Y == newV3.Y && oldV3.Z == newV3.Z)
            return;
        if (existing is ZScriptVec2 oldV2 && refVal is ZScriptVec2 newV2 &&
            oldV2.X == newV2.X && oldV2.Y == newV2.Y)
            return;
        if (fldObj.IsPooledLocalStruct)
        {
            if (existing is ZScriptVec3 dstV3 && !dstV3.IsShared && refVal is ZScriptVec3 srcV3)
            {
                dstV3.X = srcV3.X; dstV3.Y = srcV3.Y; dstV3.Z = srcV3.Z;
                return;
            }
            if (existing is ZScriptVec2 dstV2 && !dstV2.IsShared && refVal is ZScriptVec2 srcV2)
            {
                dstV2.X = srcV2.X; dstV2.Y = srcV2.Y;
                return;
            }
            if (existing is ZScriptVec4 dstV4 && !dstV4.IsShared && refVal is ZScriptVec4 srcV4)
            {
                dstV4.X = srcV4.X; dstV4.Y = srcV4.Y; dstV4.Z = srcV4.Z; dstV4.W = srcV4.W;
                return;
            }
        }
        refVal = ZScriptValuePools.EnsureMutableVec(refVal);
        if (ReferenceEquals(fldObj, vm.TrackedIterationToken))
            vm.TrackedIterationMutated = true;
        if (refVal is ZScriptArray assignedArr)
            assignedArr.AssignOwner(fldObj);
        fldObj.RefFields[slot] = refVal;
        if (fldObj.IsTickQuiescent)
            vm.OnWakeTickQuiescent?.Invoke(fldObj);
        if (fldObj.HasQuiescentFieldReaders)
        {
            fldObj.HasQuiescentFieldReaders = false;
            vm.OnWakeAllTickQuiescent?.Invoke();
        }
        if (fldObj.HasCheckReplacementReaders)
        {
            fldObj.HasCheckReplacementReaders = false;
            vm.OnInvalidateCheckReplacementCache?.Invoke();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetFieldAClonedVec(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, ZScriptObject? self, object? obj, object? srcVal, int slot)
    {
        var fldObj = vm.RequireObj(obj, self, fn, pc, frameIdx);
        if ((uint)slot >= (uint)fldObj.RefFields.Length)
            throw vm.AbortAt(fn, pc, frameIdx, $"Ref field slot {slot} out of range for '{fldObj.Class.Name}' ({fldObj.RefFields.Length})");
        if (fldObj.IsPooledLocalStruct)
        {
            var existing = fldObj.RefFields[slot];
            if (existing is ZScriptVec3 dstV3 && !dstV3.IsShared && srcVal is ZScriptVec3 srcV3)
            {
                dstV3.X = srcV3.X; dstV3.Y = srcV3.Y; dstV3.Z = srcV3.Z;
                return;
            }
            if (existing is ZScriptVec2 dstV2 && !dstV2.IsShared && srcVal is ZScriptVec2 srcV2)
            {
                dstV2.X = srcV2.X; dstV2.Y = srcV2.Y;
                return;
            }
            if (existing is ZScriptVec4 dstV4 && !dstV4.IsShared && srcVal is ZScriptVec4 srcV4)
            {
                dstV4.X = srcV4.X; dstV4.Y = srcV4.Y; dstV4.Z = srcV4.Z; dstV4.W = srcV4.W;
                return;
            }
        }
        JitSetFieldA(vm, fn, pc, frameIdx, self, fldObj, JitVecClone(srcVal), slot);
    }

    // Peephole zero-alloc Actor.pos / Actor.vel copy into script field or array slot
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitCopyActorVec3ToField(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, ZScriptObject? self, object? dstObj, object? actorObj, int slot, int isVel)
    {
        var fldObj = vm.RequireObj(dstObj, self, fn, pc, frameIdx);
        if ((uint)slot >= (uint)fldObj.RefFields.Length)
            throw vm.AbortAt(fn, pc, frameIdx, $"Ref field slot {slot} out of range for '{fldObj.Class.Name}' ({fldObj.RefFields.Length})");
        double vx = 0, vy = 0, vz = 0;
        if (actorObj is ZScriptObject { IsDestroyed: false, IsDefaultObject: false, NativeHost: Entity e } && !e.IsDisposed)
        {
            var vec = isVel != 0 ? e.Velocity : e.Position;
            vx = vec.X; vy = vec.Y; vz = vec.Z;
        }
        if (fldObj.RefFields[slot] is ZScriptVec3 existing && !existing.IsShared)
        {
            bool changed = existing.X != vx || existing.Y != vy || existing.Z != vz;
            existing.X = vx; existing.Y = vy; existing.Z = vz;
            if (changed)
            {
                if (ReferenceEquals(fldObj, vm.TrackedIterationToken)) vm.TrackedIterationMutated = true;
                if (fldObj.IsTickQuiescent) vm.OnWakeTickQuiescent?.Invoke(fldObj);
                if (fldObj.HasQuiescentFieldReaders)
                {
                    fldObj.HasQuiescentFieldReaders = false;
                    vm.OnWakeAllTickQuiescent?.Invoke();
                }
                if (fldObj.HasCheckReplacementReaders)
                {
                    fldObj.HasCheckReplacementReaders = false;
                    vm.OnInvalidateCheckReplacementCache?.Invoke();
                }
            }
            return;
        }
        fldObj.RefFields[slot] = new ZScriptVec3(vx, vy, vz);
        if (ReferenceEquals(fldObj, vm.TrackedIterationToken)) vm.TrackedIterationMutated = true;
        if (fldObj.IsTickQuiescent) vm.OnWakeTickQuiescent?.Invoke(fldObj);
        if (fldObj.HasQuiescentFieldReaders)
        {
            fldObj.HasQuiescentFieldReaders = false;
            vm.OnWakeAllTickQuiescent?.Invoke();
        }
        if (fldObj.HasCheckReplacementReaders)
        {
            fldObj.HasCheckReplacementReaders = false;
            vm.OnInvalidateCheckReplacementCache?.Invoke();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitCopyActorVec3ToArray(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, object? arrObj, long idx, object? actorObj, int isVel)
    {
        var setArr = vm.RequireArray(arrObj, fn, pc, frameIdx);
        double vx = 0, vy = 0, vz = 0;
        if (actorObj is ZScriptObject { IsDestroyed: false, IsDefaultObject: false, NativeHost: Entity e } && !e.IsDisposed)
        {
            var vec = isVel != 0 ? e.Velocity : e.Position;
            vx = vec.X; vy = vec.Y; vz = vec.Z;
        }
        setArr.SetVec3InPlace((int)idx, vx, vy, vz);
        if (setArr.OwnerObject is { IsTickQuiescent: true } setOwner)
            vm.OnWakeTickQuiescent?.Invoke(setOwner);
        if (setArr.OwnerObject is { HasCheckReplacementReaders: true } setCr)
        {
            setCr.HasCheckReplacementReaders = false;
            vm.OnInvalidateCheckReplacementCache?.Invoke();
        }
    }

    // Peephole zero-alloc MakeVec2/MakeVec3/VecMulScalar directly into an existing mutable vector field
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetFieldVec2(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, ZScriptObject? self, object? dstObj, int slot, double vx, double vy)
    {
        var fldObj = vm.RequireObj(dstObj, self, fn, pc, frameIdx);
        if ((uint)slot >= (uint)fldObj.RefFields.Length)
            throw vm.AbortAt(fn, pc, frameIdx, $"Ref field slot {slot} out of range for '{fldObj.Class.Name}' ({fldObj.RefFields.Length})");
        if (fldObj.RefFields[slot] is ZScriptVec2 existing && !existing.IsShared)
        {
            bool changed = existing.X != vx || existing.Y != vy;
            existing.X = vx; existing.Y = vy;
            if (changed)
            {
                if (ReferenceEquals(fldObj, vm.TrackedIterationToken)) vm.TrackedIterationMutated = true;
                if (fldObj.IsTickQuiescent) vm.OnWakeTickQuiescent?.Invoke(fldObj);
                if (fldObj.HasQuiescentFieldReaders)
                {
                    fldObj.HasQuiescentFieldReaders = false;
                    vm.OnWakeAllTickQuiescent?.Invoke();
                }
                if (fldObj.HasCheckReplacementReaders)
                {
                    fldObj.HasCheckReplacementReaders = false;
                    vm.OnInvalidateCheckReplacementCache?.Invoke();
                }
            }
            return;
        }
        fldObj.RefFields[slot] = new ZScriptVec2(vx, vy);
        if (ReferenceEquals(fldObj, vm.TrackedIterationToken)) vm.TrackedIterationMutated = true;
        if (fldObj.IsTickQuiescent) vm.OnWakeTickQuiescent?.Invoke(fldObj);
        if (fldObj.HasQuiescentFieldReaders)
        {
            fldObj.HasQuiescentFieldReaders = false;
            vm.OnWakeAllTickQuiescent?.Invoke();
        }
        if (fldObj.HasCheckReplacementReaders)
        {
            fldObj.HasCheckReplacementReaders = false;
            vm.OnInvalidateCheckReplacementCache?.Invoke();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetFieldVec3(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, ZScriptObject? self, object? dstObj, int slot, double vx, double vy, double vz)
    {
        var fldObj = vm.RequireObj(dstObj, self, fn, pc, frameIdx);
        if ((uint)slot >= (uint)fldObj.RefFields.Length)
            throw vm.AbortAt(fn, pc, frameIdx, $"Ref field slot {slot} out of range for '{fldObj.Class.Name}' ({fldObj.RefFields.Length})");
        if (fldObj.RefFields[slot] is ZScriptVec3 existing && !existing.IsShared)
        {
            bool changed = existing.X != vx || existing.Y != vy || existing.Z != vz;
            existing.X = vx; existing.Y = vy; existing.Z = vz;
            if (changed)
            {
                if (ReferenceEquals(fldObj, vm.TrackedIterationToken)) vm.TrackedIterationMutated = true;
                if (fldObj.IsTickQuiescent) vm.OnWakeTickQuiescent?.Invoke(fldObj);
                if (fldObj.HasQuiescentFieldReaders)
                {
                    fldObj.HasQuiescentFieldReaders = false;
                    vm.OnWakeAllTickQuiescent?.Invoke();
                }
                if (fldObj.HasCheckReplacementReaders)
                {
                    fldObj.HasCheckReplacementReaders = false;
                    vm.OnInvalidateCheckReplacementCache?.Invoke();
                }
            }
            return;
        }
        fldObj.RefFields[slot] = new ZScriptVec3(vx, vy, vz);
        if (ReferenceEquals(fldObj, vm.TrackedIterationToken)) vm.TrackedIterationMutated = true;
        if (fldObj.IsTickQuiescent) vm.OnWakeTickQuiescent?.Invoke(fldObj);
        if (fldObj.HasQuiescentFieldReaders)
        {
            fldObj.HasQuiescentFieldReaders = false;
            vm.OnWakeAllTickQuiescent?.Invoke();
        }
        if (fldObj.HasCheckReplacementReaders)
        {
            fldObj.HasCheckReplacementReaders = false;
            vm.OnInvalidateCheckReplacementCache?.Invoke();
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetFieldVecMulScalar(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, ZScriptObject? self, object? dstObj, int slot, object? vecObj, double scalar)
    {
        if (vecObj is ZScriptVec3 v3)
        {
            JitSetFieldVec3(vm, fn, pc, frameIdx, self, dstObj, slot, v3.X * scalar, v3.Y * scalar, v3.Z * scalar);
            return;
        }
        if (vecObj is ZScriptVec2 v2)
        {
            JitSetFieldVec2(vm, fn, pc, frameIdx, self, dstObj, slot, v2.X * scalar, v2.Y * scalar);
            return;
        }
        JitSetFieldA(vm, fn, pc, frameIdx, self, dstObj, JitVecMulScalar(vecObj, scalar), slot);
    }

    // Native Field Getters (specialized per FastKind at JIT compile time)
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitGetActorFlag1(ZScriptVm vm, object? target, object? fieldObj, int mask)
    {
        if (target is ZScriptObject obj)
        {
            if (obj.IsDefaultObject) return vm.GetDefaultNativeFieldValue((ZScriptFieldInfo)fieldObj!, obj).AsLong();
            if (!obj.IsDestroyed && obj.NativeHost is Entity e && !e.IsDisposed && e.Definition != null)
                return (e.Flags.Flags1 & mask) != 0 ? 1L : 0L;
        }
        return 0L;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitGetActorFlag2(ZScriptVm vm, object? target, object? fieldObj, int mask)
    {
        if (target is ZScriptObject obj)
        {
            if (obj.IsDefaultObject) return vm.GetDefaultNativeFieldValue((ZScriptFieldInfo)fieldObj!, obj).AsLong();
            if (!obj.IsDestroyed && obj.NativeHost is Entity e && !e.IsDisposed && e.Definition != null)
                return (e.Flags.Flags2 & mask) != 0 ? 1L : 0L;
        }
        return 0L;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitGetActorFlag3(ZScriptVm vm, object? target, object? fieldObj, int mask)
    {
        if (target is ZScriptObject obj)
        {
            if (obj.IsDefaultObject) return vm.GetDefaultNativeFieldValue((ZScriptFieldInfo)fieldObj!, obj).AsLong();
            if (!obj.IsDestroyed && obj.NativeHost is Entity e && !e.IsDisposed && e.Definition != null)
                return (e.Flags.Flags3 & mask) != 0 ? 1L : 0L;
        }
        return 0L;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitGetActorZDoomFlag(ZScriptVm vm, object? target, object? fieldObj, int mask)
    {
        if (target is ZScriptObject obj)
        {
            if (obj.IsDefaultObject) return vm.GetDefaultNativeFieldValue((ZScriptFieldInfo)fieldObj!, obj).AsLong();
            if (!obj.IsDestroyed && obj.NativeHost is Entity e && !e.IsDisposed && e.Definition != null)
                return ((int)e.ZDoomFlags & mask) != 0 ? 1L : 0L;
        }
        return 0L;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitGetActorRenderFlag(ZScriptVm vm, object? target, object? fieldObj, int mask)
    {
        if (target is ZScriptObject obj)
        {
            if (obj.IsDefaultObject) return vm.GetDefaultNativeFieldValue((ZScriptFieldInfo)fieldObj!, obj).AsLong();
            if (!obj.IsDestroyed && obj.NativeHost is Entity e && !e.IsDisposed && e.Definition != null)
                return (e.RenderFlags & mask) != 0 ? 1L : 0L;
        }
        return 0L;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitGetNativeFastD(ZScriptVm vm, object? rawTarget, object? fieldObj, int fastKind)
    {
        var targetObj = rawTarget as ZScriptObject;
        if (targetObj != null && targetObj.IsDefaultObject)
            return vm.GetDefaultNativeFieldValue((ZScriptFieldInfo)fieldObj!, targetObj).AsLong();
        return (ZScriptNativeFieldFastKind)fastKind switch
        {
            ZScriptNativeFieldFastKind.ObjectDestroyed => targetObj == null || targetObj.IsDestroyed || (targetObj.NativeHost is Entity ed && ed.IsDisposed) ? 1L : 0L,
            ZScriptNativeFieldFastKind.ActorHealth => targetObj is { IsDestroyed: false, NativeHost: Entity eh } && !eh.IsDisposed && eh.Definition != null ? eh.Health : 0L,
            ZScriptNativeFieldFastKind.ActorMoveDir => targetObj is { IsDestroyed: false, NativeHost: Entity em } && !em.IsDisposed && em.Definition != null ? em.MoveDirInt : 8L,
            ZScriptNativeFieldFastKind.ActorTics => targetObj is { IsDestroyed: false, NativeHost: Entity etc } && !etc.IsDisposed ? etc.GetEffectiveCurrentTick() : 0L,
            ZScriptNativeFieldFastKind.ActorWaterLevel => targetObj is { IsDestroyed: false, NativeHost: Entity ewl } && !ewl.IsDisposed ? (long)ewl.WaterSubmersionLevel : 0L,
            ZScriptNativeFieldFastKind.StateSprite => rawTarget is EntityFrame fs ? fs.SpriteIndex : -1L,
            ZScriptNativeFieldFastKind.StateFrame => rawTarget is EntityFrame ff ? ff.Frame : 0L,
            ZScriptNativeFieldFastKind.StateTics => rawTarget is EntityFrame ft ? ft.Ticks : 0L,
            ZScriptNativeFieldFastKind.CVarInt => vm.GetCachedCVar((ZScriptFieldInfo)fieldObj!)?.IntValue ?? 0L,
            ZScriptNativeFieldFastKind.CVarBool => vm.GetCachedCVar((ZScriptFieldInfo)fieldObj!) is { BoolValue: true } ? 1L : 0L,
            ZScriptNativeFieldFastKind.LevelMapTime => (vm.WorldContext as ZScriptWorldRuntime)?.World.LevelTime ?? 0L,
            ZScriptNativeFieldFastKind.ActorSprite => targetObj is { IsDestroyed: false, NativeHost: Entity espr } && !espr.IsDisposed
                ? (espr.ScriptSpriteIndex >= 0 ? espr.ScriptSpriteIndex : espr.FrameState.Frame.SpriteIndex)
                : 0L,
            _ => ((ZScriptFieldInfo)fieldObj!).NativeGetter?.Invoke(vm, targetObj).AsLong() ?? 0L
        };
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double JitGetNativeFastF(ZScriptVm vm, object? rawTarget, object? fieldObj, int fastKind)
    {
        var targetObj = rawTarget as ZScriptObject;
        if (targetObj != null && targetObj.IsDefaultObject)
            return vm.GetDefaultNativeFieldValue((ZScriptFieldInfo)fieldObj!, targetObj).AsDouble();
        return (ZScriptNativeFieldFastKind)fastKind switch
        {
            ZScriptNativeFieldFastKind.ActorAngle => targetObj is { IsDestroyed: false, NativeHost: Entity ea } && !ea.IsDisposed && ea.Definition != null ? ea.AngleRadians * ZScriptMath.RadToDeg : 0.0,
            ZScriptNativeFieldFastKind.ActorPitch => targetObj is { IsDestroyed: false, NativeHost: Entity ep } && !ep.IsDisposed && ep.Definition != null ? -ep.PitchRadians * ZScriptMath.RadToDeg : 0.0,
            ZScriptNativeFieldFastKind.ActorHeight => targetObj is { IsDestroyed: false, NativeHost: Entity eht } && !eht.IsDisposed ? eht.Height : 0.0,
            ZScriptNativeFieldFastKind.ActorPosX => targetObj is { IsDestroyed: false, NativeHost: Entity epx } && !epx.IsDisposed ? epx.Position.X : 0.0,
            ZScriptNativeFieldFastKind.ActorPosY => targetObj is { IsDestroyed: false, NativeHost: Entity epy } && !epy.IsDisposed ? epy.Position.Y : 0.0,
            ZScriptNativeFieldFastKind.ActorPosZ => targetObj is { IsDestroyed: false, NativeHost: Entity epz } && !epz.IsDisposed ? epz.Position.Z : 0.0,
            ZScriptNativeFieldFastKind.ActorVelX => targetObj is { IsDestroyed: false, NativeHost: Entity evx } && !evx.IsDisposed ? evx.Velocity.X : 0.0,
            ZScriptNativeFieldFastKind.ActorVelY => targetObj is { IsDestroyed: false, NativeHost: Entity evy } && !evy.IsDisposed ? evy.Velocity.Y : 0.0,
            ZScriptNativeFieldFastKind.ActorVelZ => targetObj is { IsDestroyed: false, NativeHost: Entity evz } && !evz.IsDisposed ? evz.Velocity.Z : 0.0,
            ZScriptNativeFieldFastKind.ActorScaleX => targetObj is { IsDestroyed: false, NativeHost: Entity esx } && !esx.IsDisposed ? esx.Scale.X : 1.0,
            ZScriptNativeFieldFastKind.ActorScaleY => targetObj is { IsDestroyed: false, NativeHost: Entity esy } && !esy.IsDisposed ? esy.Scale.Y : 1.0,
            ZScriptNativeFieldFastKind.ActorAlpha => targetObj is { IsDestroyed: false, NativeHost: Entity eal } && !eal.IsDisposed ? eal.Alpha : 1.0,
            ZScriptNativeFieldFastKind.ActorRoll => targetObj is { IsDestroyed: false, NativeHost: Entity erl } && !erl.IsDisposed ? erl.RollRadians * ZScriptMath.RadToDeg : 0.0,
            ZScriptNativeFieldFastKind.ActorSpeed => targetObj is { IsDestroyed: false, NativeHost: Entity esp } && !esp.IsDisposed ? esp.MonsterMovementSpeed : 0.0,
            ZScriptNativeFieldFastKind.ActorRadius => targetObj is { IsDestroyed: false, NativeHost: Entity erad } && !erad.IsDisposed ? erad.Radius : 0.0,
            ZScriptNativeFieldFastKind.CVarFloat => vm.GetCachedCVar((ZScriptFieldInfo)fieldObj!)?.FloatValue ?? 0.0,
            _ => ((ZScriptFieldInfo)fieldObj!).NativeGetter?.Invoke(vm, targetObj).AsDouble() ?? 0.0
        };
    }

    private static string JitGetNativeSlowS(ZScriptVm vm, object? rawTarget, object? fieldObj)
    {
        var field = (ZScriptFieldInfo)fieldObj!;
        var targetObj = rawTarget as ZScriptObject;
        if (targetObj != null && targetObj.IsDefaultObject)
            return vm.GetDefaultNativeFieldValue(field, targetObj).AsString();
        return field.NativeGetter?.Invoke(vm, targetObj).AsString() ?? string.Empty;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object? JitGetNativeFastA(ZScriptVm vm, object? rawTarget, object? fieldObj, int fastKind)
    {
        var targetObj = rawTarget as ZScriptObject;
        if (targetObj != null && targetObj.IsDefaultObject)
            return vm.GetDefaultNativeFieldValue((ZScriptFieldInfo)fieldObj!, targetObj).RefVal;
        switch ((ZScriptNativeFieldFastKind)fastKind)
        {
            case ZScriptNativeFieldFastKind.ActorTarget:
            {
                Entity? tgt = targetObj is { IsDestroyed: false, NativeHost: Entity et } && !et.IsDisposed ? et.Target() : null;
                return tgt != null && !tgt.IsDisposed ? (tgt.ScriptInstance ?? (vm.WorldContext as ZScriptWorldRuntime)?.GetOrWrapEntity(tgt)) : null;
            }
            case ZScriptNativeFieldFastKind.ActorCurState:
                return targetObj is { IsDestroyed: false, NativeHost: Entity ecs } && !ecs.IsDisposed && ecs.Definition != null ? ecs.FrameState.Frame : null;
            case ZScriptNativeFieldFastKind.StateNextState:
                return rawTarget is EntityFrame fnSt &&
                    !fnSt.IsNullFrame &&
                    fnSt.BranchType != Helion.Resources.Definitions.Decorate.States.ActorStateBranch.Stop &&
                    fnSt.BranchType != Helion.Resources.Definitions.Decorate.States.ActorStateBranch.Fail &&
                    !fnSt.NextFrame.IsNullFrame
                    ? fnSt.NextFrame
                    : null;
            case ZScriptNativeFieldFastKind.ActorPos:
                return targetObj is { IsDestroyed: false, NativeHost: Entity epv } && !epv.IsDisposed ? epv.GetCachedScriptPos() : ZScriptVec3.SharedZero;
            case ZScriptNativeFieldFastKind.ActorVel:
                return targetObj is { IsDestroyed: false, NativeHost: Entity evv } && !evv.IsDisposed ? evv.GetCachedScriptVel() : ZScriptVec3.SharedZero;
            case ZScriptNativeFieldFastKind.ActorMaster:
            {
                Entity? m = targetObj is { IsDestroyed: false, NativeHost: Entity ems } && !ems.IsDisposed ? ems.Master() : null;
                return m != null && !m.IsDisposed ? (m.ScriptInstance ?? (vm.WorldContext as ZScriptWorldRuntime)?.GetOrWrapEntity(m)) : null;
            }
            case ZScriptNativeFieldFastKind.ActorTracer:
            {
                Entity? tr = targetObj is { IsDestroyed: false, NativeHost: Entity etr } && !etr.IsDisposed ? etr.Tracer() : null;
                return tr != null && !tr.IsDisposed ? (tr.ScriptInstance ?? (vm.WorldContext as ZScriptWorldRuntime)?.GetOrWrapEntity(tr)) : null;
            }
            case ZScriptNativeFieldFastKind.InventoryOwner:
            {
                object? host = targetObj?.NativeHost;
                Entity? ownerEnt = host is ZScriptAttachedInventory att ? att.Owner
                    : host is Weapon w ? (w.IsDetached ? null : w.Owner)
                    : host is Helion.World.Entities.Inventories.Powerups.PowerupBase pb ? pb.Owner
                    : host is ZScriptPlayerAmmoProxy ap ? ap.Owner
                    : host is Entity ent ? ent.Owner() : null;
                return ownerEnt != null && !ownerEnt.IsDisposed ? (ownerEnt.ScriptInstance ?? (vm.WorldContext as ZScriptWorldRuntime)?.GetOrWrapEntity(ownerEnt)) : null;
            }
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
                return spawnDef?.SpawnState is int spIdx ? WorldStatic.Frames[spIdx] : null;
            }
            case ZScriptNativeFieldFastKind.ActorSeeState:
                return targetObj is { IsDestroyed: false, NativeHost: Entity esee } && !esee.IsDisposed && esee.Definition?.SeeState is int seeIdx ? WorldStatic.Frames[seeIdx] : null;
            case ZScriptNativeFieldFastKind.ActorCeilingPic:
            {
                var rt = vm.WorldContext as ZScriptWorldRuntime;
                int texIdx = targetObj is { IsDestroyed: false, NativeHost: Entity ecp } && !ecp.IsDisposed ? (ecp.LowestCeilingSector ?? ecp.Sector).Ceiling.TextureHandle : 0;
                return rt?.CreateTextureId(texIdx);
            }
            case ZScriptNativeFieldFastKind.ActorFloorPic:
            {
                var rt = vm.WorldContext as ZScriptWorldRuntime;
                int texIdx = targetObj is { IsDestroyed: false, NativeHost: Entity efp } && !efp.IsDisposed ? (efp.HighestFloorSector ?? efp.Sector).Floor.TextureHandle : 0;
                return rt?.CreateTextureId(texIdx);
            }
            case ZScriptNativeFieldFastKind.GlobalSkyFlatNum:
                return (vm.WorldContext as ZScriptWorldRuntime)?.GetSkyFlatTextureId();
            default:
                return ((ZScriptFieldInfo)fieldObj!).NativeGetter?.Invoke(vm, targetObj).RefVal;
        }
    }

    // Native Field Setters
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetNativeFastD(ZScriptVm vm, object? target, object? fieldObj, int fastKind, int mask, long val)
    {
        var targetObj = target as ZScriptObject;
        switch ((ZScriptNativeFieldFastKind)fastKind)
        {
            case ZScriptNativeFieldFastKind.ActorRenderFlagBit:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity erf } && !erf.IsDisposed)
                {
                    if (val != 0) erf.RenderFlags |= mask;
                    else erf.RenderFlags &= ~mask;
                }
                return;
            case ZScriptNativeFieldFastKind.ActorTics:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity etc } && !etc.IsDisposed) { etc.WakeForTick(); etc.FrameState.CurrentTick = (int)val; }
                return;
            case ZScriptNativeFieldFastKind.ActorHealth:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity ehl } && !ehl.IsDisposed) ehl.Health = (int)val;
                return;
            case ZScriptNativeFieldFastKind.ActorMoveDir:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity emd } && !emd.IsDisposed) emd.MoveDirInt = (int)val;
                return;
            case ZScriptNativeFieldFastKind.ActorSprite:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity espr } && !espr.IsDisposed) espr.ScriptSpriteIndex = (int)val;
                return;
            default:
                ((ZScriptFieldInfo)fieldObj!).NativeSetter?.Invoke(vm, targetObj, ZScriptValue.FromInt(val));
                return;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetNativeFastF(ZScriptVm vm, object? target, object? fieldObj, int fastKind, double val)
    {
        var targetObj = target as ZScriptObject;
        switch ((ZScriptNativeFieldFastKind)fastKind)
        {
            case ZScriptNativeFieldFastKind.ActorHeight:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity eht } && !eht.IsDisposed) eht.Height = val;
                return;
            case ZScriptNativeFieldFastKind.ActorPosX:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity epx } && !epx.IsDisposed) { epx.Position.X = val; epx.WakeForTick(); }
                return;
            case ZScriptNativeFieldFastKind.ActorPosY:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity epy } && !epy.IsDisposed) { epy.Position.Y = val; epy.WakeForTick(); }
                return;
            case ZScriptNativeFieldFastKind.ActorPosZ:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity epz } && !epz.IsDisposed) { epz.Position.Z = val; epz.WakeForTick(); }
                return;
            case ZScriptNativeFieldFastKind.ActorVelX:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity evx } && !evx.IsDisposed) { evx.Velocity.X = val; evx.WakeForTick(); }
                return;
            case ZScriptNativeFieldFastKind.ActorVelY:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity evy } && !evy.IsDisposed) { evy.Velocity.Y = val; evy.WakeForTick(); }
                return;
            case ZScriptNativeFieldFastKind.ActorVelZ:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity evz } && !evz.IsDisposed) { evz.Velocity.Z = val; evz.WakeForTick(); }
                return;
            case ZScriptNativeFieldFastKind.ActorScaleX:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity esx } && !esx.IsDisposed) esx.Scale.X = val;
                return;
            case ZScriptNativeFieldFastKind.ActorScaleY:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity esy } && !esy.IsDisposed) esy.Scale.Y = val;
                return;
            case ZScriptNativeFieldFastKind.ActorAlpha:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity eal } && !eal.IsDisposed) eal.Alpha = (float)val;
                return;
            case ZScriptNativeFieldFastKind.ActorRoll:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity erl } && !erl.IsDisposed)
                {
                    double rad = val * ZScriptMath.DegToRad;
                    if (erl.RollRadians != rad) { erl.EnsureAngleInterpolationCurrent(); erl.RollRadians = rad; erl.WakeForTick(); }
                }
                return;
            case ZScriptNativeFieldFastKind.ActorAngle:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity eang } && !eang.IsDisposed)
                {
                    double rad = ZScriptMath.Normalize360(val) * ZScriptMath.DegToRad;
                    if (eang.AngleRadians != rad) { eang.EnsureAngleInterpolationCurrent(); eang.AngleRadians = rad; eang.WakeForTick(); }
                }
                return;
            case ZScriptNativeFieldFastKind.ActorPitch:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity epit } && !epit.IsDisposed)
                {
                    double rad = -val * ZScriptMath.DegToRad;
                    if (epit.PitchRadians != rad) { epit.EnsureAngleInterpolationCurrent(); epit.PitchRadians = rad; epit.WakeForTick(); }
                }
                return;
            case ZScriptNativeFieldFastKind.ActorSpeed:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity esp } && !esp.IsDisposed) esp.MonsterMovementSpeed = val;
                return;
            case ZScriptNativeFieldFastKind.ActorRadius:
                if (targetObj is { IsDestroyed: false, NativeHost: Entity erad } && !erad.IsDisposed) erad.Radius = val;
                return;
            default:
                ((ZScriptFieldInfo)fieldObj!).NativeSetter?.Invoke(vm, targetObj, ZScriptValue.FromFloat(val));
                return;
        }
    }

    private static void JitSetNativeSlowS(ZScriptVm vm, object? target, object? fieldObj, string val) =>
        ((ZScriptFieldInfo)fieldObj!).NativeSetter?.Invoke(vm, target as ZScriptObject, ZScriptValue.FromString(val));

    private static void JitSetNativeSlowA(ZScriptVm vm, object? target, object? fieldObj, object? val) =>
        ((ZScriptFieldInfo)fieldObj!).NativeSetter?.Invoke(vm, target as ZScriptObject, ZScriptValue.FromRef(val));

    // Arrays
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitArrayGetD(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, object? arrObj, long idx) =>
        vm.RequireArray(arrObj, fn, pc, frameIdx).Get((int)idx).AsLong();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double JitArrayGetF(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, object? arrObj, long idx) =>
        vm.RequireArray(arrObj, fn, pc, frameIdx).Get((int)idx).AsDouble();

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string JitArrayGetS(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, object? arrObj, long idx) =>
        vm.RequireArray(arrObj, fn, pc, frameIdx).GetStringFast((int)idx);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object? JitArrayGetA(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, object? arrObj, long idx) =>
        vm.RequireArray(arrObj, fn, pc, frameIdx).Get((int)idx).RefVal;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object JitVecAddScaled(object? baseVec, object? dirVec, double scalar)
    {
        if (baseVec is ZScriptVec3 a3 && dirVec is ZScriptVec3 b3)
            return new ZScriptVec3(a3.X + b3.X * scalar, a3.Y + b3.Y * scalar, a3.Z + b3.Z * scalar);
        if (baseVec is ZScriptVec2 a2 && dirVec is ZScriptVec2 b2)
            return new ZScriptVec2(a2.X + b2.X * scalar, a2.Y + b2.Y * scalar);
        return JitVecAdd(baseVec, JitVecMulScalar(dirVec, scalar));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object JitVecAddScaledInPlace(object? baseVec, object? dirVec, double scalar)
    {
        if (baseVec is ZScriptVec3 a3 && !a3.IsShared && dirVec is ZScriptVec3 b3)
        {
            a3.X += b3.X * scalar;
            a3.Y += b3.Y * scalar;
            a3.Z += b3.Z * scalar;
            return a3;
        }
        if (baseVec is ZScriptVec2 a2 && !a2.IsShared && dirVec is ZScriptVec2 b2)
        {
            a2.X += b2.X * scalar;
            a2.Y += b2.Y * scalar;
            return a2;
        }
        return JitVecAddScaled(baseVec, dirVec, scalar);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitDirectLevelSpawnParticle(ZScriptVm vm, object? paramsObj)
    {
        if (vm.WorldContext is ZScriptWorldRuntime rt && paramsObj is ZScriptObject spObj)
            rt.FastSpawnParticle(spObj);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object? JitDirectTexManCheckForTexturePop(ZScriptVm vm, int argCount)
    {
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        string texName = actualCount > 0 ? vm.m_paramStack[argStart].AsString() : string.Empty;
        vm.m_paramTop = argStart;
        return vm.WorldContext is ZScriptWorldRuntime rt ? rt.ResolveTextureIdFast(texName) : null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitDirectRandomPick2D(long a, long b) =>
        Random.Shared.Next(2) == 0 ? a : b;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitArraySetD(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, object? arrObj, long idx, long val)
    {
        var arr = vm.RequireArray(arrObj, fn, pc, frameIdx);
        arr.Set((int)idx, ZScriptValue.FromInt(val));
        if (arr.OwnerObject is { IsTickQuiescent: true } owner) vm.OnWakeTickQuiescent?.Invoke(owner);
        if (arr.OwnerObject is { HasCheckReplacementReaders: true } cr) { cr.HasCheckReplacementReaders = false; vm.OnInvalidateCheckReplacementCache?.Invoke(); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitArraySetF(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, object? arrObj, long idx, double val)
    {
        var arr = vm.RequireArray(arrObj, fn, pc, frameIdx);
        arr.Set((int)idx, ZScriptValue.FromFloat(val));
        if (arr.OwnerObject is { IsTickQuiescent: true } owner) vm.OnWakeTickQuiescent?.Invoke(owner);
        if (arr.OwnerObject is { HasCheckReplacementReaders: true } cr) { cr.HasCheckReplacementReaders = false; vm.OnInvalidateCheckReplacementCache?.Invoke(); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitArraySetS(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, object? arrObj, long idx, string val)
    {
        var arr = vm.RequireArray(arrObj, fn, pc, frameIdx);
        arr.Set((int)idx, ZScriptValue.FromString(val));
        if (arr.OwnerObject is { IsTickQuiescent: true } owner) vm.OnWakeTickQuiescent?.Invoke(owner);
        if (arr.OwnerObject is { HasCheckReplacementReaders: true } cr) { cr.HasCheckReplacementReaders = false; vm.OnInvalidateCheckReplacementCache?.Invoke(); }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitArraySetA(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, object? arrObj, long idx, object? val)
    {
        var arr = vm.RequireArray(arrObj, fn, pc, frameIdx);
        arr.Set((int)idx, ZScriptValue.FromRef(val));
        if (arr.OwnerObject is { IsTickQuiescent: true } owner) vm.OnWakeTickQuiescent?.Invoke(owner);
        if (arr.OwnerObject is { HasCheckReplacementReaders: true } cr) { cr.HasCheckReplacementReaders = false; vm.OnInvalidateCheckReplacementCache?.Invoke(); }
    }

    // Params & Calls
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitPushParamD(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, long val)
    {
        int pt = vm.m_paramTop;
        if ((uint)pt < (uint)vm.m_paramStack.Length) { vm.m_paramStack[pt] = ZScriptValue.FromInt(val); vm.m_paramTop = pt + 1; }
        else vm.PushParamValue(ZScriptValue.FromInt(val), fn, pc, frameIdx);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitPushParamF(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, double val)
    {
        int pt = vm.m_paramTop;
        if ((uint)pt < (uint)vm.m_paramStack.Length) { vm.m_paramStack[pt] = ZScriptValue.FromFloat(val); vm.m_paramTop = pt + 1; }
        else vm.PushParamValue(ZScriptValue.FromFloat(val), fn, pc, frameIdx);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitPushParamS(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, string? val)
    {
        int pt = vm.m_paramTop;
        if ((uint)pt < (uint)vm.m_paramStack.Length) { vm.m_paramStack[pt] = ZScriptValue.FromString(val); vm.m_paramTop = pt + 1; }
        else vm.PushParamValue(ZScriptValue.FromString(val), fn, pc, frameIdx);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitPushParamA(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, object? val)
    {
        int pt = vm.m_paramTop;
        if ((uint)pt < (uint)vm.m_paramStack.Length) { vm.m_paramStack[pt] = ZScriptValue.FromRef(val); vm.m_paramTop = pt + 1; }
        else vm.PushParamValue(ZScriptValue.FromRef(val), fn, pc, frameIdx);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitPopParamsNoOp(ZScriptVm vm, int argCount)
    {
        vm.m_returnCount = 0;
        vm.m_paramTop = Math.Max(0, vm.m_paramTop - argCount);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object? JitGetActorTargetDirect(ZScriptVm vm, object? rawTarget)
    {
        if (rawTarget is ZScriptObject { IsDestroyed: false, IsDefaultObject: false, NativeHost: Entity et } && !et.IsDisposed)
        {
            Entity? tgt = et.Target();
            if (tgt != null && !tgt.IsDisposed)
                return tgt.ScriptInstance ?? (vm.WorldContext as ZScriptWorldRuntime)?.GetOrWrapEntity(tgt);
        }
        return null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object? JitGetActorCurStateDirect(object? rawTarget) =>
        rawTarget is ZScriptObject { IsDestroyed: false, IsDefaultObject: false, NativeHost: Entity ecs } && !ecs.IsDisposed && ecs.Definition != null
            ? ecs.FrameState.Frame
            : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object? JitGetStateNextStateDirect(object? rawTarget) =>
        rawTarget is EntityFrame fnSt &&
        !fnSt.IsNullFrame &&
        fnSt.BranchType != Helion.Resources.Definitions.Decorate.States.ActorStateBranch.Stop &&
        fnSt.BranchType != Helion.Resources.Definitions.Decorate.States.ActorStateBranch.Fail &&
        !fnSt.NextFrame.IsNullFrame
            ? fnSt.NextFrame
            : null;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitGetActorTicsDirect(object? rawTarget) =>
        rawTarget is ZScriptObject { IsDestroyed: false, IsDefaultObject: false, NativeHost: Entity etc } && !etc.IsDisposed
            ? etc.GetEffectiveCurrentTick()
            : 0L;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetActorTicsDirect(object? rawTarget, long val)
    {
        if (rawTarget is ZScriptObject { IsDestroyed: false, NativeHost: Entity etc } && !etc.IsDisposed)
        {
            etc.WakeForTick();
            etc.FrameState.CurrentTick = (int)val;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetActorHeightDirect(object? rawTarget, double val)
    {
        if (rawTarget is ZScriptObject { IsDestroyed: false, NativeHost: Entity eht } && !eht.IsDisposed)
            eht.Height = val;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitGetLevelMapTimeDirect(ZScriptVm vm) =>
        (vm.WorldContext as ZScriptWorldRuntime)?.World.LevelTime ?? 0L;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void GrowParamStack(ZScriptVm vm, int needed)
    {
        if (vm.m_paramTop + needed > vm.m_paramStack.Length)
            Array.Resize(ref vm.m_paramStack, Math.Min(MaxParamStackSize, Math.Max(vm.m_paramStack.Length * 2, vm.m_paramTop + needed)));
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitDirectCheckInvDirect(ZScriptVm vm, object? recvObj, long nameId, long reqCount, long ptr, object? methodObj, ZScriptObject? activeInvoker)
    {
        if (ptr != 0)
        {
            if (vm.m_paramTop + 3 > vm.m_paramStack.Length) GrowParamStack(vm, 3);
            vm.m_paramStack[vm.m_paramTop++] = ZScriptValue.FromInt(nameId);
            vm.m_paramStack[vm.m_paramTop++] = ZScriptValue.FromInt(reqCount);
            vm.m_paramStack[vm.m_paramTop++] = ZScriptValue.FromInt(ptr);
            JitCallSlowNative(vm, methodObj, recvObj, 3, activeInvoker);
            return vm.m_returnCount > 0 ? vm.m_returnValues[0].AsLong() : 0L;
        }
        if (recvObj is not ZScriptObject { IsDestroyed: false, NativeHost: Entity eci } || eci.IsDisposed)
            return 0L;
        if (eci is not Helion.World.Entities.Players.Player && eci.ActorInventory == null && eci.ScriptInventory == null)
            return 0L;
        int req = reqCount > 1 ? (int)reqCount : 1;
        if (vm.WorldContext is ZScriptWorldRuntime rtCi)
            return rtCi.CountScriptInventoryByNameId(eci, (int)nameId) >= req ? 1L : 0L;
        return 0L;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitDirectCheckSight1(object? recvObj, object? targetObj)
    {
        if (recvObj is ZScriptObject { IsDestroyed: false, NativeHost: Entity a } && !a.IsDisposed &&
            targetObj is ZScriptObject { IsDestroyed: false, NativeHost: Entity b } && !b.IsDisposed)
            return a.World.CheckLineOfSight(a, b) ? 1L : 0L;
        return 0L;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object? JitDirectResolveStateDirect(ZScriptVm vm, object? recvObj, long nameId, long exact, int isResolve, object? methodObj, ZScriptObject? activeInvoker)
    {
        if ((vm.CurrentInvoker != null && vm.CurrentInvoker.NativeHost is not Entity) ||
            recvObj is not ZScriptObject { IsDestroyed: false, NativeHost: Entity ers } || ers.IsDisposed)
        {
            if (vm.m_paramTop + 2 > vm.m_paramStack.Length) GrowParamStack(vm, 2);
            vm.m_paramStack[vm.m_paramTop++] = ZScriptValue.FromInt(nameId);
            vm.m_paramStack[vm.m_paramTop++] = ZScriptValue.FromInt(exact);
            JitCallFastNative(vm, methodObj, recvObj, 2, activeInvoker);
            return vm.m_returnCount > 0 ? vm.m_returnValues[0].RefVal : null;
        }
        int cachedIdx = ers.Definition.ResolveStateFrameIndexByNameId(vm.Program.Names, (int)nameId, isResolve != 0);
        return cachedIdx >= 0 ? WorldStatic.Frames[cachedIdx] : null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitDirectInStateSeq2(object? curObj, object? baseObj)
    {
        if (curObj is EntityFrame cur && baseObj is EntityFrame baseFrame && !cur.IsNullFrame && !baseFrame.IsNullFrame)
            return baseFrame.ContainsInSequence(cur, WorldStatic.Frames) ? 1L : 0L;
        return 0L;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double JitDirectDistance3DSq1(object? recvObj, object? otherObj)
    {
        if (recvObj is ZScriptObject { IsDestroyed: false, NativeHost: Entity a } && !a.IsDisposed &&
            otherObj is ZScriptObject { IsDestroyed: false, NativeHost: Entity b } && !b.IsDisposed)
        {
            double dx = a.Position.X - b.Position.X;
            double dy = a.Position.Y - b.Position.Y;
            double dz = a.Position.Z - b.Position.Z;
            return dx * dx + dy * dy + dz * dz;
        }
        return 0.0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitDirectIsFriend1(object? recvObj, object? otherObj)
    {
        if (recvObj is ZScriptObject { IsDestroyed: false, NativeHost: Entity a } && !a.IsDisposed &&
            otherObj is ZScriptObject { IsDestroyed: false, NativeHost: Entity b } && !b.IsDisposed)
        {
            return ((a.PlayerObj != null || a.Flags.Friendly()) && (b.PlayerObj != null || b.Flags.Friendly())) ? 1L : 0L;
        }
        return 0L;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double JitDirectDistance3D1(object? recvObj, object? otherObj)
    {
        if (recvObj is ZScriptObject { IsDestroyed: false, NativeHost: Entity a } && !a.IsDisposed &&
            otherObj is ZScriptObject { IsDestroyed: false, NativeHost: Entity b } && !b.IsDisposed)
        {
            double dx = a.Position.X - b.Position.X;
            double dy = a.Position.Y - b.Position.Y;
            double dz = a.Position.Z - b.Position.Z;
            return Math.Sqrt(dx * dx + dy * dy + dz * dz);
        }
        return 0.0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double JitDirectDistance2D1(object? recvObj, object? otherObj)
    {
        if (recvObj is ZScriptObject { IsDestroyed: false, NativeHost: Entity a } && !a.IsDisposed &&
            otherObj is ZScriptObject { IsDestroyed: false, NativeHost: Entity b } && !b.IsDisposed)
        {
            double dx = a.Position.X - b.Position.X;
            double dy = a.Position.Y - b.Position.Y;
            return Math.Sqrt(dx * dx + dy * dy);
        }
        return 0.0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitDirectStrIndexOf1(string? str, string? sub) =>
        (str ?? string.Empty).IndexOf(sub ?? string.Empty, StringComparison.Ordinal);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitDirectCheckInventory(ZScriptVm vm, object? recvObj, int argCount, object? methodObj, ZScriptObject? activeInvoker)
    {
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        if (actualCount >= 3 && vm.m_paramStack[argStart + 2].AsInt() != 0)
        {
            JitCallSlowNative(vm, methodObj, recvObj, argCount, activeInvoker);
            return vm.m_returnCount > 0 ? vm.m_returnValues[0].AsLong() : 0L;
        }
        vm.m_paramTop = argStart;
        if (recvObj is not ZScriptObject { IsDestroyed: false, NativeHost: Entity eci } || eci.IsDisposed || actualCount == 0)
            return 0L;
        if (eci is not Helion.World.Entities.Players.Player && eci.ActorInventory == null && eci.ScriptInventory == null)
            return 0L;
        ref readonly var arg0 = ref vm.m_paramStack[argStart];
        int reqCount = actualCount > 1 ? Math.Max(1, vm.m_paramStack[argStart + 1].AsInt()) : 1;
        if (arg0.Kind == ZScriptRegKind.Int && vm.WorldContext is ZScriptWorldRuntime rtCi)
            return rtCi.CountScriptInventoryByNameId(eci, (int)arg0.IntVal) >= reqCount ? 1L : 0L;
        string typeName = arg0.Kind == ZScriptRegKind.String
            ? (arg0.StringVal ?? string.Empty)
            : (arg0.Kind == ZScriptRegKind.Int ? vm.Program.Names.GetString((int)arg0.IntVal) : arg0.AsString());
        return ZScriptWorldRuntime.CountScriptInventory(eci, typeName) >= reqCount ? 1L : 0L;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitDirectCountInv(ZScriptVm vm, object? recvObj, int argCount, object? methodObj, ZScriptObject? activeInvoker)
    {
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        if (actualCount >= 2 && vm.m_paramStack[argStart + 1].AsInt() != 0)
        {
            JitCallSlowNative(vm, methodObj, recvObj, argCount, activeInvoker);
            return vm.m_returnCount > 0 ? vm.m_returnValues[0].AsLong() : 0L;
        }
        vm.m_paramTop = argStart;
        if (recvObj is not ZScriptObject { IsDestroyed: false, NativeHost: Entity eci } || eci.IsDisposed || actualCount == 0)
            return 0L;
        if (eci is not Helion.World.Entities.Players.Player && eci.ActorInventory == null && eci.ScriptInventory == null)
            return 0L;
        ref readonly var arg0 = ref vm.m_paramStack[argStart];
        if (arg0.Kind == ZScriptRegKind.Int && vm.WorldContext is ZScriptWorldRuntime rtCi)
            return rtCi.CountScriptInventoryByNameId(eci, (int)arg0.IntVal);
        string typeName = arg0.Kind == ZScriptRegKind.String
            ? (arg0.StringVal ?? string.Empty)
            : (arg0.Kind == ZScriptRegKind.Int ? vm.Program.Names.GetString((int)arg0.IntVal) : arg0.AsString());
        return ZScriptWorldRuntime.CountScriptInventory(eci, typeName);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitDirectCheckSight(ZScriptVm vm, object? recvObj, int argCount)
    {
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        vm.m_paramTop = argStart;
        if (actualCount > 0 &&
            recvObj is ZScriptObject { IsDestroyed: false, NativeHost: Entity a } && !a.IsDisposed &&
            vm.m_paramStack[argStart].RefVal is ZScriptObject { IsDestroyed: false, NativeHost: Entity b } && !b.IsDisposed)
            return a.World.CheckLineOfSight(a, b) ? 1L : 0L;
        return 0L;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object? JitDirectResolveState(ZScriptVm vm, object? recvObj, int argCount, int isResolve, object? methodObj, ZScriptObject? activeInvoker)
    {
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        if ((vm.CurrentInvoker != null && vm.CurrentInvoker.NativeHost is not Entity) ||
            recvObj is not ZScriptObject { IsDestroyed: false, NativeHost: Entity ers } || ers.IsDisposed)
        {
            JitCallFastNative(vm, methodObj, recvObj, argCount, activeInvoker);
            return vm.m_returnCount > 0 ? vm.m_returnValues[0].RefVal : null;
        }
        vm.m_paramTop = argStart;
        if (actualCount == 0)
            return null;
        ref readonly var arg0 = ref vm.m_paramStack[argStart];
        if (arg0.Kind == ZScriptRegKind.Int)
        {
            int cachedIdx = ers.Definition.ResolveStateFrameIndexByNameId(vm.Program.Names, (int)arg0.IntVal, isResolve != 0);
            return cachedIdx >= 0 ? WorldStatic.Frames[cachedIdx] : null;
        }
        if (arg0.Kind == ZScriptRegKind.Ref && arg0.RefVal == null)
            return null;
        string label = arg0.Kind == ZScriptRegKind.String ? (arg0.StringVal ?? string.Empty) : arg0.AsString();
        if (string.IsNullOrEmpty(label) || (isResolve != 0 && label.Equals("None", StringComparison.OrdinalIgnoreCase)))
            return null;
        if (isResolve != 0 && label.Equals("Null", StringComparison.OrdinalIgnoreCase))
            return WorldStatic.Frames[Helion.Util.Constants.NullFrameIndex];
        return ers.Definition.States.Labels.TryGetValue(label, out int frameIdx) ? WorldStatic.Frames[frameIdx] : null;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitDirectInStateSequence(ZScriptVm vm, int argCount)
    {
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        vm.m_paramTop = argStart;
        if (actualCount >= 2 &&
            vm.m_paramStack[argStart].RefVal is EntityFrame cur &&
            vm.m_paramStack[argStart + 1].RefVal is EntityFrame baseSt)
            return baseSt.ContainsInSequence(cur, WorldStatic.Frames) ? 1L : 0L;
        return 0L;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitDirectActorIsFrozen(object? recvObj) =>
        recvObj is ZScriptObject { IsDestroyed: false, NativeHost: Entity ef } && !ef.IsDisposed && ef.IsFrozen() ? 1L : 0L;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitDirectLevelIsFrozen(ZScriptVm vm) =>
        (vm.WorldContext as ZScriptWorldRuntime)?.GlobalFreeze == true ? 1L : 0L;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitDirectActorGetAge(object? recvObj) =>
        recvObj is ZScriptObject { IsDestroyed: false, NativeHost: Entity eage } && !eage.IsDisposed ? eage.GetScriptAge() : 0L;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double JitDirectDistance3DSquared(ZScriptVm vm, object? recvObj, int argCount)
    {
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        vm.m_paramTop = argStart;
        if (actualCount > 0 &&
            recvObj is ZScriptObject { IsDestroyed: false, NativeHost: Entity a } && !a.IsDisposed &&
            vm.m_paramStack[argStart].RefVal is ZScriptObject { IsDestroyed: false, NativeHost: Entity b } && !b.IsDisposed)
        {
            double dx = a.Position.X - b.Position.X;
            double dy = a.Position.Y - b.Position.Y;
            double dz = a.Position.Z - b.Position.Z;
            return dx * dx + dy * dy + dz * dz;
        }
        return 0.0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitDirectSetState(ZScriptVm vm, object? recvObj, int argCount)
    {
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        vm.m_paramTop = argStart;
        if (actualCount > 0 && recvObj is ZScriptObject { IsDestroyed: false, NativeHost: Entity est } && !est.IsDisposed)
        {
            var targetFrame = vm.m_paramStack[argStart].RefVal as EntityFrame;
            bool noFunction = actualCount > 1 && vm.m_paramStack[argStart + 1].AsBool();
            return ZScriptVm.ExecuteActorSetState(est, targetFrame, noFunction) ? 1L : 0L;
        }
        return 0L;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitDirectSetOriginOffset(ZScriptVm vm, object? recvObj, int argCount)
    {
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        vm.m_paramTop = argStart;
        vm.m_returnCount = 0;
        if (actualCount >= 3 && recvObj is ZScriptObject { IsDestroyed: false, NativeHost: Entity eso } && !eso.IsDisposed)
        {
            double dx = vm.m_paramStack[argStart].AsDouble();
            double dy = vm.m_paramStack[argStart + 1].AsDouble();
            double dz = vm.m_paramStack[argStart + 2].AsDouble();
            bool moving = actualCount > 3 && vm.m_paramStack[argStart + 3].AsBool();
            if (dx == 0.0 && dy == 0.0 && dz == 0.0)
            {
                if (!moving) eso.PrevPosition = eso.Position;
                return;
            }
            FastSetOrigin(eso, new Vec3D(eso.Position.X + dx, eso.Position.Y + dy, eso.Position.Z + dz), moving);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitDirectFadeOut(ZScriptVm vm, object? recvObj, int argCount)
    {
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        vm.m_paramTop = argStart;
        vm.m_returnCount = 0;
        if (recvObj is ZScriptObject { IsDestroyed: false, NativeHost: Entity efo } && !efo.IsDisposed)
        {
            double step = actualCount > 0 ? vm.m_paramStack[argStart].AsDouble() : 0.1;
            int flags = actualCount > 1 ? vm.m_paramStack[argStart + 1].AsInt() : 1;
            EntityActionFunctions.ApplyFadeOut(efo, step, flags);
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitDirectActorChase(ZScriptVm vm, object? recvObj, int argCount)
    {
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        vm.m_paramTop = argStart;
        vm.m_returnCount = 0;
        if (recvObj is ZScriptObject { IsDestroyed: false, NativeHost: Entity eChase } && !eChase.IsDisposed)
        {
            if (actualCount == 0)
            {
                EntityActionFunctions.A_Chase(eChase);
            }
            else
            {
                int? meleeState = vm.ResolveChaseStateArgFast(eChase, vm.m_paramStack[argStart], eChase.Definition.MeleeState);
                int? missileState = actualCount > 1
                    ? vm.ResolveChaseStateArgFast(eChase, vm.m_paramStack[argStart + 1], eChase.Definition.MissileState)
                    : eChase.Definition.MissileState;
                int flags = actualCount > 2 ? vm.m_paramStack[argStart + 2].AsInt() : 0;
                EntityActionFunctions.A_Chase(eChase, meleeState, missileState, flags);
            }
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitFastActorTick(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, ZScriptObject? self, object? recvObj)
    {
        var receiver = vm.RequireObj(recvObj, self, fn, pc, frameIdx);
        if (receiver.IsTickQuiescent)
            vm.OnWakeTickQuiescent?.Invoke(receiver);
        if (receiver is { IsDestroyed: false, NativeHost: Entity etk } && !etk.IsDisposed)
            etk.TickBaseFromScript();
        vm.m_returnCount = 0;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitCallFastNative(ZScriptVm vm, object? methodObj, object? recvObj, int argCount, ZScriptObject? activeInvoker)
    {
        var method = (ZScriptMethodInfo)methodObj!;
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        var receiver = method.IsStatic ? null : recvObj as ZScriptObject;
        var callArgs = vm.m_paramStack.AsSpan(argStart, actualCount);
        if (vm.TryExecuteFastNativeMethod(method.FastKind, receiver, callArgs, vm.m_returnValues, out vm.m_returnCount))
        {
            vm.m_paramTop = argStart;
            return;
        }
        var savedInv = vm.CurrentInvoker;
        if (method.IsAction && activeInvoker != null) vm.CurrentInvoker = activeInvoker;
        int depth = vm.m_callDepth;
        vm.m_activeFrameNames[depth] = method.NativeFrameName;
        vm.m_callDepth = depth + 1;
        method.NativeImpl!(vm, receiver, callArgs, vm.m_returnValues, out vm.m_returnCount);
        vm.m_callDepth = depth;
        vm.CurrentInvoker = savedInv;
        vm.m_paramTop = argStart;
    }

    private static void JitCallSlowNative(ZScriptVm vm, object? methodObj, object? recvObj, int argCount, ZScriptObject? activeInvoker)
    {
        var method = (ZScriptMethodInfo)methodObj!;
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        var receiver = method.IsStatic ? null : recvObj as ZScriptObject;
        var callArgs = vm.m_paramStack.AsSpan(argStart, actualCount);
        var savedInv = vm.CurrentInvoker;
        if (method.IsAction && activeInvoker != null) vm.CurrentInvoker = activeInvoker;
        int depth = vm.m_callDepth;
        vm.m_activeFrameNames[depth] = method.NativeFrameName;
        vm.m_callDepth = depth + 1;
        method.NativeImpl!(vm, receiver, callArgs, vm.m_returnValues, out vm.m_returnCount);
        vm.m_callDepth = depth;
        vm.CurrentInvoker = savedInv;
        vm.m_paramTop = argStart;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitCallStaticScript(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, ZScriptObject? self, object? methodObj, object? recvObj, int argCount, ZScriptObject? activeInvoker)
    {
        var method = (ZScriptMethodInfo)methodObj!;
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        var receiver = method.IsStatic ? null : recvObj as ZScriptObject;
        bool allowNullConstCall = receiver == null && !method.IsVirtual && method.Modifiers.HasFlag(Compiler.Ast.ZScriptModifiers.ReadOnly);
        if (!method.IsStatic && method.Bytecode != null && !allowNullConstCall && (receiver == null || (receiver.IsDestroyed && !ReferenceEquals(receiver, self))))
            throw vm.AbortAt(fn, pc, frameIdx, $"Attempted to call '{method.Owner.Name}.{method.Name}' on null or destroyed object");
        var callInvoker = method.IsAction ? activeInvoker : null;
        var callArgs = vm.m_paramStack.AsSpan(argStart, actualCount);
        if (method.Bytecode is { } calleeFn)
        {
            if (receiver != null && receiver.IsTickQuiescent)
                vm.OnWakeTickQuiescent?.Invoke(receiver);
            var calleeJit = Volatile.Read(ref calleeFn.JitCode);
            if (calleeJit != null)
            {
                if (vm.m_callDepth >= MaxCallDepth)
                    throw vm.CreateAbort($"ZScript stack overflow in {calleeFn.FullName}");
                vm.m_returnCount = calleeJit(vm, receiver, callArgs, vm.m_returnValues, callInvoker);
                vm.m_paramTop = argStart;
                return;
            }
        }
        vm.m_returnCount = vm.DispatchMethod(method, receiver, callArgs, vm.m_returnValues, vm.m_topD, vm.m_topF, vm.m_topS, vm.m_topA, callInvoker);
        vm.m_paramTop = argStart;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitCallSuper(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, ZScriptObject? self, object? methodObj, object? recvObj, int argCount, ZScriptObject? activeInvoker)
    {
        var method = (ZScriptMethodInfo)methodObj!;
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        var receiver = vm.RequireObj(recvObj, self, fn, pc, frameIdx);
        var callInvoker = method.IsAction ? activeInvoker : null;
        var callArgs = vm.m_paramStack.AsSpan(argStart, actualCount);
        if (method.Bytecode is { } calleeFn)
        {
            if (receiver.IsTickQuiescent)
                vm.OnWakeTickQuiescent?.Invoke(receiver);
            var calleeJit = Volatile.Read(ref calleeFn.JitCode);
            if (calleeJit != null)
            {
                if (vm.m_callDepth >= MaxCallDepth)
                    throw vm.CreateAbort($"ZScript stack overflow in {calleeFn.FullName}");
                vm.m_returnCount = calleeJit(vm, receiver, callArgs, vm.m_returnValues, callInvoker);
                vm.m_paramTop = argStart;
                return;
            }
        }
        vm.m_returnCount = vm.DispatchMethod(method, receiver, callArgs, vm.m_returnValues, vm.m_topD, vm.m_topF, vm.m_topS, vm.m_topA, callInvoker);
        vm.m_paramTop = argStart;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitCallVirtual(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, ZScriptObject? self, int vtableIdx, object? recvObj, int argCount, ZScriptObject? activeInvoker)
    {
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        var receiver = vm.RequireObj(recvObj, self, fn, pc, frameIdx);
        if ((uint)vtableIdx >= (uint)receiver.Class.VTable.Count)
            throw vm.AbortAt(fn, pc, frameIdx, $"Invalid vtable index {vtableIdx} on '{receiver.Class.Name}'");
        var method = receiver.Class.VTable[vtableIdx];
        if (method.IsNoOp)
        {
            vm.m_returnCount = 0;
            vm.m_paramTop = argStart;
            return;
        }
        var callInvoker = method.IsAction ? activeInvoker : null;
        var callArgs = vm.m_paramStack.AsSpan(argStart, actualCount);
        if (method.Bytecode is { } calleeFn)
        {
            if (receiver.IsTickQuiescent)
                vm.OnWakeTickQuiescent?.Invoke(receiver);
            var calleeJit = Volatile.Read(ref calleeFn.JitCode);
            if (calleeJit != null)
            {
                if (vm.m_callDepth >= MaxCallDepth)
                    throw vm.CreateAbort($"ZScript stack overflow in {calleeFn.FullName}");
                vm.m_returnCount = calleeJit(vm, receiver, callArgs, vm.m_returnValues, callInvoker);
                vm.m_paramTop = argStart;
                return;
            }
        }
        vm.m_returnCount = vm.DispatchMethod(method, receiver, callArgs, vm.m_returnValues, vm.m_topD, vm.m_topF, vm.m_topS, vm.m_topA, callInvoker);
        vm.m_paramTop = argStart;
    }

    private static void JitCallArrayMethod(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, object? arrObj, int methodId, int argCount)
    {
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        var arr = vm.RequireArray(arrObj, fn, pc, frameIdx);
        var callArgs = vm.m_paramStack.AsSpan(argStart, actualCount);
        bool isReadOnly = methodId is ArrSize or ArrMax or ArrFind || (methodId == ArrShrinkToFit && arr.Size == 0);
        vm.m_returnCount = ExecuteArrayMethod(arr, (byte)methodId, callArgs, vm.m_returnValues);
        if (!isReadOnly)
        {
            if (arr.OwnerObject is { IsTickQuiescent: true } mutOwner)
                vm.OnWakeTickQuiescent?.Invoke(mutOwner);
            if (arr.OwnerObject is { HasCheckReplacementReaders: true } mutCr)
            {
                mutCr.HasCheckReplacementReaders = false;
                vm.OnInvalidateCheckReplacementCache?.Invoke();
            }
        }
        vm.m_paramTop = argStart;
    }

    private static void JitCallMapMethod(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, object? mapObj, int methodId, int argCount)
    {
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        var map = vm.RequireMap(mapObj, fn, pc, frameIdx);
        var callArgs = vm.m_paramStack.AsSpan(argStart, actualCount);
        vm.m_returnCount = ExecuteMapMethod(map, (byte)methodId, callArgs, vm.m_returnValues);
        vm.m_paramTop = argStart;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitDirectArrSize(ZScriptVm vm, VmFunction fn, int pc, int frameIdx, object? arrObj) =>
        vm.RequireArray(arrObj, fn, pc, frameIdx).Size;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitDirectStrLength(string? str) =>
        str?.Length ?? 0;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitDirectStrIndexOf(ZScriptVm vm, string? str, int argCount)
    {
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        vm.m_paramTop = argStart;
        string s = str ?? string.Empty;
        string sub = actualCount > 0
            ? (vm.m_paramStack[argStart].Kind == ZScriptRegKind.String
                ? (vm.m_paramStack[argStart].StringVal ?? string.Empty)
                : vm.m_paramStack[argStart].AsString())
            : string.Empty;
        int start = actualCount > 1 ? Math.Clamp(vm.m_paramStack[argStart + 1].AsInt(), 0, s.Length) : 0;
        return s.IndexOf(sub, start, StringComparison.Ordinal);
    }

    private static void JitCallStringMethod(ZScriptVm vm, string? str, int methodId, int argCount)
    {
        int argStart = Math.Max(0, vm.m_paramTop - argCount);
        int actualCount = vm.m_paramTop - argStart;
        var callArgs = vm.m_paramStack.AsSpan(argStart, actualCount);
        vm.m_returnCount = vm.ExecuteStringMethod(str ?? string.Empty, (byte)methodId, callArgs, vm.m_returnValues);
        vm.m_paramTop = argStart;
    }

    // Returns
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetRetD(Span<ZScriptValue> outRes, int slot, long val) => outRes[slot] = ZScriptValue.FromInt(val);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetRetF(Span<ZScriptValue> outRes, int slot, double val) => outRes[slot] = ZScriptValue.FromFloat(val);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetRetS(Span<ZScriptValue> outRes, int slot, string val) => outRes[slot] = ZScriptValue.FromString(val);
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static void JitSetRetA(Span<ZScriptValue> outRes, int slot, object? val) => outRes[slot] = ZScriptValue.FromRef(val);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long JitGetRetD(ZScriptVm vm, int slot, int preserve, long cur) =>
        slot < vm.m_returnCount ? vm.m_returnValues[slot].AsLong() : (preserve == 0 ? 0L : cur);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static double JitGetRetF(ZScriptVm vm, int slot, int preserve, double cur) =>
        slot < vm.m_returnCount ? vm.m_returnValues[slot].AsDouble() : (preserve == 0 ? 0.0 : cur);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static string JitGetRetS(ZScriptVm vm, int slot, int preserve, string cur) =>
        slot < vm.m_returnCount ? vm.m_returnValues[slot].AsString() : (preserve == 0 ? string.Empty : cur);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static object? JitGetRetA(ZScriptVm vm, int slot, int preserve, object? cur) =>
        slot < vm.m_returnCount ? vm.m_returnValues[slot].RefVal : (preserve == 0 ? null : cur);

    // =========================================================================
    // Bytecode -> CIL DynamicMethod Compiler
    // =========================================================================

    private static class ZScriptJitCompiler
    {
        // Cached MethodInfo handles obtained strictly via strongly-typed delegates (zero reflection strings, trim-safe)
        private static readonly MethodInfo MGetMethodBytecode = ((Func<object?, VmFunction>)JitGetMethodBytecode).Method;
        private static readonly MethodInfo MRequireObjAndWake = ((Func<ZScriptVm, VmFunction, int, int, ZScriptObject?, object?, ZScriptObject>)JitRequireObjAndWake).Method;
        private static readonly MethodInfo MCastObjAndWake = ((Func<ZScriptVm, object?, ZScriptObject?>)JitCastObjAndWake).Method;
        private static readonly MethodInfo MPopParamStart = ((Func<ZScriptVm, int, int>)JitPopParamStart).Method;
        private static readonly MethodInfo MReadParamD = ((Func<ZScriptVm, int, long>)JitReadParamD).Method;
        private static readonly MethodInfo MReadParamF = ((Func<ZScriptVm, int, double>)JitReadParamF).Method;
        private static readonly MethodInfo MReadParamS = ((Func<ZScriptVm, int, string>)JitReadParamS).Method;
        private static readonly MethodInfo MReadParamA = ((Func<ZScriptVm, int, object?>)JitReadParamA).Method;
        private static readonly MethodInfo MSetVmRetD = ((Action<ZScriptVm, int, long>)JitSetVmRetD).Method;
        private static readonly MethodInfo MSetVmRetF = ((Action<ZScriptVm, int, double>)JitSetVmRetF).Method;
        private static readonly MethodInfo MSetVmRetS = ((Action<ZScriptVm, int, string>)JitSetVmRetS).Method;
        private static readonly MethodInfo MSetVmRetA = ((Action<ZScriptVm, int, object?>)JitSetVmRetA).Method;
        private static readonly MethodInfo MSetVmRetCount = ((Action<ZScriptVm, int>)JitSetVmRetCount).Method;
        private static readonly MethodInfo MGetRefConsts = ((Func<VmFunction, object?[]>)JitGetRefConsts).Method;
        private static readonly MethodInfo MGetArgsLen = ((SpanLenDelegate)JitGetArgsLen).Method;
        private static readonly MethodInfo MReadArgD = ((ReadSpanIntDelegate)JitReadArgD).Method;
        private static readonly MethodInfo MReadArgF = ((ReadSpanFloatDelegate)JitReadArgF).Method;
        private static readonly MethodInfo MReadArgS = ((ReadSpanStringDelegate)JitReadArgS).Method;
        private static readonly MethodInfo MReadArgA = ((ReadSpanRefDelegate)JitReadArgA).Method;
        private static readonly MethodInfo MEnterFrame = ((EnterFrameDelegate)JitEnterFrame).Method;
        private static readonly MethodInfo MExitFrame = ((Action<ZScriptVm, int, ZScriptObject?>)JitExitFrame).Method;
        private static readonly MethodInfo MCheckLoopLimit = ((Action<ZScriptVm, VmFunction, int, int, int>)JitCheckLoopLimit).Method;
        private static readonly MethodInfo MRefToBool = ((Func<object?, long>)JitRefToBool).Method;
        private static readonly MethodInfo MStringToBool = ((Func<string?, long>)JitStringToBool).Method;
        private static readonly MethodInfo MIntToString = ((Func<long, string>)JitIntToString).Method;
        private static readonly MethodInfo MFloatToString = ((Func<double, string>)JitFloatToString).Method;
        private static readonly MethodInfo MNameToString = ((Func<ZScriptVm, long, string>)JitNameToString).Method;
        private static readonly MethodInfo MStringToName = ((Func<ZScriptVm, string?, long>)JitStringToName).Method;
        private static readonly MethodInfo MStringToColor = ((Func<string?, long>)JitStringToColor).Method;
        private static readonly MethodInfo MStringToChar = ((Func<string?, long>)JitStringToChar).Method;
        private static readonly MethodInfo MRefToString = ((Func<object?, string>)JitRefToString).Method;
        private static readonly MethodInfo MRefToName = ((Func<ZScriptVm, object?, long>)JitRefToName).Method;
        private static readonly MethodInfo MVecClone = ((Func<object?, object?>)JitVecClone).Method;
        private static readonly MethodInfo MDynCastObj = ((Func<object?, object?, object?>)JitDynCastObj).Method;
        private static readonly MethodInfo MDynCastClass = ((Func<object?, object?, object?>)JitDynCastClass).Method;
        private static readonly MethodInfo MCastStrToClass = ((Func<ZScriptVm, string?, object?, object?>)JitCastStrToClass).Method;
        private static readonly MethodInfo MIsType = ((Func<ZScriptVm, object?, object?, long>)JitIsType).Method;
        private static readonly MethodInfo MDivI = ((Func<ZScriptVm, VmFunction, int, int, long, long, long>)JitDivI).Method;
        private static readonly MethodInfo MDivU = ((Func<ZScriptVm, VmFunction, int, int, long, long, long>)JitDivU).Method;
        private static readonly MethodInfo MModI = ((Func<ZScriptVm, VmFunction, int, int, long, long, long>)JitModI).Method;
        private static readonly MethodInfo MModU = ((Func<ZScriptVm, VmFunction, int, int, long, long, long>)JitModU).Method;
        private static readonly MethodInfo MAbsI = ((Func<long, long>)JitAbsI).Method;
        private static readonly MethodInfo MMinI = ((Func<long, long, long>)JitMinI).Method;
        private static readonly MethodInfo MMaxI = ((Func<long, long, long>)JitMaxI).Method;
        private static readonly MethodInfo MAbsF = ((Func<double, double>)JitAbsF).Method;
        private static readonly MethodInfo MMinF = ((Func<double, double, double>)JitMinF).Method;
        private static readonly MethodInfo MMaxF = ((Func<double, double, double>)JitMaxF).Method;
        private static readonly MethodInfo MPowF = ((Func<double, double, double>)JitPowF).Method;
        private static readonly MethodInfo MAtan2Deg = ((Func<double, double, double>)JitAtan2Deg).Method;
        private static readonly MethodInfo MFlop = ((Func<int, double, double>)JitFlop).Method;
        private static readonly MethodInfo MMakeVec2 = ((Func<double, double, object>)JitMakeVec2).Method;
        private static readonly MethodInfo MMakeVec3 = ((Func<double, double, double, object>)JitMakeVec3).Method;
        private static readonly MethodInfo MMakeVec4 = ((Func<double, double, double, double, object>)JitMakeVec4).Method;
        private static readonly MethodInfo MVecGetComp = ((Func<object?, int, double>)JitVecGetComp).Method;
        private static readonly MethodInfo MVecSetComp = ((Func<object?, int, double, object?>)JitVecSetComp).Method;
        private static readonly MethodInfo MVecAdd = ((Func<object?, object?, object>)JitVecAdd).Method;
        private static readonly MethodInfo MVecSub = ((Func<object?, object?, object>)JitVecSub).Method;
        private static readonly MethodInfo MVecMulScalar = ((Func<object?, double, object>)JitVecMulScalar).Method;
        private static readonly MethodInfo MVecAddScaled = ((Func<object?, object?, double, object>)JitVecAddScaled).Method;
        private static readonly MethodInfo MVecAddScaledInPlace = ((Func<object?, object?, double, object>)JitVecAddScaledInPlace).Method;
        private static readonly MethodInfo MDirectLevelSpawnParticle = ((Action<ZScriptVm, object?>)JitDirectLevelSpawnParticle).Method;
        private static readonly MethodInfo MDirectTexManCheckForTexturePop = ((Func<ZScriptVm, int, object?>)JitDirectTexManCheckForTexturePop).Method;
        private static readonly MethodInfo MDirectRandomPick2D = ((Func<long, long, long>)JitDirectRandomPick2D).Method;
        private static readonly MethodInfo MSetFieldVec2 = ((Action<ZScriptVm, VmFunction, int, int, ZScriptObject?, object?, int, double, double>)JitSetFieldVec2).Method;
        private static readonly MethodInfo MSetFieldVec3 = ((Action<ZScriptVm, VmFunction, int, int, ZScriptObject?, object?, int, double, double, double>)JitSetFieldVec3).Method;
        private static readonly MethodInfo MSetFieldVecMulScalar = ((Action<ZScriptVm, VmFunction, int, int, ZScriptObject?, object?, int, object?, double>)JitSetFieldVecMulScalar).Method;
        private static readonly MethodInfo MVecDivScalar = ((Func<object?, double, object>)JitVecDivScalar).Method;
        private static readonly MethodInfo MVecNeg = ((Func<object?, object>)JitVecNeg).Method;
        private static readonly MethodInfo MVecDot = ((Func<object?, object?, double>)JitVecDot).Method;
        private static readonly MethodInfo MVecCross = ((Func<object?, object?, object>)JitVecCross).Method;
        private static readonly MethodInfo MVecLen = ((Func<object?, double>)JitVecLen).Method;
        private static readonly MethodInfo MVecUnit = ((Func<object?, object>)JitVecUnit).Method;
        private static readonly MethodInfo MVecEq = ((Func<object?, object?, long>)JitVecEq).Method;
        private static readonly MethodInfo MQuatMul = ((Func<object?, object?, object>)JitQuatMul).Method;
        private static readonly MethodInfo MQuatMulVec3 = ((Func<object?, object?, object>)JitQuatMulVec3).Method;
        private static readonly MethodInfo MQuatConj = ((Func<object?, object>)JitQuatConj).Method;
        private static readonly MethodInfo MConcatS = ((Func<string?, string?, string>)JitConcatS).Method;
        private static readonly MethodInfo MLenS = ((Func<string?, long>)JitLenS).Method;
        private static readonly MethodInfo MEqS = ((Func<string?, string?, long>)JitEqS).Method;
        private static readonly MethodInfo MEqSNoCase = ((Func<string?, string?, long>)JitEqSNoCase).Method;
        private static readonly MethodInfo MLtS = ((Func<string?, string?, long>)JitLtS).Method;
        private static readonly MethodInfo MLeS = ((Func<string?, string?, long>)JitLeS).Method;
        private static readonly MethodInfo MCmp3S = ((Func<string?, string?, long>)JitCmp3S).Method;
        private static readonly MethodInfo MCmp3I = ((Func<long, long, long>)JitCmp3I).Method;
        private static readonly MethodInfo MApproxEqF = ((Func<double, double, long>)JitApproxEqF).Method;
        private static readonly MethodInfo MCmp3F = ((Func<double, double, long>)JitCmp3F).Method;
        private static readonly MethodInfo MOrderedF = ((Func<double, double, long>)JitOrderedF).Method;
        private static readonly MethodInfo MEqA = ((Func<object?, object?, long>)JitEqA).Method;
        private static readonly MethodInfo MNeA = ((Func<object?, object?, long>)JitNeA).Method;
        private static readonly MethodInfo MNullCheck = ((Action<ZScriptVm, VmFunction, int, int, object?>)JitNullCheck).Method;
        private static readonly MethodInfo MThrowAbort = ((Action<ZScriptVm, VmFunction, int, int, string>)JitThrowAbort).Method;
        private static readonly MethodInfo MNewObj = ((Func<ZScriptVm, object?, object?>)JitNewObj).Method;
        private static readonly MethodInfo MNewObjOffset = ((Func<ZScriptVm, object?, int, object?>)JitNewObjOffset).Method;
        private static readonly MethodInfo MNewObjDyn = ((Func<ZScriptVm, int, object?, string?, object?>)JitNewObjDyn).Method;
        private static readonly MethodInfo MLoadDefaultObj = ((Func<ZScriptVm, ZScriptObject?, object?, object?>)JitLoadDefaultObj).Method;
        private static readonly MethodInfo MGetFieldI = ((Func<ZScriptVm, VmFunction, int, int, ZScriptObject?, object?, int, long>)JitGetFieldI).Method;
        private static readonly MethodInfo MGetFieldF = ((Func<ZScriptVm, VmFunction, int, int, ZScriptObject?, object?, int, double>)JitGetFieldF).Method;
        private static readonly MethodInfo MGetFieldS = ((Func<ZScriptVm, VmFunction, int, int, ZScriptObject?, object?, int, string>)JitGetFieldS).Method;
        private static readonly MethodInfo MGetFieldA = ((Func<ZScriptVm, VmFunction, int, int, ZScriptObject?, object?, int, object?>)JitGetFieldA).Method;
        private static readonly MethodInfo MSetFieldI = ((Action<ZScriptVm, VmFunction, int, int, ZScriptObject?, object?, long, int>)JitSetFieldI).Method;
        private static readonly MethodInfo MSetFieldF = ((Action<ZScriptVm, VmFunction, int, int, ZScriptObject?, object?, double, int>)JitSetFieldF).Method;
        private static readonly MethodInfo MSetFieldS = ((Action<ZScriptVm, VmFunction, int, int, ZScriptObject?, object?, string, int>)JitSetFieldS).Method;
        private static readonly MethodInfo MSetFieldA = ((Action<ZScriptVm, VmFunction, int, int, ZScriptObject?, object?, object?, int>)JitSetFieldA).Method;
        private static readonly MethodInfo MSetFieldAClonedVec = ((Action<ZScriptVm, VmFunction, int, int, ZScriptObject?, object?, object?, int>)JitSetFieldAClonedVec).Method;
        private static readonly MethodInfo MCopyActorVec3ToField = ((Action<ZScriptVm, VmFunction, int, int, ZScriptObject?, object?, object?, int, int>)JitCopyActorVec3ToField).Method;
        private static readonly MethodInfo MCopyActorVec3ToArray = ((Action<ZScriptVm, VmFunction, int, int, object?, long, object?, int>)JitCopyActorVec3ToArray).Method;
        private static readonly MethodInfo MGetActorFlag1 = ((Func<ZScriptVm, object?, object?, int, long>)JitGetActorFlag1).Method;
        private static readonly MethodInfo MGetActorFlag2 = ((Func<ZScriptVm, object?, object?, int, long>)JitGetActorFlag2).Method;
        private static readonly MethodInfo MGetActorFlag3 = ((Func<ZScriptVm, object?, object?, int, long>)JitGetActorFlag3).Method;
        private static readonly MethodInfo MGetActorZDoomFlag = ((Func<ZScriptVm, object?, object?, int, long>)JitGetActorZDoomFlag).Method;
        private static readonly MethodInfo MGetActorRenderFlag = ((Func<ZScriptVm, object?, object?, int, long>)JitGetActorRenderFlag).Method;
        private static readonly MethodInfo MGetActorTargetDirect = ((Func<ZScriptVm, object?, object?>)JitGetActorTargetDirect).Method;
        private static readonly MethodInfo MGetActorCurStateDirect = ((Func<object?, object?>)JitGetActorCurStateDirect).Method;
        private static readonly MethodInfo MGetStateNextStateDirect = ((Func<object?, object?>)JitGetStateNextStateDirect).Method;
        private static readonly MethodInfo MGetActorTicsDirect = ((Func<object?, long>)JitGetActorTicsDirect).Method;
        private static readonly MethodInfo MSetActorTicsDirect = ((Action<object?, long>)JitSetActorTicsDirect).Method;
        private static readonly MethodInfo MSetActorHeightDirect = ((Action<object?, double>)JitSetActorHeightDirect).Method;
        private static readonly MethodInfo MGetLevelMapTimeDirect = ((Func<ZScriptVm, long>)JitGetLevelMapTimeDirect).Method;
        private static readonly MethodInfo MDirectCheckInventory = ((Func<ZScriptVm, object?, int, object?, ZScriptObject?, long>)JitDirectCheckInventory).Method;
        private static readonly MethodInfo MDirectCheckInvDirect = ((Func<ZScriptVm, object?, long, long, long, object?, ZScriptObject?, long>)JitDirectCheckInvDirect).Method;
        private static readonly MethodInfo MDirectCountInv = ((Func<ZScriptVm, object?, int, object?, ZScriptObject?, long>)JitDirectCountInv).Method;
        private static readonly MethodInfo MDirectCheckSight = ((Func<ZScriptVm, object?, int, long>)JitDirectCheckSight).Method;
        private static readonly MethodInfo MDirectCheckSight1 = ((Func<object?, object?, long>)JitDirectCheckSight1).Method;
        private static readonly MethodInfo MDirectResolveState = ((Func<ZScriptVm, object?, int, int, object?, ZScriptObject?, object?>)JitDirectResolveState).Method;
        private static readonly MethodInfo MDirectResolveStateDirect = ((Func<ZScriptVm, object?, long, long, int, object?, ZScriptObject?, object?>)JitDirectResolveStateDirect).Method;
        private static readonly MethodInfo MDirectInStateSequence = ((Func<ZScriptVm, int, long>)JitDirectInStateSequence).Method;
        private static readonly MethodInfo MDirectInStateSeq2 = ((Func<object?, object?, long>)JitDirectInStateSeq2).Method;
        private static readonly MethodInfo MDirectActorIsFrozen = ((Func<object?, long>)JitDirectActorIsFrozen).Method;
        private static readonly MethodInfo MDirectLevelIsFrozen = ((Func<ZScriptVm, long>)JitDirectLevelIsFrozen).Method;
        private static readonly MethodInfo MDirectActorGetAge = ((Func<object?, long>)JitDirectActorGetAge).Method;
        private static readonly MethodInfo MDirectDistance3DSquared = ((Func<ZScriptVm, object?, int, double>)JitDirectDistance3DSquared).Method;
        private static readonly MethodInfo MDirectDistance3DSq1 = ((Func<object?, object?, double>)JitDirectDistance3DSq1).Method;
        private static readonly MethodInfo MDirectDistance3D1 = ((Func<object?, object?, double>)JitDirectDistance3D1).Method;
        private static readonly MethodInfo MDirectDistance2D1 = ((Func<object?, object?, double>)JitDirectDistance2D1).Method;
        private static readonly MethodInfo MDirectIsFriend1 = ((Func<object?, object?, long>)JitDirectIsFriend1).Method;
        private static readonly MethodInfo MDirectSetState = ((Func<ZScriptVm, object?, int, long>)JitDirectSetState).Method;
        private static readonly MethodInfo MDirectSetOriginOffset = ((Action<ZScriptVm, object?, int>)JitDirectSetOriginOffset).Method;
        private static readonly MethodInfo MDirectFadeOut = ((Action<ZScriptVm, object?, int>)JitDirectFadeOut).Method;
        private static readonly MethodInfo MDirectActorChase = ((Action<ZScriptVm, object?, int>)JitDirectActorChase).Method;
        private static readonly MethodInfo MGetNativeFastD = ((Func<ZScriptVm, object?, object?, int, long>)JitGetNativeFastD).Method;
        private static readonly MethodInfo MGetNativeFastF = ((Func<ZScriptVm, object?, object?, int, double>)JitGetNativeFastF).Method;
        private static readonly MethodInfo MGetNativeSlowS = ((Func<ZScriptVm, object?, object?, string>)JitGetNativeSlowS).Method;
        private static readonly MethodInfo MGetNativeFastA = ((Func<ZScriptVm, object?, object?, int, object?>)JitGetNativeFastA).Method;
        private static readonly MethodInfo MSetNativeFastD = ((Action<ZScriptVm, object?, object?, int, int, long>)JitSetNativeFastD).Method;
        private static readonly MethodInfo MSetNativeFastF = ((Action<ZScriptVm, object?, object?, int, double>)JitSetNativeFastF).Method;
        private static readonly MethodInfo MSetNativeSlowS = ((Action<ZScriptVm, object?, object?, string>)JitSetNativeSlowS).Method;
        private static readonly MethodInfo MSetNativeSlowA = ((Action<ZScriptVm, object?, object?, object?>)JitSetNativeSlowA).Method;
        private static readonly MethodInfo MArrayGetD = ((Func<ZScriptVm, VmFunction, int, int, object?, long, long>)JitArrayGetD).Method;
        private static readonly MethodInfo MArrayGetF = ((Func<ZScriptVm, VmFunction, int, int, object?, long, double>)JitArrayGetF).Method;
        private static readonly MethodInfo MArrayGetS = ((Func<ZScriptVm, VmFunction, int, int, object?, long, string>)JitArrayGetS).Method;
        private static readonly MethodInfo MArrayGetA = ((Func<ZScriptVm, VmFunction, int, int, object?, long, object?>)JitArrayGetA).Method;
        private static readonly MethodInfo MArraySetD = ((Action<ZScriptVm, VmFunction, int, int, object?, long, long>)JitArraySetD).Method;
        private static readonly MethodInfo MArraySetF = ((Action<ZScriptVm, VmFunction, int, int, object?, long, double>)JitArraySetF).Method;
        private static readonly MethodInfo MArraySetS = ((Action<ZScriptVm, VmFunction, int, int, object?, long, string>)JitArraySetS).Method;
        private static readonly MethodInfo MArraySetA = ((Action<ZScriptVm, VmFunction, int, int, object?, long, object?>)JitArraySetA).Method;
        private static readonly MethodInfo MPushParamD = ((Action<ZScriptVm, VmFunction, int, int, long>)JitPushParamD).Method;
        private static readonly MethodInfo MPushParamF = ((Action<ZScriptVm, VmFunction, int, int, double>)JitPushParamF).Method;
        private static readonly MethodInfo MPushParamS = ((Action<ZScriptVm, VmFunction, int, int, string?>)JitPushParamS).Method;
        private static readonly MethodInfo MPushParamA = ((Action<ZScriptVm, VmFunction, int, int, object?>)JitPushParamA).Method;
        private static readonly MethodInfo MPopParamsNoOp = ((Action<ZScriptVm, int>)JitPopParamsNoOp).Method;
        private static readonly MethodInfo MFastActorTick = ((Action<ZScriptVm, VmFunction, int, int, ZScriptObject?, object?>)JitFastActorTick).Method;
        private static readonly MethodInfo MCallFastNative = ((Action<ZScriptVm, object?, object?, int, ZScriptObject?>)JitCallFastNative).Method;
        private static readonly MethodInfo MCallSlowNative = ((Action<ZScriptVm, object?, object?, int, ZScriptObject?>)JitCallSlowNative).Method;
        private static readonly MethodInfo MCallStaticScript = ((Action<ZScriptVm, VmFunction, int, int, ZScriptObject?, object?, object?, int, ZScriptObject?>)JitCallStaticScript).Method;
        private static readonly MethodInfo MCallSuper = ((Action<ZScriptVm, VmFunction, int, int, ZScriptObject?, object?, object?, int, ZScriptObject?>)JitCallSuper).Method;
        private static readonly MethodInfo MCallVirtual = ((Action<ZScriptVm, VmFunction, int, int, ZScriptObject?, int, object?, int, ZScriptObject?>)JitCallVirtual).Method;
        private static readonly MethodInfo MCallArrayMethod = ((Action<ZScriptVm, VmFunction, int, int, object?, int, int>)JitCallArrayMethod).Method;
        private static readonly MethodInfo MDirectArrSize = ((Func<ZScriptVm, VmFunction, int, int, object?, long>)JitDirectArrSize).Method;
        private static readonly MethodInfo MCallMapMethod = ((Action<ZScriptVm, VmFunction, int, int, object?, int, int>)JitCallMapMethod).Method;
        private static readonly MethodInfo MCallStringMethod = ((Action<ZScriptVm, string?, int, int>)JitCallStringMethod).Method;
        private static readonly MethodInfo MDirectStrLength = ((Func<string?, long>)JitDirectStrLength).Method;
        private static readonly MethodInfo MDirectStrIndexOf = ((Func<ZScriptVm, string?, int, long>)JitDirectStrIndexOf).Method;
        private static readonly MethodInfo MDirectStrIndexOf1 = ((Func<string?, string?, long>)JitDirectStrIndexOf1).Method;
        private static readonly MethodInfo MSetRetD = ((SetRetDDelegate)JitSetRetD).Method;
        private static readonly MethodInfo MSetRetF = ((SetRetFDelegate)JitSetRetF).Method;
        private static readonly MethodInfo MSetRetS = ((SetRetSDelegate)JitSetRetS).Method;
        private static readonly MethodInfo MSetRetA = ((SetRetADelegate)JitSetRetA).Method;
        private static readonly MethodInfo MGetRetD = ((Func<ZScriptVm, int, int, long, long>)JitGetRetD).Method;
        private static readonly MethodInfo MGetRetF = ((Func<ZScriptVm, int, int, double, double>)JitGetRetF).Method;
        private static readonly MethodInfo MGetRetS = ((Func<ZScriptVm, int, int, string, string>)JitGetRetS).Method;
        private static readonly MethodInfo MGetRetA = ((Func<ZScriptVm, int, int, object?, object?>)JitGetRetA).Method;

        public static ZScriptJitDelegate? TryCompile(VmFunction fn)
        {
            if (!RuntimeFeature.IsDynamicCodeCompiled)
                return null;

            var code = fn.Code;
            int codeLen = code.Length;
            if (codeLen == 0 || codeLen > 2048 || fn.NumRegD > 256 || fn.NumRegF > 256 || fn.NumRegS > 256 || fn.NumRegA > 256)
                return null;

            try
            {
                return CompileCore(fn, code, codeLen);
            }
            catch
            {
                return null;
            }
        }

        private static ZScriptJitDelegate? CompileCore(VmFunction fn, VmInstruction[] code, int codeLen)
        {
            var dm = new DynamicMethod(
                $"zjit_{fn.FullName}",
                typeof(int),
                [typeof(VmFunction), typeof(ZScriptVm), typeof(ZScriptObject), typeof(ReadOnlySpan<ZScriptValue>), typeof(Span<ZScriptValue>), typeof(ZScriptObject)],
                typeof(ZScriptVm).Module,
                skipVisibility: true);

            var il = dm.GetILGenerator();

            // Declare locals for VM register banks
            var locD = new LocalBuilder[fn.NumRegD];
            var locF = new LocalBuilder[fn.NumRegF];
            var locS = new LocalBuilder[fn.NumRegS];
            var locA = new LocalBuilder[fn.NumRegA];
            for (int i = 0; i < locD.Length; i++) locD[i] = il.DeclareLocal(typeof(long));
            for (int i = 0; i < locF.Length; i++) locF[i] = il.DeclareLocal(typeof(double));
            for (int i = 0; i < locS.Length; i++) locS[i] = il.DeclareLocal(typeof(string));
            for (int i = 0; i < locA.Length; i++) locA[i] = il.DeclareLocal(typeof(object));

            var locPrevInvoker = il.DeclareLocal(typeof(ZScriptObject));
            var locActiveInvoker = il.DeclareLocal(typeof(ZScriptObject));
            var locFrameIdx = il.DeclareLocal(typeof(int));
            LocalBuilder? locRefConsts = fn.RefConsts.Length > 0 ? il.DeclareLocal(typeof(object?[])) : null;

            // Initialize pinned local string registers to string.Empty (matches interpreter)
            for (int i = 0; i < fn.NumLocalS && i < locS.Length; i++)
            {
                il.Emit(OpCodes.Ldstr, string.Empty);
                il.Emit(OpCodes.Stloc, locS[i]);
            }

            // EnterFrame(vm, fn, self, invoker, out prevInvoker, out activeInvoker)
            il.Emit(OpCodes.Ldarg_1);
            il.Emit(OpCodes.Ldarg_0);
            il.Emit(OpCodes.Ldarg_2);
            il.Emit(OpCodes.Ldarg_S, (byte)5);
            il.Emit(OpCodes.Ldloca, locPrevInvoker);
            il.Emit(OpCodes.Ldloca, locActiveInvoker);
            il.Emit(OpCodes.Call, MEnterFrame);
            il.Emit(OpCodes.Stloc, locFrameIdx);

            if (locRefConsts != null)
            {
                il.Emit(OpCodes.Ldarg_0);
                il.Emit(OpCodes.Call, MGetRefConsts);
                il.Emit(OpCodes.Stloc, locRefConsts);
            }

            if (fn.HasSelf && fn.SelfRegA < locA.Length)
            {
                il.Emit(OpCodes.Ldarg_2);
                il.Emit(OpCodes.Stloc, locA[fn.SelfRegA]);
            }
            if (fn.HasInvoker && fn.InvokerRegA < locA.Length)
            {
                il.Emit(OpCodes.Ldloc, locActiveInvoker);
                il.Emit(OpCodes.Stloc, locA[fn.InvokerRegA]);
            }

            // Bind incoming parameters
            var bindings = fn.ParamBindings;
            if (bindings.Length > 0)
            {
                var locArgLen = il.DeclareLocal(typeof(int));
                il.Emit(OpCodes.Ldarg_3);
                il.Emit(OpCodes.Call, MGetArgsLen);
                il.Emit(OpCodes.Stloc, locArgLen);
                var doneArgsLabel = il.DefineLabel();
                for (int i = 0; i < bindings.Length; i++)
                {
                    il.Emit(OpCodes.Ldloc, locArgLen);
                    il.Emit(OpCodes.Ldc_I4, i);
                    il.Emit(OpCodes.Ble, doneArgsLabel);
                    var (kind, regIdx) = bindings[i];
                    il.Emit(OpCodes.Ldarg_3);
                    il.Emit(OpCodes.Ldc_I4, i);
                    switch (kind)
                    {
                        case ZScriptRegKind.Int:
                            il.Emit(OpCodes.Call, MReadArgD);
                            il.Emit(OpCodes.Stloc, locD[regIdx]);
                            break;
                        case ZScriptRegKind.Float:
                            il.Emit(OpCodes.Call, MReadArgF);
                            il.Emit(OpCodes.Stloc, locF[regIdx]);
                            break;
                        case ZScriptRegKind.String:
                            il.Emit(OpCodes.Call, MReadArgS);
                            il.Emit(OpCodes.Stloc, locS[regIdx]);
                            break;
                        case ZScriptRegKind.Ref:
                            il.Emit(OpCodes.Call, MReadArgA);
                            il.Emit(OpCodes.Stloc, locA[regIdx]);
                            break;
                    }
                }
                il.MarkLabel(doneArgsLabel);
            }

            int inlineBudget = 256;
            var activeInlineStack = new HashSet<VmFunction>(ReferenceEqualityComparer.Instance) { fn };
            if (!EmitFunctionBody(il, fn, null, null, locRefConsts, locD, locF, locS, locA,
                    locFrameIdx, locPrevInvoker, locActiveInvoker,
                    isInline: false, inlineEndLabel: default, inlineDepth: 0, pooledSlotBase: 0, ref inlineBudget, activeInlineStack,
                    inlineDirectRetLoc: null, inlineDirectRetOp: VmOpcode.Nop))
            {
                return null;
            }

            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locFrameIdx); il.Emit(OpCodes.Ldloc, locPrevInvoker);
            il.Emit(OpCodes.Call, MExitFrame);
            il.Emit(OpCodes.Ldc_I4_0);
            il.Emit(OpCodes.Ret);

            return dm.CreateDelegate<ZScriptJitDelegate>(fn);
        }

        private static bool CanInlineCallee(
            VmFunction callee,
            int argCount,
            int inlineDepth,
            int pooledSlotBase,
            int inlineBudget,
            HashSet<VmFunction> activeInlineStack,
            out VmOpcode singleSetRetOp,
            out bool hasUniformSingleSlotRet)
        {
            singleSetRetOp = VmOpcode.Nop;
            hasUniformSingleSlotRet = true;
            if (inlineDepth >= 2 || callee.Code.Length == 0 || callee.Code.Length > 96 || callee.Code.Length > inlineBudget)
                return false;
            if (callee.HasInvoker || callee.ReturnCount > 1 || activeInlineStack.Contains(callee))
                return false;
            if (callee.NumRegD > 24 || callee.NumRegF > 16 || callee.NumRegS > 8 || callee.NumRegA > 16)
                return false;
            if (argCount < callee.ParamBindings.Length)
                return false;

            // Ensure caller + inlined callee pooled local struct slots stay within PooledStructsPerDepth (8)
            var calleeRefs = callee.RefConsts;
            int calleeMaxPooledSlots = 0;
            for (int i = 0; i < calleeRefs.Length; i++)
            {
                if (calleeRefs[i] is ZScriptPooledStructSpec ps && ps.SlotIndex + 1 > calleeMaxPooledSlots)
                    calleeMaxPooledSlots = ps.SlotIndex + 1;
            }
            if (pooledSlotBase + calleeMaxPooledSlots > PooledStructsPerDepth)
                return false;

            var c = callee.Code;
            int len = c.Length;
            for (int i = 0; i < len; i++)
            {
                var ins = c[i];
                switch (ins.Op)
                {
                    case VmOpcode.Jmp:
                    {
                        int target = i + 1 + ins.S24;
                        if (target < 0 || target > len) return false;
                        break;
                    }
                    case VmOpcode.JmpIfFalse:
                    case VmOpcode.JmpIfTrue:
                    {
                        int target = i + 1 + ins.S16;
                        if (target < 0 || target > len) return false;
                        break;
                    }
                    case VmOpcode.SetRetD:
                    case VmOpcode.SetRetF:
                    case VmOpcode.SetRetS:
                    case VmOpcode.SetRetA:
                        if (ins.A != 0)
                            hasUniformSingleSlotRet = false;
                        else if (singleSetRetOp == VmOpcode.Nop)
                            singleSetRetOp = ins.Op;
                        else if (singleSetRetOp != ins.Op)
                            hasUniformSingleSlotRet = false;
                        break;
                }
            }
            return true;
        }

        private static bool EmitFunctionBody(
            ILGenerator il,
            VmFunction fn,
            LocalBuilder? fnLocal,
            LocalBuilder? selfLocal,
            LocalBuilder? locRefConsts,
            LocalBuilder[] locD,
            LocalBuilder[] locF,
            LocalBuilder[] locS,
            LocalBuilder[] locA,
            LocalBuilder locFrameIdx,
            LocalBuilder locPrevInvoker,
            LocalBuilder locActiveInvoker,
            bool isInline,
            Label inlineEndLabel,
            int inlineDepth,
            int pooledSlotBase,
            ref int inlineBudget,
            HashSet<VmFunction> activeInlineStack,
            LocalBuilder? inlineDirectRetLoc,
            VmOpcode inlineDirectRetOp)
        {
            var code = fn.Code;
            int codeLen = code.Length;
            int nextPooledSlotBase = pooledSlotBase;
            for (int i = 0; i < fn.RefConsts.Length; i++)
            {
                if (fn.RefConsts[i] is ZScriptPooledStructSpec ps && pooledSlotBase + ps.SlotIndex + 1 > nextPooledSlotBase)
                    nextPooledSlotBase = pooledSlotBase + ps.SlotIndex + 1;
            }
            var isBranchTarget = new bool[codeLen + 1];
            for (int i = 0; i < codeLen; i++)
            {
                var ins = code[i];
                int target = ins.Op switch
                {
                    VmOpcode.Jmp => i + 1 + ins.S24,
                    VmOpcode.JmpIfFalse or VmOpcode.JmpIfTrue => i + 1 + ins.S16,
                    _ => -1
                };
                if (target >= 0)
                {
                    if (target > codeLen)
                        return false;
                    isBranchTarget[target] = true;
                }
            }

            var labels = new Label[codeLen + 1];
            for (int i = 0; i <= codeLen; i++)
                if (isBranchTarget[i])
                    labels[i] = il.DefineLabel();

            void EmitFn()
            {
                if (fnLocal != null) il.Emit(OpCodes.Ldloc, fnLocal);
                else il.Emit(OpCodes.Ldarg_0);
            }

            void EmitSelf()
            {
                if (selfLocal != null) il.Emit(OpCodes.Ldloc, selfLocal);
                else il.Emit(OpCodes.Ldarg_2);
            }

            void EmitRefConst(int idx)
            {
                il.Emit(OpCodes.Ldloc, locRefConsts!);
                il.Emit(OpCodes.Ldc_I4, idx);
                il.Emit(OpCodes.Ldelem_Ref);
            }

            void EmitLocAOrNull(int idx)
            {
                if ((uint)idx < (uint)locA.Length)
                    il.Emit(OpCodes.Ldloc, locA[idx]);
                else
                    il.Emit(OpCodes.Ldnull);
            }

            bool TryEmitInlineCall(
                ZScriptMethodInfo method,
                VmFunction callee,
                int callRefIdx,
                bool isSuper,
                int recvReg,
                int argCount,
                int callPc,
                ref int curPc,
                ref int budget,
                LocalBuilder? directSingleRefArg = null)
            {
                if (!CanInlineCallee(callee, argCount, inlineDepth, nextPooledSlotBase, budget, activeInlineStack, out var singleSetRetOp, out bool hasUniformSingleSlotRet))
                    return false;

                LocalBuilder? directRetLoc = null;
                VmOpcode directRetOp = VmOpcode.Nop;
                bool consumeNextGetRet = false;
                if (callee.ReturnCount == 1 && hasUniformSingleSlotRet && singleSetRetOp != VmOpcode.Nop &&
                    curPc + 1 < codeLen && !isBranchTarget[curPc + 1])
                {
                    var nextRet = code[curPc + 1];
                    if (nextRet.B == 0 && nextRet.C == 0)
                    {
                        if (nextRet.Op == VmOpcode.GetRetD && singleSetRetOp == VmOpcode.SetRetD)
                        {
                            directRetLoc = locD[nextRet.A];
                            directRetOp = VmOpcode.SetRetD;
                            consumeNextGetRet = true;
                        }
                        else if (nextRet.Op == VmOpcode.GetRetF && singleSetRetOp == VmOpcode.SetRetF)
                        {
                            directRetLoc = locF[nextRet.A];
                            directRetOp = VmOpcode.SetRetF;
                            consumeNextGetRet = true;
                        }
                        else if (nextRet.Op == VmOpcode.GetRetS && singleSetRetOp == VmOpcode.SetRetS)
                        {
                            directRetLoc = locS[nextRet.A];
                            directRetOp = VmOpcode.SetRetS;
                            consumeNextGetRet = true;
                        }
                        else if (nextRet.Op == VmOpcode.GetRetA && singleSetRetOp == VmOpcode.SetRetA)
                        {
                            directRetLoc = locA[nextRet.A];
                            directRetOp = VmOpcode.SetRetA;
                            consumeNextGetRet = true;
                        }
                    }
                }

                // Resolve sub-function object & ref constants
                var subFnLocal = il.DeclareLocal(typeof(VmFunction));
                EmitRefConst(callRefIdx);
                il.Emit(OpCodes.Call, MGetMethodBytecode);
                il.Emit(OpCodes.Stloc, subFnLocal);

                LocalBuilder? subRefConsts = null;
                if (callee.RefConsts.Length > 0)
                {
                    subRefConsts = il.DeclareLocal(typeof(object?[]));
                    il.Emit(OpCodes.Ldloc, subFnLocal);
                    il.Emit(OpCodes.Call, MGetRefConsts);
                    il.Emit(OpCodes.Stloc, subRefConsts);
                }

                // Resolve and validate receiver
                var subSelfLocal = il.DeclareLocal(typeof(ZScriptObject));
                if (!isSuper && method.IsStatic)
                {
                    il.Emit(OpCodes.Ldnull);
                    il.Emit(OpCodes.Stloc, subSelfLocal);
                }
                else if (fn.HasSelf && recvReg == fn.SelfRegA)
                {
                    EmitSelf();
                    il.Emit(OpCodes.Stloc, subSelfLocal);
                }
                else
                {
                    bool allowNullConstCall = !isSuper && !method.IsVirtual && method.Modifiers.HasFlag(Compiler.Ast.ZScriptModifiers.ReadOnly);
                    if (allowNullConstCall)
                    {
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldloc, locA[recvReg]);
                        il.Emit(OpCodes.Call, MCastObjAndWake);
                        il.Emit(OpCodes.Stloc, subSelfLocal);
                    }
                    else
                    {
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, callPc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        EmitSelf(); il.Emit(OpCodes.Ldloc, locA[recvReg]);
                        il.Emit(OpCodes.Call, MRequireObjAndWake);
                        il.Emit(OpCodes.Stloc, subSelfLocal);
                    }
                }

                // Declare & initialize callee registers (explicit zero-init protects loop-nested inline sites)
                var subLocD = new LocalBuilder[callee.NumRegD];
                var subLocF = new LocalBuilder[callee.NumRegF];
                var subLocS = new LocalBuilder[callee.NumRegS];
                var subLocA = new LocalBuilder[callee.NumRegA];
                for (int i = 0; i < subLocD.Length; i++) subLocD[i] = il.DeclareLocal(typeof(long));
                for (int i = 0; i < subLocF.Length; i++) subLocF[i] = il.DeclareLocal(typeof(double));
                for (int i = 0; i < subLocS.Length; i++) subLocS[i] = il.DeclareLocal(typeof(string));
                for (int i = 0; i < subLocA.Length; i++) subLocA[i] = il.DeclareLocal(typeof(object));

                for (int i = 0; i < callee.NumLocalD && i < subLocD.Length; i++) { il.Emit(OpCodes.Ldc_I8, 0L); il.Emit(OpCodes.Stloc, subLocD[i]); }
                for (int i = 0; i < callee.NumLocalF && i < subLocF.Length; i++) { il.Emit(OpCodes.Ldc_R8, 0.0); il.Emit(OpCodes.Stloc, subLocF[i]); }
                for (int i = 0; i < callee.NumLocalS && i < subLocS.Length; i++) { il.Emit(OpCodes.Ldstr, string.Empty); il.Emit(OpCodes.Stloc, subLocS[i]); }
                for (int i = 0; i < callee.NumLocalA && i < subLocA.Length; i++) { il.Emit(OpCodes.Ldnull); il.Emit(OpCodes.Stloc, subLocA[i]); }

                if (callee.HasSelf && callee.SelfRegA < subLocA.Length)
                {
                    il.Emit(OpCodes.Ldloc, subSelfLocal);
                    il.Emit(OpCodes.Stloc, subLocA[callee.SelfRegA]);
                }

                // Pop arguments from vm.m_paramStack directly into callee parameter locals
                if (directSingleRefArg != null)
                {
                    var subBindings = callee.ParamBindings;
                    if (subBindings.Length == 1 && subBindings[0].Kind == ZScriptRegKind.Ref)
                    {
                        il.Emit(OpCodes.Ldloc, directSingleRefArg);
                        il.Emit(OpCodes.Stloc, subLocA[subBindings[0].RegIndex]);
                    }
                }
                else if (argCount > 0)
                {
                    var locArgStart = il.DeclareLocal(typeof(int));
                    il.Emit(OpCodes.Ldarg_1);
                    il.Emit(OpCodes.Ldc_I4, argCount);
                    il.Emit(OpCodes.Call, MPopParamStart);
                    il.Emit(OpCodes.Stloc, locArgStart);

                    var subBindings = callee.ParamBindings;
                    for (int bi = 0; bi < subBindings.Length; bi++)
                    {
                        var (kind, regIdx) = subBindings[bi];
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldloc, locArgStart);
                        if (bi > 0)
                        {
                            il.Emit(OpCodes.Ldc_I4, bi);
                            il.Emit(OpCodes.Add);
                        }
                        switch (kind)
                        {
                            case ZScriptRegKind.Int:    il.Emit(OpCodes.Call, MReadParamD); il.Emit(OpCodes.Stloc, subLocD[regIdx]); break;
                            case ZScriptRegKind.Float:  il.Emit(OpCodes.Call, MReadParamF); il.Emit(OpCodes.Stloc, subLocF[regIdx]); break;
                            case ZScriptRegKind.String: il.Emit(OpCodes.Call, MReadParamS); il.Emit(OpCodes.Stloc, subLocS[regIdx]); break;
                            case ZScriptRegKind.Ref:    il.Emit(OpCodes.Call, MReadParamA); il.Emit(OpCodes.Stloc, subLocA[regIdx]); break;
                        }
                    }
                }

                // Initialize direct return register AFTER subSelfLocal and params have been read,
                // because the register allocator may reuse recvReg as the GetRetA destination!
                if (directRetLoc != null)
                {
                    switch (directRetOp)
                    {
                        case VmOpcode.SetRetD: il.Emit(OpCodes.Ldc_I8, 0L); il.Emit(OpCodes.Stloc, directRetLoc); break;
                        case VmOpcode.SetRetF: il.Emit(OpCodes.Ldc_R8, 0.0); il.Emit(OpCodes.Stloc, directRetLoc); break;
                        case VmOpcode.SetRetS: il.Emit(OpCodes.Ldstr, string.Empty); il.Emit(OpCodes.Stloc, directRetLoc); break;
                        case VmOpcode.SetRetA: il.Emit(OpCodes.Ldnull); il.Emit(OpCodes.Stloc, directRetLoc); break;
                    }
                }

                budget -= callee.Code.Length;
                activeInlineStack.Add(callee);
                var subEndLabel = il.DefineLabel();
                bool ok = EmitFunctionBody(il, callee, subFnLocal, subSelfLocal, subRefConsts,
                    subLocD, subLocF, subLocS, subLocA,
                    locFrameIdx, locPrevInvoker, locActiveInvoker,
                    isInline: true, inlineEndLabel: subEndLabel, inlineDepth: inlineDepth + 1,
                    pooledSlotBase: nextPooledSlotBase,
                    ref budget, activeInlineStack, directRetLoc, directRetOp);
                activeInlineStack.Remove(callee);
                if (!ok)
                    return false;

                il.MarkLabel(subEndLabel);
                if (consumeNextGetRet)
                    curPc++;
                return true;
            }

            for (int pc = 0; pc < codeLen; pc++)
            {
                if (isBranchTarget[pc])
                    il.MarkLabel(labels[pc]);

                var ins = code[pc];
                switch (ins.Op)
                {
                    case VmOpcode.Nop:
                        break;

                    // Loads
                    case VmOpcode.LoadIntImm:
                        il.Emit(OpCodes.Ldc_I8, (long)ins.S16);
                        il.Emit(OpCodes.Stloc, locD[ins.A]);
                        break;
                    case VmOpcode.LoadIntConst:
                        il.Emit(OpCodes.Ldc_I8, fn.IntConsts[ins.U16]);
                        il.Emit(OpCodes.Stloc, locD[ins.A]);
                        break;
                    case VmOpcode.LoadFloatConst:
                        il.Emit(OpCodes.Ldc_R8, fn.FloatConsts[ins.U16]);
                        il.Emit(OpCodes.Stloc, locF[ins.A]);
                        break;
                    case VmOpcode.LoadStringConst:
                        il.Emit(OpCodes.Ldstr, fn.StringConsts[ins.U16] ?? string.Empty);
                        il.Emit(OpCodes.Stloc, locS[ins.A]);
                        break;
                    case VmOpcode.LoadRefConst:
                        EmitRefConst(ins.U16);
                        il.Emit(OpCodes.Stloc, locA[ins.A]);
                        break;
                    case VmOpcode.LoadNull:
                        il.Emit(OpCodes.Ldnull);
                        il.Emit(OpCodes.Stloc, locA[ins.A]);
                        break;

                    // Moves
                    case VmOpcode.MoveD: il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.MoveF: il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Stloc, locF[ins.A]); break;
                    case VmOpcode.MoveS: il.Emit(OpCodes.Ldloc, locS[ins.B]); il.Emit(OpCodes.Stloc, locS[ins.A]); break;
                    case VmOpcode.MoveA: il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Stloc, locA[ins.A]); break;

                    // Conversions & RTTI
                    case VmOpcode.IntToFloat:
                        il.Emit(OpCodes.Ldloc, locD[ins.B]);
                        il.Emit(OpCodes.Conv_R8);
                        il.Emit(OpCodes.Stloc, locF[ins.A]);
                        break;
                    case VmOpcode.FloatToInt:
                        il.Emit(OpCodes.Ldloc, locF[ins.B]);
                        il.Emit(OpCodes.Conv_I8);
                        il.Emit(OpCodes.Stloc, locD[ins.A]);
                        break;
                    case VmOpcode.IntToBool:
                        il.Emit(OpCodes.Ldloc, locD[ins.B]);
                        il.Emit(OpCodes.Ldc_I8, 0L);
                        il.Emit(OpCodes.Ceq);
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ceq);
                        il.Emit(OpCodes.Conv_I8);
                        il.Emit(OpCodes.Stloc, locD[ins.A]);
                        break;
                    case VmOpcode.FloatToBool:
                        il.Emit(OpCodes.Ldloc, locF[ins.B]);
                        il.Emit(OpCodes.Ldc_R8, 0.0);
                        il.Emit(OpCodes.Ceq);
                        il.Emit(OpCodes.Ldc_I4_0);
                        il.Emit(OpCodes.Ceq);
                        il.Emit(OpCodes.Conv_I8);
                        il.Emit(OpCodes.Stloc, locD[ins.A]);
                        break;
                    case VmOpcode.StringToBool:
                        il.Emit(OpCodes.Ldloc, locS[ins.B]);
                        il.Emit(OpCodes.Call, MStringToBool);
                        il.Emit(OpCodes.Stloc, locD[ins.A]);
                        break;
                    case VmOpcode.RefToBool:
                        il.Emit(OpCodes.Ldloc, locA[ins.B]);
                        il.Emit(OpCodes.Call, MRefToBool);
                        il.Emit(OpCodes.Stloc, locD[ins.A]);
                        break;
                    case VmOpcode.IntToString:
                        il.Emit(OpCodes.Ldloc, locD[ins.B]);
                        il.Emit(OpCodes.Call, MIntToString);
                        il.Emit(OpCodes.Stloc, locS[ins.A]);
                        break;
                    case VmOpcode.FloatToString:
                        il.Emit(OpCodes.Ldloc, locF[ins.B]);
                        il.Emit(OpCodes.Call, MFloatToString);
                        il.Emit(OpCodes.Stloc, locS[ins.A]);
                        break;
                    case VmOpcode.NameToString:
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldloc, locD[ins.B]);
                        il.Emit(OpCodes.Call, MNameToString);
                        il.Emit(OpCodes.Stloc, locS[ins.A]);
                        break;
                    case VmOpcode.StringToName:
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldloc, locS[ins.B]);
                        il.Emit(OpCodes.Call, MStringToName);
                        il.Emit(OpCodes.Stloc, locD[ins.A]);
                        break;
                    case VmOpcode.StringToColor:
                        if (pc > 0 && !isBranchTarget[pc] && code[pc - 1].Op == VmOpcode.LoadStringConst && code[pc - 1].A == ins.B)
                        {
                            il.Emit(OpCodes.Ldc_I8, (long)ZScriptColor.Parse(fn.StringConsts[code[pc - 1].U16] ?? string.Empty));
                            il.Emit(OpCodes.Stloc, locD[ins.A]);
                            break;
                        }
                        il.Emit(OpCodes.Ldloc, locS[ins.B]);
                        il.Emit(OpCodes.Call, MStringToColor);
                        il.Emit(OpCodes.Stloc, locD[ins.A]);
                        break;
                    case VmOpcode.StringToChar:
                        il.Emit(OpCodes.Ldloc, locS[ins.B]);
                        il.Emit(OpCodes.Call, MStringToChar);
                        il.Emit(OpCodes.Stloc, locD[ins.A]);
                        break;
                    case VmOpcode.RefToString:
                        il.Emit(OpCodes.Ldloc, locA[ins.B]);
                        il.Emit(OpCodes.Call, MRefToString);
                        il.Emit(OpCodes.Stloc, locS[ins.A]);
                        break;
                    case VmOpcode.RefToName:
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldloc, locA[ins.B]);
                        il.Emit(OpCodes.Call, MRefToName);
                        il.Emit(OpCodes.Stloc, locD[ins.A]);
                        break;
                    case VmOpcode.VecClone:
                        if (pc + 1 < codeLen && !isBranchTarget[pc + 1] && ins.A >= fn.NumLocalA &&
                            code[pc + 1].Op == VmOpcode.SetFieldA && code[pc + 1].B == ins.A && code[pc + 1].A != ins.A &&
                            IsTempRegADeadAfter(fn, code, pc + 1, ins.A))
                        {
                            var nextSet = code[pc + 1];
                            il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc + 1); il.Emit(OpCodes.Ldloc, locFrameIdx);
                            EmitSelf(); il.Emit(OpCodes.Ldloc, locA[nextSet.A]); il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldc_I4, (int)nextSet.C);
                            il.Emit(OpCodes.Call, MSetFieldAClonedVec);
                            pc++;
                            break;
                        }
                        if (pc + 2 < codeLen && !isBranchTarget[pc + 1] && !isBranchTarget[pc + 2] &&
                            ins.A >= fn.NumLocalA &&
                            code[pc + 1].Op == VmOpcode.PushParamA && code[pc + 1].A == ins.A &&
                            IsTempRegADeadAfter(fn, code, pc + 1, ins.A) &&
                            code[pc + 2].Op == VmOpcode.CallStatic && code[pc + 2].B == 1 &&
                            fn.RefConsts[code[pc + 2].A] is ZScriptMethodInfo inlineM &&
                            inlineM.NativeImpl == null && inlineM.Bytecode is { } inlineCallee &&
                            CanSkipVecCloneForInlinedSingleRefParam(inlineCallee))
                        {
                            int inlinePc = pc + 2;
                            if (TryEmitInlineCall(inlineM, inlineCallee, code[pc + 2].A, isSuper: false,
                                    recvReg: code[pc + 2].C, argCount: 1, callPc: pc + 2, ref inlinePc, ref inlineBudget,
                                    directSingleRefArg: locA[ins.B]))
                            {
                                pc = inlinePc;
                                break;
                            }
                        }
                        il.Emit(OpCodes.Ldloc, locA[ins.B]);
                        il.Emit(OpCodes.Call, MVecClone);
                        il.Emit(OpCodes.Stloc, locA[ins.A]);
                        break;
                    case VmOpcode.DynCastObj:
                        il.Emit(OpCodes.Ldloc, locA[ins.B]);
                        EmitRefConst(ins.C);
                        il.Emit(OpCodes.Call, MDynCastObj);
                        il.Emit(OpCodes.Stloc, locA[ins.A]);
                        break;
                    case VmOpcode.DynCastClass:
                        il.Emit(OpCodes.Ldloc, locA[ins.B]);
                        EmitRefConst(ins.C);
                        il.Emit(OpCodes.Call, MDynCastClass);
                        il.Emit(OpCodes.Stloc, locA[ins.A]);
                        break;
                    case VmOpcode.CastStrToClass:
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldloc, locS[ins.B]);
                        EmitRefConst(ins.C);
                        il.Emit(OpCodes.Call, MCastStrToClass);
                        il.Emit(OpCodes.Stloc, locA[ins.A]);
                        break;
                    case VmOpcode.IsType:
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldloc, locA[ins.B]);
                        EmitRefConst(ins.C);
                        il.Emit(OpCodes.Call, MIsType);
                        il.Emit(OpCodes.Stloc, locD[ins.A]);
                        break;
                    case VmOpcode.IsTypeDyn:
                        il.Emit(OpCodes.Ldarg_1);
                        il.Emit(OpCodes.Ldloc, locA[ins.B]);
                        il.Emit(OpCodes.Ldloc, locA[ins.C]);
                        il.Emit(OpCodes.Call, MIsType);
                        il.Emit(OpCodes.Stloc, locD[ins.A]);
                        break;

                    // Integer Math
                    case VmOpcode.AddI: il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.SubI: il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.MulI: il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.DivI:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Call, MDivI); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.DivU:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Call, MDivU); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.ModI:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Call, MModI); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.ModU:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Call, MModU); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.NegI: il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Neg); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.AbsI: il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Call, MAbsI); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.NotI: il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Not); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.AndI: il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.And); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.OrI: il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Or); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.XorI: il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Xor); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.ShlI:
                        il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Conv_I4);
                        il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Conv_I4); il.Emit(OpCodes.Ldc_I4_S, (sbyte)31); il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Shl); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.ShrI:
                        il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Conv_I4);
                        il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Conv_I4); il.Emit(OpCodes.Ldc_I4_S, (sbyte)31); il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Shr); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.UShrI:
                        il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Conv_U4);
                        il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Conv_I4); il.Emit(OpCodes.Ldc_I4_S, (sbyte)31); il.Emit(OpCodes.And);
                        il.Emit(OpCodes.Shr_Un); il.Emit(OpCodes.Conv_U8); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.MinI: il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Call, MMinI); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.MaxI: il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Call, MMaxI); il.Emit(OpCodes.Stloc, locD[ins.A]); break;

                    // Double Math
                    case VmOpcode.AddF: il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Add); il.Emit(OpCodes.Stloc, locF[ins.A]); break;
                    case VmOpcode.SubF: il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Sub); il.Emit(OpCodes.Stloc, locF[ins.A]); break;
                    case VmOpcode.MulF: il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Mul); il.Emit(OpCodes.Stloc, locF[ins.A]); break;
                    case VmOpcode.DivF: il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Div); il.Emit(OpCodes.Stloc, locF[ins.A]); break;
                    case VmOpcode.ModF: il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Rem); il.Emit(OpCodes.Stloc, locF[ins.A]); break;
                    case VmOpcode.PowF: il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Call, MPowF); il.Emit(OpCodes.Stloc, locF[ins.A]); break;
                    case VmOpcode.NegF: il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Neg); il.Emit(OpCodes.Stloc, locF[ins.A]); break;
                    case VmOpcode.AbsF: il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Call, MAbsF); il.Emit(OpCodes.Stloc, locF[ins.A]); break;
                    case VmOpcode.MinF: il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Call, MMinF); il.Emit(OpCodes.Stloc, locF[ins.A]); break;
                    case VmOpcode.MaxF: il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Call, MMaxF); il.Emit(OpCodes.Stloc, locF[ins.A]); break;
                    case VmOpcode.Atan2Deg: il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Call, MAtan2Deg); il.Emit(OpCodes.Stloc, locF[ins.A]); break;
                    case VmOpcode.Flop: il.Emit(OpCodes.Ldc_I4, (int)ins.C); il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Call, MFlop); il.Emit(OpCodes.Stloc, locF[ins.A]); break;

                    // Vector & Quat
                    case VmOpcode.MakeVec2:
                        if (pc + 1 < codeLen && !isBranchTarget[pc + 1] && ins.A >= fn.NumLocalA &&
                            code[pc + 1].Op == VmOpcode.SetFieldA && code[pc + 1].B == ins.A && code[pc + 1].A != ins.A &&
                            IsTempRegADeadAfter(fn, code, pc + 1, ins.A))
                        {
                            var next = code[pc + 1];
                            il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc + 1); il.Emit(OpCodes.Ldloc, locFrameIdx);
                            EmitSelf(); il.Emit(OpCodes.Ldloc, locA[next.A]); il.Emit(OpCodes.Ldc_I4, (int)next.C);
                            il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]);
                            il.Emit(OpCodes.Call, MSetFieldVec2);
                            pc++;
                            break;
                        }
                        il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Call, MMakeVec2); il.Emit(OpCodes.Stloc, locA[ins.A]); break;
                    case VmOpcode.MakeVec3:
                        if (pc + 1 < codeLen && !isBranchTarget[pc + 1] && ins.A >= fn.NumLocalA &&
                            code[pc + 1].Op == VmOpcode.SetFieldA && code[pc + 1].B == ins.A && code[pc + 1].A != ins.A &&
                            IsTempRegADeadAfter(fn, code, pc + 1, ins.A))
                        {
                            var next = code[pc + 1];
                            il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc + 1); il.Emit(OpCodes.Ldloc, locFrameIdx);
                            EmitSelf(); il.Emit(OpCodes.Ldloc, locA[next.A]); il.Emit(OpCodes.Ldc_I4, (int)next.C);
                            il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.B + 1]); il.Emit(OpCodes.Ldloc, locF[ins.C]);
                            il.Emit(OpCodes.Call, MSetFieldVec3);
                            pc++;
                            break;
                        }
                        il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.B + 1]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Call, MMakeVec3); il.Emit(OpCodes.Stloc, locA[ins.A]); break;
                    case VmOpcode.MakeVec4:
                        il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.B + 1]); il.Emit(OpCodes.Ldloc, locF[ins.B + 2]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Call, MMakeVec4); il.Emit(OpCodes.Stloc, locA[ins.A]); break;
                    case VmOpcode.VecGetComp:
                        il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldc_I4, (int)ins.C); il.Emit(OpCodes.Call, MVecGetComp); il.Emit(OpCodes.Stloc, locF[ins.A]); break;
                    case VmOpcode.VecSetComp:
                        il.Emit(OpCodes.Ldloc, locA[ins.A]); il.Emit(OpCodes.Ldc_I4, (int)ins.C); il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Call, MVecSetComp); il.Emit(OpCodes.Stloc, locA[ins.A]); break;
                    case VmOpcode.VecAdd: il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldloc, locA[ins.C]); il.Emit(OpCodes.Call, MVecAdd); il.Emit(OpCodes.Stloc, locA[ins.A]); break;
                    case VmOpcode.VecSub: il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldloc, locA[ins.C]); il.Emit(OpCodes.Call, MVecSub); il.Emit(OpCodes.Stloc, locA[ins.A]); break;
                    case VmOpcode.VecMulScalar:
                        if (pc + 1 < codeLen && !isBranchTarget[pc + 1] && ins.A >= fn.NumLocalA &&
                            IsTempRegADeadAfter(fn, code, pc + 1, ins.A))
                        {
                            var next = code[pc + 1];
                            if (next.Op == VmOpcode.SetFieldA && next.B == ins.A && next.A != ins.A)
                            {
                                il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc + 1); il.Emit(OpCodes.Ldloc, locFrameIdx);
                                EmitSelf(); il.Emit(OpCodes.Ldloc, locA[next.A]); il.Emit(OpCodes.Ldc_I4, (int)next.C);
                                il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]);
                                il.Emit(OpCodes.Call, MSetFieldVecMulScalar);
                                pc++;
                                break;
                            }
                            if (next.Op == VmOpcode.VecAdd && (next.B == ins.A ^ next.C == ins.A))
                            {
                                byte baseReg = next.B == ins.A ? next.C : next.B;
                                byte dstReg = next.A;
                                int advance = 1;
                                if (pc + 2 < codeLen && !isBranchTarget[pc + 2] &&
                                    code[pc + 2].Op == VmOpcode.MoveA && code[pc + 2].B == next.A &&
                                    next.A >= fn.NumLocalA && IsTempRegADeadAfter(fn, code, pc + 2, next.A))
                                {
                                    dstReg = code[pc + 2].A;
                                    advance = 2;
                                }
                                il.Emit(OpCodes.Ldloc, locA[baseReg]);
                                il.Emit(OpCodes.Ldloc, locA[ins.B]);
                                il.Emit(OpCodes.Ldloc, locF[ins.C]);
                                bool inPlace = dstReg == baseReg && baseReg != ins.B && IsOwnedLocalVectorReg(fn, baseReg);
                                il.Emit(OpCodes.Call, inPlace ? MVecAddScaledInPlace : MVecAddScaled);
                                il.Emit(OpCodes.Stloc, locA[dstReg]);
                                pc += advance;
                                break;
                            }
                        }
                        il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Call, MVecMulScalar); il.Emit(OpCodes.Stloc, locA[ins.A]); break;
                    case VmOpcode.VecDivScalar: il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Call, MVecDivScalar); il.Emit(OpCodes.Stloc, locA[ins.A]); break;
                    case VmOpcode.VecNeg: il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Call, MVecNeg); il.Emit(OpCodes.Stloc, locA[ins.A]); break;
                    case VmOpcode.VecDot: il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldloc, locA[ins.C]); il.Emit(OpCodes.Call, MVecDot); il.Emit(OpCodes.Stloc, locF[ins.A]); break;
                    case VmOpcode.VecCross: il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldloc, locA[ins.C]); il.Emit(OpCodes.Call, MVecCross); il.Emit(OpCodes.Stloc, locA[ins.A]); break;
                    case VmOpcode.VecLen: il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Call, MVecLen); il.Emit(OpCodes.Stloc, locF[ins.A]); break;
                    case VmOpcode.VecUnit: il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Call, MVecUnit); il.Emit(OpCodes.Stloc, locA[ins.A]); break;
                    case VmOpcode.VecEq: il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldloc, locA[ins.C]); il.Emit(OpCodes.Call, MVecEq); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.QuatMul: il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldloc, locA[ins.C]); il.Emit(OpCodes.Call, MQuatMul); il.Emit(OpCodes.Stloc, locA[ins.A]); break;
                    case VmOpcode.QuatMulVec3: il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldloc, locA[ins.C]); il.Emit(OpCodes.Call, MQuatMulVec3); il.Emit(OpCodes.Stloc, locA[ins.A]); break;
                    case VmOpcode.QuatConj: il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Call, MQuatConj); il.Emit(OpCodes.Stloc, locA[ins.A]); break;

                    // Strings
                    case VmOpcode.ConcatS: il.Emit(OpCodes.Ldloc, locS[ins.B]); il.Emit(OpCodes.Ldloc, locS[ins.C]); il.Emit(OpCodes.Call, MConcatS); il.Emit(OpCodes.Stloc, locS[ins.A]); break;
                    case VmOpcode.LenS: il.Emit(OpCodes.Ldloc, locS[ins.B]); il.Emit(OpCodes.Call, MLenS); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.EqS: il.Emit(OpCodes.Ldloc, locS[ins.B]); il.Emit(OpCodes.Ldloc, locS[ins.C]); il.Emit(OpCodes.Call, MEqS); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.EqSNoCase: il.Emit(OpCodes.Ldloc, locS[ins.B]); il.Emit(OpCodes.Ldloc, locS[ins.C]); il.Emit(OpCodes.Call, MEqSNoCase); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.LtS: il.Emit(OpCodes.Ldloc, locS[ins.B]); il.Emit(OpCodes.Ldloc, locS[ins.C]); il.Emit(OpCodes.Call, MLtS); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.LeS: il.Emit(OpCodes.Ldloc, locS[ins.B]); il.Emit(OpCodes.Ldloc, locS[ins.C]); il.Emit(OpCodes.Call, MLeS); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.Cmp3S: il.Emit(OpCodes.Ldloc, locS[ins.B]); il.Emit(OpCodes.Ldloc, locS[ins.C]); il.Emit(OpCodes.Call, MCmp3S); il.Emit(OpCodes.Stloc, locD[ins.A]); break;

                    // Comparisons
                    case VmOpcode.EqI:
                        il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Ceq); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.NeI:
                        il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Ceq); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.LtI:
                        il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Clt); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.LeI:
                        il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Cgt); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.LtU:
                        il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Conv_U4); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Conv_U4); il.Emit(OpCodes.Clt_Un); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.LeU:
                        il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Conv_U4); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Conv_U4); il.Emit(OpCodes.Cgt_Un); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.Cmp3I:
                        il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Call, MCmp3I); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.EqF:
                        il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Ceq); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.NeF:
                        il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Ceq); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.ApproxEqF:
                        il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Call, MApproxEqF); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.LtF:
                        il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Clt); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.LeF:
                        il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Cgt_Un); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Ceq); il.Emit(OpCodes.Conv_I8); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.Cmp3F:
                        il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Call, MCmp3F); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.OrderedF:
                        il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Call, MOrderedF); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.EqA:
                        il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldloc, locA[ins.C]); il.Emit(OpCodes.Call, MEqA); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.NeA:
                        il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldloc, locA[ins.C]); il.Emit(OpCodes.Call, MNeA); il.Emit(OpCodes.Stloc, locD[ins.A]); break;

                    // Control Flow
                    case VmOpcode.Jmp:
                    {
                        int target = pc + 1 + ins.S24;
                        if (ins.S24 <= 0)
                        {
                            il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, target); il.Emit(OpCodes.Ldloc, locFrameIdx);
                            il.Emit(OpCodes.Ldc_I4, Math.Max(1, pc + 1 - target));
                            il.Emit(OpCodes.Call, MCheckLoopLimit);
                        }
                        il.Emit(OpCodes.Br, labels[target]);
                        break;
                    }
                    case VmOpcode.JmpIfFalse:
                    {
                        int target = pc + 1 + ins.S16;
                        if (ins.S16 <= 0)
                        {
                            var skip = il.DefineLabel();
                            il.Emit(OpCodes.Ldloc, locD[ins.A]);
                            il.Emit(OpCodes.Brtrue, skip);
                            il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, target); il.Emit(OpCodes.Ldloc, locFrameIdx);
                            il.Emit(OpCodes.Ldc_I4, Math.Max(1, pc + 1 - target));
                            il.Emit(OpCodes.Call, MCheckLoopLimit);
                            il.Emit(OpCodes.Br, labels[target]);
                            il.MarkLabel(skip);
                        }
                        else
                        {
                            il.Emit(OpCodes.Ldloc, locD[ins.A]);
                            il.Emit(OpCodes.Brfalse, labels[target]);
                        }
                        break;
                    }
                    case VmOpcode.JmpIfTrue:
                    {
                        int target = pc + 1 + ins.S16;
                        if (ins.S16 <= 0)
                        {
                            var skip = il.DefineLabel();
                            il.Emit(OpCodes.Ldloc, locD[ins.A]);
                            il.Emit(OpCodes.Brfalse, skip);
                            il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, target); il.Emit(OpCodes.Ldloc, locFrameIdx);
                            il.Emit(OpCodes.Ldc_I4, Math.Max(1, pc + 1 - target));
                            il.Emit(OpCodes.Call, MCheckLoopLimit);
                            il.Emit(OpCodes.Br, labels[target]);
                            il.MarkLabel(skip);
                        }
                        else
                        {
                            il.Emit(OpCodes.Ldloc, locD[ins.A]);
                            il.Emit(OpCodes.Brtrue, labels[target]);
                        }
                        break;
                    }
                    case VmOpcode.NullCheck:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldloc, locA[ins.A]); il.Emit(OpCodes.Call, MNullCheck); break;
                    case VmOpcode.ThrowAbort:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldstr, fn.StringConsts[ins.U16] ?? string.Empty); il.Emit(OpCodes.Call, MThrowAbort); break;

                    // Objects & Script Fields
                    case VmOpcode.NewObj:
                        if (pooledSlotBase > 0 && ins.U16 < fn.RefConsts.Length && fn.RefConsts[ins.U16] is ZScriptPooledStructSpec)
                        {
                            il.Emit(OpCodes.Ldarg_1); EmitRefConst(ins.U16); il.Emit(OpCodes.Ldc_I4, pooledSlotBase);
                            il.Emit(OpCodes.Call, MNewObjOffset); il.Emit(OpCodes.Stloc, locA[ins.A]);
                        }
                        else
                        {
                            il.Emit(OpCodes.Ldarg_1); EmitRefConst(ins.U16); il.Emit(OpCodes.Call, MNewObj); il.Emit(OpCodes.Stloc, locA[ins.A]);
                        }
                        break;
                    case VmOpcode.NewObjDyn:
                        il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4, (int)ins.C);
                        if (ins.C == 1) { il.Emit(OpCodes.Ldnull); il.Emit(OpCodes.Ldloc, locS[ins.B]); }
                        else { il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldnull); }
                        il.Emit(OpCodes.Call, MNewObjDyn); il.Emit(OpCodes.Stloc, locA[ins.A]); break;
                    case VmOpcode.LoadDefaultObj:
                        il.Emit(OpCodes.Ldarg_1); EmitSelf(); EmitRefConst(ins.U16); il.Emit(OpCodes.Call, MLoadDefaultObj); il.Emit(OpCodes.Stloc, locA[ins.A]); break;

                    case VmOpcode.GetFieldI:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        EmitSelf(); il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldc_I4, (int)ins.C);
                        il.Emit(OpCodes.Call, MGetFieldI); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.GetFieldF:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        EmitSelf(); il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldc_I4, (int)ins.C);
                        il.Emit(OpCodes.Call, MGetFieldF); il.Emit(OpCodes.Stloc, locF[ins.A]); break;
                    case VmOpcode.GetFieldS:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        EmitSelf(); il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldc_I4, (int)ins.C);
                        il.Emit(OpCodes.Call, MGetFieldS); il.Emit(OpCodes.Stloc, locS[ins.A]); break;
                    case VmOpcode.GetFieldA:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        EmitSelf(); il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldc_I4, (int)ins.C);
                        il.Emit(OpCodes.Call, MGetFieldA); il.Emit(OpCodes.Stloc, locA[ins.A]); break;

                    case VmOpcode.SetFieldI:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        EmitSelf(); il.Emit(OpCodes.Ldloc, locA[ins.A]); il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldc_I4, (int)ins.C);
                        il.Emit(OpCodes.Call, MSetFieldI); break;
                    case VmOpcode.SetFieldF:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        EmitSelf(); il.Emit(OpCodes.Ldloc, locA[ins.A]); il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Ldc_I4, (int)ins.C);
                        il.Emit(OpCodes.Call, MSetFieldF); break;
                    case VmOpcode.SetFieldS:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        EmitSelf(); il.Emit(OpCodes.Ldloc, locA[ins.A]); il.Emit(OpCodes.Ldloc, locS[ins.B]); il.Emit(OpCodes.Ldc_I4, (int)ins.C);
                        il.Emit(OpCodes.Call, MSetFieldS); break;
                    case VmOpcode.SetFieldA:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        EmitSelf(); il.Emit(OpCodes.Ldloc, locA[ins.A]); il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldc_I4, (int)ins.C);
                        il.Emit(OpCodes.Call, MSetFieldA); break;

                    // Native Fields (compile-time specialized + zero-alloc Actor.pos/vel peephole)
                    case VmOpcode.GetNativeField:
                    {
                        var field = (ZScriptFieldInfo)fn.RefConsts[ins.C]!;
                        if ((field.FastKind == ZScriptNativeFieldFastKind.ActorPos || field.FastKind == ZScriptNativeFieldFastKind.ActorVel) &&
                            pc + 1 < codeLen && !isBranchTarget[pc + 1] && ins.A >= fn.NumLocalA)
                        {
                            var next = code[pc + 1];
                            int isVel = field.FastKind == ZScriptNativeFieldFastKind.ActorVel ? 1 : 0;
                            if (next.Op == VmOpcode.SetFieldA && next.B == ins.A && next.A != ins.A && IsTempRegADeadAfter(fn, code, pc + 1, ins.A))
                            {
                                il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc + 1); il.Emit(OpCodes.Ldloc, locFrameIdx);
                                EmitSelf(); il.Emit(OpCodes.Ldloc, locA[next.A]); il.Emit(OpCodes.Ldloc, locA[ins.B]);
                                il.Emit(OpCodes.Ldc_I4, (int)next.C); il.Emit(OpCodes.Ldc_I4, isVel);
                                il.Emit(OpCodes.Call, MCopyActorVec3ToField);
                                pc++;
                                break;
                            }
                            int arrStorePc = FindDeferredArrayVec3Store(fn, code, isBranchTarget, pc, ins.A, ins.B);
                            if (arrStorePc > pc)
                            {
                                for (int mid = pc + 1; mid < arrStorePc; mid++)
                                {
                                    var m = code[mid];
                                    switch (m.Op)
                                    {
                                        case VmOpcode.GetFieldA:
                                            il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, mid); il.Emit(OpCodes.Ldloc, locFrameIdx);
                                            EmitSelf(); il.Emit(OpCodes.Ldloc, locA[m.B]); il.Emit(OpCodes.Ldc_I4, (int)m.C);
                                            il.Emit(OpCodes.Call, MGetFieldA); il.Emit(OpCodes.Stloc, locA[m.A]); break;
                                        case VmOpcode.GetFieldI:
                                            il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, mid); il.Emit(OpCodes.Ldloc, locFrameIdx);
                                            EmitSelf(); il.Emit(OpCodes.Ldloc, locA[m.B]); il.Emit(OpCodes.Ldc_I4, (int)m.C);
                                            il.Emit(OpCodes.Call, MGetFieldI); il.Emit(OpCodes.Stloc, locD[m.A]); break;
                                        case VmOpcode.MoveD:
                                            il.Emit(OpCodes.Ldloc, locD[m.B]); il.Emit(OpCodes.Stloc, locD[m.A]); break;
                                        case VmOpcode.MoveA:
                                            il.Emit(OpCodes.Ldloc, locA[m.B]); il.Emit(OpCodes.Stloc, locA[m.A]); break;
                                        case VmOpcode.LoadIntImm:
                                            il.Emit(OpCodes.Ldc_I8, (long)m.S16); il.Emit(OpCodes.Stloc, locD[m.A]); break;
                                        case VmOpcode.LoadIntConst:
                                            il.Emit(OpCodes.Ldc_I8, fn.IntConsts[m.U16]); il.Emit(OpCodes.Stloc, locD[m.A]); break;
                                    }
                                }
                                var store = code[arrStorePc];
                                il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, arrStorePc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                                il.Emit(OpCodes.Ldloc, locA[store.A]); il.Emit(OpCodes.Ldloc, locD[store.B]); il.Emit(OpCodes.Ldloc, locA[ins.B]);
                                il.Emit(OpCodes.Ldc_I4, isVel);
                                il.Emit(OpCodes.Call, MCopyActorVec3ToArray);
                                pc = arrStorePc;
                                break;
                            }
                        }

                        switch (field.FastKind)
                        {
                            case ZScriptNativeFieldFastKind.ActorFlags1Bit:
                                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[ins.B]); EmitRefConst(ins.C); il.Emit(OpCodes.Ldc_I4, field.FastFlagMask);
                                il.Emit(OpCodes.Call, MGetActorFlag1); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                            case ZScriptNativeFieldFastKind.ActorFlags2Bit:
                                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[ins.B]); EmitRefConst(ins.C); il.Emit(OpCodes.Ldc_I4, field.FastFlagMask);
                                il.Emit(OpCodes.Call, MGetActorFlag2); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                            case ZScriptNativeFieldFastKind.ActorFlags3Bit:
                                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[ins.B]); EmitRefConst(ins.C); il.Emit(OpCodes.Ldc_I4, field.FastFlagMask);
                                il.Emit(OpCodes.Call, MGetActorFlag3); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                            case ZScriptNativeFieldFastKind.ActorZDoomFlagBit:
                                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[ins.B]); EmitRefConst(ins.C); il.Emit(OpCodes.Ldc_I4, field.FastFlagMask);
                                il.Emit(OpCodes.Call, MGetActorZDoomFlag); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                            case ZScriptNativeFieldFastKind.ActorRenderFlagBit:
                                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[ins.B]); EmitRefConst(ins.C); il.Emit(OpCodes.Ldc_I4, field.FastFlagMask);
                                il.Emit(OpCodes.Call, MGetActorRenderFlag); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                            case ZScriptNativeFieldFastKind.ActorTarget:
                                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[ins.B]);
                                il.Emit(OpCodes.Call, MGetActorTargetDirect); il.Emit(OpCodes.Stloc, locA[ins.A]); break;
                            case ZScriptNativeFieldFastKind.ActorCurState:
                                il.Emit(OpCodes.Ldloc, locA[ins.B]);
                                il.Emit(OpCodes.Call, MGetActorCurStateDirect); il.Emit(OpCodes.Stloc, locA[ins.A]); break;
                            case ZScriptNativeFieldFastKind.StateNextState:
                                il.Emit(OpCodes.Ldloc, locA[ins.B]);
                                il.Emit(OpCodes.Call, MGetStateNextStateDirect); il.Emit(OpCodes.Stloc, locA[ins.A]); break;
                            case ZScriptNativeFieldFastKind.ActorTics:
                                il.Emit(OpCodes.Ldloc, locA[ins.B]);
                                il.Emit(OpCodes.Call, MGetActorTicsDirect); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                            case ZScriptNativeFieldFastKind.LevelMapTime:
                                il.Emit(OpCodes.Ldarg_1);
                                il.Emit(OpCodes.Call, MGetLevelMapTimeDirect); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                            default:
                                switch (field.Type.RegKind)
                                {
                                    case ZScriptRegKind.Int:
                                        il.Emit(OpCodes.Ldarg_1); EmitLocAOrNull(ins.B); EmitRefConst(ins.C); il.Emit(OpCodes.Ldc_I4, (int)field.FastKind);
                                        il.Emit(OpCodes.Call, MGetNativeFastD); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                                    case ZScriptRegKind.Float:
                                        il.Emit(OpCodes.Ldarg_1); EmitLocAOrNull(ins.B); EmitRefConst(ins.C); il.Emit(OpCodes.Ldc_I4, (int)field.FastKind);
                                        il.Emit(OpCodes.Call, MGetNativeFastF); il.Emit(OpCodes.Stloc, locF[ins.A]); break;
                                    case ZScriptRegKind.String:
                                        il.Emit(OpCodes.Ldarg_1); EmitLocAOrNull(ins.B); EmitRefConst(ins.C);
                                        il.Emit(OpCodes.Call, MGetNativeSlowS); il.Emit(OpCodes.Stloc, locS[ins.A]); break;
                                    default:
                                        il.Emit(OpCodes.Ldarg_1); EmitLocAOrNull(ins.B); EmitRefConst(ins.C); il.Emit(OpCodes.Ldc_I4, (int)field.FastKind);
                                        il.Emit(OpCodes.Call, MGetNativeFastA); il.Emit(OpCodes.Stloc, locA[ins.A]); break;
                                }
                                break;
                        }
                        break;
                    }
                    case VmOpcode.SetNativeField:
                    {
                        var field = (ZScriptFieldInfo)fn.RefConsts[ins.C]!;
                        if (field.FastKind == ZScriptNativeFieldFastKind.ActorHeight)
                        {
                            il.Emit(OpCodes.Ldloc, locA[ins.A]); il.Emit(OpCodes.Ldloc, locF[ins.B]);
                            il.Emit(OpCodes.Call, MSetActorHeightDirect);
                            break;
                        }
                        if (field.FastKind == ZScriptNativeFieldFastKind.ActorTics)
                        {
                            il.Emit(OpCodes.Ldloc, locA[ins.A]); il.Emit(OpCodes.Ldloc, locD[ins.B]);
                            il.Emit(OpCodes.Call, MSetActorTicsDirect);
                            break;
                        }
                        switch (field.Type.RegKind)
                        {
                            case ZScriptRegKind.Int:
                                il.Emit(OpCodes.Ldarg_1); EmitLocAOrNull(ins.A); EmitRefConst(ins.C);
                                il.Emit(OpCodes.Ldc_I4, (int)field.FastKind); il.Emit(OpCodes.Ldc_I4, field.FastFlagMask); il.Emit(OpCodes.Ldloc, locD[ins.B]);
                                il.Emit(OpCodes.Call, MSetNativeFastD); break;
                            case ZScriptRegKind.Float:
                                il.Emit(OpCodes.Ldarg_1); EmitLocAOrNull(ins.A); EmitRefConst(ins.C);
                                il.Emit(OpCodes.Ldc_I4, (int)field.FastKind); il.Emit(OpCodes.Ldloc, locF[ins.B]);
                                il.Emit(OpCodes.Call, MSetNativeFastF); break;
                            case ZScriptRegKind.String:
                                il.Emit(OpCodes.Ldarg_1); EmitLocAOrNull(ins.A); EmitRefConst(ins.C); il.Emit(OpCodes.Ldloc, locS[ins.B]);
                                il.Emit(OpCodes.Call, MSetNativeSlowS); break;
                            default:
                                il.Emit(OpCodes.Ldarg_1); EmitLocAOrNull(ins.A); EmitRefConst(ins.C); il.Emit(OpCodes.Ldloc, locA[ins.B]);
                                il.Emit(OpCodes.Call, MSetNativeSlowA); break;
                        }
                        break;
                    }

                    // Arrays
                    case VmOpcode.ArrayGetD:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Call, MArrayGetD); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.ArrayGetF:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Call, MArrayGetF); il.Emit(OpCodes.Stloc, locF[ins.A]); break;
                    case VmOpcode.ArrayGetS:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Call, MArrayGetS); il.Emit(OpCodes.Stloc, locS[ins.A]); break;
                    case VmOpcode.ArrayGetA:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Call, MArrayGetA); il.Emit(OpCodes.Stloc, locA[ins.A]); break;
                    case VmOpcode.ArraySetD:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldloc, locA[ins.A]); il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locD[ins.C]); il.Emit(OpCodes.Call, MArraySetD); break;
                    case VmOpcode.ArraySetF:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldloc, locA[ins.A]); il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locF[ins.C]); il.Emit(OpCodes.Call, MArraySetF); break;
                    case VmOpcode.ArraySetS:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldloc, locA[ins.A]); il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locS[ins.C]); il.Emit(OpCodes.Call, MArraySetS); break;
                    case VmOpcode.ArraySetA:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldloc, locA[ins.A]); il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Ldloc, locA[ins.C]); il.Emit(OpCodes.Call, MArraySetA); break;

                    // Params & Calls (with direct CLR-stack peepholes bypassing vm.m_paramStack)
                    case VmOpcode.PushParamD:
                    {
                        if (pc + 2 < codeLen && !isBranchTarget[pc + 1] && !isBranchTarget[pc + 2])
                        {
                            if (code[pc + 1].Op == VmOpcode.CallStatic && code[pc + 1].B == 1 &&
                                fn.RefConsts[code[pc + 1].A] is ZScriptMethodInfo ma1Void &&
                                ma1Void.FastKind == ZScriptNativeMethodFastKind.LevelSpawnParticle)
                            {
                                il.Emit(OpCodes.Ldarg_1);
                                il.Emit(OpCodes.Ldloc, locA[ins.A]);
                                il.Emit(OpCodes.Call, MDirectLevelSpawnParticle);
                                pc++;
                                break;
                            }
                            if (code[pc + 1].Op == VmOpcode.CallStatic && code[pc + 1].B == 1 &&
                                code[pc + 2].B == 0 &&
                                fn.RefConsts[code[pc + 1].A] is ZScriptMethodInfo m1 && m1.NativeImpl != null)
                            {
                                if (code[pc + 2].Op == VmOpcode.GetRetD && m1.FastKind == ZScriptNativeMethodFastKind.ActorCheckInventory)
                                {
                                    il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[code[pc + 1].C]);
                                    il.Emit(OpCodes.Ldloc, locD[ins.A]); il.Emit(OpCodes.Ldc_I8, 1L); il.Emit(OpCodes.Ldc_I8, 0L);
                                    EmitRefConst(code[pc + 1].A); il.Emit(OpCodes.Ldloc, locActiveInvoker);
                                    il.Emit(OpCodes.Call, MDirectCheckInvDirect); il.Emit(OpCodes.Stloc, locD[code[pc + 2].A]);
                                    pc += 2;
                                    break;
                                }
                                if (code[pc + 2].Op == VmOpcode.GetRetA &&
                                    (m1.FastKind == ZScriptNativeMethodFastKind.ActorResolveState || m1.FastKind == ZScriptNativeMethodFastKind.ActorFindState))
                                {
                                    il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[code[pc + 1].C]);
                                    il.Emit(OpCodes.Ldloc, locD[ins.A]); il.Emit(OpCodes.Ldc_I8, 0L);
                                    il.Emit(OpCodes.Ldc_I4, m1.FastKind == ZScriptNativeMethodFastKind.ActorResolveState ? 1 : 0);
                                    EmitRefConst(code[pc + 1].A); il.Emit(OpCodes.Ldloc, locActiveInvoker);
                                    il.Emit(OpCodes.Call, MDirectResolveStateDirect); il.Emit(OpCodes.Stloc, locA[code[pc + 2].A]);
                                    pc += 2;
                                    break;
                                }
                            }
                            if (pc + 3 < codeLen && !isBranchTarget[pc + 3] &&
                                code[pc + 1].Op == VmOpcode.PushParamD &&
                                code[pc + 2].Op == VmOpcode.CallStatic && code[pc + 2].B == 2 &&
                                code[pc + 3].B == 0 &&
                                fn.RefConsts[code[pc + 2].A] is ZScriptMethodInfo m2 && m2.NativeImpl != null)
                            {
                                if (code[pc + 3].Op == VmOpcode.GetRetD && m2.FastKind == ZScriptNativeMethodFastKind.ObjectRandomPick)
                                {
                                    il.Emit(OpCodes.Ldloc, locD[ins.A]); il.Emit(OpCodes.Ldloc, locD[code[pc + 1].A]);
                                    il.Emit(OpCodes.Call, MDirectRandomPick2D); il.Emit(OpCodes.Stloc, locD[code[pc + 3].A]);
                                    pc += 3;
                                    break;
                                }
                                if (code[pc + 3].Op == VmOpcode.GetRetD && m2.FastKind == ZScriptNativeMethodFastKind.ActorCheckInventory)
                                {
                                    il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[code[pc + 2].C]);
                                    il.Emit(OpCodes.Ldloc, locD[ins.A]); il.Emit(OpCodes.Ldloc, locD[code[pc + 1].A]); il.Emit(OpCodes.Ldc_I8, 0L);
                                    EmitRefConst(code[pc + 2].A); il.Emit(OpCodes.Ldloc, locActiveInvoker);
                                    il.Emit(OpCodes.Call, MDirectCheckInvDirect); il.Emit(OpCodes.Stloc, locD[code[pc + 3].A]);
                                    pc += 3;
                                    break;
                                }
                                if (code[pc + 3].Op == VmOpcode.GetRetA &&
                                    (m2.FastKind == ZScriptNativeMethodFastKind.ActorResolveState || m2.FastKind == ZScriptNativeMethodFastKind.ActorFindState))
                                {
                                    il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[code[pc + 2].C]);
                                    il.Emit(OpCodes.Ldloc, locD[ins.A]); il.Emit(OpCodes.Ldloc, locD[code[pc + 1].A]);
                                    il.Emit(OpCodes.Ldc_I4, m2.FastKind == ZScriptNativeMethodFastKind.ActorResolveState ? 1 : 0);
                                    EmitRefConst(code[pc + 2].A); il.Emit(OpCodes.Ldloc, locActiveInvoker);
                                    il.Emit(OpCodes.Call, MDirectResolveStateDirect); il.Emit(OpCodes.Stloc, locA[code[pc + 3].A]);
                                    pc += 3;
                                    break;
                                }
                            }
                            if (pc + 4 < codeLen && !isBranchTarget[pc + 3] && !isBranchTarget[pc + 4] &&
                                code[pc + 1].Op == VmOpcode.PushParamD &&
                                code[pc + 2].Op == VmOpcode.PushParamD &&
                                code[pc + 3].Op == VmOpcode.CallStatic && code[pc + 3].B == 3 &&
                                code[pc + 4].Op == VmOpcode.GetRetD && code[pc + 4].B == 0 &&
                                fn.RefConsts[code[pc + 3].A] is ZScriptMethodInfo m3 &&
                                m3.NativeImpl != null && m3.FastKind == ZScriptNativeMethodFastKind.ActorCheckInventory)
                            {
                                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[code[pc + 3].C]);
                                il.Emit(OpCodes.Ldloc, locD[ins.A]); il.Emit(OpCodes.Ldloc, locD[code[pc + 1].A]); il.Emit(OpCodes.Ldloc, locD[code[pc + 2].A]);
                                EmitRefConst(code[pc + 3].A); il.Emit(OpCodes.Ldloc, locActiveInvoker);
                                il.Emit(OpCodes.Call, MDirectCheckInvDirect); il.Emit(OpCodes.Stloc, locD[code[pc + 4].A]);
                                pc += 4;
                                break;
                            }
                        }
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldloc, locD[ins.A]); il.Emit(OpCodes.Call, MPushParamD); break;
                    }
                    case VmOpcode.PushParamF:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldloc, locF[ins.A]); il.Emit(OpCodes.Call, MPushParamF); break;
                    case VmOpcode.PushParamS:
                        if (pc + 2 < codeLen && !isBranchTarget[pc + 1] && !isBranchTarget[pc + 2] &&
                            code[pc + 1].Op == VmOpcode.CallStringMethod && code[pc + 1].C == StrIndexOf && code[pc + 1].A == 1 &&
                            code[pc + 2].Op == VmOpcode.GetRetD && code[pc + 2].B == 0)
                        {
                            il.Emit(OpCodes.Ldloc, locS[code[pc + 1].B]);
                            il.Emit(OpCodes.Ldloc, locS[ins.A]);
                            il.Emit(OpCodes.Call, MDirectStrIndexOf1);
                            il.Emit(OpCodes.Stloc, locD[code[pc + 2].A]);
                            pc += 2;
                            break;
                        }
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldloc, locS[ins.A]); il.Emit(OpCodes.Call, MPushParamS); break;
                    case VmOpcode.PushParamA:
                        if (pc + 2 < codeLen && !isBranchTarget[pc + 1] && !isBranchTarget[pc + 2])
                        {
                            if (code[pc + 1].Op == VmOpcode.CallStatic && code[pc + 1].B == 1 &&
                                fn.RefConsts[code[pc + 1].A] is ZScriptMethodInfo ma1Void &&
                                ma1Void.FastKind == ZScriptNativeMethodFastKind.LevelSpawnParticle)
                            {
                                il.Emit(OpCodes.Ldarg_1);
                                il.Emit(OpCodes.Ldloc, locA[ins.A]);
                                il.Emit(OpCodes.Call, MDirectLevelSpawnParticle);
                                pc++;
                                break;
                            }
                            if (code[pc + 1].Op == VmOpcode.CallStatic && code[pc + 1].B == 1 &&
                                code[pc + 2].B == 0 &&
                                fn.RefConsts[code[pc + 1].A] is ZScriptMethodInfo ma1 && ma1.NativeImpl != null)
                            {
                                if (code[pc + 2].Op == VmOpcode.GetRetD && ma1.FastKind == ZScriptNativeMethodFastKind.ActorCheckSight)
                                {
                                    il.Emit(OpCodes.Ldloc, locA[code[pc + 1].C]);
                                    il.Emit(OpCodes.Ldloc, locA[ins.A]);
                                    il.Emit(OpCodes.Call, MDirectCheckSight1);
                                    il.Emit(OpCodes.Stloc, locD[code[pc + 2].A]);
                                    pc += 2;
                                    break;
                                }
                                if (code[pc + 2].Op == VmOpcode.GetRetD && ma1.FastKind == ZScriptNativeMethodFastKind.ActorIsFriend)
                                {
                                    il.Emit(OpCodes.Ldloc, locA[code[pc + 1].C]);
                                    il.Emit(OpCodes.Ldloc, locA[ins.A]);
                                    il.Emit(OpCodes.Call, MDirectIsFriend1);
                                    il.Emit(OpCodes.Stloc, locD[code[pc + 2].A]);
                                    pc += 2;
                                    break;
                                }
                                if (code[pc + 2].Op == VmOpcode.GetRetF && ma1.FastKind == ZScriptNativeMethodFastKind.ActorDistance3DSquared)
                                {
                                    il.Emit(OpCodes.Ldloc, locA[code[pc + 1].C]);
                                    il.Emit(OpCodes.Ldloc, locA[ins.A]);
                                    il.Emit(OpCodes.Call, MDirectDistance3DSq1);
                                    il.Emit(OpCodes.Stloc, locF[code[pc + 2].A]);
                                    pc += 2;
                                    break;
                                }
                                if (code[pc + 2].Op == VmOpcode.GetRetF && ma1.FastKind == ZScriptNativeMethodFastKind.ActorDistance3D)
                                {
                                    il.Emit(OpCodes.Ldloc, locA[code[pc + 1].C]);
                                    il.Emit(OpCodes.Ldloc, locA[ins.A]);
                                    il.Emit(OpCodes.Call, MDirectDistance3D1);
                                    il.Emit(OpCodes.Stloc, locF[code[pc + 2].A]);
                                    pc += 2;
                                    break;
                                }
                                if (code[pc + 2].Op == VmOpcode.GetRetF && ma1.FastKind == ZScriptNativeMethodFastKind.ActorDistance2D)
                                {
                                    il.Emit(OpCodes.Ldloc, locA[code[pc + 1].C]);
                                    il.Emit(OpCodes.Ldloc, locA[ins.A]);
                                    il.Emit(OpCodes.Call, MDirectDistance2D1);
                                    il.Emit(OpCodes.Stloc, locF[code[pc + 2].A]);
                                    pc += 2;
                                    break;
                                }
                            }
                            if (pc + 3 < codeLen && !isBranchTarget[pc + 3] &&
                                code[pc + 1].Op == VmOpcode.PushParamA &&
                                code[pc + 2].Op == VmOpcode.CallStatic && code[pc + 2].B == 2 &&
                                code[pc + 3].Op == VmOpcode.GetRetD && code[pc + 3].B == 0 &&
                                fn.RefConsts[code[pc + 2].A] is ZScriptMethodInfo ma2 &&
                                ma2.NativeImpl != null && ma2.FastKind == ZScriptNativeMethodFastKind.InStateSequence)
                            {
                                il.Emit(OpCodes.Ldloc, locA[ins.A]);
                                il.Emit(OpCodes.Ldloc, locA[code[pc + 1].A]);
                                il.Emit(OpCodes.Call, MDirectInStateSeq2);
                                il.Emit(OpCodes.Stloc, locD[code[pc + 3].A]);
                                pc += 3;
                                break;
                            }
                        }
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldloc, locA[ins.A]); il.Emit(OpCodes.Call, MPushParamA); break;

                    case VmOpcode.CallStatic:
                    {
                        var method = (ZScriptMethodInfo)fn.RefConsts[ins.A]!;
                        if (method.IsNoOp)
                        {
                            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4, (int)ins.B); il.Emit(OpCodes.Call, MPopParamsNoOp);
                            break;
                        }
                        if (method.NativeImpl != null)
                        {
                            // Direct register-return specialization for hottest fast native calls
                            if (method.FastKind == ZScriptNativeMethodFastKind.ActorSetOriginOffset)
                            {
                                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[ins.C]); il.Emit(OpCodes.Ldc_I4, (int)ins.B);
                                il.Emit(OpCodes.Call, MDirectSetOriginOffset);
                                break;
                            }
                            if (method.FastKind == ZScriptNativeMethodFastKind.ActorFadeOut)
                            {
                                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[ins.C]); il.Emit(OpCodes.Ldc_I4, (int)ins.B);
                                il.Emit(OpCodes.Call, MDirectFadeOut);
                                break;
                            }
                            if (method.FastKind == ZScriptNativeMethodFastKind.ActorChase)
                            {
                                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[ins.C]); il.Emit(OpCodes.Ldc_I4, (int)ins.B);
                                il.Emit(OpCodes.Call, MDirectActorChase);
                                break;
                            }
                            bool hasDirectGetRet = pc + 1 < codeLen && !isBranchTarget[pc + 1] && code[pc + 1].B == 0;
                            if (hasDirectGetRet)
                            {
                                var nextRet = code[pc + 1];
                                if (nextRet.Op == VmOpcode.GetRetD)
                                {
                                    if (method.FastKind == ZScriptNativeMethodFastKind.ActorCheckInventory && ins.B <= 3)
                                    {
                                        il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[ins.C]); il.Emit(OpCodes.Ldc_I4, (int)ins.B);
                                        EmitRefConst(ins.A); il.Emit(OpCodes.Ldloc, locActiveInvoker);
                                        il.Emit(OpCodes.Call, MDirectCheckInventory); il.Emit(OpCodes.Stloc, locD[nextRet.A]);
                                        pc++;
                                        break;
                                    }
                                    if (method.FastKind == ZScriptNativeMethodFastKind.ActorCountInv && ins.B <= 2)
                                    {
                                        il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[ins.C]); il.Emit(OpCodes.Ldc_I4, (int)ins.B);
                                        EmitRefConst(ins.A); il.Emit(OpCodes.Ldloc, locActiveInvoker);
                                        il.Emit(OpCodes.Call, MDirectCountInv); il.Emit(OpCodes.Stloc, locD[nextRet.A]);
                                        pc++;
                                        break;
                                    }
                                    if (method.FastKind == ZScriptNativeMethodFastKind.ActorCheckSight)
                                    {
                                        il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[ins.C]); il.Emit(OpCodes.Ldc_I4, (int)ins.B);
                                        il.Emit(OpCodes.Call, MDirectCheckSight); il.Emit(OpCodes.Stloc, locD[nextRet.A]);
                                        pc++;
                                        break;
                                    }
                                    if (method.FastKind == ZScriptNativeMethodFastKind.InStateSequence)
                                    {
                                        il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4, (int)ins.B);
                                        il.Emit(OpCodes.Call, MDirectInStateSequence); il.Emit(OpCodes.Stloc, locD[nextRet.A]);
                                        pc++;
                                        break;
                                    }
                                    if (method.FastKind == ZScriptNativeMethodFastKind.ActorIsFrozen && ins.B == 0)
                                    {
                                        il.Emit(OpCodes.Ldloc, locA[ins.C]);
                                        il.Emit(OpCodes.Call, MDirectActorIsFrozen); il.Emit(OpCodes.Stloc, locD[nextRet.A]);
                                        pc++;
                                        break;
                                    }
                                    if (method.FastKind == ZScriptNativeMethodFastKind.LevelIsFrozen && ins.B == 0)
                                    {
                                        il.Emit(OpCodes.Ldarg_1);
                                        il.Emit(OpCodes.Call, MDirectLevelIsFrozen); il.Emit(OpCodes.Stloc, locD[nextRet.A]);
                                        pc++;
                                        break;
                                    }
                                    if (method.FastKind == ZScriptNativeMethodFastKind.ActorCheckNoDelay && ins.B == 0)
                                    {
                                        il.Emit(OpCodes.Ldc_I8, 1L); il.Emit(OpCodes.Stloc, locD[nextRet.A]);
                                        pc++;
                                        break;
                                    }
                                    if (method.FastKind == ZScriptNativeMethodFastKind.ActorGetAge && ins.B == 0)
                                    {
                                        il.Emit(OpCodes.Ldloc, locA[ins.C]);
                                        il.Emit(OpCodes.Call, MDirectActorGetAge); il.Emit(OpCodes.Stloc, locD[nextRet.A]);
                                        pc++;
                                        break;
                                    }
                                    if (method.FastKind == ZScriptNativeMethodFastKind.ActorSetState)
                                    {
                                        il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[ins.C]); il.Emit(OpCodes.Ldc_I4, (int)ins.B);
                                        il.Emit(OpCodes.Call, MDirectSetState); il.Emit(OpCodes.Stloc, locD[nextRet.A]);
                                        pc++;
                                        break;
                                    }
                                }
                                else if (nextRet.Op == VmOpcode.GetRetA &&
                                         method.FastKind == ZScriptNativeMethodFastKind.TexManCheckForTexture)
                                {
                                    il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4, (int)ins.B);
                                    il.Emit(OpCodes.Call, MDirectTexManCheckForTexturePop); il.Emit(OpCodes.Stloc, locA[nextRet.A]);
                                    pc++;
                                    break;
                                }
                                else if (nextRet.Op == VmOpcode.GetRetA &&
                                         (method.FastKind == ZScriptNativeMethodFastKind.ActorResolveState ||
                                          method.FastKind == ZScriptNativeMethodFastKind.ActorFindState))
                                {
                                    il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[ins.C]); il.Emit(OpCodes.Ldc_I4, (int)ins.B);
                                    il.Emit(OpCodes.Ldc_I4, method.FastKind == ZScriptNativeMethodFastKind.ActorResolveState ? 1 : 0);
                                    EmitRefConst(ins.A); il.Emit(OpCodes.Ldloc, locActiveInvoker);
                                    il.Emit(OpCodes.Call, MDirectResolveState); il.Emit(OpCodes.Stloc, locA[nextRet.A]);
                                    pc++;
                                    break;
                                }
                                else if (nextRet.Op == VmOpcode.GetRetF &&
                                         method.FastKind == ZScriptNativeMethodFastKind.ActorDistance3DSquared)
                                {
                                    il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locA[ins.C]); il.Emit(OpCodes.Ldc_I4, (int)ins.B);
                                    il.Emit(OpCodes.Call, MDirectDistance3DSquared); il.Emit(OpCodes.Stloc, locF[nextRet.A]);
                                    pc++;
                                    break;
                                }
                            }

                            il.Emit(OpCodes.Ldarg_1);
                            EmitRefConst(ins.A);
                            if (method.IsStatic) il.Emit(OpCodes.Ldnull); else il.Emit(OpCodes.Ldloc, locA[ins.C]);
                            il.Emit(OpCodes.Ldc_I4, (int)ins.B);
                            il.Emit(OpCodes.Ldloc, locActiveInvoker);
                            il.Emit(OpCodes.Call, method.FastKind != ZScriptNativeMethodFastKind.None ? MCallFastNative : MCallSlowNative);
                        }
                        else if (method.Bytecode is { } staticCallee &&
                                 TryEmitInlineCall(method, staticCallee, ins.A, isSuper: false, recvReg: ins.C, argCount: ins.B, callPc: pc, ref pc, ref inlineBudget))
                        {
                            break;
                        }
                        else
                        {
                            il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                            EmitSelf(); EmitRefConst(ins.A);
                            if (method.IsStatic) il.Emit(OpCodes.Ldnull); else il.Emit(OpCodes.Ldloc, locA[ins.C]);
                            il.Emit(OpCodes.Ldc_I4, (int)ins.B); il.Emit(OpCodes.Ldloc, locActiveInvoker);
                            il.Emit(OpCodes.Call, MCallStaticScript);
                        }
                        break;
                    }
                    case VmOpcode.CallSuper:
                    {
                        var method = (ZScriptMethodInfo)fn.RefConsts[ins.A]!;
                        if (method.IsNoOp)
                        {
                            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4, (int)ins.C); il.Emit(OpCodes.Call, MPopParamsNoOp);
                            break;
                        }
                        if (method.FastKind == ZScriptNativeMethodFastKind.ActorTick && ins.C == 0)
                        {
                            il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                            EmitSelf(); il.Emit(OpCodes.Ldloc, locA[ins.B]);
                            il.Emit(OpCodes.Call, MFastActorTick);
                            break;
                        }
                        if (method.Bytecode is { } superCallee &&
                            TryEmitInlineCall(method, superCallee, ins.A, isSuper: true, recvReg: ins.B, argCount: ins.C, callPc: pc, ref pc, ref inlineBudget))
                        {
                            break;
                        }
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        EmitSelf(); EmitRefConst(ins.A); il.Emit(OpCodes.Ldloc, locA[ins.B]);
                        il.Emit(OpCodes.Ldc_I4, (int)ins.C); il.Emit(OpCodes.Ldloc, locActiveInvoker);
                        il.Emit(OpCodes.Call, MCallSuper);
                        break;
                    }
                    case VmOpcode.CallVirtual:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        EmitSelf(); il.Emit(OpCodes.Ldc_I4, (int)ins.A); il.Emit(OpCodes.Ldloc, locA[ins.B]);
                        il.Emit(OpCodes.Ldc_I4, (int)ins.C); il.Emit(OpCodes.Ldloc, locActiveInvoker);
                        il.Emit(OpCodes.Call, MCallVirtual);
                        break;
                    case VmOpcode.CallArrayMethod:
                        if (ins.C == ArrSize && ins.A == 0 &&
                            pc + 1 < codeLen && !isBranchTarget[pc + 1] &&
                            code[pc + 1].Op == VmOpcode.GetRetD && code[pc + 1].B == 0)
                        {
                            il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                            il.Emit(OpCodes.Ldloc, locA[ins.B]);
                            il.Emit(OpCodes.Call, MDirectArrSize);
                            il.Emit(OpCodes.Stloc, locD[code[pc + 1].A]);
                            pc++;
                            break;
                        }
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldc_I4, (int)ins.C); il.Emit(OpCodes.Ldc_I4, (int)ins.A);
                        il.Emit(OpCodes.Call, MCallArrayMethod); break;
                    case VmOpcode.CallMapMethod:
                        il.Emit(OpCodes.Ldarg_1); EmitFn(); il.Emit(OpCodes.Ldc_I4, pc); il.Emit(OpCodes.Ldloc, locFrameIdx);
                        il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Ldc_I4, (int)ins.C); il.Emit(OpCodes.Ldc_I4, (int)ins.A);
                        il.Emit(OpCodes.Call, MCallMapMethod); break;
                    case VmOpcode.CallStringMethod:
                        if (pc + 1 < codeLen && !isBranchTarget[pc + 1] &&
                            code[pc + 1].Op == VmOpcode.GetRetD && code[pc + 1].B == 0)
                        {
                            if (ins.C == StrLength && ins.A == 0)
                            {
                                il.Emit(OpCodes.Ldloc, locS[ins.B]);
                                il.Emit(OpCodes.Call, MDirectStrLength);
                                il.Emit(OpCodes.Stloc, locD[code[pc + 1].A]);
                                pc++;
                                break;
                            }
                            if (ins.C == StrIndexOf && ins.A <= 2)
                            {
                                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locS[ins.B]); il.Emit(OpCodes.Ldc_I4, (int)ins.A);
                                il.Emit(OpCodes.Call, MDirectStrIndexOf);
                                il.Emit(OpCodes.Stloc, locD[code[pc + 1].A]);
                                pc++;
                                break;
                            }
                        }
                        il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locS[ins.B]); il.Emit(OpCodes.Ldc_I4, (int)ins.C); il.Emit(OpCodes.Ldc_I4, (int)ins.A);
                        il.Emit(OpCodes.Call, MCallStringMethod); break;

                    // Returns
                    case VmOpcode.SetRetD:
                        if (!isInline) { il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldc_I4, (int)ins.A); il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Call, MSetRetD); }
                        else if (inlineDirectRetLoc != null && inlineDirectRetOp == VmOpcode.SetRetD && ins.A == 0) { il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Stloc, inlineDirectRetLoc); }
                        else { il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4, (int)ins.A); il.Emit(OpCodes.Ldloc, locD[ins.B]); il.Emit(OpCodes.Call, MSetVmRetD); }
                        break;
                    case VmOpcode.SetRetF:
                        if (!isInline) { il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldc_I4, (int)ins.A); il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Call, MSetRetF); }
                        else if (inlineDirectRetLoc != null && inlineDirectRetOp == VmOpcode.SetRetF && ins.A == 0) { il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Stloc, inlineDirectRetLoc); }
                        else { il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4, (int)ins.A); il.Emit(OpCodes.Ldloc, locF[ins.B]); il.Emit(OpCodes.Call, MSetVmRetF); }
                        break;
                    case VmOpcode.SetRetS:
                        if (!isInline) { il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldc_I4, (int)ins.A); il.Emit(OpCodes.Ldloc, locS[ins.B]); il.Emit(OpCodes.Call, MSetRetS); }
                        else if (inlineDirectRetLoc != null && inlineDirectRetOp == VmOpcode.SetRetS && ins.A == 0) { il.Emit(OpCodes.Ldloc, locS[ins.B]); il.Emit(OpCodes.Stloc, inlineDirectRetLoc); }
                        else { il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4, (int)ins.A); il.Emit(OpCodes.Ldloc, locS[ins.B]); il.Emit(OpCodes.Call, MSetVmRetS); }
                        break;
                    case VmOpcode.SetRetA:
                        if (!isInline) { il.Emit(OpCodes.Ldarg_S, (byte)4); il.Emit(OpCodes.Ldc_I4, (int)ins.A); il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Call, MSetRetA); }
                        else if (inlineDirectRetLoc != null && inlineDirectRetOp == VmOpcode.SetRetA && ins.A == 0) { il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Stloc, inlineDirectRetLoc); }
                        else { il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4, (int)ins.A); il.Emit(OpCodes.Ldloc, locA[ins.B]); il.Emit(OpCodes.Call, MSetVmRetA); }
                        break;

                    case VmOpcode.GetRetD:
                        il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4, (int)ins.B); il.Emit(OpCodes.Ldc_I4, (int)ins.C); il.Emit(OpCodes.Ldloc, locD[ins.A]);
                        il.Emit(OpCodes.Call, MGetRetD); il.Emit(OpCodes.Stloc, locD[ins.A]); break;
                    case VmOpcode.GetRetF:
                        il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4, (int)ins.B); il.Emit(OpCodes.Ldc_I4, (int)ins.C); il.Emit(OpCodes.Ldloc, locF[ins.A]);
                        il.Emit(OpCodes.Call, MGetRetF); il.Emit(OpCodes.Stloc, locF[ins.A]); break;
                    case VmOpcode.GetRetS:
                        il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4, (int)ins.B); il.Emit(OpCodes.Ldc_I4, (int)ins.C); il.Emit(OpCodes.Ldloc, locS[ins.A]);
                        il.Emit(OpCodes.Call, MGetRetS); il.Emit(OpCodes.Stloc, locS[ins.A]); break;
                    case VmOpcode.GetRetA:
                        il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4, (int)ins.B); il.Emit(OpCodes.Ldc_I4, (int)ins.C); il.Emit(OpCodes.Ldloc, locA[ins.A]);
                        il.Emit(OpCodes.Call, MGetRetA); il.Emit(OpCodes.Stloc, locA[ins.A]); break;

                    case VmOpcode.Ret:
                        if (!isInline)
                        {
                            il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldloc, locFrameIdx); il.Emit(OpCodes.Ldloc, locPrevInvoker);
                            il.Emit(OpCodes.Call, MExitFrame);
                            il.Emit(OpCodes.Ldc_I4, (int)ins.A);
                            il.Emit(OpCodes.Ret);
                        }
                        else
                        {
                            if (inlineDirectRetLoc == null && (fn.ReturnCount > 0 || ins.A > 0))
                            {
                                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4, (int)ins.A); il.Emit(OpCodes.Call, MSetVmRetCount);
                            }
                            if (pc + 1 < codeLen)
                                il.Emit(OpCodes.Br, inlineEndLabel);
                        }
                        break;

                    default:
                        return false;
                }
            }

            if (isBranchTarget[codeLen])
                il.MarkLabel(labels[codeLen]);
            if (isInline && inlineDirectRetLoc == null && fn.ReturnCount > 0)
            {
                il.Emit(OpCodes.Ldarg_1); il.Emit(OpCodes.Ldc_I4_0); il.Emit(OpCodes.Call, MSetVmRetCount);
            }
            return true;
        }

        // Matches `GetNativeField(valReg, actorReg, Actor.pos/vel)` followed by 0..4 pure address instructions
        // and `ArraySetA(arr, idx, valReg)` (e.g. `targetHistory[historyIndex] = target.pos;`).
        private static int FindDeferredArrayVec3Store(VmFunction fn, VmInstruction[] code, bool[] isBranchTarget, int loadPc, byte valReg, byte actorReg)
        {
            int maxPc = Math.Min(code.Length - 1, loadPc + 5);
            for (int k = loadPc + 1; k <= maxPc; k++)
            {
                if (isBranchTarget[k])
                    return -1;
                var ins = code[k];
                if (ins.Op == VmOpcode.ArraySetA && ins.C == valReg && ins.A != valReg && IsTempRegADeadAfter(fn, code, k, valReg))
                    return k;
                switch (ins.Op)
                {
                    case VmOpcode.GetFieldA:
                    case VmOpcode.MoveA:
                        if (ins.B == valReg || ins.A == valReg || ins.A == actorReg)
                            return -1;
                        break;
                    case VmOpcode.GetFieldI:
                        if (ins.B == valReg)
                            return -1;
                        break;
                    case VmOpcode.MoveD:
                    case VmOpcode.LoadIntImm:
                    case VmOpcode.LoadIntConst:
                        break;
                    default:
                        return -1;
                }
            }
            return -1;
        }

        // Exact forward liveness check for temp Ref register `regA` starting after `storePc`.
        private static bool IsTempRegADeadAfter(VmFunction fn, VmInstruction[] code, int storePc, byte regA)
        {
            int len = code.Length;
            var visited = new bool[len];
            var stack = new Stack<int>(8);
            if (storePc + 1 < len)
                stack.Push(storePc + 1);

            while (stack.Count > 0)
            {
                int pc = stack.Pop();
                while ((uint)pc < (uint)len && !visited[pc])
                {
                    visited[pc] = true;
                    var ins = code[pc];
                    if (ReadsRegA(ins, regA))
                        return false;
                    if (WritesRegA(fn, ins, regA) || ins.Op == VmOpcode.Ret || ins.Op == VmOpcode.ThrowAbort)
                        break;

                    if (ins.Op == VmOpcode.Jmp)
                    {
                        pc = pc + 1 + ins.S24;
                        continue;
                    }
                    if (ins.Op == VmOpcode.JmpIfFalse || ins.Op == VmOpcode.JmpIfTrue)
                    {
                        int target = pc + 1 + ins.S16;
                        if ((uint)target < (uint)len && !visited[target])
                            stack.Push(target);
                    }
                    pc++;
                }
            }
            return true;
        }

        private static bool ReadsRegA(VmInstruction ins, byte reg) => ins.Op switch
        {
            VmOpcode.MoveA or VmOpcode.RefToBool or VmOpcode.RefToString or VmOpcode.RefToName or
            VmOpcode.VecClone or VmOpcode.DynCastObj or VmOpcode.DynCastClass or VmOpcode.IsType or
            VmOpcode.VecGetComp or VmOpcode.VecMulScalar or VmOpcode.VecDivScalar or VmOpcode.VecNeg or
            VmOpcode.VecLen or VmOpcode.VecUnit or VmOpcode.QuatConj or
            VmOpcode.GetFieldI or VmOpcode.GetFieldF or VmOpcode.GetFieldS or VmOpcode.GetFieldA or
            VmOpcode.GetNativeField or VmOpcode.ArrayGetD or VmOpcode.ArrayGetF or VmOpcode.ArrayGetS or VmOpcode.ArrayGetA or
            VmOpcode.CallVirtual or VmOpcode.CallSuper or VmOpcode.CallArrayMethod or VmOpcode.CallMapMethod or
            VmOpcode.SetRetA => ins.B == reg,
            VmOpcode.IsTypeDyn or VmOpcode.VecAdd or VmOpcode.VecSub or VmOpcode.VecDot or VmOpcode.VecCross or
            VmOpcode.VecEq or VmOpcode.QuatMul or VmOpcode.QuatMulVec3 or VmOpcode.EqA or VmOpcode.NeA =>
                ins.B == reg || ins.C == reg,
            VmOpcode.VecSetComp or VmOpcode.NullCheck or VmOpcode.SetFieldI or VmOpcode.SetFieldF or VmOpcode.SetFieldS or
            VmOpcode.ArraySetD or VmOpcode.ArraySetF or VmOpcode.ArraySetS or
            VmOpcode.PushParamA => ins.A == reg,
            VmOpcode.SetFieldA or VmOpcode.SetNativeField => ins.A == reg || ins.B == reg,
            VmOpcode.ArraySetA => ins.A == reg || ins.C == reg,
            VmOpcode.NewObjDyn => ins.C == 0 && ins.B == reg,
            VmOpcode.CallStatic => ins.C == reg,
            VmOpcode.GetRetA => ins.C != 0 && ins.A == reg,
            _ => false
        };

        private static bool IsPureNonAliasingVectorReadOp(VmOpcode op) => op is
            VmOpcode.VecClone or VmOpcode.VecGetComp or
            VmOpcode.VecAdd or VmOpcode.VecSub or VmOpcode.VecMulScalar or VmOpcode.VecDivScalar or
            VmOpcode.VecNeg or VmOpcode.VecDot or VmOpcode.VecCross or VmOpcode.VecLen or
            VmOpcode.VecUnit or VmOpcode.VecEq or VmOpcode.QuatMulVec3 or
            VmOpcode.RefToBool or VmOpcode.NullCheck or VmOpcode.EqA or VmOpcode.NeA;

        // Proves a 1-arg inlined callee only performs pure non-aliasing reads of its single ref parameter,
        // allowing the caller to elide the value-type VecClone + param stack push/pop completely.
        private static bool CanSkipVecCloneForInlinedSingleRefParam(VmFunction callee)
        {
            if (callee.ParamBindings.Length != 1 || callee.ParamBindings[0].Kind != ZScriptRegKind.Ref)
                return false;
            byte reg = callee.ParamBindings[0].RegIndex;
            if ((callee.HasSelf && callee.SelfRegA == reg) || (callee.HasInvoker && callee.InvokerRegA == reg))
                return false;

            var c = callee.Code;
            for (int i = 0; i < c.Length; i++)
            {
                var ins = c[i];
                if (WritesRegA(callee, ins, reg) ||
                    (ins.Op == VmOpcode.VecSetComp && ins.A == reg))
                {
                    return false;
                }
                if (ReadsRegA(ins, reg) && !IsPureNonAliasingVectorReadOp(ins.Op))
                    return false;
            }
            return true;
        }

        private static bool IsFreshVectorProducerAt(VmInstruction[] c, object?[] refs, int idx, byte expectedDst)
        {
            if ((uint)idx >= (uint)c.Length)
                return false;
            var ins = c[idx];
            if (ins.A != expectedDst)
                return false;
            if (ins.Op is VmOpcode.MakeVec2 or VmOpcode.MakeVec3 or VmOpcode.MakeVec4 or
                VmOpcode.VecClone or VmOpcode.VecAdd or VmOpcode.VecSub or
                VmOpcode.VecMulScalar or VmOpcode.VecDivScalar or
                VmOpcode.VecNeg or VmOpcode.VecCross or VmOpcode.VecUnit or
                VmOpcode.LoadNull)
                return true;
            if (ins.Op == VmOpcode.GetRetA && idx > 0 &&
                c[idx - 1].Op == VmOpcode.CallStatic && c[idx - 1].A < refs.Length &&
                refs[c[idx - 1].A] is ZScriptMethodInfo m &&
                m.FastKind is ZScriptNativeMethodFastKind.ActorVec3Offset or
                    ZScriptNativeMethodFastKind.ObjectRotateVector)
                return true;
            return false;
        }

        // Proves a local Ref register is exclusively owned (only populated by fresh vector producers
        // and never aliased to another register, field, array, or non-cloning call), making in-place
        // `v += dir * s` accumulation observationally identical to allocating a new ZScriptVec3/Vec2.
        private static bool IsOwnedLocalVectorReg(VmFunction fn, byte reg)
        {
            if (reg >= fn.NumLocalA ||
                (fn.HasSelf && fn.SelfRegA == reg) ||
                (fn.HasInvoker && fn.InvokerRegA == reg))
                return false;

            var bindings = fn.ParamBindings;
            for (int i = 0; i < bindings.Length; i++)
            {
                if (bindings[i].Kind == ZScriptRegKind.Ref && bindings[i].RegIndex == reg)
                    return false;
            }

            var c = fn.Code;
            var refs = fn.RefConsts;
            for (int i = 0; i < c.Length; i++)
            {
                var ins = c[i];
                if (ins.Op == VmOpcode.VecSetComp && ins.A == reg)
                    return false;
                if (ReadsRegA(ins, reg) && !IsPureNonAliasingVectorReadOp(ins.Op))
                    return false;
                if (WritesRegA(fn, ins, reg))
                {
                    bool freshProducer = IsFreshVectorProducerAt(c, refs, i, reg) ||
                        (ins.Op == VmOpcode.MoveA && ins.B >= fn.NumLocalA &&
                         IsFreshVectorProducerAt(c, refs, i - 1, ins.B) &&
                         IsTempRegADeadAfter(fn, c, i, ins.B));
                    if (!freshProducer)
                        return false;
                }
            }
            return true;
        }

        private static bool WritesRegA(VmFunction fn, VmInstruction ins, byte reg) => ins.Op switch
        {
            VmOpcode.LoadRefConst or VmOpcode.LoadNull or VmOpcode.MoveA or VmOpcode.VecClone or
            VmOpcode.DynCastObj or VmOpcode.DynCastClass or VmOpcode.CastStrToClass or
            VmOpcode.MakeVec2 or VmOpcode.MakeVec3 or VmOpcode.MakeVec4 or
            VmOpcode.VecAdd or VmOpcode.VecSub or VmOpcode.VecMulScalar or VmOpcode.VecDivScalar or
            VmOpcode.VecNeg or VmOpcode.VecCross or VmOpcode.VecUnit or
            VmOpcode.QuatMul or VmOpcode.QuatMulVec3 or VmOpcode.QuatConj or
            VmOpcode.NewObj or VmOpcode.NewObjDyn or VmOpcode.LoadDefaultObj or
            VmOpcode.GetFieldA or VmOpcode.ArrayGetA or VmOpcode.GetRetA => ins.A == reg,
            VmOpcode.GetNativeField => ins.A == reg && ins.C < fn.RefConsts.Length &&
                fn.RefConsts[ins.C] is ZScriptFieldInfo gf && gf.Type.RegKind == ZScriptRegKind.Ref,
            _ => false
        };
    }
}
#else
public sealed partial class ZScriptVm
{
    public static bool EnsureJitCompiled(VmFunction fn) => false;
}
#endif
