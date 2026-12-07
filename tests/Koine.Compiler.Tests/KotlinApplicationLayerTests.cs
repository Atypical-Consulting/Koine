using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// Snapshot coverage for the Kotlin application layer (issue #2207, <c>--layers application</c>). The runtime facts
/// (the handlers executed against an in-memory unit of work) live in <see cref="Conformance.KotlinApplicationConformanceTests"/>.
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
        var result = new KoineCompiler().Compile(ShadowFixture, Emitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        string App(string type) =>
            result.Files.Single(f => f.RelativePath == $"koine/generated/sales/application/{type}.kt").Contents;

        result.Files.ShouldNotContain(f => f.RelativePath == "koine/generated/sales/application/OrderPlaceRequest.kt");
        result.Files.ShouldNotContain(f => f.RelativePath == "koine/generated/sales/application/SalesHandlers.kt");
        result.Files.ShouldNotContain(f => f.RelativePath == "koine/generated/sales/application/DomainEventDispatcher.kt");
        App("OrderPlace2Handler").ShouldContain("suspend fun handle(request: OrderPlace2Request) {");
        App("OrderPlace2Handler").ShouldContain("private val dispatcher: DomainEventDispatcher2,");
        App("DomainEventDispatcher2").ShouldContain("interface DomainEventDispatcher2 {");
        App("SalesHandlers2").ShouldContain("class SalesHandlers2(uow: UnitOfWork, dispatcher: DomainEventDispatcher2) {");
    }

    /// <summary>Domain types named like every application type the layer would emit for <c>Order.place</c>.</summary>
    internal const string ShadowFixture = """
        context Sales {
          value OrderPlaceRequest { note: String }
          value SalesHandlers { note: String }
          value DomainEventDispatcher { note: String }
          aggregate Ordering root Order {
            event Placed { by: SalesHandlers }
            entity Order identified by OrderId {
              placed: Bool = false
              command place(request: OrderPlaceRequest, by: SalesHandlers, via: DomainEventDispatcher) {
                placed -> true
                emit Placed(by: by)
              }
            }
          }
        }
        """;

    /// <summary>
    /// The shapes the main fixture leaves out: an event-free aggregate whose repository has no <c>update</c>, a factory
    /// with no parameters, a command parameter named <c>id</c>, and a service with a bodyless operation and a void use case.
    /// </summary>
    internal const string EdgeFixture = """
        context Library {
          aggregate Shelving root Shelf {
            repository {
              operations: getById, add
            }

            entity Shelf identified by ShelfId {
              label: String = "main"
              books: Int = 0

              command stock(id: Int): Int {
                requires id > 0   "a book id is positive"
                books -> books + 1
                result books
              }

              create empty {}
            }
          }

          service Catalog {
            operation count(n: Int): Int
            usecase archive(shelf: ShelfId)
          }
        }
        """;

    [Fact]
    public void Kotlin_application_layer_follows_the_repository_operations_and_event_free_roots()
    {
        var result = new KoineCompiler().Compile(EdgeFixture, Emitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        string App(string type) =>
            result.Files.Single(f => f.RelativePath == $"koine/generated/library/application/{type}.kt").Contents;

        var stock = App("ShelfStockHandler");
        stock.ShouldNotContain(".update(");
        stock.ShouldNotContain("dispatcher");
        stock.ShouldContain("getById(request.aggregateId)");
        App("ShelfStockRequest").ShouldContain("val aggregateId: ShelfId,");
        App("ShelfEmptyRequest").ShouldContain("data object ShelfEmptyRequest");
        App("LibraryHandlers").ShouldContain("class LibraryHandlers(uow: UnitOfWork) {");
        App("CatalogApplication").ShouldContain("override fun count(n: Long): Long =");
        result.Files.ShouldNotContain(f => f.RelativePath.EndsWith("/DomainEventDispatcher.kt", StringComparison.Ordinal));
    }

    [Fact]
    public void Kotlin_application_layer_honours_a_package_remap_in_both_layouts()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal) { ["Sales"] = "com.acme.sales" };
        var plain = new KoineCompiler().Compile(Fixture, Emitter(new EmitterOptions(map)));
        plain.Files.Single(f => f.RelativePath == "com/acme/sales/application/SalesHandlers.kt").Contents
            .ShouldContain("package com.acme.sales.application");

        var layered = new KoineCompiler().Compile(Fixture, Emitter(new EmitterOptions(map) with { Layout = "layerFirst" }));
        layered.Files.Single(f => f.RelativePath == "com/acme/sales/application/SalesHandlers.kt").Contents
            .ShouldContain("import com.acme.sales.domain.*");
    }

    [Fact]
    public void Kotlin_arch_test_never_counts_an_application_package_as_domain()
    {
        const string src = """
            context Domain {
              aggregate Ledger root Entry {
                entity Entry identified by EntryId {
                  n: Int = 0
                  command bump { n -> n + 1 }
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, Emitter(EmitterOptions.Empty with { Layout = "layerFirst", EmitArchTest = true }));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        result.Files.ShouldContain(f => f.RelativePath == "koine/generated/application/domain/DomainHandlers.kt");
        var archTest = result.Files.Single(f => f.RelativePath == "tests/LayerBoundaryTest.kt").Contents;
        archTest.ShouldContain("\"koine.generated.domain.domain\",");
        archTest.ShouldNotContain("\"koine.generated.application.domain\",");
    }

    [Fact]
    public void Kotlin_cache_discriminator_separates_the_application_layer()
    {
        var provider = new KotlinEmitterProvider();
        provider.Create(EmitterOptions.Empty with { Layers = "domain" }).CacheDiscriminator
            .ShouldNotBe(provider.Create(EmitterOptions.Empty with { Layers = "domain,application" }).CacheDiscriminator);
    }
}
