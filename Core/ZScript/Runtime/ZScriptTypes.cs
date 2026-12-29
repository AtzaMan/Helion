using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.CompilerServices;
using Helion.Geometry.Vectors;
using Helion.ZScript.Compiler.Ast;

namespace Helion.ZScript.Runtime;

public enum ZScriptTypeKind : byte
{
    Void = 0,
    Bool,
    Int,
    UInt,
    Double,
    String,
    Name,
    Color,
    Sound,
    State,
    StateLabel,
    Vector2,
    Vector3,
    Vector4,
    Quat,
    ClassRef,
    Object,
    Struct,
    Array,
    Map,
    Enum,
    Null
}

public enum ZScriptRegKind : byte
{
    None = 0,
    Int,    // RegD (long): int, uint, bool, name, color, sound, enum, statelabel
    Float,  // RegF (double): float, double
    String, // RegS (string)
    Ref     // RegA (object?): Object, Struct, Class, Array, Map, State, Vector2/3/4/Quat boxed-free or Ref
}

/// <summary>
/// Port of UZDoom's FScopeBarrier (src/common/scripting/core/scopebarrier.cpp).
/// Enforces data / play / ui / clearscope isolation between simulation and UI code.
/// </summary>
public enum ZScriptScope : byte
{
    Data = 0,       // ClearScope / PlainData — readable/callable from both play and ui
    Play = 1,       // Simulation state — readable from ui, writable/callable ONLY from play
    Ui = 2,         // UI state — only accessible from ui
    Virtual = 3     // Inherits caller/class scope
}

public static class ZScriptScopeBarrier
{
    public static ZScriptScope FromModifiers(ZScriptModifiers modifiers, ZScriptScope fallback = ZScriptScope.Data)
    {
        if (modifiers.HasFlag(ZScriptModifiers.Ui)) return ZScriptScope.Ui;
        if (modifiers.HasFlag(ZScriptModifiers.Play)) return ZScriptScope.Play;
        if (modifiers.HasFlag(ZScriptModifiers.ClearScope)) return ZScriptScope.Data;
        if (modifiers.HasFlag(ZScriptModifiers.VirtualScope)) return ZScriptScope.Virtual;
        return fallback;
    }

    public static bool CanCall(ZScriptScope callerScope, ZScriptScope calleeScope)
    {
        if (calleeScope == ZScriptScope.Data || calleeScope == ZScriptScope.Virtual)
            return true;
        if (callerScope == ZScriptScope.Virtual)
            return true;
        if (callerScope == ZScriptScope.Data)
            return calleeScope == ZScriptScope.Data;
        return callerScope == calleeScope;
    }

    public static bool CanRead(ZScriptScope callerScope, ZScriptScope memberScope)
    {
        if (memberScope == ZScriptScope.Data || memberScope == ZScriptScope.Virtual)
            return true;
        if (callerScope == ZScriptScope.Ui)
            return true; // UI may read Play data (readonly!) and UI data
        // Play, Data (clearscope), and Virtual may read Play and Data fields (only UI is inaccessible)
        return memberScope != ZScriptScope.Ui;
    }

    public static bool CanWrite(ZScriptScope callerScope, ZScriptScope memberScope, bool isReadOnly)
    {
        if (isReadOnly)
            return false;
        if (memberScope == ZScriptScope.Data || memberScope == ZScriptScope.Virtual)
            return true;
        return callerScope == memberScope;
    }
}

public sealed class ZScriptType
{
    public static readonly ZScriptType Void = new(ZScriptTypeKind.Void, "void");
    public static readonly ZScriptType Bool = new(ZScriptTypeKind.Bool, "bool");
    public static readonly ZScriptType Int = new(ZScriptTypeKind.Int, "int");
    public static readonly ZScriptType UInt = new(ZScriptTypeKind.UInt, "uint");
    public static readonly ZScriptType Double = new(ZScriptTypeKind.Double, "double");
    public static readonly ZScriptType String = new(ZScriptTypeKind.String, "string");
    public static readonly ZScriptType Name = new(ZScriptTypeKind.Name, "name");
    public static readonly ZScriptType Color = new(ZScriptTypeKind.Color, "color");
    public static readonly ZScriptType Sound = new(ZScriptTypeKind.Sound, "sound");
    public static readonly ZScriptType State = new(ZScriptTypeKind.State, "state");
    public static readonly ZScriptType StateLabel = new(ZScriptTypeKind.StateLabel, "statelabel");
    public static readonly ZScriptType Vector2 = new(ZScriptTypeKind.Vector2, "vector2");
    public static readonly ZScriptType Vector3 = new(ZScriptTypeKind.Vector3, "vector3");
    public static readonly ZScriptType Vector4 = new(ZScriptTypeKind.Vector4, "vector4");
    public static readonly ZScriptType Quat = new(ZScriptTypeKind.Quat, "quat");
    public static readonly ZScriptType Null = new(ZScriptTypeKind.Null, "null");

