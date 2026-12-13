using System;
using System.Collections.Generic;
using Helion.Graphics.Palettes;
using Helion.Util.Parser;
using NLog;

namespace Helion.Resources.Definitions.Decorate.Parser;

/// <summary>
/// Parses decorate text data into usable definition.
/// </summary>
public partial class DecorateParser : ParserBase
{
    private static readonly Logger Log = LogManager.GetCurrentClassLogger();

    public readonly IList<ActorDefinition> ActorDefinitions = [];
    public readonly Dictionary<string, double> Variables = new(StringComparer.OrdinalIgnoreCase);
    protected readonly string Path;
    protected readonly Func<string, string?> IncludeResolver;
    private ActorDefinition m_currentDefinition = new("none", null, null, null);
    private int m_frameIndex;
    private string? m_immediatelySeenLabel;

    public readonly HashSet<PaletteColor> BloodColors = [];

    public DecorateParser(string path, Func<string, string?> includeResolver, IDictionary<string, double>? initialConstants = null)
    {
        Path = path;
        IncludeResolver = includeResolver;
        if (initialConstants != null)
        {
            foreach (var kv in initialConstants)
                Variables[kv.Key] = kv.Value;
        }
    }

    protected override void PerformParsing()
    {
        while (!Done)
        {
            if (ConsumeIf('#'))
                ConsumeInclude();
            else if (Peek("const"))
                ConsumeConstDeclaration(Variables);
            else if (Peek("enum"))
                ConsumeEnumDeclaration(Variables);
            else
                ConsumeActorDefinition();
        }
    }

    private void ConsumeConstDeclaration(Dictionary<string, double> target)
    {
        ConsumeIf("const");
        // Optional type keyword: int, float, double, bool, etc.
        if (!Done && !Peek(';'))
        {
            string first = PeekCurrentText() ?? string.Empty;
            if (first.Equals("int", StringComparison.OrdinalIgnoreCase) ||
                first.Equals("float", StringComparison.OrdinalIgnoreCase) ||
                first.Equals("double", StringComparison.OrdinalIgnoreCase) ||
                first.Equals("bool", StringComparison.OrdinalIgnoreCase))
            {
                Consume();
            }
        }

        string name = (!Done && !Peek(';') && !Peek('=')) ? ConsumeString() : string.Empty;
        if (ConsumeIf('='))
        {
            string expr = ReadTokensUntil(';', ',');
            if (!string.IsNullOrEmpty(name))
                target[name] = EvalDecorateConstExpr(expr, target);
        }
        while (!Done && !ConsumeIf(';'))
            Consume();
    }

    private void ConsumeEnumDeclaration(Dictionary<string, double> target)
    {
        ConsumeIf("enum");
        while (!Done && !Peek('{') && !Peek(';'))
            Consume();
        if (ConsumeIf('{'))
        {
            double nextVal = 0;
            while (!Done && !ConsumeIf('}'))
            {
                string itemName = ConsumeString();
                if (ConsumeIf('='))
                {
                    string expr = ReadTokensUntil(',', '}');
                    nextVal = EvalDecorateConstExpr(expr, target);
                }
                if (!string.IsNullOrEmpty(itemName))
                    target[itemName] = nextVal;
                nextVal += 1.0;
                ConsumeIf(',');
            }
        }
        ConsumeIf(';');
    }

    private string ReadTokensUntil(char stop1, char stop2)
    {
        var sb = new System.Text.StringBuilder();
        int depth = 0;
        while (!Done)
        {
            if (depth == 0 && (Peek(stop1) || Peek(stop2)))
                break;
            string tok = PeekCurrentText() ?? string.Empty;
            if (tok == "(" || tok == "[") depth++;
            else if ((tok == ")" || tok == "]") && depth > 0) depth--;
            Consume();
            if (sb.Length > 0) sb.Append(' ');
            sb.Append(tok);
        }
        return sb.ToString();
    }

    private double EvalDecorateConstExpr(string expr, Dictionary<string, double> scope)
    {
        if (string.IsNullOrWhiteSpace(expr))
            return 0.0;
        return Helion.World.Entities.Definition.States.FrameArgs.EvaluateConstantExpression(expr, scope, Variables);
    }

    private void MergeWithParsedData(DecorateParser parser)
    {
        foreach (var def in parser.ActorDefinitions)
            ActorDefinitions.Add(def);
        foreach (var pair in parser.Variables)
            Variables[pair.Key] = pair.Value;

        foreach (var color in parser.BloodColors)
            BloodColors.Add(color);
    }

