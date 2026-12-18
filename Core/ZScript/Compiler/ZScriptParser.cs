using System;
using System.Collections.Generic;
using System.Text;
using Helion.ZScript.Compiler.Ast;

namespace Helion.ZScript.Compiler;

/// <summary>
/// Recursive-descent + Pratt parser for UZDoom ZScript (versions 2.4 - 5.0.0).
/// </summary>
public sealed partial class ZScriptParser
{
    private readonly Func<string, string?>? m_includeResolver;
    private readonly string m_fileName;
    private readonly List<ZScriptDiagnostic> m_diagnostics;
    private readonly HashSet<string> m_includedFiles;
    private List<ZScriptToken> m_tokens;
    private int m_pos;
    private ZScriptVersion m_currentVersion;

    public IReadOnlyList<ZScriptDiagnostic> Diagnostics => m_diagnostics;
    public bool HasErrors => m_diagnostics.Exists(d => d.Severity == ZScriptDiagnosticSeverity.Error);

    public ZScriptParser(
        string source,
        string fileName = "zscript.zs",
        Func<string, string?>? includeResolver = null,
        List<ZScriptDiagnostic>? diagnostics = null,
        HashSet<string>? includedFiles = null,
        ZScriptVersion? inheritedVersion = null)
    {
        m_includeResolver = includeResolver;
        m_fileName = (fileName ?? "zscript.zs").Replace('\\', '/');
        m_diagnostics = diagnostics ?? [];
        m_includedFiles = includedFiles ?? new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        m_currentVersion = inheritedVersion ?? ZScriptVersion.Zero;

        var lexer = new ZScriptLexer(source, fileName, m_diagnostics);
        m_tokens = lexer.Tokenize();
        m_pos = 0;
    }

    public ZScriptCompilationUnit ParseCompilationUnit()
    {
        var startLoc = Current.Location;
        var unit = new ZScriptCompilationUnit(startLoc, m_currentVersion);

        // Optional leading version directive: version "4.14" (optional semicolon)
        if (Check(ZScriptTokenKind.Version))
        {
            Advance();
            var verTok = Expect(ZScriptTokenKind.StringLiteral, "Expected version string after 'version'");
            if (ZScriptVersion.TryParse(verTok.Text, out var parsedVer))
            {
                m_currentVersion = parsedVer;
                unit.Version = parsedVer;
            }
            else
            {
                Error($"Invalid ZScript version '{verTok.Text}'", verTok.Location);
            }
            Match(ZScriptTokenKind.Semicolon);
        }

        while (!IsAtEnd)
        {
            if (Match(ZScriptTokenKind.Semicolon))
                continue;

            if (Check(ZScriptTokenKind.HashInclude))
            {
                ParseInclude(unit);
                continue;
            }

            if (Check(ZScriptTokenKind.Version))
            {
                Advance();
                var verTok = Expect(ZScriptTokenKind.StringLiteral, "Expected version string");
                if (ZScriptVersion.TryParse(verTok.Text, out var parsedVer))
                {
                    m_currentVersion = parsedVer;
                    unit.Version = parsedVer;
                }
                Match(ZScriptTokenKind.Semicolon);
                continue;
            }

            int before = m_pos;
            var decl = ParseTopLevelDeclaration();
            if (decl != null)
                unit.Declarations.Add(decl);
            else if (m_pos == before)
                Advance(); // Guarantee forward progress on syntax errors
        }

        return unit;
    }

    private void ParseInclude(ZScriptCompilationUnit unit)
    {
        var incTok = Advance(); // #include
        var pathTok = Expect(ZScriptTokenKind.StringLiteral, "Expected file path string after #include");
        string includePath = pathTok.Text;
        Match(ZScriptTokenKind.Semicolon);

        if (m_includeResolver == null)
            return;

        string normalized = includePath.Replace('\\', '/');
        string resolvedPath = ResolveIncludePath(m_fileName, normalized);

        string? includedSource = null;
        bool isExplicitRelative = normalized.StartsWith("./", StringComparison.Ordinal) ||
                                  normalized.StartsWith("../", StringComparison.Ordinal);

        if (isExplicitRelative)
        {
            if (!m_includedFiles.Add(resolvedPath))
                return;
            includedSource = m_includeResolver(resolvedPath);
        }
        else
        {
            string rootPath = normalized.TrimStart('/');
            if (m_includedFiles.Contains(rootPath))
                return;
            includedSource = m_includeResolver(rootPath);
            if (includedSource != null)
            {
                resolvedPath = rootPath;
                m_includedFiles.Add(resolvedPath);
            }
            else if (!resolvedPath.Equals(rootPath, StringComparison.OrdinalIgnoreCase))
            {
                if (!m_includedFiles.Add(resolvedPath))
                    return;
                includedSource = m_includeResolver(resolvedPath);
            }
            else
            {
                m_includedFiles.Add(rootPath);
            }
        }

        if (includedSource == null)
        {
            Error($"Could not locate ZScript include '{includePath}'", incTok.Location);
            return;
        }

        var subParser = new ZScriptParser(
            includedSource,
            resolvedPath,
            m_includeResolver,
            m_diagnostics,
            m_includedFiles,
            m_currentVersion);

        var subUnit = subParser.ParseCompilationUnit();
        unit.Declarations.AddRange(subUnit.Declarations);
    }

    private static string ResolveIncludePath(string currentFile, string includePath)
    {
        string combined;
        int lastSlash = currentFile.LastIndexOf('/');
        if (lastSlash >= 0)
            combined = currentFile[..(lastSlash + 1)] + includePath;
        else
            combined = includePath;

        var segments = combined.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var stack = new List<string>(segments.Length);
        for (int i = 0; i < segments.Length; i++)
        {
            string seg = segments[i];
            if (seg == ".")
                continue;
            if (seg == "..")
            {
                if (stack.Count > 0)
                    stack.RemoveAt(stack.Count - 1);
                continue;
            }
            stack.Add(seg);
        }

        return string.Join('/', stack);
    }