    public ZScriptTypeKind Kind { get; }
    public string NameText { get; }
    public ZScriptClass? ClassDef { get; }
    public ZScriptType? ElementType { get; }
    public ZScriptType? KeyType { get; }
    public bool IsReadOnly { get; }

    public ZScriptType(
        ZScriptTypeKind kind,
        string name,
        ZScriptClass? classDef = null,
        ZScriptType? elementType = null,
        ZScriptType? keyType = null,
        bool isReadOnly = false)
    {
        Kind = kind;
        NameText = name;
        ClassDef = classDef;
        ElementType = elementType;
        KeyType = keyType;
        IsReadOnly = isReadOnly;
    }

    public ZScriptRegKind RegKind => Kind switch
    {
        ZScriptTypeKind.Void => ZScriptRegKind.None,
        ZScriptTypeKind.Bool or ZScriptTypeKind.Int or ZScriptTypeKind.UInt or ZScriptTypeKind.Name or
        ZScriptTypeKind.Color or ZScriptTypeKind.Sound or ZScriptTypeKind.Enum or ZScriptTypeKind.StateLabel => ZScriptRegKind.Int,
        ZScriptTypeKind.Double => ZScriptRegKind.Float,
        ZScriptTypeKind.String => ZScriptRegKind.String,
        _ => ZScriptRegKind.Ref
    };

    public bool IsNumeric => Kind is ZScriptTypeKind.Int or ZScriptTypeKind.UInt or ZScriptTypeKind.Double or ZScriptTypeKind.Enum or ZScriptTypeKind.Color;
    public bool IsIntegerLike => Kind is ZScriptTypeKind.Int or ZScriptTypeKind.UInt or ZScriptTypeKind.Enum or ZScriptTypeKind.Color or ZScriptTypeKind.Bool;
    public bool IsVector => Kind is ZScriptTypeKind.Vector2 or ZScriptTypeKind.Vector3 or ZScriptTypeKind.Vector4 or ZScriptTypeKind.Quat;

    public static ZScriptType ForClass(ZScriptClass cls, bool isReadOnly = false) =>
        new(cls.IsStruct ? ZScriptTypeKind.Struct : ZScriptTypeKind.Object, cls.Name, cls, isReadOnly: isReadOnly);

    public static ZScriptType ForClassRef(ZScriptClass? baseCls) =>
        new(ZScriptTypeKind.ClassRef, baseCls != null ? $"Class<{baseCls.Name}>" : "Class", baseCls);

    public static ZScriptType ForArray(ZScriptType elem) =>
        new(ZScriptTypeKind.Array, $"Array<{elem.NameText}>", elementType: elem);

    public static ZScriptType ForMap(ZScriptType key, ZScriptType val) =>
        new(ZScriptTypeKind.Map, $"Map<{key.NameText},{val.NameText}>", elementType: val, keyType: key);

    public override string ToString() => NameText;
}

/// <summary>
/// Interned case-insensitive Name table mirroring UZDoom's FName ('None' = 0).
/// Non-None Name IDs start at <see cref="NameIdBase"/> so they never collide with small integer
/// frame offsets in untyped vararg state jumps like <c>A_Jump(128, 2)</c>.
/// </summary>
public sealed class ZScriptNameTable
{
    public const int NoneId = 0;
    public const int NameIdBase = 0x100000;

    private readonly Dictionary<string, int> m_toId = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> m_names = [];

    public ZScriptNameTable()
    {
        m_names.Add("None");
        m_toId["None"] = NoneId;
    }

    public int Intern(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Equals("None", StringComparison.OrdinalIgnoreCase))
            return NoneId;

        if (m_toId.TryGetValue(name, out int id))
            return id;

        id = NameIdBase + m_names.Count;
        m_names.Add(name);
        m_toId[name] = id;
        return id;
    }

    public string GetString(int id)
    {
        if (id == NoneId)
            return "None";
        int idx = id - NameIdBase;
        return (uint)idx < (uint)m_names.Count ? m_names[idx] : "None";
    }

    public bool TryGetName(int id, out string name)
    {
        if (id == NoneId)
        {
            name = "None";
            return true;
        }
        int idx = id - NameIdBase;
        if ((uint)idx < (uint)m_names.Count)
        {
            name = m_names[idx];
            return true;
        }
        name = string.Empty;
        return false;
    }
}

