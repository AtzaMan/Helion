using System;
using System.Collections.Generic;
using System.Globalization;

namespace Helion.Util.Consoles;

public readonly record struct ConsoleEvalValue(bool IsNumeric, double Number, string Text)
{
    public static ConsoleEvalValue FromNumber(double value)
    {
        if (double.IsNaN(value) || double.IsInfinity(value))
            value = 0.0;
        return new(true, value, value.ToString("G15", CultureInfo.InvariantCulture));
    }

    public static ConsoleEvalValue FromString(string text) => new(false, 0.0, text);

    public double AsNumber()
    {
        if (IsNumeric)
            return Number;
        if (TryParseNumber(Text, out double parsed))
            return parsed;
        return 0.0;
    }

    public static bool TryParseNumber(string? text, out double value)
    {
        value = 0.0;
        if (string.IsNullOrWhiteSpace(text))
            return false;

        string trimmed = text.Trim();
        if (trimmed.Equals("true", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("on", StringComparison.OrdinalIgnoreCase))
        {
            value = 1.0;
            return true;
        }
        if (trimmed.Equals("false", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("off", StringComparison.OrdinalIgnoreCase))
        {
            value = 0.0;
            return true;
        }

        return double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out value);
    }
}

/// <summary>
/// Evaluates ZDoom-compatible prefix-notation console expressions for the `eval` command
/// (e.g. `eval / $m_yaw 8.5 m_yaw`, `eval * $m_pitch 8.5 m_pitch`).
/// </summary>
public static class ConsoleExpressionEvaluator
{
    public static bool TryEvaluate(
        IReadOnlyList<string> args,
        Func<string, string?> resolveVariable,
        out ConsoleEvalValue result,
        out string? targetVariable)
    {
        result = default;
        targetVariable = null;
        if (args.Count == 0)
            return false;

        int index = 0;
        if (!TryParseExpression(args, ref index, resolveVariable, out result))
            return false;

        if (index < args.Count)
            targetVariable = args[index];

        return true;
    }

    private static bool TryParseExpression(
        IReadOnlyList<string> args,
        ref int index,
        Func<string, string?> resolveVariable,
        out ConsoleEvalValue result)
    {
        result = default;
        if (index >= args.Count)
            return false;

        string token = args[index++];
        switch (token)
        {
            case "+":
            case "-":
            case "*":
            case "/":
            case "%":
            case "==":
            case "!=":
            case "<":
            case "<=":
            case ">":
            case ">=":
            case "&":
            case "|":
            case "^":
            case "&&":
            case "||":
            case "<<":
            case ">>":
            case "..":
            case "min":
            case "max":
            {
                if (!TryParseExpression(args, ref index, resolveVariable, out var left) ||
                    !TryParseExpression(args, ref index, resolveVariable, out var right))
                {
                    return false;
                }

                result = EvaluateBinary(token, left, right);
                return true;
            }

            case "!":
            case "~":
            case "abs":
            case "sqrt":
            case "floor":
            case "ceil":
            case "round":
            {
                if (!TryParseExpression(args, ref index, resolveVariable, out var operand))
                    return false;

                result = EvaluateUnary(token, operand);
                return true;
            }
        }

        if (token.Length > 1 && token[0] == '$')
        {
            string? resolved = resolveVariable(token[1..]);
            if (ConsoleEvalValue.TryParseNumber(resolved, out double varNum))
                result = ConsoleEvalValue.FromNumber(varNum);
            else
                result = ConsoleEvalValue.FromString(resolved ?? string.Empty);
            return true;
        }

        if (ConsoleEvalValue.TryParseNumber(token, out double literal))
            result = ConsoleEvalValue.FromNumber(literal);
        else
            result = ConsoleEvalValue.FromString(token);

        return true;
    }

    private static ConsoleEvalValue EvaluateUnary(string op, ConsoleEvalValue operand)
    {
        double a = operand.AsNumber();
        return op switch
        {
            "!" => ConsoleEvalValue.FromNumber(a == 0.0 ? 1.0 : 0.0),
            "~" => ConsoleEvalValue.FromNumber(~(long)a),
            "abs" => ConsoleEvalValue.FromNumber(Math.Abs(a)),
            "sqrt" => ConsoleEvalValue.FromNumber(a >= 0.0 ? Math.Sqrt(a) : 0.0),
            "floor" => ConsoleEvalValue.FromNumber(Math.Floor(a)),
            "ceil" => ConsoleEvalValue.FromNumber(Math.Ceiling(a)),
            "round" => ConsoleEvalValue.FromNumber(Math.Round(a)),
            _ => ConsoleEvalValue.FromNumber(0.0)
        };
    }

    private static ConsoleEvalValue EvaluateBinary(string op, ConsoleEvalValue left, ConsoleEvalValue right)
    {
        if (op == "..")
            return ConsoleEvalValue.FromString(left.Text + right.Text);

        if (op == "==" && (!left.IsNumeric || !right.IsNumeric))
            return ConsoleEvalValue.FromNumber(left.Text.Equals(right.Text, StringComparison.OrdinalIgnoreCase) ? 1.0 : 0.0);
        if (op == "!=" && (!left.IsNumeric || !right.IsNumeric))
            return ConsoleEvalValue.FromNumber(!left.Text.Equals(right.Text, StringComparison.OrdinalIgnoreCase) ? 1.0 : 0.0);

        double a = left.AsNumber();
        double b = right.AsNumber();
        return op switch
        {
            "+" => ConsoleEvalValue.FromNumber(a + b),
            "-" => ConsoleEvalValue.FromNumber(a - b),
            "*" => ConsoleEvalValue.FromNumber(a * b),
            "/" => ConsoleEvalValue.FromNumber(Math.Abs(b) < 1e-12 ? 0.0 : a / b),
            "%" => ConsoleEvalValue.FromNumber(Math.Abs(b) < 1e-12 ? 0.0 : a % b),
            "==" => ConsoleEvalValue.FromNumber(Math.Abs(a - b) < 1e-9 ? 1.0 : 0.0),
            "!=" => ConsoleEvalValue.FromNumber(Math.Abs(a - b) >= 1e-9 ? 1.0 : 0.0),
            "<" => ConsoleEvalValue.FromNumber(a < b ? 1.0 : 0.0),
            "<=" => ConsoleEvalValue.FromNumber(a <= b ? 1.0 : 0.0),
            ">" => ConsoleEvalValue.FromNumber(a > b ? 1.0 : 0.0),
            ">=" => ConsoleEvalValue.FromNumber(a >= b ? 1.0 : 0.0),
            "&" => ConsoleEvalValue.FromNumber((long)a & (long)b),
            "|" => ConsoleEvalValue.FromNumber((long)a | (long)b),
            "^" => ConsoleEvalValue.FromNumber((long)a ^ (long)b),
            "&&" => ConsoleEvalValue.FromNumber((a != 0.0 && b != 0.0) ? 1.0 : 0.0),
            "||" => ConsoleEvalValue.FromNumber((a != 0.0 || b != 0.0) ? 1.0 : 0.0),
            "<<" => ConsoleEvalValue.FromNumber((long)a << Math.Clamp((int)b, 0, 62)),
            ">>" => ConsoleEvalValue.FromNumber((long)a >> Math.Clamp((int)b, 0, 62)),
            "min" => ConsoleEvalValue.FromNumber(Math.Min(a, b)),
            "max" => ConsoleEvalValue.FromNumber(Math.Max(a, b)),
            _ => ConsoleEvalValue.FromNumber(0.0)
        };
    }
}
