using System;
using System.Collections.Generic;
using Helion.Maps.Specials.ZDoom;
using Helion.ZScript.Compiler.Ast;
using Helion.ZScript.Runtime;

namespace Helion.ZScript.Compiler;

/// <summary>
/// Compiles a single ZScript method or anonymous state block AST into 3-address VM register bytecode.
/// Enforces UZDoom's play/ui/clearscope scope barrier during compilation.
/// </summary>
internal sealed class ZScriptBytecodeEmitter
{
    private readonly record struct ExprResult(ZScriptType Type, byte Reg, bool IsFreshValue = false)
    {
        public ZScriptRegKind RegKind => Type.RegKind;
    }

    private sealed class LocalVar(string name, ZScriptType type, byte reg)
    {
        public string Name { get; } = name;
        public ZScriptType Type { get; } = type;
        public byte Reg { get; } = reg;
    }

    private sealed class LoopContext
    {
        public bool IsSwitch;
        public readonly List<int> BreakPatches = [];
        public readonly List<int> ContinuePatches = [];
    }

    private sealed class ScopeFrame(int pinD, int pinF, int pinS, int pinA)
    {
        public readonly Dictionary<string, LocalVar> Vars = new(StringComparer.OrdinalIgnoreCase);
        public readonly int SavedPinD = pinD;
        public readonly int SavedPinF = pinF;
        public readonly int SavedPinS = pinS;
        public readonly int SavedPinA = pinA;
    }

    private readonly record struct TempMark(int D, int F, int S, int A);

    private static readonly ZScriptQuat DefaultIdentityQuat = new(0, 0, 0, 1);

    private static readonly ZScriptClass StatePseudoClass = new("State", isStruct: true);
    private static readonly ZScriptFieldInfo StateSpriteField = new("sprite", ZScriptType.Int, ZScriptModifiers.Native | ZScriptModifiers.ReadOnly, ZScriptScope.Data, StatePseudoClass)
        { FastKind = ZScriptNativeFieldFastKind.StateSprite };
    private static readonly ZScriptFieldInfo StateFrameField = new("frame", ZScriptType.Int, ZScriptModifiers.Native | ZScriptModifiers.ReadOnly, ZScriptScope.Data, StatePseudoClass)
        { FastKind = ZScriptNativeFieldFastKind.StateFrame };
    private static readonly ZScriptFieldInfo StateTicsField = new("tics", ZScriptType.Int, ZScriptModifiers.Native | ZScriptModifiers.ReadOnly, ZScriptScope.Data, StatePseudoClass)
        { FastKind = ZScriptNativeFieldFastKind.StateTics };
    private static readonly ZScriptFieldInfo StateNextStateField = new("NextState", ZScriptType.State, ZScriptModifiers.Native | ZScriptModifiers.ReadOnly, ZScriptScope.Data, StatePseudoClass)
        { FastKind = ZScriptNativeFieldFastKind.StateNextState };

    private static readonly ZScriptClass ActorPseudoClass = new("Actor");
    private static readonly ZScriptFieldInfo ActorPosXField = new("pos.x", ZScriptType.Double, ZScriptModifiers.Native, ZScriptScope.Play, ActorPseudoClass)
        { FastKind = ZScriptNativeFieldFastKind.ActorPosX };
    private static readonly ZScriptFieldInfo ActorPosYField = new("pos.y", ZScriptType.Double, ZScriptModifiers.Native, ZScriptScope.Play, ActorPseudoClass)
        { FastKind = ZScriptNativeFieldFastKind.ActorPosY };
    private static readonly ZScriptFieldInfo ActorPosZField = new("pos.z", ZScriptType.Double, ZScriptModifiers.Native, ZScriptScope.Play, ActorPseudoClass)
        { FastKind = ZScriptNativeFieldFastKind.ActorPosZ };
    private static readonly ZScriptFieldInfo ActorVelXField = new("vel.x", ZScriptType.Double, ZScriptModifiers.Native, ZScriptScope.Play, ActorPseudoClass)
        { FastKind = ZScriptNativeFieldFastKind.ActorVelX };
    private static readonly ZScriptFieldInfo ActorVelYField = new("vel.y", ZScriptType.Double, ZScriptModifiers.Native, ZScriptScope.Play, ActorPseudoClass)
        { FastKind = ZScriptNativeFieldFastKind.ActorVelY };
    private static readonly ZScriptFieldInfo ActorVelZField = new("vel.z", ZScriptType.Double, ZScriptModifiers.Native, ZScriptScope.Play, ActorPseudoClass)
        { FastKind = ZScriptNativeFieldFastKind.ActorVelZ };
    private static readonly ZScriptFieldInfo ActorScaleXField = new("scale.x", ZScriptType.Double, ZScriptModifiers.Native, ZScriptScope.Play, ActorPseudoClass)
        { FastKind = ZScriptNativeFieldFastKind.ActorScaleX };
    private static readonly ZScriptFieldInfo ActorScaleYField = new("scale.y", ZScriptType.Double, ZScriptModifiers.Native, ZScriptScope.Play, ActorPseudoClass)
        { FastKind = ZScriptNativeFieldFastKind.ActorScaleY };
    private static readonly ZScriptMethodInfo ActorSetOriginOffsetMethod = CreateActorSetOriginOffsetMethod();

    private static ZScriptMethodInfo CreateActorSetOriginOffsetMethod()
    {
        var m = new ZScriptMethodInfo("__SetOriginOffset", ActorPseudoClass, [ZScriptType.Void], ZScriptModifiers.Native, ZScriptScope.Play)
        {
            FastKind = ZScriptNativeMethodFastKind.ActorSetOriginOffset,
            IsTickQuiescencePure = true,
            NativeImpl = (_, _, _, _, out rc) => { rc = 0; }
        };
        m.Parameters.Add(new("dx", ZScriptType.Double, ZScriptModifiers.None, null));
        m.Parameters.Add(new("dy", ZScriptType.Double, ZScriptModifiers.None, null));
        m.Parameters.Add(new("dz", ZScriptType.Double, ZScriptModifiers.None, null));
        m.Parameters.Add(new("moving", ZScriptType.Bool, ZScriptModifiers.None, ZScriptValue.FromBool(false)));
        return m;
    }

    private static bool TryGetActorVectorComponentField(string vecName, string compName, out ZScriptFieldInfo scalarField)
    {
        if (compName.Length == 1)
        {
            char c = char.ToLowerInvariant(compName[0]);
            if (vecName.Equals("pos", StringComparison.OrdinalIgnoreCase))
            {
                scalarField = c switch { 'x' => ActorPosXField, 'y' => ActorPosYField, 'z' => ActorPosZField, _ => null! };
                return scalarField != null;
            }
            if (vecName.Equals("vel", StringComparison.OrdinalIgnoreCase))
            {
                scalarField = c switch { 'x' => ActorVelXField, 'y' => ActorVelYField, 'z' => ActorVelZField, _ => null! };
                return scalarField != null;
            }
            if (vecName.Equals("scale", StringComparison.OrdinalIgnoreCase))
            {
                scalarField = c switch { 'x' => ActorScaleXField, 'y' => ActorScaleYField, _ => null! };
                return scalarField != null;
            }
        }
        scalarField = null!;
        return false;
    }

    private static readonly HashSet<string> PureIntrinsicCalls = new(StringComparer.OrdinalIgnoreCase)
    {
        "abs", "min", "max", "clamp", "sin", "cos", "tan", "asin", "acos", "atan", "atan2",
        "sqrt", "floor", "ceil", "round", "fract", "log", "log10", "exp", "sinh", "cosh", "tanh",
        "deltaangle", "normalize180", "vectorangle", "angletovector", "rotatevector"
    };