    private ZScriptDecl? ParseTopLevelDeclaration()
    {
        var loc = Current.Location;

        if (Check(ZScriptTokenKind.Extend))
        {
            Advance();
            if (Check(ZScriptTokenKind.Class))
                return ParseClassDeclaration(isExtend: true, isMixin: false, loc);
            if (Check(ZScriptTokenKind.Struct))
                return ParseStructDeclaration(isExtend: true, loc);

            Error($"Expected 'class' or 'struct' after 'extend', got '{Current.Text}'", Current.Location);
            SynchronizeTopLevel();
            return null;
        }

        if (Check(ZScriptTokenKind.Mixin))
        {
            Advance();
            Expect(ZScriptTokenKind.Class, "Expected 'class' after 'mixin'");
            return ParseClassDeclaration(isExtend: false, isMixin: true, loc);
        }

        if (Check(ZScriptTokenKind.Class))
            return ParseClassDeclaration(isExtend: false, isMixin: false, loc);

        if (Check(ZScriptTokenKind.Struct))
            return ParseStructDeclaration(isExtend: false, loc);

        if (Check(ZScriptTokenKind.Enum))
            return ParseEnumDeclaration();

        if (Check(ZScriptTokenKind.Const))
            return ParseConstDeclaration();

        Error($"Unexpected top-level token '{Current.Text}'", Current.Location);
        SynchronizeTopLevel();
        return null;
    }

    private ZScriptDecl ParseClassDeclaration(bool isExtend, bool isMixin, ZScriptSourceLocation loc)
    {
        if (Check(ZScriptTokenKind.Class))
            Advance();

        string name = ExpectIdentifierName("Expected class name");

        if (isMixin)
        {
            var mixinDecl = new ZScriptMixinDecl(loc, name);
            Expect(ZScriptTokenKind.LBrace, "Expected '{' to start mixin class body");
            ParseMemberList(mixinDecl.Members);
            Expect(ZScriptTokenKind.RBrace, "Expected '}' to close mixin class body");
            Match(ZScriptTokenKind.Semicolon);
            return mixinDecl;
        }

        var classDecl = new ZScriptClassDecl(loc, name)
        {
            FileVersion = m_currentVersion,
            Modifiers = isExtend ? ZScriptModifiers.Extension : ZScriptModifiers.None
        };

        if (!isExtend && Match(ZScriptTokenKind.Colon))
            classDecl.ParentName = ParseDottedName();

        if (!isExtend)
            ParseClassFlags(classDecl);

        Expect(ZScriptTokenKind.LBrace, $"Expected '{{' to start class '{name}' body");
        ParseMemberList(classDecl.Members);
        Expect(ZScriptTokenKind.RBrace, $"Expected '}}' to close class '{name}' body");
        Match(ZScriptTokenKind.Semicolon);

        return classDecl;
    }

    private void ParseClassFlags(ZScriptClassDecl decl)
    {
        while (!IsAtEnd && !Check(ZScriptTokenKind.LBrace))
        {
            switch (Current.Kind)
            {
                case ZScriptTokenKind.Abstract:
                    decl.Modifiers |= ZScriptModifiers.Abstract;
                    Advance();
                    break;
                case ZScriptTokenKind.Final:
                    decl.Modifiers |= ZScriptModifiers.Final;
                    Advance();
                    break;
                case ZScriptTokenKind.Native:
                    decl.Modifiers |= ZScriptModifiers.Native;
                    Advance();
                    break;
                case ZScriptTokenKind.Ui:
                    decl.Modifiers |= ZScriptModifiers.Ui;
                    Advance();
                    break;
                case ZScriptTokenKind.Play:
                    decl.Modifiers |= ZScriptModifiers.Play;
                    Advance();
                    break;
                case ZScriptTokenKind.ClearScope:
                    decl.Modifiers |= ZScriptModifiers.ClearScope;
                    Advance();
                    break;
                case ZScriptTokenKind.Replaces:
                    Advance();
                    decl.ReplacesName = ParseDottedName();
                    break;
                case ZScriptTokenKind.Version:
                    Advance();
                    Expect(ZScriptTokenKind.LParen, "Expected '(' after version");
                    var verTok = Expect(ZScriptTokenKind.StringLiteral, "Expected version string");
                    if (ZScriptVersion.TryParse(verTok.Text, out var v))
                        decl.RequiredVersion = v;
                    Expect(ZScriptTokenKind.RParen, "Expected ')' after version string");
                    break;
                case ZScriptTokenKind.Sealed:
                    decl.Modifiers |= ZScriptModifiers.Sealed;
                    Advance();
                    Expect(ZScriptTokenKind.LParen, "Expected '(' after sealed");
                    while (!IsAtEnd && !Check(ZScriptTokenKind.RParen))
                    {
                        decl.SealedAllowed.Add(ExpectIdentifierName("Expected sealed class name"));
                        if (!Match(ZScriptTokenKind.Comma))
                            break;
                    }
                    Expect(ZScriptTokenKind.RParen, "Expected ')' after sealed list");
                    break;
                case ZScriptTokenKind.Deprecated:
                    decl.Modifiers |= ZScriptModifiers.Deprecated;
                    Advance();
                    SkipDeprecatedArgs();
                    break;
                default:
                    return;
            }
        }
    }

    private ZScriptStructDecl ParseStructDeclaration(bool isExtend, ZScriptSourceLocation loc)
    {
        Expect(ZScriptTokenKind.Struct, "Expected 'struct'");
        string name = ExpectIdentifierName("Expected struct name");
        var decl = new ZScriptStructDecl(loc, name)
        {
            Modifiers = isExtend ? ZScriptModifiers.Extension : ZScriptModifiers.None
        };

        if (!isExtend && Match(ZScriptTokenKind.Colon))
            decl.ParentName = ParseDottedName();

        while (!IsAtEnd && !Check(ZScriptTokenKind.LBrace))
        {
            if (Match(ZScriptTokenKind.Native)) decl.Modifiers |= ZScriptModifiers.Native;
            else if (Match(ZScriptTokenKind.Ui)) decl.Modifiers |= ZScriptModifiers.Ui;
            else if (Match(ZScriptTokenKind.Play)) decl.Modifiers |= ZScriptModifiers.Play;
            else if (Match(ZScriptTokenKind.ClearScope)) decl.Modifiers |= ZScriptModifiers.ClearScope;
            else if (Match(ZScriptTokenKind.Deprecated))
            {
                decl.Modifiers |= ZScriptModifiers.Deprecated;
                SkipDeprecatedArgs();
            }
            else if (Match(ZScriptTokenKind.Version))
            {
                Expect(ZScriptTokenKind.LParen, "Expected '('");
                Expect(ZScriptTokenKind.StringLiteral, "Expected version string");
                Expect(ZScriptTokenKind.RParen, "Expected ')'");
            }
            else break;
        }

        Expect(ZScriptTokenKind.LBrace, $"Expected '{{' to start struct '{name}' body");
        ParseMemberList(decl.Members);
        Expect(ZScriptTokenKind.RBrace, $"Expected '}}' to close struct '{name}' body");
        Match(ZScriptTokenKind.Semicolon);
        return decl;
    }

