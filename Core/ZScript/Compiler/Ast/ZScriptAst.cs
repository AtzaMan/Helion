using System;
using System.Collections.Generic;

namespace Helion.ZScript.Compiler.Ast;

[Flags]
public enum ZScriptModifiers
{
    None = 0,
    Abstract = 1 << 0,
    Final = 1 << 1,
    Native = 1 << 2,
    Static = 1 << 3,
    Virtual = 1 << 4,
    Override = 1 << 5,
    Private = 1 << 6,
    Protected = 1 << 7,
    ReadOnly = 1 << 8,
    Transient = 1 << 9,
    Meta = 1 << 10,
    Play = 1 << 11,
    Ui = 1 << 12,
    ClearScope = 1 << 13,
    VirtualScope = 1 << 14,
    Action = 1 << 15,
    VarArg = 1 << 16,
    Latent = 1 << 17,
    Internal = 1 << 18,
    Deprecated = 1 << 19,
    Extension = 1 << 20,
    Sealed = 1 << 21,
    Out = 1 << 22,
    In = 1 << 23,
    Volatile = 1 << 24,
}

public abstract class ZScriptNode(ZScriptSourceLocation location)
{
    public ZScriptSourceLocation Location { get; } = location;
}

public sealed class ZScriptCompilationUnit(ZScriptSourceLocation location, ZScriptVersion version) : ZScriptNode(location)
{
    public ZScriptVersion Version { get; set; } = version;
    public List<ZScriptDecl> Declarations { get; } = [];
}

// =========================================================================
// Type References
// =========================================================================

public abstract class ZScriptTypeRef(ZScriptSourceLocation location) : ZScriptNode(location);

public sealed class NamedTypeRef(ZScriptSourceLocation location, string name, bool isReadOnly = false) : ZScriptTypeRef(location)
{
    public string Name { get; } = name;
    public bool IsReadOnly { get; set; } = isReadOnly;
}

public sealed class GenericTypeRef(ZScriptSourceLocation location, string genericName, List<ZScriptTypeRef> typeArgs, bool isReadOnly = false) : ZScriptTypeRef(location)
{
    public string GenericName { get; } = genericName; // Array, Map, MapIterator, Class, Function
    public List<ZScriptTypeRef> TypeArguments { get; } = typeArgs;
    public bool IsReadOnly { get; set; } = isReadOnly;
}

public sealed class FixedArrayTypeRef(ZScriptSourceLocation location, ZScriptTypeRef elementType, ZScriptExpr? lengthExpr) : ZScriptTypeRef(location)
{
    public ZScriptTypeRef ElementType { get; } = elementType;
    public ZScriptExpr? LengthExpr { get; } = lengthExpr;
}

// =========================================================================
// Declarations
// =========================================================================

public abstract class ZScriptDecl(ZScriptSourceLocation location) : ZScriptNode(location);

public sealed class ZScriptClassDecl(ZScriptSourceLocation location, string name) : ZScriptDecl(location)
{
    public string Name { get; } = name;
    public string? ParentName { get; set; }
    public string? ReplacesName { get; set; }
    public ZScriptModifiers Modifiers { get; set; }
    public ZScriptVersion RequiredVersion { get; set; }
    public ZScriptVersion FileVersion { get; set; }
    public List<string> SealedAllowed { get; } = [];
    public List<ZScriptDecl> Members { get; } = [];
}

public sealed class ZScriptStructDecl(ZScriptSourceLocation location, string name) : ZScriptDecl(location)
{
    public string Name { get; } = name;
    public string? ParentName { get; set; }
    public ZScriptModifiers Modifiers { get; set; }
    public List<ZScriptDecl> Members { get; } = [];
}

public sealed class ZScriptMixinDecl(ZScriptSourceLocation location, string name) : ZScriptDecl(location)
{
    public string Name { get; } = name;
    public List<ZScriptDecl> Members { get; } = [];
}

public sealed class ZScriptMixinIncludeDecl(ZScriptSourceLocation location, string mixinName) : ZScriptDecl(location)
{
    public string MixinName { get; } = mixinName;
}

public sealed class ZScriptEnumDecl(ZScriptSourceLocation location, string? name, ZScriptTypeRef? underlyingType) : ZScriptDecl(location)
{
    public string? Name { get; } = name;
    public ZScriptTypeRef? UnderlyingType { get; } = underlyingType;
    public List<ZScriptEnumValue> Values { get; } = [];
}

