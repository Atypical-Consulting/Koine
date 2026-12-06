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
}
