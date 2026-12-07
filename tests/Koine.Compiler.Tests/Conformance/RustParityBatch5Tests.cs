using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Rust emitter parity batch 5 (epic #2099): the layer-first layout with its architecture test (#2174),
/// reference-only emit with source maps (#2175) and the dedicated shared-kernel module (#2167). Each fact
/// pins the emitted Rust and runs it for real through <c>cargo</c> where the toolchain is present.
/// </summary>
public class RustParityBatch5Tests
{
    private const string NoToolchainNotice =
        "No usable Rust toolchain (cargo, networked) available; compile not run.";

    private const string NoopTest = "#[test]\nfn noop() {}\n";

    private static readonly EmitterOptions LayerFirst = EmitterOptions.Empty with { Layout = "layerFirst", EmitArchTest = true };

    private static readonly EmitterOptions RefOnlyMaps = EmitterOptions.Empty with { ReferenceOnly = true, EmitSourceMaps = true };

    private static IReadOnlyList<EmittedFile> Emit(string src, EmitterOptions? options = null)
    {
        IEmitter emitter = options is null ? new RustEmitter() : new RustEmitterProvider().Create(options);
        var result = new KoineCompiler().Compile(src, emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static string File(IEnumerable<EmittedFile> files, string path) =>
        files.Single(f => f.RelativePath == path).Contents;

    private static void RunOrSkip(IEnumerable<EmittedFile> files, string integrationTest)
    {
        var r = TestSupport.RunRust(files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    private const string ShopModel = """
        context Sales {
          enum Status { Draft, Placed }
          value Money {
            amount: Decimal
            currency: String
            total: Decimal = amount * 2
            invariant amount >= 0 "negative"
          }
          entity Order identified by OrderId {
            status: Status = Draft
            qty: Int = 0
            double: Int = qty * 2
            invariant qty >= 0 "qty"
            command place(q: Int) {
              requires q > 0 "positive"
              qty -> q
              status -> Placed
            }
          }
          spec Big on Order = qty > 10
        }
        context Billing {
          value Charge {
            price: Sales.Money
            label: String
          }
        }
        """;

    // ---- #2174 layer-first layout + architecture test ----

    [Fact]
    public Task Layer_first_homes_every_context_under_a_domain_module_with_an_arch_test()
    {
        var files = Emit(ShopModel, LayerFirst);

        files.ShouldContain(f => f.RelativePath == "src/domain/sales.rs");
        files.ShouldContain(f => f.RelativePath == "src/domain/billing.rs");
        files.ShouldContain(f => f.RelativePath == "src/domain/mod.rs");
        files.ShouldNotContain(f => f.RelativePath == "src/sales.rs");
        files.ShouldContain(f => f.RelativePath == "tests/layers.rs");
        File(files, "src/lib.rs").ShouldContain("pub mod domain;");
        // A cross-context reference follows the layered path.
        File(files, "src/domain/billing.rs").ShouldContain("crate::domain::sales::Money");

        return Snapshot.Match(TestSupport.Render(files), "Snapshots");
    }

    [Fact]
    public void Default_layout_is_unchanged_and_emits_no_arch_test()
    {
        var plain = Emit(ShopModel);
        var viaProvider = Emit(ShopModel, EmitterOptions.Empty);
        TestSupport.Render(viaProvider).ShouldBe(TestSupport.Render(plain));
        plain.ShouldNotContain(f => f.RelativePath.StartsWith("tests/", StringComparison.Ordinal));
        plain.ShouldContain(f => f.RelativePath == "src/sales.rs");
    }

    [Fact]
    public void The_arch_test_requires_the_layer_first_layout()
    {
        var files = Emit(ShopModel, EmitterOptions.Empty with { EmitArchTest = true });
        files.ShouldNotContain(f => f.RelativePath == "tests/layers.rs");
    }

    [Fact]
    public void A_layer_first_crate_compiles_and_its_arch_test_passes()
    {
        RunOrSkip(Emit(ShopModel, LayerFirst), NoopTest);
    }

    /// <summary>
    /// The negative proof an architecture test needs: a domain module that REALLY depends on an outer layer
    /// (and still compiles) makes the generated test fail — so a green run is not vacuous.
    /// </summary>
    [Fact]
    public void The_arch_test_fails_when_a_domain_module_references_an_outer_layer()
    {
        var files = Emit(ShopModel, LayerFirst).ToList();
        files.Add(new EmittedFile("src/application.rs", "pub struct PlaceOrder;\n"));
        var lib = files.FindIndex(f => f.RelativePath == "src/lib.rs");
        files[lib] = files[lib] with { Contents = files[lib].Contents + "pub mod application;\n" };
        var sales = files.FindIndex(f => f.RelativePath == "src/domain/sales.rs");
        files[sales] = files[sales] with { Contents = files[sales].Contents + "\n#[allow(unused_imports)]\nuse crate::application::PlaceOrder;\n" };

        var r = TestSupport.RunRust(files, NoopTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeFalse("a domain module importing crate::application must fail the generated arch test");
        var output = string.Join("\n", r.Errors);
        output.ShouldContain("the_domain_layer_does_not_depend_on_an_outer_layer");
        output.ShouldContain("crate::application");
    }

    // ---- #2175 reference-only emit + source maps ----

    [Fact]
    public Task Reference_only_stubs_behaviors_and_source_maps_point_back_to_the_koi()
    {
        var files = Emit(ShopModel, RefOnlyMaps);
        var sales = File(files, "src/sales.rs");

        // Behaviors, derived members and specifications are stubbed; constructors keep their invariants.
        sales.ShouldContain("pub fn place(&mut self, q: i64) -> Result<(), DomainError> {\n        todo!(\"reference-only\")\n    }");
        sales.ShouldContain("pub fn big(x: &Order) -> bool {\n    todo!(\"reference-only\")\n}");
        sales.ShouldContain("pub fn new(amount: Decimal, currency: String) -> Result<Self, DomainError> {\n        if !(amount >= Decimal::from(0i64))");
        sales.ShouldContain("pub fn amount(&self) -> Decimal { self.amount }");
        sales.ShouldNotContain("self.status = Status::Placed");

        // The runtime keeps its real bodies.
        File(files, "src/koine_runtime.rs").ShouldNotContain("reference-only");

        // Source maps: a per-type segment on the file, a sidecar, and the pointer comment.
        var module = files.Single(f => f.RelativePath == "src/sales.rs");
        module.SourceMap.ShouldNotBeNull().ShouldNotBeEmpty();
        module.Contents.ShouldContain("// sourceMappingURL=sales.rs.map");
        files.ShouldContain(f => f.RelativePath == "src/sales.rs.map");

        return Snapshot.Match(TestSupport.Render(files), "Snapshots");
    }

    [Fact]
    public void Reference_only_without_source_maps_adds_no_sidecar_and_default_emit_is_untouched()
    {
        var refOnly = Emit(ShopModel, EmitterOptions.Empty with { ReferenceOnly = true });
        refOnly.ShouldNotContain(f => f.RelativePath.EndsWith(".map", StringComparison.Ordinal));
        File(Emit(ShopModel), "src/sales.rs").ShouldNotContain("reference-only");
    }

    [Fact]
    public void A_reference_only_crate_compiles_keeps_constructor_invariants_and_stubs_behaviors()
    {
        const string integrationTest =
            """
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::sales::{Money, Order, OrderId, Status};

            #[test]
            fn the_constructor_still_enforces_its_invariants() {
                assert!(Money::new(Decimal::from(-1), "EUR".to_string()).is_err());
                assert!(Money::new(Decimal::from(1), "EUR".to_string()).is_ok());
                assert!(Order::new(OrderId::new("o1"), None, Some(-3)).is_err());
                let order = Order::new(OrderId::new("o1"), None, Some(4)).expect("valid Order");
                assert_eq!(order.qty(), 4);
                assert_eq!(order.status(), Status::Draft);
            }

            #[test]
            #[should_panic(expected = "reference-only")]
            fn a_behavior_is_a_stub() {
                let mut order = Order::new(OrderId::new("o1"), None, None).expect("valid Order");
                let _ = order.place(2);
            }

            #[test]
            #[should_panic(expected = "reference-only")]
            fn a_derived_member_is_a_stub() {
                let order = Order::new(OrderId::new("o1"), None, None).expect("valid Order");
                let _ = order.double();
            }
            """;

        RunOrSkip(Emit(ShopModel, RefOnlyMaps), integrationTest);
    }

    [Fact]
    public void A_layer_first_reference_only_crate_compiles()
    {
        RunOrSkip(Emit(ShopModel, LayerFirst with { ReferenceOnly = true, EmitSourceMaps = true }), NoopTest);
    }

    private const string VersionedModel = """
        context Sales {
          aggregate Orders root Order versioned {
            entity Order identified by OrderId {
              total: Int
            }
          }
        }
        """;

    [Fact]
    public void Reference_only_keeps_a_versioned_roots_version_check_real()
    {
        const string integrationTest =
            """
            use koine_domain::sales::{Order, OrderId};

            #[test]
            fn the_version_builder_and_check_still_work() {
                let order = Order::new(OrderId::new("o1"), 3).expect("valid Order").with_version(2);
                assert_eq!(order.version(), 2);
                assert!(order.check_version(2).is_ok());
                assert!(order.check_version(1).is_err());
            }
            """;

        RunOrSkip(Emit(VersionedModel, RefOnlyMaps), integrationTest);
    }

    [Theory]
    [InlineData("pizzeria", false)]
    [InlineData("pizzeria", true)]
    [InlineData("ticketing", false)]
    [InlineData("ticketing", true)]
    public void A_real_template_compiles_reference_only_and_layer_first(string template, bool layerFirst)
    {
        if (FindTemplateDir(template) is not { } sources)
        {
            Assert.Skip($"{template} template not found from the test assembly; cargo check not run.");
            return;
        }

        var options = (layerFirst ? LayerFirst : EmitterOptions.Empty) with { ReferenceOnly = true, EmitSourceMaps = true };
        var result = new KoineCompiler().Compile(sources, new RustEmitterProvider().Create(options));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var check = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(check.ToolchainAvailable, NoToolchainNotice);
        check.Ok.ShouldBeTrue(string.Join("\n", check.Errors));
    }

    private static IReadOnlyList<SourceFile>? FindTemplateDir(string folder)
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (!Directory.Exists(Path.Combine(dir.FullName, ".git")) && !System.IO.File.Exists(Path.Combine(dir.FullName, ".git")))
            {
                continue;
            }

            var templateDir = Path.Combine(dir.FullName, "templates", folder);
            return Directory.Exists(templateDir)
                ? Directory
                    .EnumerateFiles(templateDir, "*.koi", SearchOption.AllDirectories)
                    .OrderBy(p => p, StringComparer.Ordinal)
                    .Select(p => new SourceFile(p, System.IO.File.ReadAllText(p)))
                    .ToList()
                : null;
        }

        return null;
    }

    // ---- #2167 shared-kernel module ----

    private const string KernelModel = """
        context Menu {
          enum Currency { EUR, USD }
          value Price { amount: Decimal  currency: Currency }
        }
        context Ordering {
          enum Currency { EUR, USD }
          entity Order identified by OrderId {
            currency: Currency = EUR
            command settle(c: Currency) { currency -> c }
          }
        }
        contextmap { Menu <-> Ordering : shared-kernel { Currency } }
        """;

    [Fact]
    public Task Shared_kernel_types_are_reached_through_a_dedicated_kernel_module()
    {
        var files = Emit(KernelModel);

        File(files, "src/menu__ordering_kernel.rs").ShouldContain("pub use crate::menu::Currency;");
        File(files, "src/lib.rs").ShouldContain("pub mod menu__ordering_kernel;");
        // Declared once, by the owner; the partner imports it from the kernel module.
        File(files, "src/menu.rs").ShouldContain("pub enum Currency");
        File(files, "src/ordering.rs").ShouldNotContain("pub enum Currency");
        File(files, "src/ordering.rs").ShouldContain("crate::menu__ordering_kernel::Currency");

        return Snapshot.Match(TestSupport.Render(files), "Snapshots");
    }

    [Fact]
    public void A_shared_kernel_crate_compiles_and_the_partner_uses_the_kernel_type()
    {
        const string integrationTest =
            """
            use koine_domain::menu__ordering_kernel::Currency;
            use koine_domain::ordering::{Order, OrderId};

            #[test]
            fn the_partner_settles_in_a_kernel_currency() {
                let mut order = Order::new(OrderId::new("o1"), None).expect("valid Order");
                assert_eq!(order.currency(), Currency::Eur);
                order.settle(Currency::Usd).expect("settled");
                assert_eq!(order.currency(), Currency::Usd);
            }
            """;

        RunOrSkip(Emit(KernelModel), integrationTest);
    }

    [Fact]
    public Task The_kernel_module_lives_under_the_domain_layer_when_layer_first()
    {
        var files = Emit(KernelModel, LayerFirst);

        File(files, "src/domain/menu__ordering_kernel.rs").ShouldContain("pub use crate::domain::menu::Currency;");
        File(files, "src/domain/mod.rs").ShouldContain("pub mod menu__ordering_kernel;");
        File(files, "src/domain/ordering.rs").ShouldContain("crate::domain::menu__ordering_kernel::Currency");

        var r = TestSupport.CompileRust(files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));

        return Snapshot.Match(TestSupport.Render(files), "Snapshots");
    }
}
