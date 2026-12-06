using System;
using System.Collections.Generic;
using System.Globalization;
using Helion.Resources.Definitions.ZDoom;
using Helion.ZScript.Runtime;

namespace Helion.World.Entities.Definition.States
{
    public class FrameArgs
    {
        private enum ArgType
        {
            Undefined,
            Int,
            Double,
            String
        }

        public static readonly FrameArgs Default = new();

        public readonly IList<object> Values;
        private readonly ArgType[] m_types;

        public FrameArgs()
        {
            Values = Array.Empty<object>();
            m_types = Array.Empty<ArgType>();
        }

        public FrameArgs(IList<object> args)
        {
            Values = args;
            m_types = new ArgType[args.Count];

            for (int i = 0; i < args.Count; i++)
                m_types[i] = GetType(args[i]);
        }

        private static ArgType GetType(object obj)
        {
            if (obj is int)
                return ArgType.Int;
            if (obj is double)
                return ArgType.Double;
            if (obj is string)
                return ArgType.String;
            return ArgType.Undefined;
        }

        public int Count => Values.Count;

        public int GetInt(int index)
        {
            if ((uint)index >= (uint)Values.Count)
                return 0;
            return m_types[index] switch
            {
                ArgType.Int => (int)Values[index],
                ArgType.Double => (int)(double)Values[index],
                ArgType.String => (int)EvaluateExpression((string)Values[index], null),
                _ => 0
            };
        }

        public double GetDouble(int index)
        {
            if ((uint)index >= (uint)Values.Count)
                return 0;
            return m_types[index] switch
            {
                ArgType.Int => (int)Values[index],
                ArgType.Double => (double)Values[index],
                ArgType.String => EvaluateExpression((string)Values[index], null),
                _ => 0
            };
        }

        public string GetString(int index, string defaultValue = "")
        {
            if ((uint)index >= (uint)Values.Count)
                return defaultValue;
            if (m_types[index] == ArgType.String)
                return (string)Values[index];
            return Values[index]?.ToString() ?? defaultValue;
        }

        public int EvalInt(int index, Entity? entity, int defaultValue = 0)
        {
            if ((uint)index >= (uint)Values.Count)
                return defaultValue;
            return m_types[index] switch
            {
                ArgType.Int => (int)Values[index],
                ArgType.Double => (int)(double)Values[index],
                ArgType.String => string.IsNullOrWhiteSpace((string)Values[index])
                    ? defaultValue
                    : (int)EvaluateExpression((string)Values[index], entity),
                _ => defaultValue
            };
        }

        public double EvalDouble(int index, Entity? entity, double defaultValue = 0.0)
        {
            if ((uint)index >= (uint)Values.Count)
                return defaultValue;
            return m_types[index] switch
            {
                ArgType.Int => (int)Values[index],
                ArgType.Double => (double)Values[index],
                ArgType.String => string.IsNullOrWhiteSpace((string)Values[index])
                    ? defaultValue
                    : EvaluateExpression((string)Values[index], entity),
                _ => defaultValue
            };
        }

        public bool EvalBool(int index, Entity? entity, bool defaultValue = false)
        {
            if ((uint)index >= (uint)Values.Count)
                return defaultValue;
            return EvalDouble(index, entity, defaultValue ? 1.0 : 0.0) != 0.0;
        }

        public static double EvaluateExpression(string expr, Entity? entity)
        {
            if (string.IsNullOrWhiteSpace(expr))
                return 0.0;
            var parser = new DecorateExprEvaluator(expr, entity, null, null);
            return parser.ParseOr();
        }

        public static double EvaluateConstantExpression(string expr, IDictionary<string, double>? localConsts = null, IDictionary<string, double>? globalConsts = null)
        {
            if (string.IsNullOrWhiteSpace(expr))
                return 0.0;
            var parser = new DecorateExprEvaluator(expr, null, localConsts, globalConsts);
            return parser.ParseOr();
        }

