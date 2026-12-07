using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// Snapshot coverage for the Kotlin application layer (issue #2207, <c>--layers application</c>). The runtime facts
/// (the handlers executed against an in-memory unit of work) live in <see cref="Conformance.KotlinConformanceTests"/>.
/// </summary>
public class KotlinApplicationLayerTests
{
    /// <summary>
    /// A command emitting a domain event, a returning command with a parameter-only precondition, a publishing
    /// command, a factory, a by-identity and a list query, and a service with a use case.
    /// </summary>
    internal const string Fixture = """
        context Sales {
          publishes OrderShipped
          integration event OrderShipped { orderId: OrderId }

          enum OrderStatus { Draft, Placed, Shipped }

          value Money {
            amount:   Decimal
            currency: String
            invariant amount >= 0   "amount cannot be negative"
          }

          aggregate Order root Order {
            repository {
              operations: getById, add, update
            }

            event OrderPlaced {
              orderId: OrderId
              total:   Money
            }

            entity Order identified by OrderId {
              customer:  CustomerId
              total:     Money
              discounts: Int = 0
              status:    OrderStatus = Draft

              command place {
                requires status == Draft   "order must be a draft to place"
                status -> Placed
                emit OrderPlaced(orderId: id, total: total)
              }

              command discount(amount: Int): Int {
                requires amount > 0   "discount must be positive"
                discounts -> discounts + amount
                result discounts
              }

              command ship {
                requires status == Placed   "only a placed order ships"
                status -> Shipped
                publish OrderShipped(orderId: id)
              }

              create open(customer: CustomerId, total: Money) {
                requires total.amount >= 0   "an order total cannot be negative"
                emit OrderPlaced(orderId: id, total: total)
              }
            }
          }

          readmodel OrderSummary from Order {
            id
            customer
            status
          }

          query OrderById(id: OrderId): OrderSummary
          query OrdersByStatus(status: OrderStatus): List<OrderSummary>

          service Checkout {
            usecase reprice(order: OrderId, total: Money): OrderId
          }
        }
        """;

    /// <summary>The Kotlin emitter with the application layer requested, as the CLI's <c>--layers application</c> does.</summary>
    internal static IEmitter Emitter(EmitterOptions? options = null) =>
        new KotlinEmitterProvider().Create((options ?? EmitterOptions.Empty) with { Layers = "domain,application" });

    private static bool IsApplicationFile(EmittedFile f) =>
        f.RelativePath.Contains("/application/", StringComparison.Ordinal) || f.RelativePath == "koine/runtime/Application.kt";

    [Fact]
    public Task Kotlin_application_layer_emits_requests_validators_handlers_and_wiring()
    {
        var result = new KoineCompiler().Compile(Fixture, Emitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        string App(string type) =>
            result.Files.Single(f => f.RelativePath == $"koine/generated/sales/application/{type}.kt").Contents;

        App("OrderPlaceHandler").ShouldContain("suspend fun handle(request: OrderPlaceRequest) {");
        App("OrderDiscountValidator").ShouldContain("if (!(request.amount > 0L)) add(\"discount must be positive\")");
        App("OrderByIdHandlerImpl").ShouldContain(") : OrderByIdHandler {");
        App("SalesHandlers").ShouldContain("class SalesHandlers(uow: UnitOfWork, dispatcher: DomainEventDispatcher) {");
        App("CheckoutApplication").ShouldContain("class CheckoutApplication : Checkout {");
        result.Files.ShouldContain(f => f.RelativePath == "koine/runtime/Application.kt");

        // Integration events reach the outbox before the commit; domain events are dispatched after it.
        var ship = App("OrderShipHandler");
        ship.IndexOf("uow.enqueue(integrationEvent)", StringComparison.Ordinal)
            .ShouldBeLessThan(ship.IndexOf("uow.saveChanges()", StringComparison.Ordinal));
        var place = App("OrderPlaceHandler");
        place.IndexOf("uow.saveChanges()", StringComparison.Ordinal)
            .ShouldBeLessThan(place.IndexOf("dispatcher.dispatch(event)", StringComparison.Ordinal));

        return Snapshot.Match(TestSupport.Render(result.Files.Where(IsApplicationFile)), "Snapshots");
    }

    [Fact]
    public void Kotlin_application_layer_is_off_by_default_and_leaves_the_domain_unchanged()
    {
        var plain = new KoineCompiler().Compile(Fixture, new KotlinEmitter());
        plain.Files.ShouldNotContain(f => IsApplicationFile(f));

        var domainOnly = new KoineCompiler().Compile(
            Fixture, new KotlinEmitterProvider().Create(EmitterOptions.Empty with { Layers = "domain" }));
        TestSupport.Render(domainOnly.Files).ShouldBe(TestSupport.Render(plain.Files));

        // The layer only adds files: every domain file is byte-identical with it on.
        var withApp = new KoineCompiler().Compile(Fixture, Emitter());
        TestSupport.Render(withApp.Files.Where(f => !IsApplicationFile(f))).ShouldBe(TestSupport.Render(plain.Files));
    }

    [Fact]
    public void Kotlin_application_layer_follows_the_layer_first_layout()
    {
        var result = new KoineCompiler().Compile(
            Fixture, Emitter(EmitterOptions.Empty with { Layout = "layerFirst", EmitArchTest = true }));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var wiring = result.Files.Single(f => f.RelativePath == "koine/generated/application/sales/SalesHandlers.kt").Contents;
        wiring.ShouldContain("package koine.generated.application.sales");
        wiring.ShouldContain("import koine.generated.domain.sales.*");
        result.Files.ShouldContain(f => f.RelativePath == "tests/LayerBoundaryTest.kt");
    }

    [Fact]
    public void Kotlin_application_names_never_shadow_a_domain_type()
    {
        const string src = """
            context Sales {
              value OrderPlaceRequest { note: String }
              aggregate Order root Order {
                entity Order identified by OrderId {
                  placed: Bool = false
                  command place(request: OrderPlaceRequest) { placed -> true }
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, Emitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        result.Files.ShouldNotContain(f => f.RelativePath == "koine/generated/sales/application/OrderPlaceRequest.kt");
        var handler = result.Files.Single(f => f.RelativePath == "koine/generated/sales/application/OrderPlace2Handler.kt").Contents;
        handler.ShouldContain("suspend fun handle(request: OrderPlace2Request) {");
    }
}
