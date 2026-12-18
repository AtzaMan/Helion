using System;
using System.Collections.Generic;
using Helion.ZScript.Compiler.Ast;

namespace Helion.ZScript.Compiler;

public sealed partial class ZScriptParser
{
    // =========================================================================
    // Statements
    // =========================================================================

    private ZScriptBlockStmt ParseBlockStatement()
    {
        var loc = Current.Location;
        Expect(ZScriptTokenKind.LBrace, "Expected '{'");
        var block = new ZScriptBlockStmt(loc);

        while (!IsAtEnd && !Check(ZScriptTokenKind.RBrace))
        {
            int before = m_pos;
            var stmt = ParseStatement();
            if (stmt != null)
                block.Statements.Add(stmt);
            else if (m_pos == before)
                Advance();
        }

        Expect(ZScriptTokenKind.RBrace, "Expected '}'");
        return block;
    }

    private ZScriptStmt? ParseStatement()
    {
        var loc = Current.Location;

        if (Match(ZScriptTokenKind.Semicolon))
            return new ZScriptEmptyStmt(loc);

        if (Check(ZScriptTokenKind.LBrace))
            return ParseBlockStatement();

        if (Check(ZScriptTokenKind.If))
            return ParseIfStatement();

        if (Check(ZScriptTokenKind.While) || Check(ZScriptTokenKind.Until))
            return ParseWhileStatement();

        if (Check(ZScriptTokenKind.Do))
            return ParseDoWhileStatement();

        if (Check(ZScriptTokenKind.For))
            return ParseForStatement();

        if (Check(ZScriptTokenKind.ForEach))
            return ParseForEachStatement();

        if (Check(ZScriptTokenKind.Switch))
            return ParseSwitchStatement();

        if (Check(ZScriptTokenKind.Return))
            return ParseReturnStatement();

        if (Match(ZScriptTokenKind.Break))
        {
            Expect(ZScriptTokenKind.Semicolon, "Expected ';' after break");
            return new ZScriptBreakStmt(loc);
        }

        if (Match(ZScriptTokenKind.Continue))
        {
            Expect(ZScriptTokenKind.Semicolon, "Expected ';' after continue");
            return new ZScriptContinueStmt(loc);
        }

        if (Check(ZScriptTokenKind.Const) || (Check(ZScriptTokenKind.Static) && Peek(1).Kind == ZScriptTokenKind.Const))
        {
            bool isStaticConst = Match(ZScriptTokenKind.Static);
            var c = ParseConstDeclaration();
            List<ZScriptExpr>? dims = c.IsArray ? [new IntLiteralExpr(loc, 0)] : null;
            return new ZScriptVarDeclStmt(loc, c.ExplicitType, false, [new ZScriptVarDeclItem(loc, c.Name, c.ValueExpr, dims)], isStaticConst: isStaticConst || c.IsArray);
        }

        if (IsLocalVarDeclarationAhead())
            return ParseLocalVarDeclaration(expectSemicolon: true);

        // Multi-assignment: [a, b] = Call();
        if (Check(ZScriptTokenKind.LBracket))
        {
            var multi = ParseMultiAssignmentExpression();
            Expect(ZScriptTokenKind.Semicolon, "Expected ';' after multi-assignment");
            return new ZScriptExprStmt(loc, multi);
        }

        var expr = ParseExpression();
        Expect(ZScriptTokenKind.Semicolon, "Expected ';' after expression statement");
        return new ZScriptExprStmt(loc, expr);
    }

    private bool IsLocalVarDeclarationAhead()
    {
        if (Check(ZScriptTokenKind.Let) || Check(ZScriptTokenKind.Var) || Check(ZScriptTokenKind.Auto))
            return true;

        // Primitive type followed by a variable name (NOT '(', '.', '=', binary operator, or keyword like 'is')
        if (IsPrimitiveTypeToken(Current.Kind))
            return IsLocalVarNameToken(Peek(1).Kind);

        // Array<T> x / Map<K,V> x / MapIterator<K,V> x / Class<T> x / class x / readonly<T> x
        if (Current.Kind is ZScriptTokenKind.Array or ZScriptTokenKind.Map or
            ZScriptTokenKind.MapIterator or ZScriptTokenKind.Class or ZScriptTokenKind.ReadOnly)
        {
            if (Peek(1).Kind == ZScriptTokenKind.Less)
            {
                int save = m_pos;
                try
                {
                    ParseTypeRef();
                    return IsLocalVarNameToken(Current.Kind);
                }
                finally
                {
                    m_pos = save;
                }
            }
            if (Current.Kind == ZScriptTokenKind.Class && IsLocalVarNameToken(Peek(1).Kind))
                return true;
        }

        // User type name followed by variable identifier (including contextual keywords like 'state', 'sound', 'color'):
        // Actor mo = ...; / Foo.Bar x; / State state = null;
        if (Check(ZScriptTokenKind.Identifier))
        {
            int save = m_pos;
            try
            {
                Advance();
                while (Match(ZScriptTokenKind.Dot))
                {
                    if (!IsIdentifierLike(Current.Kind)) return false;
                    Advance();
                }
                if (IsLocalVarNameToken(Current.Kind))
                    return true;
                return false;
            }
            finally
            {
                m_pos = save;
            }
        }

        return false;
    }

