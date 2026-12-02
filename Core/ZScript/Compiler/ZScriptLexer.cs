using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Helion.ZScript.Compiler;

/// <summary>
/// Hand-written ZScript lexer supporting UZDoom ZScript 2.4 - 5.0.0 tokens,
/// comments, hex/binary/float/string/name literals, and multi-character operators.
/// </summary>
public sealed class ZScriptLexer
{
    private static readonly Dictionary<string, ZScriptTokenKind> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        ["abstract"] = ZScriptTokenKind.Abstract,
        ["action"] = ZScriptTokenKind.Action,
        ["alignof"] = ZScriptTokenKind.AlignOf,
        ["array"] = ZScriptTokenKind.Array,
        ["auto"] = ZScriptTokenKind.Auto,
        ["bool"] = ZScriptTokenKind.Bool,
        ["break"] = ZScriptTokenKind.Break,
        ["byte"] = ZScriptTokenKind.Byte,
        ["case"] = ZScriptTokenKind.Case,
        ["char"] = ZScriptTokenKind.Char,
        ["class"] = ZScriptTokenKind.Class,
        ["clearscope"] = ZScriptTokenKind.ClearScope,
        ["color"] = ZScriptTokenKind.Color,
        ["const"] = ZScriptTokenKind.Const,
        ["continue"] = ZScriptTokenKind.Continue,
        ["cross"] = ZScriptTokenKind.Cross,
        ["default"] = ZScriptTokenKind.Default,
        ["deprecated"] = ZScriptTokenKind.Deprecated,
        ["do"] = ZScriptTokenKind.Do,
        ["dot"] = ZScriptTokenKind.DotOp,
        ["double"] = ZScriptTokenKind.Double,
        ["else"] = ZScriptTokenKind.Else,
        ["enum"] = ZScriptTokenKind.Enum,
        ["extend"] = ZScriptTokenKind.Extend,
        ["fail"] = ZScriptTokenKind.Fail,
        ["false"] = ZScriptTokenKind.False,
        ["final"] = ZScriptTokenKind.Final,
        ["flagdef"] = ZScriptTokenKind.FlagDef,
        ["float"] = ZScriptTokenKind.Float,
        ["float32"] = ZScriptTokenKind.Float32,
        ["float64"] = ZScriptTokenKind.Float64,
        ["for"] = ZScriptTokenKind.For,
        ["foreach"] = ZScriptTokenKind.ForEach,
        ["function"] = ZScriptTokenKind.Function,
        ["goto"] = ZScriptTokenKind.Goto,
        ["if"] = ZScriptTokenKind.If,
        ["in"] = ZScriptTokenKind.In,
        ["int"] = ZScriptTokenKind.Int,
        ["int8"] = ZScriptTokenKind.Int8,
        ["int16"] = ZScriptTokenKind.Int16,
        ["int32"] = ZScriptTokenKind.Int32,
        ["internal"] = ZScriptTokenKind.Internal,
        ["is"] = ZScriptTokenKind.Is,
        ["latent"] = ZScriptTokenKind.Latent,
        ["let"] = ZScriptTokenKind.Let,
        ["loop"] = ZScriptTokenKind.Loop,
        ["map"] = ZScriptTokenKind.Map,
        ["mapiterator"] = ZScriptTokenKind.MapIterator,
        ["meta"] = ZScriptTokenKind.Meta,
        ["mixin"] = ZScriptTokenKind.Mixin,
        ["name"] = ZScriptTokenKind.Name,
        ["native"] = ZScriptTokenKind.Native,
        ["nodelay"] = ZScriptTokenKind.NoDelay,
        ["null"] = ZScriptTokenKind.Null,
        ["out"] = ZScriptTokenKind.Out,
        ["override"] = ZScriptTokenKind.Override,
        ["play"] = ZScriptTokenKind.Play,
        ["private"] = ZScriptTokenKind.Private,
        ["property"] = ZScriptTokenKind.Property,
        ["protected"] = ZScriptTokenKind.Protected,
        ["quat"] = ZScriptTokenKind.Quat,
        ["readonly"] = ZScriptTokenKind.ReadOnly,
        ["replaces"] = ZScriptTokenKind.Replaces,
        ["return"] = ZScriptTokenKind.Return,
        ["sbyte"] = ZScriptTokenKind.SByte,
        ["sealed"] = ZScriptTokenKind.Sealed,
        ["short"] = ZScriptTokenKind.Short,
        ["sizeof"] = ZScriptTokenKind.SizeOf,
        ["sound"] = ZScriptTokenKind.Sound,
        ["state"] = ZScriptTokenKind.State,
        ["statelabel"] = ZScriptTokenKind.StateLabel,
        ["states"] = ZScriptTokenKind.States,
        ["static"] = ZScriptTokenKind.Static,
        ["stop"] = ZScriptTokenKind.Stop,
        ["string"] = ZScriptTokenKind.String,
        ["struct"] = ZScriptTokenKind.Struct,
        ["super"] = ZScriptTokenKind.Super,
        ["switch"] = ZScriptTokenKind.Switch,
        ["transient"] = ZScriptTokenKind.Transient,
        ["true"] = ZScriptTokenKind.True,
        ["ui"] = ZScriptTokenKind.Ui,
        ["uint"] = ZScriptTokenKind.UInt,
        ["uint8"] = ZScriptTokenKind.UInt8,
        ["uint16"] = ZScriptTokenKind.UInt16,
        ["uint32"] = ZScriptTokenKind.UInt32,
        ["ushort"] = ZScriptTokenKind.UShort,
        ["until"] = ZScriptTokenKind.Until,
        ["var"] = ZScriptTokenKind.Var,
        ["vararg"] = ZScriptTokenKind.VarArg,
        ["vector2"] = ZScriptTokenKind.Vector2,
        ["vector3"] = ZScriptTokenKind.Vector3,
        ["vector4"] = ZScriptTokenKind.Vector4,
        ["version"] = ZScriptTokenKind.Version,
        ["virtual"] = ZScriptTokenKind.Virtual,
        ["virtualscope"] = ZScriptTokenKind.VirtualScope,
        ["void"] = ZScriptTokenKind.Void,
        ["volatile"] = ZScriptTokenKind.Volatile,
        ["wait"] = ZScriptTokenKind.Wait,
        ["while"] = ZScriptTokenKind.While,
    };

    private readonly string m_source;
    private readonly string m_fileName;
    private readonly List<ZScriptDiagnostic> m_diagnostics;
    private int m_pos;
    private int m_line = 1;
    private int m_column = 1;

    public ZScriptLexer(string source, string fileName, List<ZScriptDiagnostic> diagnostics)
    {
        m_source = source ?? string.Empty;
        m_fileName = fileName;
        m_diagnostics = diagnostics;
        if (m_source.Length > 0 && m_source[0] == '\uFEFF')
            m_pos = 1;
    }

    public List<ZScriptToken> Tokenize()
    {
        var tokens = new List<ZScriptToken>(Math.Max(64, m_source.Length / 6));
        while (true)
        {
            SkipWhitespaceAndComments();
            var loc = CurrentLocation();
            if (IsEof())
            {
                tokens.Add(new ZScriptToken(ZScriptTokenKind.Eof, string.Empty, loc));
                return tokens;
            }

            char c = Peek();
            if (c == '#')
            {
                tokens.Add(ReadDirective(loc));
                continue;
            }

            if (c == '"')
            {
                tokens.Add(ReadStringLiteral(loc));
                continue;
            }

            if (c == '\'')
            {
                tokens.Add(ReadNameLiteral(loc));
                continue;
            }

            if (IsDigit(c) || (c == '.' && IsDigit(Peek(1))))
            {
                tokens.Add(ReadNumber(loc));
                continue;
            }

            if (IsIdentStart(c))
            {
                tokens.Add(ReadIdentifierOrKeyword(loc));
                continue;
            }

            tokens.Add(ReadOperatorOrPunctuation(loc));
        }
    }

    private ZScriptSourceLocation CurrentLocation() => new(m_fileName, m_line, m_column);

    private bool IsEof(int offset = 0) => m_pos + offset >= m_source.Length;

    private char Peek(int offset = 0) => m_pos + offset < m_source.Length ? m_source[m_pos + offset] : '\0';

    private char Advance()
    {
        char c = m_source[m_pos++];
        if (c == '\n')
        {
            m_line++;
            m_column = 1;
        }
        else
        {
            m_column++;
        }
        return c;
    }

    private bool Match(char expected)
    {
        if (IsEof() || m_source[m_pos] != expected)
            return false;
        Advance();
        return true;
    }

    private void SkipWhitespaceAndComments()
    {
        while (!IsEof())
        {
            char c = Peek();
            if (char.IsWhiteSpace(c))
            {
                Advance();
                continue;
            }

            if (c == '/' && Peek(1) == '/')
            {
                Advance();
                Advance();
                while (!IsEof() && Peek() != '\n')
                    Advance();
                continue;
            }

            if (c == '/' && Peek(1) == '*')
            {
                var startLoc = CurrentLocation();
                Advance();
                Advance();
                bool closed = false;
                while (!IsEof())
                {
                    if (Peek() == '*' && Peek(1) == '/')
                    {
                        Advance();
                        Advance();
                        closed = true;
                        break;
                    }
                    Advance();
                }

                if (!closed)
                    m_diagnostics.Add(new(ZScriptDiagnosticSeverity.Error, "Unterminated block comment", startLoc));
                continue;
            }

            break;
        }
    }

    private ZScriptToken ReadDirective(ZScriptSourceLocation loc)
    {
        int startPos = m_pos;
        Advance(); // '#'

        // Handle ZScript/DECORATE state sprite/frame placeholders: '####' or '#'
        if (Peek() == '#')
        {
            while (!IsEof() && Peek() == '#')
                Advance();
            return new ZScriptToken(ZScriptTokenKind.Identifier, m_source[startPos..m_pos], loc);
        }

        int look = 0;
        while (!IsEof(look) && (Peek(look) == ' ' || Peek(look) == '\t'))
            look++;
        if (!IsIdentStart(Peek(look)))
            return new ZScriptToken(ZScriptTokenKind.Identifier, "#", loc);

        while (!IsEof() && (Peek() == ' ' || Peek() == '\t'))
            Advance();

        int start = m_pos;
        while (!IsEof() && IsIdentPart(Peek()))
            Advance();

        string directive = m_source[start..m_pos];
        if (directive.Equals("include", StringComparison.OrdinalIgnoreCase))
            return new ZScriptToken(ZScriptTokenKind.HashInclude, "#include", loc);

        m_diagnostics.Add(new(ZScriptDiagnosticSeverity.Error, $"Unknown preprocessor directive '#{directive}'", loc));
        return new ZScriptToken(ZScriptTokenKind.Invalid, "#" + directive, loc);
    }

    private ZScriptToken ReadStringLiteral(ZScriptSourceLocation loc)
    {
        Advance(); // opening '"'
        var sb = new StringBuilder();
        while (!IsEof())
        {
            char c = Advance();
            if (c == '"')
                return new ZScriptToken(ZScriptTokenKind.StringLiteral, sb.ToString(), loc);

            if (c == '\\')
            {
                if (IsEof())
                    break;

                char esc = Advance();
                switch (esc)
                {
                    case 'n': sb.Append('\n'); break;
                    case 'r': sb.Append('\r'); break;
                    case 't': sb.Append('\t'); break;
                    case 'a': sb.Append('\a'); break;
                    case 'b': sb.Append('\b'); break;
                    case 'f': sb.Append('\f'); break;
                    case 'v': sb.Append('\v'); break;
                    case '0':
                    case '1':
                    case '2':
                    case '3':
                    case '4':
                    case '5':
                    case '6':
                    case '7':
                        sb.Append(ReadOctalEscape(esc));
                        break;
                    case '"': sb.Append('"'); break;
                    case '\'': sb.Append('\''); break;
                    case '\\': sb.Append('\\'); break;
                    case 'c':
                    case 'C':
                        // Preserve ZDoom color escape sequences (\cX / \c[Name])
                        sb.Append('\x1c');
                        break;
                    case 'x':
                    case 'X':
                        sb.Append(ReadHexEscape(2));
                        break;
                    case 'u':
                        sb.Append(ReadHexEscape(4));
                        break;
                    case '\r':
                        if (Peek() == '\n') Advance();
                        break;
                    case '\n':
                        break;
                    default:
                        sb.Append(esc);
                        break;
                }
            }
            else
            {
                sb.Append(c);
            }
        }

        m_diagnostics.Add(new(ZScriptDiagnosticSeverity.Error, "Unterminated string literal", loc));
        return new ZScriptToken(ZScriptTokenKind.StringLiteral, sb.ToString(), loc);
    }

    private char ReadOctalEscape(char firstDigit)
    {
        int value = firstDigit - '0';
        int count = 1;
        while (count < 3 && !IsEof() && Peek() >= '0' && Peek() <= '7')
        {
            value = (value << 3) | (Advance() - '0');
            count++;
        }
        return (char)(value & 0xFF);
    }

    private char ReadHexEscape(int maxDigits)
    {
        int value = 0;
        int count = 0;
        while (count < maxDigits && !IsEof() && IsHexDigit(Peek()))
        {
            value = (value << 4) | HexValue(Advance());
            count++;
        }
        return (char)value;
    }

    private ZScriptToken ReadNameLiteral(ZScriptSourceLocation loc)
    {
        Advance(); // opening '\''
        var sb = new StringBuilder();
        while (!IsEof())
        {
            char c = Advance();
            if (c == '\'')
                return new ZScriptToken(ZScriptTokenKind.NameLiteral, sb.ToString(), loc);

            if (c == '\\' && !IsEof())
                sb.Append(Advance());
            else
                sb.Append(c);
        }

        m_diagnostics.Add(new(ZScriptDiagnosticSeverity.Error, "Unterminated name literal", loc));
        return new ZScriptToken(ZScriptTokenKind.NameLiteral, sb.ToString(), loc);
    }

    private ZScriptToken ReadNumber(ZScriptSourceLocation loc)
    {
        int start = m_pos;

        // Hex literal 0x...
        if (Peek() == '0' && (Peek(1) == 'x' || Peek(1) == 'X'))
        {
            Advance();
            Advance();
            int hexStart = m_pos;
            while (!IsEof() && IsHexDigit(Peek()))
                Advance();

            string hexDigits = m_source[hexStart..m_pos];
            bool isUnsigned = ConsumeIntSuffix();
            ulong parsed = 0;
            if (hexDigits.Length == 0 || !ulong.TryParse(hexDigits, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out parsed))
                m_diagnostics.Add(new(ZScriptDiagnosticSeverity.Error, $"Invalid hexadecimal literal '{m_source[start..m_pos]}'", loc));

            return new ZScriptToken(
                isUnsigned || parsed > int.MaxValue ? ZScriptTokenKind.UIntLiteral : ZScriptTokenKind.IntLiteral,
                m_source[start..m_pos], loc, unchecked((long)parsed));
        }

        // Binary literal 0b...
        if (Peek() == '0' && (Peek(1) == 'b' || Peek(1) == 'B'))
        {
            Advance();
            Advance();
            ulong val = 0;
            int digits = 0;
            while (!IsEof() && (Peek() == '0' || Peek() == '1'))
            {
                val = (val << 1) | (uint)(Advance() - '0');
                digits++;
            }

            bool isUnsigned = ConsumeIntSuffix();
            if (digits == 0)
                m_diagnostics.Add(new(ZScriptDiagnosticSeverity.Error, $"Invalid binary literal '{m_source[start..m_pos]}'", loc));

            return new ZScriptToken(
                isUnsigned || val > int.MaxValue ? ZScriptTokenKind.UIntLiteral : ZScriptTokenKind.IntLiteral,
                m_source[start..m_pos], loc, unchecked((long)val));
        }

        bool isFloat = false;
        while (!IsEof() && IsDigit(Peek()))
            Advance();

        if (Peek() == '.' && Peek(1) != '.')
        {
            isFloat = true;
            Advance();
            while (!IsEof() && IsDigit(Peek()))
                Advance();
        }

        if (Peek() == 'e' || Peek() == 'E')
        {
            isFloat = true;
            Advance();
            if (Peek() == '+' || Peek() == '-')
                Advance();
            while (!IsEof() && IsDigit(Peek()))
                Advance();
        }

        if (isFloat || Peek() == 'f' || Peek() == 'F' || Peek() == 'd' || Peek() == 'D')
        {
            string rawNum = m_source[start..m_pos];
            if (Peek() == 'f' || Peek() == 'F' || Peek() == 'd' || Peek() == 'D')
                Advance();

            if (!double.TryParse(rawNum, NumberStyles.Float, CultureInfo.InvariantCulture, out double dval))
                m_diagnostics.Add(new(ZScriptDiagnosticSeverity.Error, $"Invalid floating-point literal '{m_source[start..m_pos]}'", loc));

            return new ZScriptToken(ZScriptTokenKind.FloatLiteral, m_source[start..m_pos], loc, 0, dval);
        }

        string intText = m_source[start..m_pos];
        bool unsigned = ConsumeIntSuffix();
        if (!ulong.TryParse(intText, NumberStyles.Integer, CultureInfo.InvariantCulture, out ulong ival))
        {
            m_diagnostics.Add(new(ZScriptDiagnosticSeverity.Error, $"Invalid integer literal '{m_source[start..m_pos]}'", loc));
            ival = 0;
        }

        return new ZScriptToken(
            unsigned || ival > int.MaxValue ? ZScriptTokenKind.UIntLiteral : ZScriptTokenKind.IntLiteral,
            m_source[start..m_pos], loc, unchecked((long)ival));
    }

    private bool ConsumeIntSuffix()
    {
        bool unsigned = false;
        while (!IsEof())
        {
            char c = Peek();
            if (c == 'u' || c == 'U')
            {
                unsigned = true;
                Advance();
            }
            else if (c == 'l' || c == 'L')
            {
                Advance();
            }
            else
            {
                break;
            }
        }
        return unsigned;
    }

    private ZScriptToken ReadIdentifierOrKeyword(ZScriptSourceLocation loc)
    {
        int start = m_pos;
        while (!IsEof() && IsIdentPart(Peek()))
            Advance();

        string text = m_source[start..m_pos];
        if (Keywords.TryGetValue(text, out var kw))
            return new ZScriptToken(kw, text, loc);

        return new ZScriptToken(ZScriptTokenKind.Identifier, text, loc);
    }

    private ZScriptToken ReadOperatorOrPunctuation(ZScriptSourceLocation loc)
    {
        char c = Advance();
        switch (c)
        {
            case '(': return new(ZScriptTokenKind.LParen, "(", loc);
            case ')': return new(ZScriptTokenKind.RParen, ")", loc);
            case '{': return new(ZScriptTokenKind.LBrace, "{", loc);
            case '}': return new(ZScriptTokenKind.RBrace, "}", loc);
            case '[': return new(ZScriptTokenKind.LBracket, "[", loc);
            case ']': return new(ZScriptTokenKind.RBracket, "]", loc);
            case ';': return new(ZScriptTokenKind.Semicolon, ";", loc);
            case ',': return new(ZScriptTokenKind.Comma, ",", loc);
            case '?': return new(ZScriptTokenKind.Question, "?", loc);
            case '@': return new(ZScriptTokenKind.At, "@", loc);
            case '\\': return new(ZScriptTokenKind.Backslash, "\\", loc);
            case ':':
                return Match(':') ? new(ZScriptTokenKind.DoubleColon, "::", loc) : new(ZScriptTokenKind.Colon, ":", loc);
            case '.':
                if (Match('.'))
                    return Match('.') ? new(ZScriptTokenKind.Ellipsis, "...", loc) : new(ZScriptTokenKind.DotDot, "..", loc);
                return new(ZScriptTokenKind.Dot, ".", loc);
            case '+':
                if (Match('+')) return new(ZScriptTokenKind.PlusPlus, "++", loc);
                if (Match('=')) return new(ZScriptTokenKind.AddAssign, "+=", loc);
                return new(ZScriptTokenKind.Plus, "+", loc);
            case '-':
                if (Match('-')) return new(ZScriptTokenKind.MinusMinus, "--", loc);
                if (Match('=')) return new(ZScriptTokenKind.SubAssign, "-=", loc);
                if (Match('>')) return new(ZScriptTokenKind.Arrow, "->", loc);
                return new(ZScriptTokenKind.Minus, "-", loc);
            case '*':
                if (Match('*')) return new(ZScriptTokenKind.Power, "**", loc);
                if (Match('=')) return new(ZScriptTokenKind.MulAssign, "*=", loc);
                return new(ZScriptTokenKind.Star, "*", loc);
            case '/':
                if (Match('=')) return new(ZScriptTokenKind.DivAssign, "/=", loc);
                return new(ZScriptTokenKind.Slash, "/", loc);
            case '%':
                if (Match('=')) return new(ZScriptTokenKind.ModAssign, "%=", loc);
                return new(ZScriptTokenKind.Percent, "%", loc);
            case '&':
                if (Match('&')) return new(ZScriptTokenKind.AndAnd, "&&", loc);
                if (Match('=')) return new(ZScriptTokenKind.AndAssign, "&=", loc);
                return new(ZScriptTokenKind.Amp, "&", loc);
            case '|':
                if (Match('|')) return new(ZScriptTokenKind.OrOr, "||", loc);
                if (Match('=')) return new(ZScriptTokenKind.OrAssign, "|=", loc);
                return new(ZScriptTokenKind.Pipe, "|", loc);
            case '^':
                if (Match('=')) return new(ZScriptTokenKind.XorAssign, "^=", loc);
                return new(ZScriptTokenKind.Caret, "^", loc);
            case '!':
                if (Match('=')) return new(ZScriptTokenKind.NotEq, "!=", loc);
                return new(ZScriptTokenKind.Bang, "!", loc);
            case '=':
                if (Match('=')) return new(ZScriptTokenKind.EqEq, "==", loc);
                return new(ZScriptTokenKind.Assign, "=", loc);
            case '~':
                if (Peek() == '=' && Peek(1) == '=')
                {
                    Advance();
                    Advance();
                    return new(ZScriptTokenKind.ApproxEq, "~==", loc);
                }
                return new(ZScriptTokenKind.Tilde, "~", loc);
            case '<':
                if (Match('<'))
                    return Match('=') ? new(ZScriptTokenKind.LshAssign, "<<=", loc) : new(ZScriptTokenKind.Lsh, "<<", loc);
                if (Match('='))
                    return Match('>') ? new(ZScriptTokenKind.LtEqGt, "<=>", loc) : new(ZScriptTokenKind.LessEq, "<=", loc);
                if (Match('>'))
                    return Match('=') ? new(ZScriptTokenKind.LtGtEq, "<>=", loc) : new(ZScriptTokenKind.NotEq, "<>", loc);
                return new(ZScriptTokenKind.Less, "<", loc);
            case '>':
                if (Match('>'))
                {
                    if (Match('>'))
                        return Match('=') ? new(ZScriptTokenKind.UrshAssign, ">>>=", loc) : new(ZScriptTokenKind.Ursh, ">>>", loc);
                    if (Match('='))
                        return new(ZScriptTokenKind.RshAssign, ">>=", loc);
                    return new(ZScriptTokenKind.Rsh, ">>", loc);
                }
                if (Match('=')) return new(ZScriptTokenKind.GreaterEq, ">=", loc);
                return new(ZScriptTokenKind.Greater, ">", loc);
            default:
                m_diagnostics.Add(new(ZScriptDiagnosticSeverity.Error, $"Unexpected character '{c}'", loc));
                return new(ZScriptTokenKind.Invalid, c.ToString(), loc);
        }
    }

    private static bool IsDigit(char c) => c >= '0' && c <= '9';
    private static bool IsHexDigit(char c) => IsDigit(c) || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
    private static int HexValue(char c) => IsDigit(c) ? c - '0' : (c >= 'a' ? c - 'a' + 10 : c - 'A' + 10);
    private static bool IsIdentStart(char c) => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_' || c == '$';
    private static bool IsIdentPart(char c) => IsIdentStart(c) || IsDigit(c);
}
