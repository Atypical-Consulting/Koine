using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Emitter-parity batch 3 for Java (epic #2099): the layer-first layout + layer-boundary test (#2193) and
/// reference-only output / source maps (#2194). Each snapshot is paired with a real-toolchain fact
/// (<c>javac --release 17</c>, and a run where behaviour is asserted) funneled through
/// <see cref="TestSupport.RequireOrSkip"/>.
/// </summary>
public class JavaParityBatch3Tests
{
    private const string NoToolchain = "No usable JDK 17+ toolchain (javac >= 17) available; javac not run.";

    private const string Source = """
        context Ordering {
          value Money {
            amount:   Decimal
            currency: String
            invariant amount >= 0   "amount cannot be negative"
          }
          enum OrderStatus { Draft, Placed, Cancelled }
          aggregate Order root Order {
            repository { operations: getById, add, update }
            event OrderPlaced { orderId: OrderId  total: Money }
            entity Order identified by OrderId {
              total:  Money
              status: OrderStatus = Draft
              invariant total.amount >= 0   "order total cannot be negative"
              states status {
                Draft  -> Placed, Cancelled
                Placed
                Cancelled
              }
              command place {
                requires status == Draft   "only a draft order can be placed"
                emit OrderPlaced(orderId: id, total: total)
                status -> Placed
              }
            }
          }
        }
        """;

    private static IReadOnlyList<EmittedFile> Emit(IEmitter emitter)
    {
        var result = new KoineCompiler().Compile(Source, emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static string Render(IReadOnlyList<EmittedFile> files, params string[] pathContains) =>
        TestSupport.Render(files.Where(f => pathContains.Any(p => f.RelativePath.Contains(p, StringComparison.Ordinal))));

    private static IEmitter Create(EmitterOptions options) => new JavaEmitterProvider().Create(options);

    // ---- #2193 layer-first layout + architecture test -----------------------------------------

    private static IEmitter LayerFirst(bool archTest = true) =>
        Create(EmitterOptions.Empty with { Layout = "layerFirst", Layers = "domain,infrastructure", EmitArchTest = archTest });

    private static void Compiles(IReadOnlyList<EmittedFile> files, string? mainClass = null)
    {
        var r = TestSupport.CompileJava(files, mainClass);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchain);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    [Fact]
    public Task Layer_first_roots_the_tree_by_layer_and_emits_the_arch_test()
    {
        var files = Emit(LayerFirst());
        var paths = files.Select(f => f.RelativePath).ToList();
        paths.ShouldContain("koine/generated/domain/ordering/Order.java");
        paths.ShouldContain("koine/generated/infrastructure/ordering/InMemoryOrderRepository.java");
        paths.ShouldNotContain("koine/generated/ordering/Order.java");
        return Snapshot.Match(
            Render(files, "LayerBoundaryTest.java", "domain/ordering/OrderRepository.java", "infrastructure/ordering/InMemoryOrderRepository.java"),
            "Snapshots");
    }

    [Fact]
    public void Layer_first_compiles_and_the_arch_test_passes_then_fails_on_a_violation()
    {
        var files = Emit(LayerFirst());
        Compiles(files);

        const string driver = """
            public class Driver {
                public static void main(String[] args) {
                    koine.generated.architecture.LayerBoundaryTest.assertDomainDoesNotReferenceOuterLayers();
                    System.out.println("arch ok");
                }
            }
            """;
        var ok = TestSupport.RunJava(files, driver);
        TestSupport.RequireOrSkip(ok.ToolchainAvailable, NoToolchain);
        ok.Ok.ShouldBeTrue(string.Join("\n", ok.Errors));
        ok.Output.ShouldContain("arch ok");

        // a domain type holding an infrastructure type must make the test fail
        var leak = new EmittedFile(
            "koine/generated/domain/ordering/Leak.java",
            """
            package koine.generated.domain.ordering;

            public final class Leak {
                public koine.generated.infrastructure.ordering.InMemoryOrderRepository repository;
            }
            """);
        var test = files.Single(f => f.RelativePath.EndsWith("LayerBoundaryTest.java", StringComparison.Ordinal));
        var withLeak = test with
        {
            Contents = test.Contents.Replace(
                "DOMAIN_TYPES = {\n", "DOMAIN_TYPES = {\n            \"koine.generated.domain.ordering.Leak\",\n", StringComparison.Ordinal),
        };
        var bad = TestSupport.RunJava([.. files.Where(f => f != test), withLeak, leak], driver);
        bad.Ok.ShouldBeFalse();
        string.Join("\n", bad.Errors).ShouldContain("koine.generated.domain.ordering.Leak -> koine.generated.infrastructure.ordering.InMemoryOrderRepository");
    }

    [Fact]
    public void Layer_first_keeps_the_remap_and_default_layout_is_unchanged()
    {
        var remapped = Emit(Create(new EmitterOptions(
            new Dictionary<string, string> { ["Ordering"] = "com.acme.ordering" },
            Layout: "layerFirst", Layers: "domain,infrastructure")));
        remapped.Select(f => f.RelativePath).ShouldContain("com/acme/domain/ordering/Order.java");
        remapped.Select(f => f.RelativePath).ShouldContain("com/acme/infrastructure/ordering/InMemoryOrderRepository.java");
        remapped.ShouldNotContain(f => f.RelativePath.EndsWith("LayerBoundaryTest.java", StringComparison.Ordinal));

        var plain = Emit(Create(EmitterOptions.Empty with { Layers = "domain,infrastructure" }));
        plain.Select(f => f.RelativePath).ShouldContain("koine/generated/ordering/Order.java");
        plain.ShouldNotContain(f => f.RelativePath.Contains("/domain/", StringComparison.Ordinal) || f.RelativePath.StartsWith("tests/", StringComparison.Ordinal));
    }

    // ---- #2194 reference-only emit + source maps ----------------------------------------------

    private static IEmitter WithOptions(bool referenceOnly = false, bool sourceMaps = false) =>
        Create(EmitterOptions.Empty with { ReferenceOnly = referenceOnly, EmitSourceMaps = sourceMaps, Layers = "domain,infrastructure" });

    [Fact]
    public Task Reference_only_keeps_declarations_and_stubs_every_body()
    {
        var files = Emit(WithOptions(referenceOnly: true));
        return Snapshot.Match(Render(files, "ordering/Money.java", "ordering/Order.java", "ordering/InMemoryOrderRepository.java"), "Snapshots");
    }

    [Fact]
    public void Reference_only_compiles_and_stubs_throw_when_called()
    {
        var files = Emit(WithOptions(referenceOnly: true));
        Compiles(files);

        const string driver = """
            import koine.generated.ordering.*;
            import java.math.BigDecimal;

            public class Driver {
                public static void main(String[] args) {
                    // the declaration surface is intact...
                    if (Money.class.getRecordComponents().length != 2) throw new IllegalStateException("components");
                    // ...but the bodies are stubs: the invariant guard no longer runs and construction throws.
                    try {
                        new Money(BigDecimal.ONE, "EUR");
                    } catch (UnsupportedOperationException e) {
                        if (!e.getMessage().equals("reference-only")) throw new IllegalStateException(e.getMessage());
                        System.out.println("stub ok");
                        return;
                    }
                    throw new IllegalStateException("expected the reference-only stub to throw");
                }
            }
            """;
        var r = TestSupport.RunJava(files, driver);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchain);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
        r.Output.ShouldContain("stub ok");
    }

    [Fact]
    public void Reference_only_leaves_the_runtime_untouched()
    {
        var plain = Emit(Create(EmitterOptions.Empty with { Layers = "domain,infrastructure" }));
        var stubbed = Emit(WithOptions(referenceOnly: true));
        foreach (var runtime in plain.Where(f => f.RelativePath.StartsWith("koine/runtime/", StringComparison.Ordinal)))
        {
            stubbed.Single(f => f.RelativePath == runtime.RelativePath).Contents.ShouldBe(runtime.Contents);
        }
    }

    [Fact]
    public void Default_emit_has_no_stubs_and_no_source_maps()
    {
        var files = Emit(new JavaEmitter());
        files.ShouldNotContain(f => f.Contents.Contains("reference-only", StringComparison.Ordinal));
        files.ShouldNotContain(f => f.RelativePath.EndsWith(".map", StringComparison.Ordinal) || f.SourceMap != null);
    }

    [Fact]
    public Task Source_maps_add_a_sidecar_and_a_segment_per_type_file()
    {
        var files = Emit(WithOptions(sourceMaps: true));
        var money = files.Single(f => f.RelativePath == "koine/generated/ordering/Money.java");
        money.SourceMap.ShouldNotBeNull().ShouldHaveSingleItem().Source.Line.ShouldBe(2);
        money.Contents.ShouldEndWith("//# sourceMappingURL=Money.java.map\n");
        Compiles(files);
        return Snapshot.Match(Render(files, "Money.java.map", "ordering/Money.java"), "Snapshots");
    }

    /// <summary>
    /// Every shipped template still compiles under each new mode: layer-first + infrastructure + arch test
    /// (cross-package references resolve through the on-demand domain import), and reference-only with source maps.
    /// </summary>
    [Theory]
    [MemberData(nameof(TemplatesValidationTests.TemplateFolders), MemberType = typeof(TemplatesValidationTests))]
    public void Template_compiles_in_layer_first_and_reference_only_modes(string folder)
    {
        var sources = Directory
            .EnumerateFiles(folder, "*.koi", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => new SourceFile(p, File.ReadAllText(p)))
            .ToList();

        foreach (var emitter in new[]
                 {
                     LayerFirst(),
                     Create(EmitterOptions.Empty with { ReferenceOnly = true, EmitSourceMaps = true, Layers = "domain,infrastructure" }),
                 })
        {
            var result = new KoineCompiler().Compile(sources, emitter);
            result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();
            var r = TestSupport.CompileJava(result.Files);
            TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchain);
            r.Ok.ShouldBeTrue($"{Path.GetFileName(folder)}:\n" + string.Join("\n", r.Errors));
        }
    }

    /// <summary>A domain type sharing a simple name with a <c>java.lang</c> class must not make the infrastructure files' bare references ambiguous.</summary>
    [Fact]
    public void Layer_first_infrastructure_resolves_a_domain_type_named_like_a_java_lang_class()
    {
        const string model = """
            context Jobs {
              aggregate Process root Process {
                repository { operations: getById, add, update }
                entity Process identified by ProcessId {
                  title: String
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(model, LayerFirst());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        var repo = result.Files.Single(f => f.RelativePath == "koine/generated/infrastructure/jobs/InMemoryProcessRepository.java");
        repo.Contents.ShouldContain("import koine.generated.domain.jobs.Process;");
        Compiles(result.Files);
    }

    /// <summary>Only a leading-underscore variant of <c>version</c> collides with the generated token.</summary>
    [Fact]
    public void Versioned_root_does_not_reject_a_look_alike_member_name()
    {
        var result = new KoineCompiler().Compile(
            "context Sales { aggregate Loan root Loan versioned { entity Loan identified by LoanId { ver_sion: Int } } }", new JavaEmitter());
        result.Diagnostics.ShouldNotContain(d => d.Code == DiagnosticCodes.ReservedVersionMember);
    }
}