    private static bool IsLocalVarNameToken(ZScriptTokenKind kind)
    {
        if (kind == ZScriptTokenKind.Identifier)
            return true;
        if (kind < ZScriptTokenKind.Abstract)
            return false;
        return kind is not (
            ZScriptTokenKind.Is or ZScriptTokenKind.DotOp or ZScriptTokenKind.Cross or
            ZScriptTokenKind.True or ZScriptTokenKind.False or ZScriptTokenKind.Null or
            ZScriptTokenKind.Super or ZScriptTokenKind.Return or ZScriptTokenKind.Break or
            ZScriptTokenKind.Continue or ZScriptTokenKind.If or ZScriptTokenKind.Else or
            ZScriptTokenKind.While or ZScriptTokenKind.Until or ZScriptTokenKind.Do or
            ZScriptTokenKind.For or ZScriptTokenKind.ForEach or ZScriptTokenKind.Switch or
            ZScriptTokenKind.Case);
    }

    private ZScriptStmt ParseLocalVarDeclaration(bool expectSemicolon)
    {
        var loc = Current.Location;

        if (Match(ZScriptTokenKind.Let) || Match(ZScriptTokenKind.Var) || Match(ZScriptTokenKind.Auto))
        {
            // let [a, b] = Foo();
            if (Match(ZScriptTokenKind.LBracket))
            {
                var names = new List<string>();
                do
                {
                    names.Add(ExpectMemberName());
                } while (Match(ZScriptTokenKind.Comma));
                Expect(ZScriptTokenKind.RBracket, "Expected ']' in multi-variable declaration");
                Expect(ZScriptTokenKind.Assign, "Expected '=' after multi-variable declaration");
                var rhs = ParseExpression();
                if (expectSemicolon)
                    Expect(ZScriptTokenKind.Semicolon, "Expected ';' after variable declaration");
                return new ZScriptMultiVarDeclStmt(loc, names, rhs);
            }

            var items = ParseVarDeclItems();
            if (expectSemicolon)
                Expect(ZScriptTokenKind.Semicolon, "Expected ';' after variable declaration");
            return new ZScriptVarDeclStmt(loc, null, isLet: true, items);
        }

        var typeRef = ParseTypeRef();
        var vars = ParseVarDeclItems();
        if (expectSemicolon)
            Expect(ZScriptTokenKind.Semicolon, "Expected ';' after variable declaration");
        return new ZScriptVarDeclStmt(loc, typeRef, isLet: false, vars);
    }

    private List<ZScriptVarDeclItem> ParseVarDeclItems()
    {
        var items = new List<ZScriptVarDeclItem>();
        do
        {
            var itemLoc = Current.Location;
            string name = ExpectMemberName();
            var dims = new List<ZScriptExpr>();
            ParseOptionalArrayDimensions(dims);
            ZScriptExpr? init = null;
            if (Match(ZScriptTokenKind.Assign))
                init = ParseInitializerExpression();
            items.Add(new ZScriptVarDeclItem(itemLoc, name, init, dims));
        } while (Match(ZScriptTokenKind.Comma));
        return items;
    }

    private ZScriptExpr ParseInitializerExpression()
    {
        if (Check(ZScriptTokenKind.LBrace))
        {
            var loc = Current.Location;
            Advance();
            var elems = new List<ZScriptExpr>();
            if (!Check(ZScriptTokenKind.RBrace))
            {
                do
                {
                    if (Check(ZScriptTokenKind.RBrace)) break;
                    elems.Add(ParseInitializerExpression());
                } while (Match(ZScriptTokenKind.Comma));
            }
            Expect(ZScriptTokenKind.RBrace, "Expected '}' after array initializer");
            return new ArrayInitializerExpr(loc, elems);
        }
        return ParseExpression();
    }