    private void ParseMemberList(List<ZScriptDecl> members)
    {
        while (!IsAtEnd && !Check(ZScriptTokenKind.RBrace))
        {
            if (Match(ZScriptTokenKind.Semicolon))
                continue;

            int before = m_pos;
            ParseClassOrStructMember(members);
            if (m_pos == before)
                Advance();
        }
    }

    private void ParseClassOrStructMember(List<ZScriptDecl> members)
    {
        var loc = Current.Location;

        if (Check(ZScriptTokenKind.Default))
        {
            members.Add(ParseDefaultBlock());
            return;
        }

        if (Check(ZScriptTokenKind.States))
        {
            members.Add(ParseStatesBlock());
            return;
        }

        if (Check(ZScriptTokenKind.Mixin))
        {
            Advance();
            string mixinName = ExpectIdentifierName("Expected mixin name");
            Expect(ZScriptTokenKind.Semicolon, "Expected ';' after mixin inclusion");
            members.Add(new ZScriptMixinIncludeDecl(loc, mixinName));
            return;
        }

        if (Check(ZScriptTokenKind.Enum))
        {
            members.Add(ParseEnumDeclaration());
            return;
        }

        if (Check(ZScriptTokenKind.Const))
        {
            members.Add(ParseConstDeclaration());
            return;
        }

        if (Check(ZScriptTokenKind.Struct))
        {
            members.Add(ParseStructDeclaration(isExtend: false, loc));
            return;
        }

        if (Check(ZScriptTokenKind.Property))
        {
            members.Add(ParsePropertyDeclaration());
            return;
        }

        if (Check(ZScriptTokenKind.FlagDef))
        {
            members.Add(ParseFlagDefDeclaration());
            return;
        }

        // Static const inside class/struct
        if (Check(ZScriptTokenKind.Static) && Peek(1).Kind == ZScriptTokenKind.Const)
        {
            Advance(); // static
            members.Add(ParseConstDeclaration());
            return;
        }

        // Modifiers + field(s) or method
        List<string> actionUsages = [];
        var modifiers = ParseMemberModifiers(actionUsages);

        if (Check(ZScriptTokenKind.Enum))
        {
            members.Add(ParseEnumDeclaration());
            return;
        }
        if (Check(ZScriptTokenKind.Const))
        {
            members.Add(ParseConstDeclaration());
            return;
        }
        if (Check(ZScriptTokenKind.Struct))
        {
            members.Add(ParseStructDeclaration(isExtend: false, loc));
            return;
        }

        // Parse type list (supports multi-return methods: int, bool Foo(...))
        var types = new List<ZScriptTypeRef> { ParseTypeRef() };
        while (Check(ZScriptTokenKind.Comma) && IsMultiReturnContinuation())
        {
            Advance(); // ','
            types.Add(ParseTypeRef());
        }

        string memberName = ExpectMemberName();

        // Method declaration
        if (Check(ZScriptTokenKind.LParen))
        {
            var method = ParseMethodRest(loc, memberName, types, modifiers, actionUsages);
            members.Add(method);
            return;
        }

        // Field declaration(s): Type a[4], b, c;
        if (types.Count > 1)
            Error("Multiple types are only valid for method return types", loc);

        var fieldType = types[0];
        var firstField = new ZScriptFieldDecl(loc, fieldType, memberName, modifiers);
        ParseOptionalArrayDimensions(firstField.ArrayDimensions);
        if (Match(ZScriptTokenKind.Assign))
            firstField.Initializer = ParseExpression();
        members.Add(firstField);

        while (Match(ZScriptTokenKind.Comma))
        {
            var nextLoc = Current.Location;
            string nextName = ExpectMemberName();
            var nextField = new ZScriptFieldDecl(nextLoc, fieldType, nextName, modifiers);
            ParseOptionalArrayDimensions(nextField.ArrayDimensions);
            if (Match(ZScriptTokenKind.Assign))
                nextField.Initializer = ParseExpression();
            members.Add(nextField);
        }

        Expect(ZScriptTokenKind.Semicolon, "Expected ';' after field declaration");
    }

    private bool IsMultiReturnContinuation()
    {
        // Save/scan ahead past ", TypeRef (, TypeRef)* MemberName (" to distinguish
        // "int, bool Foo(" from "int a, b;"
        int save = m_pos;
        try
        {
            while (Match(ZScriptTokenKind.Comma))
            {
                // Skip optional readonly
                Match(ZScriptTokenKind.ReadOnly);
                if (!IsTypeStart(Current.Kind))
                    return false;
                Advance();
                // Skip dotted or generic args
                while (Match(ZScriptTokenKind.Dot))
                {
                    if (!IsIdentifierLike(Current.Kind)) return false;
                    Advance();
                }
                if (Check(ZScriptTokenKind.Less))
                {
                    int depth = 0;
                    do
                    {
                        if (Check(ZScriptTokenKind.Less)) depth++;
                        else if (Check(ZScriptTokenKind.Greater)) depth--;
                        else if (Check(ZScriptTokenKind.Rsh)) depth -= 2;
                        else if (IsAtEnd || Check(ZScriptTokenKind.Semicolon)) return false;
                        Advance();
                    } while (depth > 0);
                }
            }
            if (!IsIdentifierLike(Current.Kind))
                return false;
            Advance();
            return Check(ZScriptTokenKind.LParen);
        }
        finally
        {
            m_pos = save;
        }
    }