public sealed class ZScriptEnumValue(ZScriptSourceLocation location, string name, ZScriptExpr? valueExpr) : ZScriptNode(location)
{
    public string Name { get; } = name;
    public ZScriptExpr? ValueExpr { get; } = valueExpr;
}

public sealed class ZScriptConstDecl(ZScriptSourceLocation location, string name, ZScriptExpr valueExpr, ZScriptTypeRef? explicitType = null, bool isArray = false) : ZScriptDecl(location)
{
    public string Name { get; } = name;
    public ZScriptTypeRef? ExplicitType { get; } = explicitType;
    public ZScriptExpr ValueExpr { get; } = valueExpr;
    public bool IsArray { get; } = isArray;
}

public sealed class ZScriptFieldDecl(ZScriptSourceLocation location, ZScriptTypeRef type, string name, ZScriptModifiers modifiers) : ZScriptDecl(location)
{
    public ZScriptTypeRef Type { get; } = type;
    public string Name { get; } = name;
    public ZScriptModifiers Modifiers { get; set; } = modifiers;
    public ZScriptExpr? Initializer { get; set; }
    public List<ZScriptExpr> ArrayDimensions { get; } = [];
}

public sealed class ZScriptPropertyDecl(ZScriptSourceLocation location, string name, List<string> fieldNames) : ZScriptDecl(location)
{
    public string Name { get; } = name;
    public List<string> FieldNames { get; } = fieldNames;
}

public sealed class ZScriptFlagDefDecl(ZScriptSourceLocation location, string flagName, string fieldName, int bitIndex) : ZScriptDecl(location)
{
    public string FlagName { get; } = flagName;
    public string FieldName { get; } = fieldName;
    public int BitIndex { get; } = bitIndex;
}

public sealed class ZScriptParamDecl(ZScriptSourceLocation location, ZScriptTypeRef type, string name, ZScriptModifiers modifiers, ZScriptExpr? defaultValue) : ZScriptNode(location)
{
    public ZScriptTypeRef Type { get; } = type;
    public string Name { get; } = name;
    public ZScriptModifiers Modifiers { get; set; } = modifiers;
    public ZScriptExpr? DefaultValue { get; } = defaultValue;
}

public sealed class ZScriptMethodDecl(ZScriptSourceLocation location, string name, List<ZScriptTypeRef> returnTypes, ZScriptModifiers modifiers) : ZScriptDecl(location)
{
    public string Name { get; } = name;
    public List<ZScriptTypeRef> ReturnTypes { get; } = returnTypes;
    public ZScriptModifiers Modifiers { get; set; } = modifiers;
    public List<string> ActionUsages { get; } = [];
    public List<ZScriptParamDecl> Parameters { get; } = [];
    public ZScriptBlockStmt? Body { get; set; }
    public ZScriptVersion FileVersion { get; set; }
}

// =========================================================================
// Default & States Blocks
// =========================================================================

public sealed class ZScriptDefaultBlock(ZScriptSourceLocation location) : ZScriptDecl(location)
{
    public List<ZScriptDefaultItem> Items { get; } = [];
}

public abstract class ZScriptDefaultItem(ZScriptSourceLocation location) : ZScriptNode(location);

public sealed class ZScriptDefaultFlag(ZScriptSourceLocation location, string name, bool set) : ZScriptDefaultItem(location)
{
    public string Name { get; } = name;
    public bool Set { get; } = set;
}

public sealed class ZScriptDefaultProperty(ZScriptSourceLocation location, string name, List<ZScriptExpr> values) : ZScriptDefaultItem(location)
{
    public string Name { get; } = name;
    public List<ZScriptExpr> Values { get; } = values;
}

public sealed class ZScriptStatesBlock(ZScriptSourceLocation location, List<string> stateUsages) : ZScriptDecl(location)
{
    public List<string> StateUsages { get; } = stateUsages;
    public List<ZScriptStateItem> Items { get; } = [];
}

public abstract class ZScriptStateItem(ZScriptSourceLocation location) : ZScriptNode(location);