// =========================================================================
// Vector / Quaternion Value Objects
// =========================================================================

public sealed class ZScriptVec2(double x = 0, double y = 0, bool isShared = false)
{
    /// <summary>
    /// Shared copy-on-write zero vector for default-initialized locals and zero-vector expressions.
    /// Never mutated in-place; VecSetComp clones on write and storage boundaries ensure owned instances.
    /// </summary>
    public static readonly ZScriptVec2 SharedZero = new(0, 0, isShared: true);

    public readonly bool IsShared = isShared;
    public double X = x;
    public double Y = y;

    public double Length() => Math.Sqrt(X * X + Y * Y);
    public double LengthSquared() => X * X + Y * Y;
    public ZScriptVec2 Unit()
    {
        double len = Length();
        return len > 1e-12 ? new(X / len, Y / len) : SharedZero;
    }

    public Vec2D ToVec2D() => new(X, Y);
    public static ZScriptVec2 FromVec2D(in Vec2D v) => v.X == 0.0 && v.Y == 0.0 ? SharedZero : new(v.X, v.Y);
    public ZScriptVec2 Clone() => new(X, Y);
    public override string ToString() => $"({X.ToString(CultureInfo.InvariantCulture)}, {Y.ToString(CultureInfo.InvariantCulture)})";
}

public sealed class ZScriptVec3(double x = 0, double y = 0, double z = 0, bool isShared = false)
{
    public static readonly ZScriptVec3 SharedZero = new(0, 0, 0, isShared: true);

    public readonly bool IsShared = isShared;
    public double X = x;
    public double Y = y;
    public double Z = z;

    public double Length() => Math.Sqrt(X * X + Y * Y + Z * Z);
    public double LengthSquared() => X * X + Y * Y + Z * Z;
    public ZScriptVec3 Unit()
    {
        double len = Length();
        return len > 1e-12 ? new(X / len, Y / len, Z / len) : SharedZero;
    }

    public Vec3D ToVec3D() => new(X, Y, Z);
    public static ZScriptVec3 FromVec3D(in Vec3D v) => v.X == 0.0 && v.Y == 0.0 && v.Z == 0.0 ? SharedZero : new(v.X, v.Y, v.Z);
    public ZScriptVec3 Clone() => new(X, Y, Z);
    public override string ToString() => $"({X.ToString(CultureInfo.InvariantCulture)}, {Y.ToString(CultureInfo.InvariantCulture)}, {Z.ToString(CultureInfo.InvariantCulture)})";
}

public sealed class ZScriptVec4(double x = 0, double y = 0, double z = 0, double w = 0, bool isShared = false)
{
    public static readonly ZScriptVec4 SharedZero = new(0, 0, 0, 0, isShared: true);

    public readonly bool IsShared = isShared;
    public double X = x;
    public double Y = y;
    public double Z = z;
    public double W = w;

    public double Length() => Math.Sqrt(X * X + Y * Y + Z * Z + W * W);
    public double LengthSquared() => X * X + Y * Y + Z * Z + W * W;
    public ZScriptVec4 Unit()
    {
        double len = Length();
        return len > 1e-12 ? new(X / len, Y / len, Z / len, W / len) : SharedZero;
    }
    public ZScriptVec4 Clone() => new(X, Y, Z, W);
    public override string ToString() => $"({X.ToString(CultureInfo.InvariantCulture)}, {Y.ToString(CultureInfo.InvariantCulture)}, {Z.ToString(CultureInfo.InvariantCulture)}, {W.ToString(CultureInfo.InvariantCulture)})";
}

internal static class ZScriptValuePools
{
    private static readonly string[] SmallIntStrings = BuildSmallIntStrings(4096);

