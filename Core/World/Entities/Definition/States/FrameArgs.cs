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

        public IList<object> Values { get; private set; }
        private ArgType[] m_types;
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

        internal void ResetValues(IList<object> args)
        {
            Values = args;
            int count = args.Count;
            if (m_types.Length < count)
                m_types = new ArgType[count];
            for (int i = 0; i < count; i++)
                m_types[i] = GetType(args[i]);
            m_compiledExprs = null;
            m_cachedDefComposer = null;
            m_cachedDefArgIndex = -1;
            m_cachedDef = null;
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
            if (node.IsStringConst)
            {
                double v = !string.IsNullOrEmpty(node.ConstStr) ? 1.0 : 0.0;
                return _ => v;
            }
            return node.ToFunc();
        }

        public static double EvaluateExpression(string expr, Entity? entity)
        {
            if (string.IsNullOrWhiteSpace(expr))
                return 0.0;
            var parser = new DecorateExprEvaluator(expr, entity, null, null);
            return parser.ParseOr().ToDouble();
        }

        public static double EvaluateConstantExpression(string expr, IDictionary<string, double>? localConsts = null, IDictionary<string, double>? globalConsts = null)
        {
            if (string.IsNullOrWhiteSpace(expr))
                return 0.0;
            var parser = new DecorateExprEvaluator(expr, null, localConsts, globalConsts);
            return parser.ParseOr().ToDouble();
        }

        private readonly struct DecorateVal
        {
            public readonly double Num;
            public readonly string? Str;
            public readonly bool IsString;

            public DecorateVal(double num)
            {
                Num = num;
                Str = null;
                IsString = false;
            }

            public DecorateVal(string str)
            {
                Str = str ?? string.Empty;
                Num = Str.Length > 0 ? 1.0 : 0.0;
                IsString = true;
            }

            public double ToDouble() => Num;

            public bool IsTruthy() => IsString ? !string.IsNullOrEmpty(Str) : Num != 0.0;

            public static bool EqualsOp(in DecorateVal a, in DecorateVal b, bool ignoreCase = false)
            {
                if (a.IsString || b.IsString)
                {
                    string sa = a.IsString ? (a.Str ?? string.Empty) : a.Num.ToString(CultureInfo.InvariantCulture);
                    string sb = b.IsString ? (b.Str ?? string.Empty) : b.Num.ToString(CultureInfo.InvariantCulture);
                    return string.Equals(sa, sb, ignoreCase ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
                }
                return Math.Abs(a.Num - b.Num) < 1e-9;
            }
        }

        private readonly struct CompiledArg
        {
            public readonly string? RawString;
            public readonly Func<Entity?, DecorateVal>? ValEval;

            public CompiledArg(string rawString)
            {
                RawString = rawString;
                ValEval = null;
            }

            public CompiledArg(Func<Entity?, DecorateVal> valEval)
            {
                RawString = null;
                ValEval = valEval;
            }
        }

        private static bool CanInvokeWithZeroArgs(ZScriptMethodInfo method)
        {
            if (method.ReturnTypes.Count == 0 || method.ReturnTypes[0].Kind == ZScriptTypeKind.Void)
                return false;
            for (int i = 0; i < method.Parameters.Count; i++)
            {
                var p = method.Parameters[i];
                if (p.IsOut || !p.DefaultValue.HasValue)
                    return false;
            }
            return true;
        }

        private static DecorateVal ConvertZScriptReturnToDecorateVal(in ZScriptValue retVal) => retVal.Kind switch
        {
            ZScriptRegKind.Int => new DecorateVal(retVal.AsInt()),
            ZScriptRegKind.Float => new DecorateVal(retVal.AsDouble()),
            ZScriptRegKind.Ref => new DecorateVal(retVal.RefVal != null ? 1.0 : 0.0),
            ZScriptRegKind.String => new DecorateVal(retVal.StringVal ?? string.Empty),
            _ => new DecorateVal(0.0)
        };

        private static DecorateVal EvalZScriptOrActionCall(Entity? entity, string name, string upper, IList<object> rawArgs)
        {
            if (entity == null)
                return new DecorateVal(0.0);

            switch (upper)
            {
                case "A_JUMPIFTARGETINLOS":
                    return new DecorateVal(EntityActionFunctions.EvalJumpIfTargetInLOS(entity, new FrameArgs(rawArgs)) ? 1.0 : 0.0);
                case "A_CHECKFLOOR":
                    return new DecorateVal(EntityActionFunctions.EvalCheckFloor(entity) ? 1.0 : 0.0);
                case "A_CHECKCEILING":
                    return new DecorateVal(EntityActionFunctions.EvalCheckCeiling(entity) ? 1.0 : 0.0);
                case "A_CHECKRANGE":
                    return new DecorateVal(EntityActionFunctions.EvalCheckRange(entity, new FrameArgs(rawArgs)) ? 1.0 : 0.0);
                case "A_JUMPIFTRACERCLOSER":
                    return new DecorateVal(EntityActionFunctions.EvalJumpIfTracerCloser(entity, new FrameArgs(rawArgs)) ? 1.0 : 0.0);
                case "A_JUMPIFMASTERCLOSER":
                    return new DecorateVal(EntityActionFunctions.EvalJumpIfMasterCloser(entity, new FrameArgs(rawArgs)) ? 1.0 : 0.0);
                case "OVERLAYID":
                    return new DecorateVal(FrameState.ActivePlayerSpriteLayer);
            }

            if (entity.World.ZScriptRuntime is not { } zsRuntime)
                return new DecorateVal(0.0);

            var actionDef = FrameState.CurrentActionDefinition ?? entity.Definition;
            var zsMethod = actionDef.ScriptClass?.FindMethod(name) ?? entity.Definition.ScriptClass?.FindMethod(name);
            if (zsMethod == null)
                return new DecorateVal(0.0);

            ZScriptObject? invoker = null;
            if (entity.PlayerObj is { } plr && (plr.AnimationWeapon ?? plr.Weapon) is { } activeWep &&
                ReferenceEquals(activeWep.Definition, actionDef))
            {
                invoker = zsRuntime.WrapWeapon(activeWep);
            }

            int? frameIdx = FrameState.CurrentActionFrame?.MasterFrameIndex;
            var retVal = zsRuntime.EvaluateDecorateScriptMethod(
                entity, zsMethod, rawArgs.Count == 0 ? Default : new FrameArgs(rawArgs), invoker, frameIdx, out _);
            return ConvertZScriptReturnToDecorateVal(retVal);
        }

        private static bool TryEvalZScriptIdentFallback(Entity? entity, string ident, out DecorateVal val)
        {
            if (entity?.World.ZScriptRuntime is not { } rt)
            {
                val = new DecorateVal(0.0);
                return false;
            }

            var actionDef = FrameState.CurrentActionDefinition ?? entity.Definition;
            if (actionDef.ScriptClass != null && actionDef.ScriptClass.TryFindConstant(ident, out var clsConst))
            {
                val = ConvertZScriptReturnToDecorateVal(clsConst);
                return true;
            }

            if (rt.Vm.Program.GlobalConstants.TryGetValue(ident, out var gVal))
            {
                val = ConvertZScriptReturnToDecorateVal(gVal);
                return true;
            }

            // Support paren-less zero-required-arg ZScript action functions in DECORATE expressions
            // (e.g. PB_GetMagUnloaded, PB_GetChamberEmpty, PressingFire).
            var zsMethod = actionDef.ScriptClass?.FindMethod(ident) ?? entity.Definition.ScriptClass?.FindMethod(ident);
            if (zsMethod != null && CanInvokeWithZeroArgs(zsMethod))
            {
                ZScriptObject? invoker = null;
                if (entity.PlayerObj is { } plr && (plr.AnimationWeapon ?? plr.Weapon) is { } activeWep &&
                    ReferenceEquals(activeWep.Definition, actionDef))
                {
                    invoker = rt.WrapWeapon(activeWep);
                }

                int? frameIdx = FrameState.CurrentActionFrame?.MasterFrameIndex;
                var retVal = rt.EvaluateDecorateScriptMethod(entity, zsMethod, Default, invoker, frameIdx, out _);
                val = ConvertZScriptReturnToDecorateVal(retVal);
                return true;
            }

            val = new DecorateVal(0.0);
            return false;
        }

        private enum ActorFieldKind : byte
        {
            None = 0,
            Health,
            GetSpawnHealth,
            Pitch,
            Angle,
            Roll,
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
            public readonly bool IsStringConst;
            public readonly double ConstVal;
            public readonly string? ConstStr;
            public readonly Func<Entity?, double>? Eval;
            public readonly Func<Entity?, DecorateVal>? ValEval;

            public bool HasValueSemantics => IsStringConst || ValEval != null;

            public CompiledExpr(double constVal)
            {
                IsConst = true;
                IsStringConst = false;
                ConstVal = constVal;
                ConstStr = null;
                Eval = null;
                ValEval = null;
            }

            public CompiledExpr(string constStr)
            {
                IsConst = false;
                IsStringConst = true;
                ConstStr = constStr ?? string.Empty;
                ConstVal = ConstStr.Length > 0 ? 1.0 : 0.0;
                Eval = null;
                ValEval = null;
            }

            public CompiledExpr(Func<Entity?, double> eval)
            {
                IsConst = false;
                IsStringConst = false;
                ConstVal = 0.0;
                ConstStr = null;
                Eval = eval;
                ValEval = null;
            }

            public CompiledExpr(Func<Entity?, DecorateVal> valEval)
            {
                IsConst = false;
                IsStringConst = false;
                ConstVal = 0.0;
                ConstStr = null;
                Eval = null;
                ValEval = valEval;
            }

            public Func<Entity?, double> ToFunc()
            {
                if (IsConst || IsStringConst)
                {
                    double v = ConstVal;
                    return _ => v;
                }
                if (Eval != null)
                    return Eval;
                var vf = ValEval!;
                return e => vf(e).ToDouble();
            }

            public Func<Entity?, DecorateVal> ToValFunc()
            {
                if (ValEval != null)
                    return ValEval;
                if (IsStringConst)
                {
                    var sv = new DecorateVal(ConstStr ?? string.Empty);
                    return _ => sv;
                }
                if (IsConst)
                {
                    var nv = new DecorateVal(ConstVal);
                    return _ => nv;
                }
                var ef = Eval!;
                return e => new DecorateVal(ef(e));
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
                ActorFieldKind.Roll => entity.RollRadians * (180.0 / Math.PI),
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
            isStandardOverrideGuard = upper is "HEALTH" or "PITCH" or "ANGLE" or "ROLL" or "X" or "Y" or "Z" or "MASS" or "RADIUS" or "HEIGHT"
                or "ALPHA" or "TID" or "SPECIAL" or "SPEED" or "DAMAGE" or "REACTIONTIME" or "MELEERANGE" or "SCALEX" or "SCALEY";
            kind = upper switch
            {
                "HEALTH" => ActorFieldKind.Health,
                "GETSPAWNHEALTH" => ActorFieldKind.GetSpawnHealth,
                "PITCH" => ActorFieldKind.Pitch,
                "ANGLE" => ActorFieldKind.Angle,
                "ROLL" => ActorFieldKind.Roll,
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

        private static double EvalCheckInventoryHelper(Entity? entity, string item, int reqAmount)
        {
            if (entity == null || string.IsNullOrEmpty(item))
                return 0.0;
            int owned = (int)EvalCountInvHelper(entity, item);
            if (reqAmount <= 0)
            {
                var composer = WorldStatic.World?.EntityManager.DefinitionComposer;
                var def = composer?.GetAmmoDefinition(item) ?? composer?.GetByName(item);
                int max = def != null && entity.PlayerObj != null && def.IsType(Inventories.Inventory.AmmoClassName)
                    ? entity.PlayerObj.GetAmmoCapacity(def)
                    : (def?.Properties.Inventory.MaxAmount ?? 1);
                return owned >= Math.Max(1, max) ? 1.0 : 0.0;
            }
            return owned >= reqAmount ? 1.0 : 0.0;
        }

        private static double EvalGetAmmoCapacityHelper(Entity? entity, string item)
        {
            if (entity == null || string.IsNullOrEmpty(item))
                return 0.0;
            var composer = WorldStatic.World?.EntityManager.DefinitionComposer;
            var def = composer?.GetAmmoDefinition(item) ?? composer?.GetByName(item);
            if (def == null)
                return 0.0;
            return entity.PlayerObj != null ? entity.PlayerObj.GetAmmoCapacity(def) : def.Properties.Inventory.MaxAmount;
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
            if (entity == null || entity.IsDisposed)
                return null;
            Entity? resolved = ptr switch
            {
                0 => entity,
                1 => null,
                2 => entity.Flags.Missile() ? (entity.Target() ?? entity.Owner()) : entity.Target(),
                4 => entity.Master(),
                8 => entity.Tracer(),
                16 or 32768 => entity.PlayerObj?.CrosshairTarget.Get(),
                64 => entity.World.EntityManager.GetRealPlayer(0) ?? entity.World.Player,
                16384 => entity.Flags.Friendly() ? entity.World.Player : null,
                _ => entity
            };
            return resolved != null && !resolved.IsDisposed ? resolved : null;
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
                    if (t.HasValueSemantics || f.HasValueSemantics)
                    {
                        var tFn = t.ToValFunc();
                        var fFn = f.ToValFunc();
                        return new CompiledExpr(e => condFn(e) != 0.0 ? tFn(e) : fFn(e));
                    }
                    var tnFn = t.ToFunc();
                    var fnFn = f.ToFunc();
                    return new CompiledExpr(e => condFn(e) != 0.0 ? tnFn(e) : fnFn(e));
                }
                return val;
            }

            private static CompiledExpr WrapBool(CompiledExpr expr)
            {
                if (expr.IsConst)
                    return new CompiledExpr(expr.ConstVal != 0.0 ? 1.0 : 0.0);
                if (expr.IsStringConst)
                    return new CompiledExpr(!string.IsNullOrEmpty(expr.ConstStr) ? 1.0 : 0.0);
                var fn = expr.ToFunc();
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
                        else if (val.IsStringConst && rhs.IsStringConst)
                            val = new CompiledExpr(string.Equals(val.ConstStr, rhs.ConstStr, StringComparison.Ordinal) ? 1.0 : 0.0);
                        else if (val.HasValueSemantics || rhs.HasValueSemantics)
                        {
                            var l = val.ToValFunc();
                            var r = rhs.ToValFunc();
                            val = new CompiledExpr(e => DecorateVal.EqualsOp(l(e), r(e), ignoreCase: false) ? 1.0 : 0.0);
                        }
                        else
                        {
                            var l = val.ToFunc();
                            var r = rhs.ToFunc();
                            val = new CompiledExpr(e => Math.Abs(l(e) - r(e)) < 1e-9 ? 1.0 : 0.0);
                        }
                    }
                    else if (Match("~=="))
                    {
                        var rhs = ParseRelational();
                        if (val.IsStringConst && rhs.IsStringConst)
                            val = new CompiledExpr(string.Equals(val.ConstStr, rhs.ConstStr, StringComparison.OrdinalIgnoreCase) ? 1.0 : 0.0);
                        else
                        {
                            var l = val.ToValFunc();
                            var r = rhs.ToValFunc();
                            val = new CompiledExpr(e => DecorateVal.EqualsOp(l(e), r(e), ignoreCase: true) ? 1.0 : 0.0);
                        }
                    }
                    else if (Match("!="))
                    {
                        var rhs = ParseRelational();
                        if (val.IsConst && rhs.IsConst)
                            val = new CompiledExpr(Math.Abs(val.ConstVal - rhs.ConstVal) >= 1e-9 ? 1.0 : 0.0);
                        else if (val.IsStringConst && rhs.IsStringConst)
                            val = new CompiledExpr(!string.Equals(val.ConstStr, rhs.ConstStr, StringComparison.Ordinal) ? 1.0 : 0.0);
                        else if (val.HasValueSemantics || rhs.HasValueSemantics)
                        {
                            var l = val.ToValFunc();
                            var r = rhs.ToValFunc();
                            val = new CompiledExpr(e => !DecorateVal.EqualsOp(l(e), r(e), ignoreCase: false) ? 1.0 : 0.0);
                        }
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
                    var fn = u.ToFunc();
                    return new CompiledExpr(e => -fn(e));
                }
                if (MatchSingle('+'))
                    return ParseUnary();
                if (MatchSingle('!', '='))
                {
                    var u = ParseUnary();
                    if (u.IsConst) return new CompiledExpr(u.ConstVal == 0.0 ? 1.0 : 0.0);
                    if (u.IsStringConst) return new CompiledExpr(string.IsNullOrEmpty(u.ConstStr) ? 1.0 : 0.0);
                    var fn = u.ToFunc();
                    return new CompiledExpr(e => fn(e) == 0.0 ? 1.0 : 0.0);
                }
                if (MatchSingle('~'))
                {
                    var u = ParseUnary();
                    if (u.IsConst) return new CompiledExpr(~(int)u.ConstVal);
                    var fn = u.ToFunc();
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
                    string str = ReadQuotedString();
                    return new CompiledExpr(str);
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
                        return CompileCall(ident, upper);

                    return CompileIdentifier(ident, upper);
                }

                m_pos++;
                return new CompiledExpr(0.0);
            }

            private CompiledExpr CompileCall(string name, string upper)
            {
                MatchSingle('(');

                if (upper is "COUNTINV" or "CHECKINVENTORY" or "FINDINVENTORY")
                {
                    string item = ReadStringOrIdent();
                    bool hasSecondArg = false;
                    var secondExpr = new CompiledExpr(0.0);
                    bool hasThirdArg = false;
                    var thirdExpr = new CompiledExpr(0.0);

                    if (MatchSingle(','))
                    {
                        hasSecondArg = true;
                        secondExpr = ParseOr();
                        if (upper == "CHECKINVENTORY" && MatchSingle(','))
                        {
                            hasThirdArg = true;
                            thirdExpr = ParseOr();
                        }
                    }

                    while (m_pos < m_s.Length && !MatchSingle(')'))
                        m_pos++;
                    if (string.IsNullOrEmpty(item))
                        return new CompiledExpr(0.0);

                    if (upper == "CHECKINVENTORY" && hasSecondArg)
                    {
                        if (!hasThirdArg)
                        {
                            if (secondExpr.IsConst)
                            {
                                int constCount = (int)secondExpr.ConstVal;
                                return new CompiledExpr(e => EvalCheckInventoryHelper(e, item, constCount));
                            }
                            var countFn = secondExpr.ToFunc();
                            return new CompiledExpr(e => EvalCheckInventoryHelper(e, item, (int)countFn(e)));
                        }

                        if (secondExpr.IsConst && thirdExpr.IsConst)
                        {
                            int constCount = (int)secondExpr.ConstVal;
                            int constPtr = (int)thirdExpr.ConstVal;
                            return new CompiledExpr(e => EvalCheckInventoryHelper(ResolveExprPointerHelper(e, constPtr), item, constCount));
                        }
                        var cntFn = secondExpr.ToFunc();
                        var ptrFn = thirdExpr.ToFunc();
                        return new CompiledExpr(e => EvalCheckInventoryHelper(ResolveExprPointerHelper(e, (int)ptrFn(e)), item, (int)cntFn(e)));
                    }

                    if (!hasSecondArg)
                        return new CompiledExpr(e => EvalCountInvHelper(e, item));

                    if (secondExpr.IsConst)
                    {
                        int constPtr = (int)secondExpr.ConstVal;
                        return new CompiledExpr(e => EvalCountInvHelper(ResolveExprPointerHelper(e, constPtr), item));
                    }
                    var pFn = secondExpr.ToFunc();
                    return new CompiledExpr(e => EvalCountInvHelper(ResolveExprPointerHelper(e, (int)pFn(e)), item));
                }

                if (upper == "GETAMMOCAPACITY")
                {
                    string item = ReadStringOrIdent();
                    while (m_pos < m_s.Length && !MatchSingle(')'))
                        m_pos++;
                    if (string.IsNullOrEmpty(item))
                        return new CompiledExpr(0.0);
                    return new CompiledExpr(e => EvalGetAmmoCapacityHelper(e, item));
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

                if (upper is not ("RANDOM" or "RANDOM2" or "FRANDOM" or "FRANDOM2" or "RANDOMPICK"
                    or "COS" or "SIN" or "TAN" or "ASIN" or "ACOS" or "ATAN" or "ATAN2"
                    or "ABS" or "SQRT" or "CEIL" or "FLOOR" or "ROUND" or "EXP" or "LOG"
                    or "MIN" or "MAX" or "CLAMP" or "GETSPAWNHEALTH" or "GETCROUCHFACTOR"
                    or "ISPOINTEREQUAL" or "GETDISTANCE" or "GETANGLE" or "GETZAT"))
                {
                    var compiledArgs = ReadCompiledZScriptCallArgs();
                    string callName = name;
                    string callUpper = upper;
                    if (compiledArgs.Length == 0)
                        return new CompiledExpr(e => EvalZScriptOrActionCall(e, callName, callUpper, Array.Empty<object>()));
                    return new CompiledExpr(e =>
                    {
                        var evalArgs = new object[compiledArgs.Length];
                        for (int i = 0; i < compiledArgs.Length; i++)
                        {
                            var ca = compiledArgs[i];
                            if (ca.RawString != null)
                            {
                                evalArgs[i] = ca.RawString;
                            }
                            else
                            {
                                var v = ca.ValEval!(e);
                                evalArgs[i] = v.IsString ? (object)(v.Str ?? string.Empty) : v.Num;
                            }
                        }
                        return EvalZScriptOrActionCall(e, callName, callUpper, evalArgs);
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

            private CompiledArg[] ReadCompiledZScriptCallArgs()
            {
                SkipWs();
                if (MatchSingle(')'))
                    return Array.Empty<CompiledArg>();

                var result = new List<CompiledArg>(4);
                while (m_pos < m_s.Length)
                {
                    SkipWs();
                    if (m_pos >= m_s.Length)
                        break;
                    if (m_s[m_pos] == '"')
                    {
                        result.Add(new CompiledArg(ReadQuotedString()));
                    }
                    else
                    {
                        int argStart = m_pos;
                        int depth = 0;
                        bool inStr = false;
                        while (m_pos < m_s.Length)
                        {
                            char c = m_s[m_pos];
                            if (c == '"') inStr = !inStr;
                            else if (!inStr)
                            {
                                if (c == '(' || c == '[') depth++;
                                else if ((c == ')' || c == ']') && depth > 0) depth--;
                                else if (depth == 0 && (c == ',' || c == ')'))
                                    break;
                            }
                            m_pos++;
                        }
                        string rawArg = m_s.Slice(argStart, m_pos - argStart).ToString().Trim();
                        if (rawArg.Length > 0)
                        {
                            var sub = new DecorateExprCompiler(rawArg);
                            result.Add(new CompiledArg(sub.ParseOr().ToValFunc()));
                        }
                    }

                    SkipWs();
                    if (MatchSingle(')'))
                        break;
                    if (!MatchSingle(','))
                    {
                        while (m_pos < m_s.Length && m_s[m_pos] != ')') m_pos++;
                        MatchSingle(')');
                        break;
                    }
                }
                return result.Count == 0 ? Array.Empty<CompiledArg>() : result.ToArray();
            }

            private static CompiledExpr WrapUnary(CompiledExpr arg, Func<double, double> op)
            {
                var fn = arg.ToFunc();
                return new CompiledExpr(e => op(fn(e)));
            }

            private static CompiledExpr CompileIdentifier(string ident, string upper)
            {
                bool hasField = TryGetStandardActorField(upper, out var fieldKind, out bool isStandardGuard);
                double builtinConst = 0.0;
                bool hasBuiltin = !hasField && TryLookupBuiltinConstant(upper, out builtinConst);
                if (!hasField && (upper == "TRUE" || upper == "FALSE"))
                    return new CompiledExpr(builtinConst);

                if (hasField || hasBuiltin)
                {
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

                // Unknown identifier: may be a user var, DECORATE constant, ZScript constant,
                // or a paren-less zero-required-arg ZScript action method (e.g. PB_GetMagUnloaded, PressingFire).
                return new CompiledExpr(e =>
                {
                    if (e != null)
                    {
                        if (e.ScriptUserVars != null && e.ScriptUserVars.TryGetValue(ident, out double uv))
                            return new DecorateVal(uv);
                        if (e.Definition.DecorateConstants != null && e.Definition.DecorateConstants.TryGetValue(ident, out double dc))
                            return new DecorateVal(dc);
                        var globals = e.World.ArchiveCollection.Definitions.Decorate.GlobalConstants;
                        if (globals.Count > 0 && globals.TryGetValue(ident, out double dgc))
                            return new DecorateVal(dgc);
                        if (TryEvalZScriptIdentFallback(e, ident, out var zsVal))
                            return zsVal;
                    }
                    return new DecorateVal(0.0);
                });
            }
        }

        private static bool TryLookupBuiltinConstant(string upper, out double value)
        {
            switch (upper)
            {
                case "TRUE": value = 1.0; return true;
                case "FALSE": value = 0.0; return true;
                case "AAPTR_DEFAULT": value = 0; return true;
                case "AAPTR_NULL": value = 1; return true;
                case "AAPTR_TARGET": value = 2; return true;
                case "AAPTR_MASTER": value = 4; return true;
                case "AAPTR_TRACER": value = 8; return true;
                case "AAPTR_PLAYER_GETTARGET": value = 16; return true;
                case "AAPTR_PLAYER_GETCONVERSATION": value = 32; return true;
                case "AAPTR_PLAYER1": value = 64; return true;
                case "AAPTR_PLAYER2": value = 128; return true;
                case "AAPTR_PLAYER3": value = 256; return true;
                case "AAPTR_PLAYER4": value = 512; return true;
                case "AAPTR_PLAYER5": value = 1024; return true;
                case "AAPTR_PLAYER6": value = 2048; return true;
                case "AAPTR_PLAYER7": value = 4096; return true;
                case "AAPTR_PLAYER8": value = 8192; return true;
                case "AAPTR_FRIENDPLAYER": value = 16384; return true;
                case "AAPTR_GETLINETARGET": value = 32768; return true;
                case "RTF_AFFECTSOURCE": value = 1; return true;
                case "RTF_NOIMPACTDAMAGE": value = 2; return true;
                case "RTF_NOTMISSILE": value = 4; return true;
                case "RTF_THRUSTZ": value = 8; return true;
                case "CVF_RELATIVE": value = 1; return true;
                case "CVF_REPLACE": value = 2; return true;
                case "SMF_LOOK": value = 1; return true;
                case "SMF_PRECISE": value = 2; return true;
                case "SMF_CURSPEED": value = 4; return true;
                case "RGF_GIVESELF": value = 1; return true;
                case "RGF_PLAYERS": value = 2; return true;
                case "RGF_MONSTERS": value = 4; return true;
                case "RGF_OBJECTS": value = 8; return true;
                case "RGF_VOODOO": value = 16; return true;
                case "RGF_CORPSES": value = 32; return true;
                case "RGF_NOTARGET": value = 64; return true;
                case "RGF_NOTRACER": value = 128; return true;
                case "RGF_NOMASTER": value = 256; return true;
                case "RGF_CUBE": value = 512; return true;
                case "RGF_NOSIGHT": value = 1024; return true;
                case "RGF_MISSILES": value = 2048; return true;
                case "RGF_INCLUSIVE": value = 4096; return true;
                case "RGF_ITEMS": value = 8192; return true;
                case "CPXF_ANCESTOR": value = 8; return true;
                case "CPXF_DEADONLY": value = 16; return true;
                case "CPXF_EXACT": value = 32; return true;
                case "CPXF_LESSOREQUAL": value = 64; return true;
                case "CPXF_NOZ": value = 256; return true;
                case "CPXF_CHECKSIGHT": value = 512; return true;
                case "CPXF_SETTARGET": value = 1024; return true;
                case "CPXF_SETMASTER": value = 2048; return true;
                case "CPXF_SETTRACER": value = 4096; return true;
                case "CBF_NOLINES": value = 1; return true;
                case "CBF_SETTARGET": value = 2; return true;
                case "CBF_SETMASTER": value = 4; return true;
                case "CBF_SETTRACER": value = 8; return true;
                case "CBF_SETONPTR": value = 16; return true;
                case "CBF_DROPOFF": value = 32; return true;
                case "CBF_NOACTORS": value = 64; return true;
                case "CBF_ABSOLUTEANGLE": value = 128; return true;
                case "CBF_ABSOLUTEPOS": value = 256; return true;
                case "CBF_REPLACETARGET": value = 512; return true;
                case "CBF_REPLACEMASTER": value = 1024; return true;
                case "CBF_REPLACETRACER": value = 2048; return true;
                case "STYLE_NONE": value = 0; return true;
                case "STYLE_NORMAL": value = 1; return true;
                case "STYLE_FUZZY": value = 2; return true;
                case "STYLE_SOULTRANS": value = 3; return true;
                case "STYLE_OPTFUZZY": value = 4; return true;
                case "STYLE_STENCIL": value = 5; return true;
                case "STYLE_TRANSLUCENT": value = 64; return true;
                case "STYLE_ADD": value = 65; return true;
                case "STYLE_SHADED": value = 66; return true;
                case "STYLE_TRANSLUCENTSTENCIL": value = 67; return true;
                case "STYLE_SHADOW": value = 68; return true;
                case "STYLE_SUBTRACT": value = 69; return true;
                case "STYLE_ADDSTENCIL": value = 70; return true;
                case "STYLE_ADDSHADED": value = 71; return true;
                case "SPF_FORCECLAMP": value = 1; return true;
                case "SPF_INTERPOLATE": value = 2; return true;
                case "QF_RELATIVE": value = 1; return true;
                case "QF_SCALEDOWN": value = 2; return true;
                case "QF_SCALEUP": value = 4; return true;
                case "QF_MAX": value = 8; return true;
                case "QF_FULLINTENSITY": value = 16; return true;
                case "QF_WAVE": value = 32; return true;
                case "WARPF_ABSOLUTEOFFSET": value = 1; return true;
                case "WARPF_ABSOLUTEANGLE": value = 2; return true;
                case "WARPF_USECALLERANGLE": value = 4; return true;
                case "WARPF_NOCHECKPOSITION": value = 8; return true;
                case "WARPF_INTERPOLATE": value = 16; return true;
                case "WARPF_WARPINTERPOLATION": value = 32; return true;
                case "WARPF_COPYINTERPOLATION": value = 64; return true;
                case "WARPF_STOP": value = 128; return true;
                case "WARPF_TOFLOOR": value = 256; return true;
                case "WARPF_TESTONLY": value = 512; return true;
                case "WARPF_ABSOLUTEPOSITION": value = 1024; return true;
                case "WARPF_BOB": value = 2048; return true;
                case "WARPF_MOVEPTR": value = 4096; return true;
                case "WARPF_USEPTR": value = 8192; return true;
                case "WARPF_COPYVELOCITY": value = 16384; return true;
                case "WARPF_COPYPITCH": value = 32768; return true;
                case "FBF_USEAMMO": value = 1; return true;
                case "FBF_NORANDOM": value = 2; return true;
                case "FBF_EXPLICITANGLE": value = 4; return true;
                case "FBF_NOPITCH": value = 8; return true;
                case "FBF_NOFLASH": value = 16; return true;
                case "FBF_NORANDOMPUFFZ": value = 32; return true;
                case "CBAF_AIMFACING": value = 1; return true;
                case "CBAF_NORANDOM": value = 2; return true;
                case "CBAF_EXPLICITANGLE": value = 4; return true;
                case "CBAF_NOPITCH": value = 8; return true;
                case "CBAF_NORANDOMPUFFZ": value = 16; return true;
                case "CMF_AIMOFFSET": value = 1; return true;
                case "CMF_AIMDIRECTION": value = 2; return true;
                case "CMF_TRACKOWNER": value = 4; return true;
                case "CMF_CHECKTARGETDEAD": value = 8; return true;
                case "CMF_ABSOLUTEPITCH": value = 16; return true;
                case "CMF_OFFSETPITCH": value = 32; return true;
                case "CMF_SAVEPITCH": value = 64; return true;
                case "CMF_ABSOLUTEANGLE": value = 128; return true;
                case "CMF_BADPITCH": value = 256; return true;
                case "FPF_AIMATANGLE": value = 1; return true;
                case "FPF_TRANSFERTRANSLATION": value = 2; return true;
                case "FPF_NOAUTOAIM": value = 4; return true;
                case "CPF_USEAMMO": value = 1; return true;
                case "CPF_DAGGER": value = 2; return true;
                case "CPF_PULLIN": value = 4; return true;
                case "CPF_NORANDOMPUFFZ": value = 8; return true;
                case "CPF_NOTURN": value = 16; return true;
                case "RGF_SILENT": value = 1; return true;
                case "RGF_NOPIERCING": value = 2; return true;
                case "RGF_EXPLICITANGLE": value = 4; return true;
                case "RGF_FULLBRIGHT": value = 8; return true;
                case "RGF_CENTERZ": value = 16; return true;
                case "RGF_NORANDOMPUFFZ": value = 32; return true;
                case "SXF_TRANSFERTRANSLATION": value = 1; return true;
                case "SXF_ABSOLUTEPOSITION": value = 2; return true;
                case "SXF_ABSOLUTEANGLE": value = 4; return true;
                case "SXF_ABSOLUTEVELOCITY":
                case "SXF_ABSOLUTEMOMENTUM": value = 8; return true;
                case "SXF_SETMASTER": value = 16; return true;
                case "SXF_NOCHECKPOSITION": value = 32; return true;
                case "SXF_TELEFRAG": value = 64; return true;
                case "SXF_CLIENTSIDE": value = 128; return true;
                case "SXF_TRANSFERAMBUSHFLAG": value = 256; return true;
                case "SXF_TRANSFERPITCH": value = 512; return true;
                case "SXF_TRANSFERPOINTERS": value = 1024; return true;
                case "SXF_USEBLOODCOLOR": value = 2048; return true;
                case "SXF_CLEARCALLERTID": value = 4096; return true;
                case "SXF_MULTIPLYSPEED": value = 8192; return true;
                case "SXF_TRANSFERSCALE": value = 16384; return true;
                case "SXF_TRANSFERSPECIAL": value = 32768; return true;
                case "SXF_CLEARCALLERSPECIAL": value = 65536; return true;
                case "SXF_TRANSFERSTENCILCOL": value = 131072; return true;
                case "SXF_TRANSFERALPHA": value = 262144; return true;
                case "SXF_SETTARGET": value = 524288; return true;
                case "SXF_SETTRACER": value = 1048576; return true;
                case "SXF_NOPOINTERS": value = 2097152; return true;
                case "SXF_TRANSFERROLL": value = 4194304; return true;
                case "SXF_ISTARGET": value = 8388608; return true;
                case "SXF_ISMASTER": value = 16777216; return true;
                case "SXF_ISTRACER": value = 33554432; return true;
                case "SXF_ORIGINATOR": value = 67108864; return true;
                case "TIF_NOTAKEINFINITE": value = 1; return true;
                case "JLOSF_PROJECTILE": value = 1; return true;
                case "JLOSF_NOSIGHT": value = 2; return true;
                case "JLOSF_CLOSENOFOV": value = 4; return true;
                case "JLOSF_CLOSENOSIGHT": value = 8; return true;
                case "JLOSF_CLOSENOJUMP": value = 16; return true;
                case "JLOSF_DEADNOJUMP": value = 32; return true;
                case "JLOSF_CHECKMASTER": value = 64; return true;
                case "JLOSF_TARGETLOS": value = 128; return true;
                case "JLOSF_FLIPFOV": value = 256; return true;
                case "JLOSF_ALLYNOJUMP": value = 512; return true;
                case "JLOSF_COMBATANTONLY": value = 1024; return true;
                case "JLOSF_NOAUTOAIM": value = 2048; return true;
                case "CHF_FASTCHASE": value = 1; return true;
                case "CHF_NOPLAYACTIVE": value = 2; return true;
                case "CHF_NIGHTMAREFAST": value = 4; return true;
                case "CHF_RESURRECT": value = 8; return true;
                case "CHF_DONTMOVE": value = 16; return true;
                case "CHF_NORANDOMTURN": value = 32; return true;
                case "CHF_NODIRECTIONTURN": value = 64; return true;
                case "CHF_NOPOSTATTACKTURN": value = 128; return true;
                case "LOF_NOSIGHTCHECK": value = 1; return true;
                case "LOF_NOSOUNDCHECK": value = 2; return true;
                case "LOF_DONTCHASEGOAL": value = 4; return true;
                case "LOF_NOSEESOUND": value = 8; return true;
                case "LOF_FULLVOLSEESOUND": value = 16; return true;
                case "LOF_NOJUMP": value = 32; return true;
                case "PTROP_UNSAFETARGET": value = 1; return true;
                case "PTROP_UNSAFEMASTER": value = 2; return true;
                case "PTROP_NOSAFEGUARDS": value = 3; return true;
                case "CHAN_AUTO": value = 0; return true;
                case "CHAN_WEAPON": value = 1; return true;
                case "CHAN_VOICE": value = 2; return true;
                case "CHAN_ITEM": value = 3; return true;
                case "CHAN_BODY": value = 4; return true;
                case "CHAN_5": value = 5; return true;
                case "CHAN_6": value = 6; return true;
                case "CHAN_7": value = 7; return true;
                case "CHAN_LISTENERZ": value = 8; return true;
                case "CHAN_MAYBE_LOCAL": value = 16; return true;
                case "CHAN_UI": value = 32; return true;
                case "CHAN_NOPAUSE": value = 64; return true;
                case "CHAN_LOOP": value = 4096; return true;
                case "CHAN_OVERLAP": value = 8192; return true;
                case "CHAN_NOSTOP": value = 16384; return true;
                case "CHANF_DEFAULT": value = 0; return true;
                case "CHANF_LISTENERZ": value = 8; return true;
                case "CHANF_MAYBE_LOCAL": value = 16; return true;
                case "CHANF_IS3D": value = 32; return true;
                case "CHANF_NOPAUSE": value = 64; return true;
                case "CHANF_TRANSIENT": value = 128; return true;
                case "CHANF_LOOP": value = 256; return true;
                case "CHANF_OVERLAP": value = 512; return true;
                case "CHANF_LOCAL": value = 1024; return true;
                case "CHANF_UI": value = 2048; return true;
                case "CHANF_NOSTOP": value = 16384; return true;
                case "CHANF_LOOPING": value = 256 | 16384; return true;
                case "ATTN_NONE": value = 0; return true;
                case "ATTN_NORM": value = 1; return true;
                case "ATTN_IDLE": value = 1.001; return true;
                case "ATTN_STATIC": value = 3; return true;
                case "WRF_NOBOB": value = 1; return true;
                case "WRF_NOSWITCH": value = 2; return true;
                case "WRF_NOPRIMARY": value = 4; return true;
                case "WRF_NOSECONDARY": value = 8; return true;
                case "WRF_NOFIRE": value = 12; return true;
                case "WRF_ALLOWRELOAD": value = 16; return true;
                case "WRF_ALLOWZOOM": value = 32; return true;
                case "WRF_DISABLESWITCH": value = 64; return true;
                case "WRF_ALLOWUSER1": value = 128; return true;
                case "WRF_ALLOWUSER2": value = 256; return true;
                case "WRF_ALLOWUSER3": value = 512; return true;
                case "WRF_ALLOWUSER4": value = 1024; return true;
                case "WOF_KEEPX": value = 1; return true;
                case "WOF_KEEPY": value = 2; return true;
                case "WOF_ADD": value = 4; return true;
                case "WOF_INTERPOLATE": value = 8; return true;
                case "SWF_SELECTPRIORITY": value = 1; return true;
                case "ZOOM_INSTANT": value = 1; return true;
                case "ZOOM_NOSCALETURNING": value = 2; return true;
                case "FTF_REMOVE": value = 1; return true;
                case "FTF_CLAMP": value = 2; return true;
                case "BT_ATTACK": value = 1; return true;
                case "BT_USE": value = 2; return true;
                case "BT_JUMP": value = 4; return true;
                case "BT_CROUCH": value = 8; return true;
                case "BT_TURN180": value = 16; return true;
                case "BT_ALTATTACK": value = 32; return true;
                case "BT_RELOAD": value = 64; return true;
                case "BT_ZOOM": value = 128; return true;
                case "BT_SPEED": value = 256; return true;
                case "BT_STRAFE": value = 512; return true;
                case "BT_MOVERIGHT": value = 1024; return true;
                case "BT_MOVELEFT": value = 2048; return true;
                case "BT_BACK": value = 4096; return true;
                case "BT_FORWARD": value = 8192; return true;
                case "BT_RIGHT": value = 16384; return true;
                case "BT_LEFT": value = 32768; return true;
                case "BT_LOOKDOWN": value = 65536; return true;
                case "BT_LOOKUP": value = 131072; return true;
                case "BT_MOVEUP": value = 262144; return true;
                case "BT_MOVEDOWN": value = 524288; return true;
                case "BT_SHOWSCORES": value = 1048576; return true;
                case "BT_USER1": value = 2097152; return true;
                case "BT_USER2": value = 4194304; return true;
                case "BT_USER3": value = 8388608; return true;
                case "BT_USER4": value = 16777216; return true;
                case "XF_HURTSOURCE": value = 1; return true;
                case "XF_NOTMISSILE": value = 4; return true;
                case "XF_EXPLICITDAMAGETYPE": value = 8; return true;
                case "XF_NOSPLASH": value = 16; return true;
                case "XF_THRUSTZ": value = 32; return true;
                case "XF_THRUSTLESS": value = 64; return true;
                case "XF_NOALLIES": value = 128; return true;
                case "XF_CIRCULAR": value = 256; return true;
                case "XF_CIRCULARTHRUST": value = 512; return true;
                default: value = 0.0; return false;
            }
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

            public DecorateVal ParseOr()
            {
                DecorateVal val = ParseAnd();
                while (Match("||"))
                {
                    DecorateVal rhs = ParseAnd();
                    val = new DecorateVal((val.IsTruthy() || rhs.IsTruthy()) ? 1.0 : 0.0);
                }
                if (MatchSingle('?'))
                {
                    DecorateVal t = ParseOr();
                    MatchSingle(':');
                    DecorateVal f = ParseOr();
                    return val.IsTruthy() ? t : f;
                }
                return val;
            }

            private DecorateVal ParseAnd()
            {
                DecorateVal val = ParseBitOr();
                while (Match("&&"))
                {
                    DecorateVal rhs = ParseBitOr();
                    val = new DecorateVal((val.IsTruthy() && rhs.IsTruthy()) ? 1.0 : 0.0);
                }
                return val;
            }

            private DecorateVal ParseBitOr()
            {
                DecorateVal val = ParseBitXor();
                while (MatchSingle('|', '|'))
                    val = new DecorateVal((int)val.ToDouble() | (int)ParseBitXor().ToDouble());
                return val;
            }

            private DecorateVal ParseBitXor()
            {
                DecorateVal val = ParseBitAnd();
                while (MatchSingle('^'))
                    val = new DecorateVal((int)val.ToDouble() ^ (int)ParseBitAnd().ToDouble());
                return val;
            }

            private DecorateVal ParseBitAnd()
            {
                DecorateVal val = ParseEquality();
                while (MatchSingle('&', '&'))
                    val = new DecorateVal((int)val.ToDouble() & (int)ParseEquality().ToDouble());
                return val;
            }

            private DecorateVal ParseEquality()
            {
                DecorateVal val = ParseRelational();
                while (true)
                {
                    if (Match("=="))
                        val = new DecorateVal(DecorateVal.EqualsOp(val, ParseRelational(), ignoreCase: false) ? 1.0 : 0.0);
                    else if (Match("~=="))
                        val = new DecorateVal(DecorateVal.EqualsOp(val, ParseRelational(), ignoreCase: true) ? 1.0 : 0.0);
                    else if (Match("!="))
                        val = new DecorateVal(!DecorateVal.EqualsOp(val, ParseRelational(), ignoreCase: false) ? 1.0 : 0.0);
                    else
                        break;
                }
                return val;
            }

            private DecorateVal ParseRelational()
            {
                DecorateVal val = ParseShift();
                while (true)
                {
                    if (Match("<=")) val = new DecorateVal(val.ToDouble() <= ParseShift().ToDouble() ? 1.0 : 0.0);
                    else if (Match(">=")) val = new DecorateVal(val.ToDouble() >= ParseShift().ToDouble() ? 1.0 : 0.0);
                    else if (MatchSingle('<', '<')) val = new DecorateVal(val.ToDouble() < ParseShift().ToDouble() ? 1.0 : 0.0);
                    else if (MatchSingle('>', '>')) val = new DecorateVal(val.ToDouble() > ParseShift().ToDouble() ? 1.0 : 0.0);
                    else break;
                }
                return val;
            }

            private DecorateVal ParseShift()
            {
                DecorateVal val = ParseAdd();
                while (true)
                {
                    if (Match("<<")) val = new DecorateVal((int)val.ToDouble() << (int)ParseAdd().ToDouble());
                    else if (Match(">>")) val = new DecorateVal((int)val.ToDouble() >> (int)ParseAdd().ToDouble());
                    else break;
                }
                return val;
            }

            private DecorateVal ParseAdd()
            {
                DecorateVal val = ParseMul();
                while (true)
                {
                    if (MatchSingle('+')) val = new DecorateVal(val.ToDouble() + ParseMul().ToDouble());
                    else if (MatchSingle('-')) val = new DecorateVal(val.ToDouble() - ParseMul().ToDouble());
                    else break;
                }
                return val;
            }

            private DecorateVal ParseMul()
            {
                DecorateVal val = ParseUnary();
                while (true)
                {
                    if (MatchSingle('*')) val = new DecorateVal(val.ToDouble() * ParseUnary().ToDouble());
                    else if (MatchSingle('/'))
                    {
                        double d = ParseUnary().ToDouble();
                        val = new DecorateVal(Math.Abs(d) > 1e-12 ? val.ToDouble() / d : 0.0);
                    }
                    else if (MatchSingle('%'))
                    {
                        double d = ParseUnary().ToDouble();
                        val = new DecorateVal(Math.Abs(d) > 1e-12 ? val.ToDouble() % d : 0.0);
                    }
                    else break;
                }
                return val;
            }

            private DecorateVal ParseUnary()
            {
                if (MatchSingle('-')) return new DecorateVal(-ParseUnary().ToDouble());
                if (MatchSingle('+')) return ParseUnary();
                if (MatchSingle('!', '=')) return new DecorateVal(ParseUnary().IsTruthy() ? 0.0 : 1.0);
                if (MatchSingle('~')) return new DecorateVal(~(int)ParseUnary().ToDouble());
                return ParsePrimary();
            }

            private DecorateVal ParsePrimary()
            {
                SkipWs();
                if (m_pos >= m_s.Length)
                    return new DecorateVal(0.0);

                if (MatchSingle('('))
                {
                    DecorateVal val = ParseOr();
                    MatchSingle(')');
                    return val;
                }

                if (m_s[m_pos] == '"')
                {
                    string str = ReadQuotedString();
                    return new DecorateVal(str);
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
                            return new DecorateVal(hx);
                        return new DecorateVal(0.0);
                    }
                    while (m_pos < m_s.Length && (char.IsDigit(m_s[m_pos]) || m_s[m_pos] == '.'))
                        m_pos++;
                    if (double.TryParse(m_s.Slice(start, m_pos - start), NumberStyles.Float, CultureInfo.InvariantCulture, out double dv))
                        return new DecorateVal(dv);
                    return new DecorateVal(0.0);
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
                            int idx = (int)ParseOr().ToDouble();
                            MatchSingle(']');
                            if (upperIdent == "ARGS")
                            {
                                if (m_entity == null)
                                    return new DecorateVal(0.0);
                                return new DecorateVal(idx switch
                                {
                                    0 => m_entity.Args.Arg0,
                                    1 => m_entity.Args.Arg1,
                                    2 => m_entity.Args.Arg2,
                                    3 => m_entity.Args.Arg3,
                                    4 => m_entity.Args.Arg4,
                                    _ => 0.0
                                });
                            }
                            return new DecorateVal(m_entity?.GetUserArray(ident, idx) ?? 0.0);
                        }
                    }

                    if (PeekChar('('))
                        return EvalCall(ident);

                    return EvalIdentifier(ident);
                }

                m_pos++;
                return new DecorateVal(0.0);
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

            private DecorateVal EvalCall(string name)
            {
                MatchSingle('(');
                string upper = name.ToUpperInvariant();

                if (upper is "COUNTINV" or "CHECKINVENTORY" or "FINDINVENTORY")
                {
                    string item = ReadStringOrIdent();
                    int ptr = 0;
                    bool hasCountThreshold = false;
                    int reqCount = 1;
                    if (upper == "CHECKINVENTORY" && MatchSingle(','))
                    {
                        hasCountThreshold = true;
                        reqCount = (int)ParseOr().ToDouble();
                        if (MatchSingle(','))
                            ptr = (int)ParseOr().ToDouble();
                    }
                    else if (MatchSingle(','))
                    {
                        ptr = (int)ParseOr().ToDouble();
                    }
                    while (m_pos < m_s.Length && !MatchSingle(')'))
                        m_pos++;
                    var checkEnt = ResolveExprPointer(m_entity, ptr);
                    if (checkEnt == null || string.IsNullOrEmpty(item))
                        return new DecorateVal(0.0);
                    return new DecorateVal(hasCountThreshold
                        ? EvalCheckInventoryHelper(checkEnt, item, reqCount)
                        : EvalCountInvHelper(checkEnt, item));
                }

                if (upper == "GETAMMOCAPACITY")
                {
                    string item = ReadStringOrIdent();
                    while (m_pos < m_s.Length && !MatchSingle(')'))
                        m_pos++;
                    return new DecorateVal(EvalGetAmmoCapacityHelper(m_entity, item));
                }

                if (upper == "GETCVAR")
                {
                    string cvar = ReadStringOrIdent();
                    while (m_pos < m_s.Length && !MatchSingle(')'))
                        m_pos++;
                    return new DecorateVal(EvalCVar(m_entity, cvar));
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
                            acsArgs.Add(unchecked((uint)(int)ParseOr().ToDouble()));
                        else
                        {
                            while (m_pos < m_s.Length && m_s[m_pos] != ')') m_pos++;
                            MatchSingle(')');
                            break;
                        }
                    }
                    if (m_entity == null || string.IsNullOrEmpty(scriptName))
                        return new DecorateVal(0.0);
                    var threadInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(m_entity, null, true);
                    return new DecorateVal(m_entity.World.AcsExecutor.ScriptStartResult(scriptName, acsArgs.ToArray(), threadInfo));
                }

                if (upper == "ACS_EXECUTEWITHRESULT")
                {
                    int scriptNum = (int)ParseOr().ToDouble();
                    var acsArgs = new List<uint>(4);
                    while (m_pos < m_s.Length)
                    {
                        if (MatchSingle(')'))
                            break;
                        if (MatchSingle(','))
                            acsArgs.Add(unchecked((uint)(int)ParseOr().ToDouble()));
                        else
                        {
                            while (m_pos < m_s.Length && m_s[m_pos] != ')') m_pos++;
                            MatchSingle(')');
                            break;
                        }
                    }
                    if (m_entity == null)
                        return new DecorateVal(0.0);
                    var threadInfo = Helion.ACS.WorldExecutor.CreateThreadInfoData(m_entity, null, true);
                    return new DecorateVal(m_entity.World.AcsExecutor.ScriptStartResult((uint)scriptNum, acsArgs.ToArray(), threadInfo));
                }

                if (upper == "CHECKCLASS")
                {
                    string className = ReadStringOrIdent();
                    int ptr = 0;
                    bool matchSuper = false;
                    if (MatchSingle(','))
                        ptr = (int)ParseOr().ToDouble();
                    if (MatchSingle(','))
                        matchSuper = ParseOr().IsTruthy();
                    while (m_pos < m_s.Length && !MatchSingle(')'))
                        m_pos++;
                    var checkEnt = ResolveExprPointer(m_entity, ptr);
                    if (checkEnt == null || string.IsNullOrEmpty(className))
                        return new DecorateVal(0.0);
                    return new DecorateVal((matchSuper ? checkEnt.Definition.IsType(className) : checkEnt.Definition.Name.Equals(className, StringComparison.OrdinalIgnoreCase)) ? 1.0 : 0.0);
                }

                if (upper is not ("RANDOM" or "RANDOM2" or "FRANDOM" or "FRANDOM2" or "RANDOMPICK"
                    or "COS" or "SIN" or "TAN" or "ASIN" or "ACOS" or "ATAN" or "ATAN2"
                    or "ABS" or "SQRT" or "CEIL" or "FLOOR" or "ROUND" or "EXP" or "LOG"
                    or "MIN" or "MAX" or "CLAMP" or "GETSPAWNHEALTH" or "GETCROUCHFACTOR"
                    or "ISPOINTEREQUAL" or "GETDISTANCE" or "GETANGLE" or "GETZAT"))
                {
                    var rawArgs = ReadRawZScriptCallArgs();
                    return EvalZScriptOrActionCall(m_entity, name, upper, rawArgs);
                }

                var callArgs = new List<double>(4);
                SkipWs();
                if (!MatchSingle(')'))
                {
                    while (m_pos < m_s.Length)
                    {
                        callArgs.Add(ParseOr().ToDouble());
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
                return new DecorateVal(upper switch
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
                });
            }

            private List<object> ReadRawZScriptCallArgs()
            {
                var result = new List<object>(4);
                SkipWs();
                if (MatchSingle(')'))
                    return result;

                while (m_pos < m_s.Length)
                {
                    SkipWs();
                    if (m_pos >= m_s.Length)
                        break;
                    if (m_s[m_pos] == '"')
                    {
                        result.Add(ReadQuotedString());
                    }
                    else
                    {
                        // Parse nested expression up to top-level ',' or ')'
                        int argStart = m_pos;
                        int depth = 0;
                        bool inStr = false;
                        while (m_pos < m_s.Length)
                        {
                            char c = m_s[m_pos];
                            if (c == '"') inStr = !inStr;
                            else if (!inStr)
                            {
                                if (c == '(' || c == '[') depth++;
                                else if ((c == ')' || c == ']') && depth > 0) depth--;
                                else if (depth == 0 && (c == ',' || c == ')'))
                                    break;
                            }
                            m_pos++;
                        }
                        string rawArg = m_s.Slice(argStart, m_pos - argStart).ToString().Trim();
                        if (rawArg.Length > 0)
                        {
                            var sub = new DecorateExprEvaluator(rawArg, m_entity, m_localConsts, m_globalConsts);
                            var sv = sub.ParseOr();
                            result.Add(sv.IsString ? (object)(sv.Str ?? string.Empty) : sv.Num);
                        }
                    }

                    SkipWs();
                    if (MatchSingle(')'))
                        break;
                    if (!MatchSingle(','))
                    {
                        while (m_pos < m_s.Length && m_s[m_pos] != ')') m_pos++;
                        MatchSingle(')');
                        break;
                    }
                }

                return result;
            }

            private static Entity? ResolveExprPointer(Entity? entity, int ptr) =>
                ResolveExprPointerHelper(entity, ptr);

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

            private DecorateVal EvalIdentifier(string ident)
            {
                if (m_localConsts != null && m_localConsts.TryGetValue(ident, out double lc))
                    return new DecorateVal(lc);
                if (m_entity != null)
                {
                    if (m_entity.ScriptUserVars != null && m_entity.ScriptUserVars.TryGetValue(ident, out double uv))
                        return new DecorateVal(uv);
                    if (m_entity.Definition.DecorateConstants != null && m_entity.Definition.DecorateConstants.TryGetValue(ident, out double dc))
                        return new DecorateVal(dc);
                }
                if (m_globalConsts != null && m_globalConsts.TryGetValue(ident, out double gc))
                    return new DecorateVal(gc);

                string upper = ident.ToUpperInvariant();
                bool hasField = TryGetStandardActorField(upper, out var fieldKind, out bool isStandardGuard);
                if (m_entity != null && !isStandardGuard &&
                    m_entity.World.ArchiveCollection.Definitions.Decorate.GlobalConstants.TryGetValue(ident, out double dgc))
                {
                    return new DecorateVal(dgc);
                }

                if (hasField)
                    return new DecorateVal(EvalActorField(m_entity, fieldKind));

                if (TryLookupBuiltinConstant(upper, out double builtinVal))
                    return new DecorateVal(builtinVal);

                if (TryEvalZScriptIdentFallback(m_entity, ident, out var zsVal))
                    return zsVal;

                return new DecorateVal(0.0);
            }
        }
    }
}