    private ZScriptIfStmt ParseIfStatement()
    {
        var loc = Current.Location;
        Expect(ZScriptTokenKind.If, "Expected 'if'");
        Expect(ZScriptTokenKind.LParen, "Expected '(' after 'if'");
        var cond = ParseExpression();
        Expect(ZScriptTokenKind.RParen, "Expected ')' after if condition");
        var thenBranch = ParseStatement() ?? new ZScriptEmptyStmt(Current.Location);
        ZScriptStmt? elseBranch = null;
        if (Match(ZScriptTokenKind.Else))
            elseBranch = ParseStatement();
        return new ZScriptIfStmt(loc, cond, thenBranch, elseBranch);
    }

    private ZScriptWhileStmt ParseWhileStatement()
    {
        var loc = Current.Location;
        bool invert = Current.Kind == ZScriptTokenKind.Until;
        Advance();
        Expect(ZScriptTokenKind.LParen, "Expected '(' after while/until");
        var cond = ParseExpression();
        Expect(ZScriptTokenKind.RParen, "Expected ')' after while/until condition");
        var body = ParseStatement() ?? new ZScriptEmptyStmt(Current.Location);
        return new ZScriptWhileStmt(loc, cond, body, invert);
    }

    private ZScriptDoWhileStmt ParseDoWhileStatement()
    {
        var loc = Current.Location;
        Expect(ZScriptTokenKind.Do, "Expected 'do'");
        var body = ParseStatement() ?? new ZScriptEmptyStmt(Current.Location);
        bool invert = false;
        if (Match(ZScriptTokenKind.Until)) invert = true;
        else Expect(ZScriptTokenKind.While, "Expected 'while' or 'until' after do body");
        Expect(ZScriptTokenKind.LParen, "Expected '(' after while/until");
        var cond = ParseExpression();
        Expect(ZScriptTokenKind.RParen, "Expected ')' after do-while condition");
        Expect(ZScriptTokenKind.Semicolon, "Expected ';' after do-while");
        return new ZScriptDoWhileStmt(loc, body, cond, invert);
    }

    private ZScriptForStmt ParseForStatement()
    {
        var loc = Current.Location;
        Expect(ZScriptTokenKind.For, "Expected 'for'");
        Expect(ZScriptTokenKind.LParen, "Expected '(' after 'for'");

        ZScriptStmt? init = null;
        if (!Check(ZScriptTokenKind.Semicolon))
        {
            if (IsLocalVarDeclarationAhead())
                init = ParseLocalVarDeclaration(expectSemicolon: false);
            else
                init = new ZScriptExprStmt(Current.Location, ParseExpression());
        }
        Expect(ZScriptTokenKind.Semicolon, "Expected ';' after for initializer");

        ZScriptExpr? cond = null;
        if (!Check(ZScriptTokenKind.Semicolon))
            cond = ParseExpression();
        Expect(ZScriptTokenKind.Semicolon, "Expected ';' after for condition");

        var iters = new List<ZScriptExpr>();
        if (!Check(ZScriptTokenKind.RParen))
        {
            do
            {
                iters.Add(ParseExpression());
            } while (Match(ZScriptTokenKind.Comma));
        }
        Expect(ZScriptTokenKind.RParen, "Expected ')' after for clauses");

        var body = ParseStatement() ?? new ZScriptEmptyStmt(Current.Location);
        return new ZScriptForStmt(loc, init, cond, iters, body);
    }

    private ZScriptForEachStmt ParseForEachStatement()
    {
        var loc = Current.Location;
        Expect(ZScriptTokenKind.ForEach, "Expected 'foreach'");
        Expect(ZScriptTokenKind.LParen, "Expected '(' after 'foreach'");
        string first = ExpectMemberName();
        string? second = null;
        if (Match(ZScriptTokenKind.Comma))
            second = ExpectMemberName();
        Expect(ZScriptTokenKind.Colon, "Expected ':' in foreach");
        var collection = ParseExpression();
        Expect(ZScriptTokenKind.RParen, "Expected ')' after foreach header");
        var body = ParseStatement() ?? new ZScriptEmptyStmt(Current.Location);
        return second != null
            ? new ZScriptForEachStmt(loc, second, first, collection, body)
            : new ZScriptForEachStmt(loc, first, null, collection, body);
    }

