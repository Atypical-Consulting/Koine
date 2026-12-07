using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// Snapshot and structural coverage for the Kotlin infrastructure layer (issues #2211–#2213, <c>--layers infrastructure</c>):
/// in-memory repositories and the unit of work, the transactional outbox, pipeline behaviors and the composition root.
/// The <c>kotlinc</c> proof (the layer executed) lives in <see cref="Conformance.KotlinInfrastructureConformanceTests"/>.
/// </summary>
public class KotlinInfrastructureTests
{
    /// <summary>
    /// A publishing context whose repository carries every operation and list and single finders (parameters naming no
    /// property, a property of another type, and the repository's own <c>store</c>), and a non-publishing context with a
    /// versioned aggregate.
    /// </summary>
    internal const string Fixture = """
        context Sales {
          publishes OrderShipped
          integration event OrderShipped { orderId: OrderId }

          enum OrderStatus { Draft, Shipped }

          aggregate Order root Order {
            repository {
              operations: getById, add, update, remove
              find byStatus(status: OrderStatus): List<Order>
              find forCustomer(customer: CustomerId, note: String): Order
              find byStatusName(status: String): List<Order>
              find atStore(store: String): List<Order>
            }

            entity Order identified by OrderId {
              customer: CustomerId
              status:   OrderStatus = Draft

              command ship {
                requires status == Draft   "only a draft ships"
                status -> Shipped
                publish OrderShipped(orderId: id)
              }

              create open(customer: CustomerId) {
              }
            }
          }
        }

        context Stock {
          aggregate Stock root Item versioned {
            repository { operations: getById, add, update, remove }

            entity Item identified by ItemId {
              quantity: Int

              command restock(amount: Int) {
                quantity -> quantity + amount
              }

              create receive(quantity: Int) {
              }
            }
          }
        }
        """;

    /// <summary>The Kotlin emitter with the infrastructure layer requested, as the CLI's <c>--layers infrastructure</c> does.</summary>
    internal static IEmitter Emitter(EmitterOptions? options = null) =>
        new KotlinEmitterProvider().Create((options ?? EmitterOptions.Empty) with { Layers = "domain,infrastructure" });

    private static bool IsInfrastructureFile(EmittedFile f) =>
        f.RelativePath.Contains("/infrastructure/", StringComparison.Ordinal)
        || f.RelativePath is "koine/runtime/Infrastructure.kt" or "koine/runtime/Outbox.kt" or "koine/runtime/Pipeline.kt"
            or "koine/runtime/Application.kt";