    private ZScriptMethodDecl ParseMethodRest(
        ZScriptSourceLocation loc,
        string name,
        List<ZScriptTypeRef> returnTypes,
        ZScriptModifiers modifiers,
        List<string> actionUsages)
    {
        var method = new ZScriptMethodDecl(loc, name, returnTypes, modifiers)
        {
            FileVersion = m_currentVersion
        };
        method.ActionUsages.AddRange(actionUsages);

        Expect(ZScriptTokenKind.LParen, "Expected '(' for method parameters");
        if (!Check(ZScriptTokenKind.RParen))
        {
            do
            {
                if (Check(ZScriptTokenKind.RParen))
                    break;

                if (Match(ZScriptTokenKind.Ellipsis))
                {
                    method.Modifiers |= ZScriptModifiers.VarArg;
                    break;
                }

                var pLoc = Current.Location;
                var pMods = ZScriptModifiers.None;
                while (true)
                {
                    if (Match(ZScriptTokenKind.Out)) pMods |= ZScriptModifiers.Out;
                    else if (Match(ZScriptTokenKind.In)) pMods |= ZScriptModifiers.In;
                    else if (Check(ZScriptTokenKind.ReadOnly) && Peek(1).Kind != ZScriptTokenKind.Less)
                    {
                        Advance();
                        pMods |= ZScriptModifiers.ReadOnly;
                    }
                    else break;
                }

                var pType = ParseTypeRef();
                string pName = string.Empty;
                if (!Check(ZScriptTokenKind.Comma) && !Check(ZScriptTokenKind.RParen) && !Check(ZScriptTokenKind.Assign))
                    pName = ExpectMemberName();

                // C/ZScript `(void)` empty parameter list: `override void Tick(void)`
                if (method.Parameters.Count == 0 &&
                    string.IsNullOrEmpty(pName) &&
                    pType is NamedTypeRef voidNamed &&
                    voidNamed.Name.Equals("void", StringComparison.OrdinalIgnoreCase) &&
                    Check(ZScriptTokenKind.RParen))
                {
                    break;
                }

                ZScriptExpr? defaultVal = null;
                if (Match(ZScriptTokenKind.Assign))
                    defaultVal = ParseExpression();

                method.Parameters.Add(new ZScriptParamDecl(pLoc, pType, pName, pMods, defaultVal));
            } while (Match(ZScriptTokenKind.Comma));
        }
        Expect(ZScriptTokenKind.RParen, "Expected ')' after method parameters");

        // Trailing qualifiers like 'const'
        while (Check(ZScriptTokenKind.Const) || Check(ZScriptTokenKind.Deprecated))
        {
            if (Match(ZScriptTokenKind.Const))
                method.Modifiers |= ZScriptModifiers.ReadOnly;
            else if (Match(ZScriptTokenKind.Deprecated))
            {
                method.Modifiers |= ZScriptModifiers.Deprecated;
                SkipDeprecatedArgs();
            }
        }

        if (Match(ZScriptTokenKind.Semicolon))
            return method;

        if (Check(ZScriptTokenKind.LBrace))
            method.Body = ParseBlockStatement();
        else
            Error($"Expected '{{' or ';' after method signature '{name}'", Current.Location);

        return method;
    }

    private ZScriptModifiers ParseMemberModifiers(List<string> actionUsages)
    {
        var mods = ZScriptModifiers.None;
        while (!IsAtEnd)
        {
            switch (Current.Kind)
            {
                case ZScriptTokenKind.Abstract: mods |= ZScriptModifiers.Abstract; Advance(); break;
                case ZScriptTokenKind.Final: mods |= ZScriptModifiers.Final; Advance(); break;
                case ZScriptTokenKind.Native: mods |= ZScriptModifiers.Native; Advance(); break;
                case ZScriptTokenKind.Static: mods |= ZScriptModifiers.Static; Advance(); break;
                case ZScriptTokenKind.Virtual: mods |= ZScriptModifiers.Virtual; Advance(); break;
                case ZScriptTokenKind.Override: mods |= ZScriptModifiers.Override; Advance(); break;
                case ZScriptTokenKind.Private: mods |= ZScriptModifiers.Private; Advance(); break;
                case ZScriptTokenKind.Protected: mods |= ZScriptModifiers.Protected; Advance(); break;
                case ZScriptTokenKind.Transient: mods |= ZScriptModifiers.Transient; Advance(); break;
                case ZScriptTokenKind.Meta: mods |= ZScriptModifiers.Meta; Advance(); break;
                case ZScriptTokenKind.Play: mods |= ZScriptModifiers.Play; Advance(); break;
                case ZScriptTokenKind.Ui: mods |= ZScriptModifiers.Ui; Advance(); break;
                case ZScriptTokenKind.ClearScope: mods |= ZScriptModifiers.ClearScope; Advance(); break;
                case ZScriptTokenKind.VirtualScope: mods |= ZScriptModifiers.VirtualScope; Advance(); break;
                case ZScriptTokenKind.VarArg: mods |= ZScriptModifiers.VarArg; Advance(); break;
                case ZScriptTokenKind.Latent: mods |= ZScriptModifiers.Latent; Advance(); break;
                case ZScriptTokenKind.Internal: mods |= ZScriptModifiers.Internal; Advance(); break;
                case ZScriptTokenKind.Volatile: mods |= ZScriptModifiers.Volatile; Advance(); break;
                case ZScriptTokenKind.ReadOnly:
                    // readonly<Type> is part of the type ref, whereas bare 'readonly' is a member modifier
                    if (Peek(1).Kind == ZScriptTokenKind.Less)
                        return mods;
                    mods |= ZScriptModifiers.ReadOnly;
                    Advance();
                    break;
                case ZScriptTokenKind.Deprecated:
                    mods |= ZScriptModifiers.Deprecated;
                    Advance();
                    SkipDeprecatedArgs();
                    break;
                case ZScriptTokenKind.Version:
                    Advance();
                    SkipDeprecatedArgs();
                    break;
                case ZScriptTokenKind.Action:
                    mods |= ZScriptModifiers.Action;
                    Advance();
                    if (Match(ZScriptTokenKind.LParen))
                    {
                        while (!IsAtEnd && !Check(ZScriptTokenKind.RParen))
                        {
                            actionUsages.Add(ExpectIdentifierName("Expected action usage identifier"));
                            if (!Match(ZScriptTokenKind.Comma))
                                break;
                        }
                        Expect(ZScriptTokenKind.RParen, "Expected ')' after action usages");
                    }
                    break;
                default:
                    return mods;
            }
        }
        return mods;
    }

    private ZScriptEnumDecl ParseEnumDeclaration()
    {
        var loc = Current.Location;
        Expect(ZScriptTokenKind.Enum, "Expected 'enum'");
        string? name = null;
        if (!Check(ZScriptTokenKind.LBrace) && !Check(ZScriptTokenKind.Colon))
            name = ExpectIdentifierName("Expected enum name");

        ZScriptTypeRef? underlying = null;
        if (Match(ZScriptTokenKind.Colon))
            underlying = ParseTypeRef();

        var decl = new ZScriptEnumDecl(loc, name, underlying);
        Expect(ZScriptTokenKind.LBrace, "Expected '{' for enum");
        while (!IsAtEnd && !Check(ZScriptTokenKind.RBrace))
        {
            var vLoc = Current.Location;
            string vName = ExpectMemberName();
            ZScriptExpr? vExpr = null;
            if (Match(ZScriptTokenKind.Assign))
                vExpr = ParseExpression();
            decl.Values.Add(new ZScriptEnumValue(vLoc, vName, vExpr));
            if (!Match(ZScriptTokenKind.Comma))
                break;
        }
        Expect(ZScriptTokenKind.RBrace, "Expected '}' for enum");
        Match(ZScriptTokenKind.Semicolon);
        return decl;
    }