    private ZScriptSwitchStmt ParseSwitchStatement()
    {
        var loc = Current.Location;
        Expect(ZScriptTokenKind.Switch, "Expected 'switch'");
        Expect(ZScriptTokenKind.LParen, "Expected '(' after 'switch'");
        var expr = ParseExpression();
        Expect(ZScriptTokenKind.RParen, "Expected ')' after switch expression");
        Expect(ZScriptTokenKind.LBrace, "Expected '{' for switch body");

        var cases = new List<ZScriptSwitchCase>();
        while (!IsAtEnd && !Check(ZScriptTokenKind.RBrace))
        {
            var caseLoc = Current.Location;
            var labels = new List<ZScriptExpr?>();
            while (Check(ZScriptTokenKind.Case) || Check(ZScriptTokenKind.Default))
            {
                if (Match(ZScriptTokenKind.Case))
                {
                    labels.Add(ParseExpression());
                    Expect(ZScriptTokenKind.Colon, "Expected ':' after case expression");
                }
                else if (Match(ZScriptTokenKind.Default))
                {
                    labels.Add(null);
                    Expect(ZScriptTokenKind.Colon, "Expected ':' after default");
                }
            }

            if (labels.Count == 0)
            {
                Error($"Expected 'case' or 'default' inside switch, got '{Current.Text}'", Current.Location);
                Advance();
                continue;
            }

            var stmts = new List<ZScriptStmt>();
            while (!IsAtEnd && !Check(ZScriptTokenKind.RBrace) && !Check(ZScriptTokenKind.Case) && !Check(ZScriptTokenKind.Default))
            {
                var stmt = ParseStatement();
                if (stmt != null)
                    stmts.Add(stmt);
            }
            cases.Add(new ZScriptSwitchCase(caseLoc, labels, stmts));
        }

        Expect(ZScriptTokenKind.RBrace, "Expected '}' to close switch");
        return new ZScriptSwitchStmt(loc, expr, cases);
    }

    private ZScriptReturnStmt ParseReturnStatement()
    {
        var loc = Current.Location;
        Expect(ZScriptTokenKind.Return, "Expected 'return'");
        var values = new List<ZScriptExpr>();
        if (!Check(ZScriptTokenKind.Semicolon))
        {
            do
            {
                values.Add(ParseExpression());
            } while (Match(ZScriptTokenKind.Comma));
        }
        Expect(ZScriptTokenKind.Semicolon, "Expected ';' after return");
        return new ZScriptReturnStmt(loc, values);
    }

    private MultiAssignExpr ParseMultiAssignmentExpression()
    {
        var loc = Current.Location;
        Expect(ZScriptTokenKind.LBracket, "Expected '['");
        var targets = new List<ZScriptExpr>();
        do
        {
            targets.Add(ParseExpression());
        } while (Match(ZScriptTokenKind.Comma));
        Expect(ZScriptTokenKind.RBracket, "Expected ']'");
        Expect(ZScriptTokenKind.Assign, "Expected '=' after multi-assignment targets");
        var value = ParseExpression();
        return new MultiAssignExpr(loc, targets, value);
    }

    // =========================================================================
    // Pratt Expression Parser (exact UZDoom zcc-parse.lemon precedence!)
    // =========================================================================
    // Precedence levels (low -> high):
    // 1:  = += -= *= /= %= <<= >>= >>>= &= |= ^=  (right)
    // 2:  ?:                                      (right)
    // 3:  ||                                      (left)
    // 4:  &&                                      (left)
    // 5:  == != ~==                               (left)
    // 6:  < > <= >= <>= <=> is                    (left)
    // 7:  ..                                      (left)
    // 8:  |                                       (left) -- Ruby precedence per zcc-parse.lemon!
    // 9:  ^                                       (left)
    // 10: &                                       (left)
    // 11: << >> >>>                               (left)
    // 12: + -                                     (left)
    // 13: * / % cross dot                         (left)
    // 14: **                                      (left)
    // 15: unary + - ! ~ ++ -- (cast)              (right)
    // 16: . :: () [] postfix ++ --                (left)