    private static IReadOnlyList<EmittedFile> Compile(string source, IEmitter emitter)
    {
        var result = new KoineCompiler().Compile(source, emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static string File(IReadOnlyList<EmittedFile> files, string path) =>
        files.Single(f => f.RelativePath == path).Contents;

    [Fact]
    public Task Kotlin_infrastructure_layer_emits_repositories_unit_of_work_outbox_behaviors_and_composition_root()
    {
        var files = Compile(Fixture, Emitter());

        var repo = File(files, "koine/generated/sales/infrastructure/InMemoryOrderRepository.kt");
        repo.ShouldContain("import koine.generated.sales.*");
        repo.ShouldContain("class InMemoryOrderRepository(");
        repo.ShouldContain("fun byStatus(status: OrderStatus): List<Order> =\n        this.store.all().filter { candidate -> candidate.status == status }");
        // `note` names no Order property, so it stays in the signature but is not filtered on.
        repo.ShouldContain("this.store.all().firstOrNull { candidate -> candidate.customer == customer }");
        // A String `status` is not an OrderStatus, and a `store` parameter must not hide the repository's store.
        repo.ShouldContain("fun byStatusName(status: String): List<Order> =\n        this.store.all().filter { candidate -> true }");
        repo.ShouldContain("fun atStore(store: String): List<Order> =\n        this.store.all().filter { candidate -> true }");

        var uow = File(files, "koine/generated/sales/infrastructure/InMemoryUnitOfWork.kt");
        uow.ShouldContain("override val orders: OrderRepository = InMemoryOrderRepository(),");
        uow.ShouldContain("koine.runtime.OutboxMessage.of(integrationEvent)");
        File(files, "koine/generated/sales/infrastructure/IntegrationEventDispatcher.kt").ShouldContain("fun dispatchPending(): Int");

        // The non-publishing context gets no outbox; its versioned repository enforces the loaded version.
        File(files, "koine/generated/stock/infrastructure/InMemoryUnitOfWork.kt").ShouldNotContain("outbox");
        files.ShouldNotContain(f => f.RelativePath == "koine/generated/stock/infrastructure/IntegrationEventDispatcher.kt");
        File(files, "koine/generated/stock/infrastructure/InMemoryItemRepository.kt")
            .ShouldContain("throw koine.runtime.ConcurrencyConflictException(\"Item\", expected, actual)");

        // The composition root wires the unit of work over its own repositories; only a publishing one takes a handler.
        var sales = File(files, "koine/generated/sales/infrastructure/SalesInfrastructure.kt");
        sales.ShouldContain("    handler: koine.runtime.IntegrationEventHandler,\n");
        sales.ShouldContain("val unitOfWork: UnitOfWork = InMemoryUnitOfWork(orders, outbox)");
        sales.ShouldContain("val dispatcher: IntegrationEventDispatcher = IntegrationEventDispatcher(outbox, handler)");
        var stock = File(files, "koine/generated/stock/infrastructure/StockInfrastructure.kt");
        stock.ShouldNotContain("IntegrationEventHandler");
        stock.ShouldContain("val unitOfWork: UnitOfWork = InMemoryUnitOfWork(items)");
        File(files, "koine/generated/stock/infrastructure/TransactionBehavior.kt")
            .ShouldContain("class TransactionBehavior<C, R>(private val unitOfWork: UnitOfWork) : koine.runtime.PipelineBehavior<C, R>");
        File(files, "koine/runtime/Pipeline.kt").ShouldContain("fun interface PipelineBehavior<C, R>");
        File(files, "koine/runtime/Application.kt").ShouldContain("class ValidationException");

        return Snapshot.Match(TestSupport.Render(files.Where(IsInfrastructureFile)), "Snapshots");
    }

    /// <summary>Without the layer the output is byte-identical; with it, only infrastructure files are added.</summary>
    [Fact]
    public void Kotlin_infrastructure_layer_is_opt_in_and_purely_additive()
    {
        var plain = Compile(Fixture, new KotlinEmitter());
        plain.ShouldNotContain(f => IsInfrastructureFile(f));

        var withInfra = Compile(Fixture, Emitter());
        TestSupport.Render(withInfra.Where(f => !IsInfrastructureFile(f))).ShouldBe(TestSupport.Render(plain));
    }

    /// <summary>A model without an entity-rooted aggregate emits no infrastructure at all, runtime included.</summary>
    [Fact]
    public void Kotlin_infrastructure_layer_emits_nothing_without_an_aggregate()
    {
        var files = Compile("context Billing { value Money { amount: Decimal } }", Emitter());
        files.ShouldNotContain(f => IsInfrastructureFile(f));
    }

    /// <summary>A domain type named like an infrastructure type is not shadowed: the infrastructure name is suffixed.</summary>
    [Fact]
    public void Kotlin_infrastructure_layer_claims_names_a_domain_type_already_takes()
    {
        const string src = """
            context Sales {
              value InMemoryUnitOfWork { name: String }
              aggregate Order root Order {
                entity Order identified by OrderId { customer: CustomerId }
              }
            }
            """;
        var files = Compile(src, Emitter());
        files.ShouldContain(f => f.RelativePath == "koine/generated/sales/infrastructure/InMemoryUnitOfWork2.kt");
        File(files, "koine/generated/sales/infrastructure/SalesInfrastructure.kt")
            .ShouldContain("val unitOfWork: UnitOfWork = InMemoryUnitOfWork2(orders)");
    }

    /// <summary>Under the layer-first layout the layer lives in <c>&lt;base&gt;.infrastructure.&lt;context&gt;</c>.</summary>
    [Fact]
    public void Kotlin_infrastructure_layer_follows_the_layer_first_layout()
    {
        var files = Compile(Fixture, Emitter(EmitterOptions.Empty with { Layout = "layerFirst", EmitArchTest = true }));
        File(files, "koine/generated/infrastructure/sales/InMemoryOrderRepository.kt")
            .ShouldContain("package koine.generated.infrastructure.sales\n\nimport koine.generated.domain.sales.*");
    }
}
