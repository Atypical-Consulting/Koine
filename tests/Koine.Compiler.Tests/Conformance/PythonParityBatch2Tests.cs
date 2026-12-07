using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Emitter-parity batch 2 for Python (epic #2099): specifications (#2113), the layer-first layout +
/// architecture test (#2124) and reference-only output / source maps (#2125). Each snapshot is paired
/// with a real-toolchain fact (<c>mypy --strict</c>, and a <c>python</c> run where behaviour is
/// asserted) funneled through <see cref="TestSupport.RequireOrSkip"/>.
/// </summary>
public class PythonParityBatch2Tests
{
    private const string NoMypy = "No Python toolchain (mypy) available locally; type-check not run. CI runs this for real.";
    private const string NoPython = "No Python interpreter available locally; run not performed. CI runs this for real.";

    private static IReadOnlyList<EmittedFile> Emit(string source, PythonEmitter? emitter = null)
    {
        var result = new KoineCompiler().Compile(source, emitter ?? new PythonEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static void TypeChecks(IReadOnlyList<EmittedFile> files)
    {
        var r = TestSupport.TypeCheckPython(files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoMypy);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    private static void Runs(IReadOnlyList<EmittedFile> files, string driver)
    {
        var r = TestSupport.RunPython(files, driver);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoPython);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    private static string Render(IReadOnlyList<EmittedFile> files, params string[] pathContains) =>
        TestSupport.Render(files.Where(f => pathContains.Any(p => f.RelativePath.Contains(p, StringComparison.Ordinal))));

    // ---- #2113 specifications -----------------------------------------------------------------

    private const string SpecSource = """
        context Shop {
          value Order {
            lineCount: Int
            total:     Int
            invariant IsLarge  "order must be large"
          }
          spec HasLines  on Order = lineCount > 0
          spec IsLarge   on Order = HasLines && total > 1000
        }
        """;

    [Fact]
    public Task Specifications_emit_one_predicate_module_per_context()
    {
        var files = Emit(SpecSource);
        return Snapshot.Match(Render(files, "shop/specifications.py", "shop/value_objects/order.py"), "Snapshots");
    }

    [Fact]
    public void Specifications_typecheck_and_accept_or_reject_at_runtime()
    {
        var files = Emit(SpecSource);
        TypeChecks(files);
        Runs(files, """
            from shop.specifications import is_large, is_has_lines
            from shop.value_objects.order import Order
            from koine_runtime import DomainInvariantViolationError

            assert is_large(Order(1, 2000)) is True
            assert is_has_lines(Order(1, 2000)) is True
            # the specs are inlined into the invariant, so a non-large order is rejected at construction
            for lines, total in ((1, 1), (0, 2000)):
                try:
                    Order(lines, total)
                except DomainInvariantViolationError:
                    pass
                else:
                    raise SystemExit(f"expected a rejection for Order({lines}, {total})")
            """);
    }

    [Fact]
    public void A_model_without_specs_emits_no_specifications_module()
    {
        var files = Emit("context Shop { value Order { total: Int } }");
        files.ShouldNotContain(f => f.RelativePath.EndsWith("specifications.py", StringComparison.Ordinal));
    }
}