    public ZScriptExpr ParseExpression(int minPrecedence = 1)
    {
        var left = ParseUnaryExpression();

        while (!IsAtEnd)
        {
            // Ternary ?:
            if (Check(ZScriptTokenKind.Question))
            {
                const int prec = 2;
                if (prec < minPrecedence) break;
                var qLoc = Advance().Location;
                var thenExpr = ParseExpression(1);
                Expect(ZScriptTokenKind.Colon, "Expected ':' in ternary expression");
                var elseExpr = ParseExpression(prec); // right-associative
                left = new TernaryExpr(qLoc, left, thenExpr, elseExpr);
                continue;
            }

            // 'is' type test (supports `x is "Actor"`, `x is 'Actor'`, `x is Actor`, and dynamic `x is GetClass()`)
            if (Check(ZScriptTokenKind.Is))
            {
                const int prec = 6;
                if (prec < minPrecedence) break;
                var isLoc = Advance().Location;
                if (Check(ZScriptTokenKind.StringLiteral) || Check(ZScriptTokenKind.NameLiteral))
                {
                    left = new IsExpr(isLoc, left, new NamedTypeRef(Current.Location, Advance().Text));
                }
                else if (IsIdentifierLike(Current.Kind) &&
                         Peek(1).Kind is not (ZScriptTokenKind.LParen or ZScriptTokenKind.Dot or ZScriptTokenKind.LBracket or ZScriptTokenKind.DoubleColon))
                {
                    left = new IsExpr(isLoc, left, ParseTypeRef());
                }
                else
                {
                    left = new IsExpr(isLoc, left, ParseExpression(prec + 1));
                }
                continue;
            }

            if (!TryGetBinaryOp(Current.Kind, out var binOp, out int opPrec, out bool rightAssoc))
                break;

            if (opPrec < minPrecedence)
                break;

            var opLoc = Advance().Location;
            int nextMin = rightAssoc ? opPrec : opPrec + 1;
            var right = ParseExpression(nextMin);
            left = new BinaryExpr(opLoc, binOp, left, right);
        }

        return left;
    }

    private ZScriptExpr ParseUnaryExpression()
    {
        var loc = Current.Location;
        switch (Current.Kind)
        {
            case ZScriptTokenKind.Plus:
                Advance();
                return new UnaryExpr(loc, ZScriptUnaryOp.Plus, ParseUnaryExpression());
            case ZScriptTokenKind.Minus:
                Advance();
                return new UnaryExpr(loc, ZScriptUnaryOp.Negate, ParseUnaryExpression());
            case ZScriptTokenKind.Bang:
                Advance();
                return new UnaryExpr(loc, ZScriptUnaryOp.LogicalNot, ParseUnaryExpression());
            case ZScriptTokenKind.Tilde:
                Advance();
                return new UnaryExpr(loc, ZScriptUnaryOp.BitwiseNot, ParseUnaryExpression());
            case ZScriptTokenKind.PlusPlus:
                Advance();
                return new UnaryExpr(loc, ZScriptUnaryOp.PreIncrement, ParseUnaryExpression());
            case ZScriptTokenKind.MinusMinus:
                Advance();
                return new UnaryExpr(loc, ZScriptUnaryOp.PreDecrement, ParseUnaryExpression());
        }

        // C-style cast: (Type)expr — disambiguated carefully from (expr) and (x, y) vectors
        if (Check(ZScriptTokenKind.LParen) && TryParseCStyleCast(out var castExpr))
            return castExpr;

        var primary = ParsePrimaryExpression();
        return ParsePostfixExpression(primary);
    }

