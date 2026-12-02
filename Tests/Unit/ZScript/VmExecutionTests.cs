using FluentAssertions;
using Helion.Maps.Specials;
using Helion.World.Entities;
using Helion.ZScript.Bindings;
using Helion.ZScript.Compiler;
using Helion.ZScript.Compiler.Ast;
using Helion.ZScript.Runtime;
using System;
using System.Globalization;
using Xunit;

namespace Helion.Tests.Unit.ZScript;

public class VmExecutionTests
{
    [Fact(DisplayName = "Actor args array writes update native special arguments")]
    public void ActorArgsArrayWritesToNativeArguments()
    {
        var compiler = new ZScriptCompiler(ZScriptNativeRegistry.RegisterAll);
        compiler.AddSource(
            "version \"4.14\"\nclass ArgsProbe : Actor { void SetRange() { args[3] = 128; } }",
            "args-probe.zs");
        var program = compiler.Compile();
        program.HasErrors.Should().BeFalse(string.Join("\n", program.Diagnostics));

        var vm = new ZScriptVm(program);
        var entity = new Entity
        {
            Args = new SpecialArgs(),
            Definition = new Helion.World.Entities.Definition.EntityDefinition(0, "ArgsProbe", null, ["Actor"])
        };
        var cls = program.FindClass("ArgsProbe")!;
        var instance = cls.CreateInstance(vm.Thinkers.AllocateObjectId(), entity);

        vm.InvokeMethod(cls.FindMethod("SetRange")!, instance, ReadOnlySpan<ZScriptValue>.Empty);

        entity.Args.Arg3.Should().Be(128);
    }

    [Fact(DisplayName = "Spotlight activation methods update the native dormant flag")]
    public void SpotlightActivationUpdatesDormantFlag()
    {
        var compiler = new ZScriptCompiler(ZScriptNativeRegistry.RegisterAll);
        compiler.AddSource(
            """
            version "4.14"
            class SpotlightProbe : Spotlight
            {
                override void Activate(Actor activator) { Super.Activate(activator); }
                override void DeActivate(Actor activator) { Super.DeActivate(activator); }
            }
            """,
            "spotlight-probe.zs");
        var program = compiler.Compile();
        program.HasErrors.Should().BeFalse(string.Join("\n", program.Diagnostics));

        var vm = new ZScriptVm(program);
        var cls = program.FindClass("SpotlightProbe")!;
        var entity = new Entity
        {
            Definition = new Helion.World.Entities.Definition.EntityDefinition(
                0, "SpotlightProbe", null, ["SpotlightProbe", "Spotlight", "PointLight", "DynamicLight", "Actor"])
        };
        var instance = cls.CreateInstance(vm.Thinkers.AllocateObjectId(), entity);
        var activator = new[] { ZScriptValue.Null };

        entity.Flags.SetDormant();
        vm.InvokeMethod(cls.FindMethod("Activate")!, instance, activator);
        entity.Flags.Dormant().Should().BeFalse();

        vm.InvokeMethod(cls.FindMethod("DeActivate")!, instance, activator);
        entity.Flags.Dormant().Should().BeTrue();
    }

    [Fact(DisplayName = "Execute arithmetic, loops, recursion, virtual/Super dispatch, and multi-return values")]
    public void ExecuteCoreLanguageFeatures()
    {
        const string code = """
            version "4.14"

            class BaseCalc
            {
                int bias;

                virtual int Compute(int x)
                {
                    return x + bias;
                }

                int Factorial(int n)
                {
                    if (n <= 1) return 1;
                    return n * Factorial(n - 1);
                }

                int, bool DivideSafe(int a, int b)
                {
                    if (b == 0) return 0, false;
                    return a / b, true;
                }
            }

            class DerivedCalc : BaseCalc
            {
                override int Compute(int x)
                {
                    return Super.Compute(x) * 2;
                }

                int RunSuite()
                {
                    bias = 5;
                    int sum = 0;
                    for (int i = 1; i <= 4; i++)
                        sum += i; // 10

                    let [q, ok] = DivideSafe(20, 4);
                    int bonus = ok ? q : 0; // 5

                    return Compute(sum) + Factorial(5) + bonus; // (10+5)*2 + 120 + 5 = 155
                }
            }
            """;

        var compiler = new ZScriptCompiler();
        compiler.AddSource(code, "calc.zs");
        var prog = compiler.Compile();
        prog.HasErrors.Should().BeFalse(string.Join("\n", prog.Diagnostics));

        var vm = new ZScriptVm(prog);
        var cls = prog.FindClass("DerivedCalc")!;
        var obj = cls.CreateInstance(vm.Thinkers.AllocateObjectId());
        var result = vm.InvokeMethod(cls.FindMethod("RunSuite")!, obj, ReadOnlySpan<ZScriptValue>.Empty);

        result.AsInt().Should().Be(155);
    }