    private ZScriptConstDecl ParseConstDeclaration()
    {
        var loc = Current.Location;
        Expect(ZScriptTokenKind.Const, "Expected 'const'");

        // ZScript allows 'const FOO = 1;', 'const int FOO = 1;', or 'static const color ARR[] = { ... };'
        ZScriptTypeRef? explicitType = null;
        if ((IsPrimitiveTypeToken(Current.Kind) || IsIdentifierLike(Current.Kind)) &&
            Peek(1).Kind != ZScriptTokenKind.Assign &&
            Peek(1).Kind != ZScriptTokenKind.LBracket)
        {
            explicitType = ParseTypeRef();
        }

        string name = ExpectMemberName();
        bool isArray = false;
        while (Match(ZScriptTokenKind.LBracket))
        {
            isArray = true;
            if (!Check(ZScriptTokenKind.RBracket))
                ParseExpression();
            Expect(ZScriptTokenKind.RBracket, "Expected ']' in const array declaration");
        }

        Expect(ZScriptTokenKind.Assign, "Expected '=' in const declaration");
        var expr = isArray ? ParseInitializerExpression() : ParseExpression();
        Expect(ZScriptTokenKind.Semicolon, "Expected ';' after const declaration");
        return new ZScriptConstDecl(loc, name, expr, explicitType, isArray);
    }

    private ZScriptPropertyDecl ParsePropertyDeclaration()
    {
        var loc = Current.Location;
        Expect(ZScriptTokenKind.Property, "Expected 'property'");
        string propName = ExpectMemberName();
        Expect(ZScriptTokenKind.Colon, "Expected ':' in property declaration");
        var fields = new List<string>();
        if (!Check(ZScriptTokenKind.Semicolon))
        {
            do
            {
                fields.Add(ExpectMemberName());
            } while (Match(ZScriptTokenKind.Comma));
        }
        Expect(ZScriptTokenKind.Semicolon, "Expected ';' after property declaration");
        return new ZScriptPropertyDecl(loc, propName, fields);
    }

    private ZScriptFlagDefDecl ParseFlagDefDeclaration()
    {
        var loc = Current.Location;
        Expect(ZScriptTokenKind.FlagDef, "Expected 'flagdef'");
        string flagName = ExpectMemberName();
        Expect(ZScriptTokenKind.Colon, "Expected ':' in flagdef");
        string fieldName = ExpectMemberName();
        Expect(ZScriptTokenKind.Comma, "Expected ',' in flagdef");
        var bitTok = Expect(ZScriptTokenKind.IntLiteral, "Expected integer bit index in flagdef");
        Expect(ZScriptTokenKind.Semicolon, "Expected ';' after flagdef");
        return new ZScriptFlagDefDecl(loc, flagName, fieldName, (int)bitTok.IntValue);
    }

    private ZScriptDefaultBlock ParseDefaultBlock()
    {
        var loc = Current.Location;
        Expect(ZScriptTokenKind.Default, "Expected 'default'");
        Expect(ZScriptTokenKind.LBrace, "Expected '{' after 'default'");

        var block = new ZScriptDefaultBlock(loc);
        while (!IsAtEnd && !Check(ZScriptTokenKind.RBrace))
        {
            if (Match(ZScriptTokenKind.Semicolon))
                continue;

            var itemLoc = Current.Location;

            // +FLAG / -FLAG (semicolon is optional in UZDoom ZScript default blocks)
            if (Check(ZScriptTokenKind.Plus) || Check(ZScriptTokenKind.Minus))
            {
                bool set = Current.Kind == ZScriptTokenKind.Plus;
                Advance();
                string flagName = ParseDottedName();
                Match(ZScriptTokenKind.Semicolon);
                block.Items.Add(new ZScriptDefaultFlag(itemLoc, flagName, set));
                continue;
            }

            // Property or combo flag (e.g. Monster; Projectile; Health 100; Scale 0.5; DropItem "Clip", 255;)
            string propName = ParseDottedName();
            if (Match(ZScriptTokenKind.Semicolon))
            {
                block.Items.Add(new ZScriptDefaultFlag(itemLoc, propName, true));
                continue;
            }

            var values = new List<ZScriptExpr>();
            while (!IsAtEnd && !Check(ZScriptTokenKind.Semicolon) && !Check(ZScriptTokenKind.RBrace))
            {
                values.Add(ParseExpression());
                if (!Match(ZScriptTokenKind.Comma))
                    break;
            }
            Expect(ZScriptTokenKind.Semicolon, $"Expected ';' after default property '{propName}'");
            block.Items.Add(new ZScriptDefaultProperty(itemLoc, propName, values));
        }

        Expect(ZScriptTokenKind.RBrace, "Expected '}' to close default block");
        Match(ZScriptTokenKind.Semicolon);
        return block;
    }

