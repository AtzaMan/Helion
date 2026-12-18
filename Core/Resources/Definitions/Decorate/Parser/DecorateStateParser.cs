using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Helion.Maps.Specials;
using Helion.Resources.Definitions.Decorate.States;
using Helion.Util;
using Helion.Util.Extensions;
using static Helion.Util.Assertion.Assert;

namespace Helion.Resources.Definitions.Decorate.Parser;

/// <summary>
/// Handles parsing of the states section of a definition.
/// </summary>
public partial class DecorateParser
{
    private static readonly HashSet<string> FramePropertyKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "BRIGHT", "CANRAISE", "FAST", "LIGHT", "NODELAY", "OFFSET", "SLOW",
    };

    private static bool IsValidFrameLetter(char frame)
    {
        return frame == '#' || frame == '-' || frame == '_' || frame == '\\' ||
               (frame >= '[' && frame <= ']') ||
               (frame >= '0' && frame <= '9') ||
               (frame >= 'A' && frame <= 'Z') ||
               (frame >= 'a' && frame <= 'z');
    }

    private static bool TryGetStateBranch(string text, out ActorStateBranch branchType)
    {
        switch (text.ToUpperInvariant())
        {
        case "FAIL":
            branchType = ActorStateBranch.Fail;
            return true;
        case "GOTO":
            branchType = ActorStateBranch.Goto;
            return true;
        case "LOOP":
            branchType = ActorStateBranch.Loop;
            return true;
        case "STOP":
            branchType = ActorStateBranch.Stop;
            return true;
        case "WAIT":
            branchType = ActorStateBranch.Wait;
            return true;
        }

        branchType = ActorStateBranch.None;
        return false;
    }

    private void CreateActorStateLabel(string label)
    {
        m_immediatelySeenLabel = label;
        m_currentDefinition.States.Labels[label] = m_frameIndex;
    }

    private (int Ticks, int RandomMin, int RandomMax) ConsumeActorFrameTicks()
    {
        if (ConsumeIf("random"))
        {
            Consume('(');
            int low = ConsumeSignedInteger();
            Consume(',');
            int high = ConsumeSignedInteger();
            Consume(')');

            (int min, int max) = MathHelper.MinMax(low, high);
            return ((min + max) / 2, min, max);
        }

        int tickAmount = ConsumeSignedInteger();
        if (tickAmount < -1)
            tickAmount = -1;
        return (tickAmount, -1, -1);
    }

    private ActorFrameProperties ConsumeActorFrameKeywordsIfAny(int frameLineNumber)
    {
        ActorFrameProperties properties = new ActorFrameProperties();

        while (true)
        {
            var curTok = GetCurrentToken();
            if (curTok == null)
                throw MakeException($"Ran out of tokens when reading actor frame properties on actor '{m_currentDefinition.Name}'");

            string upperKeyword = curTok.Value.Text.ToUpperInvariant();
            if (!FramePropertyKeywords.Contains(upperKeyword))
                break;

            // `FAST` and `SLOW` are valid 4-letter sprite names on a new line; only treat as keywords on the same line.
            if ((upperKeyword == "FAST" || upperKeyword == "SLOW") && curTok.Value.LineNumber != frameLineNumber)
                break;

            switch (upperKeyword)
            {
            case "BRIGHT":
                ConsumeString();
                properties.Bright = true;
                break;
            case "CANRAISE":
                ConsumeString();
                properties.CanRaise = true;
                break;
            case "FAST":
                ConsumeString();
                properties.Fast = true;
                break;
            case "LIGHT":
                ConsumeString();
                Consume('(');
                properties.Light = ConsumeString();
                while (ConsumeIf(','))
                    ConsumeString();
                Consume(')');
                break;
            case "NODELAY":
                ConsumeString();
                properties.NoDelay = true;
                break;
            case "OFFSET":
                ConsumeString();
                Consume('(');
                int x = ConsumeSignedInteger();
                Consume(',');
                int y = ConsumeSignedInteger();
                Consume(')');
                properties.Offset = (x, y);
                break;
            case "SLOW":
                ConsumeString();
                properties.Slow = true;
                break;
            }
        }

        return properties;
    }

    private static bool IsFramePunctuation(char c) =>
        c == '#' || c == '[' || c == '\\' || c == ']';

    private string ConsumeActorFrameSequence()
    {
        if (Done)
            return ConsumeString();

        var first = Tokens[CurrentTokenIndex];
        if (first.Type == Util.Parser.TokenType.QuotedString)
            return ConsumeString();

        // Single '-' is valid only as keep-frame (when NOT immediately followed by digits like -1)
        if (first.Type == Util.Parser.TokenType.Minus)
            return ConsumeString();

        string result = first.Text;
        if (result.Length == 0 || !result.All(c => char.IsAsciiLetter(c) || IsFramePunctuation(c) || c == '_'))
            return ConsumeString();

        CurrentTokenIndex++;
        while (!Done)
        {
            var next = Tokens[CurrentTokenIndex];
            if (next.LineNumber != first.LineNumber || next.CharOffset != first.CharOffset + result.Length)
                break;
            // Never swallow a minus sign or integer (e.g. "A-1" means frame 'A' with duration -1)
            if (next.Type == Util.Parser.TokenType.Minus || next.Type == Util.Parser.TokenType.Integer)
                break;
            if (next.Text.Length == 0 || !next.Text.All(c => char.IsAsciiLetter(c) || IsFramePunctuation(c) || c == '_'))
                break;
            result += next.Text;
            CurrentTokenIndex++;
        }

        return result;
    }

    private void ConsumeActorStateFrames(string sprite)
    {
        int frameLineNumber = GetCurrentToken()?.LineNumber ?? -1;
        string frames = ConsumeActorFrameSequence();
        var (ticks, randMin, randMax) = ConsumeActorFrameTicks();
        ActorFrameProperties properties = ConsumeActorFrameKeywordsIfAny(frameLineNumber);
        ActorActionFunction? actionFunction = ConsumeActionFunctionIfAny(frameLineNumber);

        bool keepSprite = sprite == "####" || sprite == "----";
        ActorFrame? prevFrame = m_currentDefinition.States.Frames.Count > 0
            ? m_currentDefinition.States.Frames[^1]
            : null;
        string resolvedSprite = keepSprite && prevFrame != null
            ? prevFrame.Sprite
            : sprite;

        foreach (char frame in frames)
        {
            if (!IsValidFrameLetter(frame))
                throw MakeException($"Invalid actor frame letter: {frame} (ascii ordinal {(int)frame})");

            char upper = char.ToUpperInvariant(frame);
            bool keepFrame = upper == '#' || upper == '-';
            int frameNum = keepFrame && prevFrame != null
                ? prevFrame.Frame
                : upper - 'A';
            if ((uint)frameNum >= 29)
                frameNum = 0;

            ActorFrame actorFrame = new ActorFrame(resolvedSprite, frameNum, ticks, properties, actionFunction, randMin, randMax, keepSprite, keepFrame);
            m_currentDefinition.States.Frames.Add(actorFrame);
            prevFrame = actorFrame;
            m_frameIndex++;
        }
    }

    private List<object> m_argList = new();
    private StringBuilder m_argStringBuilder = new();

    private IList<object> ConsumeActionFunctionArguments()
    {
        if (!ConsumeIf('('))
            return Array.Empty<object>();

        const string quote = "\"";
        m_argList.Clear();

        if (ConsumeIf(')'))
            return Array.Empty<object>();

        var argTokens = new List<(string Text, bool IsQuoted)>();
        int depth = 1;

        while (!Done && depth > 0)
        {
            if (Peek(')') && depth == 1)
            {
                Consume();
                FlushActionArgument(argTokens, m_argList);
                depth = 0;
                break;
            }

            if (Peek(',') && depth == 1)
            {
                Consume();
                FlushActionArgument(argTokens, m_argList);
                continue;
            }

            if (ConsumeIf('('))
            {
                depth++;
                argTokens.Add(("(", false));
                continue;
            }

            if (ConsumeIf(')'))
            {
                depth--;
                argTokens.Add((")", false));
                continue;
            }

            if (Peek(Util.Parser.TokenType.QuotedString))
            {
                string text = PeekCurrentText() ?? string.Empty;
                Consume();
                argTokens.Add((text, true));
                continue;
            }

            if (ConsumeIf(quote))
            {
                m_argStringBuilder.Clear();
                while (!Done)
                {
                    string text = ConsumeString();
                    if (text == quote)
                        break;
                    m_argStringBuilder.Append(text);
                }
                argTokens.Add((m_argStringBuilder.ToString(), true));
                continue;
            }

            string tok = PeekCurrentText() ?? string.Empty;
            Consume();
            argTokens.Add((tok, false));
        }

        if (m_argList.Count == 0)
            return Array.Empty<object>();

        return m_argList.ToList();
    }

    private void FlushActionArgument(List<(string Text, bool IsQuoted)> tokens, List<object> argList)
    {
        if (tokens.Count == 0)
        {
            argList.Add(string.Empty);
            return;
        }

        if (tokens.Count == 1)
        {
            var (text, isQuoted) = tokens[0];
            if (isQuoted)
            {
                argList.Add(text);
            }
            else if (TryParseSimpleNumber(text, out object? num))
            {
                argList.Add(num!);
            }
            else
            {
                argList.Add(text);
            }
            tokens.Clear();
            return;
        }

        if (tokens.Count == 2 && !tokens[0].IsQuoted && !tokens[1].IsQuoted &&
            (tokens[0].Text == "-" || tokens[0].Text == "+") &&
            TryParseSimpleNumber(tokens[0].Text + tokens[1].Text, out object? signedNum))
        {
            argList.Add(signedNum!);
            tokens.Clear();
            return;
        }

        m_argStringBuilder.Clear();
        for (int i = 0; i < tokens.Count; i++)
        {
            var (text, isQuoted) = tokens[i];
            if (i > 0 && NeedsSpaceBetween(tokens[i - 1], tokens[i]))
                m_argStringBuilder.Append(' ');
            if (isQuoted)
            {
                m_argStringBuilder.Append('"');
                m_argStringBuilder.Append(text);
                m_argStringBuilder.Append('"');
            }
            else
            {
                m_argStringBuilder.Append(text);
            }
        }

        argList.Add(m_argStringBuilder.ToString());
        tokens.Clear();
    }

    private static bool TryParseSimpleNumber(string text, out object? value)
    {
        if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(text.AsSpan(2), System.Globalization.NumberStyles.HexNumber, System.Globalization.CultureInfo.InvariantCulture, out int hexVal))
        {
            value = hexVal;
            return true;
        }
        if (int.TryParse(text, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out int iv))
        {
            value = iv;
            return true;
        }
        if (double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double dv))
        {
            value = dv;
            return true;
        }
        value = null;
        return false;
    }

    private static bool NeedsSpaceBetween((string Text, bool IsQuoted) prev, (string Text, bool IsQuoted) cur)
    {
        if (prev.IsQuoted || cur.IsQuoted)
            return false;
        if (prev.Text.Length == 0 || cur.Text.Length == 0)
            return false;
        char a = prev.Text[^1];
        char b = cur.Text[0];
        bool aWord = char.IsLetterOrDigit(a) || a == '_';
        bool bWord = char.IsLetterOrDigit(b) || b == '_';
        return aWord && bWord;
    }

    private static bool IsStateFlowKeyword(string upperText) =>
        upperText is "STOP" or "WAIT" or "LOOP" or "FAIL" or "GOTO";

    private ActorActionFunction? ConsumeActionFunctionIfAny(int frameLineNumber)
    {
        string? text = PeekCurrentText();
        if (text == null)
            throw MakeException($"Ran out of tokens when reading an actor frame action function on actor '{m_currentDefinition.Name}'");

        if (Peek('{'))
        {
            string blockSource = ConsumeAnonymousStateBlock();
            return new ActorActionFunction("__DECORATE_ANON__", [blockSource]);
        }

        // It is possible that no such action function exists and we would
        // be reading a label or frame.
        string upperText = text.ToUpperInvariant();
        bool isSameLineZeroArgAction =
            PeekIdentifier() &&
            GetCurrentToken()?.LineNumber == frameLineNumber &&
            !IsStateFlowKeyword(upperText) &&
            PeekNextText() != ":" &&
            (CurrentTokenIndex + 1 >= Tokens.Count ||
             Tokens[CurrentTokenIndex + 1].LineNumber != frameLineNumber ||
             Tokens[CurrentTokenIndex + 1].Text == "}" ||
             Tokens[CurrentTokenIndex + 1].Text == ";");

        if (upperText.StartsWith("A_", StringComparison.Ordinal) || ActionSpecialHelper.Exists(upperText) ||
            (PeekIdentifier() && PeekNextText() == "(") || isSameLineZeroArgAction)
        {
            string functionName = string.Intern(ConsumeIdentifier());
            return new ActorActionFunction(functionName, ConsumeActionFunctionArguments());
        }

        return null;
    }

    private string ConsumeAnonymousStateBlock()
    {
        const string quote = "\"";
        Consume('{');
        int depth = 1;
        var sb = new StringBuilder();
        string prev = string.Empty;
        bool prevQuoted = false;
        while (!Done && depth > 0)
        {
            if (ConsumeIf('{'))
            {
                depth++;
                sb.Append(" { ");
                prev = "{";
                prevQuoted = false;
            }
            else if (ConsumeIf('}'))
            {
                depth--;
                if (depth > 0)
                    sb.Append(" } ");
                prev = "}";
                prevQuoted = false;
            }
            else if (Peek(Util.Parser.TokenType.QuotedString))
            {
                string text = PeekCurrentText() ?? string.Empty;
                Consume();
                sb.Append('"');
                sb.Append(text);
                sb.Append('"');
                prev = "\"";
                prevQuoted = true;
            }
            else if (ConsumeIf(quote))
            {
                sb.Append('"');
                while (!Done)
                {
                    string t = ConsumeString();
                    if (t == quote)
                        break;
                    sb.Append(t);
                }
                sb.Append('"');
                prev = "\"";
                prevQuoted = true;
            }
            else
            {
                string tok = PeekCurrentText() ?? string.Empty;
                Consume();
                if (!prevQuoted && prev.Length > 0 && tok.Length > 0)
                {
                    char a = prev[^1];
                    char b = tok[0];
                    if ((char.IsLetterOrDigit(a) || a == '_') && (char.IsLetterOrDigit(b) || b == '_'))
                        sb.Append(' ');
                }
                sb.Append(tok);
                prev = tok;
                prevQuoted = false;
            }
        }
        return sb.ToString();
    }

    private void HandleLabelOverride(ActorStateBranch branchType)
    {
        string upperImmediateLabel = m_immediatelySeenLabel?.ToUpperInvariant() ?? "";
        Invariant(!upperImmediateLabel.Empty(), "Forgot to set immediate label when parsing actor states");

        if (branchType != ActorStateBranch.Goto)
        {
            m_currentDefinition.States.FlowOverrides[upperImmediateLabel] = new ActorFlowOverride(branchType);
            return;
        }

        string label = ConsumeStateLabelName();
        string? parent = null;
        int? offset = null;

        if (ConsumeIf(':'))
        {
            Consume(':');
            parent = label;
            label = ConsumeStateLabelName();
        }

        if (ConsumeIf('+'))
            offset = ConsumeInteger();

        ActorFlowOverride gotoOverride = new ActorFlowOverride(label, parent, offset);
        m_currentDefinition.States.FlowOverrides[upperImmediateLabel] = gotoOverride;
    }

    private void HandleFrameGotoFlowControl(ActorFrame frame, ActorStateBranch branchType)
    {
        string parent = "";
        string label = ConsumeStateLabelName();
        int offset = 0;

        if (ConsumeIf(':'))
        {
            Consume(':');
            parent = label;
            label = ConsumeStateLabelName();
        }

        if (ConsumeIf('+'))
            offset = ConsumeInteger();

        frame.FlowControl = new ActorFlowControl(branchType, parent, label, offset);
    }

    private string ConsumeStateSegment()
    {
        if (PeekInteger())
            return Tokens[CurrentTokenIndex++].Text;
        return ConsumeString();
    }

    private string ConsumeStateLabelName()
    {
        string label = ConsumeStateSegment();
        while (ConsumeIf('.'))
            label += "." + ConsumeStateSegment();
        return label;
    }

    private string ConsumeStatePrefixOrSprite()
    {
        if (PeekInteger())
        {
            Util.Parser.Token first = Tokens[CurrentTokenIndex++];
            string result = first.Text;
            while (!Done && Tokens[CurrentTokenIndex].LineNumber == first.LineNumber &&
                   Tokens[CurrentTokenIndex].CharOffset == first.CharOffset + result.Length &&
                   (PeekString() || PeekInteger()))
            {
                result += Tokens[CurrentTokenIndex++].Text;
            }
            return result;
        }

        return ConsumeString();
    }

    private void ApplyStateBranch(ActorStateBranch branchType)
    {
        if (m_immediatelySeenLabel != null)
        {
            HandleLabelOverride(branchType);
            return;
        }

        if (m_currentDefinition.States.Frames.Empty())
            throw MakeException("Cannot have a flow control label when no frames were defined");

        ActorFrame frame = m_currentDefinition.States.Frames.Last();

        if (branchType != ActorStateBranch.Goto)
        {
            frame.FlowControl = new ActorFlowControl(branchType);
            return;
        }

        HandleFrameGotoFlowControl(frame, branchType);
    }

    private void ConsumeActorStateElement()
    {
        string text = ConsumeStatePrefixOrSprite();

        if (TryGetStateBranch(text, out ActorStateBranch branchType))
        {
            ApplyStateBranch(branchType);
            m_immediatelySeenLabel = null;
        }
        else if (Peek('.') || Peek(':'))
        {
            while (ConsumeIf('.'))
                text += "." + ConsumeStateSegment();
            Consume(':');
            CreateActorStateLabel(string.Intern(text));
        }
        else
        {
            ConsumeActorStateFrames(string.Intern(text));
            m_immediatelySeenLabel = null;
        }
    }
}
