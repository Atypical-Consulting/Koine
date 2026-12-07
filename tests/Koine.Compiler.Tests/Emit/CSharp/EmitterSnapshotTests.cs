using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// Snapshot test over the emitted C#. Changes to generated output must be
/// reviewed deliberately by updating the .verified.txt snapshot.
/// </summary>
public class EmitterSnapshotTests
{
    [Fact]
    public Task Billing_fixture_emits_expected_csharp()
    {
        var result = new KoineCompiler().Compile(TestSupport.BillingFixture, new CSharpEmitter());
        result.Success.ShouldBeTrue();

        return Verify(TestSupport.Render(result.Files))
            .UseDirectory("Snapshots");
    }

    /// <summary>
    /// R8.2 AC: a snapshot makes the factory access-modifier change reviewable — the
    /// root's constructor becomes <c>private</c> and creation goes through the emitted
    /// <c>public static</c> factory (with auto-generated identity, preconditions, a
    /// same-named-parameter auto-bind, and a creation event).
    /// </summary>
    [Fact]
    public Task Factory_fixture_emits_expected_csharp()
    {
        const string fixture = """
            context Sales {
              value OrderLine { product: ProductId  quantity: Int }
              enum OrderStatus { Draft, Placed }
              aggregate Order root Order {
                entity Order identified by OrderId {
                  customer: CustomerId
                  lines:    List<OrderLine>
                  status:   OrderStatus = Draft

                  create forCustomer(customer: CustomerId, lines: List<OrderLine>) {
                    requires !lines.isEmpty "cannot open an empty order"
                    emit OrderOpened(orderId: id, customer: customer, lineCount: lines.count)
                  }
                }
                event OrderOpened {
                  orderId:   OrderId
                  customer:  CustomerId
                  lineCount: Int
                }
              }
            }
            """;

        var result = new KoineCompiler().Compile(fixture, new CSharpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        return Verify(TestSupport.Render(result.Files))
            .UseDirectory("Snapshots");
    }

    /// <summary>
    /// R10: makes the generated specification class, domain-service class, and policy
    /// handler seam reviewable in one snapshot.
    /// </summary>
    [Fact]
    public Task R10_fixture_emits_expected_csharp()
    {
        const string fixture = """
            context Sales {
              value Order { lineCount: Int  total: Int }
              spec IsLarge on Order = lineCount > 10 || total > 1000

              value Money { amount: Decimal }
              service Pricing {
                operation discounted(amount: Money, rate: Decimal): Money = amount * rate
              }

              event OrderPlaced { orderId: OrderId }
              aggregate Inventory root Inventory {
                entity Inventory identified by InventoryId {
                  reserved: Int
                  command reserve(order: OrderId) { reserved -> 1 }
                }
              }
              policy ReserveStock when OrderPlaced then Inventory.reserve(order: orderId)
            }
            """;

        var result = new KoineCompiler().Compile(fixture, new CSharpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        return Verify(TestSupport.Render(result.Files))
            .UseDirectory("Snapshots");
    }

    /// <summary>
    /// R11: makes the selectable identity strategies (guid/sequence/natural), the
    /// versioned root's concurrency token, and the configured repository contract
    /// (restricted operations + finders) reviewable in one snapshot.
    /// </summary>
    [Fact]
    public Task R11_fixture_emits_expected_csharp()
    {
        const string fixture = """
            context Sales {
              value OrderLine { product: ProductId  quantity: Int }
              entity Product identified by Sku       as natural(String) { name: String }
              entity Invoice identified by InvoiceNo as sequence        { amount: Int }
              aggregate Order root Order versioned {
                repository {
                  operations: add, getById
                  find byCustomer(customer: CustomerId): List<Order>
                  find mostRecent(customer: CustomerId): Order
                }
                entity Order identified by OrderId {
                  customer: CustomerId
                  lines:    List<OrderLine>
                }
              }
            }
            """;

        var result = new KoineCompiler().Compile(fixture, new CSharpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        return Verify(TestSupport.Render(result.Files))
            .UseDirectory("Snapshots");
    }

    /// <summary>
    /// R12: makes the per-context unit of work, the application-service interface
    /// (use cases), the read-model record + projection mapper, and the query DTOs +
    /// shared IQueryHandler reviewable in one snapshot.
    /// </summary>
    [Fact]
    public Task R12_fixture_emits_expected_csharp()
    {
        const string fixture = """
            context Sales {
              enum OrderStatus { Draft, Placed, Shipped }
              value OrderLine { product: ProductId  quantity: Int }
              aggregate Order root Order {
                entity Order identified by OrderId {
                  customer: CustomerId
                  lines:    List<OrderLine>
                  status:   OrderStatus = Draft
                }
              }

              service OrderService {
                usecase PlaceOrder(customer: CustomerId, lines: List<OrderLine>): OrderId
                usecase CancelOrder(order: OrderId)
              }

              readmodel OrderSummary from Order {
                id
                customer
                status
                lineCount: Int = lines.count
              }

              query OrdersByStatus(status: OrderStatus): List<OrderSummary>
              query OrderById(id: OrderId): OrderSummary
            }
            """;

        var result = new KoineCompiler().Compile(fixture, new CSharpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        return Verify(TestSupport.Render(result.Files))
            .UseDirectory("Snapshots");
    }

    /// <summary>
    /// R13: makes the module sub-namespaces/folders, precise cross-module and
    /// cross-context (import + qualified) usings reviewable in one snapshot.
    /// </summary>
    [Fact]
    public Task R13_fixture_emits_expected_csharp()
    {
        const string fixture = """
            context Billing {
              enum Currency { EUR, USD }
              module Pricing  { value Money { amount: Decimal  currency: Currency } }
              module Invoicing { entity Invoice identified by InvoiceId { total: Money } }
            }
            context Sales {
              import Billing.{ Money }
              entity Quote identified by QuoteId { price: Money  freight: Billing.Money }
            }
            """;

        var result = new KoineCompiler().Compile(fixture, new CSharpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        return Verify(TestSupport.Render(result.Files))
            .UseDirectory("Snapshots");
    }

    /// <summary>
    /// R14: makes the shared-kernel namespace redirect, the anti-corruption-layer translator
    /// interface, the integration-event record + IIntegrationEvent marker, and the subscriber
    /// handler seam (with its precise publisher using) reviewable in one snapshot.
    /// </summary>
    [Fact]
    public Task R14_fixture_emits_expected_csharp()
    {
        const string fixture = """
            context Sales {
              value Money { amount: Decimal }
              publishes OrderPlaced
              integration event OrderPlaced {
                orderId:  OrderId
                total:    Decimal
                placedAt: Instant
              }
            }
            context Billing {
              value Customer { name: String }
              value Invoice { amount: Money }
            }
            context Shipping {
              subscribes Sales.OrderPlaced
            }
            context Legacy {
              value Account { reference: String }
            }
            contextmap {
              Sales  <-> Billing  : shared-kernel { Money }
              Sales  -> Shipping  : open-host
              Legacy -> Billing   : anti-corruption-layer
                acl { Legacy.Account -> Billing.Customer }
            }
            """;

        var result = new KoineCompiler().Compile(fixture, new CSharpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        return Verify(TestSupport.Render(result.Files))
            .UseDirectory("Snapshots");
    }

    /// <summary>
    /// R15.1: makes the <c>@deprecated</c> → <c>[Obsolete("…")]</c> rendering — on a value
    /// object, a property, and an integration-event field — reviewable in one snapshot.
    /// </summary>
    [Fact]
    public Task R15_fixture_emits_expected_csharp()
    {
        const string fixture = """
            context Sales version 3 {
              @deprecated("use Money") value LegacyMoney { amount: Decimal }
              value Money {
                amount: Decimal
                @deprecated("use amount") legacyAmount: Decimal
              }
              publishes OrderPlaced
              integration event OrderPlaced {
                orderId:   OrderId
                total:     Decimal
                @since(2)  couponCode: String
                @deprecated("use total") legacyAmount: Decimal
              }
            }
            """;

        var result = new KoineCompiler().Compile(fixture, new CSharpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        return Verify(TestSupport.Render(result.Files))
            .UseDirectory("Snapshots");
    }

    /// <summary>
    /// Issue #795: the opt-in <c>RegexMode.SourceGenerated</c> form, captured as a snapshot so the
    /// <c>[GeneratedRegex]</c> partial-method shape, the <c>partial</c> stamp, and the deterministic
    /// per-type method naming (one type with a single <c>matches</c>, one with several) stay reviewable and
    /// locked. The default Inline snapshots above prove the default output is unchanged.
    /// </summary>
    [Fact]
    public Task Source_generated_matches_form_emits_expected_csharp()
    {
        const string fixture = """
            context C {
              value Email {
                raw: String
                invariant raw matches /^[^@]+@[^@]+$/ "invalid email address"
              }
              value Code {
                raw:   String
                label: String
                invariant raw   matches /^[A-Z]/     "must start with an uppercase letter"
                invariant raw   matches /[0-9]$/     "must end with a digit"
                invariant label matches /^[a-z]+$/   "label must be lowercase letters"
              }
            }
            """;

        var result = new KoineCompiler().Compile(
            fixture, new CSharpEmitter(CSharpEmitterOptions.Empty with { RegexMode = RegexMode.SourceGenerated }));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        return Verify(TestSupport.Render(result.Files))
            .UseDirectory("Snapshots");
    }

    /// <summary>
    /// Issue #1040: the opt-in <c>layerFirst</c> layout with every layer and the emitted
    /// architecture test — makes the <c>Domain/</c>/<c>Application/</c>/<c>Infrastructure/</c>/<c>Api/</c>
    /// tree, the per-layer namespaces and <c>Tests/LayerBoundaryTests.cs</c> reviewable in one snapshot.
    /// </summary>
    [Fact]
    public Task Layer_first_layout_emits_expected_csharp()
    {
        var options = CSharpEmitterOptions.Empty with
        {
            Layers = new HashSet<CSharpLayer>
            {
                CSharpLayer.Domain, CSharpLayer.Application, CSharpLayer.Infrastructure, CSharpLayer.Api,
            },
            Layout = CSharpLayout.LayerFirst,
            EmitArchTest = true,
        };
        var result = new KoineCompiler().Compile(R18CSharpApplicationTests.Fixture, new CSharpEmitter(options));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        return Verify(TestSupport.Render(result.Files))
            .UseDirectory("Snapshots");
    }

    /// <summary>
    /// Issue #1039 (W3): the golden shape of the opt-in SignalR realtime layer — the typed client
    /// contract, the hub's per-aggregate join/leave and the broadcaster's group routing — for the
    /// Application fixture. Only the realtime file is rendered, so the diff stays reviewable.
    /// </summary>
    [Fact]
    public Task Realtime_layer()
    {
        var files = R18CSharpApplicationTests.Emit(R18CSharpRealtimeTests.RealtimeOn)
            .Where(f => f.RelativePath.Contains("/Realtime/", StringComparison.Ordinal));

        return Verify(TestSupport.Render(files))
            .UseDirectory("Snapshots");
    }
}
