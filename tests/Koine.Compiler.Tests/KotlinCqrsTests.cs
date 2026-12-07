using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// The application / CQRS read side of the Kotlin backend (issue #1104, Phase 2 Task 1) — the Kotlin
/// analogue of <see cref="JavaCqrsTests"/>. Phase 1 shipped the tactical core only, so a model's
/// <c>readmodel</c> / <c>query</c> declarations emitted nothing for <c>--target kotlin</c>. This suite locks:
/// <list type="bullet">
///   <item>a <c>readmodel</c> as a <c>data class</c> plus a <c>companion object { fun from(src: Src) }</c>
///   projection;</item>
///   <item>a <c>query</c> as a criteria <c>data class</c> (a <c>data object</c> with no criteria) plus a
///   <c>fun interface &lt;Q&gt;Handler</c> specializing the shared runtime
///   <c>koine.runtime.QueryHandler&lt;Q, R&gt;</c>, emitted only when the model has a query.</item>
/// </list>
/// The real-<c>kotlinc</c> proof of the same fixture lives in <see cref="Conformance.KotlinConformanceTests"/>.
/// </summary>
public class KotlinCqrsTests
{
    /// <summary>A read model with direct + derived fields (one Int-into-Decimal), a query with criteria, and a criteria-less query.</summary>
    internal const string Fixture = """
        context Sales {
          enum OrderStatus { Draft, Placed, Cancelled }

          value OrderLine {
            sku:      String
            quantity: Int
            invariant quantity >= 1 "a line needs at least one unit"
          }

          aggregate Order root Order {
            entity Order identified by OrderId {
              customer: CustomerId
              lines:    List<OrderLine>
              status:   OrderStatus = Draft

              command place {
                requires status == Draft "only a draft order can be placed"
                status -> Placed
              }
            }
          }

          /// R12.2 — the application-service boundary.
          service OrderingService {
            /// A pure, bodied operation.
            operation withTax(net: Decimal, rate: Decimal): Decimal = net + net * rate
            /// A seam the consumer implements.
            operation quote(sku: String): Decimal
            /// Places a new order, returning its identity.
            usecase PlaceOrder(customer: CustomerId, lines: List<OrderLine>): OrderId
            /// Cancels an order (fire-and-forget).
            usecase CancelOrder(order: OrderId)
          }

          /// R12.3 — a flat read model + projection mapper for an order board.
          readmodel OrderSummary from Order {
            id
            customer
            status
            lineCount: Int = lines.count
            weight: Decimal = lines.count
          }

          /// R12.4 — a query DTO over the read model.
          query OrdersByStatus(status: OrderStatus): List<OrderSummary>

          query AllOrders(): List<OrderSummary>
        }
        """;

    private static IReadOnlyList<Koine.Compiler.Emit.EmittedFile> CompileFixture()
    {
        var result = new KoineCompiler().Compile(Fixture, new KotlinEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static string FileEndingWith(IReadOnlyList<Koine.Compiler.Emit.EmittedFile> files, string suffix) =>
        files.Single(f => f.RelativePath.EndsWith(suffix, StringComparison.Ordinal)).Contents;

    [Fact]
    public Task Kotlin_read_models_and_queries_emit_expected_kotlin()
    {
        var files = CompileFixture();

        var summary = FileEndingWith(files, "/OrderSummary.kt");
        summary.ShouldContain("data class OrderSummary(");
        summary.ShouldContain("fun from(src: Order): OrderSummary = OrderSummary(");
        summary.ShouldContain("src.customer,");

        FileEndingWith(files, "/OrdersByStatus.kt").ShouldContain("data class OrdersByStatus(");
        FileEndingWith(files, "/AllOrders.kt").ShouldContain("data object AllOrders");
        FileEndingWith(files, "/OrdersByStatusHandler.kt").ShouldContain(
            "fun interface OrdersByStatusHandler : koine.runtime.QueryHandler<OrdersByStatus, List<OrderSummary>>");
        FileEndingWith(files, "koine/runtime/QueryHandler.kt").ShouldContain("fun interface QueryHandler<Q, R> {");

        string[] cqrs = ["/OrderSummary.kt", "/OrdersByStatus.kt", "/OrdersByStatusHandler.kt", "/AllOrders.kt", "/AllOrdersHandler.kt", "koine/runtime/QueryHandler.kt"];
        var snapshot = files.Where(f => cqrs.Any(s => f.RelativePath.EndsWith(s, StringComparison.Ordinal)));
        return Verify(TestSupport.Render(snapshot)).UseDirectory("Snapshots");
    }

    [Fact]
    public Task Kotlin_service_emits_one_interface_with_suspend_use_cases()
    {
        var service = FileEndingWith(CompileFixture(), "/OrderingService.kt");

        service.ShouldContain("interface OrderingService {");
        service.ShouldContain("fun quote(sku: String): java.math.BigDecimal\n");
        service.ShouldContain("suspend fun placeOrder(customer: CustomerId, lines: List<OrderLine>): OrderId");
        service.ShouldContain("suspend fun cancelOrder(order: OrderId)\n");
        return Verify(service).UseDirectory("Snapshots");
    }

    [Fact]
    public void Service_with_neither_operations_nor_use_cases_emits_nothing()
    {
        const string empty = """
            context Sales {
              service Idle {
              }
            }
            """;
        var result = new KoineCompiler().Compile(empty, new KotlinEmitter());
        result.Files.ShouldNotContain(f => f.RelativePath.EndsWith("/Idle.kt", StringComparison.Ordinal));
    }

    [Fact]
    public void Query_handler_runtime_seam_is_emitted_only_when_the_model_has_queries()
    {
        const string noQueries = """
            context Sales {
              value Sku {
                code: String
              }
            }
            """;
        var without = new KoineCompiler().Compile(noQueries, new KotlinEmitter());
        without.Success.ShouldBeTrue();
        without.Files.ShouldNotContain(f => f.RelativePath == "koine/runtime/QueryHandler.kt");
    }
}
