using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using Helion.ZScript.Compiler;

namespace Helion.ZScript.Runtime;

/// <summary>
/// 3-address register VM opcode set modeled after UZDoom's vmops.h.
/// </summary>
public enum VmOpcode : byte
{
    Nop = 0,

    // Constants & Loads
    LoadIntImm,       // d[A] = sBC
    LoadIntConst,     // d[A] = IntConsts[uBC]
    LoadFloatConst,   // f[A] = FloatConsts[uBC]
    LoadStringConst,  // s[A] = StringConsts[uBC]
    LoadRefConst,     // a[A] = RefConsts[uBC]
    LoadNull,         // a[A] = null

    // Moves
    MoveD,            // d[A] = d[B]
    MoveF,            // f[A] = f[B]
    MoveS,            // s[A] = s[B]
    MoveA,            // a[A] = a[B]

    // Conversions & RTTI
    IntToFloat,       // f[A] = (double)d[B]
    FloatToInt,       // d[A] = (long)f[B]
    IntToBool,        // d[A] = d[B] != 0 ? 1 : 0
    FloatToBool,      // d[A] = f[B] != 0.0 ? 1 : 0
    StringToBool,     // d[A] = !string.IsNullOrEmpty(s[B]) ? 1 : 0
    RefToBool,        // d[A] = a[B] != null && !destroyed ? 1 : 0
    IntToString,      // s[A] = d[B].ToString()
    FloatToString,    // s[A] = f[B].ToString()
    NameToString,     // s[A] = Names.GetString((int)d[B])
    StringToName,     // d[A] = Names.Intern(s[B])
    StringToColor,    // d[A] = ZScriptColor.Parse(s[B])
    StringToChar,     // d[A] = s[B].Length > 0 ? s[B][0] : 0
    RefToString,      // s[A] = a[B]?.ToString() ?? "null"
    RefToName,        // d[A] = a[B] is ZScriptClass c ? Intern(c.Name) : (a[B] != null ? Intern(a[B].ToString()) : 0)
    VecClone,         // a[A] = clone(a[B]) for value-type vectors/quats/structs
    DynCastObj,       // a[A] = (a[B] is ZScriptObject o && o.Class.IsDescendantOf((ZScriptClass)RefConsts[C])) ? o : null
    DynCastClass,     // a[A] = (a[B] is ZScriptClass c && (target == null || c.IsDescendantOf(target))) ? c : null
    CastStrToClass,   // a[A] = Program.FindClass(s[B]) matching optional (ZScriptClass?)RefConsts[C]
    IsType,           // d[A] = (a[B] matches RefConsts[C]) ? 1 : 0
    IsTypeDyn,        // d[A] = (a[B] matches a[C]) ? 1 : 0

    // Integer Math & Bitwise
    AddI, SubI, MulI, DivI, DivU, ModI, ModU,
    NegI, AbsI, NotI,
    AndI, OrI, XorI,
    ShlI, ShrI, UShrI,
    MinI, MaxI,

    // Double-Precision Floating Point Math
    AddF, SubF, MulF, DivF, ModF, PowF,
    NegF, AbsF, MinF, MaxF,
    Flop,             // f[A] = VmFlop[C](f[B])
    Atan2Deg,         // f[A] = atan2(f[B], f[C]) in degrees

    // Vector2 / Vector3 / Vector4 / Quat
    MakeVec2,         // a[A] = new ZScriptVec2(f[B], f[C])
    MakeVec3,         // a[A] = new ZScriptVec3(f[B], f[B+1], f[C])
    MakeVec4,         // a[A] = new ZScriptVec4(f[B], f[B+1], f[B+2], f[C])
    VecGetComp,       // f[A] = comp C (0=X,1=Y,2=Z,3=W) of vector a[B]
    VecSetComp,       // set comp C of vector a[A] = f[B]
    VecAdd,           // a[A] = a[B] + a[C]
    VecSub,           // a[A] = a[B] - a[C]
    VecMulScalar,     // a[A] = a[B] * f[C]
    VecDivScalar,     // a[A] = a[B] / f[C]
    VecNeg,           // a[A] = -a[B]
    VecDot,           // f[A] = dot(a[B], a[C])
    VecCross,         // a[A] = cross(a[B], a[C])
    VecLen,           // f[A] = len(a[B])
    VecUnit,          // a[A] = unit(a[B])
    VecEq,            // d[A] = (a[B] == a[C])
    QuatMul,          // a[A] = q(a[B]) * q(a[C])
    QuatMulVec3,      // a[A] = rotate(q(a[B]), v3(a[C]))
    QuatConj,         // a[A] = conj(q(a[B]))

