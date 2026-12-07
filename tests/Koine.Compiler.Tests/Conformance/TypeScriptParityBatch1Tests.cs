using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// TypeScript emitter parity batch 1 (epic #2099): snapshot + real-toolchain (tsc --strict / node)
/// coverage for the effort-S gaps closed together.
/// </summary>
public class TypeScriptParityBatch1Tests
{
    private const string NoToolchainNotice =
        "No TypeScript toolchain (tsc) available locally; check not run. " +
        "Install TypeScript (or set KOINE_TSC) — CI runs this for real.";

    private static CompilationResult Compile(string source)
    {
        var result = new KoineCompiler().Compile(source, new TypeScriptEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result;
    }

    private static string Find(CompilationResult result, string fileName) =>
        result.Files.Single(f => f.RelativePath.EndsWith(fileName, StringComparison.Ordinal)).Contents;

    private static void TypeChecks(CompilationResult result)
    {
        var check = TestSupport.TypeCheckTypeScript(result.Files);
        TestSupport.RequireOrSkip(check.ToolchainAvailable, NoToolchainNotice);
        check.Ok.ShouldBeTrue(string.Join("\n", check.Errors));
    }

    // ---- #2100 defensive copy of collection arguments -------------------------------------------

    private const string CollectionsFixture = """
        context Shop {
          value Basket {
            items: List<String>
            tags:  Set<String>
            notes: Map<String, Int>
            extra: List<String>?
          }
        }
        """;

    [Fact]
    public Task Collection_value_object_defensively_copies_its_arguments()
    {
        var result = Compile(CollectionsFixture);
        TypeChecks(result);
        return Verify(TestSupport.Render(result.Files)).UseDirectory("Snapshots");
    }

    [Fact]
    public void Mutating_the_callers_collection_does_not_change_the_instance()
    {
        var result = Compile(CollectionsFixture);

        const string driver = """
            import { Basket } from './Shop/value-objects/Basket';
            const items = ['a'];
            const tags = new Set(['t']);
            const notes = new Map([['n', 1]]);
            const b = new Basket(items, tags, notes);
            items.push('b'); tags.add('u'); notes.set('m', 2);
            console.log('copy=' + b.items.length + b.tags.size + b.notes.size);
            """;

        var run = TestSupport.RunTypeScript(result.Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoToolchainNotice);
        run.Ok.ShouldBeTrue(run.Stdout + string.Join("\n", run.Errors));
        run.Stdout.ShouldContain("copy=111");
    }
}