public sealed class ZScriptStateLabel(ZScriptSourceLocation location, string label) : ZScriptStateItem(location)
{
    public string Label { get; } = label;
}

public enum ZScriptStateFlowKind
{
    Stop,
    Wait,
    Fail,
    Loop
}

public sealed class ZScriptStateFlow(ZScriptSourceLocation location, ZScriptStateFlowKind kind) : ZScriptStateItem(location)
{
    public ZScriptStateFlowKind Kind { get; } = kind;
}

public sealed class ZScriptStateGoto(ZScriptSourceLocation location, string? qualifier, string label, int offset) : ZScriptStateItem(location)
{
    public string? Qualifier { get; } = qualifier; // e.g. "Super" or class name
    public string Label { get; } = label;
    public int Offset { get; } = offset;
}

public sealed class ZScriptStateFrame(ZScriptSourceLocation location, string sprite, string frames, ZScriptExpr durationExpr) : ZScriptStateItem(location)
{
    public string Sprite { get; } = sprite;
    public string Frames { get; } = frames;
    public ZScriptExpr DurationExpr { get; } = durationExpr;
    public bool Bright { get; set; }
    public bool Fast { get; set; }
    public bool Slow { get; set; }
    public bool NoDelay { get; set; }
    public bool CanRaise { get; set; }
    public ZScriptExpr? OffsetX { get; set; }
    public ZScriptExpr? OffsetY { get; set; }
    public List<string> Lights { get; } = [];
    public ZScriptExpr? ActionCall { get; set; }
    public ZScriptBlockStmt? AnonymousBlock { get; set; }
}

// =========================================================================
// Statements
// =========================================================================

public abstract class ZScriptStmt(ZScriptSourceLocation location) : ZScriptNode(location);

public sealed class ZScriptBlockStmt(ZScriptSourceLocation location) : ZScriptStmt(location)
{
    public List<ZScriptStmt> Statements { get; } = [];
}

public sealed class ZScriptEmptyStmt(ZScriptSourceLocation location) : ZScriptStmt(location);

public sealed class ZScriptExprStmt(ZScriptSourceLocation location, ZScriptExpr expression) : ZScriptStmt(location)
{
    public ZScriptExpr Expression { get; } = expression;
}

public sealed class ZScriptVarDeclItem(ZScriptSourceLocation location, string name, ZScriptExpr? initializer, List<ZScriptExpr>? arrayDimensions = null) : ZScriptNode(location)
{
    public string Name { get; } = name;
    public ZScriptExpr? Initializer { get; } = initializer;
    public List<ZScriptExpr> ArrayDimensions { get; } = arrayDimensions ?? [];
}

public sealed class ZScriptVarDeclStmt(ZScriptSourceLocation location, ZScriptTypeRef? type, bool isLet, List<ZScriptVarDeclItem> variables, bool isStaticConst = false) : ZScriptStmt(location)
{
    public ZScriptTypeRef? Type { get; } = type;
    public bool IsLet { get; } = isLet;
    public bool IsStaticConst { get; } = isStaticConst;
    public List<ZScriptVarDeclItem> Variables { get; } = variables;
}

public sealed class ZScriptMultiVarDeclStmt(ZScriptSourceLocation location, List<string> names, ZScriptExpr initializer) : ZScriptStmt(location)
{
    public List<string> Names { get; } = names;
    public ZScriptExpr Initializer { get; } = initializer;
}

public sealed class ZScriptIfStmt(ZScriptSourceLocation location, ZScriptExpr condition, ZScriptStmt thenBranch, ZScriptStmt? elseBranch) : ZScriptStmt(location)
{
    public ZScriptExpr Condition { get; } = condition;
    public ZScriptStmt ThenBranch { get; } = thenBranch;
    public ZScriptStmt? ElseBranch { get; } = elseBranch;
}

public sealed class ZScriptWhileStmt(ZScriptSourceLocation location, ZScriptExpr condition, ZScriptStmt body, bool invertCondition = false) : ZScriptStmt(location)
{
    public ZScriptExpr Condition { get; } = condition;
    public ZScriptStmt Body { get; } = body;
    public bool InvertCondition { get; } = invertCondition; // until(...)
}