    private bool TryParseCStyleCast(out ZScriptExpr castExpr)
    {
        castExpr = null!;
        int save = m_pos;
        var loc = Current.Location;

        Advance(); // '('
        if (!IsTypeStart(Current.Kind))
        {
            m_pos = save;
            return false;
        }

        bool isExplicitPrimitiveOrGeneric =
            IsPrimitiveTypeToken(Current.Kind) ||
            Current.Kind is ZScriptTokenKind.Class or ZScriptTokenKind.ReadOnly or ZScriptTokenKind.Array or ZScriptTokenKind.Map;

        var typeRef = ParseTypeRef();
        if (!Match(ZScriptTokenKind.RParen))
        {
            m_pos = save;
            return false;
        }

        // Only treat (Ident)expr as a cast if followed by a clear operand token.
        // For (a) - b or (a) + b, if 'a' wasn't a primitive/generic, treat it as parenthesized expression!
        bool canBeCastTarget = Current.Kind is
            ZScriptTokenKind.Identifier or ZScriptTokenKind.IntLiteral or ZScriptTokenKind.UIntLiteral or
            ZScriptTokenKind.FloatLiteral or ZScriptTokenKind.StringLiteral or ZScriptTokenKind.NameLiteral or
            ZScriptTokenKind.True or ZScriptTokenKind.False or ZScriptTokenKind.Null or
            ZScriptTokenKind.Super or ZScriptTokenKind.Default or ZScriptTokenKind.LParen or
            ZScriptTokenKind.Bang or ZScriptTokenKind.Tilde ||
            IsLocalVarNameToken(Current.Kind) ||
            (IsPrimitiveTypeToken(Current.Kind) && Peek(1).Kind == ZScriptTokenKind.LParen);

        if (!canBeCastTarget && isExplicitPrimitiveOrGeneric)
            canBeCastTarget = Current.Kind is ZScriptTokenKind.Plus or ZScriptTokenKind.Minus or ZScriptTokenKind.PlusPlus or ZScriptTokenKind.MinusMinus;

        if (!canBeCastTarget)
        {
            m_pos = save;
            return false;
        }

        var operand = ParseUnaryExpression();
        castExpr = new CastExpr(loc, typeRef, operand);
        return true;
    }

    private ZScriptExpr ParsePrimaryExpression()
    {
        var tok = Current;
        switch (tok.Kind)
        {
            case ZScriptTokenKind.IntLiteral:
                Advance();
                return new IntLiteralExpr(tok.Location, tok.IntValue, isUnsigned: false);
            case ZScriptTokenKind.UIntLiteral:
                Advance();
                return new IntLiteralExpr(tok.Location, tok.IntValue, isUnsigned: true);
            case ZScriptTokenKind.FloatLiteral:
                Advance();
                return new FloatLiteralExpr(tok.Location, tok.FloatValue);
            case ZScriptTokenKind.StringLiteral:
            {
                Advance();
                string value = tok.Text;
                // Adjacent string literals concatenate in ZScript
                while (Check(ZScriptTokenKind.StringLiteral))
                    value += Advance().Text;
                return new StringLiteralExpr(tok.Location, value);
            }
            case ZScriptTokenKind.NameLiteral:
                Advance();
                return new NameLiteralExpr(tok.Location, tok.Text);
            case ZScriptTokenKind.True:
                Advance();
                return new BoolLiteralExpr(tok.Location, true);
            case ZScriptTokenKind.False:
                Advance();
                return new BoolLiteralExpr(tok.Location, false);
            case ZScriptTokenKind.Null:
                Advance();
                return new NullLiteralExpr(tok.Location);
            case ZScriptTokenKind.Super:
                Advance();
                return new SuperExpr(tok.Location);
            case ZScriptTokenKind.Default:
                Advance();
                return new DefaultExpr(tok.Location);
            case ZScriptTokenKind.LParen:
                return ParseParenOrVectorLiteral();
            case ZScriptTokenKind.Class when Peek(1).Kind == ZScriptTokenKind.Less:
            {
                // Class<Actor>(expr) cast expression
                var typeRef = ParseTypeRef();
                if (Match(ZScriptTokenKind.LParen))
                {
                    var arg = ParseExpression();
                    Expect(ZScriptTokenKind.RParen, "Expected ')' after Class<T> cast");
                    return new CastExpr(tok.Location, typeRef, arg);
                }
                return new IdentifierExpr(tok.Location, "class");
            }
            case ZScriptTokenKind.SizeOf:
            case ZScriptTokenKind.AlignOf:
            {
                Advance();
                Expect(ZScriptTokenKind.LParen, $"Expected '(' after {tok.Text}");
                var arg = ParseExpression();
                Expect(ZScriptTokenKind.RParen, $"Expected ')' after {tok.Text}");
                return new CallExpr(tok.Location, new IdentifierExpr(tok.Location, tok.Text), [new CallArgument(arg.Location, null, arg)]);
            }
            default:
                if (IsPrimitiveTypeToken(tok.Kind) && Peek(1).Kind == ZScriptTokenKind.LParen)
                {
                    // Function-style primitive cast: int(x), double(x), string(x), name(x), color(r,g,b)
                    var typeRef = ParseTypeRef();
                    Expect(ZScriptTokenKind.LParen, "Expected '('");
                    var args = ParseCallArguments();
                    Expect(ZScriptTokenKind.RParen, "Expected ')'");
                    if (args.Count == 1 && args[0].Name == null)
                        return new CastExpr(tok.Location, typeRef, args[0].Value);
                    return new CallExpr(tok.Location, new IdentifierExpr(tok.Location, tok.Text), args);
                }

                if (IsIdentifierLike(tok.Kind))
                {
                    Advance();
                    return new IdentifierExpr(tok.Location, tok.Text);
                }

                Error($"Unexpected token '{tok.Text}' in expression", tok.Location);
                Advance();
                return new NullLiteralExpr(tok.Location);
        }
    }