    [Fact(DisplayName = "Execute Vector2/Vector3/Quat math, Array<T>, Map<K,V>, and String.Format")]
    public void ExecuteVectorsContainersAndStrings()
    {
        const string code = """
            version "4.14"

            class ContainerTest
            {
                Array<int> nums;
                Map<String, int> scores;

                String RunAll()
                {
                    nums.Push(10);
                    nums.Push(20);
                    nums.Push(30);
                    int total = 0;
                    foreach (v : nums)
                        total += v; // 60

                    scores.Insert("imp", 42);
                    int impScore = scores.CheckKey("imp") ? scores.Get("imp") : 0;

                    Vector3 a = (1.0, 0.0, 0.0);
                    Vector3 b = (0.0, 1.0, 0.0);
                    Vector3 c = a cross b; // (0, 0, 1)
                    double d = (c * 5.0).Length(); // 5.0

                    return String.Format("T=%d S=%d L=%d", total, impScore, int(d));
                }
            }
            """;

        var compiler = new ZScriptCompiler();
        compiler.AddSource(code, "containers.zs");
        var prog = compiler.Compile();
        prog.HasErrors.Should().BeFalse(string.Join("\n", prog.Diagnostics));

        var vm = new ZScriptVm(prog);
        var cls = prog.FindClass("ContainerTest")!;
        var obj = cls.CreateInstance(vm.Thinkers.AllocateObjectId());
        var res = vm.InvokeMethod(cls.FindMethod("RunAll")!, obj, ReadOnlySpan<ZScriptValue>.Empty);

        res.AsString().Should().Be("T=60 S=42 L=5");
    }

    [Fact(DisplayName = "Enforce UZDoom play/ui scope barrier at compile time")]
    public void ScopeBarrierRejectsUiCallingPlay()
    {
        const string code = """
            class ScopeTest
            {
                play void MutateWorld() {}

                ui void DrawOverlay()
                {
                    MutateWorld();
                }
            }
            """;

        var compiler = new ZScriptCompiler();
        compiler.AddSource(code, "scope.zs");
        var prog = compiler.Compile();

        prog.HasErrors.Should().BeTrue();
        prog.Diagnostics.Exists(d => d.Message.Contains("Scope violation", StringComparison.OrdinalIgnoreCase)).Should().BeTrue();
    }

    [Fact(DisplayName = "Instruction limit watchdog cleanly aborts infinite loops with ZScript stack trace")]
    public void InfiniteLoopAbortsCleanly()
    {
        const string code = """
            class HangTest
            {
                void LoopForever()
                {
                    while (true) {}
                }
            }
            """;

        var compiler = new ZScriptCompiler();
        compiler.AddSource(code, "hang.zs");
        var prog = compiler.Compile();
        prog.HasErrors.Should().BeFalse();

        var vm = new ZScriptVm(prog) { InstructionLimit = 1000 };
        var cls = prog.FindClass("HangTest")!;
        var obj = cls.CreateInstance(vm.Thinkers.AllocateObjectId());

        Action act = () => vm.InvokeMethod(cls.FindMethod("LoopForever")!, obj, ReadOnlySpan<ZScriptValue>.Empty);
        act.Should().Throw<ZScriptVmAbortException>().WithMessage("*instruction limit*");
    }