    // Strings
    ConcatS,          // s[A] = s[B] + s[C]
    LenS,             // d[A] = s[B].Length
    EqS,              // d[A] = s[B] == s[C] (ordinal)
    EqSNoCase,        // d[A] = s[B] ~== s[C] (case-insensitive)
    LtS,              // d[A] = string.CompareOrdinal(s[B], s[C]) < 0
    LeS,              // d[A] = string.CompareOrdinal(s[B], s[C]) <= 0
    Cmp3S,            // d[A] = Math.Sign(string.CompareOrdinal(s[B], s[C]))

    // Comparisons -> boolean (0/1) or 3-way (-1/0/1) in d[A]
    EqI, NeI, LtI, LeI, LtU, LeU, Cmp3I,
    EqF, NeF, ApproxEqF, LtF, LeF, Cmp3F, OrderedF,
    EqA, NeA,

    // Control Flow
    Jmp,              // pc += sABC
    JmpIfFalse,       // if (d[A] == 0) pc += sBC
    JmpIfTrue,        // if (d[A] != 0) pc += sBC
    NullCheck,        // if (a[A] == null || destroyed) throw NullPointerAbort
    ThrowAbort,       // throw ZScriptVmAbortException(StringConsts[uBC])

    // Object & Field Access
    NewObj,           // a[A] = new instance of (ZScriptClass)RefConsts[uBC]
    NewObjDyn,        // a[A] = new instance of class in a[B] (C==0) or class named s[B] (C==1)
    LoadDefaultObj,   // a[A] = default prototype object for self?.Class or (ZScriptClass)RefConsts[uBC]
    GetFieldI,        // d[A] = ((ZScriptObject)a[B]).IntFields[C]
    GetFieldF,        // f[A] = ((ZScriptObject)a[B]).FloatFields[C]
    GetFieldS,        // s[A] = ((ZScriptObject)a[B]).StringFields[C]
    GetFieldA,        // a[A] = ((ZScriptObject)a[B]).RefFields[C]
    SetFieldI,        // ((ZScriptObject)a[A]).IntFields[C] = d[B]
    SetFieldF,        // ((ZScriptObject)a[A]).FloatFields[C] = f[B]
    SetFieldS,        // ((ZScriptObject)a[A]).StringFields[C] = s[B]
    SetFieldA,        // ((ZScriptObject)a[A]).RefFields[C] = a[B]
    GetNativeField,   // reg[A] = ((ZScriptFieldInfo)RefConsts[C]).NativeGetter(vm, a[B]) (kind encoded via field.Type.RegKind)
    SetNativeField,   // ((ZScriptFieldInfo)RefConsts[C]).NativeSetter(vm, a[A], reg[B])

    // Dynamic Indexing (Array<T>, Map<K,V>, String)
    GetIndex,         // reg[A] = index(a[B], key from reg[C] with kind in extra or packed)
    SetIndex,         // set index(a[A], key in B, value in C)
    ArrayGetD, ArrayGetF, ArrayGetS, ArrayGetA,
    ArraySetD, ArraySetF, ArraySetS, ArraySetA,
    MapGet, MapSet,

    // Calls & Multi-Return
    PushParamD,       // push d[A] onto arg buffer
    PushParamF,       // push f[A] onto arg buffer
    PushParamS,       // push s[A] onto arg buffer
    PushParamA,       // push a[A] onto arg buffer
    CallStatic,       // call (ZScriptMethodInfo)RefConsts[A] with B args (self = null or arg0)
    CallVirtual,      // call vtable[A] on receiver a[B] with C args
    CallSuper,        // call (ZScriptMethodInfo)RefConsts[A] on receiver a[B] with C args
    CallArrayMethod,  // call built-in Array<T> method C on a[B] with A args
    CallMapMethod,    // call built-in Map<K,V> method C on a[B] with A args
    CallStringMethod, // call built-in String method C on s[B] with A args
    SetRetD,          // returnSlot[A] = d[B]
    SetRetF,          // returnSlot[A] = f[B]
    SetRetS,          // returnSlot[A] = s[B]
    SetRetA,          // returnSlot[A] = a[B]
    GetRetD,          // d[A] = lastReturnSlot[B]
    GetRetF,          // f[A] = lastReturnSlot[B]
    GetRetS,          // s[A] = lastReturnSlot[B]
    GetRetA,          // a[A] = lastReturnSlot[B]
    Ret               // return from current function with A return values
}

