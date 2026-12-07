using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>#1857 — the hoisted <c>__result</c> local must not collide with a model-derived name.</summary>
public class ResultHoistTests
{
    [Fact]
    public void Default_name_when_nothing_collides() =>
        ResultHoist.LocalName([]).ShouldBe("__result");

    [Fact]
    public void Walks_the_ladder_past_every_taken_spelling()
    {
        ResultHoist.LocalName(["__result"]).ShouldBe("__result2");
        ResultHoist.LocalName(["__result", "__result2", "__result3"]).ShouldBe("__result4");
        ResultHoist.LocalName(["__RESULT"]).ShouldBe("__result"); // ordinal
    }

    private const string ParamVector = """
        context Billing {
          value InvoiceId { value: String }
          event Charged { amount: Decimal }
          aggregate Ledger root Invoice {
            entity Invoice identified by InvoiceId {
              total: Decimal = 0.00
              command charge(__result: Decimal): Decimal {
                total -> total + __result
                emit Charged(amount: __result)
                result __result
              }
            }
          }
        }
        """;

    private const string MemberVector = """
        context Billing {
          value InvoiceId { value: String }
          event Charged { amount: Decimal }
          aggregate Ledger root Invoice {
            entity Invoice identified by InvoiceId {
              __result: Decimal = 0.00
              command charge(delta: Decimal): Decimal {
                __result -> __result + delta
                emit Charged(amount: __result)
                result __result
              }
            }
          }
        }
        """;

    public static TheoryData<string> Targets() =>
        ["csharp", "typescript", "python", "php", "rust", "java", "kotlin"];

    private static IEmitter Create(string id) => id switch
    {
        "csharp" => new CSharpEmitter(),
        "typescript" => new TypeScriptEmitter(),
        "python" => new PythonEmitter(),
        "php" => new PhpEmitter(),
        "rust" => new RustEmitter(),
        "java" => new JavaEmitter(),
        _ => new KotlinEmitter(),
    };

    [Theory]
    [MemberData(nameof(Targets))]
    public void A_parameter_named_like_the_hoist_gets_a_derived_local(string target) =>
        EmitAll(ParamVector, target).ShouldContain("__result2");

    [Fact]
    public void A_member_named_like_the_hoist_gets_a_derived_local_in_csharp() =>
        EmitAll(MemberVector, "csharp").ShouldContain("var __result2 = ");

    private static string EmitAll(string source, string target)
    {
        CompileResult result = new KoineCompiler().Compile(source, Create(target));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return string.Join("\n", result.Files.Select(f => f.Contents));
    }
}
