using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Issue #1774: a chain of derived members whose bodies each reference their predecessor TWICE (the
/// clamp idiom) used to be re-inlined at every reference, so the emitted invariant guard grew O(2^N).
/// Each distinct derived member is now bound once, so growth is linear in the chain depth.
/// </summary>
public class DerivedMemberChainSizeTests
{
    private static string Model(int depth)
    {
        var levels = string.Concat(Enumerable.Range(1, depth).Select(i =>
        {
            var pred = i == 1 ? "base" : "d" + (i - 1);
            return $"    d{i}: Int = if {pred} > 0 then {pred} else 0\n";
        }));
        return $"context Chain {{\n  value Levels {{\n    base: Int\n{levels}    invariant d{depth} >= 0 \"non-negative\"\n  }}\n}}";
    }

    [Theory]
    [InlineData(5)]
    [InlineData(12)]
    public void Rust_guard_size_is_linear_in_chain_depth(int depth)
    {
        var result = new KoineCompiler().Compile(Model(depth), new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var total = result.Files.Sum(f => f.Contents.Length);
        total.ShouldBeLessThan(8000 + depth * 500);

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, "No usable Rust toolchain; compile not run.");
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    [Theory]
    [InlineData(5)]
    [InlineData(12)]
    public void CSharp_guard_size_is_linear_in_chain_depth_and_compiles(int depth)
    {
        var result = new KoineCompiler().Compile(Model(depth), new CSharpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        result.Files.Sum(f => f.Contents.Length).ShouldBeLessThan(20000 + depth * 600);

        var (_, errors) = TestSupport.Compile(result.Files);
        errors.ShouldBeEmpty();
    }

    // A derived member that can fault (division) is referenced twice, behind a short-circuit: it must
    // stay inline so `count == 0 ||` still protects it.
    private const string ShortCircuitModel = """
        context Stats {
          value Mean {
            count: Int
            total: Int
            avg:   Int = total / count
            invariant count == 0 || (avg > 0 && avg < 1000) "avg in range"
          }
        }
        """;

    [Fact]
    public void CSharp_faulting_derived_member_stays_behind_the_short_circuit()
    {
        var result = new KoineCompiler().Compile(ShortCircuitModel, new CSharpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        var (asm, errors) = TestSupport.Compile(result.Files);
        errors.ShouldBeEmpty();

        Type mean = asm!.GetType("Stats.Mean")!;
        Should.NotThrow(() => Activator.CreateInstance(mean, new object[] { 0, 5 }));
        Should.Throw<System.Reflection.TargetInvocationException>(
            () => Activator.CreateInstance(mean, new object[] { 1, 5000 }));
    }

    [Fact]
    public void Rust_faulting_derived_member_stays_behind_the_short_circuit()
    {
        var result = new KoineCompiler().Compile(ShortCircuitModel, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // The division must remain inline under the `||`, never hoisted into a `let` ahead of it.
        var rs = string.Concat(result.Files.Select(f => f.Contents));
        rs.ShouldNotContain("let avg =");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, "No usable Rust toolchain; compile not run.");
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }
}