public enum VmFlop : byte
{
    Abs = 0,
    Sqrt,
    SinDeg,
    CosDeg,
    TanDeg,
    ASinDeg,
    ACosDeg,
    ATanDeg,
    SinRad,
    CosRad,
    Floor,
    Ceil,
    Round,
    Exp,
    Log,
    Log10
}

[StructLayout(LayoutKind.Sequential, Pack = 1)]
public readonly struct VmInstruction
{
    public readonly uint Word;

    public VmInstruction(VmOpcode op, byte a = 0, byte b = 0, byte c = 0)
    {
        Word = (uint)op | ((uint)a << 8) | ((uint)b << 16) | ((uint)c << 24);
    }

    public static VmInstruction WithU16(VmOpcode op, byte a, ushort ubc) =>
        new(op, a, (byte)(ubc & 0xFF), (byte)(ubc >> 8));

    public static VmInstruction WithS16(VmOpcode op, byte a, short sbc) =>
        WithU16(op, a, unchecked((ushort)sbc));

    public static VmInstruction WithS24(VmOpcode op, int sabc)
    {
        uint u = unchecked((uint)sabc) & 0x00FFFFFFu;
        return new(op, (byte)(u & 0xFF), (byte)((u >> 8) & 0xFF), (byte)((u >> 16) & 0xFF));
    }

    public VmOpcode Op => (VmOpcode)(Word & 0xFF);
    public byte A => (byte)((Word >> 8) & 0xFF);
    public byte B => (byte)((Word >> 16) & 0xFF);
    public byte C => (byte)((Word >> 24) & 0xFF);
    public ushort U16 => (ushort)(Word >> 16);
    public short S16 => unchecked((short)(Word >> 16));
    public int S24
    {
        get
        {
            int raw = (int)(Word >> 8);
            // Sign extend 24-bit integer
            return (raw << 8) >> 8;
        }
    }
}

public sealed class VmFunction
{
    public string FullName { get; }
    public ZScriptSourceLocation Location { get; }
    public VmInstruction[] Code { get; set; } = Array.Empty<VmInstruction>();
    public long[] IntConsts { get; set; } = Array.Empty<long>();
    public double[] FloatConsts { get; set; } = Array.Empty<double>();
    public string[] StringConsts { get; set; } = Array.Empty<string>();
    public object?[] RefConsts { get; set; } = Array.Empty<object?>();
    public int[] LineNumbers { get; set; } = Array.Empty<int>();

    public int NumRegD { get; set; }
    public int NumRegF { get; set; }
    public int NumRegS { get; set; }
    public int NumRegA { get; set; }
    public int NumLocalD { get; set; }
    public int NumLocalF { get; set; }
    public int NumLocalS { get; set; }
    public int NumLocalA { get; set; }

    // Parameter register bindings (which register bank + index each parameter receives)
    public (ZScriptRegKind Kind, byte RegIndex)[] ParamBindings { get; set; } = Array.Empty<(ZScriptRegKind, byte)>();
    public byte SelfRegA { get; set; } // Register holding `self` (0 for instance methods)
    public bool HasSelf { get; set; }
    public byte InvokerRegA { get; set; } // Register holding `invoker` (distinct from `self` for Weapon/Inventory action methods)
    public bool HasInvoker { get; set; }
    public int ReturnCount { get; set; }

    internal int CallCount;
    internal int JitQueued;
    internal ZScriptJitDelegate? JitCode;
    public bool HasJitCode => System.Threading.Volatile.Read(ref JitCode) != null;

    public VmFunction(string fullName, ZScriptSourceLocation location)
    {
        FullName = fullName;
        Location = location;
    }

    public int GetLineAt(int pc) => (uint)pc < (uint)LineNumbers.Length ? LineNumbers[pc] : Location.Line;
}

public sealed class ZScriptVmAbortException : Exception
{
    public IReadOnlyList<string> ZScriptStackTrace { get; }

    public ZScriptVmAbortException(string message, List<string> stackTrace)
        : base($"{message} | ZScript stack: {string.Join(" <- ", stackTrace)}")
    {
        ZScriptStackTrace = stackTrace;
    }
}
