using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>PHP parity batch 1 (epic #2099): one snapshot + phpstan fact per construct.</summary>
public class PhpParityBatch1Tests
{
    private const string NoToolchainNotice =
        "No usable PHP toolchain (phpstan) available; phpstan --level max type-check not run. " +
        "Install phpstan (or set KOINE_PHPSTAN) — CI runs this for real.";

    private static IReadOnlyList<EmittedFile> Emit(string source)
    {
        var result = new KoineCompiler().Compile(source, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    /// <summary>Snapshot text without the (large, shared) runtime/composer/phpstan scaffolding.</summary>
    private static string Render(IEnumerable<EmittedFile> files, bool withRuntime = false) =>
        TestSupport.Render(files.Where(f => withRuntime || f.RelativePath.StartsWith("src/", StringComparison.Ordinal)));

    private static void RunDriver(IEnumerable<EmittedFile> files, string driver)
    {
        var run = TestSupport.RunPhp(files, "<?php\ndeclare(strict_types=1);\nrequire __DIR__ . '/KoineRuntime.php';\n" + driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, "No PHP interpreter available; runtime check not run.");
        run.Ok.ShouldBeTrue(string.Join("\n", run.Errors));
    }

    private static void TypeChecks(IEnumerable<EmittedFile> files)
    {
        var lint = TestSupport.SyntaxCheckPhp(files);
        if (lint.ToolchainAvailable)
        {
            lint.Ok.ShouldBeTrue(string.Join("\n", lint.Errors));
        }

        var check = TestSupport.TypeCheckPhp(files);
        TestSupport.RequireOrSkip(check.ToolchainAvailable, NoToolchainNotice);
        check.Ok.ShouldBeTrue(string.Join("\n", check.Errors));
    }

    // #2127
    [Fact]
    public async Task Set_fields_are_deduplicated_in_the_constructor()
    {
        var files = Emit("""
            context Catalog {
              value Tag { label: String }
              value Product { tags: Set<String>  related: Set<Tag> }
              aggregate Item root Item { entity Item identified by ItemId { labels: Set<String> } }
            }
            """);
        var text = Render(files);
        text.ShouldContain("array_values(array_unique($tags, SORT_REGULAR))");
        await Snapshot.Match(text, "Snapshots");
        RunDriver(files, """
            require __DIR__ . '/src/Catalog/ValueObjects/Product.php';
            $p = new Koine\Catalog\ValueObjects\Product(['a', 'b', 'a'], []);
            if ($p->tags !== ['a', 'b']) { fwrite(STDERR, "set not de-duplicated\n"); exit(1); }
            """);
        TypeChecks(files);
    }
}