    private ZScriptExpr ParseParenOrVectorLiteral()
    {
        var loc = Current.Location;
        Expect(ZScriptTokenKind.LParen, "Expected '('");
        var first = ParseExpression();

        if (Match(ZScriptTokenKind.Comma))
        {
            var components = new List<ZScriptExpr> { first };
            do
            {
                components.Add(ParseExpression());
            } while (Match(ZScriptTokenKind.Comma));
            Expect(ZScriptTokenKind.RParen, "Expected ')' after vector literal");
            return new VectorLiteralExpr(loc, components);
        }

        Expect(ZScriptTokenKind.RParen, "Expected ')' after expression");
        return first;
    }

    private ZScriptExpr ParsePostfixExpression(ZScriptExpr expr)
    {
        while (!IsAtEnd)
        {
            var loc = Current.Location;
            if (Match(ZScriptTokenKind.Dot))
            {
                string member = ExpectMemberName();
                expr = new MemberAccessExpr(loc, expr, member);
            }
            else if (Match(ZScriptTokenKind.DoubleColon))
            {
                string member = ExpectMemberName();
                expr = new ScopeAccessExpr(loc, expr, member);
            }
            else if (Match(ZScriptTokenKind.LParen))
            {
                var args = ParseCallArguments();
                Expect(ZScriptTokenKind.RParen, "Expected ')' after arguments");
                expr = new CallExpr(loc, expr, args);
            }
            else if (Match(ZScriptTokenKind.LBracket))
            {
                var index = ParseExpression();
                Expect(ZScriptTokenKind.RBracket, "Expected ']' after index");
                expr = new IndexExpr(loc, expr, index);
            }
            else if (Match(ZScriptTokenKind.PlusPlus))
            {
                expr = new UnaryExpr(loc, ZScriptUnaryOp.PostIncrement, expr);
            }
            else if (Match(ZScriptTokenKind.MinusMinus))
            {
                expr = new UnaryExpr(loc, ZScriptUnaryOp.PostDecrement, expr);
            }
            else
            {
                break;
            }
        }
        return expr;
    }

    private List<CallArgument> ParseCallArguments()
    {
        var args = new List<CallArgument>();
        if (Check(ZScriptTokenKind.RParen))
            return args;

        do
        {
            var argLoc = Current.Location;
            string? argName = null;
            if (IsIdentifierLike(Current.Kind) && Peek(1).Kind == ZScriptTokenKind.Colon)
            {
                argName = Advance().Text;
                Advance(); // ':'
            }
            var val = ParseExpression();
            args.Add(new CallArgument(argLoc, argName, val));
        } while (Match(ZScriptTokenKind.Comma));

        return args;
    }