    private ZScriptStatesBlock ParseStatesBlock()
    {
        var loc = Current.Location;
        Expect(ZScriptTokenKind.States, "Expected 'states'");

        var usages = new List<string>();
        if (Match(ZScriptTokenKind.LParen))
        {
            while (!IsAtEnd && !Check(ZScriptTokenKind.RParen))
            {
                usages.Add(ExpectIdentifierName("Expected state usage specifier"));
                if (!Match(ZScriptTokenKind.Comma))
                    break;
            }
            Expect(ZScriptTokenKind.RParen, "Expected ')' after states usages");
        }

        Expect(ZScriptTokenKind.LBrace, "Expected '{' to open states block");
        var block = new ZScriptStatesBlock(loc, usages);

        while (!IsAtEnd && !Check(ZScriptTokenKind.RBrace))
        {
            if (Match(ZScriptTokenKind.Semicolon))
                continue;

            var itemLoc = Current.Location;

            // Flow keywords: Stop; Wait; Fail; Loop;
            if (Check(ZScriptTokenKind.Stop) && Peek(1).Kind == ZScriptTokenKind.Semicolon)
            {
                Advance(); Advance();
                block.Items.Add(new ZScriptStateFlow(itemLoc, ZScriptStateFlowKind.Stop));
                continue;
            }
            if (Check(ZScriptTokenKind.Wait) && Peek(1).Kind == ZScriptTokenKind.Semicolon)
            {
                Advance(); Advance();
                block.Items.Add(new ZScriptStateFlow(itemLoc, ZScriptStateFlowKind.Wait));
                continue;
            }
            if (Check(ZScriptTokenKind.Fail) && Peek(1).Kind == ZScriptTokenKind.Semicolon)
            {
                Advance(); Advance();
                block.Items.Add(new ZScriptStateFlow(itemLoc, ZScriptStateFlowKind.Fail));
                continue;
            }
            if (Check(ZScriptTokenKind.Loop) && Peek(1).Kind == ZScriptTokenKind.Semicolon)
            {
                Advance(); Advance();
                block.Items.Add(new ZScriptStateFlow(itemLoc, ZScriptStateFlowKind.Loop));
                continue;
            }

            // Goto [Class|Super::]Label [+ offset];
            if (Check(ZScriptTokenKind.Goto) && Peek(1).Kind != ZScriptTokenKind.Colon)
            {
                Advance();
                string? qualifier = null;
                string firstPart = ParseStateLabelPart();
                string labelName;
                if (Match(ZScriptTokenKind.DoubleColon))
                {
                    qualifier = firstPart;
                    labelName = ParseStateLabelPart();
                }
                else
                {
                    labelName = firstPart;
                }

                int offset = 0;
                if (Match(ZScriptTokenKind.Plus))
                {
                    var offTok = Expect(ZScriptTokenKind.IntLiteral, "Expected integer state offset after '+'");
                    offset = (int)offTok.IntValue;
                }

                Expect(ZScriptTokenKind.Semicolon, "Expected ';' after goto state");
                block.Items.Add(new ZScriptStateGoto(itemLoc, qualifier, labelName, offset));
                continue;
            }

            // Label check: Name[.SubName]* :
            if (IsStateLabelAhead())
            {
                string label = ParseStateLabelPart();
                Expect(ZScriptTokenKind.Colon, "Expected ':' after state label");
                block.Items.Add(new ZScriptStateLabel(itemLoc, label));
                continue;
            }

            // State frame: SPRI FRAMES DURATION [flags...] [Action(...) | { ... }] ;
            var frame = ParseStateFrame();
            if (frame != null)
                block.Items.Add(frame);
            else
                Advance();
        }

        Expect(ZScriptTokenKind.RBrace, "Expected '}' to close states block");
        Match(ZScriptTokenKind.Semicolon);
        return block;
    }

    private bool IsStateLabelAhead()
    {
        int i = m_pos;
        if (i >= m_tokens.Count) return false;
        if (!IsIdentifierLike(m_tokens[i].Kind) && m_tokens[i].Kind != ZScriptTokenKind.StringLiteral)
            return false;
        i++;
        while (i + 1 < m_tokens.Count && m_tokens[i].Kind == ZScriptTokenKind.Dot)
        {
            i++;
            if (!IsIdentifierLike(m_tokens[i].Kind) && m_tokens[i].Kind != ZScriptTokenKind.IntLiteral)
                return false;
            i++;
        }
        return i < m_tokens.Count && m_tokens[i].Kind == ZScriptTokenKind.Colon;
    }

    private string ParseStateLabelPart()
    {
        var sb = new StringBuilder();
        if (Check(ZScriptTokenKind.StringLiteral))
            sb.Append(Advance().Text);
        else
            sb.Append(ExpectMemberName());

        while (Match(ZScriptTokenKind.Dot))
        {
            sb.Append('.');
            if (Check(ZScriptTokenKind.IntLiteral))
                sb.Append(Advance().Text);
            else
                sb.Append(ExpectMemberName());
        }
        return sb.ToString();
    }

