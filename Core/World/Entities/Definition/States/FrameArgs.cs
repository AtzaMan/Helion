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
        private Func<Entity?, double>?[]? m_compiledExprs;
        private Composer.EntityDefinitionComposer? m_cachedDefComposer;
        private int m_cachedDefArgIndex = -1;
        private EntityDefinition? m_cachedDef;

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

        private double EvalCompiledString(int index, Entity? entity, double defaultValue)
        {
            string expr = (string)Values[index];
            if (string.IsNullOrWhiteSpace(expr))
                return defaultValue;

            var cache = m_compiledExprs;
            if (cache == null)
            {
                cache = new Func<Entity?, double>?[Values.Count];
                m_compiledExprs = cache;
            }

            var fn = cache[index];
            if (fn == null)
            {
                fn = CompileExpression(expr);
                cache[index] = fn;
            }

            return fn(entity);
        }

        public int GetInt(int index)
        {
            if ((uint)index >= (uint)Values.Count)
                return 0;
            return m_types[index] switch
            {
                ArgType.Int => (int)Values[index],
                ArgType.Double => (int)(double)Values[index],
                ArgType.String => (int)EvalCompiledString(index, null, 0.0),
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
                ArgType.String => EvalCompiledString(index, null, 0.0),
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

        public EntityDefinition? GetCachedEntityDefinition(int index, Composer.EntityDefinitionComposer composer)
        {
            if (ReferenceEquals(m_cachedDefComposer, composer) && m_cachedDefArgIndex == index)
                return m_cachedDef;

            string type = GetString(index);
            var def = composer.GetByName(type);
            m_cachedDefComposer = composer;
            m_cachedDefArgIndex = index;
            m_cachedDef = def;
            return def;
        }

        public int EvalInt(int index, Entity? entity, int defaultValue = 0)
        {
            if ((uint)index >= (uint)Values.Count)
                return defaultValue;
            return m_types[index] switch
            {
                ArgType.Int => (int)Values[index],
                ArgType.Double => (int)(double)Values[index],
                ArgType.String => (int)EvalCompiledString(index, entity, defaultValue),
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
                ArgType.String => EvalCompiledString(index, entity, defaultValue),
                _ => defaultValue
            };
        }

        public bool EvalBool(int index, Entity? entity, bool defaultValue = false)
        {
            if ((uint)index >= (uint)Values.Count)
                return defaultValue;
            return EvalDouble(index, entity, defaultValue ? 1.0 : 0.0) != 0.0;
        }

        public static Func<Entity?, double> CompileExpression(string expr)
        {
            if (string.IsNullOrWhiteSpace(expr))
                return static _ => 0.0;
            var compiler = new DecorateExprCompiler(expr);
            var node = compiler.ParseOr();
            if (node.IsConst)
            {
                double v = node.ConstVal;
                return _ => v;
            }
            return node.Eval!;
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

        private enum ActorFieldKind : byte
        {
            None = 0,
            Health,
            GetSpawnHealth,
            Pitch,
            Angle,
            X,
            Y,
            Z,
            FloorZ,
            CeilingZ,
            WaterLevel,
            Mass,
            Radius,
            Height,
            Alpha,
            ScaleX,
            ScaleY,
            Tid,
            Special,
            ReactionTime,
            Speed,
            Damage,
            MeleeRange,
            VelX,
            VelY,
            VelZ,
        }

        private readonly struct CompiledExpr
        {
            public readonly bool IsConst;
            public readonly double ConstVal;
            public readonly Func<Entity?, double>? Eval;

            public CompiledExpr(double constVal)
            {
                IsConst = true;
                ConstVal = constVal;
                Eval = null;
            }

            public CompiledExpr(Func<Entity?, double> eval)
            {
                IsConst = false;
                ConstVal = 0.0;
                Eval = eval;
            }

            public Func<Entity?, double> ToFunc()
            {
                if (!IsConst)
                    return Eval!;
                double v = ConstVal;
                return _ => v;
            }
        }

        private static double EvalActorField(Entity? entity, ActorFieldKind kind)
        {
            if (entity == null)
            {
                return kind switch
                {
                    ActorFieldKind.GetSpawnHealth => 100,
                    ActorFieldKind.Mass => 100,
                    ActorFieldKind.Alpha => 1.0,
                    ActorFieldKind.ScaleX => 1.0,
                    ActorFieldKind.ScaleY => 1.0,
                    ActorFieldKind.MeleeRange => 44,
                    _ => 0.0
                };
            }

            return kind switch
            {
                ActorFieldKind.Health => entity.Health,
                ActorFieldKind.GetSpawnHealth => entity.ScriptSpawnHealthOverride > 0 ? entity.ScriptSpawnHealthOverride : entity.Definition.Properties.Health,
                ActorFieldKind.Pitch => -entity.PitchRadians * (180.0 / Math.PI),
                ActorFieldKind.Angle => entity.AngleRadians * (180.0 / Math.PI),
                ActorFieldKind.X => entity.Position.X,
                ActorFieldKind.Y => entity.Position.Y,
                ActorFieldKind.Z => entity.Position.Z,
                ActorFieldKind.FloorZ => entity.HighestFloorZ,
                ActorFieldKind.CeilingZ => entity.LowestCeilingZ,
                ActorFieldKind.WaterLevel => (int)entity.WaterSubmersionLevel,
                ActorFieldKind.Mass => entity.Properties.Mass,
                ActorFieldKind.Radius => entity.Radius,
                ActorFieldKind.Height => entity.Height,
                ActorFieldKind.Alpha => entity.Alpha,
                ActorFieldKind.ScaleX => entity.Scale.X,
                ActorFieldKind.ScaleY => entity.Scale.Y,
                ActorFieldKind.Tid => entity.ThingId,
                ActorFieldKind.Special => (int)entity.Special,
                ActorFieldKind.ReactionTime => entity.ReactionTime,
                ActorFieldKind.Speed => entity.ScriptSpeedOverride ?? entity.Properties.MonsterMovementSpeed,
                ActorFieldKind.Damage => entity.Properties.Damage.Value,
                ActorFieldKind.MeleeRange => entity.Properties.MeleeRange,
                ActorFieldKind.VelX => entity.Velocity.X,
                ActorFieldKind.VelY => entity.Velocity.Y,
                ActorFieldKind.VelZ => entity.Velocity.Z,
                _ => 0.0
            };
        }

        private static bool TryGetStandardActorField(string upper, out ActorFieldKind kind, out bool isStandardOverrideGuard)
        {
            isStandardOverrideGuard = upper is "HEALTH" or "PITCH" or "ANGLE" or "X" or "Y" or "Z" or "MASS" or "RADIUS" or "HEIGHT"
                or "ALPHA" or "TID" or "SPECIAL" or "SPEED" or "DAMAGE" or "REACTIONTIME" or "MELEERANGE" or "SCALEX" or "SCALEY";
            kind = upper switch
            {
                "HEALTH" => ActorFieldKind.Health,
                "GETSPAWNHEALTH" => ActorFieldKind.GetSpawnHealth,
                "PITCH" => ActorFieldKind.Pitch,
                "ANGLE" => ActorFieldKind.Angle,
                "X" => ActorFieldKind.X,
                "Y" => ActorFieldKind.Y,
                "Z" => ActorFieldKind.Z,
                "FLOORZ" => ActorFieldKind.FloorZ,
                "CEILINGZ" => ActorFieldKind.CeilingZ,
                "WATERLEVEL" => ActorFieldKind.WaterLevel,
                "MASS" => ActorFieldKind.Mass,
                "RADIUS" => ActorFieldKind.Radius,
                "HEIGHT" => ActorFieldKind.Height,
                "ALPHA" => ActorFieldKind.Alpha,
                "SCALEX" => ActorFieldKind.ScaleX,
                "SCALEY" => ActorFieldKind.ScaleY,
                "TID" => ActorFieldKind.Tid,
                "SPECIAL" => ActorFieldKind.Special,
                "REACTIONTIME" => ActorFieldKind.ReactionTime,
                "SPEED" => ActorFieldKind.Speed,
                "DAMAGE" => ActorFieldKind.Damage,
                "MELEERANGE" => ActorFieldKind.MeleeRange,
                "VELX" or "MOMX" => ActorFieldKind.VelX,
                "VELY" or "MOMY" => ActorFieldKind.VelY,
                "VELZ" or "MOMZ" => ActorFieldKind.VelZ,
                _ => ActorFieldKind.None
            };
            return kind != ActorFieldKind.None;
        }

        private static double EvalCountInvHelper(Entity? entity, string item)
        {
            if (entity == null || string.IsNullOrEmpty(item))
                return 0.0;
            int count = entity.PlayerObj != null
                ? entity.PlayerObj.Inventory.CheckInventory(item)
                : entity.GetActorInventoryCount(item);
            if (count == 0)
                count = ZScriptWorldRuntime.CountScriptInventory(entity, item);
            return count;
        }

        private static double EvalCVarHelper(Entity? entity, string name)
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

        private static Entity? ResolveExprPointerHelper(Entity? entity, int ptr)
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

        private static double EvalGetZAtHelper(Entity? entity, double px, double py, double angDeg, int flags)
        {
            if (entity == null) return 0.0;
            double ang = angDeg * (Math.PI / 180.0);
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

        private static int EvalRandomIntHelper(Helion.Util.RandomGenerators.IRandom rng, int lo, int hi)
        {
            if (lo > hi) (lo, hi) = (hi, lo);
            int span = hi - lo + 1;
            return span <= 1 ? lo : lo + (rng.NextByte() % span);
        }

        private ref struct DecorateExprCompiler
        {
            private readonly ReadOnlySpan<char> m_s;
            private int m_pos;

            public DecorateExprCompiler(string expr)
            {
                m_s = expr.AsSpan();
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

            public CompiledExpr ParseOr()
            {
                var val = ParseAnd();
                while (Match("||"))
                {
                    var rhs = ParseAnd();
                    if (val.IsConst && rhs.IsConst)
                        val = new CompiledExpr((val.ConstVal != 0.0 || rhs.ConstVal != 0.0) ? 1.0 : 0.0);
                    else if (val.IsConst)
                        val = val.ConstVal != 0.0 ? new CompiledExpr(1.0) : WrapBool(rhs);
                    else
                    {
                        var l = val.ToFunc();
                        var r = rhs.ToFunc();
                        val = new CompiledExpr(e => (l(e) != 0.0 || r(e) != 0.0) ? 1.0 : 0.0);
                    }
                }
                if (MatchSingle('?'))
                {
                    var t = ParseOr();
                    MatchSingle(':');
                    var f = ParseOr();
                    if (val.IsConst)
                        return val.ConstVal != 0.0 ? t : f;
                    var condFn = val.ToFunc();
                    var tFn = t.ToFunc();
                    var fFn = f.ToFunc();
                    return new CompiledExpr(e => condFn(e) != 0.0 ? tFn(e) : fFn(e));
                }
                return val;
            }

            private static CompiledExpr WrapBool(CompiledExpr expr)
            {
                if (expr.IsConst)
                    return new CompiledExpr(expr.ConstVal != 0.0 ? 1.0 : 0.0);
                var fn = expr.Eval!;
                return new CompiledExpr(e => fn(e) != 0.0 ? 1.0 : 0.0);
            }

            private CompiledExpr ParseAnd()
            {
                var val = ParseBitOr();
                while (Match("&&"))
                {
                    var rhs = ParseBitOr();
                    if (val.IsConst && rhs.IsConst)
                        val = new CompiledExpr((val.ConstVal != 0.0 && rhs.ConstVal != 0.0) ? 1.0 : 0.0);
                    else if (val.IsConst)
                        val = val.ConstVal == 0.0 ? new CompiledExpr(0.0) : WrapBool(rhs);
                    else
                    {
                        var l = val.ToFunc();
                        var r = rhs.ToFunc();
                        val = new CompiledExpr(e => (l(e) != 0.0 && r(e) != 0.0) ? 1.0 : 0.0);
                    }
                }
                return val;
            }

            private CompiledExpr ParseBitOr()
            {
                var val = ParseBitXor();
                while (MatchSingle('|', '|'))
                {
                    var rhs = ParseBitXor();
                    if (val.IsConst && rhs.IsConst)
                        val = new CompiledExpr((int)val.ConstVal | (int)rhs.ConstVal);
                    else
                    {
                        var l = val.ToFunc();
                        var r = rhs.ToFunc();
                        val = new CompiledExpr(e => (int)l(e) | (int)r(e));
                    }
                }
                return val;
            }

            private CompiledExpr ParseBitXor()
            {
                var val = ParseBitAnd();
                while (MatchSingle('^'))
                {
                    var rhs = ParseBitAnd();
                    if (val.IsConst && rhs.IsConst)
                        val = new CompiledExpr((int)val.ConstVal ^ (int)rhs.ConstVal);
                    else
                    {
                        var l = val.ToFunc();
                        var r = rhs.ToFunc();
                        val = new CompiledExpr(e => (int)l(e) ^ (int)r(e));
                    }
                }
                return val;
            }

            private CompiledExpr ParseBitAnd()
            {
                var val = ParseEquality();
                while (MatchSingle('&', '&'))
                {
                    var rhs = ParseEquality();
                    if (val.IsConst && rhs.IsConst)
                        val = new CompiledExpr((int)val.ConstVal & (int)rhs.ConstVal);
                    else
                    {
                        var l = val.ToFunc();
                        var r = rhs.ToFunc();
                        val = new CompiledExpr(e => (int)l(e) & (int)r(e));
                    }
                }
                return val;
            }

            private CompiledExpr ParseEquality()
            {
                var val = ParseRelational();
                while (true)
                {
                    if (Match("=="))
                    {
                        var rhs = ParseRelational();
                        if (val.IsConst && rhs.IsConst)
                            val = new CompiledExpr(Math.Abs(val.ConstVal - rhs.ConstVal) < 1e-9 ? 1.0 : 0.0);
                        else
                        {
                            var l = val.ToFunc();
                            var r = rhs.ToFunc();
                            val = new CompiledExpr(e => Math.Abs(l(e) - r(e)) < 1e-9 ? 1.0 : 0.0);
                        }
                    }
                    else if (Match("!="))
                    {
                        var rhs = ParseRelational();
                        if (val.IsConst && rhs.IsConst)
                            val = new CompiledExpr(Math.Abs(val.ConstVal - rhs.ConstVal) >= 1e-9 ? 1.0 : 0.0);
                        else
                        {
                            var l = val.ToFunc();
                            var r = rhs.ToFunc();
                            val = new CompiledExpr(e => Math.Abs(l(e) - r(e)) >= 1e-9 ? 1.0 : 0.0);
                        }
                    }
                    else
                    {
                        break;
                    }
                }
                return val;
            }

            private CompiledExpr ParseRelational()
            {
                var val = ParseShift();
                while (true)
                {
                    if (Match("<="))
                    {
                        var rhs = ParseShift();
                        if (val.IsConst && rhs.IsConst) val = new CompiledExpr(val.ConstVal <= rhs.ConstVal ? 1.0 : 0.0);
                        else if (rhs.IsConst) { var l = val.ToFunc(); double rv = rhs.ConstVal; val = new CompiledExpr(e => l(e) <= rv ? 1.0 : 0.0); }
                        else { var l = val.ToFunc(); var r = rhs.ToFunc(); val = new CompiledExpr(e => l(e) <= r(e) ? 1.0 : 0.0); }
                    }
                    else if (Match(">="))
                    {
                        var rhs = ParseShift();
                        if (val.IsConst && rhs.IsConst) val = new CompiledExpr(val.ConstVal >= rhs.ConstVal ? 1.0 : 0.0);
                        else if (rhs.IsConst) { var l = val.ToFunc(); double rv = rhs.ConstVal; val = new CompiledExpr(e => l(e) >= rv ? 1.0 : 0.0); }
                        else { var l = val.ToFunc(); var r = rhs.ToFunc(); val = new CompiledExpr(e => l(e) >= r(e) ? 1.0 : 0.0); }
                    }
                    else if (MatchSingle('<', '<'))
                    {
                        var rhs = ParseShift();
                        if (val.IsConst && rhs.IsConst) val = new CompiledExpr(val.ConstVal < rhs.ConstVal ? 1.0 : 0.0);
                        else if (rhs.IsConst) { var l = val.ToFunc(); double rv = rhs.ConstVal; val = new CompiledExpr(e => l(e) < rv ? 1.0 : 0.0); }
                        else { var l = val.ToFunc(); var r = rhs.ToFunc(); val = new CompiledExpr(e => l(e) < r(e) ? 1.0 : 0.0); }
                    }
                    else if (MatchSingle('>', '>'))
                    {
                        var rhs = ParseShift();
                        if (val.IsConst && rhs.IsConst) val = new CompiledExpr(val.ConstVal > rhs.ConstVal ? 1.0 : 0.0);
                        else if (rhs.IsConst) { var l = val.ToFunc(); double rv = rhs.ConstVal; val = new CompiledExpr(e => l(e) > rv ? 1.0 : 0.0); }
                        else { var l = val.ToFunc(); var r = rhs.ToFunc(); val = new CompiledExpr(e => l(e) > r(e) ? 1.0 : 0.0); }
                    }
                    else
                    {
                        break;
                    }
                }
                return val;
            }

            private CompiledExpr ParseShift()
            {
                var val = ParseAdd();
                while (true)
                {
                    if (Match("<<"))
                    {
                        var rhs = ParseAdd();
                        if (val.IsConst && rhs.IsConst) val = new CompiledExpr((int)val.ConstVal << (int)rhs.ConstVal);
                        else { var l = val.ToFunc(); var r = rhs.ToFunc(); val = new CompiledExpr(e => (int)l(e) << (int)r(e)); }
                    }
                    else if (Match(">>"))
                    {
                        var rhs = ParseAdd();
                        if (val.IsConst && rhs.IsConst) val = new CompiledExpr((int)val.ConstVal >> (int)rhs.ConstVal);
                        else { var l = val.ToFunc(); var r = rhs.ToFunc(); val = new CompiledExpr(e => (int)l(e) >> (int)r(e)); }
                    }
                    else
                    {
                        break;
                    }
                }
                return val;
            }

            private CompiledExpr ParseAdd()
            {
                var val = ParseMul();
                while (true)
                {
                    if (MatchSingle('+'))
                    {
                        var rhs = ParseMul();
                        if (val.IsConst && rhs.IsConst) val = new CompiledExpr(val.ConstVal + rhs.ConstVal);
                        else { var l = val.ToFunc(); var r = rhs.ToFunc(); val = new CompiledExpr(e => l(e) + r(e)); }
                    }
                    else if (MatchSingle('-'))
                    {
                        var rhs = ParseMul();
                        if (val.IsConst && rhs.IsConst) val = new CompiledExpr(val.ConstVal - rhs.ConstVal);
                        else { var l = val.ToFunc(); var r = rhs.ToFunc(); val = new CompiledExpr(e => l(e) - r(e)); }
                    }
                    else
                    {
                        break;
                    }
                }
                return val;
            }

            private CompiledExpr ParseMul()
            {
                var val = ParseUnary();
                while (true)
                {
                    if (MatchSingle('*'))
                    {
                        var rhs = ParseUnary();
                        if (val.IsConst && rhs.IsConst) val = new CompiledExpr(val.ConstVal * rhs.ConstVal);
                        else { var l = val.ToFunc(); var r = rhs.ToFunc(); val = new CompiledExpr(e => l(e) * r(e)); }
                    }
                    else if (MatchSingle('/'))
                    {
                        var rhs = ParseUnary();
                        if (val.IsConst && rhs.IsConst) val = new CompiledExpr(Math.Abs(rhs.ConstVal) > 1e-12 ? val.ConstVal / rhs.ConstVal : 0.0);
                        else { var l = val.ToFunc(); var r = rhs.ToFunc(); val = new CompiledExpr(e => { double d = r(e); return Math.Abs(d) > 1e-12 ? l(e) / d : 0.0; }); }
                    }
                    else if (MatchSingle('%'))
                    {
                        var rhs = ParseUnary();
                        if (val.IsConst && rhs.IsConst) val = new CompiledExpr(Math.Abs(rhs.ConstVal) > 1e-12 ? val.ConstVal % rhs.ConstVal : 0.0);
                        else { var l = val.ToFunc(); var r = rhs.ToFunc(); val = new CompiledExpr(e => { double d = r(e); return Math.Abs(d) > 1e-12 ? l(e) % d : 0.0; }); }
                    }
                    else
                    {
                        break;
                    }
                }
                return val;
            }

            private CompiledExpr ParseUnary()
            {
                if (MatchSingle('-'))
                {
                    var u = ParseUnary();
                    if (u.IsConst) return new CompiledExpr(-u.ConstVal);
                    var fn = u.Eval!;
                    return new CompiledExpr(e => -fn(e));
                }
                if (MatchSingle('+'))
                    return ParseUnary();
                if (MatchSingle('!', '='))
                {
                    var u = ParseUnary();
                    if (u.IsConst) return new CompiledExpr(u.ConstVal == 0.0 ? 1.0 : 0.0);
                    var fn = u.Eval!;
                    return new CompiledExpr(e => fn(e) == 0.0 ? 1.0 : 0.0);
                }
                if (MatchSingle('~'))
                {
                    var u = ParseUnary();
                    if (u.IsConst) return new CompiledExpr(~(int)u.ConstVal);
                    var fn = u.Eval!;
                    return new CompiledExpr(e => ~(int)fn(e));
                }
                return ParsePrimary();
            }

            private CompiledExpr ParsePrimary()
            {
                SkipWs();
                if (m_pos >= m_s.Length)
                    return new CompiledExpr(0.0);

                if (MatchSingle('('))
                {
                    var val = ParseOr();
                    MatchSingle(')');
                    return val;
                }

                if (m_s[m_pos] == '"')
                {
                    _ = ReadQuotedString();
                    return new CompiledExpr(0.0);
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
                            return new CompiledExpr(hx);
                        return new CompiledExpr(0.0);
                    }
                    while (m_pos < m_s.Length && (char.IsDigit(m_s[m_pos]) || m_s[m_pos] == '.'))
                        m_pos++;
                    if (double.TryParse(m_s.Slice(start, m_pos - start), NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
                        return new CompiledExpr(dv);
                    return new CompiledExpr(0.0);
                }

                if (char.IsLetter(m_s[m_pos]) || m_s[m_pos] == '_')
                {
                    int start = m_pos;
                    while (m_pos < m_s.Length && (char.IsLetterOrDigit(m_s[m_pos]) || m_s[m_pos] == '_'))
                        m_pos++;
                    string ident = m_s.Slice(start, m_pos - start).ToString();
                    string upper = ident.ToUpperInvariant();

                    SkipWs();
                    if (m_pos < m_s.Length && m_s[m_pos] == '[')
                    {
                        if (upper is "RANDOM" or "FRANDOM" or "RANDOM2" or "FRANDOM2" or "RANDOMPICK")
                        {
                            while (m_pos < m_s.Length && m_s[m_pos] != ']')
                                m_pos++;
                            if (m_pos < m_s.Length)
                                m_pos++;
                        }
                        else
                        {
                            m_pos++; // consume '['
                            var idxExpr = ParseOr();
                            MatchSingle(']');
                            if (upper == "ARGS")
                            {
                                if (idxExpr.IsConst)
                                {
                                    int cIdx = (int)idxExpr.ConstVal;
                                    return cIdx switch
                                    {
                                        0 => new CompiledExpr(static e => e != null ? e.Args.Arg0 : 0.0),
                                        1 => new CompiledExpr(static e => e != null ? e.Args.Arg1 : 0.0),
                                        2 => new CompiledExpr(static e => e != null ? e.Args.Arg2 : 0.0),
                                        3 => new CompiledExpr(static e => e != null ? e.Args.Arg3 : 0.0),
                                        4 => new CompiledExpr(static e => e != null ? e.Args.Arg4 : 0.0),
                                        _ => new CompiledExpr(0.0)
                                    };
                                }
                                var idxFn = idxExpr.ToFunc();
                                return new CompiledExpr(e =>
                                {
                                    if (e == null) return 0.0;
                                    return (int)idxFn(e) switch
                                    {
                                        0 => e.Args.Arg0,
                                        1 => e.Args.Arg1,
                                        2 => e.Args.Arg2,
                                        3 => e.Args.Arg3,
                                        4 => e.Args.Arg4,
                                        _ => 0.0
                                    };
                                });
                            }
                            var arrIdxFn = idxExpr.ToFunc();
                            return new CompiledExpr(e => e?.GetUserArray(ident, (int)arrIdxFn(e)) ?? 0.0);
                        }
                    }

                    if (PeekChar('('))
                        return CompileCall(upper);

                    return CompileIdentifier(ident, upper);
                }

                m_pos++;
                return new CompiledExpr(0.0);
            }

            private CompiledExpr CompileCall(string upper)
            {
                MatchSingle('(');

                if (upper is "COUNTINV" or "CHECKINVENTORY")
                {
                    string item = ReadStringOrIdent();
                    while (m_pos < m_s.Length && !MatchSingle(')'))
                        m_pos++;
                    if (string.IsNullOrEmpty(item))
                        return new CompiledExpr(0.0);
                    return new CompiledExpr(e => EvalCountInvHelper(e, item));
                }

                if (upper == "GETCVAR")
                {
                    string cvar = ReadStringOrIdent();
                    while (m_pos < m_s.Length && !MatchSingle(')'))
                        m_pos++;
                    if (string.IsNullOrEmpty(cvar))
                        return new CompiledExpr(0.0);
                    return new CompiledExpr(e => EvalCVarHelper(e, cvar));
                }

                if (upper is "CALLACS" or "ACS_NAMEDEXECUTEWITHRESULT")
                {
                    string scriptName = ReadStringOrIdent();
                    var argList = new List<Func<Entity?, double>>(4);
                    while (m_pos < m_s.Length)
                    {
                        if (MatchSingle(')'))
                            break;
                        if (MatchSingle(','))
                            argList.Add(ParseOr().ToFunc());
                        else
                        {
                            while (m_pos < m_s.Length && m_s[m_pos] != ')') m_pos++;
                            MatchSingle(')');
                            break;
                        }
                    }
                    if (string.IsNullOrEmpty(scriptName))
                        return new CompiledExpr(0.0);
                    var argFns = argList.ToArray();
                    return new CompiledExpr(e =>
                    {
                        if (e == null) return 0.0;
                        uint[] acsArgs = argFns.Length == 0 ? Array.Empty<uint>() : new uint[argFns.Length];
                        for (int i = 0; i < argFns.Length; i++)
                            acsArgs[i] = unchecked((uint)(int)argFns[i](e));
                        var threadInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(e, null, true);
                        return e.World.AcsExecutor.ScriptStartResult(scriptName, acsArgs, threadInfo);
                    });
                }

                if (upper == "ACS_EXECUTEWITHRESULT")
                {
                    var scriptNumFn = ParseOr().ToFunc();
                    var argList = new List<Func<Entity?, double>>(4);
                    while (m_pos < m_s.Length)
                    {
                        if (MatchSingle(')'))
                            break;
                        if (MatchSingle(','))
                            argList.Add(ParseOr().ToFunc());
                        else
                        {
                            while (m_pos < m_s.Length && m_s[m_pos] != ')') m_pos++;
                            MatchSingle(')');
                            break;
                        }
                    }
                    var argFns = argList.ToArray();
                    return new CompiledExpr(e =>
                    {
                        if (e == null) return 0.0;
                        int scriptNum = (int)scriptNumFn(e);
                        uint[] acsArgs = argFns.Length == 0 ? Array.Empty<uint>() : new uint[argFns.Length];
                        for (int i = 0; i < argFns.Length; i++)
                            acsArgs[i] = unchecked((uint)(int)argFns[i](e));
                        var threadInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(e, null, true);
                        return e.World.AcsExecutor.ScriptStartResult((uint)scriptNum, acsArgs, threadInfo);
                    });
                }

                if (upper == "CHECKCLASS")
                {
                    string className = ReadStringOrIdent();
                    var ptrExpr = new CompiledExpr(0.0);
                    var matchSuperExpr = new CompiledExpr(0.0);
                    if (MatchSingle(','))
                        ptrExpr = ParseOr();
                    if (MatchSingle(','))
                        matchSuperExpr = ParseOr();
                    while (m_pos < m_s.Length && !MatchSingle(')'))
                        m_pos++;
                    if (string.IsNullOrEmpty(className))
                        return new CompiledExpr(0.0);
                    var ptrFn = ptrExpr.ToFunc();
                    var superFn = matchSuperExpr.ToFunc();
                    return new CompiledExpr(e =>
                    {
                        var checkEnt = ResolveExprPointerHelper(e, (int)ptrFn(e));
                        if (checkEnt == null) return 0.0;
                        bool matchSuper = superFn(e) != 0.0;
                        return (matchSuper ? checkEnt.Definition.IsType(className) : checkEnt.Definition.Name.Equals(className, StringComparison.OrdinalIgnoreCase)) ? 1.0 : 0.0;
                    });
                }

                var args = new List<CompiledExpr>(4);
                SkipWs();
                if (!MatchSingle(')'))
                {
                    while (m_pos < m_s.Length)
                    {
                        args.Add(ParseOr());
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

                int count = args.Count;
                switch (upper)
                {
                    case "RANDOM":
                        if (count >= 2)
                        {
                            var f0 = args[0].ToFunc(); var f1 = args[1].ToFunc();
                            return new CompiledExpr(e =>
                            {
                                var rng = e?.World.Random ?? WorldStatic.Random;
                                int a = (int)f0(e), b = (int)f1(e);
                                return (e == null || rng == null) ? (a + b) / 2 : EvalRandomIntHelper(rng, a, b);
                            });
                        }
                        if (count == 1)
                        {
                            var f0 = args[0].ToFunc();
                            return new CompiledExpr(e =>
                            {
                                var rng = e?.World.Random ?? WorldStatic.Random;
                                int a = (int)f0(e);
                                return (e == null || rng == null) ? a / 2 : EvalRandomIntHelper(rng, 0, a);
                            });
                        }
                        return new CompiledExpr(static e =>
                        {
                            var rng = e?.World.Random ?? WorldStatic.Random;
                            return (e == null || rng == null) ? 128 : rng.NextByte();
                        });

                    case "RANDOM2":
                        if (count >= 1)
                        {
                            var f0 = args[0].ToFunc();
                            return new CompiledExpr(e =>
                            {
                                var rng = e?.World.Random ?? WorldStatic.Random;
                                if (e == null || rng == null) return 0.0;
                                int mask = (int)f0(e);
                                return (rng.NextByte() & mask) - (rng.NextByte() & mask);
                            });
                        }
                        return new CompiledExpr(static e =>
                        {
                            var rng = e?.World.Random ?? WorldStatic.Random;
                            return (e == null || rng == null) ? 0.0 : rng.NextByte() - rng.NextByte();
                        });

                    case "FRANDOM":
                        if (count >= 2)
                        {
                            var f0 = args[0].ToFunc(); var f1 = args[1].ToFunc();
                            return new CompiledExpr(e =>
                            {
                                var rng = e?.World.Random ?? WorldStatic.Random;
                                double a = f0(e), b = f1(e);
                                return (e == null || rng == null) ? (a + b) * 0.5 : a + (rng.NextByte() / 255.0) * (b - a);
                            });
                        }
                        if (count == 1)
                        {
                            var f0 = args[0].ToFunc();
                            return new CompiledExpr(e =>
                            {
                                var rng = e?.World.Random ?? WorldStatic.Random;
                                double a = f0(e);
                                return (e == null || rng == null) ? a * 0.5 : (rng.NextByte() / 255.0) * a;
                            });
                        }
                        return new CompiledExpr(0.0);

                    case "FRANDOM2":
                        if (count >= 1)
                        {
                            var f0 = args[0].ToFunc();
                            return new CompiledExpr(e =>
                            {
                                var rng = e?.World.Random ?? WorldStatic.Random;
                                return (e == null || rng == null) ? 0.0 : ((rng.NextByte() - rng.NextByte()) / 255.0) * f0(e);
                            });
                        }
                        return new CompiledExpr(0.0);

                    case "RANDOMPICK":
                        if (count >= 1)
                        {
                            var fns = new Func<Entity?, double>[count];
                            for (int i = 0; i < count; i++) fns[i] = args[i].ToFunc();
                            return new CompiledExpr(e =>
                            {
                                var rng = e?.World.Random ?? WorldStatic.Random;
                                int pick = (e == null || rng == null) ? 0 : (rng.NextByte() % fns.Length);
                                return fns[pick](e);
                            });
                        }
                        return new CompiledExpr(0.0);

                    case "COS" when count >= 1:
                        return args[0].IsConst ? new CompiledExpr(Math.Cos(args[0].ConstVal * Math.PI / 180.0)) : WrapUnary(args[0], static x => Math.Cos(x * Math.PI / 180.0));
                    case "SIN" when count >= 1:
                        return args[0].IsConst ? new CompiledExpr(Math.Sin(args[0].ConstVal * Math.PI / 180.0)) : WrapUnary(args[0], static x => Math.Sin(x * Math.PI / 180.0));
                    case "TAN" when count >= 1:
                        return args[0].IsConst ? new CompiledExpr(Math.Tan(args[0].ConstVal * Math.PI / 180.0)) : WrapUnary(args[0], static x => Math.Tan(x * Math.PI / 180.0));
                    case "ASIN" when count >= 1:
                        return args[0].IsConst ? new CompiledExpr(Math.Asin(Math.Clamp(args[0].ConstVal, -1.0, 1.0)) * 180.0 / Math.PI) : WrapUnary(args[0], static x => Math.Asin(Math.Clamp(x, -1.0, 1.0)) * 180.0 / Math.PI);
                    case "ACOS" when count >= 1:
                        return args[0].IsConst ? new CompiledExpr(Math.Acos(Math.Clamp(args[0].ConstVal, -1.0, 1.0)) * 180.0 / Math.PI) : WrapUnary(args[0], static x => Math.Acos(Math.Clamp(x, -1.0, 1.0)) * 180.0 / Math.PI);
                    case "ATAN" when count >= 1:
                        return args[0].IsConst ? new CompiledExpr(Math.Atan(args[0].ConstVal) * 180.0 / Math.PI) : WrapUnary(args[0], static x => Math.Atan(x) * 180.0 / Math.PI);
                    case "ATAN2" when count >= 2:
                        if (args[0].IsConst && args[1].IsConst) return new CompiledExpr(Math.Atan2(args[0].ConstVal, args[1].ConstVal) * 180.0 / Math.PI);
                        { var f0 = args[0].ToFunc(); var f1 = args[1].ToFunc(); return new CompiledExpr(e => Math.Atan2(f0(e), f1(e)) * 180.0 / Math.PI); }
                    case "ABS" when count >= 1:
                        return args[0].IsConst ? new CompiledExpr(Math.Abs(args[0].ConstVal)) : WrapUnary(args[0], static x => Math.Abs(x));
                    case "SQRT" when count >= 1:
                        return args[0].IsConst ? new CompiledExpr(Math.Sqrt(Math.Max(0.0, args[0].ConstVal))) : WrapUnary(args[0], static x => Math.Sqrt(Math.Max(0.0, x)));
                    case "CEIL" when count >= 1:
                        return args[0].IsConst ? new CompiledExpr(Math.Ceiling(args[0].ConstVal)) : WrapUnary(args[0], static x => Math.Ceiling(x));
                    case "FLOOR" when count >= 1:
                        return args[0].IsConst ? new CompiledExpr(Math.Floor(args[0].ConstVal)) : WrapUnary(args[0], static x => Math.Floor(x));
                    case "ROUND" when count >= 1:
                        return args[0].IsConst ? new CompiledExpr(Math.Round(args[0].ConstVal)) : WrapUnary(args[0], static x => Math.Round(x));
                    case "EXP" when count >= 1:
                        return args[0].IsConst ? new CompiledExpr(Math.Exp(args[0].ConstVal)) : WrapUnary(args[0], static x => Math.Exp(x));
                    case "LOG" when count >= 1:
                        return args[0].IsConst ? new CompiledExpr(args[0].ConstVal > 0 ? Math.Log(args[0].ConstVal) : 0.0) : WrapUnary(args[0], static x => x > 0 ? Math.Log(x) : 0.0);
                    case "MIN" when count >= 2:
                        if (args[0].IsConst && args[1].IsConst) return new CompiledExpr(Math.Min(args[0].ConstVal, args[1].ConstVal));
                        { var f0 = args[0].ToFunc(); var f1 = args[1].ToFunc(); return new CompiledExpr(e => Math.Min(f0(e), f1(e))); }
                    case "MAX" when count >= 2:
                        if (args[0].IsConst && args[1].IsConst) return new CompiledExpr(Math.Max(args[0].ConstVal, args[1].ConstVal));
                        { var f0 = args[0].ToFunc(); var f1 = args[1].ToFunc(); return new CompiledExpr(e => Math.Max(f0(e), f1(e))); }
                    case "CLAMP" when count >= 3:
                        if (args[0].IsConst && args[1].IsConst && args[2].IsConst) return new CompiledExpr(Math.Clamp(args[0].ConstVal, args[1].ConstVal, args[2].ConstVal));
                        { var f0 = args[0].ToFunc(); var f1 = args[1].ToFunc(); var f2 = args[2].ToFunc(); return new CompiledExpr(e => Math.Clamp(f0(e), f1(e), f2(e))); }
                    case "GETSPAWNHEALTH":
                        return new CompiledExpr(static e => e != null
                            ? (e.ScriptSpawnHealthOverride > 0 ? e.ScriptSpawnHealthOverride : e.Definition.Properties.Health)
                            : 100);
                    case "GETCROUCHFACTOR":
                        return new CompiledExpr(static e => e?.PlayerObj is { } p && p.Definition.Properties.Player.ViewHeight > 0
                            ? Math.Clamp(p.ViewHeight / p.Definition.Properties.Player.ViewHeight, 0.25, 1.0)
                            : 1.0);
                    case "ISPOINTEREQUAL" when count >= 2:
                        { var f0 = args[0].ToFunc(); var f1 = args[1].ToFunc(); return new CompiledExpr(e => ReferenceEquals(ResolveExprPointerHelper(e, (int)f0(e)), ResolveExprPointerHelper(e, (int)f1(e))) ? 1.0 : 0.0); }
                    case "GETDISTANCE" when count >= 2:
                        {
                            var f0 = args[0].ToFunc(); var f1 = args[1].ToFunc();
                            return new CompiledExpr(e =>
                            {
                                var other = ResolveExprPointerHelper(e, (int)f1(e));
                                if (e == null || other == null) return 0.0;
                                return f0(e) != 0 ? e.Position.XY.Distance(other.Position.XY) : e.Position.Distance(other.Position);
                            });
                        }
                    case "GETANGLE" when count >= 2:
                        {
                            var f0 = args[0].ToFunc(); var f1 = args[1].ToFunc();
                            return new CompiledExpr(e =>
                            {
                                var other = ResolveExprPointerHelper(e, (int)f1(e));
                                if (e == null || other == null) return 0.0;
                                double ang = Math.Atan2(other.Position.Y - e.Position.Y, other.Position.X - e.Position.X) * (180.0 / Math.PI);
                                if (((int)f0(e) & 1) == 0)
                                {
                                    ang -= e.AngleRadians * (180.0 / Math.PI);
                                    while (ang > 180.0) ang -= 360.0;
                                    while (ang < -180.0) ang += 360.0;
                                }
                                return ang;
                            });
                        }
                    case "GETZAT":
                        {
                            var f0 = count > 0 ? args[0].ToFunc() : null;
                            var f1 = count > 1 ? args[1].ToFunc() : null;
                            var f2 = count > 2 ? args[2].ToFunc() : null;
                            var f3 = count > 3 ? args[3].ToFunc() : null;
                            return new CompiledExpr(e => EvalGetZAtHelper(e, f0 != null ? f0(e) : 0.0, f1 != null ? f1(e) : 0.0, f2 != null ? f2(e) : 0.0, f3 != null ? (int)f3(e) : 0));
                        }
                    default:
                        return new CompiledExpr(0.0);
                }
            }

            private static CompiledExpr WrapUnary(CompiledExpr arg, Func<double, double> op)
            {
                var fn = arg.ToFunc();
                return new CompiledExpr(e => op(fn(e)));
            }

            private static CompiledExpr CompileIdentifier(string ident, string upper)
            {
                bool hasField = TryGetStandardActorField(upper, out var fieldKind, out bool isStandardGuard);
                double builtinConst = hasField ? 0.0 : LookupBuiltinConstant(upper);
                if (!hasField && (upper == "TRUE" || upper == "FALSE"))
                    return new CompiledExpr(builtinConst);

                return new CompiledExpr(e =>
                {
                    if (e != null)
                    {
                        if (e.ScriptUserVars != null && e.ScriptUserVars.TryGetValue(ident, out double uv))
                            return uv;
                        if (e.Definition.DecorateConstants != null && e.Definition.DecorateConstants.TryGetValue(ident, out double dc))
                            return dc;
                        if (!isStandardGuard)
                        {
                            var globals = e.World.ArchiveCollection.Definitions.Decorate.GlobalConstants;
                            if (globals.Count > 0 && globals.TryGetValue(ident, out double dgc))
                                return dgc;
                        }
                    }
                    return hasField ? EvalActorField(e, fieldKind) : builtinConst;
                });
            }
        }

        private static double LookupBuiltinConstant(string upper) => upper switch
        {
            "TRUE" => 1.0,
            "FALSE" => 0.0,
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
            "RTF_AFFECTSOURCE" => 1,
            "RTF_NOIMPACTDAMAGE" => 2,
            "RTF_NOTMISSILE" => 4,
            "RTF_THRUSTZ" => 8,
            "CVF_RELATIVE" => 1,
            "CVF_REPLACE" => 2,
            "SMF_LOOK" => 1,
            "SMF_PRECISE" => 2,
            "SMF_CURSPEED" => 4,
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
            "CPXF_ANCESTOR" => 8,
            "CPXF_DEADONLY" => 16,
            "CPXF_EXACT" => 32,
            "CPXF_LESSOREQUAL" => 64,
            "CPXF_NOZ" => 256,
            "CPXF_CHECKSIGHT" => 512,
            "CPXF_SETTARGET" => 1024,
            "CPXF_SETMASTER" => 2048,
            "CPXF_SETTRACER" => 4096,
            "STYLE_NONE" => 0,
            "STYLE_NORMAL" => 1,
            "STYLE_FUZZY" => 2,
            "STYLE_SOULTRANS" => 3,
            "STYLE_OPTFUZZY" => 4,
            "STYLE_STENCIL" => 5,
            "STYLE_TRANSLUCENT" => 64,
            "STYLE_ADD" => 65,
            "STYLE_SHADED" => 66,
            "STYLE_TRANSLUCENTSTENCIL" => 67,
            "STYLE_SHADOW" => 68,
            "STYLE_SUBTRACT" => 69,
            "STYLE_ADDSTENCIL" => 70,
            "STYLE_ADDSHADED" => 71,
            "SPF_FORCECLAMP" => 1,
            "SPF_INTERPOLATE" => 2,
            "QF_RELATIVE" => 1,
            "QF_SCALEDOWN" => 2,
            "QF_SCALEUP" => 4,
            "QF_MAX" => 8,
            "QF_FULLINTENSITY" => 16,
            "QF_WAVE" => 32,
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
            "FBF_USEAMMO" => 1,
            "FBF_NORANDOM" => 2,
            "FBF_EXPLICITANGLE" => 4,
            "FBF_NOPITCH" => 8,
            "FBF_NOFLASH" => 16,
            "FBF_NORANDOMPUFFZ" => 32,
            "CBAF_AIMFACING" => 1,
            "CBAF_NORANDOM" => 2,
            "CBAF_EXPLICITANGLE" => 4,
            "CBAF_NOPITCH" => 8,
            "CBAF_NORANDOMPUFFZ" => 16,
            "CMF_AIMOFFSET" => 1,
            "CMF_AIMDIRECTION" => 2,
            "CMF_TRACKOWNER" => 4,
            "CMF_CHECKTARGETDEAD" => 8,
            "CMF_ABSOLUTEPITCH" => 16,
            "CMF_OFFSETPITCH" => 32,
            "CMF_SAVEPITCH" => 64,
            "CMF_ABSOLUTEANGLE" => 128,
            "CMF_BADPITCH" => 256,
            "FPF_AIMATANGLE" => 1,
            "FPF_TRANSFERTRANSLATION" => 2,
            "FPF_NOAUTOAIM" => 4,
            "CPF_USEAMMO" => 1,
            "CPF_DAGGER" => 2,
            "CPF_PULLIN" => 4,
            "CPF_NORANDOMPUFFZ" => 8,
            "CPF_NOTURN" => 16,
            "RGF_SILENT" => 1,
            "RGF_NOPIERCING" => 2,
            "RGF_EXPLICITANGLE" => 4,
            "RGF_FULLBRIGHT" => 8,
            "RGF_CENTERZ" => 16,
            "RGF_NORANDOMPUFFZ" => 32,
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
            "CHF_FASTCHASE" => 1,
            "CHF_NOPLAYACTIVE" => 2,
            "CHF_NIGHTMAREFAST" => 4,
            "CHF_RESURRECT" => 8,
            "CHF_DONTMOVE" => 16,
            "CHF_NORANDOMTURN" => 32,
            "CHF_NODIRECTIONTURN" => 64,
            "CHF_NOPOSTATTACKTURN" => 128,
            "LOF_NOSIGHTCHECK" => 1,
            "LOF_NOSOUNDCHECK" => 2,
            "LOF_DONTCHASEGOAL" => 4,
            "LOF_NOSEESOUND" => 8,
            "LOF_FULLVOLSEESOUND" => 16,
            "LOF_NOJUMP" => 32,
            "PTROP_UNSAFETARGET" => 1,
            "PTROP_UNSAFEMASTER" => 2,
            "PTROP_NOSAFEGUARDS" => 3,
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
                    "STYLE_TRANSLUCENTSTENCIL" => 67,
                    "STYLE_SHADOW" => 68,
                    "STYLE_SUBTRACT" => 69,
                    "STYLE_ADDSTENCIL" => 70,
                    "STYLE_ADDSHADED" => 71,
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
                    "CMF_BADPITCH" => 256,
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