    private void ConsumeInclude()
    {
        Token? token = GetCurrentToken() ?? throw MakeException("Expected value to follow preprocessor include symbol");
        Consume("include");
        string includePath;
        if (Peek(TokenType.QuotedString))
        {
            includePath = ConsumeString();
        }
        else
        {
            Token first = Tokens[CurrentTokenIndex++];
            includePath = first.Text;
            while (!Done && Tokens[CurrentTokenIndex].LineNumber == first.LineNumber &&
                   Tokens[CurrentTokenIndex].CharOffset == first.CharOffset + includePath.Length)
            {
                includePath += Tokens[CurrentTokenIndex++].Text;
            }
        }

        var includeText = IncludeResolver.Invoke(includePath) ?? throw new ParserException(token.Value, $"Could not locate include at {includePath}");

        var parser = new DecorateParser(includePath, IncludeResolver, Variables);
        if (!parser.Parse(includeText))
            throw new ParserException(token.Value, $"Failed to parse include path at {includePath}");

        MergeWithParsedData(parser);
    }

    private void ConsumeActorDefinition()
    {
        Consume("actor");
        ConsumeActorHeader();
        Consume('{');
        InvokeUntilAndConsume('}', ConsumeActorBodyComponent);

        ActorDefinitions.Add(m_currentDefinition);
    }

    private string ConsumeActorClassName()
    {
        string name;
        if (PeekInteger())
        {
            Util.Parser.Token first = Tokens[CurrentTokenIndex++];
            name = first.Text;
            while (!Done && Tokens[CurrentTokenIndex].LineNumber == first.LineNumber &&
                   Tokens[CurrentTokenIndex].CharOffset == first.CharOffset + name.Length &&
                   (PeekIdentifier() || PeekInteger()))
            {
                name += Tokens[CurrentTokenIndex++].Text;
            }
        }
        else
        {
            name = ConsumeString();
        }
        while (ConsumeIf('@'))
            name += "@" + ConsumeString();
        return name;
    }

    private void ConsumeActorHeader()
    {
        string name = string.Intern(ConsumeActorClassName());

        string? parent = null;
        if (ConsumeIf(':'))
            parent = ConsumeActorClassName();

        string? replacesName = null;
        if (ConsumeIf("replaces"))
            replacesName = ConsumeActorClassName();

        int? editorId = ConsumeIfInt();
        ConsumeIf("native");

        m_currentDefinition = new ActorDefinition(name, parent, replacesName, editorId);
    }

    private void ConsumeActorBodyComponent()
    {
        if (Peek('+') || Peek('-'))
            ConsumeActorFlag();
        else if (ConsumeIf("states"))
            ConsumeActorStates();
        else if (Peek("const"))
            ConsumeConstDeclaration(m_currentDefinition.Constants);
        else if (ConsumeIf("var"))
            ConsumeActorUserVariable();
        else if (Peek("enum"))
            ConsumeEnumDeclaration(m_currentDefinition.Constants);
        else
            ConsumeActorPropertyOrCombo();
    }

    private void ConsumeActorUserVariable()
    {
        // var int/float user_foo [= expr]; or var int user_arr[N];
        if (!Done && !Peek(';'))
        {
            string typeTok = PeekCurrentText() ?? string.Empty;
            if (typeTok.Equals("int", StringComparison.OrdinalIgnoreCase) ||
                typeTok.Equals("float", StringComparison.OrdinalIgnoreCase) ||
                typeTok.Equals("double", StringComparison.OrdinalIgnoreCase))
            {
                Consume();
            }
        }

        string varName = (!Done && !Peek(';')) ? ConsumeString() : string.Empty;
        if (ConsumeIf('['))
        {
            while (!Done && !ConsumeIf(']'))
                Consume();
        }
        double initVal = 0.0;
        if (ConsumeIf('='))
        {
            string expr = ReadTokensUntil(';', ',');
            initVal = EvalDecorateConstExpr(expr, m_currentDefinition.Constants);
        }
        if (!string.IsNullOrEmpty(varName))
            m_currentDefinition.UserVariables[varName] = initVal;

        while (!Done && !ConsumeIf(';'))
            Consume();
    }

    private void ConsumeActorStates()
    {
        m_frameIndex = 0;
        m_immediatelySeenLabel = null;

        Consume('{');
        InvokeUntilAndConsume('}', ConsumeActorStateElement);
    }
}