    [Fact(DisplayName = "Wave 5: Register recycling, default.field, Map/Array/String full API, operators, dynamic new/cast, swizzles, structs, nested structs, static fields, out/vararg, multi-return forwarding")]
    public void Wave5CompilerEmitterAndVmHardening()
    {
        // Build a large method with 100+ statements that would overflow 256 temp registers without recycling
        var bigBody = new System.Text.StringBuilder();
        bigBody.AppendLine("int acc = 0;");
        for (int i = 1; i <= 100; i++)
            bigBody.AppendLine(CultureInfo.InvariantCulture, $"acc = acc + ({i} * 2 - {i});");
        bigBody.AppendLine("return acc;");

        string code = $$"""
            version "4.14"

            struct Point
            {
                int x;
                int y;
            }

            class OuterA
            {
                struct Entry
                {
                    int v;
                    int Compute() { return v * 10; }
                }

                int TestNested()
                {
                    Entry e;
                    e.v = 3;
                    return e.Compute();
                }
            }

            class OuterB
            {
                struct Entry
                {
                    int v;
                    int Compute() { return v * 100; }
                }

                int TestNested()
                {
                    Entry e;
                    e.v = 3;
                    return e.Compute();
                }
            }

            class BaseItem : Actor
            {
                int power;
                property PowerLevel : power;
                static int sharedCounter;

                Default
                {
                    PowerLevel 77;
                    Health 250;
                    +NOGRAVITY;
                }

                States
                {
                Spawn:
                    VILE [\] (random(1, 4)) Bright;
                    Loop;
                }
            }

            class Wave5Probe : BaseItem
            {
                int BigMethod()
                {
                    {{bigBody}}
                }

                int, String InnerPair()
                {
                    return 99, "ok";
                }

                int, String ForwardPair()
                {
                    return InnerPair();
                }

                void MutateStruct(Point p)
                {
                    p.x = 999;
                }

                String RunWave5()
                {
                    // 1. Register recycling in 100-statement method (sum 1..100 = 5050)
                    int big = BigMethod();

                    // 2. default.field (property, default block, flag)
                    int defPow = default.power;
                    int defHp = default.Health;
                    bool defNoGrav = default.bNOGRAVITY;

                    // 3. Static fields
                    BaseItem.sharedCounter = 10;
                    sharedCounter += 5;

                    // 4. Contextual keywords as local vars + C-style cast + hex UL suffix
                    int state = 1;
                    state = state + 2;
                    double dCast = (double)int(3.9);
                    uint mask = 0x10UL;

                    // 5. Operators: <=>, <>=, <>, string <= > >=
                    int cmpLt = 2 <=> 5;
                    int cmpEq = 5 <=> 5;
                    int cmpGt = 9 <=> 5;
                    int cmpStr = "apple" <=> "banana";
                    bool neqAlias = (3 <> 4);
                    bool strOrd = ("a" <= "a") && ("b" > "a") && ("b" >= "b");
                    bool ordFloat = (1.5 <>= 2.5);

                    // 6. Map indexing, foreach (k, v : map), GetIfExists [v, ok], MapIterator, Copy/Move
                    Map<String, int> m;
                    m["a"] = 10;
                    m["b"] = 20;
                    int mapSum = 0;
                    foreach (k, v : m)
                        mapSum += v;
                    let [gotA, okA] = m.GetIfExists("a");
                    let [gotZ, okZ] = m.GetIfExists("z");
                    MapIterator<String, int> it;
                    it.Init(m);
                    int iterSum = 0;
                    while (it.Next())
                        iterSum += it.GetValue();

                    // 7. String s[i], in-place mutating methods, Split, Format width/precision/Name
                    String s = "  hello world  ";
                    s.StripLeftRight();
                    s.MakeUpper();
                    s.Replace("WORLD", "DOOM");
                    s.AppendFormat(" %04d %.2f %s", 7, 3.14159, 'ImpName');
                    int ch0 = s[0]; // 'H' = 72
                    Array<String> parts;
                    "a,b,,c".Split(parts, ",", 0);
                    int splitCnt = parts.Size(); // 3
                    int hexParsed = "0x1F".ToInt(0); // 31

                    // 8. Dynamic new(cls) / new(str) and Class<T>(str)
                    String clsName = "BaseItem";
                    class<BaseItem> resolvedCls = class<BaseItem>(clsName);
                    Object dyn1 = new(resolvedCls);
                    Object dyn2 = new(clsName);
                    bool dynOk = (dyn1 is "BaseItem") && (dyn2 is BaseItem);

                    // 9. Vector swizzles, LengthSquared, PlusZ, Quat AxisAngle/Inverse/Unit
                    Vector3 v3 = (3.0, 4.0, 5.0);
                    Vector2 sw = v3.zy; // (5, 4)
                    Vector3 v3b = (1.0, 2.0).PlusZ(3.0);
                    double lsq = (3.0, 4.0).LengthSquared(); // 25
                    Quat q = Quat.AxisAngle((0.0, 0.0, 1.0), 90.0);
                    Vector3 rot = q * (1.0, 0.0, 0.0); // ~(0, 1, 0)
                    Quat qi = q.Inverse();
                    Quat qid = q * qi; // ~(0,0,0,1)

                    // 10. static const local array, fixed array initializer, multi-dim fixed array
                    static const int LUT[] = { 2, 4, 6 };
                    int fixedArr[] = { 10, 20, 30 };
                    int grid[2][2] = { { 1, 2 }, { 3, 4 } };
                    int arrSum = LUT[2] + fixedArr[1] + grid[1][0] + grid[1][1]; // 6 + 20 + 3 + 4 = 33

                    // 11. Struct value-copy semantics
                    Point pt;
                    pt.x = 42;
                    Point ptCopy = pt;
                    ptCopy.x = 7;
                    MutateStruct(pt);

                    // 12. Array extended methods (PushV, Append, Move, Grow)
                    Array<int> a1;
                    a1.PushV(1, 2, 3);
                    Array<int> a2;
                    a2.PushV(4, 5);
                    a1.Append(a2);
                    int a1Sz = a1.Size(); // 5
                    Array<int> a3;
                    a3.Move(a2);
                    int a2AfterMove = a2.Size(); // 0
                    int a3Sz = a3.Size(); // 2

                    // 13. Multi-return forwarding
                    let [fNum, fStr] = ForwardPair();

                    return String.Format(
                        "big=%d def=%d/%d/%d st=%d state=%d/%d/%d cmp=%d/%d/%d/%d/%d/%d/%d map=%d/%d/%d/%d/%d/%d str=[%s|%d|%d|%d] dyn=%d vec=%d/%d/%d/%d/%d arr=%d pt=%d/%d a=%d/%d/%d fwd=%d/%s",
                        big, defPow, defHp, defNoGrav ? 1 : 0, sharedCounter, state, int(dCast), int(mask),
                        cmpLt, cmpEq, cmpGt, cmpStr, neqAlias ? 1 : 0, strOrd ? 1 : 0, ordFloat ? 1 : 0,
                        mapSum, gotA, okA ? 1 : 0, gotZ, okZ ? 1 : 0, iterSum,
                        s, ch0, splitCnt, hexParsed, dynOk ? 1 : 0,
                        int(sw.x), int(v3b.z), int(lsq), int(round(rot.y)), int(round(qid.w)),
                        arrSum, pt.x, ptCopy.x, a1Sz, a2AfterMove, a3Sz, fNum, fStr);
                }
            }
            """;

        var compiler = new ZScriptCompiler(ZScriptNativeRegistry.RegisterAll);
        compiler.AddSource(code, "wave5.zs");
        var prog = compiler.Compile();
        prog.HasErrors.Should().BeFalse(string.Join("\n", prog.Diagnostics));

        var vm = new ZScriptVm(prog);
        var cls = prog.FindClass("Wave5Probe")!;
        var obj = cls.CreateInstance(vm.Thinkers.AllocateObjectId());
        var res = vm.InvokeMethod(cls.FindMethod("RunWave5")!, obj, ReadOnlySpan<ZScriptValue>.Empty);

        res.AsString().Should().Be(
            "big=5050 def=77/250/1 st=15 state=3/3/16 cmp=-1/0/1/-1/1/1/1 map=30/10/1/0/0/30 str=[HELLO DOOM 0007 3.14 ImpName|72|3|31] dyn=1 vec=5/3/25/1/1 arr=33 pt=42/7 a=5/0/2 fwd=99/ok");

        // Verify scoped nested struct method compilation (OuterA.Entry vs OuterB.Entry)
        var oa = prog.FindClass("OuterA")!;
        var ob = prog.FindClass("OuterB")!;
        vm.InvokeMethod(oa.FindMethod("TestNested")!, oa.CreateInstance(vm.Thinkers.AllocateObjectId()), ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(30);
        vm.InvokeMethod(ob.FindMethod("TestNested")!, ob.CreateInstance(vm.Thinkers.AllocateObjectId()), ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(300);
    }

    [Fact(DisplayName = "Wave 5: Mixin cycle detection, native out params, VarArg named args, and null-safe VM abort")]
    public void Wave5CycleDetectionNativeOutAndNullSafety()
    {
        // 1. Mixin cycle produces error diagnostic instead of hanging
        const string cyclicCode = """
            mixin class MixA { mixin MixB; }
            mixin class MixB { mixin MixA; }
            class Host { mixin MixA; }
            """;
        var cycCompiler = new ZScriptCompiler();
        cycCompiler.AddSource(cyclicCode, "cycle.zs");
        var cycProg = cycCompiler.Compile();
        cycProg.HasErrors.Should().BeTrue();
        cycProg.Diagnostics.Exists(d => d.Message.Contains("Cyclic mixin", StringComparison.OrdinalIgnoreCase)).Should().BeTrue();

        // 2. Native out parameter writeback & VarArg named args
        var compiler = new ZScriptCompiler(prog =>
        {
            var hostCls = new ZScriptClass("NativeHost");
            prog.Classes["NativeHost"] = hostCls;

            var outMethod = new ZScriptMethodInfo("ComputeOut", hostCls, [ZScriptType.Bool], ZScriptModifiers.Native | ZScriptModifiers.Static, ZScriptScope.Data);
            outMethod.Parameters.Add(new ZScriptParamInfo("input", ZScriptType.Int, ZScriptModifiers.None, null));
            outMethod.Parameters.Add(new ZScriptParamInfo("doubled", ZScriptType.Int, ZScriptModifiers.Out, null));
            outMethod.NativeImpl = (_, _, args, results, out rc) =>
            {
                results[0] = ZScriptValue.FromBool(true);
                results[1] = ZScriptValue.FromInt(args[0].AsLong() * 2);
                rc = 2;
            };
            hostCls.MethodsByName["ComputeOut"] = outMethod;

            var vaMethod = new ZScriptMethodInfo("SumVar", hostCls, [ZScriptType.Int], ZScriptModifiers.Native | ZScriptModifiers.Static | ZScriptModifiers.VarArg, ZScriptScope.Data);
            vaMethod.Parameters.Add(new ZScriptParamInfo("a", ZScriptType.Int, ZScriptModifiers.None, ZScriptValue.FromInt(1)));
            vaMethod.Parameters.Add(new ZScriptParamInfo("b", ZScriptType.Int, ZScriptModifiers.None, ZScriptValue.FromInt(2)));
            vaMethod.NativeImpl = (_, _, args, results, out rc) =>
            {
                long sum = 0;
                for (int i = 0; i < args.Length; i++)
                    sum += args[i].AsLong();
                results[0] = ZScriptValue.FromInt(sum);
                rc = 1;
            };
            hostCls.MethodsByName["SumVar"] = vaMethod;
        });

        compiler.AddSource("""
            class Probe
            {
                int TestNative()
                {
                    int outVal = 0;
                    bool ok = NativeHost.ComputeOut(21, outVal);
                    // Named param `b: 10` followed by vararg tail `100, 200` (default a=1) => 1 + 10 + 100 + 200 = 311
                    int va = NativeHost.SumVar(b: 10, 100, 200);
                    return (ok ? outVal : 0) + va; // 42 + 311 = 353
                }

                int TriggerNullObj()
                {
                    Probe p = null;
                    return p.TestNative();
                }
            }
            """, "native-out.zs");
        var prog = compiler.Compile();
        prog.HasErrors.Should().BeFalse(string.Join("\n", prog.Diagnostics));

        var vm = new ZScriptVm(prog);
        var cls = prog.FindClass("Probe")!;
        var inst = cls.CreateInstance(vm.Thinkers.AllocateObjectId());
        vm.InvokeMethod(cls.FindMethod("TestNative")!, inst, ReadOnlySpan<ZScriptValue>.Empty).AsInt().Should().Be(353);

        Action nullAct = () => vm.InvokeMethod(cls.FindMethod("TriggerNullObj")!, inst, ReadOnlySpan<ZScriptValue>.Empty);
        nullAct.Should().Throw<ZScriptVmAbortException>();
    }
}