    private static string[] BuildSmallIntStrings(int count)
    {
        var arr = new string[count];
        for (int i = 0; i < count; i++)
            arr[i] = i.ToString(CultureInfo.InvariantCulture);
        return arr;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static string FormatInt(long value)
    {
        if ((ulong)value < (ulong)SmallIntStrings.Length)
            return SmallIntStrings[value];
        return value.ToString(CultureInfo.InvariantCulture);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static object? EnsureMutableVec(object? refVal)
    {
        if (refVal is ZScriptVec3 v3 && v3.IsShared) return new ZScriptVec3(v3.X, v3.Y, v3.Z);
        if (refVal is ZScriptVec2 v2 && v2.IsShared) return new ZScriptVec2(v2.X, v2.Y);
        if (refVal is ZScriptVec4 v4 && v4.IsShared) return new ZScriptVec4(v4.X, v4.Y, v4.Z, v4.W);
        return refVal;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ZScriptValue EnsureMutableVecValue(in ZScriptValue val)
    {
        if (val.Kind != ZScriptRegKind.Ref || val.RefVal == null)
            return val;
        var owned = EnsureMutableVec(val.RefVal);
        return ReferenceEquals(owned, val.RefVal) ? val : ZScriptValue.FromRef(owned);
    }
}

public sealed class ZScriptQuat(double x = 0, double y = 0, double z = 0, double w = 1)
{
    public double X = x;
    public double Y = y;
    public double Z = z;
    public double W = w;

    public double Length() => Math.Sqrt(X * X + Y * Y + Z * Z + W * W);
    public double LengthSquared() => X * X + Y * Y + Z * Z + W * W;
    public ZScriptQuat Conjugate() => new(-X, -Y, -Z, W);

    public ZScriptQuat Unit()
    {
        double len = Length();
        return len > 1e-12 ? new(X / len, Y / len, Z / len, W / len) : new(0, 0, 0, 1);
    }

    public ZScriptQuat Inverse()
    {
        double lenSq = LengthSquared();
        return lenSq > 1e-12 ? new(-X / lenSq, -Y / lenSq, -Z / lenSq, W / lenSq) : new(0, 0, 0, 1);
    }

    public static double DotProduct(ZScriptQuat a, ZScriptQuat b) =>
        a.X * b.X + a.Y * b.Y + a.Z * b.Z + a.W * b.W;

    public static ZScriptQuat Multiply(ZScriptQuat a, ZScriptQuat b) => new(
        a.W * b.X + a.X * b.W + a.Y * b.Z - a.Z * b.Y,
        a.W * b.Y - a.X * b.Z + a.Y * b.W + a.Z * b.X,
        a.W * b.Z + a.X * b.Y - a.Y * b.X + a.Z * b.W,
        a.W * b.W - a.X * b.X - a.Y * b.Y - a.Z * b.Z);

    public static ZScriptVec3 RotateVector(ZScriptQuat q, ZScriptVec3 v)
    {
        // v' = q * (v, 0) * q^-1
        double tx = 2.0 * (q.Y * v.Z - q.Z * v.Y);
        double ty = 2.0 * (q.Z * v.X - q.X * v.Z);
        double tz = 2.0 * (q.X * v.Y - q.Y * v.X);
        return new(
            v.X + q.W * tx + (q.Y * tz - q.Z * ty),
            v.Y + q.W * ty + (q.Z * tx - q.X * tz),
            v.Z + q.W * tz + (q.X * ty - q.Y * tx));
    }

    public static ZScriptQuat FromAngles(double yawDeg, double pitchDeg, double rollDeg)
    {
        double cy = Math.Cos(yawDeg * Math.PI / 360.0);
        double sy = Math.Sin(yawDeg * Math.PI / 360.0);
        double cp = Math.Cos(pitchDeg * Math.PI / 360.0);
        double sp = Math.Sin(pitchDeg * Math.PI / 360.0);
        double cr = Math.Cos(rollDeg * Math.PI / 360.0);
        double sr = Math.Sin(rollDeg * Math.PI / 360.0);
        return new(
            sr * cp * cy - cr * sp * sy,
            cr * sp * cy + sr * cp * sy,
            cr * cp * sy - sr * sp * cy,
            cr * cp * cy + sr * sp * sy);
    }

    public static ZScriptQuat AxisAngle(ZScriptVec3 axis, double angleDeg)
    {
        var u = axis.Unit();
        double halfRad = angleDeg * (Math.PI / 360.0);
        double s = Math.Sin(halfRad);
        return new(u.X * s, u.Y * s, u.Z * s, Math.Cos(halfRad));
    }

    public static ZScriptQuat NLerp(ZScriptQuat a, ZScriptQuat b, double t)
    {
        double dot = DotProduct(a, b);
        double sign = dot < 0.0 ? -1.0 : 1.0;
        double omt = 1.0 - t;
        return new ZScriptQuat(
            a.X * omt + b.X * sign * t,
            a.Y * omt + b.Y * sign * t,
            a.Z * omt + b.Z * sign * t,
            a.W * omt + b.W * sign * t).Unit();
    }

    public static ZScriptQuat Slerp(ZScriptQuat a, ZScriptQuat b, double t)
    {
        double dot = DotProduct(a, b);
        double bx = b.X, by = b.Y, bz = b.Z, bw = b.W;
        if (dot < 0.0)
        {
            dot = -dot;
            bx = -bx; by = -by; bz = -bz; bw = -bw;
        }
        if (dot > 0.9995)
            return NLerp(a, new ZScriptQuat(bx, by, bz, bw), t);

        double theta0 = Math.Acos(Math.Clamp(dot, -1.0, 1.0));
        double sinTheta0 = Math.Sin(theta0);
        double theta = theta0 * t;
        double s0 = Math.Cos(theta) - dot * Math.Sin(theta) / sinTheta0;
        double s1 = Math.Sin(theta) / sinTheta0;
        return new ZScriptQuat(
            a.X * s0 + bx * s1,
            a.Y * s0 + by * s1,
            a.Z * s0 + bz * s1,
            a.W * s0 + bw * s1).Unit();
    }

    public ZScriptQuat Clone() => new(X, Y, Z, W);
    public override string ToString() => $"({X.ToString(CultureInfo.InvariantCulture)}, {Y.ToString(CultureInfo.InvariantCulture)}, {Z.ToString(CultureInfo.InvariantCulture)}, {W.ToString(CultureInfo.InvariantCulture)})";
}

// =========================================================================
// Unified Value Struct for Native Bindings, Containers & Interop
// =========================================================================

public struct ZScriptValue
{
    public ZScriptRegKind Kind;
    public long IntVal;
    public double FloatVal;
    public string? StringVal;
    public object? RefVal;

    public static readonly ZScriptValue Null = new() { Kind = ZScriptRegKind.Ref, RefVal = null };
    public static readonly ZScriptValue Zero = new() { Kind = ZScriptRegKind.Int, IntVal = 0 };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ZScriptValue FromInt(long v) => new() { Kind = ZScriptRegKind.Int, IntVal = v };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ZScriptValue FromBool(bool v) => new() { Kind = ZScriptRegKind.Int, IntVal = v ? 1 : 0 };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ZScriptValue FromFloat(double v) => new() { Kind = ZScriptRegKind.Float, FloatVal = v };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ZScriptValue FromString(string? v) => new() { Kind = ZScriptRegKind.String, StringVal = v ?? string.Empty };

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ZScriptValue FromRef(object? v) => new() { Kind = ZScriptRegKind.Ref, RefVal = v };

    public readonly int AsInt() => Kind == ZScriptRegKind.Float ? (int)FloatVal : (int)IntVal;
    public readonly long AsLong() => Kind == ZScriptRegKind.Float ? (long)FloatVal : IntVal;
    public readonly double AsDouble() => Kind == ZScriptRegKind.Float ? FloatVal : IntVal;
    public readonly bool AsBool() => Kind switch
    {
        ZScriptRegKind.Int => IntVal != 0,
        ZScriptRegKind.Float => FloatVal != 0.0,
        ZScriptRegKind.String => !string.IsNullOrEmpty(StringVal),
        ZScriptRegKind.Ref => RefVal != null && (RefVal is not ZScriptObject obj || !obj.IsDestroyed),
        _ => false
    };
    public readonly string AsString() => Kind switch
    {
        ZScriptRegKind.String => StringVal ?? string.Empty,
        ZScriptRegKind.Int => IntVal.ToString(CultureInfo.InvariantCulture),
        ZScriptRegKind.Float => FloatVal.ToString(CultureInfo.InvariantCulture),
        ZScriptRegKind.Ref => RefVal?.ToString() ?? "null",
        _ => string.Empty
    };
}

// =========================================================================
// Dynamic Containers (Array<T>, Map<K,V>, MapIterator<K,V>)
// =========================================================================

public sealed class ZScriptArray(ZScriptType elementType, Action<int, ZScriptValue>? onSet = null)
{
    public ZScriptType ElementType { get; } = elementType;
    public List<ZScriptValue> Items { get; } = [];
    private readonly Action<int, ZScriptValue>? m_onSet = onSet;
    internal ZScriptObject? OwnerObject;
    internal bool IsShared;
    internal bool IsConst;

    internal void AssignOwner(ZScriptObject owner)
    {
        if (IsShared)
            return;
        if (OwnerObject == null)
            OwnerObject = owner;
        else if (!ReferenceEquals(OwnerObject, owner))
        {
            IsShared = true;
            OwnerObject = null;
        }
    }

    public int Size => Items.Count;
    public void Push(ZScriptValue value) => Items.Add(ZScriptValuePools.EnsureMutableVecValue(in value));
    public void Pop() { if (Items.Count > 0) Items.RemoveAt(Items.Count - 1); }
    public void Clear() => Items.Clear();
    public void Reserve(int count) { if (Items.Capacity < count) Items.Capacity = count; }

    public void Resize(int count)
    {
        if (count < 0) count = 0;
        while (Items.Count < count)
            Items.Add(DefaultValueFor(ElementType));
        if (Items.Count > count)
            Items.RemoveRange(count, Items.Count - count);
    }

    public void Insert(int index, ZScriptValue value)
    {
        value = ZScriptValuePools.EnsureMutableVecValue(in value);
        if (index < 0) index = 0;
        if (index >= Items.Count) Items.Add(value);
        else Items.Insert(index, value);
    }

    public void Delete(int index, int count = 1)
    {
        if (index < 0 || index >= Items.Count || count <= 0) return;
        int actual = Math.Min(count, Items.Count - index);
        Items.RemoveRange(index, actual);
    }

    public int Find(ZScriptValue needle)
    {
        for (int i = 0; i < Items.Count; i++)
        {
            if (ValuesEqual(Items[i], needle))
                return i;
        }
        return Items.Count; // UZDoom Array.Find returns Size() when not found!
    }

    public ZScriptValue Get(int index) => (uint)index < (uint)Items.Count ? Items[index] : DefaultValueFor(ElementType);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    internal string GetStringFast(int index)
    {
        if ((uint)index < (uint)Items.Count)
        {
            var span = System.Runtime.InteropServices.CollectionsMarshal.AsSpan(Items);
            ref readonly var v = ref span[index];
            return v.Kind == ZScriptRegKind.String ? (v.StringVal ?? string.Empty) : v.AsString();
        }
        return string.Empty;
    }

    internal void SetVec3InPlace(int index, double x, double y, double z)
    {
        if (m_onSet == null && (uint)index < (uint)Items.Count &&
            Items[index].RefVal is ZScriptVec3 existing && !existing.IsShared)
        {
            existing.X = x;
            existing.Y = y;
            existing.Z = z;
            return;
        }
        Set(index, ZScriptValue.FromRef(new ZScriptVec3(x, y, z)));
    }

    public void Set(int index, ZScriptValue value)
    {
        if (index < 0) return;
        if (index >= Items.Count)
            Resize(index + 1);
        value = ZScriptValuePools.EnsureMutableVecValue(in value);
        Items[index] = value;
        m_onSet?.Invoke(index, value);
    }

    public void CopyFrom(ZScriptArray other)
    {
        Items.Clear();
        Items.AddRange(other.Items);
    }

    public void AppendFrom(ZScriptArray other)
    {
        if (ReferenceEquals(this, other))
        {
            var snapshot = new List<ZScriptValue>(other.Items);
            Items.AddRange(snapshot);
            return;
        }
        Items.AddRange(other.Items);
    }

    public void MoveFrom(ZScriptArray other)
    {
        if (ReferenceEquals(this, other))
            return;
        Items.Clear();
        Items.AddRange(other.Items);
        other.Items.Clear();
    }

    public int Grow(int amount)
    {
        int oldSize = Items.Count;
        if (amount > 0)
            Resize(oldSize + amount);
        return oldSize;
    }

    public void ShrinkToFit() => Items.TrimExcess();
    public int Max => Items.Capacity;

    public static ZScriptArray CreateFixed(ZScriptType elementType, int[] dimensions, int dimIndex = 0)
    {
        int len = dimIndex < dimensions.Length ? Math.Max(1, dimensions[dimIndex]) : 1;
        if (dimIndex + 1 >= dimensions.Length)
        {
            var leaf = new ZScriptArray(elementType);
            leaf.Resize(len);
            return leaf;
        }
        var innerType = elementType;
        for (int i = dimensions.Length - 1; i > dimIndex; i--)
            innerType = ZScriptType.ForArray(innerType);
        var outer = new ZScriptArray(innerType);
        for (int i = 0; i < len; i++)
            outer.Push(ZScriptValue.FromRef(CreateFixed(elementType, dimensions, dimIndex + 1)));
        return outer;
    }

    public static ZScriptValue DefaultValueFor(ZScriptType type) => type.RegKind switch
    {
        ZScriptRegKind.Int => ZScriptValue.Zero,
        ZScriptRegKind.Float => ZScriptValue.FromFloat(0.0),
        ZScriptRegKind.String => ZScriptValue.FromString(string.Empty),
        _ => type.Kind switch
        {
            ZScriptTypeKind.Vector2 => ZScriptValue.FromRef(new ZScriptVec2()),
            ZScriptTypeKind.Vector3 => ZScriptValue.FromRef(new ZScriptVec3()),
            ZScriptTypeKind.Vector4 => ZScriptValue.FromRef(new ZScriptVec4()),
            ZScriptTypeKind.Quat => ZScriptValue.FromRef(new ZScriptQuat()),
            ZScriptTypeKind.Struct when type.ClassDef != null => ZScriptValue.FromRef(type.ClassDef.CreateInstance(0)),
            _ => ZScriptValue.Null
        }
    };

    public static bool ValuesEqual(in ZScriptValue a, in ZScriptValue b)
    {
        if (a.Kind != b.Kind)
        {
            if (a.Kind is ZScriptRegKind.Int or ZScriptRegKind.Float && b.Kind is ZScriptRegKind.Int or ZScriptRegKind.Float)
                return Math.Abs(a.AsDouble() - b.AsDouble()) < 1e-9;
            return false;
        }
        return a.Kind switch
        {
            ZScriptRegKind.Int => a.IntVal == b.IntVal,
            ZScriptRegKind.Float => a.FloatVal == b.FloatVal,
            ZScriptRegKind.String => string.Equals(a.StringVal, b.StringVal, StringComparison.Ordinal),
            ZScriptRegKind.Ref => ReferenceEquals(a.RefVal, b.RefVal),
            _ => true
        };
    }
}

public sealed class ZScriptMap(ZScriptType keyType, ZScriptType valueType)
{
    public ZScriptType KeyType { get; } = keyType;
    public ZScriptType ValueType { get; } = valueType;

    // Keyed by normalized string/long/object key for AOT-safe hashing
    private readonly Dictionary<object, (ZScriptValue Key, ZScriptValue Val)> m_entries = [];

    public int CountUsed => m_entries.Count;
    public IEnumerable<(ZScriptValue Key, ZScriptValue Val)> Entries => m_entries.Values;

    private static object NormalizeKey(ZScriptValue key) => key.Kind switch
    {
        ZScriptRegKind.Int => key.IntVal,
        ZScriptRegKind.Float => key.FloatVal,
        ZScriptRegKind.String => key.StringVal ?? string.Empty,
        _ => key.RefVal ?? (object)DBNull.Value
    };

    public void Insert(ZScriptValue key, ZScriptValue val) => m_entries[NormalizeKey(key)] = (key, ZScriptValuePools.EnsureMutableVecValue(in val));
    public bool CheckKey(ZScriptValue key) => m_entries.ContainsKey(NormalizeKey(key));
    public void Remove(ZScriptValue key) => m_entries.Remove(NormalizeKey(key));
    public void Clear() => m_entries.Clear();

    public ZScriptValue Get(ZScriptValue key)
    {
        object norm = NormalizeKey(key);
        if (m_entries.TryGetValue(norm, out var pair))
            return pair.Val;
        var def = ZScriptArray.DefaultValueFor(ValueType);
        m_entries[norm] = (key, def);
        return def;
    }

    public ZScriptValue GetIfExists(ZScriptValue key) =>
        m_entries.TryGetValue(NormalizeKey(key), out var pair) ? pair.Val : ZScriptArray.DefaultValueFor(ValueType);

    public bool TryGetIfExists(ZScriptValue key, out ZScriptValue val)
    {
        if (m_entries.TryGetValue(NormalizeKey(key), out var pair))
        {
            val = pair.Val;
            return true;
        }
        val = ZScriptArray.DefaultValueFor(ValueType);
        return false;
    }

    public void CopyFrom(ZScriptMap other)
    {
        if (ReferenceEquals(this, other)) return;
        m_entries.Clear();
        foreach (var kv in other.m_entries)
            m_entries[kv.Key] = kv.Value;
    }

    public void MoveFrom(ZScriptMap other)
    {
        if (ReferenceEquals(this, other)) return;
        m_entries.Clear();
        foreach (var kv in other.m_entries)
            m_entries[kv.Key] = kv.Value;
        other.m_entries.Clear();
    }
}

public sealed class ZScriptMapIterator
{
    private readonly List<(ZScriptValue Key, ZScriptValue Val)> m_snapshot = [];
    private int m_index = -1;

    public void Init(ZScriptMap map)
    {
        m_snapshot.Clear();
        foreach (var entry in map.Entries)
            m_snapshot.Add(entry);
        m_index = -1;
    }

    public bool Next()
    {
        m_index++;
        return m_index < m_snapshot.Count;
    }

    public ZScriptValue GetKey() => (uint)m_index < (uint)m_snapshot.Count ? m_snapshot[m_index].Key : ZScriptValue.Null;
    public ZScriptValue GetValue() => (uint)m_index < (uint)m_snapshot.Count ? m_snapshot[m_index].Val : ZScriptValue.Null;
}

public sealed record ZScriptFixedArraySpec(ZScriptType ElementType, int Length, int[]? Dimensions = null);

/// <summary>
/// ZScript Color parser/packer (0xAARRGGBB). Supports "RR GG BB", "#RRGGBB", "RRGGBB", and standard Doom/X11 names.
/// </summary>
public static class ZScriptColor
{
    public static uint Pack(int a, int r, int g, int b) =>
        ((uint)(a & 0xFF) << 24) | ((uint)(r & 0xFF) << 16) | ((uint)(g & 0xFF) << 8) | (uint)(b & 0xFF);

    public static uint PackRgb(int r, int g, int b) => Pack(255, r, g, b);

    public static uint Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return 0xFF000000u;

        string s = text.Trim();
        if (s.StartsWith('#'))
            s = s[1..];

        // Space-separated hex triplets: "9b 5b 13" or "FF 00 00"
        string[] parts = s.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 3 &&
            int.TryParse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int r) &&
            int.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int g) &&
            int.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int b))
        {
            return PackRgb(r, g, b);
        }

        if (parts.Length == 4 &&
            int.TryParse(parts[0], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int a4) &&
            int.TryParse(parts[1], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int r4) &&
            int.TryParse(parts[2], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int g4) &&
            int.TryParse(parts[3], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int b4))
        {
            return Pack(a4, r4, g4, b4);
        }

        if (s.Length == 6 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
            return 0xFF000000u | rgb;

        if (s.Length == 8 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint argb))
            return argb;

        return s.ToLowerInvariant() switch
        {
            "white" => 0xFFFFFFFFu,
            "black" => 0xFF000000u,
            "red" => 0xFFFF0000u,
            "darkred" => 0xFF8B0000u,
            "green" => 0xFF00FF00u,
            "darkgreen" => 0xFF006400u,
            "blue" => 0xFF0000FFu,
            "yellow" => 0xFFFFFF00u,
            "gold" => 0xFFFFD700u,
            "orange" => 0xFFFFA500u,
            "cyan" => 0xFF00FFFFu,
            "purple" => 0xFF800080u,
            "gray" or "grey" => 0xFF808080u,
            _ => 0xFFFFFFFFu
        };
    }
}