public sealed class ZScriptDoWhileStmt(ZScriptSourceLocation location, ZScriptStmt body, ZScriptExpr condition, bool invertCondition = false) : ZScriptStmt(location)
{
    public ZScriptStmt Body { get; } = body;
    public ZScriptExpr Condition { get; } = condition;
    public bool InvertCondition { get; } = invertCondition;
}

public sealed class ZScriptForStmt(ZScriptSourceLocation location, ZScriptStmt? initializer, ZScriptExpr? condition, List<ZScriptExpr> iterators, ZScriptStmt body) : ZScriptStmt(location)
{
    public ZScriptStmt? Initializer { get; } = initializer;
    public ZScriptExpr? Condition { get; } = condition;
    public List<ZScriptExpr> Iterators { get; } = iterators;
    public ZScriptStmt Body { get; } = body;
}

public sealed class ZScriptForEachStmt(ZScriptSourceLocation location, string valueVar, string? keyVar, ZScriptExpr collection, ZScriptStmt body) : ZScriptStmt(location)
{
    public string ValueVar { get; } = valueVar;
    public string? KeyVar { get; } = keyVar;
    public ZScriptExpr Collection { get; } = collection;
    public ZScriptStmt Body { get; } = body;
}

public sealed class ZScriptSwitchCase(ZScriptSourceLocation location, List<ZScriptExpr?> labels, List<ZScriptStmt> statements) : ZScriptNode(location)
{
    // null label represents 'default:'
    public List<ZScriptExpr?> Labels { get; } = labels;
    public List<ZScriptStmt> Statements { get; } = statements;
}

public sealed class ZScriptSwitchStmt(ZScriptSourceLocation location, ZScriptExpr expression, List<ZScriptSwitchCase> cases) : ZScriptStmt(location)
{
    public ZScriptExpr Expression { get; } = expression;
    public List<ZScriptSwitchCase> Cases { get; } = cases;
}

public sealed class ZScriptReturnStmt(ZScriptSourceLocation location, List<ZScriptExpr> values) : ZScriptStmt(location)
{
    public List<ZScriptExpr> Values { get; } = values;
}

public sealed class ZScriptBreakStmt(ZScriptSourceLocation location) : ZScriptStmt(location);
public sealed class ZScriptContinueStmt(ZScriptSourceLocation location) : ZScriptStmt(location);

// =========================================================================
// Expressions
// =========================================================================

public abstract class ZScriptExpr(ZScriptSourceLocation location) : ZScriptNode(location);

public sealed class IntLiteralExpr(ZScriptSourceLocation location, long value, bool isUnsigned = false) : ZScriptExpr(location)
{
    public long Value { get; } = value;
    public bool IsUnsigned { get; } = isUnsigned;
}

public sealed class FloatLiteralExpr(ZScriptSourceLocation location, double value) : ZScriptExpr(location)
{
    public double Value { get; } = value;
}

public sealed class StringLiteralExpr(ZScriptSourceLocation location, string value) : ZScriptExpr(location)
{
    public string Value { get; } = value;
}

public sealed class NameLiteralExpr(ZScriptSourceLocation location, string value) : ZScriptExpr(location)
{
    public string Value { get; } = value;
}

public sealed class BoolLiteralExpr(ZScriptSourceLocation location, bool value) : ZScriptExpr(location)
{
    public bool Value { get; } = value;
}

public sealed class NullLiteralExpr(ZScriptSourceLocation location) : ZScriptExpr(location);

public sealed class IdentifierExpr(ZScriptSourceLocation location, string name) : ZScriptExpr(location)
{
    public string Name { get; } = name;
}

public sealed class SuperExpr(ZScriptSourceLocation location) : ZScriptExpr(location);
public sealed class DefaultExpr(ZScriptSourceLocation location) : ZScriptExpr(location);

public enum ZScriptUnaryOp
{
    Plus,
    Negate,
    LogicalNot,
    BitwiseNot,
    PreIncrement,
    PreDecrement,
    PostIncrement,
    PostDecrement
}

public sealed class UnaryExpr(ZScriptSourceLocation location, ZScriptUnaryOp op, ZScriptExpr operand) : ZScriptExpr(location)
{
    public ZScriptUnaryOp Op { get; } = op;
    public ZScriptExpr Operand { get; } = operand;
}