    private ZScriptStateFrame? ParseStateFrame()
    {
        var loc = Current.Location;

        // Sprite name: 4 chars (ident, digit-leading token sequence like 1HED / 2D11 / 0CB0, string like "####" / "----", or unquoted ----)
        string sprite;
        if (Check(ZScriptTokenKind.StringLiteral))
            sprite = Advance().Text;
        else if (Check(ZScriptTokenKind.MinusMinus) && Peek(1).Kind == ZScriptTokenKind.MinusMinus)
        {
            Advance(); Advance();
            sprite = "----";
        }
        else if (IsStateSpriteToken(Current.Kind))
        {
            var prevTok = Advance();
            if (prevTok.Text.Length < 4 && IsAdjacentStateSpriteToken(prevTok, Current))
            {
                var sb = new StringBuilder(prevTok.Text);
                while (!IsAtEnd && sb.Length < 4 && IsAdjacentStateSpriteToken(prevTok, Current))
                {
                    prevTok = Advance();
                    sb.Append(prevTok.Text);
                }
                sprite = sb.ToString();
            }
            else
            {
                sprite = prevTok.Text;
            }
        }
        else
        {
            Error($"Unexpected token '{Current.Text}' in states block", Current.Location);
            return null;
        }

        // Frame letters: ident ("A", "AB"), string ("#", "["), or bracket/backslash sequence (e.g. VILE [\] 4)
        string frames;
        if (Check(ZScriptTokenKind.StringLiteral))
        {
            frames = Advance().Text;
        }
        else if (IsStateFrameLetterToken(Current.Kind))
        {
            var sb = new StringBuilder();
            var prevTok = Advance();
            sb.Append(prevTok.Text);
            while (!IsAtEnd && IsStateFrameLetterToken(Current.Kind) &&
                   Current.Location.Line == prevTok.Location.Line &&
                   Current.Location.Column == prevTok.Location.Column + prevTok.Text.Length)
            {
                prevTok = Advance();
                sb.Append(prevTok.Text);
            }
            frames = sb.ToString();
        }
        else
        {
            Error($"Expected frame letters after sprite '{sprite}', got '{Current.Text}'", Current.Location);
            return null;
        }

        // Duration expression (int, -1, (expr), or random(a,b))
        ZScriptExpr duration;
        if (Match(ZScriptTokenKind.Minus))
        {
            var num = Expect(ZScriptTokenKind.IntLiteral, "Expected integer duration after '-'");
            duration = new IntLiteralExpr(num.Location, -num.IntValue);
        }
        else if (Check(ZScriptTokenKind.IntLiteral))
        {
            var num = Advance();
            duration = new IntLiteralExpr(num.Location, num.IntValue);
        }
        else if (Check(ZScriptTokenKind.LParen))
        {
            duration = ParsePrimaryExpression();
        }
        else if (IsIdentifierLike(Current.Kind) && Peek(1).Kind == ZScriptTokenKind.LParen)
        {
            duration = ParsePostfixExpression(ParsePrimaryExpression());
        }
        else
        {
            Error($"Expected state frame duration, got '{Current.Text}'", Current.Location);
            duration = new IntLiteralExpr(Current.Location, 1);
        }

        var stateFrame = new ZScriptStateFrame(loc, sprite, frames, duration);

        // State keywords: Bright, Fast, Slow, NoDelay, CanRaise, Offset(x,y), Light("...")
        while (!IsAtEnd && !Check(ZScriptTokenKind.Semicolon) && !Check(ZScriptTokenKind.LBrace))
        {
            if (Current.Text.Equals("bright", StringComparison.OrdinalIgnoreCase))
            {
                stateFrame.Bright = true;
                Advance();
            }
            else if (Current.Text.Equals("fast", StringComparison.OrdinalIgnoreCase))
            {
                stateFrame.Fast = true;
                Advance();
            }
            else if (Current.Text.Equals("slow", StringComparison.OrdinalIgnoreCase))
            {
                stateFrame.Slow = true;
                Advance();
            }
            else if (Check(ZScriptTokenKind.NoDelay))
            {
                stateFrame.NoDelay = true;
                Advance();
            }
            else if (Current.Text.Equals("canraise", StringComparison.OrdinalIgnoreCase))
            {
                stateFrame.CanRaise = true;
                Advance();
            }
            else if (Current.Text.Equals("offset", StringComparison.OrdinalIgnoreCase) && Peek(1).Kind == ZScriptTokenKind.LParen)
            {
                Advance();
                Expect(ZScriptTokenKind.LParen, "Expected '(' after Offset");
                stateFrame.OffsetX = ParseExpression();
                Expect(ZScriptTokenKind.Comma, "Expected ',' in Offset");
                stateFrame.OffsetY = ParseExpression();
                Expect(ZScriptTokenKind.RParen, "Expected ')' after Offset");
            }
            else if (Current.Text.Equals("light", StringComparison.OrdinalIgnoreCase) && Peek(1).Kind == ZScriptTokenKind.LParen)
            {
                Advance();
                Expect(ZScriptTokenKind.LParen, "Expected '(' after Light");
                var lightTok = Expect(ZScriptTokenKind.StringLiteral, "Expected light name string");
                stateFrame.Lights.Add(lightTok.Text);
                Expect(ZScriptTokenKind.RParen, "Expected ')' after Light");
            }
            else
            {
                break;
            }
        }

        if (Check(ZScriptTokenKind.LBrace))
        {
            stateFrame.AnonymousBlock = ParseBlockStatement();
            Match(ZScriptTokenKind.Semicolon);
            return stateFrame;
        }

        if (!Check(ZScriptTokenKind.Semicolon))
        {
            // Action function call (bare `A_Chase;` or with args `A_SpawnItemEx("Imp", 16);`)
            var actionLoc = Current.Location;
            var actionExpr = ParseExpression();
            if (actionExpr is IdentifierExpr idExpr)
                actionExpr = new CallExpr(actionLoc, idExpr, []);
            stateFrame.ActionCall = actionExpr;
        }

        Expect(ZScriptTokenKind.Semicolon, "Expected ';' after state frame");
        return stateFrame;
    }

    private ZScriptTypeRef ParseTypeRef()
    {
        var loc = Current.Location;
        bool isReadOnly = false;

        if (Check(ZScriptTokenKind.ReadOnly))
        {
            Advance();
            isReadOnly = true;
            if (Match(ZScriptTokenKind.Less))
            {
                var inner = ParseTypeRef();
                ExpectClosingAngle();
                if (inner is NamedTypeRef n) n.IsReadOnly = true;
                else if (inner is GenericTypeRef g) g.IsReadOnly = true;
                return inner;
            }
        }

        if (Check(ZScriptTokenKind.Array) || Check(ZScriptTokenKind.Map) ||
            Check(ZScriptTokenKind.MapIterator) || Check(ZScriptTokenKind.Class) ||
            Check(ZScriptTokenKind.Function))
        {
            string genName = Advance().Text;
            var typeArgs = new List<ZScriptTypeRef>();
            if (Match(ZScriptTokenKind.Less))
            {
                // Function<play void(int, double)> special syntax
                if (genName.Equals("function", StringComparison.OrdinalIgnoreCase))
                {
                    SkipFunctionTypeArgs();
                }
                else
                {
                    do
                    {
                        typeArgs.Add(ParseTypeRef());
                    } while (Match(ZScriptTokenKind.Comma));
                }
                ExpectClosingAngle();
                return new GenericTypeRef(loc, genName, typeArgs, isReadOnly);
            }
            return new NamedTypeRef(loc, genName, isReadOnly);
        }

        string typeName = ParseTypeNameString();
        if (Match(ZScriptTokenKind.At))
        {
            // Native pointer marker '@' (e.g. 'Actor@' in internal declarations)
        }

        return new NamedTypeRef(loc, typeName, isReadOnly);
    }

    private void SkipFunctionTypeArgs()
    {
        int angleDepth = 1;
        while (!IsAtEnd && angleDepth > 0)
        {
            if (Check(ZScriptTokenKind.Less)) { angleDepth++; Advance(); }
            else if (Check(ZScriptTokenKind.Greater)) { angleDepth--; if (angleDepth > 0) Advance(); }
            else if (Check(ZScriptTokenKind.Rsh))
            {
                if (angleDepth <= 2) break;
                angleDepth -= 2;
                Advance();
            }
            else Advance();
        }
    }

    private void ExpectClosingAngle()
    {
        if (Match(ZScriptTokenKind.Greater))
            return;

        // Split '>>' into two '>' tokens for nested generics like Array<Class<Actor>>
        if (Check(ZScriptTokenKind.Rsh))
        {
            var tok = m_tokens[m_pos];
            m_tokens[m_pos] = new ZScriptToken(ZScriptTokenKind.Greater, ">", tok.Location);
            return;
        }

        if (Check(ZScriptTokenKind.Ursh))
        {
            var tok = m_tokens[m_pos];
            m_tokens[m_pos] = new ZScriptToken(ZScriptTokenKind.Rsh, ">>", tok.Location);
            return;
        }

        Error($"Expected '>' to close generic type, got '{Current.Text}'", Current.Location);
    }