/// <summary>
/// Backing object for ZScript's Shape2DTransform (2D affine matrix applied to Shape2D vertices).
/// </summary>
public sealed class ZScriptShape2DTransform
{
    // 2x3 affine matrix: [M00 M01 M02; M10 M11 M12]
    public double M00 { get; set; } = 1.0;
    public double M01 { get; set; }
    public double M02 { get; set; }
    public double M10 { get; set; }
    public double M11 { get; set; } = 1.0;
    public double M12 { get; set; }

    public void Clear()
    {
        M00 = 1.0; M01 = 0.0; M02 = 0.0;
        M10 = 0.0; M11 = 1.0; M12 = 0.0;
    }

    public void Scale(double sx, double sy)
    {
        M00 *= sx; M01 *= sx; M02 *= sx;
        M10 *= sy; M11 *= sy; M12 *= sy;
    }

    public void Rotate(double angleDegrees)
    {
        double rad = angleDegrees * ZScriptMath.DegToRad;
        double c = Math.Cos(rad), s = Math.Sin(rad);
        double n00 = c * M00 - s * M10;
        double n01 = c * M01 - s * M11;
        double n02 = c * M02 - s * M12;
        double n10 = s * M00 + c * M10;
        double n11 = s * M01 + c * M11;
        double n12 = s * M02 + c * M12;
        M00 = n00; M01 = n01; M02 = n02;
        M10 = n10; M11 = n11; M12 = n12;
    }

    public void Translate(double tx, double ty)
    {
        M02 += tx;
        M12 += ty;
    }

    public (double X, double Y) TransformPoint(double x, double y) =>
        (M00 * x + M01 * y + M02, M10 * x + M11 * y + M12);
}

/// <summary>
/// Backing object for ZScript's Shape2D (Screen.DrawShape).
/// </summary>
public sealed class ZScriptShape2D
{
    public const int ClearVerts = 1;
    public const int ClearCoords = 2;
    public const int ClearIndices = 4;

    public List<(double X, double Y)> Vertices { get; } = [];
    public List<(double U, double V)> Coords { get; } = [];
    public List<(int A, int B, int C)> Triangles { get; } = [];
    public ZScriptShape2DTransform? Transform { get; set; }

    public void Clear(int flags = ClearVerts | ClearCoords | ClearIndices)
    {
        if ((flags & ClearVerts) != 0) Vertices.Clear();
        if ((flags & ClearCoords) != 0) Coords.Clear();
        if ((flags & ClearIndices) != 0) Triangles.Clear();
    }
}
