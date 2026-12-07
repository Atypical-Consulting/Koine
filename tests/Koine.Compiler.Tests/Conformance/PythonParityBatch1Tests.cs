using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Emitter-parity batch 1 for Python (epic #2099): instantiable domain services (#2114), the
/// <c>@deprecated</c> decorator (#2115), the domain unit-of-work contract (#2116), the
/// <c>IntegrationEvent</c> marker (#2117), integration-event subscribers (#2118), the dedicated
/// shared-kernel package (#2120) and mypy over every template (#2126). Each snapshot is paired with a
/// real-toolchain fact (<c>mypy --strict</c>, and a <c>python</c> run where behaviour is asserted)
/// funneled through <see cref="TestSupport.RequireOrSkip"/>.
/// </summary>
public class PythonParityBatch1Tests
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

    // ---- #2114 domain services ----------------------------------------------------------------

    private const string ServicesSource = """
        context Pricing {
          service Rates { operation scale(amount: Decimal, rate: Decimal): Decimal = amount * rate }
          service Calc { operation run(a: Int): Int }
        }
        """;

    [Fact]
    public Task Domain_service_emits_a_plain_class_or_an_abc()
    {
        var files = Emit(ServicesSource);
        return Snapshot.Match(Render(files, "pricing/rates.py", "pricing/calc.py"), "Snapshots");
    }

    [Fact]
    public void Domain_service_is_instantiable_and_seams_are_abstract()
    {
        var files = Emit(ServicesSource);
        TypeChecks(files);
        Runs(files, """
            from decimal import Decimal
            from pricing.rates import Rates
            from pricing.calc import Calc

            assert Rates().scale(Decimal(2), Decimal(3)) == Decimal(6)
            try:
                Calc()  # type: ignore[abstract]
            except TypeError:
                pass
            else:
                raise AssertionError("an abstract seam service must not be instantiable")
            """);
    }

    // ---- #2115 @deprecated --------------------------------------------------------------------

    private const string DeprecatedSource = """
        context Sales {
          @deprecated("use Money") value OldMoney { amount: Decimal }
          value Line {
            @deprecated("use amount") legacy: Decimal
            amount: Decimal
          }
        }
        """;

    [Fact]
    public Task Deprecated_type_and_field_emit_the_decorator_and_a_docstring_note()
    {
        var files = Emit(DeprecatedSource);
        return Snapshot.Match(Render(files, "old_money.py", "line.py", "pyproject.toml"), "Snapshots");
    }

    [Fact]
    public void Deprecated_type_warns_at_runtime_and_typechecks()
    {
        var files = Emit(DeprecatedSource);
        TypeChecks(files);
        Runs(files, """
            import warnings
            from decimal import Decimal
            from sales.value_objects.old_money import OldMoney

            with warnings.catch_warnings(record=True) as caught:
                warnings.simplefilter("always")
                OldMoney(Decimal(1))
            assert any(issubclass(w.category, DeprecationWarning) for w in caught), "expected a DeprecationWarning"
            """);
    }

    [Fact]
    public void A_model_without_deprecation_declares_no_extra_dependency()
    {
        var files = Emit("context C { value V { a: Int } }");
        files.Single(f => f.RelativePath == "pyproject.toml").Contents.ShouldNotContain("typing_extensions");
        files.ShouldNotContain(f => f.Contents.Contains("deprecated", StringComparison.Ordinal));
    }

    // ---- #2116 unit-of-work contract ----------------------------------------------------------

    private const string UnitOfWorkSource = """
        context Ordering {
          aggregate Order root Order {
            entity Order identified by OrderId { total: Decimal }
          }
        }
        """;

    private static PythonEmitter InfraEmitter() => new(PythonInfrastructureSnapshotTests.InfraOptions);

    [Fact]
    public Task Unit_of_work_contract_is_emitted_in_the_domain_and_implemented_by_infrastructure()
    {
        var files = Emit(UnitOfWorkSource, InfraEmitter());
        return Snapshot.Match(Render(files, "ordering_unit_of_work.py", "infrastructure/unit_of_work.py"), "Snapshots");
    }

    [Fact]
    public void Infrastructure_unit_of_work_satisfies_the_domain_contract()
    {
        var files = Emit(UnitOfWorkSource, InfraEmitter());
        TypeChecks(files);
        Runs(files, """
            import asyncio
            from ordering.abstractions.ordering_unit_of_work import OrderingUnitOfWork
            from ordering.infrastructure.unit_of_work import UnitOfWork

            uow: OrderingUnitOfWork = UnitOfWork()
            asyncio.run(uow.save_changes())
            assert uow.orders is not None
            """);
    }

    // ---- #2117 IntegrationEvent marker + #2118 subscribers ------------------------------------

    private const string PubSubSource = """
        context Sales {
          publishes OrderPlaced
          integration event OrderPlaced {
            orderId:  OrderId
            total:    Decimal
          }
        }
        context Shipping {
          subscribes Sales.OrderPlaced
        }
        contextmap {
          Sales -> Shipping : open-host
        }
        """;

    [Fact]
    public Task Integration_event_subclasses_the_runtime_marker()
    {
        var files = Emit(PubSubSource);
        var runtime = files.Single(f => f.RelativePath == "koine_runtime.py").Contents;
        runtime.ShouldContain("class IntegrationEvent(Protocol):");
        return Snapshot.Match(Render(files, "sales/events/order_placed.py"), "Snapshots");
    }

    [Fact]
    public void Runtime_marker_is_absent_when_the_model_has_no_integration_event()
    {
        var files = Emit("context C { value V { a: Int } }");
        files.Single(f => f.RelativePath == "koine_runtime.py").Contents.ShouldNotContain("IntegrationEvent");
    }

    [Fact]
    public Task Subscriber_emits_a_handle_protocol_in_the_subscriber_context()
    {
        var files = Emit(PubSubSource);
        return Snapshot.Match(Render(files, "shipping/abstractions/handle_order_placed.py"), "Snapshots");
    }

    [Fact]
    public void Same_named_events_from_two_publishers_get_publisher_qualified_handlers()
    {
        var files = Emit(R14IntegrationEventsTests.SameNameCrossPublisher);
        files.Select(f => f.RelativePath).ShouldContain("fulfillment/abstractions/handle_sales_shipped.py");
        files.Select(f => f.RelativePath).ShouldContain("fulfillment/abstractions/handle_returns_shipped.py");
        files.Select(f => f.RelativePath).ShouldNotContain("fulfillment/abstractions/handle_shipped.py");
        TypeChecks(files);
    }

    [Fact]
    public void Marker_and_handler_typecheck_and_work_at_runtime()
    {
        var files = Emit(PubSubSource);
        TypeChecks(files);
        Runs(files, """
            import asyncio
            from decimal import Decimal
            from koine_runtime import IntegrationEvent
            from sales.events.order_placed import OrderPlaced
            from sales.value_objects.order_id import OrderId
            from shipping.abstractions.handle_order_placed import HandleOrderPlaced

            ev = OrderPlaced(OrderId("o1"), Decimal(5))
            marker: IntegrationEvent = ev
            assert marker.occurred_on.tzinfo is not None

            seen: list[OrderPlaced] = []

            class Handler:
                async def handle(self, event: OrderPlaced) -> None:
                    seen.append(event)

            handler: HandleOrderPlaced = Handler()
            asyncio.run(handler.handle(ev))
            assert seen == [ev]
            """);
    }

    // ---- #2120 shared kernel ------------------------------------------------------------------

    private const string KernelSource = """
        context Sales {
          value Money { amount: Decimal }
          value Quote { price: Money }
        }
        context Shipping {
          value Label { cost: Money }
        }
        contextmap {
          Sales <-> Shipping : shared-kernel { Money }
        }
        """;

    [Fact]
    public Task Shared_kernel_type_is_emitted_once_into_a_kernel_package()
    {
        var files = Emit(KernelSource);
        files.Count(f => f.RelativePath.EndsWith("/money.py", StringComparison.Ordinal)).ShouldBe(1);
        files.ShouldNotContain(f => f.RelativePath == "sales/value_objects/money.py");
        return Snapshot.Match(Render(files, "kernel/", "shipping/value_objects/label.py"), "Snapshots");
    }

    [Fact]
    public void Both_partners_import_the_kernel_type_and_typecheck()
    {
        var files = Emit(KernelSource);
        TypeChecks(files);
        Runs(files, """
            from decimal import Decimal
            from sales_shipping.kernel.value_objects.money import Money
            from sales.value_objects.quote import Quote
            from shipping.value_objects.label import Label

            m = Money(Decimal(1))
            assert Quote(m).price is m and Label(m).cost is m
            """);
    }

    // ---- #2126 template coverage --------------------------------------------------------------

    public static IEnumerable<object[]> Templates() => TemplatesValidationTests.TemplateFolders();

    [Theory]
    [MemberData(nameof(Templates))]
    public void Template_emits_python_that_typechecks(string folder)
    {
        var sources = Directory
            .EnumerateFiles(folder, "*.koi", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => new SourceFile(p, File.ReadAllText(p)))
            .ToList();
        var result = new KoineCompiler().Compile(sources, new PythonEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        TypeChecks(result.Files);
    }
}
