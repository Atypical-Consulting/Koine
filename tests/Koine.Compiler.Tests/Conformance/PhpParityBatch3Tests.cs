using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>PHP parity batch 3 (epic #2099): layer-first layout + arch rule, reference-only + source maps, pipeline behaviors.</summary>
public class PhpParityBatch3Tests
{
    private const string NoToolchainNotice =
        "No usable PHP toolchain (phpstan) available; phpstan --level max type-check not run. " +
        "Install phpstan (or set KOINE_PHPSTAN) — CI runs this for real.";

    private const string Model = """
        context Shop {
          aggregate Order root Order {
            entity Order identified by OrderId { note: String  qty: Int  command bump { qty -> qty + 1 } }
          }
        }
        """;

    private static IReadOnlyList<EmittedFile> Emit(string source, EmitterOptions? options = null)
    {
        IEmitter emitter = options is null ? new PhpEmitter() : new PhpEmitterProvider().Create(options);
        var result = new KoineCompiler().Compile(source, emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static EmitterOptions Options(
        string? layout = null, bool archTest = false, bool referenceOnly = false, bool sourceMaps = false, string? layers = null) =>
        new(new Dictionary<string, string>(), Layout: layout, EmitArchTest: archTest, ReferenceOnly: referenceOnly,
            EmitSourceMaps: sourceMaps, Layers: layers);

    private static string Render(IEnumerable<EmittedFile> files) =>
        TestSupport.Render(files.Where(f => !f.RelativePath.StartsWith("Koine", StringComparison.Ordinal)
                                            && f.RelativePath is not ("composer.json" or "phpstan.neon")));

    private static void RunDriver(IEnumerable<EmittedFile> files, string driver)
    {
        var run = TestSupport.RunPhp(files, "<?php\ndeclare(strict_types=1);\nrequire __DIR__ . '/KoineRuntime.php';\n" +
            "spl_autoload_register(function (string $c): void { if (str_starts_with($c, 'Koine\\\\')) { $f = __DIR__ . '/src/' . str_replace('\\\\', '/', substr($c, 6)) . '.php'; if (is_file($f)) { require $f; } } });\n" + driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, "No PHP interpreter available; runtime check not run.");
        run.Ok.ShouldBeTrue(string.Join("\n", run.Errors));
    }

    private static void TypeChecks(IEnumerable<EmittedFile> files)
    {
        var lint = TestSupport.SyntaxCheckPhp(files);
        TestSupport.RequireOrSkip(lint.ToolchainAvailable, "No PHP interpreter available; syntax check not run.");
        lint.Ok.ShouldBeTrue(string.Join("\n", lint.Errors));

        var check = TestSupport.TypeCheckPhp(files);
        TestSupport.RequireOrSkip(check.ToolchainAvailable, NoToolchainNotice);
        check.Ok.ShouldBeTrue(string.Join("\n", check.Errors));
    }

    // #2144
    [Fact]
    public async Task Layer_first_layout_puts_the_layer_at_the_root_and_emits_the_deptrac_rule()
    {
        var files = Emit(Model, Options(layout: "layerFirst", archTest: true, layers: "infrastructure"));
        var paths = files.Select(f => f.RelativePath).ToList();
        paths.ShouldContain("src/Domain/Shop/Entities/Order.php");
        paths.ShouldContain("src/Infrastructure/Shop/ValidationBehavior.php");
        paths.ShouldContain("deptrac.yaml");
        paths.ShouldNotContain(p => p.StartsWith("src/Shop/", StringComparison.Ordinal));
        files.Single(f => f.RelativePath == "src/Domain/Shop/Entities/Order.php").Contents
            .ShouldContain("namespace Koine\\Domain\\Shop\\Entities;");
        await Snapshot.Match(Render(files), "Snapshots");

        // The architecture rule: no Domain file may reference the Infrastructure layer.
        foreach (var f in files.Where(f => f.RelativePath.StartsWith("src/Domain/", StringComparison.Ordinal)))
        {
            f.Contents.ShouldNotContain("Koine\\Infrastructure", customMessage: f.RelativePath);
        }

        RunDriver(files, """
            $o = new Koine\Domain\Shop\Entities\Order(new Koine\Domain\Shop\ValueObjects\OrderId('1'), 'n', 1);
            $o->bump();
            if ($o->qty !== 2) { fwrite(STDERR, "layer-first order did not run\n"); exit(1); }
            """);
        TypeChecks(files);
    }

    [Fact]
    public void Layer_first_is_off_by_default_and_the_arch_rule_needs_the_layout()
    {
        var plain = Emit(Model);
        plain.Select(f => f.RelativePath).ShouldContain("src/Shop/Entities/Order.php");
        Emit(Model, Options(archTest: true)).Select(f => f.RelativePath).ShouldNotContain("deptrac.yaml");
    }

    // #2145
    [Fact]
    public async Task Reference_only_stubs_method_bodies_and_stays_type_clean()
    {
        var files = Emit(Model, Options(referenceOnly: true));
        var order = files.Single(f => f.RelativePath == "src/Shop/Entities/Order.php").Contents;
        order.ShouldContain("throw new \\LogicException('reference-only');");
        order.ShouldNotContain("$this->qty + 1");
        await Snapshot.Match(Render(files), "Snapshots");
        RunDriver(files, """
            $o = new Koine\Shop\Entities\Order(new Koine\Shop\ValueObjects\OrderId('1'), 'n', 1);
            try { $o->bump(); fwrite(STDERR, "stub did not throw\n"); exit(1); } catch (\LogicException $e) { }
            """);
        TypeChecks(files);
    }

    [Fact]
    public async Task Source_maps_attach_a_declaration_segment_and_a_v3_sidecar()
    {
        var files = Emit(Model, Options(sourceMaps: true));
        var order = files.Single(f => f.RelativePath == "src/Shop/Entities/Order.php");
        order.SourceMap.ShouldNotBeNull();
        order.Contents.ShouldContain("// sourceMappingURL=Order.php.map");
        var map = files.Single(f => f.RelativePath == "src/Shop/Entities/Order.php.map").Contents;
        map.ShouldContain("\"version\":3");
        await Snapshot.Match(Render(files), "Snapshots");
        TypeChecks(files);
    }

    // #2141
    [Fact]
    public async Task Infrastructure_layer_emits_pipeline_behaviors_and_a_composition_root()
    {
        var files = Emit(Model, Options(layers: "infrastructure"));
        var paths = files.Select(f => f.RelativePath).ToList();
        paths.ShouldContain("src/Shop/Infrastructure/ValidationBehavior.php");
        paths.ShouldContain("src/Shop/Infrastructure/TransactionBehavior.php");
        paths.ShouldContain("src/Shop/Infrastructure/ShopInfrastructure.php");
        await Snapshot.Match(Render(files), "Snapshots");
        RunDriver(files, """
            $uow = new class implements Koine\Shop\Abstractions\ShopUnitOfWork {
                public int $commits = 0;
                public function orders(): Koine\Shop\Repositories\OrderRepository { throw new \LogicException('unused'); }
                public function commit(): void { $this->commits++; }
            };
            $reject = new class implements Koine\Runtime\Validator {
                public function validate(object $request): array { return ['bad request']; }
            };

            $infra = Koine\Shop\Infrastructure\ShopInfrastructure::compose($uow);
            $result = $infra->dispatch(new \stdClass(), static fn (object $r): string => 'done');
            if ($result !== 'done' || $uow->commits !== 1) { fwrite(STDERR, "transaction behavior did not commit once\n"); exit(1); }

            $rejecting = Koine\Shop\Infrastructure\ShopInfrastructure::compose($uow, [$reject]);
            try {
                $rejecting->dispatch(new \stdClass(), static fn (object $r): string => 'done');
                fwrite(STDERR, "validation did not reject\n"); exit(1);
            } catch (Koine\Runtime\ValidationException $e) {
                if ($e->errors !== ['bad request'] || $uow->commits !== 1) { fwrite(STDERR, "rejected request must not commit\n"); exit(1); }
            }
            """);
        TypeChecks(files);
    }

    [Fact]
    public void Infrastructure_layer_is_off_by_default()
    {
        Emit(Model).Select(f => f.RelativePath).ShouldNotContain(p => p.Contains("/Infrastructure/", StringComparison.Ordinal));
    }
}
