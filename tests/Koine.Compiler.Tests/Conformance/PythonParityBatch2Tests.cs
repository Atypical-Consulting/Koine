using Koine.Compiler.Diagnostics;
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

    // ---- #2243 predicate-name collisions and foreign spec targets ----------------------------

    private const string CollidingSpecSource = """
        context Shop {
          value Order    { total: Int }
          value Customer { enabled: Bool }
          spec IsActive on Order    = total > 0
          spec Active   on Customer = enabled
          spec HasTotal on Order    = total > 10
        }
        """;

    // KOI1007 rejects these cross-target collisions by default; a project that downgrades it must still
    // get two callable predicates rather than one silently shadowing the other.
    [Fact]
    public void Colliding_predicate_names_are_suffixed_with_their_target_and_both_stay_callable()
    {
        var result = new KoineCompiler().Compile(CollidingSpecSource, new PythonEmitter(),
            new DiagnosticFilterOptions(new Dictionary<string, string> { ["KOI1007"] = "warning" }));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        var files = result.Files;
        var module = files.Single(f => f.RelativePath == "shop/specifications.py").Contents;
        module.ShouldContain("def is_active_order(target: Order) -> bool:");
        module.ShouldContain("def is_active_customer(target: Customer) -> bool:");
        module.ShouldContain("def is_has_total(target: Order) -> bool:"); // no collision: name unchanged
        TypeChecks(files);
        Runs(files, """
            from shop.specifications import is_active_order, is_active_customer, is_has_total
            from shop.value_objects.order import Order
            from shop.value_objects.customer import Customer

            assert is_active_order(Order(5)) is True
            assert is_active_order(Order(0)) is False
            assert is_active_customer(Customer(True)) is True
            assert is_active_customer(Customer(False)) is False
            assert is_has_total(Order(11)) is True
            """);
    }

    private const string ForeignSpecSource = """
        context Catalog {
          value Price { amount: Int }
        }
        context Shop {
          import Catalog.{ Price }
          spec IsPricey on Price = amount > 100
        }
        """;

    [Fact]
    public void A_spec_on_an_imported_type_resolves_the_foreign_members()
    {
        var files = Emit(ForeignSpecSource);
        var module = files.Single(f => f.RelativePath == "shop/specifications.py").Contents;
        module.ShouldContain("return (target.amount > 100)");
        TypeChecks(files);
        Runs(files, """
            from shop.specifications import is_pricey
            from catalog.value_objects.price import Price

            assert is_pricey(Price(101)) is True
            assert is_pricey(Price(100)) is False
            """);
    }

    // ---- #2124 layer-first layout + architecture test -----------------------------------------

    private static PythonEmitter LayerFirst(bool archTest = true) =>
        (PythonEmitter)new PythonEmitterProvider().Create(new EmitterOptions(
            new Dictionary<string, string>(), Layout: "layerFirst", Layers: "domain,infrastructure", EmitArchTest: archTest));

    [Fact]
    public Task Layer_first_roots_the_tree_by_layer_and_emits_the_arch_test()
    {
        var files = Emit(PythonInfrastructureSnapshotTests.Fixture, LayerFirst());
        files.Select(f => f.RelativePath).ShouldContain("domain/sales/order.py");
        files.Select(f => f.RelativePath).ShouldContain("infrastructure/sales/order_repository_impl.py");
        files.ShouldNotContain(f => f.RelativePath.StartsWith("sales/", StringComparison.Ordinal));
        return Snapshot.Match(Render(files, "tests/test_layer_boundaries.py", "domain/sales/order.py", "infrastructure/sales/order_repository_impl.py"), "Snapshots");
    }

    [Fact]
    public void Layer_first_typechecks_and_the_arch_test_passes_then_fails_on_a_violation()
    {
        var files = Emit(PythonInfrastructureSnapshotTests.Fixture, LayerFirst());
        TypeChecks(files);
        var test = "from tests.test_layer_boundaries import test_domain_does_not_depend_on_outer_layers as t\nt()\n";
        Runs(files.Append(new EmittedFile("tests/__init__.py", "")).ToList(), test);

        // a domain module reaching into infrastructure must make the test fail
        var bad = files
            .Append(new EmittedFile("tests/__init__.py", ""))
            .Append(new EmittedFile("domain/sales/leak.py", "from infrastructure.sales import unit_of_work\n"))
            .ToList();
        var r = TestSupport.RunPython(bad, test);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoPython);
        r.Ok.ShouldBeFalse();
        string.Join("\n", r.Errors).ShouldContain("domain/sales/leak.py imports infrastructure.sales");
    }

    [Fact]
    public void Default_layout_is_unchanged_and_emits_no_arch_test()
    {
        var files = Emit(PythonInfrastructureSnapshotTests.Fixture);
        files.Select(f => f.RelativePath).ShouldContain("sales/order.py");
        files.ShouldNotContain(f => f.RelativePath.StartsWith("domain/", StringComparison.Ordinal) || f.RelativePath.StartsWith("tests/", StringComparison.Ordinal));
    }

    // ---- #2125 reference-only emit + source maps ----------------------------------------------

    private const string RefSource = """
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

    private static PythonEmitter WithOptions(bool referenceOnly = false, bool sourceMaps = false) =>
        (PythonEmitter)new PythonEmitterProvider().Create(new EmitterOptions(
            new Dictionary<string, string>(), ReferenceOnly: referenceOnly, EmitSourceMaps: sourceMaps));

    [Fact]
    public Task Reference_only_keeps_declarations_and_stubs_every_body()
    {
        var files = Emit(RefSource, WithOptions(referenceOnly: true));
        return Snapshot.Match(Render(files, "ordering/value_objects/money.py", "ordering/order.py"), "Snapshots");
    }

    [Fact]
    public void Reference_only_typechecks_and_stubs_throw_when_called()
    {
        var files = Emit(RefSource, WithOptions(referenceOnly: true));
        TypeChecks(files);
        Runs(files, """
            import dataclasses
            from ordering.value_objects.money import Money

            # the declaration surface is intact...
            assert [f.name for f in dataclasses.fields(Money)] == ["amount", "currency"]
            # ...but the bodies are stubs: the invariant guard no longer runs and construction raises.
            from decimal import Decimal
            try:
                Money(Decimal(1), "EUR")
            except NotImplementedError:
                pass
            else:
                raise SystemExit("expected the reference-only stub to raise NotImplementedError")
            """);
    }

    [Fact]
    public void Default_emit_has_no_stubs_and_no_source_maps()
    {
        var files = Emit(RefSource);
        files.ShouldNotContain(f => f.Contents.Contains("raise NotImplementedError", StringComparison.Ordinal));
        files.ShouldNotContain(f => f.RelativePath.EndsWith(".map", StringComparison.Ordinal) || f.SourceMap != null);
    }

    [Fact]
    public Task Source_maps_add_a_sidecar_and_a_segment_per_type_module()
    {
        var files = Emit(RefSource, WithOptions(sourceMaps: true));
        var money = files.Single(f => f.RelativePath == "ordering/value_objects/money.py");
        money.SourceMap.ShouldNotBeNull().ShouldHaveSingleItem().Source.Line.ShouldBe(2);
        money.Contents.ShouldEndWith("# sourceMappingURL=money.py.map\n");
        TypeChecks(files);
        return Snapshot.Match(Render(files, "money.py.map", "value_objects/money.py"), "Snapshots");
    }
}