    private string ParseTypeNameString()
    {
        if (IsPrimitiveTypeToken(Current.Kind))
            return Advance().Text;

        return ParseDottedName();
    }

    private string ParseDottedName()
    {
        var sb = new StringBuilder();
        sb.Append(ExpectMemberName());
        while (Match(ZScriptTokenKind.Dot))
        {
            sb.Append('.');
            sb.Append(ExpectMemberName());
        }
        return sb.ToString();
    }

    private void ParseOptionalArrayDimensions(List<ZScriptExpr> dims)
    {
        while (Match(ZScriptTokenKind.LBracket))
        {
            var dimLoc = Current.Location;
            if (!Check(ZScriptTokenKind.RBracket))
                dims.Add(ParseExpression());
            else
                dims.Add(new IntLiteralExpr(dimLoc, 0));
            Expect(ZScriptTokenKind.RBracket, "Expected ']' after array dimension");
        }
    }

    private void SkipDeprecatedArgs()
    {
        if (!Match(ZScriptTokenKind.LParen))
            return;
        int depth = 1;
        while (!IsAtEnd && depth > 0)
        {
            if (Check(ZScriptTokenKind.LParen)) depth++;
            else if (Check(ZScriptTokenKind.RParen)) depth--;
            Advance();
        }
    }

    private void SynchronizeTopLevel()
    {
        while (!IsAtEnd)
        {
            if (Check(ZScriptTokenKind.Class) || Check(ZScriptTokenKind.Struct) ||
                Check(ZScriptTokenKind.Extend) || Check(ZScriptTokenKind.Mixin) ||
                Check(ZScriptTokenKind.Enum) || Check(ZScriptTokenKind.Const) ||
                Check(ZScriptTokenKind.HashInclude))
                return;
            Advance();
        }
    }

    // =========================================================================
    // Token Helpers
    // =========================================================================

    private ZScriptToken Current => m_pos < m_tokens.Count ? m_tokens[m_pos] : m_tokens[^1];
    private ZScriptToken Peek(int offset) => m_pos + offset < m_tokens.Count ? m_tokens[m_pos + offset] : m_tokens[^1];
    private bool IsAtEnd => Current.Kind == ZScriptTokenKind.Eof;
    private bool Check(ZScriptTokenKind kind) => Current.Kind == kind;

    private ZScriptToken Advance()
    {
        var tok = Current;
        if (!IsAtEnd)
            m_pos++;
        return tok;
    }

    private bool Match(ZScriptTokenKind kind)
    {
        if (!Check(kind)) return false;
        Advance();
        return true;
    }

    private ZScriptToken Expect(ZScriptTokenKind kind, string message)
    {
        if (Check(kind))
            return Advance();

        Error($"{message} (found '{Current.Text}')", Current.Location);
        return new ZScriptToken(kind, string.Empty, Current.Location);
    }

    private string ExpectIdentifierName(string message)
    {
        if (IsIdentifierLike(Current.Kind))
            return Advance().Text;

        Error($"{message} (found '{Current.Text}')", Current.Location);
        return string.Empty;
    }

    private string ExpectMemberName()
    {
        if (IsIdentifierLike(Current.Kind))
            return Advance().Text;

        Error($"Expected identifier (found '{Current.Text}')", Current.Location);
        return string.Empty;
    }

    private void Error(string message, ZScriptSourceLocation loc)
    {
        m_diagnostics.Add(new(ZScriptDiagnosticSeverity.Error, message, loc));
    }

    private static bool IsPrimitiveTypeToken(ZScriptTokenKind kind) => kind is
        ZScriptTokenKind.Void or ZScriptTokenKind.Bool or
        ZScriptTokenKind.Int or ZScriptTokenKind.Int8 or ZScriptTokenKind.Int16 or ZScriptTokenKind.Int32 or
        ZScriptTokenKind.UInt or ZScriptTokenKind.UInt8 or ZScriptTokenKind.UInt16 or ZScriptTokenKind.UInt32 or
        ZScriptTokenKind.Byte or ZScriptTokenKind.SByte or ZScriptTokenKind.Char or
        ZScriptTokenKind.Short or ZScriptTokenKind.UShort or
        ZScriptTokenKind.Float or ZScriptTokenKind.Float32 or ZScriptTokenKind.Float64 or ZScriptTokenKind.Double or
        ZScriptTokenKind.String or ZScriptTokenKind.Name or ZScriptTokenKind.Color or
        ZScriptTokenKind.Sound or ZScriptTokenKind.State or ZScriptTokenKind.StateLabel or
        ZScriptTokenKind.Vector2 or ZScriptTokenKind.Vector3 or ZScriptTokenKind.Vector4 or ZScriptTokenKind.Quat;

    private static bool IsTypeStart(ZScriptTokenKind kind) =>
        IsPrimitiveTypeToken(kind) ||
        kind is ZScriptTokenKind.Identifier or ZScriptTokenKind.Array or ZScriptTokenKind.Map or
            ZScriptTokenKind.MapIterator or ZScriptTokenKind.Class or ZScriptTokenKind.ReadOnly or
            ZScriptTokenKind.Function;

    private static bool IsStateSpriteToken(ZScriptTokenKind kind) =>
        IsIdentifierLike(kind) ||
        kind is ZScriptTokenKind.IntLiteral or ZScriptTokenKind.UIntLiteral or ZScriptTokenKind.FloatLiteral;

    private static bool IsAdjacentStateSpriteToken(ZScriptToken prev, ZScriptToken next) =>
        IsStateSpriteToken(next.Kind) &&
        next.Location.Line == prev.Location.Line &&
        next.Location.Column == prev.Location.Column + prev.Text.Length;

    private static bool IsStateFrameLetterToken(ZScriptTokenKind kind) =>
        IsIdentifierLike(kind) ||
        kind is ZScriptTokenKind.LBracket or ZScriptTokenKind.RBracket or ZScriptTokenKind.Backslash or ZScriptTokenKind.Caret;

    private static bool IsIdentifierLike(ZScriptTokenKind kind)
    {
        // ZScript allows contextual keywords (like version, name, state, sound, color, map, dot, cross,
        // play, ui, default, super, action, property, etc.) as member/field/label names in many contexts.
        return kind == ZScriptTokenKind.Identifier || kind >= ZScriptTokenKind.Abstract;
    }
}
