using FluentAssertions;
using Helion.ZScript.Compiler;
using Helion.ZScript.Compiler.Ast;
using System.Collections.Generic;
using Xunit;

namespace Helion.Tests.Unit.ZScript;

public class CompilerFrontendTests
{
    [Fact(DisplayName = "Parse ZScript actor class with version, includes, defaults, states, anonymous blocks, and methods")]
    public void ParseActorClassAndIncludes()
    {
        const string root = """
            version "4.14"
            #include "sub/helper.zs"

            class VoxelImp : DoomImp replaces DoomImp
            {
                int spinTimer;
                Array<Actor> tracked;
                Map<String, int> counters;

                Default
                {
                    Health 60;
                    Radius 20;
                    Height 56;
                    Scale 1.0;
                    +SOLID;
                    -NOGRAVITY;
                    Monster;
                }

                States
                {
                Spawn:
                    TROO AB 10 Bright A_Look;
                    Loop;
                See:
                    TROO AABBCCDD 3
                    {
                        A_Chase();
                        if (health < 20)
                            return ResolveState("Pain");
                        return null;
                    }
                    Loop;
                Death.Fire:
                    TROO I 8;
                    Goto Super::Death + 1;
                }

                override void Tick()
                {
                    Super.Tick();
                    let [ok, val] = ComputePair(1, 2);
                    if (ok && (val & 3 == 3))
                        spinTimer += 1;
                }

                int, bool ComputePair(int a, int b = 5)
                {
                    Vector3 v = (1.0, 2.0, 3.0);
                    double d = v dot (0.0, 1.0, 0.0);
                    return a + b + int(d), true;
                }
            }
            """;

        const string helper = """
            enum MyFlags : uint8
            {
                MF_ONE = 1,
                MF_TWO = 2
            };
            const MAGIC = 42;
            """;

        var parser = new ZScriptParser(root, "zscript.zs", path => path == "sub/helper.zs" ? helper : null);
        var unit = parser.ParseCompilationUnit();

        parser.HasErrors.Should().BeFalse(string.Join("\n", parser.Diagnostics));
        unit.Version.Should().Be(new ZScriptVersion(4, 14, 0));
        unit.Declarations.Should().HaveCount(3);
        unit.Declarations[0].Should().BeOfType<ZScriptEnumDecl>();
        unit.Declarations[1].Should().BeOfType<ZScriptConstDecl>();

        var cls = unit.Declarations[2].Should().BeOfType<ZScriptClassDecl>().Subject;
        cls.Name.Should().Be("VoxelImp");
        cls.ParentName.Should().Be("DoomImp");
        cls.ReplacesName.Should().Be("DoomImp");
        cls.Members.Exists(m => m is ZScriptDefaultBlock).Should().BeTrue();
        cls.Members.Exists(m => m is ZScriptStatesBlock).Should().BeTrue();
        cls.Members.Exists(m => m is ZScriptMethodDecl md && md.Name == "ComputePair" && md.ReturnTypes.Count == 2).Should().BeTrue();
    }

    [Fact(DisplayName = "Bitwise operators bind tighter than comparisons per UZDoom zcc-parse.lemon")]
    public void BitwisePrecedenceMatchesUZDoom()
    {
        const string code = """
            class TestPrec
            {
                bool Check(int a, int b)
                {
                    return a & b == 1;
                }
            }
            """;

        var parser = new ZScriptParser(code, "prec.zs");
        var unit = parser.ParseCompilationUnit();

        parser.HasErrors.Should().BeFalse(string.Join("\n", parser.Diagnostics));
        var cls = (ZScriptClassDecl)unit.Declarations[0];
        var method = (ZScriptMethodDecl)cls.Members[0];
        var ret = (ZScriptReturnStmt)method.Body!.Statements[0];
        var bin = ret.Values[0].Should().BeOfType<BinaryExpr>().Subject;
        bin.Op.Should().Be(ZScriptBinaryOp.Equal);
        bin.Left.Should().BeOfType<BinaryExpr>().Which.Op.Should().Be(ZScriptBinaryOp.BitAnd);
    }

    [Fact(DisplayName = "Parse extend class, mixin class, EventHandler, and named call arguments")]
    public void ParseExtensionsMixinsAndNamedArgs()
    {
        const string code = """
            version "5.0.0"

            mixin class SpinHelper
            {
                void ApplySpin(double speed = 1.0)
                {
                    angle += speed;
                }
            }

            class VoxelHandler : EventHandler
            {
                mixin SpinHelper;

                override void WorldThingSpawned(WorldEvent e)
                {
                    if (e.Thing != null && e.Thing is "Actor")
                    {
                        let a = Actor(e.Thing);
                        a.A_SpawnItemEx("Clip", xofs: 8, flags: 1);
                    }
                }
            }

            extend class VoxelHandler
            {
                clearscope int GetMagic() const
                {
                    return 7 ** 2;
                }
            }
            """;

        var parser = new ZScriptParser(code, "handler.zs");
        var unit = parser.ParseCompilationUnit();

        parser.HasErrors.Should().BeFalse(string.Join("\n", parser.Diagnostics));
        unit.Declarations.Should().HaveCount(3);
        unit.Declarations[0].Should().BeOfType<ZScriptMixinDecl>();
        unit.Declarations[1].Should().BeOfType<ZScriptClassDecl>();
        var ext = unit.Declarations[2].Should().BeOfType<ZScriptClassDecl>().Subject;
        ext.Modifiers.HasFlag(ZScriptModifiers.Extension).Should().BeTrue();
    }
}