public enum ZScriptBinaryOp
{
    Add,
    Sub,
    Mul,
    Div,
    Mod,
    Pow,
    Cross,
    Dot,
    BitAnd,
    BitOr,
    BitXor,
    ShiftLeft,
    ShiftRight,
    UnsignedShiftRight,
    Concat,
    Equal,
    NotEqual,
    ApproxEqual,
    Less,
    Greater,
    LessEq,
    GreaterEq,
    LtGtEq,
    LtEqGt,
    LogicalAnd,
    LogicalOr,
    Assign,
    AddAssign,
    SubAssign,
    MulAssign,
    DivAssign,
    ModAssign,
    LshAssign,
    RshAssign,
    UrshAssign,
    AndAssign,
    OrAssign,
    XorAssign
}

public sealed class BinaryExpr(ZScriptSourceLocation location, ZScriptBinaryOp op, ZScriptExpr left, ZScriptExpr right) : ZScriptExpr(location)
{
    public ZScriptBinaryOp Op { get; } = op;
    public ZScriptExpr Left { get; } = left;
    public ZScriptExpr Right { get; } = right;
}

public sealed class TernaryExpr(ZScriptSourceLocation location, ZScriptExpr condition, ZScriptExpr thenExpr, ZScriptExpr elseExpr) : ZScriptExpr(location)
{
    public ZScriptExpr Condition { get; } = condition;
    public ZScriptExpr ThenExpr { get; } = thenExpr;
    public ZScriptExpr ElseExpr { get; } = elseExpr;
}

public sealed class MultiAssignExpr(ZScriptSourceLocation location, List<ZScriptExpr> targets, ZScriptExpr value) : ZScriptExpr(location)
{
    public List<ZScriptExpr> Targets { get; } = targets;
    public ZScriptExpr Value { get; } = value;
}

public sealed class CallArgument(ZScriptSourceLocation location, string? name, ZScriptExpr value) : ZScriptNode(location)
{
    public string? Name { get; } = name;
    public ZScriptExpr Value { get; } = value;
}

public sealed class CallExpr(ZScriptSourceLocation location, ZScriptExpr callee, List<CallArgument> arguments) : ZScriptExpr(location)
{
    public ZScriptExpr Callee { get; } = callee;
    public List<CallArgument> Arguments { get; } = arguments;
}

public sealed class MemberAccessExpr(ZScriptSourceLocation location, ZScriptExpr target, string memberName) : ZScriptExpr(location)
{
    public ZScriptExpr Target { get; } = target;
    public string MemberName { get; } = memberName;
}

public sealed class ScopeAccessExpr(ZScriptSourceLocation location, ZScriptExpr target, string memberName) : ZScriptExpr(location)
{
    public ZScriptExpr Target { get; } = target;
    public string MemberName { get; } = memberName;
}

public sealed class IndexExpr(ZScriptSourceLocation location, ZScriptExpr target, ZScriptExpr index) : ZScriptExpr(location)
{
    public ZScriptExpr Target { get; } = target;
    public ZScriptExpr Index { get; } = index;
}

public sealed class VectorLiteralExpr(ZScriptSourceLocation location, List<ZScriptExpr> components) : ZScriptExpr(location)
{
    public List<ZScriptExpr> Components { get; } = components;
}

public sealed class CastExpr(ZScriptSourceLocation location, ZScriptTypeRef targetType, ZScriptExpr operand) : ZScriptExpr(location)
{
    public ZScriptTypeRef TargetType { get; } = targetType;
    public ZScriptExpr Operand { get; } = operand;
}

public sealed class IsExpr : ZScriptExpr
{
    public ZScriptExpr Operand { get; }
    public ZScriptTypeRef? TargetType { get; }
    public ZScriptExpr? TargetExpr { get; }

    public IsExpr(ZScriptSourceLocation location, ZScriptExpr operand, ZScriptTypeRef targetType) : base(location)
    {
        Operand = operand;
        TargetType = targetType;
    }

    public IsExpr(ZScriptSourceLocation location, ZScriptExpr operand, ZScriptExpr targetExpr) : base(location)
    {
        Operand = operand;
        TargetExpr = targetExpr;
    }
}

public sealed class ArrayInitializerExpr(ZScriptSourceLocation location, List<ZScriptExpr> elements) : ZScriptExpr(location)
{
    public List<ZScriptExpr> Elements { get; } = elements;
}