    private static readonly HashSet<string> PureStaticNativeMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        "Normalize180", "DeltaAngle", "AngleToVector", "RotateVector", "VectorAngle",
        "FindCVar", "GetSpriteIndex", "GetDefaultByType"
    };

    private static readonly HashSet<string> PureLocalInstanceMethods = new(StringComparer.OrdinalIgnoreCase)
    {
        // Pure read-only / math / string / vector / sector query helpers
        "GetClassName", "GetClass", "GetParentClass", "IsFrozen", "InStateSequence", "ResolveState", "FindState",
        "PitchTo", "AngleTo", "Distance2D", "Distance3D", "Vec2To", "Vec3To",
        "FindInventory", "CountInv", "CheckInventory",
        "GetBool", "GetInt", "GetFloat", "GetString",
        "NextLowestFloorAt", "NextHighestCeilingAt", "FloorZAt", "CeilingZAt", "ZAtPoint", "PointOnSide",
        "Length", "LengthSquared", "Unit",
        "Left", "Right", "Mid", "IndexOf", "LastIndexOf", "ToUpper", "ToLower", "CompareNoCase",
        // Local-entity orientation & visual setters (tracked against owner snapshot at runtime)
        "A_SetAngle", "A_SetPitch", "A_SetRoll", "A_SetScale"
    };

    private readonly List<(ZScriptType Type, byte Reg)> m_outParamLocals = [];

    private readonly ZScriptCompiledProgram m_program;
    private readonly ZScriptClass m_class;
    private readonly ZScriptMethodInfo m_method;
    private readonly ZScriptCompiler m_compiler;

    private readonly List<VmInstruction> m_code = [];
    private readonly List<int> m_lines = [];
    private readonly List<long> m_intConsts = [];
    private readonly List<double> m_floatConsts = [];
    private readonly List<string> m_stringConsts = [];
    private readonly List<object?> m_refConsts = [];

    private readonly Dictionary<long, ushort> m_intConstMap = [];
    private readonly Dictionary<double, ushort> m_floatConstMap = [];
    private readonly Dictionary<string, ushort> m_stringConstMap = new(StringComparer.Ordinal);
    private readonly Dictionary<object, ushort> m_refConstMap = new(ReferenceEqualityComparer.Instance);
    private int m_nullRefConstIdx = -1;

    private readonly Stack<ScopeFrame> m_scopes = new();
    private readonly Stack<LoopContext> m_loops = new();

    private int m_pinnedRegD, m_pinnedRegF, m_pinnedRegS, m_pinnedRegA;
    private int m_nextRegD, m_nextRegF, m_nextRegS, m_nextRegA;
    private int m_maxRegD, m_maxRegF, m_maxRegS, m_maxRegA;
    private int m_maxPinnedD, m_maxPinnedF, m_maxPinnedS, m_maxPinnedA;
    private bool m_reportedRegOverflow;
    private bool m_reportedRefConstOverflow;

    private byte m_selfRegA;
    private byte m_invokerRegA;

    public ZScriptBytecodeEmitter(ZScriptCompiledProgram program, ZScriptClass cls, ZScriptMethodInfo method, ZScriptCompiler compiler)
    {
        m_program = program;
        m_class = cls;
        m_method = method;
        m_compiler = compiler;
    }

    public VmFunction EmitMethod(ZScriptBlockStmt body)
    {
        var fn = new VmFunction($"{m_class.Name}.{m_method.Name}", body.Location)
        {
            HasSelf = !m_method.IsStatic,
            ReturnCount = m_method.ReturnTypes.Count == 1 && m_method.ReturnTypes[0].Kind == ZScriptTypeKind.Void ? 0 : m_method.ReturnTypes.Count
        };

        PushScope();

        if (!m_method.IsStatic)
        {
            m_selfRegA = AllocLocalReg(ZScriptRegKind.Ref);
            fn.SelfRegA = m_selfRegA;
            DeclareLocal("self", ZScriptType.ForClass(m_class), m_selfRegA);

            if (m_method.IsAction)
            {
                m_invokerRegA = AllocLocalReg(ZScriptRegKind.Ref);
                fn.InvokerRegA = m_invokerRegA;
                fn.HasInvoker = true;
                DeclareLocal("invoker", ZScriptType.ForClass(m_class), m_invokerRegA);
            }
            else
            {
                m_invokerRegA = m_selfRegA;
                DeclareLocal("invoker", ZScriptType.ForClass(m_class), m_selfRegA);
            }
        }

        m_outParamLocals.Clear();
        var paramBindings = new (ZScriptRegKind, byte)[m_method.Parameters.Count];
        for (int i = 0; i < m_method.Parameters.Count; i++)
        {
            var p = m_method.Parameters[i];
            var rk = p.Type.RegKind == ZScriptRegKind.None ? ZScriptRegKind.Int : p.Type.RegKind;
            byte reg = AllocLocalReg(rk);
            paramBindings[i] = (rk, reg);
            if (!string.IsNullOrEmpty(p.Name))
                DeclareLocal(p.Name, p.Type, reg);
            if (p.IsOut)
                m_outParamLocals.Add((p.Type, reg));
        }
        fn.ParamBindings = paramBindings;

        EmitStatement(body);

        // Ensure function terminates cleanly with Ret (writing back any out params)
        if (m_code.Count == 0 || m_code[^1].Op != VmOpcode.Ret)
        {
            int retCount = EmitOutParamWrites(0, body.Location.Line);
            Emit(new VmInstruction(VmOpcode.Ret, (byte)retCount), body.Location.Line);
        }

        PopScope();

        OptimizeMethodBytecode();

        fn.Code = [.. m_code];
        fn.LineNumbers = [.. m_lines];
        fn.IntConsts = [.. m_intConsts];
        fn.FloatConsts = [.. m_floatConsts];
        fn.StringConsts = [.. m_stringConsts];
        fn.RefConsts = [.. m_refConsts];
        fn.NumRegD = m_maxRegD;
        fn.NumRegF = m_maxRegF;
        fn.NumRegS = m_maxRegS;
        fn.NumRegA = m_maxRegA;
        fn.NumLocalD = m_maxPinnedD;
        fn.NumLocalF = m_maxPinnedF;
        fn.NumLocalS = m_maxPinnedS;
        fn.NumLocalA = m_maxPinnedA;
        return fn;
    }

    /// <summary>
    /// Emits a single state-frame action call (e.g. <c>TNT1 A 0 DoSpawnLogic();</c>),
    /// preserving its return value whenever the invoked action returns a ZScript <c>State</c>
    /// so GZDoom state-jump helpers execute their jump instead of silently falling through.
    /// </summary>
    public VmFunction EmitStateActionCall(ZScriptExpr actionCall)
    {
        var fn = new VmFunction($"{m_class.Name}.{m_method.Name}", actionCall.Location)
        {
            HasSelf = !m_method.IsStatic,
            ReturnCount = 0
        };

        PushScope();

        if (!m_method.IsStatic)
        {
            m_selfRegA = AllocLocalReg(ZScriptRegKind.Ref);
            fn.SelfRegA = m_selfRegA;
            DeclareLocal("self", ZScriptType.ForClass(m_class), m_selfRegA);

            if (m_method.IsAction)
            {
                m_invokerRegA = AllocLocalReg(ZScriptRegKind.Ref);
                fn.InvokerRegA = m_invokerRegA;
                fn.HasInvoker = true;
                DeclareLocal("invoker", ZScriptType.ForClass(m_class), m_invokerRegA);
            }
            else
            {
                m_invokerRegA = m_selfRegA;
                DeclareLocal("invoker", ZScriptType.ForClass(m_class), m_selfRegA);
            }
        }

        m_outParamLocals.Clear();
        fn.ParamBindings = [];

        int line = actionCall.Location.Line;
        var res = EmitExpr(actionCall);
        if (res.Type.Kind == ZScriptTypeKind.State)
        {
            fn.ReturnCount = 1;
            EmitSetRet(ZScriptRegKind.Ref, 0, res.Reg, line);
            Emit(new VmInstruction(VmOpcode.Ret, 1), line);
        }
        else
        {
            Emit(new VmInstruction(VmOpcode.Ret, 0), line);
        }

        PopScope();

        OptimizeMethodBytecode();

        fn.Code = [.. m_code];
        fn.LineNumbers = [.. m_lines];
        fn.IntConsts = [.. m_intConsts];
        fn.FloatConsts = [.. m_floatConsts];
        fn.StringConsts = [.. m_stringConsts];
        fn.RefConsts = [.. m_refConsts];
        fn.NumRegD = m_maxRegD;
        fn.NumRegF = m_maxRegF;
        fn.NumRegS = m_maxRegS;
        fn.NumRegA = m_maxRegA;
        fn.NumLocalD = m_maxPinnedD;
        fn.NumLocalF = m_maxPinnedF;
        fn.NumLocalS = m_maxPinnedS;
        fn.NumLocalA = m_maxPinnedA;
        return fn;
    }

    // =========================================================================
    // Statements
    // =========================================================================

    private void EmitStatement(ZScriptStmt stmt)
    {
        switch (stmt)
        {
            case ZScriptEmptyStmt:
                break;

            case ZScriptBlockStmt block:
                PushScope();
                foreach (var s in block.Statements)
                    EmitStatement(s);
                PopScope();
                break;

            case ZScriptExprStmt exprStmt:
                if (exprStmt.Expression is BinaryExpr compBin && TryEmitActorVectorCompoundStmt(compBin))
                {
                    // Emitted directly as zero-allocation scalar native field ops
                }
                else if (exprStmt.Expression is IdentifierExpr bareStmtId &&
                    FindLocal(bareStmtId.Name) == null &&
                    m_class.FindField(bareStmtId.Name) == null &&
                    !m_class.TryFindConstant(bareStmtId.Name, out _) &&
                    !m_program.GlobalConstants.ContainsKey(bareStmtId.Name) &&
                    (m_class.FindMethod(bareStmtId.Name) ?? m_program.FindClass("Object")?.FindMethod(bareStmtId.Name)) != null)
                {
                    EmitCallReturningTypes(new CallExpr(bareStmtId.Location, bareStmtId, []));
                }
                else
                {
                    EmitExpr(exprStmt.Expression);
                }
                ResetTemps();
                break;

            case ZScriptVarDeclStmt decl:
                EmitVarDecl(decl);
                ResetTemps();
                break;

            case ZScriptMultiVarDeclStmt multiDecl:
                EmitMultiVarDecl(multiDecl);
                ResetTemps();
                break;

            case ZScriptIfStmt ifStmt:
                EmitIf(ifStmt);
                ResetTemps();
                break;

            case ZScriptWhileStmt whileStmt:
                EmitWhile(whileStmt);
                ResetTemps();
                break;

            case ZScriptDoWhileStmt doStmt:
                EmitDoWhile(doStmt);
                ResetTemps();
                break;

            case ZScriptForStmt forStmt:
                EmitFor(forStmt);
                ResetTemps();
                break;

            case ZScriptForEachStmt forEachStmt:
                EmitForEach(forEachStmt);
                ResetTemps();
                break;

            case ZScriptSwitchStmt switchStmt:
                EmitSwitch(switchStmt);
                ResetTemps();
                break;

            case ZScriptReturnStmt retStmt:
                EmitReturn(retStmt);
                ResetTemps();
                break;

            case ZScriptBreakStmt brk:
                if (m_loops.Count > 0)
                    m_loops.Peek().BreakPatches.Add(Emit(VmInstruction.WithS24(VmOpcode.Jmp, 0), brk.Location.Line));
                break;

            case ZScriptContinueStmt cont:
                foreach (var lc in m_loops)
                {
                    if (!lc.IsSwitch)
                    {
                        lc.ContinuePatches.Add(Emit(VmInstruction.WithS24(VmOpcode.Jmp, 0), cont.Location.Line));
                        break;
                    }
                }
                break;
        }
    }

    private void EmitVarDecl(ZScriptVarDeclStmt decl)
    {
        var explicitType = decl.Type != null ? m_compiler.ResolveType(decl.Type, m_class) : null;
        foreach (var item in decl.Variables)
        {
            int line = item.Location.Line;

            // `static const` local arrays/scalars evaluated once at compile time
            if (decl.IsStaticConst && item.Initializer != null)
            {
                if (item.ArrayDimensions.Count > 0 || item.Initializer is ArrayInitializerExpr)
                {
                    var elemType = explicitType ?? ZScriptType.Int;
                    var arr = BuildConstArray(elemType, item.Initializer);
                    byte reg = AllocLocalReg(ZScriptRegKind.Ref);
                    Emit(VmInstruction.WithU16(VmOpcode.LoadRefConst, reg, AddRefConst(arr)), line);
                    DeclareLocal(item.Name, ZScriptType.ForArray(elemType), reg);
                    ResetTemps();
                    continue;
                }
                var constVal = m_compiler.EvaluateConstExpr(item.Initializer, m_class);
                var varType = explicitType ?? InferConstType(constVal);
                if (varType.Kind == ZScriptTypeKind.Color && constVal.Kind == ZScriptRegKind.String)
                    constVal = ZScriptValue.FromInt(ZScriptColor.Parse(constVal.StringVal));
                var constRes = EmitConstValue(constVal, line);
                var coerced = Coerce(constRes, varType, line);
                byte scalarReg = AllocLocalReg(varType.RegKind);
                EmitMove(varType.RegKind, scalarReg, coerced.Reg, line);
                DeclareLocal(item.Name, varType, scalarReg);
                ResetTemps();
                continue;
            }

            if (item.ArrayDimensions.Count > 0)
            {
                var elemType = explicitType ?? ZScriptType.Int;
                int[] dims = new int[item.ArrayDimensions.Count];
                for (int d = 0; d < dims.Length; d++)
                    dims[d] = Math.Max(0, m_compiler.EvaluateConstExpr(item.ArrayDimensions[d], m_class).AsInt());

                if (dims[0] == 0 && item.Initializer is ArrayInitializerExpr init0)
                    dims[0] = Math.Max(1, init0.Elements.Count);
                for (int d = 0; d < dims.Length; d++)
                    if (dims[d] <= 0) dims[d] = 1;

                var arrType = elemType;
                for (int d = dims.Length - 1; d >= 0; d--)
                    arrType = ZScriptType.ForArray(arrType);

                byte arrReg = AllocLocalReg(ZScriptRegKind.Ref);
                var spec = dims.Length > 1
                    ? new ZScriptFixedArraySpec(elemType, dims[0], dims)
                    : new ZScriptFixedArraySpec(elemType, dims[0]);
                Emit(VmInstruction.WithU16(VmOpcode.NewObj, arrReg, AddRefConst(spec)), line);

                if (item.Initializer is ArrayInitializerExpr arrInit)
                    EmitArrayInitializerPopulate(arrReg, arrType, arrInit, line);

                DeclareLocal(item.Name, arrType, arrReg);
                ResetTemps();
                continue;
            }

            if (item.Initializer != null)
            {
                var initRes = EmitExpr(item.Initializer);
                var varType = explicitType ?? initRes.Type;
                if (varType.Kind == ZScriptTypeKind.Void) varType = ZScriptType.Int;
                var converted = Coerce(initRes, varType, line);
                byte reg = AllocLocalReg(varType.RegKind);
                if (NeedsValueClone(varType) && !converted.IsFreshValue)
                    Emit(new VmInstruction(VmOpcode.VecClone, reg, converted.Reg), line);
                else
                    EmitMove(varType.RegKind, reg, converted.Reg, line);
                DeclareLocal(item.Name, varType, reg);
                ResetTemps();
            }
            else
            {
                var varType = explicitType ?? ZScriptType.Int;
                byte reg = AllocLocalReg(varType.RegKind);
                EmitDefaultInit(varType, reg, line);
                DeclareLocal(item.Name, varType, reg);
                ResetTemps();
            }
        }
    }

    private ZScriptArray BuildConstArray(ZScriptType elemType, ZScriptExpr expr)
    {
        var arr = new ZScriptArray(elemType) { IsConst = true };
        if (expr is ArrayInitializerExpr init)
        {
            foreach (var elem in init.Elements)
            {
                if (elem is ArrayInitializerExpr nested)
                {
                    arr.Push(ZScriptValue.FromRef(BuildConstArray(elemType, nested)));
                }
                else
                {
                    var v = m_compiler.EvaluateConstExpr(elem, m_class);
                    if (elemType.Kind == ZScriptTypeKind.Color && v.Kind == ZScriptRegKind.String)
                        v = ZScriptValue.FromInt(ZScriptColor.Parse(v.StringVal));
                    else if (elemType.Kind == ZScriptTypeKind.ClassRef && v.Kind == ZScriptRegKind.String &&
                             !string.IsNullOrEmpty(v.StringVal) && m_program.FindClass(v.StringVal) is { } resolvedCls)
                        v = ZScriptValue.FromRef(resolvedCls);
                    arr.Push(v);
                }
            }
        }
        return arr;
    }

    private static ZScriptType InferConstType(in ZScriptValue val) => val.Kind switch
    {
        ZScriptRegKind.Float => ZScriptType.Double,
        ZScriptRegKind.String => ZScriptType.String,
        ZScriptRegKind.Ref when val.RefVal is ZScriptVec2 => ZScriptType.Vector2,
        ZScriptRegKind.Ref when val.RefVal is ZScriptVec3 => ZScriptType.Vector3,
        ZScriptRegKind.Ref when val.RefVal is ZScriptVec4 => ZScriptType.Vector4,
        ZScriptRegKind.Ref when val.RefVal is ZScriptQuat => ZScriptType.Quat,
        _ => ZScriptType.Int
    };

    private void EmitArrayInitializerPopulate(byte arrReg, ZScriptType arrType, ArrayInitializerExpr init, int line)
    {
        var elemType = arrType.ElementType ?? ZScriptType.Int;
        for (int i = 0; i < init.Elements.Count; i++)
        {
            var mark = SaveTempMark();
            byte idxReg = AllocReg(ZScriptRegKind.Int);
            Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, idxReg, (short)i), line);
            if (init.Elements[i] is ArrayInitializerExpr nestedInit && elemType.Kind == ZScriptTypeKind.Array)
            {
                byte subReg = AllocReg(ZScriptRegKind.Ref);
                Emit(new VmInstruction(VmOpcode.ArrayGetA, subReg, arrReg, idxReg), line);
                EmitArrayInitializerPopulate(subReg, elemType, nestedInit, line);
            }
            else
            {
                var val = Coerce(EmitExpr(init.Elements[i]), elemType, line);
                byte srcReg = val.Reg;
                if (NeedsValueClone(elemType) && !val.IsFreshValue)
                {
                    srcReg = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.VecClone, srcReg, val.Reg), line);
                }
                var setOp = elemType.RegKind switch
                {
                    ZScriptRegKind.Int => VmOpcode.ArraySetD,
                    ZScriptRegKind.Float => VmOpcode.ArraySetF,
                    ZScriptRegKind.String => VmOpcode.ArraySetS,
                    _ => VmOpcode.ArraySetA
                };
                Emit(new VmInstruction(setOp, arrReg, idxReg, srcReg), line);
            }
            RestoreTempMark(mark);
        }
    }

    private void EmitMultiVarDecl(ZScriptMultiVarDeclStmt decl)
    {
        var callTypes = EmitCallReturningTypes(decl.Initializer);
        ResetTemps();
        for (int i = 0; i < decl.Names.Count; i++)
        {
            var t = i < callTypes.Count ? callTypes[i] : ZScriptType.Int;
            if (t.Kind == ZScriptTypeKind.Void) t = ZScriptType.Int;
            byte reg = AllocLocalReg(t.RegKind);
            EmitGetRet(t.RegKind, reg, (byte)i, decl.Location.Line);
            DeclareLocal(decl.Names[i], t, reg);
        }
    }

    private void EmitDefaultInit(ZScriptType type, byte reg, int line)
    {
        switch (type.Kind)
        {
            case ZScriptTypeKind.Array:
                Emit(VmInstruction.WithU16(VmOpcode.NewObj, reg, AddRefConst(type)), line);
                break;
            case ZScriptTypeKind.Map:
                Emit(VmInstruction.WithU16(VmOpcode.NewObj, reg, AddRefConst(type)), line);
                break;
            case ZScriptTypeKind.Vector2:
                Emit(VmInstruction.WithU16(VmOpcode.LoadRefConst, reg, AddRefConst(ZScriptVec2.SharedZero)), line);
                break;
            case ZScriptTypeKind.Vector3:
                Emit(VmInstruction.WithU16(VmOpcode.LoadRefConst, reg, AddRefConst(ZScriptVec3.SharedZero)), line);
                break;
            case ZScriptTypeKind.Vector4:
                Emit(VmInstruction.WithU16(VmOpcode.LoadRefConst, reg, AddRefConst(ZScriptVec4.SharedZero)), line);
                break;
            case ZScriptTypeKind.Quat:
                Emit(VmInstruction.WithU16(VmOpcode.LoadRefConst, reg, AddRefConst(DefaultIdentityQuat)), line);
                Emit(new VmInstruction(VmOpcode.VecClone, reg, reg), line);
                break;
            case ZScriptTypeKind.Struct when type.ClassDef != null:
                Emit(VmInstruction.WithU16(VmOpcode.NewObj, reg, AddRefConst(type.ClassDef)), line);
                break;
            default:
                if (type.RegKind == ZScriptRegKind.Int)
                    Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, reg, 0), line);
                else if (type.RegKind == ZScriptRegKind.Float)
                    Emit(VmInstruction.WithU16(VmOpcode.LoadFloatConst, reg, AddFloatConst(0.0)), line);
                else if (type.RegKind == ZScriptRegKind.String)
                    Emit(VmInstruction.WithU16(VmOpcode.LoadStringConst, reg, AddStringConst(string.Empty)), line);
                else
                    Emit(new VmInstruction(VmOpcode.LoadNull, reg), line);
                break;
        }
    }

    private void EmitIf(ZScriptIfStmt stmt)
    {
        var cond = ToBool(EmitExpr(stmt.Condition), stmt.Condition.Location.Line);
        int jmpFalseIdx = Emit(VmInstruction.WithS16(VmOpcode.JmpIfFalse, cond.Reg, 0), stmt.Location.Line);
        ResetTemps();
        EmitStatement(stmt.ThenBranch);

        if (stmt.ElseBranch != null)
        {
            int jmpEndIdx = Emit(VmInstruction.WithS24(VmOpcode.Jmp, 0), stmt.Location.Line);
            PatchS16(jmpFalseIdx, m_code.Count - (jmpFalseIdx + 1));
            EmitStatement(stmt.ElseBranch);
            PatchS24(jmpEndIdx, m_code.Count - (jmpEndIdx + 1));
        }
        else
        {
            PatchS16(jmpFalseIdx, m_code.Count - (jmpFalseIdx + 1));
        }
    }

    private void EmitWhile(ZScriptWhileStmt stmt)
    {
        int line = stmt.Location.Line;
        if (TryMatchCountOnlyThinkerIteratorLoop(stmt, out var countIterLocal, out var countTokenLocal, out var countLocal, out var castTargetClass) &&
            countIterLocal!.Type.ClassDef is { } countIterCls &&
            countIterCls.FindMethod("__CountRemaining") is { } countRemainingMethod)
        {
            byte clsReg = AllocReg(ZScriptRegKind.Ref);
            if (castTargetClass != null)
                Emit(VmInstruction.WithU16(VmOpcode.LoadRefConst, clsReg, AddRefConst(castTargetClass)), line);
            else
                Emit(new VmInstruction(VmOpcode.LoadNull, clsReg), line);
            Emit(new VmInstruction(VmOpcode.PushParamA, clsReg), line);
            Emit(new VmInstruction(VmOpcode.CallStatic, AddRefConstByte(countRemainingMethod, line), 1, countIterLocal.Reg), line);
            byte deltaReg = AllocReg(ZScriptRegKind.Int);
            Emit(new VmInstruction(VmOpcode.GetRetD, deltaReg, 0), line);
            Emit(new VmInstruction(VmOpcode.AddI, countLocal!.Reg, countLocal.Reg, deltaReg), line);
            Emit(new VmInstruction(VmOpcode.LoadNull, countTokenLocal!.Reg), line);
            ResetTemps();
            return;
        }

        ZScriptMethodInfo? beginPure = null;
        ZScriptMethodInfo? endPure = null;
        byte pureIterReg = 0;

        if (TryMatchPureThinkerIteratorLoop(stmt, out var iterLocal) &&
            iterLocal!.Type.ClassDef is { } iterCls)
        {
            beginPure = iterCls.FindMethod("__BeginPurePass");
            endPure = iterCls.FindMethod("__EndPurePass");
            pureIterReg = iterLocal.Reg;
            if (beginPure != null && endPure != null)
            {
                Emit(new VmInstruction(VmOpcode.CallStatic, AddRefConstByte(beginPure, line), 0, pureIterReg), line);
                ResetTemps();
            }
            else
            {
                beginPure = null;
                endPure = null;
            }
        }

        var loop = new LoopContext();
        m_loops.Push(loop);

        int startPc = m_code.Count;
        var cond = ToBool(EmitExpr(stmt.Condition), stmt.Condition.Location.Line);
        var exitOp = stmt.InvertCondition ? VmOpcode.JmpIfTrue : VmOpcode.JmpIfFalse;
        int jmpExit = Emit(VmInstruction.WithS16(exitOp, cond.Reg, 0), line);
        ResetTemps();

        EmitStatement(stmt.Body);

        foreach (int cp in loop.ContinuePatches)
            PatchS24(cp, startPc - (cp + 1));

        Emit(VmInstruction.WithS24(VmOpcode.Jmp, startPc - (m_code.Count + 1)), line);
        PatchS16(jmpExit, m_code.Count - (jmpExit + 1));

        foreach (int bp in loop.BreakPatches)
            PatchS24(bp, m_code.Count - (bp + 1));

        m_loops.Pop();

        if (endPure != null)
        {
            Emit(new VmInstruction(VmOpcode.CallStatic, AddRefConstByte(endPure, line), 0, pureIterReg), line);
            ResetTemps();
        }
    }

    /// <summary>
    /// Conservatively proves whether a top-level <c>while</c> loop inside <c>Thinker.Tick()</c>
    /// iterating a <c>ThinkerIterator</c> is a pure per-token map (no outer variable mutations,
    /// no <c>self</c>/static field writes, no early <c>break</c>/<c>return</c>, and no global side effects),
    /// enabling O(Active) quiescence skipping for parked/settled entities.
    /// </summary>
    private bool TryMatchPureThinkerIteratorLoop(ZScriptWhileStmt stmt, out LocalVar? iterLocal)
    {
        iterLocal = null;
        if (stmt.InvertCondition || m_loops.Count > 0)
            return false;
        if (!m_class.IsThinker || !m_method.Name.Equals("Tick", StringComparison.OrdinalIgnoreCase))
            return false;

        if (!TryExtractThinkerIteratorCondition(stmt.Condition, out string iterName, out string tokenName))
            return false;

        var foundIter = FindLocal(iterName);
        if (foundIter?.Type.ClassDef == null ||
            !foundIter.Type.ClassDef.Name.Equals("ThinkerIterator", StringComparison.OrdinalIgnoreCase))
            return false;

        var allowedMutableLocals = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { tokenName };
        var visitedHelpers = new HashSet<ZScriptMethodInfo>(ReferenceEqualityComparer.Instance);
        if (!IsPurePerTokenStmt(stmt.Body, allowedMutableLocals, tokenName, allowContinue: true, visitedHelpers, m_class))
            return false;

        iterLocal = foundIter;
        return true;
    }

    private bool TryMatchCountOnlyThinkerIteratorLoop(
        ZScriptWhileStmt stmt,
        out LocalVar? iterLocal,
        out LocalVar? tokenLocal,
        out LocalVar? countLocal,
        out ZScriptClass? castTargetClass)
    {
        iterLocal = null;
        tokenLocal = null;
        countLocal = null;
        castTargetClass = null;

        if (stmt.InvertCondition)
            return false;

        if (!TryExtractThinkerIteratorCondition(stmt.Condition, out string iterName, out string tokenName, out string? castTypeName))
            return false;

        var foundIter = FindLocal(iterName);
        if (foundIter?.Type.ClassDef == null ||
            !foundIter.Type.ClassDef.Name.Equals("ThinkerIterator", StringComparison.OrdinalIgnoreCase))
            return false;

        var foundTok = FindLocal(tokenName);
        if (foundTok == null || foundTok.Type.RegKind != ZScriptRegKind.Ref)
            return false;

        ZScriptClass? resolvedCast = null;
        if (!string.IsNullOrEmpty(castTypeName))
        {
            resolvedCast = m_program.FindClass(castTypeName);
            if (resolvedCast == null)
                return false;
        }
        // If token local has a narrower class than cast (e.g. `Actor mo; while (mo = it.Next())`), use it too
        if (foundTok.Type.ClassDef is { } tokCls)
        {
            if (resolvedCast == null || tokCls.IsDescendantOf(resolvedCast))
                resolvedCast = tokCls;
        }

        // Unwrap single-statement block body
        ZScriptStmt body = stmt.Body;
        while (body is ZScriptBlockStmt blk)
        {
            ZScriptStmt? single = null;
            for (int i = 0; i < blk.Statements.Count; i++)
            {
                if (blk.Statements[i] is ZScriptEmptyStmt)
                    continue;
                if (single != null)
                    return false;
                single = blk.Statements[i];
            }
            if (single == null)
                return false;
            body = single;
        }

        if (body is not ZScriptExprStmt exprStmt)
            return false;

        string? countVarName = null;
        switch (exprStmt.Expression)
        {
            case UnaryExpr { Op: ZScriptUnaryOp.PostIncrement or ZScriptUnaryOp.PreIncrement, Operand: IdentifierExpr id }:
                countVarName = id.Name;
                break;
            case BinaryExpr { Op: ZScriptBinaryOp.AddAssign, Left: IdentifierExpr id, Right: IntLiteralExpr { Value: 1 } }:
                countVarName = id.Name;
                break;
            case BinaryExpr
            {
                Op: ZScriptBinaryOp.Assign,
                Left: IdentifierExpr lhsId,
                Right: BinaryExpr { Op: ZScriptBinaryOp.Add, Left: IdentifierExpr addL, Right: IntLiteralExpr { Value: 1 } }
            } when lhsId.Name.Equals(addL.Name, StringComparison.OrdinalIgnoreCase):
                countVarName = lhsId.Name;
                break;
            default:
                return false;
        }

        if (countVarName.Equals(iterName, StringComparison.OrdinalIgnoreCase) ||
            countVarName.Equals(tokenName, StringComparison.OrdinalIgnoreCase))
            return false;

        var foundCount = FindLocal(countVarName);
        if (foundCount == null || foundCount.Type.RegKind != ZScriptRegKind.Int)
            return false;

        iterLocal = foundIter;
        tokenLocal = foundTok;
        countLocal = foundCount;
        castTargetClass = resolvedCast;
        return true;
    }

    private static bool TryExtractThinkerIteratorCondition(ZScriptExpr cond, out string iterName, out string tokenName) =>
        TryExtractThinkerIteratorCondition(cond, out iterName, out tokenName, out _);

    private static bool TryExtractThinkerIteratorCondition(ZScriptExpr cond, out string iterName, out string tokenName, out string? castTypeName)
    {
        iterName = string.Empty;
        tokenName = string.Empty;
        castTypeName = null;

        ZScriptExpr inner = cond;
        if (cond is BinaryExpr cmp && cmp.Op == ZScriptBinaryOp.NotEqual)
        {
            if (cmp.Right is NullLiteralExpr)
                inner = cmp.Left;
            else if (cmp.Left is NullLiteralExpr)
                inner = cmp.Right;
            else
                return false;
        }

        if (inner is not BinaryExpr assign || assign.Op != ZScriptBinaryOp.Assign || assign.Left is not IdentifierExpr tokId)
            return false;

        ZScriptExpr rhs = assign.Right;
        if (rhs is CastExpr cast)
        {
            if (cast.TargetType is not NamedTypeRef namedCast)
                return false;
            castTypeName = namedCast.Name;
            rhs = cast.Operand;
        }
        else if (rhs is CallExpr castCall && castCall.Callee is IdentifierExpr castId && castCall.Arguments.Count == 1)
        {
            castTypeName = castId.Name;
            rhs = castCall.Arguments[0].Value;
        }

        if (rhs is CallExpr nextCall &&
            nextCall.Arguments.Count == 0 &&
            nextCall.Callee is MemberAccessExpr mem &&
            mem.MemberName.Equals("Next", StringComparison.OrdinalIgnoreCase) &&
            mem.Target is IdentifierExpr itId)
        {
            iterName = itId.Name;
            tokenName = tokId.Name;
            return true;
        }

        return false;
    }

    private bool IsPurePerTokenStmt(
        ZScriptStmt stmt,
        HashSet<string> mutableLocals,
        string? tokenVarName,
        bool allowContinue,
        HashSet<ZScriptMethodInfo> visitedHelpers,
        ZScriptClass currentClass)
    {
        switch (stmt)
        {
            case ZScriptEmptyStmt:
                return true;
            case ZScriptContinueStmt:
                return allowContinue;
            case ZScriptBreakStmt:
                return false;
            case ZScriptReturnStmt ret:
                if (allowContinue)
                    return false; // Disallow early return inside the loop body itself (allowed inside static helpers)
                foreach (var v in ret.Values)
                    if (!IsPurePerTokenExpr(v, mutableLocals, tokenVarName, visitedHelpers, currentClass))
                        return false;
                return true;
            case ZScriptBlockStmt block:
            {
                var scoped = new HashSet<string>(mutableLocals, StringComparer.OrdinalIgnoreCase);
                foreach (var s in block.Statements)
                    if (!IsPurePerTokenStmt(s, scoped, tokenVarName, allowContinue, visitedHelpers, currentClass))
                        return false;
                return true;
            }
            case ZScriptIfStmt ifs:
                return IsPurePerTokenExpr(ifs.Condition, mutableLocals, tokenVarName, visitedHelpers, currentClass) &&
                       IsPurePerTokenStmt(ifs.ThenBranch, mutableLocals, tokenVarName, allowContinue, visitedHelpers, currentClass) &&
                       (ifs.ElseBranch == null || IsPurePerTokenStmt(ifs.ElseBranch, mutableLocals, tokenVarName, allowContinue, visitedHelpers, currentClass));
            case ZScriptVarDeclStmt vdecl:
                foreach (var item in vdecl.Variables)
                {
                    if (item.Initializer != null && !IsPurePerTokenExpr(item.Initializer, mutableLocals, tokenVarName, visitedHelpers, currentClass))
                        return false;
                    mutableLocals.Add(item.Name);
                }
                return true;
            case ZScriptMultiVarDeclStmt mvdecl:
                if (!IsPurePerTokenExpr(mvdecl.Initializer, mutableLocals, tokenVarName, visitedHelpers, currentClass))
                    return false;
                foreach (var n in mvdecl.Names)
                    mutableLocals.Add(n);
                return true;
            case ZScriptExprStmt exprStmt:
                return IsPurePerTokenExpr(exprStmt.Expression, mutableLocals, tokenVarName, visitedHelpers, currentClass);
            default:
                return false;
        }
    }

    private bool IsPurePerTokenExpr(
        ZScriptExpr expr,
        HashSet<string> mutableLocals,
        string? tokenVarName,
        HashSet<ZScriptMethodInfo> visitedHelpers,
        ZScriptClass currentClass)
    {
        switch (expr)
        {
            case IntLiteralExpr or FloatLiteralExpr or StringLiteralExpr or NameLiteralExpr or BoolLiteralExpr or NullLiteralExpr or IdentifierExpr or DefaultExpr:
                return true;
            case MemberAccessExpr mem:
                return IsPurePerTokenExpr(mem.Target, mutableLocals, tokenVarName, visitedHelpers, currentClass);
            case ScopeAccessExpr:
                return true;
            case CastExpr cast:
                return IsPurePerTokenExpr(cast.Operand, mutableLocals, tokenVarName, visitedHelpers, currentClass);
            case IsExpr isExpr:
                return IsPurePerTokenExpr(isExpr.Operand, mutableLocals, tokenVarName, visitedHelpers, currentClass) &&
                       (isExpr.TargetExpr == null || IsPurePerTokenExpr(isExpr.TargetExpr, mutableLocals, tokenVarName, visitedHelpers, currentClass));
            case VectorLiteralExpr vec:
                foreach (var c in vec.Components)
                    if (!IsPurePerTokenExpr(c, mutableLocals, tokenVarName, visitedHelpers, currentClass))
                        return false;
                return true;
            case TernaryExpr tern:
                return IsPurePerTokenExpr(tern.Condition, mutableLocals, tokenVarName, visitedHelpers, currentClass) &&
                       IsPurePerTokenExpr(tern.ThenExpr, mutableLocals, tokenVarName, visitedHelpers, currentClass) &&
                       IsPurePerTokenExpr(tern.ElseExpr, mutableLocals, tokenVarName, visitedHelpers, currentClass);
            case UnaryExpr un:
                if (un.Op is ZScriptUnaryOp.PreIncrement or ZScriptUnaryOp.PreDecrement or ZScriptUnaryOp.PostIncrement or ZScriptUnaryOp.PostDecrement)
                    return IsAllowedPureAssignTarget(un.Operand, mutableLocals, tokenVarName);
                return IsPurePerTokenExpr(un.Operand, mutableLocals, tokenVarName, visitedHelpers, currentClass);
            case BinaryExpr bin:
                if (bin.Op >= ZScriptBinaryOp.Assign)
                {
                    if (!IsAllowedPureAssignTarget(bin.Left, mutableLocals, tokenVarName))
                        return false;
                }
                return IsPurePerTokenExpr(bin.Left, mutableLocals, tokenVarName, visitedHelpers, currentClass) &&
                       IsPurePerTokenExpr(bin.Right, mutableLocals, tokenVarName, visitedHelpers, currentClass);
            case MultiAssignExpr ma:
                foreach (var t in ma.Targets)
                    if (!IsAllowedPureAssignTarget(t, mutableLocals, tokenVarName))
                        return false;
                return IsPurePerTokenExpr(ma.Value, mutableLocals, tokenVarName, visitedHelpers, currentClass);
            case CallExpr call:
                return IsPurePerTokenCall(call, mutableLocals, tokenVarName, visitedHelpers, currentClass);
            default:
                return false;
        }
    }

    private static bool IsAllowedPureAssignTarget(ZScriptExpr target, HashSet<string> mutableLocals, string? tokenVarName)
    {
        if (target is IdentifierExpr id)
        {
            // Cannot reassign the iterator token variable itself inside the body, only inner locals
            if (tokenVarName != null && id.Name.Equals(tokenVarName, StringComparison.OrdinalIgnoreCase))
                return false;
            return mutableLocals.Contains(id.Name);
        }

        if (target is MemberAccessExpr mem)
        {
            ZScriptExpr root = mem.Target;
            while (root is MemberAccessExpr inner)
                root = inner.Target;
            return root is IdentifierExpr rootId && mutableLocals.Contains(rootId.Name);
        }

        return false;
    }

    private bool IsPurePerTokenCall(
        CallExpr call,
        HashSet<string> mutableLocals,
        string? tokenVarName,
        HashSet<ZScriptMethodInfo> visitedHelpers,
        ZScriptClass currentClass)
    {
        foreach (var arg in call.Arguments)
            if (!IsPurePerTokenExpr(arg.Value, mutableLocals, tokenVarName, visitedHelpers, currentClass))
                return false;

        if (call.Callee is IdentifierExpr id)
        {
            if (PureIntrinsicCalls.Contains(id.Name))
                return true;
            // Dynamic cast syntax: ClassName(expr)
            if (call.Arguments.Count == 1 && (currentClass.FindNestedStruct(id.Name) ?? m_program.FindClass(id.Name)) != null)
                return true;
            // Unqualified static helper method on the current class (or ancestor)
            if (currentClass.FindMethod(id.Name) is { IsStatic: true } ownHelper)
                return IsPureStaticHelperMethod(ownHelper, visitedHelpers);
            return false;
        }

        if (call.Callee is MemberAccessExpr mem)
        {
            // Static call: ClassName.Method(...)
            if (mem.Target is IdentifierExpr classId && m_program.FindClass(classId.Name) is { } targetCls)
            {
                if (targetCls.IsNative)
                    return PureStaticNativeMethods.Contains(mem.MemberName);

                var helperMethod = targetCls.FindMethod(mem.MemberName);
                if (helperMethod == null || !helperMethod.IsStatic)
                    return false;
                return IsPureStaticHelperMethod(helperMethod, visitedHelpers);
            }

            // Instance method call on a vector/string/local/token/actor/sector/cvar
            if (!IsPurePerTokenExpr(mem.Target, mutableLocals, tokenVarName, visitedHelpers, currentClass))
                return false;
            if (!PureLocalInstanceMethods.Contains(mem.MemberName))
                return false;

            // Orientation setters (A_SetAngle/A_SetPitch/A_SetRoll/A_SetScale) must target an inner local or parameter
            if (mem.MemberName.StartsWith("A_", StringComparison.OrdinalIgnoreCase))
            {
                ZScriptExpr root = mem.Target;
                while (root is MemberAccessExpr inner)
                    root = inner.Target;
                return root is IdentifierExpr rootId && mutableLocals.Contains(rootId.Name);
            }
            return true;
        }

        return false;
    }

    private bool IsPureStaticHelperMethod(ZScriptMethodInfo method, HashSet<ZScriptMethodInfo> visitedHelpers)
    {
        if (method.AstDecl?.Body == null)
            return false;
        if (!visitedHelpers.Add(method))
            return true; // Already being verified on the active recursion stack

        var paramLocals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in method.Parameters)
            paramLocals.Add(p.Name);

        return IsPurePerTokenStmt(method.AstDecl.Body, paramLocals, tokenVarName: null, allowContinue: false, visitedHelpers, method.Owner);
    }

    private void EmitDoWhile(ZScriptDoWhileStmt stmt)
    {
        var loop = new LoopContext();
        m_loops.Push(loop);

        int startPc = m_code.Count;
        EmitStatement(stmt.Body);

        int condPc = m_code.Count;
        foreach (int cp in loop.ContinuePatches)
            PatchS24(cp, condPc - (cp + 1));

        var cond = ToBool(EmitExpr(stmt.Condition), stmt.Condition.Location.Line);
        var contOp = stmt.InvertCondition ? VmOpcode.JmpIfFalse : VmOpcode.JmpIfTrue;
        Emit(VmInstruction.WithS16(contOp, cond.Reg, (short)(startPc - (m_code.Count + 1))), stmt.Location.Line);
        ResetTemps();

        foreach (int bp in loop.BreakPatches)
            PatchS24(bp, m_code.Count - (bp + 1));

        m_loops.Pop();
    }

    private void EmitFor(ZScriptForStmt stmt)
    {
        PushScope();
        var loop = new LoopContext();
        m_loops.Push(loop);

        if (stmt.Initializer != null)
            EmitStatement(stmt.Initializer);

        int condPc = m_code.Count;
        int jmpExit = -1;
        if (stmt.Condition != null)
        {
            var cond = ToBool(EmitExpr(stmt.Condition), stmt.Condition.Location.Line);
            jmpExit = Emit(VmInstruction.WithS16(VmOpcode.JmpIfFalse, cond.Reg, 0), stmt.Location.Line);
            ResetTemps();
        }

        EmitStatement(stmt.Body);

        int iterPc = m_code.Count;
        foreach (int cp in loop.ContinuePatches)
            PatchS24(cp, iterPc - (cp + 1));

        foreach (var it in stmt.Iterators)
        {
            EmitExpr(it);
            ResetTemps();
        }

        Emit(VmInstruction.WithS24(VmOpcode.Jmp, condPc - (m_code.Count + 1)), stmt.Location.Line);

        if (jmpExit >= 0)
            PatchS16(jmpExit, m_code.Count - (jmpExit + 1));

        foreach (int bp in loop.BreakPatches)
            PatchS24(bp, m_code.Count - (bp + 1));

        m_loops.Pop();
        PopScope();
    }

    private void EmitForEach(ZScriptForEachStmt stmt)
    {
        PushScope();
        var loop = new LoopContext();
        m_loops.Push(loop);

        int line = stmt.Location.Line;
        var colExpr = EmitExpr(stmt.Collection);
        byte colReg = AllocLocalReg(ZScriptRegKind.Ref);
        EmitMove(ZScriptRegKind.Ref, colReg, colExpr.Reg, line);
        ResetTemps();

        // Lower `foreach (k, v : map)` / `foreach (v : map)` over Map<K,V> via MapIterator
        if (colExpr.Type.Kind == ZScriptTypeKind.Map)
        {
            var keyType = colExpr.Type.KeyType ?? ZScriptType.String;
            var valType = colExpr.Type.ElementType ?? ZScriptType.Int;
            var miCls = m_program.FindClass("MapIterator");
            if (miCls != null)
            {
                byte iterReg = AllocLocalReg(ZScriptRegKind.Ref);
                Emit(VmInstruction.WithU16(VmOpcode.NewObj, iterReg, AddRefConst(miCls)), line);

                var initMethod = miCls.FindMethod("Init")!;
                var nextMethod = miCls.FindMethod("Next")!;
                var getKeyMethod = miCls.FindMethod("GetKey")!;
                var getValMethod = miCls.FindMethod("GetValue")!;

                Emit(new VmInstruction(VmOpcode.PushParamA, colReg), line);
                Emit(new VmInstruction(VmOpcode.CallStatic, AddRefConstByte(initMethod, line), 1, iterReg), line);

                byte valReg = AllocLocalReg(valType.RegKind);
                DeclareLocal(stmt.ValueVar, valType, valReg);
                byte keyReg = 0;
                if (stmt.KeyVar != null)
                {
                    keyReg = AllocLocalReg(keyType.RegKind);
                    DeclareLocal(stmt.KeyVar, keyType, keyReg);
                }

                int condPc = m_code.Count;
                Emit(new VmInstruction(VmOpcode.CallStatic, AddRefConstByte(nextMethod, line), 0, iterReg), line);
                byte hasNextReg = AllocReg(ZScriptRegKind.Int);
                Emit(new VmInstruction(VmOpcode.GetRetD, hasNextReg, 0), line);
                int jmpExit = Emit(VmInstruction.WithS16(VmOpcode.JmpIfFalse, hasNextReg, 0), line);
                ResetTemps();

                Emit(new VmInstruction(VmOpcode.CallStatic, AddRefConstByte(getValMethod, line), 0, iterReg), line);
                EmitGetRet(valType.RegKind, valReg, 0, line);
                if (stmt.KeyVar != null)
                {
                    Emit(new VmInstruction(VmOpcode.CallStatic, AddRefConstByte(getKeyMethod, line), 0, iterReg), line);
                    EmitGetRet(keyType.RegKind, keyReg, 0, line);
                }
                ResetTemps();

                EmitStatement(stmt.Body);

                int iterPc = m_code.Count;
                foreach (int cp in loop.ContinuePatches)
                    PatchS24(cp, iterPc - (cp + 1));

                Emit(VmInstruction.WithS24(VmOpcode.Jmp, condPc - (m_code.Count + 1)), line);
                PatchS16(jmpExit, m_code.Count - (jmpExit + 1));
                foreach (int bp in loop.BreakPatches)
                    PatchS24(bp, m_code.Count - (bp + 1));
            }
            m_loops.Pop();
            PopScope();
            return;
        }

        // Lower `foreach (v : arr)` / `foreach (i, v : arr)` over Array<T> into indexed loop
        var elemType = colExpr.Type.ElementType ?? ZScriptType.Int;

        byte idxReg = AllocLocalReg(ZScriptRegKind.Int);
        byte oneReg = AllocLocalReg(ZScriptRegKind.Int);
        byte valRegArr = AllocLocalReg(elemType.RegKind);
        Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, idxReg, 0), line);
        Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, oneReg, 1), line);
        DeclareLocal(stmt.ValueVar, elemType, valRegArr);
        if (stmt.KeyVar != null)
            DeclareLocal(stmt.KeyVar, ZScriptType.Int, idxReg);

        int arrCondPc = m_code.Count;
        byte sizeReg = AllocReg(ZScriptRegKind.Int);
        byte cmpReg = AllocReg(ZScriptRegKind.Int);
        Emit(new VmInstruction(VmOpcode.CallArrayMethod, 0, colReg, ZScriptVm.ArrSize), line);
        Emit(new VmInstruction(VmOpcode.GetRetD, sizeReg, 0), line);
        Emit(new VmInstruction(VmOpcode.LtI, cmpReg, idxReg, sizeReg), line);
        int arrJmpExit = Emit(VmInstruction.WithS16(VmOpcode.JmpIfFalse, cmpReg, 0), line);
        ResetTemps();

        var getOp = elemType.RegKind switch
        {
            ZScriptRegKind.Int => VmOpcode.ArrayGetD,
            ZScriptRegKind.Float => VmOpcode.ArrayGetF,
            ZScriptRegKind.String => VmOpcode.ArrayGetS,
            _ => VmOpcode.ArrayGetA
        };
        Emit(new VmInstruction(getOp, valRegArr, colReg, idxReg), line);

        EmitStatement(stmt.Body);

        int arrIterPc = m_code.Count;
        foreach (int cp in loop.ContinuePatches)
            PatchS24(cp, arrIterPc - (cp + 1));

        Emit(new VmInstruction(VmOpcode.AddI, idxReg, idxReg, oneReg), line);
        Emit(VmInstruction.WithS24(VmOpcode.Jmp, arrCondPc - (m_code.Count + 1)), line);

        PatchS16(arrJmpExit, m_code.Count - (arrJmpExit + 1));
        foreach (int bp in loop.BreakPatches)
            PatchS24(bp, m_code.Count - (bp + 1));

        m_loops.Pop();
        PopScope();
    }

    private void EmitSwitch(ZScriptSwitchStmt stmt)
    {
        PushScope();
        var loop = new LoopContext { IsSwitch = true };
        m_loops.Push(loop);

        var rawVal = EmitExpr(stmt.Expression);
        byte valReg = AllocLocalReg(rawVal.RegKind);
        EmitMove(rawVal.RegKind, valReg, rawVal.Reg, stmt.Location.Line);
        var val = new ExprResult(rawVal.Type, valReg);
        ResetTemps();

        var caseStartPatches = new List<(int PatchIdx, int CaseIdx)>();
        int defaultCaseIdx = -1;

        for (int ci = 0; ci < stmt.Cases.Count; ci++)
        {
            foreach (var label in stmt.Cases[ci].Labels)
            {
                if (label == null)
                {
                    defaultCaseIdx = ci;
                    continue;
                }
                var lblVal = Coerce(EmitExpr(label), val.Type, label.Location.Line);
                byte eqReg = AllocReg(ZScriptRegKind.Int);
                var eqOp = val.RegKind switch
                {
                    ZScriptRegKind.Float => VmOpcode.EqF,
                    ZScriptRegKind.String => VmOpcode.EqS,
                    ZScriptRegKind.Ref => VmOpcode.EqA,
                    _ => VmOpcode.EqI
                };
                Emit(new VmInstruction(eqOp, eqReg, val.Reg, lblVal.Reg), label.Location.Line);
                int jmp = Emit(VmInstruction.WithS16(VmOpcode.JmpIfTrue, eqReg, 0), label.Location.Line);
                caseStartPatches.Add((jmp, ci));
                ResetTemps();
            }
        }

        int jmpDefaultOrEnd = Emit(VmInstruction.WithS24(VmOpcode.Jmp, 0), stmt.Location.Line);

        int[] casePcs = new int[stmt.Cases.Count];
        for (int ci = 0; ci < stmt.Cases.Count; ci++)
        {
            casePcs[ci] = m_code.Count;
            foreach (var s in stmt.Cases[ci].Statements)
                EmitStatement(s);
        }

        int endPc = m_code.Count;
        foreach (var (patchIdx, ci) in caseStartPatches)
            PatchS16(patchIdx, casePcs[ci] - (patchIdx + 1));

        PatchS24(jmpDefaultOrEnd, (defaultCaseIdx >= 0 ? casePcs[defaultCaseIdx] : endPc) - (jmpDefaultOrEnd + 1));
        foreach (int bp in loop.BreakPatches)
            PatchS24(bp, endPc - (bp + 1));

        m_loops.Pop();
        PopScope();
    }

    private void EmitReturn(ZScriptReturnStmt ret)
    {
        int line = ret.Location.Line;
        int retValueCount = ret.Values.Count;

        // Multi-return forwarding: `return Foo();` when caller & callee both return multiple values
        if (ret.Values.Count == 1 && m_method.ReturnTypes.Count > 1 && ret.Values[0] is CallExpr retCall)
        {
            m_lastDirectResult = null;
            var callTypes = EmitCallReturningTypes(retCall);
            if (!m_lastDirectResult.HasValue && callTypes.Count > 1)
            {
                int count = Math.Min(m_method.ReturnTypes.Count, callTypes.Count);
                for (int i = 0; i < count; i++)
                {
                    var ct = callTypes[i];
                    if (ct.Kind == ZScriptTypeKind.Void) ct = ZScriptType.Int;
                    byte tmp = AllocReg(ct.RegKind);
                    EmitGetRet(ct.RegKind, tmp, (byte)i, line);
                    var coerced = Coerce(new ExprResult(ct, tmp), m_method.ReturnTypes[i], line);
                    EmitSetRet(coerced.RegKind, (byte)i, coerced.Reg, line);
                }
                int totalFwd = EmitOutParamWrites(count, line);
                Emit(new VmInstruction(VmOpcode.Ret, (byte)totalFwd), line);
                return;
            }
        }

        for (int i = 0; i < ret.Values.Count; i++)
        {
            var res = EmitExpr(ret.Values[i]);
            var targetType = i < m_method.ReturnTypes.Count && m_method.ReturnTypes[i].Kind != ZScriptTypeKind.Void
                ? m_method.ReturnTypes[i]
                : res.Type;
            // CustomInventory Pickup/Use anonymous state functions may `return true;` / `return false;`
            // instead of returning a State jump target; preserve bool return values without coercing to State.
            if (i == 0 && targetType.Kind == ZScriptTypeKind.State &&
                m_method.Name.StartsWith("__state_", StringComparison.Ordinal) &&
                res.Type.Kind is ZScriptTypeKind.Bool or ZScriptTypeKind.Int)
            {
                targetType = ZScriptType.Bool;
            }
            var coerced = Coerce(res, targetType, line);
            if (NeedsValueClone(targetType) && !coerced.IsFreshValue)
            {
                byte cloned = AllocReg(ZScriptRegKind.Ref);
                Emit(new VmInstruction(VmOpcode.VecClone, cloned, coerced.Reg), line);
                coerced = new ExprResult(targetType, cloned, IsFreshValue: true);
            }
            EmitSetRet(coerced.RegKind, (byte)i, coerced.Reg, line);
        }
        int totalRet = EmitOutParamWrites(retValueCount, line);
        Emit(new VmInstruction(VmOpcode.Ret, (byte)totalRet), line);
    }

    private void EmitSetRet(ZScriptRegKind kind, byte slot, byte srcReg, int line)
    {
        var setOp = kind switch
        {
            ZScriptRegKind.Int => VmOpcode.SetRetD,
            ZScriptRegKind.Float => VmOpcode.SetRetF,
            ZScriptRegKind.String => VmOpcode.SetRetS,
            _ => VmOpcode.SetRetA
        };
        Emit(new VmInstruction(setOp, slot, srcReg), line);
    }

    private int EmitOutParamWrites(int baseSlot, int line)
    {
        int slot = baseSlot;
        for (int i = 0; i < m_outParamLocals.Count; i++)
        {
            var (type, reg) = m_outParamLocals[i];
            var setOp = type.RegKind switch
            {
                ZScriptRegKind.Int => VmOpcode.SetRetD,
                ZScriptRegKind.Float => VmOpcode.SetRetF,
                ZScriptRegKind.String => VmOpcode.SetRetS,
                _ => VmOpcode.SetRetA
            };
            Emit(new VmInstruction(setOp, (byte)slot, reg), line);
            slot++;
        }
        return slot;
    }

    // =========================================================================
    // Expressions
    // =========================================================================

    private ExprResult EmitExpr(ZScriptExpr expr)
    {
        int line = expr.Location.Line;
        switch (expr)
        {
            case IntLiteralExpr il:
            {
                byte r = AllocReg(ZScriptRegKind.Int);
                if (il.Value is >= short.MinValue and <= short.MaxValue)
                    Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, r, (short)il.Value), line);
                else
                    Emit(VmInstruction.WithU16(VmOpcode.LoadIntConst, r, AddIntConst(il.Value)), line);
                return new(il.IsUnsigned ? ZScriptType.UInt : ZScriptType.Int, r);
            }
            case FloatLiteralExpr fl:
            {
                byte r = AllocReg(ZScriptRegKind.Float);
                Emit(VmInstruction.WithU16(VmOpcode.LoadFloatConst, r, AddFloatConst(fl.Value)), line);
                return new(ZScriptType.Double, r);
            }
            case StringLiteralExpr sl:
            {
                byte r = AllocReg(ZScriptRegKind.String);
                Emit(VmInstruction.WithU16(VmOpcode.LoadStringConst, r, AddStringConst(sl.Value)), line);
                return new(ZScriptType.String, r);
            }
            case NameLiteralExpr nl:
            {
                byte r = AllocReg(ZScriptRegKind.Int);
                int nameId = m_program.Names.Intern(nl.Value);
                Emit(VmInstruction.WithU16(VmOpcode.LoadIntConst, r, AddIntConst(nameId)), line);
                return new(ZScriptType.Name, r);
            }
            case BoolLiteralExpr bl:
            {
                byte r = AllocReg(ZScriptRegKind.Int);
                Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, r, (short)(bl.Value ? 1 : 0)), line);
                return new(ZScriptType.Bool, r);
            }
            case NullLiteralExpr:
            {
                byte r = AllocReg(ZScriptRegKind.Ref);
                Emit(new VmInstruction(VmOpcode.LoadNull, r), line);
                return new(ZScriptType.Null, r);
            }
            case SuperExpr:
                return new(ZScriptType.ForClass(m_class.Parent ?? m_class), m_selfRegA);

            case DefaultExpr:
            {
                var localDef = FindLocal("default");
                if (localDef != null)
                    return new(localDef.Type, localDef.Reg);
                byte r = AllocReg(ZScriptRegKind.Ref);
                Emit(VmInstruction.WithU16(VmOpcode.LoadDefaultObj, r, AddRefConst(m_class)), line);
                return new(ZScriptType.ForClass(m_class, isReadOnly: true), r);
            }

            case IdentifierExpr id:
                return EmitIdentifierRead(id);

            case UnaryExpr un:
                return EmitUnary(un);

            case BinaryExpr bin:
                return EmitBinary(bin);

            case TernaryExpr tern:
                return EmitTernary(tern);

            case MultiAssignExpr multi:
                return EmitMultiAssign(multi);

            case MemberAccessExpr mem:
                return EmitMemberRead(mem);

            case ScopeAccessExpr scope:
                return EmitScopeAccess(scope);

            case IndexExpr idx:
                return EmitIndexRead(idx);

            case CallExpr call:
                return EmitCall(call);

            case VectorLiteralExpr vec:
                return EmitVectorLiteral(vec);

            case CastExpr cast:
                return EmitCast(cast);

            case IsExpr isExpr:
                return EmitIsExpr(isExpr);

            default:
            {
                byte r = AllocReg(ZScriptRegKind.Int);
                Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, r, 0), line);
                return new(ZScriptType.Int, r);
            }
        }
    }

    private ExprResult EmitIdentifierRead(IdentifierExpr id)
    {
        int line = id.Location.Line;
        var local = FindLocal(id.Name);
        if (local != null)
            return new(local.Type, local.Reg);

        // Class field on self (or invoker for non-native Inventory/Weapon fields in action methods, or static field)
        var field = m_class.FindField(id.Name);
        if (field != null)
        {
            if (field.IsStatic)
                return EmitFieldRead(0, field, line);
            if (!m_method.IsStatic)
            {
                byte hostReg = (m_method.IsAction && m_class.IsInventory && !field.IsNative) ? m_invokerRegA : m_selfRegA;
                return EmitFieldRead(hostReg, field, line);
            }
        }

        // Class constant
        if (m_class.TryFindConstant(id.Name, out var cv))
            return EmitConstValue(cv, line);

        // Global constant
        if (m_program.GlobalConstants.TryGetValue(id.Name, out var gv))
            return EmitConstValue(gv, line);

        // Global singletons (level, players, gameinfo, consoleplayer)
        var globalField = m_program.FindClass("Object")?.FindField(id.Name);
        if (globalField != null && globalField.IsNative)
            return EmitFieldRead(m_selfRegA, globalField, line);

        // Nested struct in current class scope (checked before global classes)
        if (m_class.FindNestedStruct(id.Name) is { } nestedRef)
        {
            byte r = AllocReg(ZScriptRegKind.Ref);
            Emit(VmInstruction.WithU16(VmOpcode.LoadRefConst, r, AddRefConst(nestedRef)), line);
            return new(ZScriptType.ForClassRef(nestedRef), r);
        }

        // Class reference
        if (m_program.Classes.TryGetValue(id.Name, out var clsRef))
        {
            byte r = AllocReg(ZScriptRegKind.Ref);
            Emit(VmInstruction.WithU16(VmOpcode.LoadRefConst, r, AddRefConst(clsRef)), line);
            return new(ZScriptType.ForClassRef(clsRef), r);
        }

        // Paren-less zero-required-arg method call in expression position (DECORATE/ZScript compatibility,
        // e.g. `if (PB_GetOverheat >= 600)` or `return A_DoPBWeaponAction;`).
        var zeroArgMethod = m_class.FindMethod(id.Name) ?? m_program.FindClass("Object")?.FindMethod(id.Name);
        if (zeroArgMethod != null && zeroArgMethod.ReturnTypes.Count > 0 && zeroArgMethod.ReturnTypes[0].Kind != ZScriptTypeKind.Void)
        {
            bool canCallZeroArgs = true;
            for (int i = 0; i < zeroArgMethod.Parameters.Count; i++)
            {
                var p = zeroArgMethod.Parameters[i];
                if (p.IsOut || !p.DefaultValue.HasValue)
                {
                    canCallZeroArgs = false;
                    break;
                }
            }
            if (canCallZeroArgs)
                return EmitCall(new CallExpr(id.Location, id, []));
        }

        m_program.Diagnostics.Add(new(ZScriptDiagnosticSeverity.Warning,
            $"Unresolved identifier '{id.Name}' in {m_class.Name}.{m_method.Name}", id.Location));
        byte fallback = AllocReg(ZScriptRegKind.Int);
        Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, fallback, 0), line);
        return new(ZScriptType.Int, fallback);
    }

    private ExprResult EmitFieldRead(byte targetRegA, ZScriptFieldInfo field, int line)
    {
        if (!ZScriptScopeBarrier.CanRead(m_method.Scope, field.Scope))
        {
            m_program.Diagnostics.Add(new(ZScriptDiagnosticSeverity.Error,
                $"Scope violation: {m_method.Scope} method '{m_class.Name}.{m_method.Name}' cannot read {field.Scope} field '{field.Name}'",
                new ZScriptSourceLocation(m_class.Name, line, 1)));
        }

        if (field.IsNative)
        {
            byte dst = AllocReg(field.Type.RegKind);
            Emit(new VmInstruction(VmOpcode.GetNativeField, dst, targetRegA, AddRefConstByte(field, line)), line);
            return new(field.Type, dst, IsFreshValue: field.Type.IsVector);
        }

        if (field.FlagTargetField != null && field.FlagBitIndex >= 0)
        {
            var backing = field.Owner.FindField(field.FlagTargetField);
            if (backing != null)
            {
                var raw = EmitFieldRead(targetRegA, backing, line);
                byte mask = AllocReg(ZScriptRegKind.Int);
                byte dst = AllocReg(ZScriptRegKind.Int);
                Emit(VmInstruction.WithU16(VmOpcode.LoadIntConst, mask, AddIntConst(1L << field.FlagBitIndex)), line);
                Emit(new VmInstruction(VmOpcode.AndI, dst, raw.Reg, mask), line);
                Emit(new VmInstruction(VmOpcode.IntToBool, dst, dst), line);
                return new(ZScriptType.Bool, dst);
            }
        }

        if (field.FixedArrayLength > 0)
        {
            byte dst = AllocReg(ZScriptRegKind.Ref);
            Emit(new VmInstruction(VmOpcode.GetFieldA, dst, targetRegA, (byte)field.SlotIndex), line);
            var arrType = field.Type;
            int dimCount = field.FixedArrayDimensions?.Length ?? 1;
            for (int d = 0; d < dimCount; d++)
                arrType = ZScriptType.ForArray(arrType);
            return new(arrType, dst);
        }

        byte reg = AllocReg(field.Type.RegKind);
        var op = field.Type.RegKind switch
        {
            ZScriptRegKind.Int => VmOpcode.GetFieldI,
            ZScriptRegKind.Float => VmOpcode.GetFieldF,
            ZScriptRegKind.String => VmOpcode.GetFieldS,
            _ => VmOpcode.GetFieldA
        };
        Emit(new VmInstruction(op, reg, targetRegA, (byte)field.SlotIndex), line);
        return new(field.Type, reg);
    }

    private void EmitFieldWrite(byte targetRegA, ZScriptFieldInfo field, ExprResult value, int line, bool targetIsReadOnly = false)
    {
        if (!ZScriptScopeBarrier.CanWrite(m_method.Scope, field.Scope, field.IsReadOnly || targetIsReadOnly))
        {
            m_program.Diagnostics.Add(new(ZScriptDiagnosticSeverity.Error,
                $"Scope violation: {m_method.Scope} method '{m_class.Name}.{m_method.Name}' cannot write {field.Scope} field '{field.Name}'",
                new ZScriptSourceLocation(m_class.Name, line, 1)));
        }

        var coerced = Coerce(value, field.Type, line);
        byte srcReg = coerced.Reg;
        if (NeedsValueClone(field.Type) && !field.IsNative && !coerced.IsFreshValue)
        {
            srcReg = AllocReg(ZScriptRegKind.Ref);
            Emit(new VmInstruction(VmOpcode.VecClone, srcReg, coerced.Reg), line);
        }

        if (field.IsNative)
        {
            Emit(new VmInstruction(VmOpcode.SetNativeField, targetRegA, srcReg, AddRefConstByte(field, line)), line);
            return;
        }

        if (field.FlagTargetField != null && field.FlagBitIndex >= 0)
        {
            var backing = field.Owner.FindField(field.FlagTargetField);
            if (backing != null)
            {
                var raw = EmitFieldRead(targetRegA, backing, line);
                byte mask = AllocReg(ZScriptRegKind.Int);
                byte updated = AllocReg(ZScriptRegKind.Int);
                var bVal = ToBool(coerced, line);
                Emit(VmInstruction.WithU16(VmOpcode.LoadIntConst, mask, AddIntConst(1L << field.FlagBitIndex)), line);
                int jmpClear = Emit(VmInstruction.WithS16(VmOpcode.JmpIfFalse, bVal.Reg, 0), line);
                Emit(new VmInstruction(VmOpcode.OrI, updated, raw.Reg, mask), line);
                int jmpDone = Emit(VmInstruction.WithS24(VmOpcode.Jmp, 0), line);
                PatchS16(jmpClear, m_code.Count - (jmpClear + 1));
                byte invMask = AllocReg(ZScriptRegKind.Int);
                Emit(new VmInstruction(VmOpcode.NotI, invMask, mask), line);
                Emit(new VmInstruction(VmOpcode.AndI, updated, raw.Reg, invMask), line);
                PatchS24(jmpDone, m_code.Count - (jmpDone + 1));
                EmitFieldWrite(targetRegA, backing, new(ZScriptType.Int, updated), line);
                return;
            }
        }

        var op = field.Type.RegKind switch
        {
            ZScriptRegKind.Int => VmOpcode.SetFieldI,
            ZScriptRegKind.Float => VmOpcode.SetFieldF,
            ZScriptRegKind.String => VmOpcode.SetFieldS,
            _ => VmOpcode.SetFieldA
        };
        Emit(new VmInstruction(op, targetRegA, srcReg, (byte)field.SlotIndex), line);
    }

    private ExprResult EmitMemberRead(MemberAccessExpr mem)
    {
        int line = mem.Location.Line;

        // Built-in numeric type constants: Double.NaN, Double.Infinity, Double.Max, int.max, uint.max, etc.
        if (mem.Target is IdentifierExpr numTypeId &&
            FindLocal(numTypeId.Name) == null &&
            m_class.FindField(numTypeId.Name) == null &&
            TryEmitNumericTypeConstant(numTypeId.Name, mem.MemberName, line, out var numConst))
        {
            return numConst;
        }

        // Fast scalar read for Actor native vector components: pos.x/y/z, vel.x/y/z, scale.x/y (zero ZScriptVec alloc)
        if (mem.MemberName.Length == 1)
        {
            if (mem.Target is IdentifierExpr bareVecId && !m_method.IsStatic && FindLocal(bareVecId.Name) == null)
            {
                var vecField = m_class.FindField(bareVecId.Name);
                if (vecField != null && vecField.IsNative &&
                    vecField.Owner.Name.Equals("Actor", StringComparison.OrdinalIgnoreCase) &&
                    TryGetActorVectorComponentField(vecField.Name, mem.MemberName, out var scalarField))
                {
                    byte dst = AllocReg(ZScriptRegKind.Float);
                    Emit(new VmInstruction(VmOpcode.GetNativeField, dst, m_selfRegA, AddRefConstByte(scalarField, line)), line);
                    return new(ZScriptType.Double, dst);
                }
            }
            else if (mem.Target is MemberAccessExpr innerVecMem &&
                     innerVecMem.Target is not DefaultExpr &&
                     TryGetActorVectorComponentField(innerVecMem.MemberName, mem.MemberName, out var scalarField))
            {
                var host = EmitExpr(innerVecMem.Target);
                if (host.Type.ClassDef != null &&
                    host.Type.ClassDef.FindField(innerVecMem.MemberName) is { IsNative: true } vecField &&
                    vecField.Owner.Name.Equals("Actor", StringComparison.OrdinalIgnoreCase))
                {
                    byte dst = AllocReg(ZScriptRegKind.Float);
                    Emit(new VmInstruction(VmOpcode.GetNativeField, dst, host.Reg, AddRefConstByte(scalarField, line)), line);
                    return new(ZScriptType.Double, dst);
                }

                // Non-Actor struct/class with a .pos/.vel/.scale field: finish normal read without re-evaluating innerVecMem.Target
                if (host.Type.ClassDef != null && host.Type.ClassDef.FindField(innerVecMem.MemberName) is { } nonActorField)
                {
                    var vecRes = EmitFieldRead(host.Reg, nonActorField, line);
                    if (vecRes.Type.IsVector)
                    {
                        byte dst = AllocReg(ZScriptRegKind.Float);
                        Emit(new VmInstruction(VmOpcode.VecGetComp, dst, vecRes.Reg, VectorCompIndex(char.ToLowerInvariant(mem.MemberName[0]))), line);
                        return new(ZScriptType.Double, dst);
                    }
                }
            }
        }

        var target = EmitExpr(mem.Target);

        // Vector components & swizzles: .x, .y, .z, .w, .xy, .yx, .xz, .xyz, .zyx, .xyzw, etc.
        if (target.Type.IsVector)
        {
            string m = mem.MemberName.ToLowerInvariant();
            if (m.Length is >= 1 and <= 4 && IsVectorSwizzle(m))
            {
                if (m.Length == 1)
                {
                    byte dst = AllocReg(ZScriptRegKind.Float);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, dst, target.Reg, VectorCompIndex(m[0])), line);
                    return new(ZScriptType.Double, dst);
                }
                if (m.Length == 2)
                {
                    byte c0 = AllocReg(ZScriptRegKind.Float);
                    byte c1 = AllocReg(ZScriptRegKind.Float);
                    byte dst = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, c0, target.Reg, VectorCompIndex(m[0])), line);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, c1, target.Reg, VectorCompIndex(m[1])), line);
                    Emit(new VmInstruction(VmOpcode.MakeVec2, dst, c0, c1), line);
                    return new(ZScriptType.Vector2, dst, IsFreshValue: true);
                }
                if (m.Length == 3)
                {
                    byte c0 = AllocReg(ZScriptRegKind.Float);
                    byte c1 = AllocReg(ZScriptRegKind.Float);
                    byte c2 = AllocReg(ZScriptRegKind.Float);
                    byte dst = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, c0, target.Reg, VectorCompIndex(m[0])), line);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, c1, target.Reg, VectorCompIndex(m[1])), line);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, c2, target.Reg, VectorCompIndex(m[2])), line);
                    Emit(new VmInstruction(VmOpcode.MakeVec3, dst, c0, c2), line);
                    return new(ZScriptType.Vector3, dst, IsFreshValue: true);
                }
                if (m.Length == 4)
                {
                    byte c0 = AllocReg(ZScriptRegKind.Float);
                    byte c1 = AllocReg(ZScriptRegKind.Float);
                    byte c2 = AllocReg(ZScriptRegKind.Float);
                    byte c3 = AllocReg(ZScriptRegKind.Float);
                    byte dst = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, c0, target.Reg, VectorCompIndex(m[0])), line);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, c1, target.Reg, VectorCompIndex(m[1])), line);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, c2, target.Reg, VectorCompIndex(m[2])), line);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, c3, target.Reg, VectorCompIndex(m[3])), line);
                    Emit(new VmInstruction(VmOpcode.MakeVec4, dst, c0, c3), line);
                    return new(ZScriptType.Vector4, dst, IsFreshValue: true);
                }
            }
        }

        // Color channel properties: .r, .g, .b, .a
        if (target.Type.Kind == ZScriptTypeKind.Color)
        {
            string ch = mem.MemberName.ToLowerInvariant();
            if (ch is "r" or "g" or "b" or "a")
            {
                int shift = ch switch { "a" => 24, "r" => 16, "g" => 8, _ => 0 };
                byte shReg = AllocReg(ZScriptRegKind.Int);
                byte maskReg = AllocReg(ZScriptRegKind.Int);
                byte tmpReg = AllocReg(ZScriptRegKind.Int);
                byte dst = AllocReg(ZScriptRegKind.Int);
                Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, shReg, (short)shift), line);
                Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, maskReg, 0xFF), line);
                Emit(new VmInstruction(VmOpcode.UShrI, tmpReg, target.Reg, shReg), line);
                Emit(new VmInstruction(VmOpcode.AndI, dst, tmpReg, maskReg), line);
                return new(ZScriptType.Int, dst);
            }
        }

        // State properties: .sprite, .frame, .tics, .NextState
        if (target.Type.Kind == ZScriptTypeKind.State)
        {
            ZScriptFieldInfo? stateField = mem.MemberName.ToLowerInvariant() switch
            {
                "sprite" => StateSpriteField,
                "frame" => StateFrameField,
                "tics" => StateTicsField,
                "nextstate" => StateNextStateField,
                _ => null
            };
            if (stateField != null)
            {
                byte dst = AllocReg(stateField.Type.RegKind);
                Emit(new VmInstruction(VmOpcode.GetNativeField, dst, target.Reg, AddRefConstByte(stateField, line)), line);
                return new(stateField.Type, dst);
            }
        }

        // ClassRef constant/static field access (e.g. Font.CR_RED, OptionMenuSettings.mFontColorValue)
        if (target.Type.Kind == ZScriptTypeKind.ClassRef && target.Type.ClassDef != null)
        {
            if (target.Type.ClassDef.TryFindConstant(mem.MemberName, out var cv))
                return EmitConstValue(cv, line);
            var staticField = target.Type.ClassDef.FindField(mem.MemberName);
            if (staticField != null && staticField.IsNative)
                return EmitFieldRead(0, staticField, line);
        }

        // Object/Struct field access
        if (target.Type.ClassDef != null)
        {
            var field = target.Type.ClassDef.FindField(mem.MemberName);
            if (field != null)
                return EmitFieldRead(target.Reg, field, line);
            if (target.Type.ClassDef.TryFindConstant(mem.MemberName, out var cv))
                return EmitConstValue(cv, line);
            if (mem.Target is DefaultExpr && target.Type.ClassDef.TryFindDefaultFieldValue(mem.MemberName, out var dv))
                return EmitConstValue(dv, line);
        }

        byte zero = AllocReg(ZScriptRegKind.Int);
        Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, zero, 0), line);
        return new(ZScriptType.Int, zero);
    }

    private ExprResult EmitScopeAccess(ScopeAccessExpr scope)
    {
        int line = scope.Location.Line;
        if (scope.Target is IdentifierExpr id)
        {
            if (m_program.Classes.TryGetValue(id.Name, out var cls) && cls.TryFindConstant(scope.MemberName, out var cv))
                return EmitConstValue(cv, line);
            if (m_program.GlobalConstants.TryGetValue($"{id.Name}.{scope.MemberName}", out var ev))
                return EmitConstValue(ev, line);
        }
        return EmitConstValue(ZScriptValue.Zero, line);
    }

    private ExprResult EmitIndexRead(IndexExpr idx)
    {
        int line = idx.Location.Line;
        var target = EmitExpr(idx.Target);

        if (target.Type.Kind == ZScriptTypeKind.Array)
        {
            var indexVal = Coerce(EmitExpr(idx.Index), ZScriptType.Int, line);
            var elem = target.Type.ElementType ?? ZScriptType.Int;
            byte dst = AllocReg(elem.RegKind);
            var op = elem.RegKind switch
            {
                ZScriptRegKind.Int => VmOpcode.ArrayGetD,
                ZScriptRegKind.Float => VmOpcode.ArrayGetF,
                ZScriptRegKind.String => VmOpcode.ArrayGetS,
                _ => VmOpcode.ArrayGetA
            };
            Emit(new VmInstruction(op, dst, target.Reg, indexVal.Reg), line);
            return new(elem, dst);
        }

        if (target.Type.Kind == ZScriptTypeKind.Map)
        {
            var keyType = target.Type.KeyType ?? ZScriptType.String;
            var valType = target.Type.ElementType ?? ZScriptType.Int;
            var keyVal = Coerce(EmitExpr(idx.Index), keyType, line);
            PushParam(keyVal, line);
            Emit(new VmInstruction(VmOpcode.CallMapMethod, 1, target.Reg, ZScriptVm.MapGet), line);
            byte dst = AllocReg(valType.RegKind);
            EmitGetRet(valType.RegKind, dst, 0, line);
            return new(valType, dst);
        }

        if (target.Type.Kind == ZScriptTypeKind.String)
        {
            var indexVal = Coerce(EmitExpr(idx.Index), ZScriptType.Int, line);
            PushParam(indexVal, line);
            Emit(new VmInstruction(VmOpcode.CallStringMethod, 1, target.Reg, ZScriptVm.StrByteAt), line);
            byte dst = AllocReg(ZScriptRegKind.Int);
            Emit(new VmInstruction(VmOpcode.GetRetD, dst, 0), line);
            return new(ZScriptType.Int, dst);
        }

        byte r = AllocReg(ZScriptRegKind.Int);
        Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, r, 0), line);
        return new(ZScriptType.Int, r);
    }

    private ExprResult EmitUnary(UnaryExpr un)
    {
        int line = un.Location.Line;
        if (un.Op is ZScriptUnaryOp.PreIncrement or ZScriptUnaryOp.PreDecrement or ZScriptUnaryOp.PostIncrement or ZScriptUnaryOp.PostDecrement)
        {
            var cur = EmitExpr(un.Operand);
            bool isInc = un.Op is ZScriptUnaryOp.PreIncrement or ZScriptUnaryOp.PostIncrement;
            bool isPost = un.Op is ZScriptUnaryOp.PostIncrement or ZScriptUnaryOp.PostDecrement;

            byte saved = AllocReg(cur.RegKind);
            if (isPost)
                EmitMove(cur.RegKind, saved, cur.Reg, line);

            byte updated = AllocReg(cur.RegKind);
            if (cur.Type.Kind == ZScriptTypeKind.Double)
            {
                byte one = AllocReg(ZScriptRegKind.Float);
                Emit(VmInstruction.WithU16(VmOpcode.LoadFloatConst, one, AddFloatConst(1.0)), line);
                Emit(new VmInstruction(isInc ? VmOpcode.AddF : VmOpcode.SubF, updated, cur.Reg, one), line);
            }
            else
            {
                byte one = AllocReg(ZScriptRegKind.Int);
                Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, one, 1), line);
                Emit(new VmInstruction(isInc ? VmOpcode.AddI : VmOpcode.SubI, updated, cur.Reg, one), line);
            }

            EmitAssignTarget(un.Operand, new(cur.Type, updated), line);
            return new(cur.Type, isPost ? saved : updated);
        }

        var val = EmitExpr(un.Operand);
        switch (un.Op)
        {
            case ZScriptUnaryOp.Plus:
                return val;
            case ZScriptUnaryOp.Negate:
                if (val.Type.IsVector)
                {
                    byte dst = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.VecNeg, dst, val.Reg), line);
                    return new(val.Type, dst, IsFreshValue: true);
                }
                if (val.Type.Kind == ZScriptTypeKind.Double)
                {
                    byte dst = AllocReg(ZScriptRegKind.Float);
                    Emit(new VmInstruction(VmOpcode.NegF, dst, val.Reg), line);
                    return new(ZScriptType.Double, dst);
                }
                else
                {
                    byte dst = AllocReg(ZScriptRegKind.Int);
                    Emit(new VmInstruction(VmOpcode.NegI, dst, val.Reg), line);
                    return new(ZScriptType.Int, dst);
                }
            case ZScriptUnaryOp.BitwiseNot:
            {
                var iVal = Coerce(val, ZScriptType.Int, line);
                byte dst = AllocReg(ZScriptRegKind.Int);
                Emit(new VmInstruction(VmOpcode.NotI, dst, iVal.Reg), line);
                return new(ZScriptType.Int, dst);
            }
            case ZScriptUnaryOp.LogicalNot:
            {
                var b = ToBool(val, line);
                byte zero = AllocReg(ZScriptRegKind.Int);
                byte dst = AllocReg(ZScriptRegKind.Int);
                Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, zero, 0), line);
                Emit(new VmInstruction(VmOpcode.EqI, dst, b.Reg, zero), line);
                return new(ZScriptType.Bool, dst);
            }
            default:
                return val;
        }
    }

    private bool TryEmitActorVectorCompoundStmt(BinaryExpr bin)
    {
        if (bin.Op is not (ZScriptBinaryOp.MulAssign or ZScriptBinaryOp.DivAssign or ZScriptBinaryOp.AddAssign or ZScriptBinaryOp.SubAssign))
            return false;

        bool isAddSub = bin.Op is ZScriptBinaryOp.AddAssign or ZScriptBinaryOp.SubAssign;
        if (isAddSub && bin.Right is not VectorLiteralExpr)
            return false;

        int line = bin.Location.Line;
        byte hostReg;
        string vecFieldName;
        if (bin.Left is IdentifierExpr id)
        {
            if (m_method.IsStatic || FindLocal(id.Name) != null)
                return false;
            var f = m_class.FindField(id.Name);
            if (f == null || !f.IsNative || !f.Owner.Name.Equals("Actor", StringComparison.OrdinalIgnoreCase))
                return false;
            if (!f.Name.Equals("vel", StringComparison.OrdinalIgnoreCase) && !f.Name.Equals("scale", StringComparison.OrdinalIgnoreCase))
                return false;
            hostReg = m_selfRegA;
            vecFieldName = f.Name;
        }
        else if (bin.Left is MemberAccessExpr mem && mem.Target is IdentifierExpr hostId &&
                 (mem.MemberName.Equals("vel", StringComparison.OrdinalIgnoreCase) || mem.MemberName.Equals("scale", StringComparison.OrdinalIgnoreCase)))
        {
            ZScriptType hostType;
            if (hostId.Name.Equals("self", StringComparison.OrdinalIgnoreCase) && !m_method.IsStatic)
                hostType = ZScriptType.ForClass(m_class);
            else if (FindLocal(hostId.Name) is { } loc)
                hostType = loc.Type;
            else if (!m_method.IsStatic && m_class.FindField(hostId.Name) is { } hf)
                hostType = hf.Type;
            else
                return false;

            if (hostType.IsReadOnly || hostType.ClassDef == null ||
                hostType.ClassDef.FindField(mem.MemberName) is not { IsNative: true } f ||
                !f.Owner.Name.Equals("Actor", StringComparison.OrdinalIgnoreCase))
                return false;

            hostReg = EmitExpr(hostId).Reg;
            vecFieldName = f.Name;
        }
        else
        {
            return false;
        }

        bool isVel = vecFieldName.Equals("vel", StringComparison.OrdinalIgnoreCase);
        int compCount = isVel ? 3 : 2;
        ZScriptFieldInfo c0 = isVel ? ActorVelXField : ActorScaleXField;
        ZScriptFieldInfo c1 = isVel ? ActorVelYField : ActorScaleYField;
        ZScriptFieldInfo? c2 = isVel ? ActorVelZField : null;

        if (!isAddSub)
        {
            var rhs = EmitExpr(bin.Right);
            var vmOp = bin.Op == ZScriptBinaryOp.MulAssign ? VmOpcode.MulF : VmOpcode.DivF;
            if (rhs.Type.IsVector)
            {
                byte r0 = AllocReg(ZScriptRegKind.Float);
                byte r1 = AllocReg(ZScriptRegKind.Float);
                Emit(new VmInstruction(VmOpcode.VecGetComp, r0, rhs.Reg, 0), line);
                Emit(new VmInstruction(VmOpcode.VecGetComp, r1, rhs.Reg, 1), line);
                EmitActorVectorCompBinOp(hostReg, c0, r0, vmOp, line);
                EmitActorVectorCompBinOp(hostReg, c1, r1, vmOp, line);
                if (c2 != null)
                {
                    byte r2 = AllocReg(ZScriptRegKind.Float);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, r2, rhs.Reg, 2), line);
                    EmitActorVectorCompBinOp(hostReg, c2, r2, vmOp, line);
                }
                return true;
            }
            var sf = Coerce(rhs, ZScriptType.Double, line);
            EmitActorVectorCompBinOp(hostReg, c0, sf.Reg, vmOp, line);
            EmitActorVectorCompBinOp(hostReg, c1, sf.Reg, vmOp, line);
            if (c2 != null) EmitActorVectorCompBinOp(hostReg, c2, sf.Reg, vmOp, line);
            return true;
        }

        var vlit = (VectorLiteralExpr)bin.Right;
        Span<byte> scalarRegs = stackalloc byte[4];
        int scalarCount = 0;
        for (int i = 0; i < vlit.Components.Count && scalarCount < 4; i++)
        {
            var elem = EmitExpr(vlit.Components[i]);
            int vecComps = elem.Type.Kind switch
            {
                ZScriptTypeKind.Vector2 => 2,
                ZScriptTypeKind.Vector3 => 3,
                ZScriptTypeKind.Vector4 => 4,
                _ => 0
            };
            if (vecComps > 0)
            {
                for (int c = 0; c < vecComps && scalarCount < 4; c++)
                {
                    byte compReg = AllocReg(ZScriptRegKind.Float);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, compReg, elem.Reg, (byte)c), line);
                    scalarRegs[scalarCount++] = compReg;
                }
            }
            else
            {
                scalarRegs[scalarCount++] = Coerce(elem, ZScriptType.Double, line).Reg;
            }
        }
        var addOp = bin.Op == ZScriptBinaryOp.AddAssign ? VmOpcode.AddF : VmOpcode.SubF;
        if (scalarCount >= 1) EmitActorVectorCompBinOp(hostReg, c0, scalarRegs[0], addOp, line);
        if (scalarCount >= 2) EmitActorVectorCompBinOp(hostReg, c1, scalarRegs[1], addOp, line);
        if (c2 != null && scalarCount >= 3) EmitActorVectorCompBinOp(hostReg, c2, scalarRegs[2], addOp, line);
        return true;
    }

    private void EmitActorVectorCompBinOp(byte hostReg, ZScriptFieldInfo compField, byte rhsFloatReg, VmOpcode op, int line)
    {
        byte fieldIdx = AddRefConstByte(compField, line);
        byte tmp = AllocReg(ZScriptRegKind.Float);
        Emit(new VmInstruction(VmOpcode.GetNativeField, tmp, hostReg, fieldIdx), line);
        Emit(new VmInstruction(op, tmp, tmp, rhsFloatReg), line);
        Emit(new VmInstruction(VmOpcode.SetNativeField, hostReg, tmp, fieldIdx), line);
    }

    private ExprResult EmitBinary(BinaryExpr bin)
    {
        int line = bin.Location.Line;

        // Assignments
        if (bin.Op == ZScriptBinaryOp.Assign)
        {
            var rhs = EmitExpr(bin.Right);
            EmitAssignTarget(bin.Left, rhs, line);
            return rhs with { IsFreshValue = false };
        }

        if (TryMapCompoundAssign(bin.Op, out var baseOp))
        {
            var cur = EmitExpr(bin.Left);
            var rhs = EmitExpr(bin.Right);
            if (baseOp != ZScriptBinaryOp.Concat &&
                cur.Type.Kind is ZScriptTypeKind.Int or ZScriptTypeKind.UInt &&
                bin.Right is StringLiteralExpr rCompChar && rCompChar.Value.Length == 1)
            {
                rhs = EmitIntLiteral(rCompChar.Value[0], line);
            }
            var computed = EmitBinaryValues(baseOp, cur, rhs, line);
            EmitAssignTarget(bin.Left, computed, line);
            return computed with { IsFreshValue = false };
        }

        // Short-circuit && and ||
        if (bin.Op == ZScriptBinaryOp.LogicalAnd || bin.Op == ZScriptBinaryOp.LogicalOr)
        {
            bool isAnd = bin.Op == ZScriptBinaryOp.LogicalAnd;
            var leftBool = ToBool(EmitExpr(bin.Left), line);
            byte dst = AllocReg(ZScriptRegKind.Int);
            Emit(new VmInstruction(VmOpcode.MoveD, dst, leftBool.Reg), line);
            int jmpShort = Emit(VmInstruction.WithS16(isAnd ? VmOpcode.JmpIfFalse : VmOpcode.JmpIfTrue, dst, 0), line);
            var rightBool = ToBool(EmitExpr(bin.Right), line);
            Emit(new VmInstruction(VmOpcode.MoveD, dst, rightBool.Reg), line);
            PatchS16(jmpShort, m_code.Count - (jmpShort + 1));
            return new(ZScriptType.Bool, dst);
        }

        var l = EmitExpr(bin.Left);
        var r = EmitExpr(bin.Right);
        // ZScript treats a single-character string literal as its integer codepoint when combined with an integer (e.g., `c == "\n"`, `c >= "0"`).
        if (bin.Op != ZScriptBinaryOp.Concat)
        {
            if (l.Type.Kind is ZScriptTypeKind.Int or ZScriptTypeKind.UInt &&
                bin.Right is StringLiteralExpr rCharLit && rCharLit.Value.Length == 1)
            {
                r = EmitIntLiteral(rCharLit.Value[0], line);
            }
            else if (r.Type.Kind is ZScriptTypeKind.Int or ZScriptTypeKind.UInt &&
                bin.Left is StringLiteralExpr lCharLit && lCharLit.Value.Length == 1)
            {
                l = EmitIntLiteral(lCharLit.Value[0], line);
            }
        }
        return EmitBinaryValues(bin.Op, l, r, line);
    }

    private ExprResult EmitIntLiteral(int value, int line)
    {
        byte reg = AllocReg(ZScriptRegKind.Int);
        if (value is >= short.MinValue and <= short.MaxValue)
            Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, reg, (short)value), line);
        else
            Emit(VmInstruction.WithU16(VmOpcode.LoadIntConst, reg, AddIntConst(value)), line);
        return new(ZScriptType.Int, reg);
    }

    private bool TryEmitNumericTypeConstant(string typeName, string memberName, int line, out ExprResult result)
    {
        string tn = typeName.ToLowerInvariant();
        string mn = memberName.ToLowerInvariant();
        if (tn is "double" or "float")
        {
            double? val = mn switch
            {
                "nan" => double.NaN,
                "infinity" => double.PositiveInfinity,
                "max" => tn == "float" ? float.MaxValue : double.MaxValue,
                "min_normal" => tn == "float" ? 1.17549435e-38 : 2.2250738585072014e-308,
                "min_denormal" or "epsilon" => tn == "float" ? float.Epsilon : double.Epsilon,
                "dig" => tn == "float" ? 6 : 15,
                _ => null
            };
            if (val.HasValue)
            {
                byte fReg = AllocReg(ZScriptRegKind.Float);
                Emit(VmInstruction.WithU16(VmOpcode.LoadFloatConst, fReg, AddFloatConst(val.Value)), line);
                result = new(ZScriptType.Double, fReg);
                return true;
            }
        }
        else if (tn is "int" or "uint" or "int8" or "uint8" or "int16" or "uint16" or "sbyte" or "byte" or "short" or "ushort")
        {
            long? val = (tn, mn) switch
            {
                ("int", "max") => int.MaxValue,
                ("int", "min") => int.MinValue,
                ("uint", "max") => uint.MaxValue,
                ("uint", "min") => 0,
                ("int8" or "sbyte", "max") => sbyte.MaxValue,
                ("int8" or "sbyte", "min") => sbyte.MinValue,
                ("uint8" or "byte", "max") => byte.MaxValue,
                ("uint8" or "byte", "min") => 0,
                ("int16" or "short", "max") => short.MaxValue,
                ("int16" or "short", "min") => short.MinValue,
                ("uint16" or "ushort", "max") => ushort.MaxValue,
                ("uint16" or "ushort", "min") => 0,
                _ => null
            };
            if (val.HasValue)
            {
                byte iReg = AllocReg(ZScriptRegKind.Int);
                Emit(VmInstruction.WithU16(VmOpcode.LoadIntConst, iReg, AddIntConst(val.Value)), line);
                result = new(tn.StartsWith('u') ? ZScriptType.UInt : ZScriptType.Int, iReg);
                return true;
            }
        }
        result = default;
        return false;
    }

    private ExprResult EmitBinaryValues(ZScriptBinaryOp op, ExprResult l, ExprResult r, int line)
    {
        // String concatenation `..`
        if (op == ZScriptBinaryOp.Concat)
        {
            var ls = Coerce(l, ZScriptType.String, line);
            var rs = Coerce(r, ZScriptType.String, line);
            byte dst = AllocReg(ZScriptRegKind.String);
            Emit(new VmInstruction(VmOpcode.ConcatS, dst, ls.Reg, rs.Reg), line);
            return new(ZScriptType.String, dst);
        }

        // Quaternion operations
        if (l.Type.Kind == ZScriptTypeKind.Quat && op == ZScriptBinaryOp.Mul)
        {
            if (r.Type.Kind == ZScriptTypeKind.Quat)
            {
                byte dst = AllocReg(ZScriptRegKind.Ref);
                Emit(new VmInstruction(VmOpcode.QuatMul, dst, l.Reg, r.Reg), line);
                return new(ZScriptType.Quat, dst, IsFreshValue: true);
            }
            if (r.Type.Kind == ZScriptTypeKind.Vector3)
            {
                byte dst = AllocReg(ZScriptRegKind.Ref);
                Emit(new VmInstruction(VmOpcode.QuatMulVec3, dst, l.Reg, r.Reg), line);
                return new(ZScriptType.Vector3, dst, IsFreshValue: true);
            }
        }

        // Vector math
        if (l.Type.IsVector || r.Type.IsVector)
        {
            switch (op)
            {
                case ZScriptBinaryOp.Add:
                {
                    byte dst = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.VecAdd, dst, l.Reg, r.Reg), line);
                    return new(l.Type, dst, IsFreshValue: true);
                }
                case ZScriptBinaryOp.Sub:
                {
                    byte dst = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.VecSub, dst, l.Reg, r.Reg), line);
                    return new(l.Type, dst, IsFreshValue: true);
                }
                case ZScriptBinaryOp.Mul:
                {
                    var vec = l.Type.IsVector ? l : r;
                    var scl = Coerce(l.Type.IsVector ? r : l, ZScriptType.Double, line);
                    byte dst = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.VecMulScalar, dst, vec.Reg, scl.Reg), line);
                    return new(vec.Type, dst, IsFreshValue: true);
                }
                case ZScriptBinaryOp.Div:
                {
                    var scl = Coerce(r, ZScriptType.Double, line);
                    byte dst = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.VecDivScalar, dst, l.Reg, scl.Reg), line);
                    return new(l.Type, dst, IsFreshValue: true);
                }
                case ZScriptBinaryOp.Dot:
                {
                    byte dst = AllocReg(ZScriptRegKind.Float);
                    Emit(new VmInstruction(VmOpcode.VecDot, dst, l.Reg, r.Reg), line);
                    return new(ZScriptType.Double, dst);
                }
                case ZScriptBinaryOp.Cross:
                {
                    byte dst = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.VecCross, dst, l.Reg, r.Reg), line);
                    return new(ZScriptType.Vector3, dst, IsFreshValue: true);
                }
                case ZScriptBinaryOp.Equal:
                case ZScriptBinaryOp.NotEqual:
                {
                    byte dst = AllocReg(ZScriptRegKind.Int);
                    Emit(new VmInstruction(VmOpcode.VecEq, dst, l.Reg, r.Reg), line);
                    if (op == ZScriptBinaryOp.NotEqual)
                    {
                        byte z = AllocReg(ZScriptRegKind.Int);
                        Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, z, 0), line);
                        Emit(new VmInstruction(VmOpcode.EqI, dst, dst, z), line);
                    }
                    return new(ZScriptType.Bool, dst);
                }
            }
        }

        // String & ClassRef-vs-Name/String comparisons (case-insensitive for Name and ClassRef per UZDoom)
        if (l.Type.Kind == ZScriptTypeKind.String || r.Type.Kind == ZScriptTypeKind.String ||
            (l.Type.Kind == ZScriptTypeKind.ClassRef && r.Type.Kind == ZScriptTypeKind.Name) ||
            (r.Type.Kind == ZScriptTypeKind.ClassRef && l.Type.Kind == ZScriptTypeKind.Name))
        {
            bool caseInsensitive = l.Type.Kind is ZScriptTypeKind.Name or ZScriptTypeKind.ClassRef ||
                                   r.Type.Kind is ZScriptTypeKind.Name or ZScriptTypeKind.ClassRef;
            var ls = Coerce(l, ZScriptType.String, line);
            var rs = Coerce(r, ZScriptType.String, line);
            byte dst = AllocReg(ZScriptRegKind.Int);
            var eqOp = caseInsensitive ? VmOpcode.EqSNoCase : VmOpcode.EqS;
            switch (op)
            {
                case ZScriptBinaryOp.Equal: Emit(new VmInstruction(eqOp, dst, ls.Reg, rs.Reg), line); return new(ZScriptType.Bool, dst);
                case ZScriptBinaryOp.ApproxEqual: Emit(new VmInstruction(VmOpcode.EqSNoCase, dst, ls.Reg, rs.Reg), line); return new(ZScriptType.Bool, dst);
                case ZScriptBinaryOp.NotEqual:
                    Emit(new VmInstruction(eqOp, dst, ls.Reg, rs.Reg), line);
                    byte z = AllocReg(ZScriptRegKind.Int);
                    Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, z, 0), line);
                    Emit(new VmInstruction(VmOpcode.EqI, dst, dst, z), line);
                    return new(ZScriptType.Bool, dst);
                case ZScriptBinaryOp.Less: Emit(new VmInstruction(VmOpcode.LtS, dst, ls.Reg, rs.Reg), line); return new(ZScriptType.Bool, dst);
                case ZScriptBinaryOp.LessEq: Emit(new VmInstruction(VmOpcode.LeS, dst, ls.Reg, rs.Reg), line); return new(ZScriptType.Bool, dst);
                case ZScriptBinaryOp.Greater: Emit(new VmInstruction(VmOpcode.LtS, dst, rs.Reg, ls.Reg), line); return new(ZScriptType.Bool, dst);
                case ZScriptBinaryOp.GreaterEq: Emit(new VmInstruction(VmOpcode.LeS, dst, rs.Reg, ls.Reg), line); return new(ZScriptType.Bool, dst);
                case ZScriptBinaryOp.LtEqGt: Emit(new VmInstruction(VmOpcode.Cmp3S, dst, ls.Reg, rs.Reg), line); return new(ZScriptType.Int, dst);
                case ZScriptBinaryOp.LtGtEq: Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, dst, 1), line); return new(ZScriptType.Bool, dst);
            }
        }

        // Reference equality (null checks, object/class comparisons)
        if (l.RegKind == ZScriptRegKind.Ref || r.RegKind == ZScriptRegKind.Ref)
        {
            byte dst = AllocReg(ZScriptRegKind.Int);
            Emit(new VmInstruction(op == ZScriptBinaryOp.NotEqual ? VmOpcode.NeA : VmOpcode.EqA, dst, l.Reg, r.Reg), line);
            return new(ZScriptType.Bool, dst);
        }

        // Floating-point arithmetic & comparisons
        bool useFloat = l.Type.Kind == ZScriptTypeKind.Double || r.Type.Kind == ZScriptTypeKind.Double || op == ZScriptBinaryOp.Pow;
        if (useFloat)
        {
            var lf = Coerce(l, ZScriptType.Double, line);
            var rf = Coerce(r, ZScriptType.Double, line);
            switch (op)
            {
                case ZScriptBinaryOp.Add: return EmitFloatBin(VmOpcode.AddF, lf.Reg, rf.Reg, line);
                case ZScriptBinaryOp.Sub: return EmitFloatBin(VmOpcode.SubF, lf.Reg, rf.Reg, line);
                case ZScriptBinaryOp.Mul: return EmitFloatBin(VmOpcode.MulF, lf.Reg, rf.Reg, line);
                case ZScriptBinaryOp.Div: return EmitFloatBin(VmOpcode.DivF, lf.Reg, rf.Reg, line);
                case ZScriptBinaryOp.Mod: return EmitFloatBin(VmOpcode.ModF, lf.Reg, rf.Reg, line);
                case ZScriptBinaryOp.Pow: return EmitFloatBin(VmOpcode.PowF, lf.Reg, rf.Reg, line);
                case ZScriptBinaryOp.Equal: return EmitCmp(VmOpcode.EqF, lf.Reg, rf.Reg, line);
                case ZScriptBinaryOp.NotEqual: return EmitCmp(VmOpcode.NeF, lf.Reg, rf.Reg, line);
                case ZScriptBinaryOp.ApproxEqual: return EmitCmp(VmOpcode.ApproxEqF, lf.Reg, rf.Reg, line);
                case ZScriptBinaryOp.Less: return EmitCmp(VmOpcode.LtF, lf.Reg, rf.Reg, line);
                case ZScriptBinaryOp.LessEq: return EmitCmp(VmOpcode.LeF, lf.Reg, rf.Reg, line);
                case ZScriptBinaryOp.Greater: return EmitCmp(VmOpcode.LtF, rf.Reg, lf.Reg, line);
                case ZScriptBinaryOp.GreaterEq: return EmitCmp(VmOpcode.LeF, rf.Reg, lf.Reg, line);
                case ZScriptBinaryOp.LtEqGt: return EmitIntBin(VmOpcode.Cmp3F, lf.Reg, rf.Reg, line);
                case ZScriptBinaryOp.LtGtEq: return EmitCmp(VmOpcode.OrderedF, lf.Reg, rf.Reg, line);
            }
        }

        // Integer arithmetic, bitwise & comparisons
        var li = Coerce(l, ZScriptType.Int, line);
        var ri = Coerce(r, ZScriptType.Int, line);
        bool unsigned = l.Type.Kind == ZScriptTypeKind.UInt && r.Type.Kind == ZScriptTypeKind.UInt;
        switch (op)
        {
            case ZScriptBinaryOp.Add: return EmitIntBin(VmOpcode.AddI, li.Reg, ri.Reg, line);
            case ZScriptBinaryOp.Sub: return EmitIntBin(VmOpcode.SubI, li.Reg, ri.Reg, line);
            case ZScriptBinaryOp.Mul: return EmitIntBin(VmOpcode.MulI, li.Reg, ri.Reg, line);
            case ZScriptBinaryOp.Div: return EmitIntBin(unsigned ? VmOpcode.DivU : VmOpcode.DivI, li.Reg, ri.Reg, line);
            case ZScriptBinaryOp.Mod: return EmitIntBin(unsigned ? VmOpcode.ModU : VmOpcode.ModI, li.Reg, ri.Reg, line);
            case ZScriptBinaryOp.BitAnd: return EmitIntBin(VmOpcode.AndI, li.Reg, ri.Reg, line);
            case ZScriptBinaryOp.BitOr: return EmitIntBin(VmOpcode.OrI, li.Reg, ri.Reg, line);
            case ZScriptBinaryOp.BitXor: return EmitIntBin(VmOpcode.XorI, li.Reg, ri.Reg, line);
            case ZScriptBinaryOp.ShiftLeft: return EmitIntBin(VmOpcode.ShlI, li.Reg, ri.Reg, line);
            case ZScriptBinaryOp.ShiftRight: return EmitIntBin(VmOpcode.ShrI, li.Reg, ri.Reg, line);
            case ZScriptBinaryOp.UnsignedShiftRight: return EmitIntBin(VmOpcode.UShrI, li.Reg, ri.Reg, line);
            case ZScriptBinaryOp.Equal:
            case ZScriptBinaryOp.ApproxEqual:
                return EmitCmp(VmOpcode.EqI, li.Reg, ri.Reg, line);
            case ZScriptBinaryOp.NotEqual: return EmitCmp(VmOpcode.NeI, li.Reg, ri.Reg, line);
            case ZScriptBinaryOp.Less: return EmitCmp(unsigned ? VmOpcode.LtU : VmOpcode.LtI, li.Reg, ri.Reg, line);
            case ZScriptBinaryOp.LessEq: return EmitCmp(unsigned ? VmOpcode.LeU : VmOpcode.LeI, li.Reg, ri.Reg, line);
            case ZScriptBinaryOp.Greater: return EmitCmp(unsigned ? VmOpcode.LtU : VmOpcode.LtI, ri.Reg, li.Reg, line);
            case ZScriptBinaryOp.GreaterEq: return EmitCmp(unsigned ? VmOpcode.LeU : VmOpcode.LeI, ri.Reg, li.Reg, line);
            case ZScriptBinaryOp.LtEqGt: return EmitIntBin(VmOpcode.Cmp3I, li.Reg, ri.Reg, line);
            case ZScriptBinaryOp.LtGtEq:
            {
                byte t = AllocReg(ZScriptRegKind.Int);
                Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, t, 1), line);
                return new(ZScriptType.Bool, t);
            }
            default: return EmitIntBin(VmOpcode.AddI, li.Reg, ri.Reg, line);
        }
    }

    private void EmitAssignTarget(ZScriptExpr target, ExprResult val, int line)
    {
        switch (target)
        {
            case IdentifierExpr id:
            {
                var local = FindLocal(id.Name);
                if (local != null)
                {
                    var coerced = Coerce(val, local.Type, line);
                    if (NeedsValueClone(local.Type) && !coerced.IsFreshValue)
                        Emit(new VmInstruction(VmOpcode.VecClone, local.Reg, coerced.Reg), line);
                    else
                        EmitMove(local.Type.RegKind, local.Reg, coerced.Reg, line);
                    return;
                }
                var field = m_class.FindField(id.Name);
                if (field != null)
                {
                    if (field.IsStatic)
                    {
                        EmitFieldWrite(0, field, val, line);
                        return;
                    }
                    if (!m_method.IsStatic)
                    {
                        byte hostReg = (m_method.IsAction && m_class.IsInventory && !field.IsNative) ? m_invokerRegA : m_selfRegA;
                        EmitFieldWrite(hostReg, field, val, line);
                        return;
                    }
                }
                break;
            }
            case MemberAccessExpr mem:
            {
                string memberLower = mem.MemberName.ToLowerInvariant();
                bool isSwizzle = memberLower.Length is >= 1 and <= 4 && IsVectorSwizzle(memberLower);

                // Vector field component / swizzle mutation (e.g. owner.vel.xy *= 0, hpup.vel.x = ..., vel.z += ..., curBlood.xy = ...)
                // Native vector getters return a fresh/cached ZScriptVec copy and script vector fields may hold SharedZero,
                // so mutate and write back (or use direct Actor scalar fast fields when available).
                if (isSwizzle && mem.Target is MemberAccessExpr vecMem)
                {
                    var host = EmitExpr(vecMem.Target);
                    if (host.Type.ClassDef != null)
                    {
                        var field = host.Type.ClassDef.FindField(vecMem.MemberName);
                        if (field != null && field.Type.IsVector)
                        {
                            EmitVectorFieldSwizzleAssign(host.Reg, field, memberLower, val, line, host.Type.IsReadOnly);
                            return;
                        }
                    }
                }
                else if (isSwizzle && mem.Target is IdentifierExpr vecId && FindLocal(vecId.Name) == null && !m_method.IsStatic)
                {
                    var field = m_class.FindField(vecId.Name);
                    if (field != null && field.Type.IsVector)
                    {
                        byte hostReg = field.IsStatic
                            ? (byte)0
                            : (m_method.IsAction && m_class.IsInventory && !field.IsNative ? m_invokerRegA : m_selfRegA);
                        EmitVectorFieldSwizzleAssign(hostReg, field, memberLower, val, line, isReadOnlyHost: false);
                        return;
                    }
                }

                var obj = EmitExpr(mem.Target);
                if (obj.Type.IsVector && isSwizzle)
                {
                    EmitVectorRegSwizzleAssign(obj.Reg, memberLower, val, line);
                    return;
                }
                if (obj.Type.Kind == ZScriptTypeKind.ClassRef && obj.Type.ClassDef != null)
                {
                    var staticField = obj.Type.ClassDef.FindField(mem.MemberName);
                    if (staticField != null && (staticField.IsStatic || staticField.IsNative))
                    {
                        EmitFieldWrite(0, staticField, val, line);
                        return;
                    }
                }
                if (obj.Type.ClassDef != null)
                {
                    var field = obj.Type.ClassDef.FindField(mem.MemberName);
                    if (field != null)
                    {
                        EmitFieldWrite(field.IsStatic ? (byte)0 : obj.Reg, field, val, line, obj.Type.IsReadOnly);
                        return;
                    }
                }
                break;
            }
            case IndexExpr idx:
            {
                var container = EmitExpr(idx.Target);
                if (container.Type.Kind == ZScriptTypeKind.Map)
                {
                    var keyType = container.Type.KeyType ?? ZScriptType.String;
                    var valType = container.Type.ElementType ?? val.Type;
                    var k = Coerce(EmitExpr(idx.Index), keyType, line);
                    var coercedVal = Coerce(val, valType, line);
                    byte vReg = coercedVal.Reg;
                    if (NeedsValueClone(valType) && !coercedVal.IsFreshValue)
                    {
                        vReg = AllocReg(ZScriptRegKind.Ref);
                        Emit(new VmInstruction(VmOpcode.VecClone, vReg, coercedVal.Reg), line);
                    }
                    PushParam(k, line);
                    PushParam(new ExprResult(valType, vReg), line);
                    Emit(new VmInstruction(VmOpcode.CallMapMethod, 2, container.Reg, ZScriptVm.MapInsert), line);
                    break;
                }
                var i = Coerce(EmitExpr(idx.Index), ZScriptType.Int, line);
                var elem = container.Type.ElementType ?? val.Type;
                var coerced = Coerce(val, elem, line);
                byte srcReg = coerced.Reg;
                if (NeedsValueClone(elem) && !coerced.IsFreshValue)
                {
                    srcReg = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.VecClone, srcReg, coerced.Reg), line);
                }
                var setOp = elem.RegKind switch
                {
                    ZScriptRegKind.Int => VmOpcode.ArraySetD,
                    ZScriptRegKind.Float => VmOpcode.ArraySetF,
                    ZScriptRegKind.String => VmOpcode.ArraySetS,
                    _ => VmOpcode.ArraySetA
                };
                Emit(new VmInstruction(setOp, container.Reg, i.Reg, srcReg), line);
                break;
            }
        }
    }

    private ExprResult EmitTernary(TernaryExpr tern)
    {
        int line = tern.Location.Line;
        var cond = ToBool(EmitExpr(tern.Condition), line);
        int jmpElse = Emit(VmInstruction.WithS16(VmOpcode.JmpIfFalse, cond.Reg, 0), line);
        var thenRes = EmitExpr(tern.ThenExpr);
        byte dst = AllocReg(thenRes.RegKind);
        EmitMove(thenRes.RegKind, dst, thenRes.Reg, line);
        int jmpEnd = Emit(VmInstruction.WithS24(VmOpcode.Jmp, 0), line);
        PatchS16(jmpElse, m_code.Count - (jmpElse + 1));
        var elseRes = Coerce(EmitExpr(tern.ElseExpr), thenRes.Type, line);
        EmitMove(thenRes.RegKind, dst, elseRes.Reg, line);
        PatchS24(jmpEnd, m_code.Count - (jmpEnd + 1));
        return new(thenRes.Type, dst);
    }

    private ExprResult EmitMultiAssign(MultiAssignExpr multi)
    {
        int line = multi.Location.Line;
        var types = EmitCallReturningTypes(multi.Value);
        ExprResult first = new(ZScriptType.Int, 0);
        for (int i = 0; i < multi.Targets.Count; i++)
        {
            var t = i < types.Count ? types[i] : ZScriptType.Int;
            if (t.Kind == ZScriptTypeKind.Void) t = ZScriptType.Int;
            byte reg = AllocReg(t.RegKind);
            EmitGetRet(t.RegKind, reg, (byte)i, line);
            var res = new ExprResult(t, reg);
            EmitAssignTarget(multi.Targets[i], res, line);
            if (i == 0) first = res;
        }
        return first;
    }

    private ExprResult EmitVectorLiteral(VectorLiteralExpr vec)
    {
        int line = vec.Location.Line;
        if (vec.Components.Count == 0)
            return default;

        // ZScript vector literals flatten nested vector components, e.g.
        // (pos.xy, viewz) -> Vector3(pos.x, pos.y, viewz) and (speed, vel2) -> Vector3(speed, vel2.x, vel2.y).
        Span<byte> scalarRegs = stackalloc byte[4];
        int scalarCount = 0;
        for (int i = 0; i < vec.Components.Count && scalarCount < 4; i++)
        {
            var elem = EmitExpr(vec.Components[i]);
            int vecComps = elem.Type.Kind switch
            {
                ZScriptTypeKind.Vector2 => 2,
                ZScriptTypeKind.Vector3 => 3,
                ZScriptTypeKind.Vector4 => 4,
                _ => 0
            };
            if (vecComps > 0)
            {
                for (int c = 0; c < vecComps && scalarCount < 4; c++)
                {
                    byte compReg = AllocReg(ZScriptRegKind.Float);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, compReg, elem.Reg, (byte)c), line);
                    scalarRegs[scalarCount++] = compReg;
                }
            }
            else
            {
                scalarRegs[scalarCount++] = Coerce(elem, ZScriptType.Double, line).Reg;
            }
        }

        if (scalarCount == 2)
        {
            byte dst = AllocReg(ZScriptRegKind.Ref);
            Emit(new VmInstruction(VmOpcode.MakeVec2, dst, scalarRegs[0], scalarRegs[1]), line);
            return new(ZScriptType.Vector2, dst, IsFreshValue: true);
        }
        if (scalarCount == 3)
        {
            // MakeVec3 expects contiguous f[B], f[B+1] and f[C]
            byte f0 = AllocReg(ZScriptRegKind.Float);
            byte f1 = AllocReg(ZScriptRegKind.Float);
            Emit(new VmInstruction(VmOpcode.MoveF, f0, scalarRegs[0]), line);
            Emit(new VmInstruction(VmOpcode.MoveF, f1, scalarRegs[1]), line);
            byte dst = AllocReg(ZScriptRegKind.Ref);
            Emit(new VmInstruction(VmOpcode.MakeVec3, dst, f0, scalarRegs[2]), line);
            return new(ZScriptType.Vector3, dst, IsFreshValue: true);
        }
        if (scalarCount >= 4)
        {
            byte f0 = AllocReg(ZScriptRegKind.Float);
            byte f1 = AllocReg(ZScriptRegKind.Float);
            byte f2 = AllocReg(ZScriptRegKind.Float);
            Emit(new VmInstruction(VmOpcode.MoveF, f0, scalarRegs[0]), line);
            Emit(new VmInstruction(VmOpcode.MoveF, f1, scalarRegs[1]), line);
            Emit(new VmInstruction(VmOpcode.MoveF, f2, scalarRegs[2]), line);
            byte dst = AllocReg(ZScriptRegKind.Ref);
            Emit(new VmInstruction(VmOpcode.MakeVec4, dst, f0, scalarRegs[3]), line);
            return new(ZScriptType.Vector4, dst, IsFreshValue: true);
        }
        return EmitExpr(vec.Components[0]);
    }

    private ExprResult EmitCast(CastExpr cast)
    {
        int line = cast.Location.Line;
        var targetType = m_compiler.ResolveType(cast.TargetType, m_class);
        var operand = EmitExpr(cast.Operand);

        if ((targetType.Kind == ZScriptTypeKind.Object || targetType.Kind == ZScriptTypeKind.Struct) && targetType.ClassDef != null)
        {
            byte dst = AllocReg(ZScriptRegKind.Ref);
            Emit(new VmInstruction(VmOpcode.DynCastObj, dst, operand.Reg, AddRefConstByte(targetType.ClassDef, line)), line);
            return new(targetType, dst);
        }
        if (targetType.Kind == ZScriptTypeKind.ClassRef)
        {
            byte dst = AllocReg(ZScriptRegKind.Ref);
            byte targetConst = AddRefConstByte(targetType.ClassDef, line);
            if (operand.Type.Kind is ZScriptTypeKind.String or ZScriptTypeKind.Name)
            {
                var strOp = Coerce(operand, ZScriptType.String, line);
                Emit(new VmInstruction(VmOpcode.CastStrToClass, dst, strOp.Reg, targetConst), line);
            }
            else
            {
                Emit(new VmInstruction(VmOpcode.DynCastClass, dst, operand.Reg, targetConst), line);
            }
            return new(targetType, dst);
        }
        return Coerce(operand, targetType, line);
    }

    private ExprResult EmitIsExpr(IsExpr isExpr)
    {
        int line = isExpr.Location.Line;
        var operand = EmitExpr(isExpr.Operand);
        byte dst = AllocReg(ZScriptRegKind.Int);

        if (isExpr.TargetExpr != null)
        {
            var rhs = EmitExpr(isExpr.TargetExpr);
            var rhsRef = Coerce(rhs, ZScriptType.ForClassRef(null), line);
            Emit(new VmInstruction(VmOpcode.IsTypeDyn, dst, operand.Reg, rhsRef.Reg), line);
            return new(ZScriptType.Bool, dst);
        }

        if (isExpr.TargetType is NamedTypeRef namedVar && FindLocal(namedVar.Name) is { } localVar && localVar.Type.Kind == ZScriptTypeKind.ClassRef)
        {
            Emit(new VmInstruction(VmOpcode.IsTypeDyn, dst, operand.Reg, localVar.Reg), line);
            return new(ZScriptType.Bool, dst);
        }

        var targetType = isExpr.TargetType != null ? m_compiler.ResolveType(isExpr.TargetType, m_class) : ZScriptType.Null;
        if (targetType.ClassDef != null)
            Emit(new VmInstruction(VmOpcode.IsType, dst, operand.Reg, AddRefConstByte(targetType.ClassDef, line)), line);
        else if (isExpr.TargetType is NamedTypeRef named)
            Emit(new VmInstruction(VmOpcode.IsType, dst, operand.Reg, AddRefConstByte(named.Name, line)), line);
        else
            Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, dst, 0), line);
        return new(ZScriptType.Bool, dst);
    }

    // =========================================================================
    // Calls & Built-in Intrinsics
    // =========================================================================

    private List<ZScriptType> EmitCallReturningTypes(ZScriptExpr expr)
    {
        if (expr is CallExpr call)
        {
            var types = EmitCallCore(call);
            return types;
        }
        var single = EmitExpr(expr);
        return [single.Type];
    }

    private ExprResult EmitCall(CallExpr call)
    {
        int line = call.Location.Line;
        m_lastDirectResult = null;
        var types = EmitCallCore(call);
        if (m_lastDirectResult.HasValue)
        {
            var direct = m_lastDirectResult.Value;
            m_lastDirectResult = null;
            return direct;
        }
        if (types.Count == 0 || types[0].Kind == ZScriptTypeKind.Void)
            return new(ZScriptType.Void, 0);

        byte dst = AllocReg(types[0].RegKind);
        EmitGetRet(types[0].RegKind, dst, 0, line);
        return new(types[0], dst);
    }

    private List<ZScriptType> EmitCallCore(CallExpr call)
    {
        int line = call.Location.Line;

        // 0. Named RNG syntax: random[RngName](min, max) / frandom[RngName](min, max) / randompick[RngName](...) / cfrandom[RngName](...)
        if (call.Callee is IndexExpr rngIdx && rngIdx.Target is IdentifierExpr rngId)
        {
            string? lookup = rngId.Name.ToLowerInvariant() switch
            {
                "random" or "random2" or "crandom" => "Random",
                "frandom" or "cfrandom" => "FRandom",
                "randompick" or "crandompick" => "RandomPick",
                "frandompick" or "cfrandompick" => "FRandomPick",
                _ => null
            };
            if (lookup != null)
            {
                var rngMethod = m_program.FindClass("Object")?.FindMethod(lookup);
                if (rngMethod != null)
                    return EmitMethodInvocation(rngMethod, 0, isSuper: false, call.Arguments, line);
            }
        }

        // 1. Direct identifier call: Color(r,g,b), class cast `Actor(x)`, `new("Foo")`, intrinsic, or method on `self`
        if (call.Callee is IdentifierExpr id)
        {
            // Color(r, g, b) or Color(a, r, g, b) constructor
            if (id.Name.Equals("color", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count is 3 or 4)
            {
                bool hasAlpha = call.Arguments.Count == 4;
                var aVal = hasAlpha ? Coerce(EmitExpr(call.Arguments[0].Value), ZScriptType.Int, line) : default;
                var rVal = Coerce(EmitExpr(call.Arguments[hasAlpha ? 1 : 0].Value), ZScriptType.Int, line);
                var gVal = Coerce(EmitExpr(call.Arguments[hasAlpha ? 2 : 1].Value), ZScriptType.Int, line);
                var bVal = Coerce(EmitExpr(call.Arguments[hasAlpha ? 3 : 2].Value), ZScriptType.Int, line);

                byte mask = AllocReg(ZScriptRegKind.Int);
                byte s24 = AllocReg(ZScriptRegKind.Int);
                byte s16 = AllocReg(ZScriptRegKind.Int);
                byte s8 = AllocReg(ZScriptRegKind.Int);
                Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, mask, 0xFF), line);
                Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, s24, 24), line);
                Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, s16, 16), line);
                Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, s8, 8), line);

                byte aReg = AllocReg(ZScriptRegKind.Int);
                if (hasAlpha) Emit(new VmInstruction(VmOpcode.AndI, aReg, aVal.Reg, mask), line);
                else Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, aReg, 0xFF), line);
                Emit(new VmInstruction(VmOpcode.ShlI, aReg, aReg, s24), line);

                byte rReg = AllocReg(ZScriptRegKind.Int);
                Emit(new VmInstruction(VmOpcode.AndI, rReg, rVal.Reg, mask), line);
                Emit(new VmInstruction(VmOpcode.ShlI, rReg, rReg, s16), line);

                byte gReg = AllocReg(ZScriptRegKind.Int);
                Emit(new VmInstruction(VmOpcode.AndI, gReg, gVal.Reg, mask), line);
                Emit(new VmInstruction(VmOpcode.ShlI, gReg, gReg, s8), line);

                byte bReg = AllocReg(ZScriptRegKind.Int);
                Emit(new VmInstruction(VmOpcode.AndI, bReg, bVal.Reg, mask), line);

                byte dst = AllocReg(ZScriptRegKind.Int);
                Emit(new VmInstruction(VmOpcode.OrI, dst, aReg, rReg), line);
                Emit(new VmInstruction(VmOpcode.OrI, dst, dst, gReg), line);
                Emit(new VmInstruction(VmOpcode.OrI, dst, dst, bReg), line);
                return EmitDirectSingleResult(new(ZScriptType.Color, dst), line);
            }

            // Dynamic cast syntax: ClassName(expr)
            if (call.Arguments.Count == 1 && call.Arguments[0].Name == null &&
                (m_class.FindNestedStruct(id.Name) ?? m_program.FindClass(id.Name)) is { } castCls)
            {
                var operand = EmitExpr(call.Arguments[0].Value);
                byte dst = AllocReg(ZScriptRegKind.Ref);
                Emit(new VmInstruction(VmOpcode.DynCastObj, dst, operand.Reg, AddRefConstByte(castCls, line)), line);
                return EmitDirectSingleResult(new(ZScriptType.ForClass(castCls), dst), line);
            }

            // Built-in `new("ClassName")` or dynamic `new(clsVar)` / `new(strVar)`
            if (id.Name.Equals("new", StringComparison.OrdinalIgnoreCase) && call.Arguments.Count == 1)
            {
                if (call.Arguments[0].Value is StringLiteralExpr clsStr &&
                    (m_class.FindNestedStruct(clsStr.Value) ?? m_program.FindClass(clsStr.Value)) is { } newCls)
                {
                    byte dst = AllocReg(ZScriptRegKind.Ref);
                    Emit(VmInstruction.WithU16(VmOpcode.NewObj, dst, AddRefConst(newCls)), line);
                    return EmitDirectSingleResult(new(ZScriptType.ForClass(newCls), dst), line);
                }

                var argVal = EmitExpr(call.Arguments[0].Value);
                var objCls = m_program.FindClass("Object");
                if (argVal.Type.Kind == ZScriptTypeKind.ClassRef)
                {
                    byte dst = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.NewObjDyn, dst, argVal.Reg, 0), line);
                    var retCls = argVal.Type.ClassDef ?? objCls;
                    return EmitDirectSingleResult(new(retCls != null ? ZScriptType.ForClass(retCls) : ZScriptType.Null, dst), line);
                }
                else
                {
                    var strVal = Coerce(argVal, ZScriptType.String, line);
                    byte dst = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.NewObjDyn, dst, strVal.Reg, 1), line);
                    return EmitDirectSingleResult(new(objCls != null ? ZScriptType.ForClass(objCls) : ZScriptType.Null, dst), line);
                }
            }

            // Math & global intrinsics
            if (TryEmitGlobalIntrinsic(id.Name, call.Arguments, line, out var intrRes))
                return EmitDirectSingleResult(intrRes, line);

            // Fuse `SetOrigin(Vec3Offset(dx, dy, dz), moving)` on Actor to avoid allocating a throwaway ZScriptVec3
            if (id.Name.Equals("SetOrigin", StringComparison.OrdinalIgnoreCase) &&
                !m_method.IsStatic &&
                call.Arguments.Count is 1 or 2 &&
                call.Arguments[0].Name == null &&
                (call.Arguments.Count == 1 || call.Arguments[1].Name == null) &&
                call.Arguments[0].Value is CallExpr innerOffsetCall &&
                innerOffsetCall.Callee is IdentifierExpr innerOffsetId &&
                innerOffsetId.Name.Equals("Vec3Offset", StringComparison.OrdinalIgnoreCase) &&
                innerOffsetCall.Arguments.Count == 3 &&
                innerOffsetCall.Arguments[0].Name == null &&
                innerOffsetCall.Arguments[1].Name == null &&
                innerOffsetCall.Arguments[2].Name == null &&
                m_class.FindMethod("SetOrigin")?.NativeImpl != null &&
                m_class.FindMethod("Vec3Offset")?.NativeImpl != null)
            {
                var dx = Coerce(EmitExpr(innerOffsetCall.Arguments[0].Value), ZScriptType.Double, line);
                var dy = Coerce(EmitExpr(innerOffsetCall.Arguments[1].Value), ZScriptType.Double, line);
                var dz = Coerce(EmitExpr(innerOffsetCall.Arguments[2].Value), ZScriptType.Double, line);
                ExprResult moving;
                if (call.Arguments.Count == 2)
                {
                    moving = ToBool(EmitExpr(call.Arguments[1].Value), line);
                }
                else
                {
                    byte z = AllocReg(ZScriptRegKind.Int);
                    Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, z, 0), line);
                    moving = new(ZScriptType.Bool, z);
                }
                PushParam(dx, line);
                PushParam(dy, line);
                PushParam(dz, line);
                PushParam(moving, line);
                Emit(new VmInstruction(VmOpcode.CallStatic, AddRefConstByte(ActorSetOriginOffsetMethod, line), 4, m_selfRegA), line);
                return [ZScriptType.Void];
            }

            // Method on current class (or static method on current class / Object)
            var method = m_class.FindMethod(id.Name) ?? m_program.FindClass("Object")?.FindMethod(id.Name);
            if (method != null)
                return EmitMethodInvocation(method, m_selfRegA, isSuper: false, call.Arguments, line, receiverClass: m_class);

            // ZDoom line/action specials callable directly on Actors (matching UZDoom zcc_compile_doom.cpp)
            if (!m_method.IsStatic && m_class.IsDescendantOf("Actor"))
            {
                var lineSpecial = ZDoomActions.ParseZDoomAction(id.Name);
                if (lineSpecial != ZDoomLineSpecialType.None &&
                    m_program.FindClass("Actor")?.FindMethod("__ExecuteActionSpecial") is { } execSpecial)
                {
                    return EmitActionSpecialCall(execSpecial, lineSpecial, m_selfRegA, call.Arguments, line);
                }
            }
        }

        // 2. Super.Method(...)
        if (call.Callee is MemberAccessExpr superMem && superMem.Target is SuperExpr)
        {
            var superMethod = m_class.FindSuperMethod(superMem.MemberName);
            if (superMethod != null)
                return EmitMethodInvocation(superMethod, m_selfRegA, isSuper: true, call.Arguments, line);
            return [];
        }

        // 3. Static call on class or built-in type: String.Format(...), Console.Printf(...), Actor.Spawn(...), Quat.FromAngles(...)
        if (call.Callee is MemberAccessExpr staticMem && staticMem.Target is IdentifierExpr typeId)
        {
            if (typeId.Name.Equals("String", StringComparison.OrdinalIgnoreCase) && staticMem.MemberName.Equals("Format", StringComparison.OrdinalIgnoreCase))
            {
                foreach (var a in call.Arguments)
                {
                    var mark = SaveTempMark();
                    var argRes = EmitExpr(a.Value);
                    if (argRes.Type.Kind == ZScriptTypeKind.Name)
                        argRes = Coerce(argRes, ZScriptType.String, line);
                    PushParam(argRes, line);
                    RestoreTempMark(mark);
                }
                byte dummy = AllocReg(ZScriptRegKind.String);
                Emit(new VmInstruction(VmOpcode.CallStringMethod, (byte)call.Arguments.Count, dummy, ZScriptVm.StrFormat), line);
                return [ZScriptType.String];
            }

            if ((m_class.FindNestedStruct(typeId.Name) ?? m_program.FindClass(typeId.Name)) is { } targetCls &&
                FindLocal(typeId.Name) == null && m_class.FindField(typeId.Name) == null)
            {
                var targetMethod = targetCls.FindMethod(staticMem.MemberName);
                if (targetMethod != null)
                {
                    bool isQualifiedBaseCall = !targetMethod.IsStatic && !m_method.IsStatic;
                    return EmitMethodInvocation(
                        targetMethod,
                        isQualifiedBaseCall ? m_selfRegA : (byte)0,
                        isSuper: isQualifiedBaseCall,
                        call.Arguments,
                        line);
                }
            }
        }

        // 4. Member call: receiver.Method(...)
        if (call.Callee is MemberAccessExpr mem)
        {
            var recv = EmitExpr(mem.Target);

            // Vector / Quat instance methods
            if (recv.Type.IsVector)
            {
                string vn = mem.MemberName.ToLowerInvariant();
                if (vn == "length")
                {
                    byte dst = AllocReg(ZScriptRegKind.Float);
                    Emit(new VmInstruction(VmOpcode.VecLen, dst, recv.Reg), line);
                    return EmitDirectSingleResult(new(ZScriptType.Double, dst), line);
                }
                if (vn == "lengthsquared")
                {
                    byte dst = AllocReg(ZScriptRegKind.Float);
                    Emit(new VmInstruction(VmOpcode.VecDot, dst, recv.Reg, recv.Reg), line);
                    return EmitDirectSingleResult(new(ZScriptType.Double, dst), line);
                }
                if (vn == "unit")
                {
                    byte dst = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.VecUnit, dst, recv.Reg), line);
                    return EmitDirectSingleResult(new(recv.Type, dst, IsFreshValue: true), line);
                }
                if (recv.Type.Kind == ZScriptTypeKind.Vector2 && vn == "plusz" && call.Arguments.Count >= 1)
                {
                    var zVal = Coerce(EmitExpr(call.Arguments[0].Value), ZScriptType.Double, line);
                    byte xReg = AllocReg(ZScriptRegKind.Float);
                    byte yReg = AllocReg(ZScriptRegKind.Float);
                    byte zReg = AllocReg(ZScriptRegKind.Float);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, xReg, recv.Reg, 0), line);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, yReg, recv.Reg, 1), line);
                    Emit(new VmInstruction(VmOpcode.MoveF, zReg, zVal.Reg), line);
                    byte dst = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.MakeVec3, dst, xReg, zReg), line);
                    return EmitDirectSingleResult(new(ZScriptType.Vector3, dst, IsFreshValue: true), line);
                }
                if (recv.Type.Kind == ZScriptTypeKind.Vector3 && vn == "plusz" && call.Arguments.Count >= 1)
                {
                    var zAdd = Coerce(EmitExpr(call.Arguments[0].Value), ZScriptType.Double, line);
                    byte xReg = AllocReg(ZScriptRegKind.Float);
                    byte yReg = AllocReg(ZScriptRegKind.Float);
                    byte zReg = AllocReg(ZScriptRegKind.Float);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, xReg, recv.Reg, 0), line);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, yReg, recv.Reg, 1), line);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, zReg, recv.Reg, 2), line);
                    Emit(new VmInstruction(VmOpcode.AddF, zReg, zReg, zAdd.Reg), line);
                    byte dst = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.MakeVec3, dst, xReg, zReg), line);
                    return EmitDirectSingleResult(new(ZScriptType.Vector3, dst, IsFreshValue: true), line);
                }
                if (recv.Type.Kind == ZScriptTypeKind.Vector2 && vn == "angle")
                {
                    byte xReg = AllocReg(ZScriptRegKind.Float);
                    byte yReg = AllocReg(ZScriptRegKind.Float);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, xReg, recv.Reg, 0), line);
                    Emit(new VmInstruction(VmOpcode.VecGetComp, yReg, recv.Reg, 1), line);
                    byte dst = AllocReg(ZScriptRegKind.Float);
                    Emit(new VmInstruction(VmOpcode.Atan2Deg, dst, yReg, xReg), line);
                    return EmitDirectSingleResult(new(ZScriptType.Double, dst), line);
                }
                if (recv.Type.Kind == ZScriptTypeKind.Quat && vn == "conjugate")
                {
                    byte dst = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.QuatConj, dst, recv.Reg), line);
                    return EmitDirectSingleResult(new(ZScriptType.Quat, dst, IsFreshValue: true), line);
                }
                if (recv.Type.Kind == ZScriptTypeKind.Quat && vn == "inverse")
                {
                    byte conj = AllocReg(ZScriptRegKind.Ref);
                    byte lenSq = AllocReg(ZScriptRegKind.Float);
                    byte dst = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.QuatConj, conj, recv.Reg), line);
                    Emit(new VmInstruction(VmOpcode.VecDot, lenSq, recv.Reg, recv.Reg), line);
                    Emit(new VmInstruction(VmOpcode.VecDivScalar, dst, conj, lenSq), line);
                    return EmitDirectSingleResult(new(ZScriptType.Quat, dst, IsFreshValue: true), line);
                }
            }

            // Array<T> methods
            if (recv.Type.Kind == ZScriptTypeKind.Array)
                return EmitArrayMethodCall(recv, mem.MemberName, call.Arguments, line);

            // Map<K,V> methods
            if (recv.Type.Kind == ZScriptTypeKind.Map)
                return EmitMapMethodCall(recv, mem.MemberName, call.Arguments, line);

            // String methods
            if (recv.Type.Kind == ZScriptTypeKind.String)
                return EmitStringMethodCall(recv, mem.Target, mem.MemberName, call.Arguments, line);

            // Numeric scalar helper methods: double.ToVector() -> (cos(angle), sin(angle))
            if (recv.Type.Kind is ZScriptTypeKind.Double or ZScriptTypeKind.Int or ZScriptTypeKind.UInt &&
                mem.MemberName.Equals("ToVector", StringComparison.OrdinalIgnoreCase))
            {
                var ang = Coerce(recv, ZScriptType.Double, line);
                byte xReg = AllocReg(ZScriptRegKind.Float);
                byte yReg = AllocReg(ZScriptRegKind.Float);
                Emit(new VmInstruction(VmOpcode.Flop, xReg, ang.Reg, (byte)VmFlop.CosDeg), line);
                Emit(new VmInstruction(VmOpcode.Flop, yReg, ang.Reg, (byte)VmFlop.SinDeg), line);
                byte dst = AllocReg(ZScriptRegKind.Ref);
                Emit(new VmInstruction(VmOpcode.MakeVec2, dst, xReg, yReg), line);
                return EmitDirectSingleResult(new(ZScriptType.Vector2, dst), line);
            }

            // State methods (e.g. SpawnState.GetSpriteTexture(0))
            if (recv.Type.Kind == ZScriptTypeKind.State)
            {
                var stateHelper = m_program.FindClass("__StateMeta")?.FindMethod(mem.MemberName);
                if (stateHelper != null)
                {
                    PushParam(recv, line);
                    int pushed = 1;
                    for (int ai = 0; ai < call.Arguments.Count; ai++)
                    {
                        var mark = SaveTempMark();
                        PushParam(EmitExpr(call.Arguments[ai].Value), line);
                        RestoreTempMark(mark);
                        pushed++;
                    }
                    Emit(new VmInstruction(VmOpcode.CallStatic, AddRefConstByte(stateHelper, line), (byte)pushed, 0), line);
                    return stateHelper.ReturnTypes;
                }
            }

            // Class<T> / class metaclass methods: GetClassName(), IsAbstract(), GetParentClass()
            if (recv.Type.Kind == ZScriptTypeKind.ClassRef)
            {
                var metaMethod = m_program.FindClass("__ClassMeta")?.FindMethod(mem.MemberName);
                if (metaMethod != null)
                {
                    PushParam(recv, line);
                    int pushed = 1;
                    for (int ai = 0; ai < call.Arguments.Count; ai++)
                    {
                        var mark = SaveTempMark();
                        PushParam(EmitExpr(call.Arguments[ai].Value), line);
                        RestoreTempMark(mark);
                        pushed++;
                    }
                    Emit(new VmInstruction(VmOpcode.CallStatic, AddRefConstByte(metaMethod, line), (byte)pushed, 0), line);
                    return metaMethod.ReturnTypes;
                }
            }

            // Object/Struct method (specialize MapIterator<K,V> GetKey/GetValue return types)
            if (recv.Type.ClassDef != null)
            {
                var method = recv.Type.ClassDef.FindMethod(mem.MemberName);
                if (method != null)
                {
                    var retTypes = EmitMethodInvocation(method, recv.Reg, isSuper: false, call.Arguments, line, receiverClass: recv.Type.ClassDef);
                    if (recv.Type.ClassDef.Name.Equals("MapIterator", StringComparison.OrdinalIgnoreCase))
                    {
                        if (mem.MemberName.Equals("GetKey", StringComparison.OrdinalIgnoreCase) && recv.Type.KeyType != null)
                            return [recv.Type.KeyType];
                        if (mem.MemberName.Equals("GetValue", StringComparison.OrdinalIgnoreCase) && recv.Type.ElementType != null)
                            return [recv.Type.ElementType];
                    }
                    return retTypes;
                }

                if (recv.Type.ClassDef.IsDescendantOf("Actor"))
                {
                    var lineSpecial = ZDoomActions.ParseZDoomAction(mem.MemberName);
                    if (lineSpecial != ZDoomLineSpecialType.None &&
                        m_program.FindClass("Actor")?.FindMethod("__ExecuteActionSpecial") is { } execSpecial)
                    {
                        return EmitActionSpecialCall(execSpecial, lineSpecial, recv.Reg, call.Arguments, line);
                    }
                }
            }
        }

        m_program.Diagnostics.Add(new(ZScriptDiagnosticSeverity.Warning,
            $"Unresolved call in {m_class.Name}.{m_method.Name}", call.Location));
        return [];
    }

    private List<ZScriptType> EmitActionSpecialCall(
        ZScriptMethodInfo execSpecial,
        ZDoomLineSpecialType lineSpecial,
        byte receiverRegA,
        List<CallArgument> arguments,
        int line)
    {
        var mark = SaveTempMark();
        byte specReg = AllocReg(ZScriptRegKind.Int);
        Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, specReg, (short)(int)lineSpecial), line);
        PushParam(new ExprResult(ZScriptType.Int, specReg), line);
        RestoreTempMark(mark);

        int argCount = Math.Min(arguments.Count, 5);
        for (int i = 0; i < argCount; i++)
        {
            var argMark = SaveTempMark();
            var argVal = Coerce(EmitExpr(arguments[i].Value), ZScriptType.Int, line);
            PushParam(argVal, line);
            RestoreTempMark(argMark);
        }

        Emit(new VmInstruction(VmOpcode.CallStatic, AddRefConstByte(execSpecial, line), (byte)(1 + argCount), receiverRegA), line);
        return [ZScriptType.Int];
    }

    private List<ZScriptType> EmitDirectSingleResult(ExprResult res, int line)
    {
        m_lastDirectResult = res;
        return [res.Type];
    }

    private ExprResult? m_lastDirectResult;

    private List<ZScriptType> EmitMethodInvocation(ZScriptMethodInfo method, byte receiverRegA, bool isSuper, List<CallArgument> callArgs, int line, ZScriptClass? receiverClass = null)
    {
        m_lastDirectResult = null;

        // Scope barrier check (UZDoom scopebarrier.cpp)
        // UZDoom allows UI methods to call trailing-`const` Play methods (readonly receiver, e.g. pb_uiHack).
        bool allowedConstUiCall = m_method.Scope == ZScriptScope.Ui &&
                                  method.Scope == ZScriptScope.Play &&
                                  method.Modifiers.HasFlag(ZScriptModifiers.ReadOnly);
        if (!allowedConstUiCall && !ZScriptScopeBarrier.CanCall(m_method.Scope, method.Scope))
        {
            m_program.Diagnostics.Add(new(ZScriptDiagnosticSeverity.Error,
                $"Scope violation: {m_method.Scope} method '{m_class.Name}.{m_method.Name}' cannot call {method.Scope} method '{method.Owner.Name}.{method.Name}'",
                new ZScriptSourceLocation(m_class.Name, line, 1)));
        }

        // Order positional & named arguments and fill default values.
        // For VarArg methods, positional arguments after a named argument or beyond fixed params go into the vararg tail.
        int paramCount = method.Parameters.Count;
        var fixedExprs = new ZScriptExpr?[paramCount];
        bool acceptExtraArgs = method.IsVarArg || (method.NativeImpl != null && paramCount == 0);
        List<ZScriptExpr>? varArgExprs = acceptExtraArgs ? [] : null;

        int posIdx = 0;
        bool seenNamed = false;
        for (int i = 0; i < callArgs.Count; i++)
        {
            var arg = callArgs[i];
            if (arg.Name != null)
            {
                seenNamed = true;
                int found = method.Parameters.FindIndex(p => p.Name.Equals(arg.Name, StringComparison.OrdinalIgnoreCase));
                if (found >= 0)
                {
                    fixedExprs[found] = arg.Value;
                    posIdx = found + 1;
                }
                else if (varArgExprs != null)
                {
                    varArgExprs.Add(arg.Value);
                }
            }
            else if (!seenNamed && posIdx < paramCount)
            {
                fixedExprs[posIdx++] = arg.Value;
            }
            else if (seenNamed && posIdx < paramCount)
            {
                while (posIdx < paramCount && fixedExprs[posIdx] != null)
                    posIdx++;
                if (posIdx < paramCount)
                    fixedExprs[posIdx++] = arg.Value;
                else if (varArgExprs != null)
                    varArgExprs.Add(arg.Value);
            }
            else if (varArgExprs != null)
            {
                varArgExprs.Add(arg.Value);
            }
        }

        bool isPrintfLike = method.IsVarArg &&
            (method.Name.Equals("Printf", StringComparison.OrdinalIgnoreCase) ||
             method.Name.Equals("MidPrint", StringComparison.OrdinalIgnoreCase));

        int pushedCount = 0;
        for (int i = 0; i < paramCount; i++)
        {
            var mark = SaveTempMark();
            var param = method.Parameters[i];
            if (fixedExprs[i] != null)
            {
                if (i == 0 && fixedExprs[0] is StringLiteralExpr fastNameLit &&
                    method.FastKind is ZScriptNativeMethodFastKind.ActorCheckInventory
                                    or ZScriptNativeMethodFastKind.ActorCountInv
                                    or ZScriptNativeMethodFastKind.ActorResolveState
                                    or ZScriptNativeMethodFastKind.ActorFindState)
                {
                    int nameId = m_program.Names.Intern(fastNameLit.Value);
                    byte nr = AllocReg(ZScriptRegKind.Int);
                    Emit(VmInstruction.WithU16(VmOpcode.LoadIntConst, nr, AddIntConst(nameId)), line);
                    PushParam(new ExprResult(ZScriptType.Name, nr), line);
                    pushedCount++;
                    RestoreTempMark(mark);
                    continue;
                }
                var eval = EmitExpr(fixedExprs[i]!);
                eval = Coerce(eval, param.Type, line);
                if (!param.IsOut && NeedsValueClone(param.Type) && !eval.IsFreshValue &&
                    !(method.IsNative && !method.IsVirtual && param.Type.IsVector))
                {
                    byte cloned = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.VecClone, cloned, eval.Reg), line);
                    eval = new ExprResult(param.Type, cloned);
                }
                PushParam(eval, line);
                pushedCount++;
            }
            else if (param.DefaultValue.HasValue)
            {
                var defRes = EmitConstValue(param.DefaultValue.Value, line);
                defRes = Coerce(defRes, param.Type, line);
                PushParam(defRes, line);
                pushedCount++;
            }
            else
            {
                byte r = AllocReg(param.Type.RegKind);
                EmitDefaultInit(param.Type, r, line);
                PushParam(new(param.Type, r), line);
                pushedCount++;
            }
            RestoreTempMark(mark);
        }

        if (varArgExprs != null)
        {
            for (int i = 0; i < varArgExprs.Count; i++)
            {
                var mark = SaveTempMark();
                var eval = EmitExpr(varArgExprs[i]);
                if (isPrintfLike && eval.Type.Kind == ZScriptTypeKind.Name)
                    eval = Coerce(eval, ZScriptType.String, line);
                PushParam(eval, line);
                pushedCount++;
                RestoreTempMark(mark);
            }
        }

        if (isSuper)
        {
            Emit(new VmInstruction(VmOpcode.CallSuper, AddRefConstByte(method, line), receiverRegA, (byte)pushedCount), line);
        }
        else if (!method.IsStatic && method.VTableIndex >= 0)
        {
            var targetCls = receiverClass ?? method.Owner;
            if (!targetCls.IsVTableSlotOverridden(method.VTableIndex) &&
                (uint)method.VTableIndex < (uint)targetCls.VTable.Count)
            {
                var resolved = targetCls.VTable[method.VTableIndex];
                if (resolved.NativeImpl == null || (!m_method.IsStatic && receiverRegA == m_selfRegA))
                {
                    Emit(new VmInstruction(VmOpcode.CallStatic, AddRefConstByte(resolved, line), (byte)pushedCount, receiverRegA), line);
                }
                else
                {
                    Emit(new VmInstruction(VmOpcode.CallVirtual, (byte)method.VTableIndex, receiverRegA, (byte)pushedCount), line);
                }
            }
            else
            {
                Emit(new VmInstruction(VmOpcode.CallVirtual, (byte)method.VTableIndex, receiverRegA, (byte)pushedCount), line);
            }
        }
        else
        {
            Emit(new VmInstruction(VmOpcode.CallStatic, AddRefConstByte(method, line), (byte)pushedCount, receiverRegA), line);
        }

        // Write back `out` parameters returned in trailing return slots (for both bytecode AND native methods)
        if (paramCount > 0)
        {
            int retBase = method.ReturnTypes.Count == 1 && method.ReturnTypes[0].Kind == ZScriptTypeKind.Void
                ? 0
                : method.ReturnTypes.Count;
            int outSlot = retBase;
            bool preserveIfMissing = method.NativeImpl != null;
            for (int i = 0; i < paramCount; i++)
            {
                if (!method.Parameters[i].IsOut)
                    continue;
                if (fixedExprs[i] != null)
                {
                    var mark = SaveTempMark();
                    var pType = method.Parameters[i].Type;
                    byte tmpReg = AllocReg(pType.RegKind);
                    if (preserveIfMissing)
                    {
                        var curVal = Coerce(EmitExpr(fixedExprs[i]!), pType, line);
                        EmitMove(pType.RegKind, tmpReg, curVal.Reg, line);
                    }
                    EmitGetRet(pType.RegKind, tmpReg, (byte)outSlot, line, preserveIfMissing);
                    EmitAssignTarget(fixedExprs[i]!, new ExprResult(pType, tmpReg), line);
                    RestoreTempMark(mark);
                }
                outSlot++;
            }
        }

        return method.ReturnTypes;
    }

    private bool TryEmitGlobalIntrinsic(string name, List<CallArgument> args, int line, out ExprResult res)
    {
        res = default;
        string lower = name.ToLowerInvariant();

        // Unary float math (UZDoom trig uses degrees!)
        VmFlop? flop = lower switch
        {
            "sqrt" => VmFlop.Sqrt,
            "sin" => VmFlop.SinDeg,
            "cos" => VmFlop.CosDeg,
            "tan" => VmFlop.TanDeg,
            "asin" => VmFlop.ASinDeg,
            "acos" => VmFlop.ACosDeg,
            "atan" => VmFlop.ATanDeg,
            "floor" => VmFlop.Floor,
            "ceil" => VmFlop.Ceil,
            "round" => VmFlop.Round,
            "exp" => VmFlop.Exp,
            "log" => VmFlop.Log,
            "log10" => VmFlop.Log10,
            _ => null
        };
        if (flop.HasValue && args.Count == 1)
        {
            var a = Coerce(EmitExpr(args[0].Value), ZScriptType.Double, line);
            byte dst = AllocReg(ZScriptRegKind.Float);
            Emit(new VmInstruction(VmOpcode.Flop, dst, a.Reg, (byte)flop.Value), line);
            res = new(ZScriptType.Double, dst);
            return true;
        }

        if (lower == "abs" && args.Count == 1)
        {
            var a = EmitExpr(args[0].Value);
            if (a.Type.Kind == ZScriptTypeKind.Double)
            {
                byte dst = AllocReg(ZScriptRegKind.Float);
                Emit(new VmInstruction(VmOpcode.AbsF, dst, a.Reg), line);
                res = new(ZScriptType.Double, dst);
            }
            else
            {
                var ai = Coerce(a, ZScriptType.Int, line);
                byte dst = AllocReg(ZScriptRegKind.Int);
                Emit(new VmInstruction(VmOpcode.AbsI, dst, ai.Reg), line);
                res = new(ZScriptType.Int, dst);
            }
            return true;
        }

        if ((lower == "min" || lower == "max") && args.Count == 2)
        {
            var a = EmitExpr(args[0].Value);
            var b = EmitExpr(args[1].Value);
            bool isFloat = a.Type.Kind == ZScriptTypeKind.Double || b.Type.Kind == ZScriptTypeKind.Double;
            if (isFloat)
            {
                var af = Coerce(a, ZScriptType.Double, line);
                var bf = Coerce(b, ZScriptType.Double, line);
                byte dst = AllocReg(ZScriptRegKind.Float);
                Emit(new VmInstruction(lower == "min" ? VmOpcode.MinF : VmOpcode.MaxF, dst, af.Reg, bf.Reg), line);
                res = new(ZScriptType.Double, dst);
            }
            else
            {
                var ai = Coerce(a, ZScriptType.Int, line);
                var bi = Coerce(b, ZScriptType.Int, line);
                byte dst = AllocReg(ZScriptRegKind.Int);
                Emit(new VmInstruction(lower == "min" ? VmOpcode.MinI : VmOpcode.MaxI, dst, ai.Reg, bi.Reg), line);
                res = new(ZScriptType.Int, dst);
            }
            return true;
        }

        if (lower == "clamp" && args.Count == 3)
        {
            var v = EmitExpr(args[0].Value);
            var lo = EmitExpr(args[1].Value);
            var hi = EmitExpr(args[2].Value);
            bool isFloat = v.Type.Kind == ZScriptTypeKind.Double || lo.Type.Kind == ZScriptTypeKind.Double || hi.Type.Kind == ZScriptTypeKind.Double;
            if (isFloat)
            {
                var vf = Coerce(v, ZScriptType.Double, line);
                var lof = Coerce(lo, ZScriptType.Double, line);
                var hif = Coerce(hi, ZScriptType.Double, line);
                byte t = AllocReg(ZScriptRegKind.Float);
                byte dst = AllocReg(ZScriptRegKind.Float);
                Emit(new VmInstruction(VmOpcode.MaxF, t, vf.Reg, lof.Reg), line);
                Emit(new VmInstruction(VmOpcode.MinF, dst, t, hif.Reg), line);
                res = new(ZScriptType.Double, dst);
            }
            else
            {
                var vi = Coerce(v, ZScriptType.Int, line);
                var loi = Coerce(lo, ZScriptType.Int, line);
                var hii = Coerce(hi, ZScriptType.Int, line);
                byte t = AllocReg(ZScriptRegKind.Int);
                byte dst = AllocReg(ZScriptRegKind.Int);
                Emit(new VmInstruction(VmOpcode.MaxI, t, vi.Reg, loi.Reg), line);
                Emit(new VmInstruction(VmOpcode.MinI, dst, t, hii.Reg), line);
                res = new(ZScriptType.Int, dst);
            }
            return true;
        }

        if (lower == "atan2" && args.Count == 2)
        {
            var y = Coerce(EmitExpr(args[0].Value), ZScriptType.Double, line);
            var x = Coerce(EmitExpr(args[1].Value), ZScriptType.Double, line);
            byte dst = AllocReg(ZScriptRegKind.Float);
            Emit(new VmInstruction(VmOpcode.Atan2Deg, dst, y.Reg, x.Reg), line);
            res = new(ZScriptType.Double, dst);
            return true;
        }

        return false;
    }

    private List<ZScriptType> EmitArrayMethodCall(ExprResult recv, string methodName, List<CallArgument> args, int line)
    {
        m_lastDirectResult = null;
        (byte id, ZScriptType ret) = methodName.ToLowerInvariant() switch
        {
            "size" => (ZScriptVm.ArrSize, ZScriptType.Int),
            "push" => (ZScriptVm.ArrPush, ZScriptType.Int),
            "pushv" => (ZScriptVm.ArrPushV, ZScriptType.Int),
            "pop" => (ZScriptVm.ArrPop, ZScriptType.Void),
            "clear" => (ZScriptVm.ArrClear, ZScriptType.Void),
            "reserve" => (ZScriptVm.ArrReserve, ZScriptType.Void),
            "resize" => (ZScriptVm.ArrResize, ZScriptType.Void),
            "insert" => (ZScriptVm.ArrInsert, ZScriptType.Void),
            "delete" => (ZScriptVm.ArrDelete, ZScriptType.Void),
            "find" => (ZScriptVm.ArrFind, ZScriptType.Int),
            "copy" => (ZScriptVm.ArrCopy, ZScriptType.Void),
            "append" => (ZScriptVm.ArrAppend, ZScriptType.Void),
            "move" => (ZScriptVm.ArrMove, ZScriptType.Void),
            "grow" => (ZScriptVm.ArrGrow, ZScriptType.Int),
            "shrinktofit" => (ZScriptVm.ArrShrinkToFit, ZScriptType.Void),
            "max" => (ZScriptVm.ArrMax, ZScriptType.Int),
            _ => (byte.MaxValue, ZScriptType.Void)
        };

        if (id == byte.MaxValue)
        {
            m_program.Diagnostics.Add(new(ZScriptDiagnosticSeverity.Warning,
                $"Unknown Array method '{methodName}' in {m_class.Name}.{m_method.Name}",
                new ZScriptSourceLocation(m_class.Name, line, 1)));
            return [];
        }

        var elemType = recv.Type.ElementType;
        bool cloneElems = elemType != null && NeedsValueClone(elemType) && id is ZScriptVm.ArrPush or ZScriptVm.ArrPushV or ZScriptVm.ArrInsert;
        for (int i = 0; i < args.Count; i++)
        {
            var mark = SaveTempMark();
            var argVal = EmitExpr(args[i].Value);
            if (cloneElems && (id != ZScriptVm.ArrInsert || i == 1))
            {
                byte cloned = AllocReg(ZScriptRegKind.Ref);
                Emit(new VmInstruction(VmOpcode.VecClone, cloned, argVal.Reg), line);
                argVal = new ExprResult(elemType!, cloned);
            }
            PushParam(argVal, line);
            RestoreTempMark(mark);
        }

        Emit(new VmInstruction(VmOpcode.CallArrayMethod, (byte)args.Count, recv.Reg, id), line);
        return ret.Kind == ZScriptTypeKind.Void ? [] : [ret];
    }

    private List<ZScriptType> EmitMapMethodCall(ExprResult recv, string methodName, List<CallArgument> args, int line)
    {
        m_lastDirectResult = null;
        var valType = recv.Type.ElementType ?? ZScriptType.Int;
        (byte id, List<ZScriptType> retTypes) = methodName.ToLowerInvariant() switch
        {
            "insert" => (ZScriptVm.MapInsert, new List<ZScriptType>()),
            "get" => (ZScriptVm.MapGet, new List<ZScriptType> { valType }),
            "getifexists" => (ZScriptVm.MapGetIfExists, new List<ZScriptType> { valType, ZScriptType.Bool }),
            "checkkey" or "checkvalue" => (ZScriptVm.MapCheckKey, new List<ZScriptType> { ZScriptType.Bool }),
            "remove" => (ZScriptVm.MapRemove, new List<ZScriptType>()),
            "clear" => (ZScriptVm.MapClear, new List<ZScriptType>()),
            "countused" => (ZScriptVm.MapCountUsed, new List<ZScriptType> { ZScriptType.Int }),
            "copy" => (ZScriptVm.MapCopy, new List<ZScriptType>()),
            "move" => (ZScriptVm.MapMove, new List<ZScriptType>()),
            _ => (byte.MaxValue, new List<ZScriptType>())
        };

        if (id == byte.MaxValue)
        {
            m_program.Diagnostics.Add(new(ZScriptDiagnosticSeverity.Warning,
                $"Unknown Map method '{methodName}' in {m_class.Name}.{m_method.Name}",
                new ZScriptSourceLocation(m_class.Name, line, 1)));
            return [];
        }

        var keyType = recv.Type.KeyType;
        for (int i = 0; i < args.Count; i++)
        {
            var mark = SaveTempMark();
            var argVal = EmitExpr(args[i].Value);
            if (i == 0 && keyType != null && id is ZScriptVm.MapInsert or ZScriptVm.MapGet or ZScriptVm.MapGetIfExists or ZScriptVm.MapCheckKey or ZScriptVm.MapRemove)
                argVal = Coerce(argVal, keyType, line);
            else if (i == 1 && id == ZScriptVm.MapInsert)
            {
                argVal = Coerce(argVal, valType, line);
                if (NeedsValueClone(valType))
                {
                    byte cloned = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.VecClone, cloned, argVal.Reg), line);
                    argVal = new ExprResult(valType, cloned);
                }
            }
            PushParam(argVal, line);
            RestoreTempMark(mark);
        }

        Emit(new VmInstruction(VmOpcode.CallMapMethod, (byte)args.Count, recv.Reg, id), line);
        return retTypes;
    }

    private List<ZScriptType> EmitStringMethodCall(ExprResult recv, ZScriptExpr targetExpr, string methodName, List<CallArgument> args, int line)
    {
        m_lastDirectResult = null;
        string lower = methodName.ToLowerInvariant();
        (byte id, List<ZScriptType> retTypes, bool mutatesTarget) = lower switch
        {
            "length" => (ZScriptVm.StrLength, new List<ZScriptType> { ZScriptType.Int }, false),
            "codepointcount" => (ZScriptVm.StrCodePointCount, new List<ZScriptType> { ZScriptType.Int }, false),
            "mid" => (ZScriptVm.StrMid, new List<ZScriptType> { ZScriptType.String }, false),
            "left" => (ZScriptVm.StrLeft, new List<ZScriptType> { ZScriptType.String }, false),
            "right" => (ZScriptVm.StrRight, new List<ZScriptType> { ZScriptType.String }, false),
            "indexof" => (ZScriptVm.StrIndexOf, new List<ZScriptType> { ZScriptType.Int }, false),
            "lastindexof" or "rightindexof" => (ZScriptVm.StrLastIndexOf, new List<ZScriptType> { ZScriptType.Int }, false),
            "toupper" => (ZScriptVm.StrToUpper, new List<ZScriptType> { ZScriptType.String }, false),
            "tolower" => (ZScriptVm.StrToLower, new List<ZScriptType> { ZScriptType.String }, false),
            "makeupper" => (ZScriptVm.StrToUpper, new List<ZScriptType> { ZScriptType.String }, true),
            "makelower" => (ZScriptVm.StrToLower, new List<ZScriptType> { ZScriptType.String }, true),
            "replace" => (ZScriptVm.StrReplace, new List<ZScriptType> { ZScriptType.String }, true),
            "substitute" => (ZScriptVm.StrReplace, new List<ZScriptType> { ZScriptType.String }, false),
            "byteat" => (ZScriptVm.StrByteAt, new List<ZScriptType> { ZScriptType.Int }, false),
            "charat" => (ZScriptVm.StrCharAt, new List<ZScriptType> { ZScriptType.String }, false),
            "charcodeat" => (ZScriptVm.StrCharCodeAt, new List<ZScriptType> { ZScriptType.Int }, false),
            "getnextcodepoint" => (ZScriptVm.StrGetNextCodePoint, new List<ZScriptType> { ZScriptType.Int, ZScriptType.Int }, false),
            "toint" => (ZScriptVm.StrToInt, new List<ZScriptType> { ZScriptType.Int }, false),
            "todouble" => (ZScriptVm.StrToDouble, new List<ZScriptType> { ZScriptType.Double }, false),
            "appendformat" => (ZScriptVm.StrAppendFormat, new List<ZScriptType> { ZScriptType.String }, true),
            "appendcharacter" => (ZScriptVm.StrAppendCharacter, new List<ZScriptType> { ZScriptType.String }, true),
            "truncate" => (ZScriptVm.StrTruncate, new List<ZScriptType> { ZScriptType.String }, true),
            "deletelastcharacter" => (ZScriptVm.StrDeleteLastCharacter, new List<ZScriptType> { ZScriptType.String }, true),
            "remove" => (ZScriptVm.StrRemove, new List<ZScriptType> { ZScriptType.String }, true),
            "stripleft" => (ZScriptVm.StrStripLeft, new List<ZScriptType> { ZScriptType.String }, true),
            "stripright" => (ZScriptVm.StrStripRight, new List<ZScriptType> { ZScriptType.String }, true),
            "stripleftright" => (ZScriptVm.StrStripLeftRight, new List<ZScriptType> { ZScriptType.String }, true),
            "split" => (ZScriptVm.StrSplit, new List<ZScriptType>(), false),
            "filter" => (ZScriptVm.StrFilter, new List<ZScriptType> { ZScriptType.String }, false),
            "comparenocase" => (ZScriptVm.StrCompareNoCase, new List<ZScriptType> { ZScriptType.Int }, false),
            _ => (byte.MaxValue, new List<ZScriptType>(), false)
        };

        if (id == byte.MaxValue)
        {
            m_program.Diagnostics.Add(new(ZScriptDiagnosticSeverity.Warning,
                $"Unknown String method '{methodName}' in {m_class.Name}.{m_method.Name}",
                new ZScriptSourceLocation(m_class.Name, line, 1)));
            return [];
        }

        foreach (var a in args)
        {
            var mark = SaveTempMark();
            var argRes = EmitExpr(a.Value);
            if (id == ZScriptVm.StrAppendFormat && argRes.Type.Kind == ZScriptTypeKind.Name)
                argRes = Coerce(argRes, ZScriptType.String, line);
            PushParam(argRes, line);
            RestoreTempMark(mark);
        }

        Emit(new VmInstruction(VmOpcode.CallStringMethod, (byte)args.Count, recv.Reg, id), line);

        if (mutatesTarget && targetExpr is IdentifierExpr or MemberAccessExpr or IndexExpr)
        {
            byte dst = AllocReg(ZScriptRegKind.String);
            Emit(new VmInstruction(VmOpcode.GetRetS, dst, 0), line);
            EmitAssignTarget(targetExpr, new ExprResult(ZScriptType.String, dst), line);
            return EmitDirectSingleResult(new(ZScriptType.String, dst), line);
        }

        return retTypes;
    }

    // =========================================================================
    // Helpers
    // =========================================================================

    private ExprResult EmitConstValue(ZScriptValue val, int line)
    {
        switch (val.Kind)
        {
            case ZScriptRegKind.Int:
            {
                byte r = AllocReg(ZScriptRegKind.Int);
                if (val.IntVal is >= short.MinValue and <= short.MaxValue)
                    Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, r, (short)val.IntVal), line);
                else
                    Emit(VmInstruction.WithU16(VmOpcode.LoadIntConst, r, AddIntConst(val.IntVal)), line);
                return new(ZScriptType.Int, r);
            }
            case ZScriptRegKind.Float:
            {
                byte r = AllocReg(ZScriptRegKind.Float);
                Emit(VmInstruction.WithU16(VmOpcode.LoadFloatConst, r, AddFloatConst(val.FloatVal)), line);
                return new(ZScriptType.Double, r);
            }
            case ZScriptRegKind.String:
            {
                byte r = AllocReg(ZScriptRegKind.String);
                Emit(VmInstruction.WithU16(VmOpcode.LoadStringConst, r, AddStringConst(val.StringVal ?? string.Empty)), line);
                return new(ZScriptType.String, r);
            }
            default:
            {
                byte r = AllocReg(ZScriptRegKind.Ref);
                Emit(VmInstruction.WithU16(VmOpcode.LoadRefConst, r, AddRefConst(val.RefVal)), line);
                if (val.RefVal is ZScriptArray constArr)
                    return new(ZScriptType.ForArray(constArr.ElementType), r);
                if (val.RefVal is ZScriptClass constCls)
                    return new(ZScriptType.ForClassRef(constCls), r);
                return new(ZScriptType.Null, r);
            }
        }
    }

    private ExprResult Coerce(ExprResult src, ZScriptType target, int line)
    {
        if (src.Type.Kind == target.Kind || target.Kind == ZScriptTypeKind.Void || target.Kind == ZScriptTypeKind.Null)
            return src;

        if (target.Kind == ZScriptTypeKind.Bool)
            return ToBool(src, line);

        // Coercing null to a non-reference register kind (e.g. statelabel/name/sound/int/double/string)
        // must materialize zero/empty in the target register bank instead of re-tagging the Ref register
        // index from LoadNull, which otherwise forwards stale values from RegD/RegF/RegS (e.g. PB_Shotgun
        // calling PB_CheckReload(null, null, ...) picking up a stale "Reload" Name ID and infinite-looping).
        if (src.Type.Kind == ZScriptTypeKind.Null && target.RegKind != ZScriptRegKind.Ref)
        {
            switch (target.RegKind)
            {
                case ZScriptRegKind.Int:
                {
                    byte dst = AllocReg(ZScriptRegKind.Int);
                    Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, dst, 0), line);
                    return new(target, dst);
                }
                case ZScriptRegKind.Float:
                {
                    byte dst = AllocReg(ZScriptRegKind.Float);
                    Emit(VmInstruction.WithU16(VmOpcode.LoadFloatConst, dst, AddFloatConst(0.0)), line);
                    return new(target, dst);
                }
                case ZScriptRegKind.String:
                {
                    byte dst = AllocReg(ZScriptRegKind.String);
                    Emit(VmInstruction.WithU16(VmOpcode.LoadStringConst, dst, AddStringConst(string.Empty)), line);
                    return new(target, dst);
                }
            }
        }

        if (target.Kind == ZScriptTypeKind.Color && src.Type.Kind == ZScriptTypeKind.String)
        {
            byte dst = AllocReg(ZScriptRegKind.Int);
            Emit(new VmInstruction(VmOpcode.StringToColor, dst, src.Reg), line);
            return new(ZScriptType.Color, dst);
        }

        if (target.Kind == ZScriptTypeKind.Double && src.RegKind == ZScriptRegKind.Int)
        {
            byte dst = AllocReg(ZScriptRegKind.Float);
            Emit(new VmInstruction(VmOpcode.IntToFloat, dst, src.Reg), line);
            return new(ZScriptType.Double, dst);
        }

        if (target.RegKind == ZScriptRegKind.Int && src.RegKind == ZScriptRegKind.Float)
        {
            byte dst = AllocReg(ZScriptRegKind.Int);
            Emit(new VmInstruction(VmOpcode.FloatToInt, dst, src.Reg), line);
            return new(target, dst);
        }

        if (target.Kind is ZScriptTypeKind.Name or ZScriptTypeKind.StateLabel or ZScriptTypeKind.Sound && src.Type.Kind == ZScriptTypeKind.String)
        {
            byte dst = AllocReg(ZScriptRegKind.Int);
            Emit(new VmInstruction(VmOpcode.StringToName, dst, src.Reg), line);
            return new(target, dst);
        }

        if (target.Kind is ZScriptTypeKind.Name or ZScriptTypeKind.StateLabel or ZScriptTypeKind.Sound && src.RegKind == ZScriptRegKind.Ref)
        {
            byte dst = AllocReg(ZScriptRegKind.Int);
            Emit(new VmInstruction(VmOpcode.RefToName, dst, src.Reg), line);
            return new(target, dst);
        }

        if (target.Kind is ZScriptTypeKind.Int or ZScriptTypeKind.UInt && src.Type.Kind == ZScriptTypeKind.String)
        {
            byte dst = AllocReg(ZScriptRegKind.Int);
            Emit(new VmInstruction(VmOpcode.StringToChar, dst, src.Reg), line);
            return new(target, dst);
        }

        if (target.Kind == ZScriptTypeKind.ClassRef && src.Type.Kind is ZScriptTypeKind.String or ZScriptTypeKind.Name)
        {
            var strSrc = Coerce(src, ZScriptType.String, line);
            byte dst = AllocReg(ZScriptRegKind.Ref);
            Emit(new VmInstruction(VmOpcode.CastStrToClass, dst, strSrc.Reg, AddRefConstByte(target.ClassDef, line)), line);
            return new(target, dst);
        }

        if (target.Kind == ZScriptTypeKind.String)
        {
            if (src.Type.Kind is ZScriptTypeKind.Name or ZScriptTypeKind.StateLabel or ZScriptTypeKind.Sound)
            {
                byte dst = AllocReg(ZScriptRegKind.String);
                Emit(new VmInstruction(VmOpcode.NameToString, dst, src.Reg), line);
                return new(ZScriptType.String, dst);
            }
            if (src.RegKind == ZScriptRegKind.Int)
            {
                byte dst = AllocReg(ZScriptRegKind.String);
                Emit(new VmInstruction(VmOpcode.IntToString, dst, src.Reg), line);
                return new(ZScriptType.String, dst);
            }
            if (src.RegKind == ZScriptRegKind.Float)
            {
                byte dst = AllocReg(ZScriptRegKind.String);
                Emit(new VmInstruction(VmOpcode.FloatToString, dst, src.Reg), line);
                return new(ZScriptType.String, dst);
            }
            if (src.RegKind == ZScriptRegKind.Ref)
            {
                byte dst = AllocReg(ZScriptRegKind.String);
                Emit(new VmInstruction(VmOpcode.RefToString, dst, src.Reg), line);
                return new(ZScriptType.String, dst);
            }
        }

        if (src.RegKind != target.RegKind)
        {
            switch (target.RegKind)
            {
                case ZScriptRegKind.Int:
                {
                    byte dst = AllocReg(ZScriptRegKind.Int);
                    Emit(VmInstruction.WithS16(VmOpcode.LoadIntImm, dst, 0), line);
                    return new(target, dst);
                }
                case ZScriptRegKind.Float:
                {
                    byte dst = AllocReg(ZScriptRegKind.Float);
                    Emit(VmInstruction.WithU16(VmOpcode.LoadFloatConst, dst, AddFloatConst(0.0)), line);
                    return new(target, dst);
                }
                case ZScriptRegKind.String:
                {
                    byte dst = AllocReg(ZScriptRegKind.String);
                    Emit(VmInstruction.WithU16(VmOpcode.LoadStringConst, dst, AddStringConst(string.Empty)), line);
                    return new(target, dst);
                }
                default:
                {
                    byte dst = AllocReg(ZScriptRegKind.Ref);
                    Emit(new VmInstruction(VmOpcode.LoadNull, dst), line);
                    return new(target, dst);
                }
            }
        }

        return new(target, src.Reg);
    }

    private void ExtractSwizzleSourceComponents(string swizzle, ExprResult val, int line, Span<byte> srcRegs)
    {
        if (val.Type.IsVector)
        {
            for (int i = 0; i < swizzle.Length; i++)
            {
                byte r = AllocReg(ZScriptRegKind.Float);
                Emit(new VmInstruction(VmOpcode.VecGetComp, r, val.Reg, (byte)i), line);
                srcRegs[i] = r;
            }
            return;
        }

        var sf = Coerce(val, ZScriptType.Double, line);
        for (int i = 0; i < swizzle.Length; i++)
            srcRegs[i] = sf.Reg;
    }

    private void EmitVectorRegSwizzleAssign(byte vecReg, string swizzle, ExprResult val, int line)
    {
        Span<byte> srcRegs = stackalloc byte[4];
        ExtractSwizzleSourceComponents(swizzle, val, line, srcRegs);
        for (int i = 0; i < swizzle.Length; i++)
            Emit(new VmInstruction(VmOpcode.VecSetComp, vecReg, srcRegs[i], VectorCompIndex(swizzle[i])), line);
    }

    private void EmitVectorFieldSwizzleAssign(byte hostReg, ZScriptFieldInfo field, string swizzle, ExprResult val, int line, bool isReadOnlyHost)
    {
        Span<byte> srcRegs = stackalloc byte[4];
        ExtractSwizzleSourceComponents(swizzle, val, line, srcRegs);

        if (!isReadOnlyHost && field.IsNative &&
            field.Owner.Name.Equals("Actor", StringComparison.OrdinalIgnoreCase))
        {
            bool allFast = true;
            ZScriptFieldInfo? f0 = null, f1 = null, f2 = null, f3 = null;
            for (int i = 0; i < swizzle.Length; i++)
            {
                string compName = swizzle[i] switch { 'x' => "x", 'y' => "y", 'z' => "z", _ => "w" };
                if (!TryGetActorVectorComponentField(field.Name, compName, out var cf))
                {
                    allFast = false;
                    break;
                }
                switch (i)
                {
                    case 0: f0 = cf; break;
                    case 1: f1 = cf; break;
                    case 2: f2 = cf; break;
                    case 3: f3 = cf; break;
                }
            }
            if (allFast)
            {
                for (int i = 0; i < swizzle.Length; i++)
                {
                    var cf = i switch { 0 => f0!, 1 => f1!, 2 => f2!, _ => f3! };
                    Emit(new VmInstruction(VmOpcode.SetNativeField, hostReg, srcRegs[i], AddRefConstByte(cf, line)), line);
                }
                return;
            }
        }

        var vec = EmitFieldRead(hostReg, field, line);
        for (int i = 0; i < swizzle.Length; i++)
            Emit(new VmInstruction(VmOpcode.VecSetComp, vec.Reg, srcRegs[i], VectorCompIndex(swizzle[i])), line);
        EmitFieldWrite(hostReg, field, vec, line, isReadOnlyHost);
    }

    private ExprResult ToBool(ExprResult src, int line)
    {
        if (src.Type.Kind == ZScriptTypeKind.Bool)
            return src;

        byte dst = AllocReg(ZScriptRegKind.Int);
        var op = src.RegKind switch
        {
            ZScriptRegKind.Int => VmOpcode.IntToBool,
            ZScriptRegKind.Float => VmOpcode.FloatToBool,
            ZScriptRegKind.String => VmOpcode.StringToBool,
            _ => VmOpcode.RefToBool
        };
        Emit(new VmInstruction(op, dst, src.Reg), line);
        return new(ZScriptType.Bool, dst);
    }

    private void PushParam(ExprResult val, int line)
    {
        var op = val.RegKind switch
        {
            ZScriptRegKind.Int => VmOpcode.PushParamD,
            ZScriptRegKind.Float => VmOpcode.PushParamF,
            ZScriptRegKind.String => VmOpcode.PushParamS,
            _ => VmOpcode.PushParamA
        };
        Emit(new VmInstruction(op, val.Reg), line);
    }

    private void EmitGetRet(ZScriptRegKind kind, byte dstReg, byte retSlot, int line, bool preserveIfMissing = false)
    {
        var op = kind switch
        {
            ZScriptRegKind.Int => VmOpcode.GetRetD,
            ZScriptRegKind.Float => VmOpcode.GetRetF,
            ZScriptRegKind.String => VmOpcode.GetRetS,
            _ => VmOpcode.GetRetA
        };
        Emit(new VmInstruction(op, dstReg, retSlot, preserveIfMissing ? (byte)1 : (byte)0), line);
    }

    private void EmitMove(ZScriptRegKind kind, byte dst, byte src, int line)
    {
        if (dst == src) return;
        var op = kind switch
        {
            ZScriptRegKind.Int => VmOpcode.MoveD,
            ZScriptRegKind.Float => VmOpcode.MoveF,
            ZScriptRegKind.String => VmOpcode.MoveS,
            _ => VmOpcode.MoveA
        };
        Emit(new VmInstruction(op, dst, src), line);
    }

    private ExprResult EmitIntBin(VmOpcode op, byte b, byte c, int line)
    {
        byte dst = AllocReg(ZScriptRegKind.Int);
        Emit(new VmInstruction(op, dst, b, c), line);
        return new(ZScriptType.Int, dst);
    }

    private ExprResult EmitFloatBin(VmOpcode op, byte b, byte c, int line)
    {
        byte dst = AllocReg(ZScriptRegKind.Float);
        Emit(new VmInstruction(op, dst, b, c), line);
        return new(ZScriptType.Double, dst);
    }

    private ExprResult EmitCmp(VmOpcode op, byte b, byte c, int line)
    {
        byte dst = AllocReg(ZScriptRegKind.Int);
        Emit(new VmInstruction(op, dst, b, c), line);
        return new(ZScriptType.Bool, dst);
    }

    private static bool TryMapCompoundAssign(ZScriptBinaryOp op, out ZScriptBinaryOp baseOp)
    {
        switch (op)
        {
            case ZScriptBinaryOp.AddAssign: baseOp = ZScriptBinaryOp.Add; return true;
            case ZScriptBinaryOp.SubAssign: baseOp = ZScriptBinaryOp.Sub; return true;
            case ZScriptBinaryOp.MulAssign: baseOp = ZScriptBinaryOp.Mul; return true;
            case ZScriptBinaryOp.DivAssign: baseOp = ZScriptBinaryOp.Div; return true;
            case ZScriptBinaryOp.ModAssign: baseOp = ZScriptBinaryOp.Mod; return true;
            case ZScriptBinaryOp.LshAssign: baseOp = ZScriptBinaryOp.ShiftLeft; return true;
            case ZScriptBinaryOp.RshAssign: baseOp = ZScriptBinaryOp.ShiftRight; return true;
            case ZScriptBinaryOp.UrshAssign: baseOp = ZScriptBinaryOp.UnsignedShiftRight; return true;
            case ZScriptBinaryOp.AndAssign: baseOp = ZScriptBinaryOp.BitAnd; return true;
            case ZScriptBinaryOp.OrAssign: baseOp = ZScriptBinaryOp.BitOr; return true;
            case ZScriptBinaryOp.XorAssign: baseOp = ZScriptBinaryOp.BitXor; return true;
            default: baseOp = default; return false;
        }
    }

    private int Emit(VmInstruction ins, int line)
    {
        int idx = m_code.Count;
        m_code.Add(ins);
        m_lines.Add(line);
        return idx;
    }

    private void PatchS16(int idx, int offset)
    {
        var orig = m_code[idx];
        m_code[idx] = VmInstruction.WithS16(orig.Op, orig.A, (short)offset);
    }

    private void PatchS24(int idx, int offset)
    {
        var orig = m_code[idx];
        m_code[idx] = VmInstruction.WithS24(orig.Op, offset);
    }

    private byte AllocReg(ZScriptRegKind kind)
    {
        int r = kind switch
        {
            ZScriptRegKind.Int => m_nextRegD++,
            ZScriptRegKind.Float => m_nextRegF++,
            ZScriptRegKind.String => m_nextRegS++,
            _ => m_nextRegA++
        };
        if (r > 255)
        {
            ReportRegOverflow(kind);
            r = 255;
        }
        if (m_pinnedRegD > m_maxPinnedD) m_maxPinnedD = Math.Min(256, m_pinnedRegD);
        if (m_pinnedRegF > m_maxPinnedF) m_maxPinnedF = Math.Min(256, m_pinnedRegF);
        if (m_pinnedRegS > m_maxPinnedS) m_maxPinnedS = Math.Min(256, m_pinnedRegS);
        if (m_pinnedRegA > m_maxPinnedA) m_maxPinnedA = Math.Min(256, m_pinnedRegA);
        UpdateMaxRegs();
        return (byte)r;
    }

    private byte AllocLocalReg(ZScriptRegKind kind)
    {
        int r = kind switch
        {
            ZScriptRegKind.Int => m_pinnedRegD++,
            ZScriptRegKind.Float => m_pinnedRegF++,
            ZScriptRegKind.String => m_pinnedRegS++,
            _ => m_pinnedRegA++
        };
        if (m_nextRegD < m_pinnedRegD) m_nextRegD = m_pinnedRegD;
        if (m_nextRegF < m_pinnedRegF) m_nextRegF = m_pinnedRegF;
        if (m_nextRegS < m_pinnedRegS) m_nextRegS = m_pinnedRegS;
        if (m_nextRegA < m_pinnedRegA) m_nextRegA = m_pinnedRegA;
        if (r > 255)
        {
            ReportRegOverflow(kind);
            r = 255;
        }
        if (m_pinnedRegD > m_maxPinnedD) m_maxPinnedD = Math.Min(256, m_pinnedRegD);
        if (m_pinnedRegF > m_maxPinnedF) m_maxPinnedF = Math.Min(256, m_pinnedRegF);
        if (m_pinnedRegS > m_maxPinnedS) m_maxPinnedS = Math.Min(256, m_pinnedRegS);
        if (m_pinnedRegA > m_maxPinnedA) m_maxPinnedA = Math.Min(256, m_pinnedRegA);
        UpdateMaxRegs();
        return (byte)r;
    }

    private void UpdateMaxRegs()
    {
        int d = Math.Min(256, Math.Max(m_nextRegD, m_pinnedRegD));
        int f = Math.Min(256, Math.Max(m_nextRegF, m_pinnedRegF));
        int s = Math.Min(256, Math.Max(m_nextRegS, m_pinnedRegS));
        int a = Math.Min(256, Math.Max(m_nextRegA, m_pinnedRegA));
        if (d > m_maxRegD) m_maxRegD = d;
        if (f > m_maxRegF) m_maxRegF = f;
        if (s > m_maxRegS) m_maxRegS = s;
        if (a > m_maxRegA) m_maxRegA = a;
    }

    private void ResetTemps()
    {
        m_nextRegD = m_pinnedRegD;
        m_nextRegF = m_pinnedRegF;
        m_nextRegS = m_pinnedRegS;
        m_nextRegA = m_pinnedRegA;
    }

    private TempMark SaveTempMark() => new(m_nextRegD, m_nextRegF, m_nextRegS, m_nextRegA);

    private void RestoreTempMark(TempMark mark)
    {
        m_nextRegD = Math.Max(m_pinnedRegD, mark.D);
        m_nextRegF = Math.Max(m_pinnedRegF, mark.F);
        m_nextRegS = Math.Max(m_pinnedRegS, mark.S);
        m_nextRegA = Math.Max(m_pinnedRegA, mark.A);
    }

    private void ReportRegOverflow(ZScriptRegKind kind)
    {
        if (m_reportedRegOverflow) return;
        m_reportedRegOverflow = true;
        m_program.Diagnostics.Add(new(ZScriptDiagnosticSeverity.Error,
            $"Method '{m_class.Name}.{m_method.Name}' exceeded 256-register limit in bank '{kind}'",
            m_method.AstDecl?.Location ?? ZScriptSourceLocation.Unknown));
    }

    private ushort AddIntConst(long v)
    {
        if (m_intConstMap.TryGetValue(v, out ushort idx))
            return idx;
        idx = (ushort)m_intConsts.Count;
        m_intConsts.Add(v);
        m_intConstMap[v] = idx;
        return idx;
    }

    private ushort AddFloatConst(double v)
    {
        if (!double.IsNaN(v) && m_floatConstMap.TryGetValue(v, out ushort idx))
            return idx;
        idx = (ushort)m_floatConsts.Count;
        m_floatConsts.Add(v);
        if (!double.IsNaN(v))
            m_floatConstMap[v] = idx;
        return idx;
    }

    private ushort AddStringConst(string v)
    {
        if (m_stringConstMap.TryGetValue(v, out ushort idx))
            return idx;
        idx = (ushort)m_stringConsts.Count;
        m_stringConsts.Add(v);
        m_stringConstMap[v] = idx;
        return idx;
    }

    private ushort AddRefConst(object? v)
    {
        if (v == null)
        {
            if (m_nullRefConstIdx >= 0)
                return (ushort)m_nullRefConstIdx;
            m_nullRefConstIdx = m_refConsts.Count;
            m_refConsts.Add(null);
            return (ushort)m_nullRefConstIdx;
        }
        if (m_refConstMap.TryGetValue(v, out ushort idx))
            return idx;
        idx = (ushort)m_refConsts.Count;
        m_refConsts.Add(v);
        m_refConstMap[v] = idx;
        return idx;
    }

    private byte AddRefConstByte(object? v, int line)
    {
        ushort idx = AddRefConst(v);
        if (idx > 255)
        {
            if (!m_reportedRefConstOverflow)
            {
                m_reportedRefConstOverflow = true;
                m_program.Diagnostics.Add(new(ZScriptDiagnosticSeverity.Error,
                    $"Method '{m_class.Name}.{m_method.Name}' exceeded 256-entry reference constant table limit",
                    new ZScriptSourceLocation(m_class.Name, line, 1)));
            }
            return 255;
        }
        return (byte)idx;
    }

    private void OptimizeMethodBytecode()
    {
        int codeLen = m_code.Count;
        if (codeLen == 0)
            return;

        // Pass 1: Path-sensitive CFG dead-store & dead pure-query elimination
        // (handles scoped/reused registers across sibling if/else blocks; replaces with Nop to preserve jump offsets)
        var isBranchTarget = new bool[codeLen + 1];
        for (int i = 0; i < codeLen; i++)
        {
            var ins = m_code[i];
            int target = ins.Op switch
            {
                VmOpcode.Jmp => i + 1 + ins.S24,
                VmOpcode.JmpIfFalse or VmOpcode.JmpIfTrue => i + 1 + ins.S16,
                _ => -1
            };
            if ((uint)target <= (uint)codeLen)
                isBranchTarget[target] = true;
        }

        var visitStamp = new int[codeLen + 1];
        var worklist = new int[Math.Min(codeLen + 1, 256)];
        int curStamp = 0;

        for (int round = 0; round < 4; round++)
        {
            bool changed = false;
            for (int i = 0; i < codeLen; i++)
            {
                var ins = m_code[i];
                switch (ins.Op)
                {
                    case VmOpcode.MoveD:
                    case VmOpcode.LoadIntImm:
                    case VmOpcode.LoadIntConst:
                        if (IsRegisterWriteDead(i, ZScriptRegKind.Int, ins.A, visitStamp, ref worklist, ref curStamp))
                        {
                            m_code[i] = new VmInstruction(VmOpcode.Nop);
                            changed = true;
                        }
                        break;
                    case VmOpcode.MoveF:
                    case VmOpcode.LoadFloatConst:
                        if (IsRegisterWriteDead(i, ZScriptRegKind.Float, ins.A, visitStamp, ref worklist, ref curStamp))
                        {
                            m_code[i] = new VmInstruction(VmOpcode.Nop);
                            changed = true;
                        }
                        break;
                    case VmOpcode.MoveS:
                    case VmOpcode.LoadStringConst:
                        if (IsRegisterWriteDead(i, ZScriptRegKind.String, ins.A, visitStamp, ref worklist, ref curStamp))
                        {
                            m_code[i] = new VmInstruction(VmOpcode.Nop);
                            changed = true;
                        }
                        break;
                    case VmOpcode.MoveA:
                    case VmOpcode.LoadRefConst:
                    case VmOpcode.LoadNull:
                        if (IsRegisterWriteDead(i, ZScriptRegKind.Ref, ins.A, visitStamp, ref worklist, ref curStamp))
                        {
                            m_code[i] = new VmInstruction(VmOpcode.Nop);
                            changed = true;
                        }
                        break;

                    case VmOpcode.CallStatic when i + 1 < codeLen && !isBranchTarget[i + 1]:
                    {
                        if (ins.A >= m_refConsts.Count || m_refConsts[ins.A] is not ZScriptMethodInfo m || !IsSideEffectFreeQueryMethod(m))
                            break;
                        var next = m_code[i + 1];
                        if (next.B != 0 || next.C != 0)
                            break;
                        ZScriptRegKind retBank = next.Op switch
                        {
                            VmOpcode.GetRetD => ZScriptRegKind.Int,
                            VmOpcode.GetRetF => ZScriptRegKind.Float,
                            VmOpcode.GetRetS => ZScriptRegKind.String,
                            VmOpcode.GetRetA => ZScriptRegKind.Ref,
                            _ => ZScriptRegKind.None
                        };
                        if (retBank == ZScriptRegKind.None)
                            break;
                        if (!IsRegisterWriteDead(i + 1, retBank, next.A, visitStamp, ref worklist, ref curStamp))
                            break;

                        int argCount = ins.B;
                        if (argCount == 0)
                        {
                            m_code[i] = new VmInstruction(VmOpcode.Nop);
                            m_code[i + 1] = new VmInstruction(VmOpcode.Nop);
                            changed = true;
                        }
                        else if (!isBranchTarget[i] && argCount <= 8)
                        {
                            Span<int> pushIndices = stackalloc int[8];
                            int matched = 0;
                            bool ok = true;
                            for (int k = i - 1; k >= 0 && matched < argCount; k--)
                            {
                                var pOp = m_code[k].Op;
                                if (pOp is VmOpcode.PushParamD or VmOpcode.PushParamF or VmOpcode.PushParamS or VmOpcode.PushParamA)
                                {
                                    pushIndices[matched++] = k;
                                }
                                else if (pOp is VmOpcode.CallStatic or VmOpcode.CallVirtual or VmOpcode.CallSuper or
                                         VmOpcode.CallArrayMethod or VmOpcode.CallMapMethod or VmOpcode.CallStringMethod or
                                         VmOpcode.Jmp or VmOpcode.JmpIfFalse or VmOpcode.JmpIfTrue or VmOpcode.Ret or VmOpcode.ThrowAbort)
                                {
                                    ok = false;
                                    break;
                                }
                                if (matched < argCount && isBranchTarget[k])
                                {
                                    ok = false;
                                    break;
                                }
                            }
                            if (ok && matched == argCount)
                            {
                                for (int k = 0; k < matched; k++)
                                    m_code[pushIndices[k]] = new VmInstruction(VmOpcode.Nop);
                                m_code[i] = new VmInstruction(VmOpcode.Nop);
                                m_code[i + 1] = new VmInstruction(VmOpcode.Nop);
                                changed = true;
                            }
                        }
                        break;
                    }
                }
            }

            if (!changed)
                break;
        }

        // Pass 2: Pool strictly non-escaping local struct NewObj allocations (e.g. LookExParams, FLineTraceData, FCheckPosition)
        int pooledSlot = 0;
        const int MaxPooledSlots = 8;
        for (int i = 0; i < codeLen && pooledSlot < MaxPooledSlots; i++)
        {
            var ins = m_code[i];
            if (ins.Op != VmOpcode.NewObj || ins.U16 >= m_refConsts.Count)
                continue;
            if (m_refConsts[ins.U16] is not ZScriptClass sCls || !sCls.IsPoolableLocalStruct())
                continue;

            byte reg = ins.A;
            if (!IsNonEscapingLocalStructReg(reg, sCls, isBranchTarget))
                continue;

            ushort pooledIdx = AddRefConst(new ZScriptPooledStructSpec(sCls, pooledSlot++));
            m_code[i] = VmInstruction.WithU16(VmOpcode.NewObj, reg, pooledIdx);
        }
    }

    private static bool IsSideEffectFreeQueryMethod(ZScriptMethodInfo m) =>
        m.IsNative && !m.IsVirtual && m.FastKind is
            ZScriptNativeMethodFastKind.ActorAimTarget or
            ZScriptNativeMethodFastKind.ActorDistance3D or
            ZScriptNativeMethodFastKind.ActorDistance3DSquared or
            ZScriptNativeMethodFastKind.ActorDistance2D or
            ZScriptNativeMethodFastKind.ActorResolveState or
            ZScriptNativeMethodFastKind.ActorFindState or
            ZScriptNativeMethodFastKind.InStateSequence or
            ZScriptNativeMethodFastKind.ActorIsFriend or
            ZScriptNativeMethodFastKind.ActorIsFrozen or
            ZScriptNativeMethodFastKind.LevelIsFrozen or
            ZScriptNativeMethodFastKind.ActorGetAge or
            ZScriptNativeMethodFastKind.ObjectGetClassName or
            ZScriptNativeMethodFastKind.ClassMetaGetClassName;

    private bool IsNonEscapingLocalStructReg(byte reg, ZScriptClass sCls, bool[] isBranchTarget)
    {
        if (m_outParamLocals.Count > 0)
            return false;
        int len = m_code.Count;
        for (int i = 0; i < len; i++)
        {
            var ins = m_code[i];
            switch (ins.Op)
            {
                case VmOpcode.Nop:
                case VmOpcode.LoadIntImm:
                case VmOpcode.LoadIntConst:
                case VmOpcode.LoadFloatConst:
                case VmOpcode.LoadStringConst:
                case VmOpcode.MoveD:
                case VmOpcode.MoveF:
                case VmOpcode.MoveS:
                case VmOpcode.IntToFloat:
                case VmOpcode.FloatToInt:
                case VmOpcode.IntToBool:
                case VmOpcode.FloatToBool:
                case VmOpcode.StringToBool:
                case VmOpcode.IntToString:
                case VmOpcode.FloatToString:
                case VmOpcode.NameToString:
                case VmOpcode.StringToName:
                case VmOpcode.StringToColor:
                case VmOpcode.StringToChar:
                case VmOpcode.AddI: case VmOpcode.SubI: case VmOpcode.MulI: case VmOpcode.DivI: case VmOpcode.DivU:
                case VmOpcode.ModI: case VmOpcode.ModU: case VmOpcode.NegI: case VmOpcode.AbsI: case VmOpcode.NotI:
                case VmOpcode.AndI: case VmOpcode.OrI: case VmOpcode.XorI: case VmOpcode.ShlI: case VmOpcode.ShrI:
                case VmOpcode.UShrI: case VmOpcode.MinI: case VmOpcode.MaxI:
                case VmOpcode.AddF: case VmOpcode.SubF: case VmOpcode.MulF: case VmOpcode.DivF: case VmOpcode.ModF:
                case VmOpcode.PowF: case VmOpcode.NegF: case VmOpcode.AbsF: case VmOpcode.MinF: case VmOpcode.MaxF:
                case VmOpcode.Flop: case VmOpcode.Atan2Deg:
                case VmOpcode.ConcatS: case VmOpcode.LenS: case VmOpcode.EqS: case VmOpcode.EqSNoCase:
                case VmOpcode.LtS: case VmOpcode.LeS: case VmOpcode.Cmp3S:
                case VmOpcode.EqI: case VmOpcode.NeI: case VmOpcode.LtI: case VmOpcode.LeI: case VmOpcode.LtU: case VmOpcode.LeU: case VmOpcode.Cmp3I:
                case VmOpcode.EqF: case VmOpcode.NeF: case VmOpcode.ApproxEqF: case VmOpcode.LtF: case VmOpcode.LeF: case VmOpcode.Cmp3F: case VmOpcode.OrderedF:
                case VmOpcode.Jmp: case VmOpcode.JmpIfFalse: case VmOpcode.JmpIfTrue: case VmOpcode.ThrowAbort:
                case VmOpcode.PushParamD: case VmOpcode.PushParamF: case VmOpcode.PushParamS:
                case VmOpcode.CallStringMethod:
                case VmOpcode.SetRetD: case VmOpcode.SetRetF: case VmOpcode.SetRetS:
                case VmOpcode.GetRetD: case VmOpcode.GetRetF: case VmOpcode.GetRetS:
                case VmOpcode.Ret:
                    break;

                case VmOpcode.NewObj:
                    if (ins.A == reg && (ins.U16 >= m_refConsts.Count || !ReferenceEquals(m_refConsts[ins.U16], sCls)))
                        return false;
                    break;

                // Safe non-escaping field accesses and checks on reg
                case VmOpcode.GetFieldI:
                case VmOpcode.GetFieldF:
                case VmOpcode.GetFieldS:
                    break;
                case VmOpcode.GetFieldA:
                    if (ins.A == reg) return false;
                    break;
                case VmOpcode.SetFieldI:
                case VmOpcode.SetFieldF:
                case VmOpcode.SetFieldS:
                    break;
                case VmOpcode.SetFieldA:
                    if (ins.B == reg) return false; // reg escaping into a field!
                    break;
                case VmOpcode.GetNativeField:
                {
                    var f = m_refConsts[ins.C] as ZScriptFieldInfo;
                    if (f != null && f.Type.RegKind == ZScriptRegKind.Ref && ins.A == reg)
                        return false;
                    break;
                }
                case VmOpcode.SetNativeField:
                {
                    var f = m_refConsts[ins.C] as ZScriptFieldInfo;
                    if (f != null && f.Type.RegKind == ZScriptRegKind.Ref && ins.B == reg)
                        return false;
                    break;
                }
                case VmOpcode.NullCheck:
                case VmOpcode.RefToBool:
                case VmOpcode.EqA:
                case VmOpcode.NeA:
                    break;

                // Passing reg as a parameter is safe ONLY when consumed by a native non-virtual CallStatic
                case VmOpcode.PushParamA:
                    if (ins.A == reg && !IsPushParamConsumedBySafeNativeCall(i, isBranchTarget))
                        return false;
                    break;

                // Any other instruction touching reg (MoveA, SetRetA, ArraySetA, VecClone, CallVirtual, etc.) -> conservatively escape
                default:
                    if (InstructionTouchesRegA(ins, reg, m_refConsts))
                        return false;
                    break;
            }
        }
        return true;
    }

    private bool IsPushParamConsumedBySafeNativeCall(int pushIdx, bool[] isBranchTarget)
    {
        // Walk forward within the same basic block tracking nested PushParam/Call depth until this push is consumed
        int depth = 1;
        int maxScan = Math.Min(m_code.Count, pushIdx + 32);
        for (int k = pushIdx + 1; k < maxScan; k++)
        {
            if (isBranchTarget[k])
                return false;
            var ins = m_code[k];
            switch (ins.Op)
            {
                case VmOpcode.Jmp:
                case VmOpcode.JmpIfFalse:
                case VmOpcode.JmpIfTrue:
                case VmOpcode.Ret:
                    return false;
                case VmOpcode.PushParamD:
                case VmOpcode.PushParamF:
                case VmOpcode.PushParamS:
                case VmOpcode.PushParamA:
                    depth++;
                    break;
                case VmOpcode.CallStatic:
                    if (ins.B >= depth)
                        return ins.A < m_refConsts.Count && m_refConsts[ins.A] is ZScriptMethodInfo m && m.IsNative && !m.IsVirtual;
                    depth -= ins.B;
                    break;
                case VmOpcode.CallVirtual:
                case VmOpcode.CallSuper:
                    if (ins.C >= depth)
                        return false;
                    depth -= ins.C;
                    break;
                case VmOpcode.CallArrayMethod:
                case VmOpcode.CallMapMethod:
                case VmOpcode.CallStringMethod:
                    if (ins.A >= depth)
                        return false;
                    depth -= ins.A;
                    break;
            }
        }
        return false;
    }

    private static bool InstructionTouchesRegA(VmInstruction ins, byte reg, List<object?> refConsts) => ins.Op switch
    {
        VmOpcode.LoadRefConst or VmOpcode.LoadNull or VmOpcode.LoadDefaultObj or VmOpcode.GetRetA => ins.A == reg,
        VmOpcode.MoveA or VmOpcode.VecClone or VmOpcode.DynCastObj or VmOpcode.DynCastClass or VmOpcode.VecNeg or VmOpcode.VecUnit or VmOpcode.QuatConj => ins.A == reg || ins.B == reg,
        VmOpcode.MakeVec2 or VmOpcode.MakeVec3 or VmOpcode.MakeVec4 or VmOpcode.CastStrToClass => ins.A == reg,
        VmOpcode.VecGetComp or VmOpcode.VecLen or VmOpcode.RefToString or VmOpcode.RefToName or VmOpcode.IsType or VmOpcode.SetRetA => ins.B == reg,
        VmOpcode.VecSetComp => ins.A == reg,
        VmOpcode.VecAdd or VmOpcode.VecSub or VmOpcode.VecCross or VmOpcode.QuatMul or VmOpcode.QuatMulVec3 => ins.A == reg || ins.B == reg || ins.C == reg,
        VmOpcode.VecMulScalar or VmOpcode.VecDivScalar => ins.A == reg || ins.B == reg,
        VmOpcode.VecDot or VmOpcode.VecEq or VmOpcode.IsTypeDyn => ins.B == reg || ins.C == reg,
        VmOpcode.NewObjDyn => ins.A == reg || (ins.C == 0 && ins.B == reg),
        VmOpcode.ArrayGetD or VmOpcode.ArrayGetF or VmOpcode.ArrayGetS => ins.B == reg,
        VmOpcode.ArrayGetA => ins.A == reg || ins.B == reg,
        VmOpcode.ArraySetD or VmOpcode.ArraySetF or VmOpcode.ArraySetS => ins.A == reg,
        VmOpcode.ArraySetA => ins.A == reg || ins.C == reg,
        VmOpcode.CallStatic => ins.A < refConsts.Count && refConsts[ins.A] is ZScriptMethodInfo cm && !cm.IsStatic && ins.C == reg,
        VmOpcode.CallVirtual or VmOpcode.CallSuper or VmOpcode.CallArrayMethod or VmOpcode.CallMapMethod => ins.B == reg,
        _ => true
    };

    private bool IsRegisterWriteDead(int defPc, ZScriptRegKind bank, byte reg, int[] visitStamp, ref int[] worklist, ref int curStamp)
    {
        int codeLen = m_code.Count;
        int startPc = defPc + 1;
        if (startPc >= codeLen)
            return true;

        int stamp = ++curStamp;
        int top = 0;
        worklist[top++] = startPc;

        while (top > 0)
        {
            int pc = worklist[--top];
            while ((uint)pc < (uint)codeLen)
            {
                if (visitStamp[pc] == stamp)
                    break;
                visitStamp[pc] = stamp;

                var ins = m_code[pc];
                if (InstructionReadsBankReg(ins, m_refConsts, bank, reg))
                    return false;
                if (InstructionOverwritesBankReg(ins, m_refConsts, bank, reg))
                    break;

                switch (ins.Op)
                {
                    case VmOpcode.Ret:
                    case VmOpcode.ThrowAbort:
                        pc = codeLen;
                        break;
                    case VmOpcode.Jmp:
                        pc = pc + 1 + ins.S24;
                        break;
                    case VmOpcode.JmpIfFalse:
                    case VmOpcode.JmpIfTrue:
                    {
                        int target = pc + 1 + ins.S16;
                        if ((uint)target < (uint)codeLen && visitStamp[target] != stamp)
                        {
                            if (top == worklist.Length)
                                Array.Resize(ref worklist, worklist.Length * 2);
                            worklist[top++] = target;
                        }
                        pc++;
                        break;
                    }
                    default:
                        pc++;
                        break;
                }
            }
        }
        return true;
    }

    private static bool InstructionOverwritesBankReg(VmInstruction ins, List<object?> refConsts, ZScriptRegKind bank, byte reg)
    {
        if (ins.A != reg)
            return false;
        return bank switch
        {
            ZScriptRegKind.Int => ins.Op is
                VmOpcode.LoadIntImm or VmOpcode.LoadIntConst or VmOpcode.MoveD or
                VmOpcode.FloatToInt or VmOpcode.IntToBool or VmOpcode.FloatToBool or VmOpcode.StringToBool or VmOpcode.RefToBool or
                VmOpcode.StringToName or VmOpcode.StringToColor or VmOpcode.StringToChar or VmOpcode.RefToName or
                VmOpcode.IsType or VmOpcode.IsTypeDyn or
                VmOpcode.AddI or VmOpcode.SubI or VmOpcode.MulI or VmOpcode.DivI or VmOpcode.DivU or VmOpcode.ModI or VmOpcode.ModU or
                VmOpcode.NegI or VmOpcode.AbsI or VmOpcode.NotI or VmOpcode.AndI or VmOpcode.OrI or VmOpcode.XorI or
                VmOpcode.ShlI or VmOpcode.ShrI or VmOpcode.UShrI or VmOpcode.MinI or VmOpcode.MaxI or
                VmOpcode.VecEq or VmOpcode.LenS or
                VmOpcode.EqS or VmOpcode.EqSNoCase or VmOpcode.LtS or VmOpcode.LeS or VmOpcode.Cmp3S or
                VmOpcode.EqI or VmOpcode.NeI or VmOpcode.LtI or VmOpcode.LeI or VmOpcode.LtU or VmOpcode.LeU or VmOpcode.Cmp3I or
                VmOpcode.EqF or VmOpcode.NeF or VmOpcode.ApproxEqF or VmOpcode.LtF or VmOpcode.LeF or VmOpcode.Cmp3F or VmOpcode.OrderedF or
                VmOpcode.EqA or VmOpcode.NeA or
                VmOpcode.GetFieldI or VmOpcode.ArrayGetD ||
                (ins.Op == VmOpcode.GetRetD && ins.C == 0) ||
                (ins.Op == VmOpcode.GetNativeField && ins.C < refConsts.Count && refConsts[ins.C] is ZScriptFieldInfo gf && gf.Type.RegKind == ZScriptRegKind.Int),

            ZScriptRegKind.Float => ins.Op is
                VmOpcode.LoadFloatConst or VmOpcode.MoveF or VmOpcode.IntToFloat or
                VmOpcode.AddF or VmOpcode.SubF or VmOpcode.MulF or VmOpcode.DivF or VmOpcode.ModF or VmOpcode.PowF or
                VmOpcode.NegF or VmOpcode.AbsF or VmOpcode.MinF or VmOpcode.MaxF or VmOpcode.Flop or VmOpcode.Atan2Deg or
                VmOpcode.VecGetComp or VmOpcode.VecDot or VmOpcode.VecLen or
                VmOpcode.GetFieldF or VmOpcode.ArrayGetF ||
                (ins.Op == VmOpcode.GetRetF && ins.C == 0) ||
                (ins.Op == VmOpcode.GetNativeField && ins.C < refConsts.Count && refConsts[ins.C] is ZScriptFieldInfo gf && gf.Type.RegKind == ZScriptRegKind.Float),

            ZScriptRegKind.String => ins.Op is
                VmOpcode.LoadStringConst or VmOpcode.MoveS or
                VmOpcode.IntToString or VmOpcode.FloatToString or VmOpcode.NameToString or VmOpcode.RefToString or
                VmOpcode.ConcatS or VmOpcode.GetFieldS or VmOpcode.ArrayGetS ||
                (ins.Op == VmOpcode.GetRetS && ins.C == 0) ||
                (ins.Op == VmOpcode.GetNativeField && ins.C < refConsts.Count && refConsts[ins.C] is ZScriptFieldInfo gf && gf.Type.RegKind == ZScriptRegKind.String),

            ZScriptRegKind.Ref => ins.Op is
                VmOpcode.LoadRefConst or VmOpcode.LoadNull or VmOpcode.MoveA or
                VmOpcode.VecClone or VmOpcode.DynCastObj or VmOpcode.DynCastClass or VmOpcode.CastStrToClass or
                VmOpcode.MakeVec2 or VmOpcode.MakeVec3 or VmOpcode.MakeVec4 or
                VmOpcode.VecAdd or VmOpcode.VecSub or VmOpcode.VecMulScalar or VmOpcode.VecDivScalar or
                VmOpcode.VecNeg or VmOpcode.VecCross or VmOpcode.VecUnit or
                VmOpcode.QuatMul or VmOpcode.QuatMulVec3 or VmOpcode.QuatConj or
                VmOpcode.NewObj or VmOpcode.NewObjDyn or VmOpcode.LoadDefaultObj or
                VmOpcode.GetFieldA or VmOpcode.ArrayGetA ||
                (ins.Op == VmOpcode.GetRetA && ins.C == 0) ||
                (ins.Op == VmOpcode.GetNativeField && ins.C < refConsts.Count && refConsts[ins.C] is ZScriptFieldInfo gf && gf.Type.RegKind == ZScriptRegKind.Ref),

            _ => false
        };
    }

    private static bool InstructionReadsBankReg(VmInstruction ins, List<object?> refConsts, ZScriptRegKind bank, byte reg)
    {
        switch (ins.Op)
        {
            case VmOpcode.Nop:
            case VmOpcode.LoadIntImm:
            case VmOpcode.LoadIntConst:
            case VmOpcode.LoadFloatConst:
            case VmOpcode.LoadStringConst:
            case VmOpcode.LoadRefConst:
            case VmOpcode.LoadNull:
            case VmOpcode.Jmp:
            case VmOpcode.ThrowAbort:
            case VmOpcode.NewObj:
            case VmOpcode.LoadDefaultObj:
            case VmOpcode.Ret:
                return false;

            case VmOpcode.MoveD:
            case VmOpcode.IntToFloat:
            case VmOpcode.IntToBool:
            case VmOpcode.IntToString:
            case VmOpcode.NameToString:
            case VmOpcode.NegI:
            case VmOpcode.AbsI:
            case VmOpcode.NotI:
            case VmOpcode.SetRetD:
                return bank == ZScriptRegKind.Int && ins.B == reg;
            case VmOpcode.MoveF:
            case VmOpcode.FloatToInt:
            case VmOpcode.FloatToBool:
            case VmOpcode.FloatToString:
            case VmOpcode.NegF:
            case VmOpcode.AbsF:
            case VmOpcode.Flop:
            case VmOpcode.SetRetF:
                return bank == ZScriptRegKind.Float && ins.B == reg;
            case VmOpcode.MoveS:
            case VmOpcode.StringToBool:
            case VmOpcode.StringToName:
            case VmOpcode.StringToColor:
            case VmOpcode.StringToChar:
            case VmOpcode.CastStrToClass:
            case VmOpcode.LenS:
            case VmOpcode.SetRetS:
            case VmOpcode.CallStringMethod:
                return bank == ZScriptRegKind.String && ins.B == reg;
            case VmOpcode.MoveA:
            case VmOpcode.RefToBool:
            case VmOpcode.RefToString:
            case VmOpcode.RefToName:
            case VmOpcode.VecClone:
            case VmOpcode.DynCastObj:
            case VmOpcode.DynCastClass:
            case VmOpcode.IsType:
            case VmOpcode.VecGetComp:
            case VmOpcode.VecNeg:
            case VmOpcode.VecLen:
            case VmOpcode.VecUnit:
            case VmOpcode.QuatConj:
            case VmOpcode.GetFieldI:
            case VmOpcode.GetFieldF:
            case VmOpcode.GetFieldS:
            case VmOpcode.GetFieldA:
            case VmOpcode.GetNativeField:
            case VmOpcode.CallVirtual:
            case VmOpcode.CallSuper:
            case VmOpcode.CallArrayMethod:
            case VmOpcode.CallMapMethod:
            case VmOpcode.SetRetA:
                return bank == ZScriptRegKind.Ref && ins.B == reg;

            case VmOpcode.AddI: case VmOpcode.SubI: case VmOpcode.MulI: case VmOpcode.DivI: case VmOpcode.DivU:
            case VmOpcode.ModI: case VmOpcode.ModU: case VmOpcode.AndI: case VmOpcode.OrI: case VmOpcode.XorI:
            case VmOpcode.ShlI: case VmOpcode.ShrI: case VmOpcode.UShrI: case VmOpcode.MinI: case VmOpcode.MaxI:
            case VmOpcode.EqI: case VmOpcode.NeI: case VmOpcode.LtI: case VmOpcode.LeI: case VmOpcode.LtU: case VmOpcode.LeU: case VmOpcode.Cmp3I:
                return bank == ZScriptRegKind.Int && (ins.B == reg || ins.C == reg);

            case VmOpcode.AddF: case VmOpcode.SubF: case VmOpcode.MulF: case VmOpcode.DivF: case VmOpcode.ModF:
            case VmOpcode.PowF: case VmOpcode.MinF: case VmOpcode.MaxF: case VmOpcode.Atan2Deg:
            case VmOpcode.MakeVec2:
            case VmOpcode.EqF: case VmOpcode.NeF: case VmOpcode.ApproxEqF: case VmOpcode.LtF: case VmOpcode.LeF: case VmOpcode.Cmp3F: case VmOpcode.OrderedF:
                return bank == ZScriptRegKind.Float && (ins.B == reg || ins.C == reg);

            case VmOpcode.MakeVec3:
                return bank == ZScriptRegKind.Float && (ins.B == reg || ins.B + 1 == reg || ins.C == reg);
            case VmOpcode.MakeVec4:
                return bank == ZScriptRegKind.Float && (ins.B == reg || ins.B + 1 == reg || ins.B + 2 == reg || ins.C == reg);

            case VmOpcode.VecSetComp:
                return (bank == ZScriptRegKind.Ref && ins.A == reg) || (bank == ZScriptRegKind.Float && ins.B == reg);
            case VmOpcode.VecMulScalar:
            case VmOpcode.VecDivScalar:
                return (bank == ZScriptRegKind.Ref && ins.B == reg) || (bank == ZScriptRegKind.Float && ins.C == reg);
            case VmOpcode.VecAdd: case VmOpcode.VecSub: case VmOpcode.VecDot: case VmOpcode.VecCross:
            case VmOpcode.VecEq: case VmOpcode.QuatMul: case VmOpcode.QuatMulVec3:
            case VmOpcode.EqA: case VmOpcode.NeA: case VmOpcode.IsTypeDyn:
                return bank == ZScriptRegKind.Ref && (ins.B == reg || ins.C == reg);

            case VmOpcode.ConcatS: case VmOpcode.EqS: case VmOpcode.EqSNoCase: case VmOpcode.LtS: case VmOpcode.LeS: case VmOpcode.Cmp3S:
                return bank == ZScriptRegKind.String && (ins.B == reg || ins.C == reg);

            case VmOpcode.JmpIfFalse:
            case VmOpcode.JmpIfTrue:
            case VmOpcode.PushParamD:
                return bank == ZScriptRegKind.Int && ins.A == reg;
            case VmOpcode.PushParamF:
                return bank == ZScriptRegKind.Float && ins.A == reg;
            case VmOpcode.PushParamS:
                return bank == ZScriptRegKind.String && ins.A == reg;
            case VmOpcode.NullCheck:
            case VmOpcode.PushParamA:
                return bank == ZScriptRegKind.Ref && ins.A == reg;

            case VmOpcode.NewObjDyn:
                return ins.C == 1 ? (bank == ZScriptRegKind.String && ins.B == reg) : (bank == ZScriptRegKind.Ref && ins.B == reg);

            case VmOpcode.SetFieldI: return (bank == ZScriptRegKind.Ref && ins.A == reg) || (bank == ZScriptRegKind.Int && ins.B == reg);
            case VmOpcode.SetFieldF: return (bank == ZScriptRegKind.Ref && ins.A == reg) || (bank == ZScriptRegKind.Float && ins.B == reg);
            case VmOpcode.SetFieldS: return (bank == ZScriptRegKind.Ref && ins.A == reg) || (bank == ZScriptRegKind.String && ins.B == reg);
            case VmOpcode.SetFieldA: return bank == ZScriptRegKind.Ref && (ins.A == reg || ins.B == reg);

            case VmOpcode.SetNativeField:
                if (bank == ZScriptRegKind.Ref && ins.A == reg)
                    return true;
                if (ins.C < refConsts.Count && refConsts[ins.C] is ZScriptFieldInfo sf)
                {
                    var expected = sf.Type.RegKind == ZScriptRegKind.None ? ZScriptRegKind.Ref : sf.Type.RegKind;
                    return bank == expected && ins.B == reg;
                }
                return ins.B == reg;

            case VmOpcode.ArrayGetD:
            case VmOpcode.ArrayGetF:
            case VmOpcode.ArrayGetS:
            case VmOpcode.ArrayGetA:
                return (bank == ZScriptRegKind.Ref && ins.B == reg) || (bank == ZScriptRegKind.Int && ins.C == reg);

            case VmOpcode.ArraySetD: return (bank == ZScriptRegKind.Ref && ins.A == reg) || (bank == ZScriptRegKind.Int && (ins.B == reg || ins.C == reg));
            case VmOpcode.ArraySetF: return (bank == ZScriptRegKind.Ref && ins.A == reg) || (bank == ZScriptRegKind.Int && ins.B == reg) || (bank == ZScriptRegKind.Float && ins.C == reg);
            case VmOpcode.ArraySetS: return (bank == ZScriptRegKind.Ref && ins.A == reg) || (bank == ZScriptRegKind.Int && ins.B == reg) || (bank == ZScriptRegKind.String && ins.C == reg);
            case VmOpcode.ArraySetA: return (bank == ZScriptRegKind.Ref && (ins.A == reg || ins.C == reg)) || (bank == ZScriptRegKind.Int && ins.B == reg);

            case VmOpcode.CallStatic:
                return bank == ZScriptRegKind.Ref && ins.C == reg &&
                       ins.A < refConsts.Count && refConsts[ins.A] is ZScriptMethodInfo cm && !cm.IsStatic;

            case VmOpcode.GetRetD: return ins.C != 0 && bank == ZScriptRegKind.Int && ins.A == reg;
            case VmOpcode.GetRetF: return ins.C != 0 && bank == ZScriptRegKind.Float && ins.A == reg;
            case VmOpcode.GetRetS: return ins.C != 0 && bank == ZScriptRegKind.String && ins.A == reg;
            case VmOpcode.GetRetA: return ins.C != 0 && bank == ZScriptRegKind.Ref && ins.A == reg;

            default:
                return ins.A == reg || ins.B == reg || ins.C == reg;
        }
    }

    private static bool NeedsValueClone(ZScriptType type)
    {
        if (type.IsVector)
            return true;
        if (type.Kind == ZScriptTypeKind.Struct && type.ClassDef != null && !type.ClassDef.IsNative &&
            !type.ClassDef.Name.Equals("MapIterator", StringComparison.OrdinalIgnoreCase))
            return true;
        return false;
    }

    private static bool IsVectorSwizzle(string s)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] is not ('x' or 'y' or 'z' or 'w'))
                return false;
        }
        return true;
    }

    private static byte VectorCompIndex(char c) => c switch { 'x' => 0, 'y' => 1, 'z' => 2, _ => 3 };

    private void PushScope() => m_scopes.Push(new ScopeFrame(m_pinnedRegD, m_pinnedRegF, m_pinnedRegS, m_pinnedRegA));

    private void PopScope()
    {
        var frame = m_scopes.Pop();
        m_pinnedRegD = frame.SavedPinD;
        m_pinnedRegF = frame.SavedPinF;
        m_pinnedRegS = frame.SavedPinS;
        m_pinnedRegA = frame.SavedPinA;
        ResetTemps();
    }

    private void DeclareLocal(string name, ZScriptType type, byte reg)
    {
        m_scopes.Peek().Vars[name] = new LocalVar(name, type, reg);
    }

    private LocalVar? FindLocal(string name)
    {
        foreach (var scope in m_scopes)
        {
            if (scope.Vars.TryGetValue(name, out var v))
                return v;
        }
        return null;
    }
}