    private static bool TryGetBinaryOp(ZScriptTokenKind kind, out ZScriptBinaryOp op, out int precedence, out bool rightAssoc)
    {
        rightAssoc = false;
        switch (kind)
        {
            // Assignment (1, right)
            case ZScriptTokenKind.Assign: op = ZScriptBinaryOp.Assign; precedence = 1; rightAssoc = true; return true;
            case ZScriptTokenKind.AddAssign: op = ZScriptBinaryOp.AddAssign; precedence = 1; rightAssoc = true; return true;
            case ZScriptTokenKind.SubAssign: op = ZScriptBinaryOp.SubAssign; precedence = 1; rightAssoc = true; return true;
            case ZScriptTokenKind.MulAssign: op = ZScriptBinaryOp.MulAssign; precedence = 1; rightAssoc = true; return true;
            case ZScriptTokenKind.DivAssign: op = ZScriptBinaryOp.DivAssign; precedence = 1; rightAssoc = true; return true;
            case ZScriptTokenKind.ModAssign: op = ZScriptBinaryOp.ModAssign; precedence = 1; rightAssoc = true; return true;
            case ZScriptTokenKind.LshAssign: op = ZScriptBinaryOp.LshAssign; precedence = 1; rightAssoc = true; return true;
            case ZScriptTokenKind.RshAssign: op = ZScriptBinaryOp.RshAssign; precedence = 1; rightAssoc = true; return true;
            case ZScriptTokenKind.UrshAssign: op = ZScriptBinaryOp.UrshAssign; precedence = 1; rightAssoc = true; return true;
            case ZScriptTokenKind.AndAssign: op = ZScriptBinaryOp.AndAssign; precedence = 1; rightAssoc = true; return true;
            case ZScriptTokenKind.OrAssign: op = ZScriptBinaryOp.OrAssign; precedence = 1; rightAssoc = true; return true;
            case ZScriptTokenKind.XorAssign: op = ZScriptBinaryOp.XorAssign; precedence = 1; rightAssoc = true; return true;

            // Logical (3, 4)
            case ZScriptTokenKind.OrOr: op = ZScriptBinaryOp.LogicalOr; precedence = 3; return true;
            case ZScriptTokenKind.AndAnd: op = ZScriptBinaryOp.LogicalAnd; precedence = 4; return true;

            // Equality (5)
            case ZScriptTokenKind.EqEq: op = ZScriptBinaryOp.Equal; precedence = 5; return true;
            case ZScriptTokenKind.NotEq: op = ZScriptBinaryOp.NotEqual; precedence = 5; return true;
            case ZScriptTokenKind.ApproxEq: op = ZScriptBinaryOp.ApproxEqual; precedence = 5; return true;

            // Relational (6)
            case ZScriptTokenKind.Less: op = ZScriptBinaryOp.Less; precedence = 6; return true;
            case ZScriptTokenKind.Greater: op = ZScriptBinaryOp.Greater; precedence = 6; return true;
            case ZScriptTokenKind.LessEq: op = ZScriptBinaryOp.LessEq; precedence = 6; return true;
            case ZScriptTokenKind.GreaterEq: op = ZScriptBinaryOp.GreaterEq; precedence = 6; return true;
            case ZScriptTokenKind.LtGtEq: op = ZScriptBinaryOp.LtGtEq; precedence = 6; return true;
            case ZScriptTokenKind.LtEqGt: op = ZScriptBinaryOp.LtEqGt; precedence = 6; return true;

            // Concatenation (7)
            case ZScriptTokenKind.DotDot: op = ZScriptBinaryOp.Concat; precedence = 7; return true;

            // Bitwise (8, 9, 10 — higher than comparisons per UZDoom zcc-parse.lemon!)
            case ZScriptTokenKind.Pipe: op = ZScriptBinaryOp.BitOr; precedence = 8; return true;
            case ZScriptTokenKind.Caret: op = ZScriptBinaryOp.BitXor; precedence = 9; return true;
            case ZScriptTokenKind.Amp: op = ZScriptBinaryOp.BitAnd; precedence = 10; return true;

            // Shifts (11)
            case ZScriptTokenKind.Lsh: op = ZScriptBinaryOp.ShiftLeft; precedence = 11; return true;
            case ZScriptTokenKind.Rsh: op = ZScriptBinaryOp.ShiftRight; precedence = 11; return true;
            case ZScriptTokenKind.Ursh: op = ZScriptBinaryOp.UnsignedShiftRight; precedence = 11; return true;

            // Additive (12)
            case ZScriptTokenKind.Plus: op = ZScriptBinaryOp.Add; precedence = 12; return true;
            case ZScriptTokenKind.Minus: op = ZScriptBinaryOp.Sub; precedence = 12; return true;

            // Multiplicative + vector cross/dot (13)
            case ZScriptTokenKind.Star: op = ZScriptBinaryOp.Mul; precedence = 13; return true;
            case ZScriptTokenKind.Slash: op = ZScriptBinaryOp.Div; precedence = 13; return true;
            case ZScriptTokenKind.Percent: op = ZScriptBinaryOp.Mod; precedence = 13; return true;
            case ZScriptTokenKind.Cross: op = ZScriptBinaryOp.Cross; precedence = 13; return true;
            case ZScriptTokenKind.DotOp: op = ZScriptBinaryOp.Dot; precedence = 13; return true;

            // Exponentiation (14)
            case ZScriptTokenKind.Power: op = ZScriptBinaryOp.Pow; precedence = 14; return true;

            default:
                op = default;
                precedence = 0;
                return false;
        }
    }
}