        private ref struct DecorateExprEvaluator
        {
            private readonly ReadOnlySpan<char> m_s;
            private readonly Entity? m_entity;
            private readonly IDictionary<string, double>? m_localConsts;
            private readonly IDictionary<string, double>? m_globalConsts;
            private int m_pos;

            public DecorateExprEvaluator(string expr, Entity? entity, IDictionary<string, double>? localConsts, IDictionary<string, double>? globalConsts)
            {
                m_s = expr.AsSpan();
                m_entity = entity;
                m_localConsts = localConsts;
                m_globalConsts = globalConsts;
                m_pos = 0;
            }

            private void SkipWs()
            {
                while (m_pos < m_s.Length && char.IsWhiteSpace(m_s[m_pos]))
                    m_pos++;
            }

            private bool Match(string op)
            {
                SkipWs();
                if (m_pos + op.Length <= m_s.Length && m_s.Slice(m_pos, op.Length).SequenceEqual(op))
                {
                    m_pos += op.Length;
                    return true;
                }
                return false;
            }

            private bool PeekChar(char c)
            {
                SkipWs();
                return m_pos < m_s.Length && m_s[m_pos] == c;
            }

            private bool MatchSingle(char c, char notFollowedBy = '\0')
            {
                SkipWs();
                if (m_pos < m_s.Length && m_s[m_pos] == c)
                {
                    if (notFollowedBy != '\0' && m_pos + 1 < m_s.Length && m_s[m_pos + 1] == notFollowedBy)
                        return false;
                    m_pos++;
                    return true;
                }
                return false;
            }

            public double ParseOr()
            {
                double val = ParseAnd();
                while (Match("||"))
                {
                    double rhs = ParseAnd();
                    val = (val != 0.0 || rhs != 0.0) ? 1.0 : 0.0;
                }
                if (MatchSingle('?'))
                {
                    double t = ParseOr();
                    MatchSingle(':');
                    double f = ParseOr();
                    return val != 0.0 ? t : f;
                }
                return val;
            }

            private double ParseAnd()
            {
                double val = ParseBitOr();
                while (Match("&&"))
                {
                    double rhs = ParseBitOr();
                    val = (val != 0.0 && rhs != 0.0) ? 1.0 : 0.0;
                }
                return val;
            }

            private double ParseBitOr()
            {
                double val = ParseBitXor();
                while (MatchSingle('|', '|'))
                    val = (int)val | (int)ParseBitXor();
                return val;
            }

            private double ParseBitXor()
            {
                double val = ParseBitAnd();
                while (MatchSingle('^'))
                    val = (int)val ^ (int)ParseBitAnd();
                return val;
            }

            private double ParseBitAnd()
            {
                double val = ParseEquality();
                while (MatchSingle('&', '&'))
                    val = (int)val & (int)ParseEquality();
                return val;
            }

            private double ParseEquality()
            {
                double val = ParseRelational();
                while (true)
                {
                    if (Match("=="))
                        val = Math.Abs(val - ParseRelational()) < 1e-9 ? 1.0 : 0.0;
                    else if (Match("!="))
                        val = Math.Abs(val - ParseRelational()) >= 1e-9 ? 1.0 : 0.0;
                    else
                        break;
                }
                return val;
            }

            private double ParseRelational()
            {
                double val = ParseShift();
                while (true)
                {
                    if (Match("<=")) val = val <= ParseShift() ? 1.0 : 0.0;
                    else if (Match(">=")) val = val >= ParseShift() ? 1.0 : 0.0;
                    else if (MatchSingle('<', '<')) val = val < ParseShift() ? 1.0 : 0.0;
                    else if (MatchSingle('>', '>')) val = val > ParseShift() ? 1.0 : 0.0;
                    else break;
                }
                return val;
            }

            private double ParseShift()
            {
                double val = ParseAdd();
                while (true)
                {
                    if (Match("<<")) val = (int)val << (int)ParseAdd();
                    else if (Match(">>")) val = (int)val >> (int)ParseAdd();
                    else break;
                }
                return val;
            }

            private double ParseAdd()
            {
                double val = ParseMul();
                while (true)
                {
                    if (MatchSingle('+')) val += ParseMul();
                    else if (MatchSingle('-')) val -= ParseMul();
                    else break;
                }
                return val;
            }

            private double ParseMul()
            {
                double val = ParseUnary();
                while (true)
                {
                    if (MatchSingle('*')) val *= ParseUnary();
                    else if (MatchSingle('/'))
                    {
                        double d = ParseUnary();
                        val = Math.Abs(d) > 1e-12 ? val / d : 0.0;
                    }
                    else if (MatchSingle('%'))
                    {
                        double d = ParseUnary();
                        val = Math.Abs(d) > 1e-12 ? val % d : 0.0;
                    }
                    else break;
                }
                return val;
            }

            private double ParseUnary()
            {
                if (MatchSingle('-')) return -ParseUnary();
                if (MatchSingle('+')) return ParseUnary();
                if (MatchSingle('!', '=')) return ParseUnary() == 0.0 ? 1.0 : 0.0;
                if (MatchSingle('~')) return ~(int)ParseUnary();
                return ParsePrimary();
            }

            private double ParsePrimary()
            {
                SkipWs();
                if (m_pos >= m_s.Length)
                    return 0.0;

                if (MatchSingle('('))
                {
                    double val = ParseOr();
                    MatchSingle(')');
                    return val;
                }

                if (m_s[m_pos] == '"')
                {
                    _ = ReadQuotedString();
                    return 0.0;
                }

                if (char.IsDigit(m_s[m_pos]) || (m_s[m_pos] == '.' && m_pos + 1 < m_s.Length && char.IsDigit(m_s[m_pos + 1])))
                {
                    int start = m_pos;
                    if (m_pos + 1 < m_s.Length && m_s[m_pos] == '0' && (m_s[m_pos + 1] == 'x' || m_s[m_pos + 1] == 'X'))
                    {
                        m_pos += 2;
                        while (m_pos < m_s.Length && Uri.IsHexDigit(m_s[m_pos]))
                            m_pos++;
                        if (int.TryParse(m_s.Slice(start + 2, m_pos - start - 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int hx))
                            return hx;
                        return 0.0;
                    }
                    while (m_pos < m_s.Length && (char.IsDigit(m_s[m_pos]) || m_s[m_pos] == '.'))
                        m_pos++;
                    if (double.TryParse(m_s.Slice(start, m_pos - start), NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
                        return dv;
                    return 0.0;
                }

                if (char.IsLetter(m_s[m_pos]) || m_s[m_pos] == '_')
                {
                    int start = m_pos;
                    while (m_pos < m_s.Length && (char.IsLetterOrDigit(m_s[m_pos]) || m_s[m_pos] == '_'))
                        m_pos++;
                    string ident = m_s.Slice(start, m_pos - start).ToString();

                    SkipWs();
                    if (m_pos < m_s.Length && m_s[m_pos] == '[')
                    {
                        string upperIdent = ident.ToUpperInvariant();
                        // Named RNG tag: random[Tag](a, b) / frandom[Tag](a, b) / random2[Tag](...) / randompick[Tag](...)
                        if (upperIdent is "RANDOM" or "FRANDOM" or "RANDOM2" or "FRANDOM2" or "RANDOMPICK")
                        {
                            while (m_pos < m_s.Length && m_s[m_pos] != ']')
                                m_pos++;
                            if (m_pos < m_s.Length)
                                m_pos++;
                        }
                        else
                        {
                            // Array indexing: Args[0..4] or user_arr[i]
                            m_pos++; // consume '['
                            int idx = (int)ParseOr();
                            MatchSingle(']');
                            if (upperIdent == "ARGS")
                            {
                                if (m_entity == null)
                                    return 0.0;
                                return idx switch
                                {
                                    0 => m_entity.Args.Arg0,
                                    1 => m_entity.Args.Arg1,
                                    2 => m_entity.Args.Arg2,
                                    3 => m_entity.Args.Arg3,
                                    4 => m_entity.Args.Arg4,
                                    _ => 0.0
                                };
                            }
                            return m_entity?.GetUserArray(ident, idx) ?? 0.0;
                        }
                    }

                    if (PeekChar('('))
                        return EvalCall(ident);

                    return EvalIdentifier(ident);
                }

                m_pos++;
                return 0.0;
            }

            private string ReadQuotedString()
            {
                SkipWs();
                if (m_pos >= m_s.Length || m_s[m_pos] != '"')
                    return string.Empty;
                m_pos++;
                int start = m_pos;
                while (m_pos < m_s.Length && m_s[m_pos] != '"')
                    m_pos++;
                string res = m_s.Slice(start, m_pos - start).ToString();
                if (m_pos < m_s.Length && m_s[m_pos] == '"')
                    m_pos++;
                return res;
            }

            private string ReadStringOrIdent()
            {
                SkipWs();
                if (m_pos < m_s.Length && m_s[m_pos] == '"')
                    return ReadQuotedString();
                int start = m_pos;
                while (m_pos < m_s.Length && m_s[m_pos] != ',' && m_s[m_pos] != ')' && !char.IsWhiteSpace(m_s[m_pos]))
                    m_pos++;
                return m_s.Slice(start, m_pos - start).ToString();
            }

            private double EvalCall(string name)
            {
                MatchSingle('(');
                string upper = name.ToUpperInvariant();

                if (upper is "COUNTINV" or "CHECKINVENTORY")
                {
                    string item = ReadStringOrIdent();
                    while (m_pos < m_s.Length && !MatchSingle(')'))
                        m_pos++;
                    if (m_entity == null || string.IsNullOrEmpty(item))
                        return 0.0;
                    int count = m_entity.PlayerObj != null
                        ? m_entity.PlayerObj.Inventory.CheckInventory(item)
                        : m_entity.GetActorInventoryCount(item);
                    if (count == 0)
                        count = ZScriptWorldRuntime.CountScriptInventory(m_entity, item);
                    return count;
                }

                if (upper == "GETCVAR")
                {
                    string cvar = ReadStringOrIdent();
                    while (m_pos < m_s.Length && !MatchSingle(')'))
                        m_pos++;
                    return EvalCVar(m_entity, cvar);
                }

                if (upper is "CALLACS" or "ACS_NAMEDEXECUTEWITHRESULT")
                {
                    string scriptName = ReadStringOrIdent();
                    var acsArgs = new List<uint>(4);
                    while (m_pos < m_s.Length)
                    {
                        if (MatchSingle(')'))
                            break;
                        if (MatchSingle(','))
                            acsArgs.Add(unchecked((uint)(int)ParseOr()));
                        else
                        {
                            while (m_pos < m_s.Length && m_s[m_pos] != ')') m_pos++;
                            MatchSingle(')');
                            break;
                        }
                    }
                    if (m_entity == null || string.IsNullOrEmpty(scriptName))
                        return 0.0;
                    var threadInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(m_entity, null, true);
                    return m_entity.World.AcsExecutor.ScriptStartResult(scriptName, acsArgs.ToArray(), threadInfo);
                }

                if (upper == "ACS_EXECUTEWITHRESULT")
                {
                    int scriptNum = (int)ParseOr();
                    var acsArgs = new List<uint>(4);
                    while (m_pos < m_s.Length)
                    {
                        if (MatchSingle(')'))
                            break;
                        if (MatchSingle(','))
                            acsArgs.Add(unchecked((uint)(int)ParseOr()));
                        else
                        {
                            while (m_pos < m_s.Length && m_s[m_pos] != ')') m_pos++;
                            MatchSingle(')');
                            break;
                        }
                    }
                    if (m_entity == null)
                        return 0.0;
                    var threadInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(m_entity, null, true);
                    return m_entity.World.AcsExecutor.ScriptStartResult((uint)scriptNum, acsArgs.ToArray(), threadInfo);
                }

                if (upper == "CHECKCLASS")
                {
                    string className = ReadStringOrIdent();
                    int ptr = 0;
                    bool matchSuper = false;
                    if (MatchSingle(','))
                        ptr = (int)ParseOr();
                    if (MatchSingle(','))
                        matchSuper = ParseOr() != 0.0;
                    while (m_pos < m_s.Length && !MatchSingle(')'))
                        m_pos++;
                    var checkEnt = ResolveExprPointer(m_entity, ptr);
                    if (checkEnt == null || string.IsNullOrEmpty(className))
                        return 0.0;
                    return (matchSuper ? checkEnt.Definition.IsType(className) : checkEnt.Definition.Name.Equals(className, StringComparison.OrdinalIgnoreCase)) ? 1.0 : 0.0;
                }

                var callArgs = new List<double>(4);
                SkipWs();
                if (!MatchSingle(')'))
                {
                    while (m_pos < m_s.Length)
                    {
                        callArgs.Add(ParseOr());
                        if (MatchSingle(')'))
                            break;
                        if (!MatchSingle(','))
                        {
                            while (m_pos < m_s.Length && m_s[m_pos] != ')') m_pos++;
                            MatchSingle(')');
                            break;
                        }
                    }
                }

                var rng = m_entity?.World.Random ?? WorldStatic.Random;
                bool deterministicConst = m_entity == null || rng == null;
                return upper switch
                {
                    "RANDOM" when callArgs.Count >= 2 => deterministicConst
                        ? ((int)callArgs[0] + (int)callArgs[1]) / 2
                        : EvalRandomInt(rng!, (int)callArgs[0], (int)callArgs[1]),
                    "RANDOM" when callArgs.Count == 1 => deterministicConst
                        ? (int)callArgs[0] / 2
                        : EvalRandomInt(rng!, 0, (int)callArgs[0]),
                    "RANDOM" => deterministicConst ? 128 : rng!.NextByte(),
                    "RANDOM2" when callArgs.Count >= 1 => deterministicConst
                        ? 0
                        : (rng!.NextByte() & (int)callArgs[0]) - (rng!.NextByte() & (int)callArgs[0]),
                    "RANDOM2" => deterministicConst ? 0 : rng!.NextByte() - rng!.NextByte(),
                    "FRANDOM" when callArgs.Count >= 2 => deterministicConst
                        ? (callArgs[0] + callArgs[1]) * 0.5
                        : callArgs[0] + (rng!.NextByte() / 255.0) * (callArgs[1] - callArgs[0]),
                    "FRANDOM" when callArgs.Count == 1 => deterministicConst
                        ? callArgs[0] * 0.5
                        : (rng!.NextByte() / 255.0) * callArgs[0],
                    "FRANDOM2" when callArgs.Count >= 1 => deterministicConst
                        ? 0.0
                        : ((rng!.NextByte() - rng!.NextByte()) / 255.0) * callArgs[0],
                    "RANDOMPICK" when callArgs.Count >= 1 => deterministicConst
                        ? callArgs[0]
                        : callArgs[rng!.NextByte() % callArgs.Count],
                    "COS" when callArgs.Count >= 1 => Math.Cos(callArgs[0] * Math.PI / 180.0),
                    "SIN" when callArgs.Count >= 1 => Math.Sin(callArgs[0] * Math.PI / 180.0),
                    "TAN" when callArgs.Count >= 1 => Math.Tan(callArgs[0] * Math.PI / 180.0),
                    "ASIN" when callArgs.Count >= 1 => Math.Asin(Math.Clamp(callArgs[0], -1.0, 1.0)) * 180.0 / Math.PI,
                    "ACOS" when callArgs.Count >= 1 => Math.Acos(Math.Clamp(callArgs[0], -1.0, 1.0)) * 180.0 / Math.PI,
                    "ATAN" when callArgs.Count >= 1 => Math.Atan(callArgs[0]) * 180.0 / Math.PI,
                    "ATAN2" when callArgs.Count >= 2 => Math.Atan2(callArgs[0], callArgs[1]) * 180.0 / Math.PI,
                    "ABS" when callArgs.Count >= 1 => Math.Abs(callArgs[0]),
                    "SQRT" when callArgs.Count >= 1 => Math.Sqrt(Math.Max(0.0, callArgs[0])),
                    "CEIL" when callArgs.Count >= 1 => Math.Ceiling(callArgs[0]),
                    "FLOOR" when callArgs.Count >= 1 => Math.Floor(callArgs[0]),
                    "ROUND" when callArgs.Count >= 1 => Math.Round(callArgs[0]),
                    "EXP" when callArgs.Count >= 1 => Math.Exp(callArgs[0]),
                    "LOG" when callArgs.Count >= 1 => callArgs[0] > 0 ? Math.Log(callArgs[0]) : 0.0,
                    "MIN" when callArgs.Count >= 2 => Math.Min(callArgs[0], callArgs[1]),
                    "MAX" when callArgs.Count >= 2 => Math.Max(callArgs[0], callArgs[1]),
                    "CLAMP" when callArgs.Count >= 3 => Math.Clamp(callArgs[0], callArgs[1], callArgs[2]),
                    "GETSPAWNHEALTH" => m_entity != null
                        ? (m_entity.ScriptSpawnHealthOverride > 0 ? m_entity.ScriptSpawnHealthOverride : m_entity.Definition.Properties.Health)
                        : 100,
                    "GETCROUCHFACTOR" => m_entity?.PlayerObj is { } p && p.Definition.Properties.Player.ViewHeight > 0
                        ? Math.Clamp(p.ViewHeight / p.Definition.Properties.Player.ViewHeight, 0.25, 1.0)
                        : 1.0,
                    "ISPOINTEREQUAL" when callArgs.Count >= 2 =>
                        ReferenceEquals(ResolveExprPointer(m_entity, (int)callArgs[0]), ResolveExprPointer(m_entity, (int)callArgs[1])) ? 1.0 : 0.0,
                    "GETDISTANCE" when callArgs.Count >= 2 => EvalGetDistance(m_entity, callArgs[0] != 0, (int)callArgs[1]),
                    "GETANGLE" when callArgs.Count >= 2 => EvalGetAngle(m_entity, (int)callArgs[0], (int)callArgs[1]),
                    "GETZAT" => EvalGetZAt(m_entity, callArgs),
                    _ => 0.0
                };
            }

            private static Entity? ResolveExprPointer(Entity? entity, int ptr)
            {
                if (entity == null) return null;
                return ptr switch
                {
                    0 => entity,
                    1 => null,
                    2 => entity.Target(),
                    4 => entity.Master(),
                    8 => entity.Tracer(),
                    64 => entity.World.Player,
                    _ => entity
                };
            }

            private static double EvalGetDistance(Entity? entity, bool check2d, int ptr)
            {
                var other = ResolveExprPointer(entity, ptr);
                if (entity == null || other == null)
                    return 0.0;
                return check2d ? entity.Position.XY.Distance(other.Position.XY) : entity.Position.Distance(other.Position);
            }

            private static double EvalGetAngle(Entity? entity, int flags, int ptr)
            {
                var other = ResolveExprPointer(entity, ptr);
                if (entity == null || other == null)
                    return 0.0;
                double ang = Math.Atan2(other.Position.Y - entity.Position.Y, other.Position.X - entity.Position.X) * 180.0 / Math.PI;
                if ((flags & 1) == 0) // relative unless GAF_STATIC (1)
                {
                    ang -= entity.AngleRadians * 180.0 / Math.PI;
                    while (ang > 180.0) ang -= 360.0;
                    while (ang < -180.0) ang += 360.0;
                }
                return ang;
            }

            private static double EvalGetZAt(Entity? entity, List<double> args)
            {
                if (entity == null) return 0.0;
                double px = args.Count > 0 ? args[0] : 0.0;
                double py = args.Count > 1 ? args[1] : 0.0;
                double ang = args.Count > 2 ? args[2] * Math.PI / 180.0 : 0.0;
                int flags = args.Count > 3 ? (int)args[3] : 0;
                double wx, wy;
                if ((flags & 4) != 0) // GZF_ABSOLUTEPOS
                {
                    wx = px;
                    wy = py;
                }
                else
                {
                    double a = (flags & 2) != 0 ? ang : entity.AngleRadians + ang;
                    wx = entity.Position.X + Math.Cos(a) * px + Math.Sin(a) * py;
                    wy = entity.Position.Y + Math.Sin(a) * px - Math.Cos(a) * py;
                }
                var sector = entity.World.ToSubsector(wx, wy).Sector;
                return (flags & 1) != 0
                    ? sector.ToCeilingZ(new Helion.Geometry.Vectors.Vec2D(wx, wy))
                    : sector.ToFloorZ(new Helion.Geometry.Vectors.Vec2D(wx, wy));
            }

            private static int EvalRandomInt(Helion.Util.RandomGenerators.IRandom rng, int lo, int hi)
            {
                if (lo > hi) (lo, hi) = (hi, lo);
                int span = hi - lo + 1;
                return span <= 1 ? lo : lo + (rng.NextByte() % span);
            }

            private static double EvalCVar(Entity? entity, string name)
            {
                if (entity == null || string.IsNullOrEmpty(name))
                    return 0.0;
                var rt = entity.World.ZScriptRuntime;
                if (rt != null && rt.GetCVar(name) is { } cv)
                    return cv.Type == CVarInfoType.Float ? cv.FloatValue : cv.IntValue;
                if (entity.World.ArchiveCollection.Definitions.CVarInfo.Entries.TryGetValue(name, out var def))
                {
                    string val = WorldBase.ResolveCVarInfoValue(entity.World, def);
                    if (def.Type == CVarInfoType.Bool)
                        return val.Equals("true", StringComparison.OrdinalIgnoreCase) || val == "1" ? 1.0 : 0.0;
                    if (double.TryParse(val, NumberStyles.Float, CultureInfo.InvariantCulture, out double d))
                        return d;
                }
                return 0.0;
            }

            private double EvalIdentifier(string ident)
            {
                if (m_localConsts != null && m_localConsts.TryGetValue(ident, out double lc))
                    return lc;
                if (m_entity != null)
                {
                    if (m_entity.ScriptUserVars != null && m_entity.ScriptUserVars.TryGetValue(ident, out double uv))
                        return uv;
                    if (m_entity.Definition.DecorateConstants != null && m_entity.Definition.DecorateConstants.TryGetValue(ident, out double dc))
                        return dc;
                }
                if (m_globalConsts != null && m_globalConsts.TryGetValue(ident, out double gc))
                    return gc;
                if (m_entity != null &&
                    m_entity.World.ArchiveCollection.Definitions.Decorate.GlobalConstants.TryGetValue(ident, out double dgc))
                {
                    // Note: Constants.txt defines RGF_SILENT=1 & RGF_GIVESELF=1; prefer exact built-in switch for
                    // standard actor fields first only when ident isn't an actor variable.
                    string u = ident.ToUpperInvariant();
                    if (u is not ("HEALTH" or "PITCH" or "ANGLE" or "X" or "Y" or "Z" or "MASS" or "RADIUS" or "HEIGHT" or "ALPHA" or "TID" or "SPECIAL" or "SPEED" or "DAMAGE" or "REACTIONTIME" or "MELEERANGE" or "SCALEX" or "SCALEY"))
                        return dgc;
                }

                return ident.ToUpperInvariant() switch
                {
                    "TRUE" => 1.0,
                    "FALSE" => 0.0,
                    "HEALTH" => m_entity?.Health ?? 0,
                    "GETSPAWNHEALTH" => m_entity != null
                        ? (m_entity.ScriptSpawnHealthOverride > 0 ? m_entity.ScriptSpawnHealthOverride : m_entity.Definition.Properties.Health)
                        : 100,
                    "PITCH" => -(m_entity?.PitchRadians ?? 0.0) * 180.0 / Math.PI,
                    "ANGLE" => (m_entity?.AngleRadians ?? 0.0) * 180.0 / Math.PI,
                    "X" => m_entity?.Position.X ?? 0.0,
                    "Y" => m_entity?.Position.Y ?? 0.0,
                    "Z" => m_entity?.Position.Z ?? 0.0,
                    "FLOORZ" => m_entity?.HighestFloorZ ?? 0.0,
                    "CEILINGZ" => m_entity?.LowestCeilingZ ?? 0.0,
                    "WATERLEVEL" => m_entity != null ? (int)m_entity.WaterSubmersionLevel : 0,
                    "MASS" => m_entity?.Properties.Mass ?? 100,
                    "RADIUS" => m_entity?.Radius ?? 0.0,
                    "HEIGHT" => m_entity?.Height ?? 0.0,
                    "ALPHA" => m_entity?.Alpha ?? 1.0,
                    "SCALEX" => m_entity?.Scale.X ?? 1.0,
                    "SCALEY" => m_entity?.Scale.Y ?? 1.0,
                    "TID" => m_entity?.ThingId ?? 0,
                    "SPECIAL" => m_entity != null ? (int)m_entity.Special : 0,
                    "REACTIONTIME" => m_entity?.ReactionTime ?? 0,
                    "SPEED" => m_entity?.ScriptSpeedOverride ?? m_entity?.Properties.MonsterMovementSpeed ?? 0.0,
                    "DAMAGE" => m_entity?.Properties.Damage.Value ?? 0,
                    "MELEERANGE" => m_entity?.Properties.MeleeRange ?? 44,
                    "VELX" or "MOMX" => m_entity?.Velocity.X ?? 0.0,
                    "VELY" or "MOMY" => m_entity?.Velocity.Y ?? 0.0,
                    "VELZ" or "MOMZ" => m_entity?.Velocity.Z ?? 0.0,
                    // AAPTR pointer selectors
                    "AAPTR_DEFAULT" => 0,
                    "AAPTR_NULL" => 1,
                    "AAPTR_TARGET" => 2,
                    "AAPTR_MASTER" => 4,
                    "AAPTR_TRACER" => 8,
                    "AAPTR_PLAYER_GETTARGET" => 16,
                    "AAPTR_PLAYER_GETCONVERSATION" => 32,
                    "AAPTR_PLAYER1" => 64,
                    "AAPTR_PLAYER2" => 128,
                    "AAPTR_PLAYER3" => 256,
                    "AAPTR_PLAYER4" => 512,
                    "AAPTR_PLAYER5" => 1024,
                    "AAPTR_PLAYER6" => 2048,
                    "AAPTR_PLAYER7" => 4096,
                    "AAPTR_PLAYER8" => 8192,
                    "AAPTR_FRIENDPLAYER" => 16384,
                    "AAPTR_GETLINETARGET" => 32768,
                    // A_RadiusThrust flags
                    "RTF_AFFECTSOURCE" => 1,
                    "RTF_NOIMPACTDAMAGE" => 2,
                    "RTF_NOTMISSILE" => 4,
                    "RTF_THRUSTZ" => 8,
                    // A_ChangeVelocity flags
                    "CVF_RELATIVE" => 1,
                    "CVF_REPLACE" => 2,
                    // A_SeekerMissile flags
                    "SMF_LOOK" => 1,
                    "SMF_PRECISE" => 2,
                    "SMF_CURSPEED" => 4,
                    // A_RadiusGive flags (exact ZDoom / Constants.txt values)
                    "RGF_GIVESELF" => 1,
                    "RGF_PLAYERS" => 2,
                    "RGF_MONSTERS" => 4,
                    "RGF_OBJECTS" => 8,
                    "RGF_VOODOO" => 16,
                    "RGF_CORPSES" => 32,
                    "RGF_NOTARGET" => 64,
                    "RGF_NOTRACER" => 128,
                    "RGF_NOMASTER" => 256,
                    "RGF_CUBE" => 512,
                    "RGF_NOSIGHT" => 1024,
                    "RGF_MISSILES" => 2048,
                    "RGF_INCLUSIVE" => 4096,
                    "RGF_ITEMS" => 8192,
                    // A_CheckProximity flags
                    "CPXF_ANCESTOR" => 8,
                    "CPXF_DEADONLY" => 16,
                    "CPXF_EXACT" => 32,
                    "CPXF_LESSOREQUAL" => 64,
                    "CPXF_NOZ" => 256,
                    "CPXF_CHECKSIGHT" => 512,
                    "CPXF_SETTARGET" => 1024,
                    "CPXF_SETMASTER" => 2048,
                    "CPXF_SETTRACER" => 4096,
                    // RenderStyle constants
                    "STYLE_NONE" => 0,
                    "STYLE_NORMAL" => 1,
                    "STYLE_FUZZY" => 2,
                    "STYLE_SOULTRANS" => 3,
                    "STYLE_OPTFUZZY" => 4,
                    "STYLE_STENCIL" => 5,
                    "STYLE_TRANSLUCENT" => 64,
                    "STYLE_ADD" => 65,
                    "STYLE_SHADED" => 66,
                    // A_SetPitch/Angle/Roll & A_QuakeEx flags
                    "SPF_FORCECLAMP" => 1,
                    "SPF_INTERPOLATE" => 2,
                    "QF_RELATIVE" => 1,
                    "QF_SCALEDOWN" => 2,
                    "QF_SCALEUP" => 4,
                    "QF_MAX" => 8,
                    "QF_FULLINTENSITY" => 16,
                    "QF_WAVE" => 32,
                    // A_Warp flags
                    "WARPF_ABSOLUTEOFFSET" => 1,
                    "WARPF_ABSOLUTEANGLE" => 2,
                    "WARPF_USECALLERANGLE" => 4,
                    "WARPF_NOCHECKPOSITION" => 8,
                    "WARPF_INTERPOLATE" => 16,
                    "WARPF_WARPINTERPOLATION" => 32,
                    "WARPF_COPYINTERPOLATION" => 64,
                    "WARPF_STOP" => 128,
                    "WARPF_TOFLOOR" => 256,
                    "WARPF_TESTONLY" => 512,
                    "WARPF_ABSOLUTEPOSITION" => 1024,
                    "WARPF_BOB" => 2048,
                    "WARPF_MOVEPTR" => 4096,
                    "WARPF_USEPTR" => 8192,
                    "WARPF_COPYVELOCITY" => 16384,
                    "WARPF_COPYPITCH" => 32768,
                    // A_FireBullets flags
                    "FBF_USEAMMO" => 1,
                    "FBF_NORANDOM" => 2,
                    "FBF_EXPLICITANGLE" => 4,
                    "FBF_NOPITCH" => 8,
                    "FBF_NOFLASH" => 16,
                    "FBF_NORANDOMPUFFZ" => 32,
                    // A_CustomBulletAttack flags
                    "CBAF_AIMFACING" => 1,
                    "CBAF_NORANDOM" => 2,
                    "CBAF_EXPLICITANGLE" => 4,
                    "CBAF_NOPITCH" => 8,
                    "CBAF_NORANDOMPUFFZ" => 16,
                    // A_CustomMissile flags (exact ZDoom / Constants.txt values)
                    "CMF_AIMOFFSET" => 1,
                    "CMF_AIMDIRECTION" => 2,
                    "CMF_TRACKOWNER" => 4,
                    "CMF_CHECKTARGETDEAD" => 8,
                    "CMF_ABSOLUTEPITCH" => 16,
                    "CMF_OFFSETPITCH" => 32,
                    "CMF_SAVEPITCH" => 64,
                    "CMF_ABSOLUTEANGLE" => 128,
                    // A_FireProjectile flags
                    "FPF_AIMATANGLE" => 1,
                    "FPF_TRANSFERTRANSLATION" => 2,
                    "FPF_NOAUTOAIM" => 4,
                    // A_CustomPunch flags
                    "CPF_USEAMMO" => 1,
                    "CPF_DAGGER" => 2,
                    "CPF_PULLIN" => 4,
                    "CPF_NORANDOMPUFFZ" => 8,
                    "CPF_NOTURN" => 16,
                    // A_RailAttack flags
                    "RGF_SILENT" => 1,
                    "RGF_NOPIERCING" => 2,
                    "RGF_EXPLICITANGLE" => 4,
                    "RGF_FULLBRIGHT" => 8,
                    "RGF_CENTERZ" => 16,
                    "RGF_NORANDOMPUFFZ" => 32,
                    // A_SpawnItemEx flags (exact ZDoom / Constants.txt values)
                    "SXF_TRANSFERTRANSLATION" => 1,
                    "SXF_ABSOLUTEPOSITION" => 2,
                    "SXF_ABSOLUTEANGLE" => 4,
                    "SXF_ABSOLUTEVELOCITY" or "SXF_ABSOLUTEMOMENTUM" => 8,
                    "SXF_SETMASTER" => 16,
                    "SXF_NOCHECKPOSITION" => 32,
                    "SXF_TELEFRAG" => 64,
                    "SXF_CLIENTSIDE" => 128,
                    "SXF_TRANSFERAMBUSHFLAG" => 256,
                    "SXF_TRANSFERPITCH" => 512,
                    "SXF_TRANSFERPOINTERS" => 1024,
                    "SXF_USEBLOODCOLOR" => 2048,
                    "SXF_CLEARCALLERTID" => 4096,
                    "SXF_MULTIPLYSPEED" => 8192,
                    "SXF_TRANSFERSCALE" => 16384,
                    "SXF_TRANSFERSPECIAL" => 32768,
                    "SXF_CLEARCALLERSPECIAL" => 65536,
                    "SXF_TRANSFERSTENCILCOL" => 131072,
                    "SXF_TRANSFERALPHA" => 262144,
                    "SXF_SETTARGET" => 524288,
                    "SXF_SETTRACER" => 1048576,
                    "SXF_NOPOINTERS" => 2097152,
                    "SXF_TRANSFERROLL" => 4194304,
                    "SXF_ISTARGET" => 8388608,
                    "SXF_ISMASTER" => 16777216,
                    "SXF_ISTRACER" => 33554432,
                    "SXF_ORIGINATOR" => 67108864,
                    "TIF_NOTAKEINFINITE" => 1,
                    // A_JumpIfTargetInLOS flags
                    "JLOSF_PROJECTILE" => 1,
                    "JLOSF_NOSIGHT" => 2,
                    "JLOSF_CLOSENOFOV" => 4,
                    "JLOSF_CLOSENOSIGHT" => 8,
                    "JLOSF_CLOSENOJUMP" => 16,
                    "JLOSF_DEADNOJUMP" => 32,
                    "JLOSF_CHECKMASTER" => 64,
                    "JLOSF_TARGETLOS" => 128,
                    "JLOSF_FLIPFOV" => 256,
                    "JLOSF_ALLYNOJUMP" => 512,
                    "JLOSF_COMBATANTONLY" => 1024,
                    "JLOSF_NOAUTOAIM" => 2048,
                    // A_Chase flags
                    "CHF_FASTCHASE" => 1,
                    "CHF_NOPLAYACTIVE" => 2,
                    "CHF_NIGHTMAREFAST" => 4,
                    "CHF_RESURRECT" => 8,
                    "CHF_DONTMOVE" => 16,
                    "CHF_NORANDOMTURN" => 32,
                    "CHF_NODIRECTIONTURN" => 64,
                    "CHF_NOPOSTATTACKTURN" => 128,
                    // A_LookEx flags
                    "LOF_NOSIGHTCHECK" => 1,
                    "LOF_NOSOUNDCHECK" => 2,
                    "LOF_DONTCHASEGOAL" => 4,
                    "LOF_NOSEESOUND" => 8,
                    "LOF_FULLVOLSEESOUND" => 16,
                    "LOF_NOJUMP" => 32,
                    // Pointer flags
                    "PTROP_UNSAFETARGET" => 1,
                    "PTROP_UNSAFEMASTER" => 2,
                    "PTROP_NOSAFEGUARDS" => 3,
                    // Sound channels & attenuation
                    "CHAN_AUTO" => 0,
                    "CHAN_WEAPON" => 1,
                    "CHAN_VOICE" => 2,
                    "CHAN_ITEM" => 3,
                    "CHAN_BODY" => 4,
                    "CHAN_5" => 5,
                    "CHAN_6" => 6,
                    "CHAN_7" => 7,
                    "CHAN_LISTENERZ" => 8,
                    "CHAN_MAYBE_LOCAL" => 16,
                    "CHAN_UI" => 32,
                    "CHAN_NOPAUSE" => 64,
                    "CHAN_LOOP" => 4096,
                    "CHAN_OVERLAP" => 8192,
                    "CHAN_NOSTOP" => 16384,
                    "CHANF_LOOP" => 256,
                    "CHANF_OVERLAP" => 512,
                    "CHANF_LOCAL" => 1024,
                    "CHANF_UI" => 2048,
                    "CHANF_NOSTOP" => 16384,
                    "CHANF_LOOPING" => 256 | 16384,
                    "ATTN_NONE" => 0,
                    "ATTN_NORM" => 1,
                    "ATTN_IDLE" => 1.001,
                    "ATTN_STATIC" => 3,
                    // Weapon flags
                    "WRF_NOBOB" => 1,
                    "WRF_NOSWITCH" => 2,
                    "WRF_NOPRIMARY" => 4,
                    "WRF_NOSECONDARY" => 8,
                    "WRF_NOFIRE" => 12,
                    "WRF_ALLOWRELOAD" => 16,
                    "WRF_ALLOWZOOM" => 32,
                    "WRF_DISABLESWITCH" => 64,
                    "WRF_ALLOWUSER1" => 128,
                    "WRF_ALLOWUSER2" => 256,
                    "WRF_ALLOWUSER3" => 512,
                    "WRF_ALLOWUSER4" => 1024,
                    "WOF_KEEPX" => 1,
                    "WOF_KEEPY" => 2,
                    "WOF_ADD" => 4,
                    "WOF_INTERPOLATE" => 8,
                    "SWF_SELECTPRIORITY" => 1,
                    "ZOOM_INSTANT" => 1,
                    "ZOOM_NOSCALETURNING" => 2,
                    "FTF_REMOVE" => 1,
                    "FTF_CLAMP" => 2,
                    // A_Explode flags
                    "XF_HURTSOURCE" => 1,
                    "XF_NOTMISSILE" => 4,
                    "XF_EXPLICITDAMAGETYPE" => 8,
                    "XF_NOSPLASH" => 16,
                    "XF_THRUSTZ" => 32,
                    "XF_THRUSTLESS" => 64,
                    "XF_NOALLIES" => 128,
                    "XF_CIRCULAR" => 256,
                    "XF_CIRCULARTHRUST" => 512,
                    _ => 0.0
                };
            }
        }
    }
}
