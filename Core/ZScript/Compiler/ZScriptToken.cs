namespace Helion.ZScript.Compiler;

public enum ZScriptTokenKind
{
    Eof = 0,
    Invalid,

    // Literals & identifiers
    Identifier,
    IntLiteral,
    UIntLiteral,
    FloatLiteral,
    StringLiteral,
    NameLiteral,

    // Preprocessor
    HashInclude,

    // Punctuation
    LParen,        // (
    RParen,        // )
    LBrace,        // {
    RBrace,        // }
    LBracket,      // [
    RBracket,      // ]
    Semicolon,     // ;
    Comma,         // ,
    Dot,           // .
    Colon,         // :
    DoubleColon,   // ::
    Question,      // ?
    Arrow,         // ->
    Ellipsis,      // ...
    At,            // @
    Backslash,     // \ (used in sprite frame names like VILE [\] 4)

    // Operators (matching UZDoom zcc-parse.lemon)
    Assign,        // =
    AddAssign,     // +=
    SubAssign,     // -=
    MulAssign,     // *=
    DivAssign,     // /=
    ModAssign,     // %=
    LshAssign,     // <<=
    RshAssign,     // >>=
    UrshAssign,    // >>>=
    AndAssign,     // &=
    OrAssign,      // |=
    XorAssign,     // ^=

    Plus,          // +
    Minus,         // -
    Star,          // *
    Slash,         // /
    Percent,       // %
    Power,         // **
    PlusPlus,      // ++
    MinusMinus,    // --

    Amp,           // &
    Pipe,          // |
    Caret,         // ^
    Tilde,         // ~
    Bang,          // !
    Lsh,           // <<
    Rsh,           // >>
    Ursh,          // >>>

    AndAnd,        // &&
    OrOr,          // ||

    EqEq,          // ==
    NotEq,         // !=
    ApproxEq,      // ~==
    Less,          // <
    Greater,       // >
    LessEq,        // <=
    GreaterEq,     // >=
    LtGtEq,        // <>=
    LtEqGt,        // <=>

    DotDot,        // ..

    // Keywords
    Abstract,
    Action,
    AlignOf,
    Array,
    Auto,
    Bool,
    Break,
    Byte,
    Case,
    Char,
    Class,
    ClearScope,
    Color,
    Const,
    Continue,
    Cross,
    Default,
    Deprecated,
    Do,
    DotOp,
    Double,
    Else,
    Enum,
    Extend,
    Fail,
    False,
    Final,
    FlagDef,
    Float,
    Float32,
    Float64,
    For,
    ForEach,
    Function,
    Goto,
    If,
    In,
    Int,
    Int8,
    Int16,
    Int32,
    Internal,
    Is,
    Latent,
    Let,
    Loop,
    Map,
    MapIterator,
    Meta,
    Mixin,
    Name,
    Native,
    NoDelay,
    Null,
    Out,
    Override,
    Play,
    Private,
    Property,
    Protected,
    Quat,
    ReadOnly,
    Replaces,
    Return,
    SByte,
    Sealed,
    Short,
    SizeOf,
    Sound,
    State,
    StateLabel,
    States,
    Static,
    Stop,
    String,
    Struct,
    Super,
    Switch,
    Transient,
    True,
    Ui,
    UInt,
    UInt8,
    UInt16,
    UInt32,
    UShort,
    Until,
    Var,
    VarArg,
    Vector2,
    Vector3,
    Vector4,
    Version,
    Virtual,
    VirtualScope,
    Void,
    Volatile,
    Wait,
    While
}

public readonly record struct ZScriptToken(
    ZScriptTokenKind Kind,
    string Text,
    ZScriptSourceLocation Location,
    long IntValue = 0,
    double FloatValue = 0.0)
{
    public override string ToString() => $"{Kind}('{Text}')@{Location}";
}
