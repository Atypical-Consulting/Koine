using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// The Kotlin application layer (issue #2207) under a real <c>kotlinc</c>: the emitted handlers are EXECUTED against
/// an in-memory unit of work, so the load → run → relay → commit → dispatch order, the validator, the not-found path
/// and the query projection are asserted at runtime, not only type-checked. Skipped (not failed) without a toolchain.
/// </summary>
public class KotlinApplicationConformanceTests
{
    private const string NoToolchainNotice =
        "No usable kotlinc toolchain available; kotlinc not run. Install kotlinc (or set KOINE_KOTLINC) — CI runs this for real.";

    private static string RunDriver(IEmitter emitter, string driver, string koi = KotlinApplicationLayerTests.Fixture)
    {
        var result = new KoineCompiler().Compile(koi, emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.RunKotlin(result.Files.Append(new EmittedFile("Driver.kt", driver)).ToList(), "DriverKt");
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
        return r.Output;
    }

    /// <summary>
    /// The edge shapes compile and run: an event-free root wired without a dispatcher, a repository without
    /// <c>update</c>, a parameterless factory request, an <c>id</c> parameter beside the aggregate id, and a service stub
    /// with a bodyless operation and a void use case.
    /// </summary>
    [Fact]
    public void Emitted_kotlin_application_edge_shapes_compile_and_run()
    {
        string output = RunDriver(KotlinApplicationLayerTests.Emitter(), """
            import koine.generated.library.*
            import koine.generated.library.application.*
            import kotlin.coroutines.Continuation
            import kotlin.coroutines.EmptyCoroutineContext
            import kotlin.coroutines.startCoroutine

            fun <T> await(block: suspend () -> T): T {
                var outcome: Result<T>? = null
                block.startCoroutine(Continuation(EmptyCoroutineContext) { outcome = it })
                return outcome!!.getOrThrow()
            }

            class Repo : ShelfRepository {
                val rows = HashMap<ShelfId, Shelf>()
                override fun getById(id: ShelfId): Shelf? = rows[id]
                override fun add(aggregate: Shelf) { rows[aggregate.id] = aggregate }
            }

            class Uow : UnitOfWork {
                override val shelfs = Repo()
                override fun saveChanges(): Int = 1
            }

            fun main() {
                val app = LibraryHandlers(Uow())
                val shelf = await { app.shelfEmpty.handle(ShelfEmptyRequest) }
                println("STOCK ${await { app.shelfStock.handle(ShelfStockRequest(shelf.id, 7L)) }}")
                try { CatalogApplication().count(1L) } catch (e: NotImplementedError) { println("UNBOUND op") }
                try { await { CatalogApplication().archive(shelf.id) } } catch (e: NotImplementedError) { println("UNBOUND usecase") }
            }
            """, KotlinApplicationLayerTests.EdgeFixture);

        output.ShouldContain("STOCK 1");
        output.ShouldContain("UNBOUND op");
        output.ShouldContain("UNBOUND usecase");
    }

    /// <summary>Domain types named like the application's own types are not shadowed: the claimed names compile.</summary>
    [Fact]
    public void Emitted_kotlin_application_layer_compiles_beside_domain_types_named_like_its_own()
    {
        var result = new KoineCompiler().Compile(KotlinApplicationLayerTests.ShadowFixture, KotlinApplicationLayerTests.Emitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileKotlin(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>An in-memory unit of work and a recording dispatcher, plus a stdlib-only coroutine runner.</summary>
    private static string Harness(string domainPackage, string applicationPackage) => $$"""
        import {{domainPackage}}.*
        import {{applicationPackage}}.*
        import koine.runtime.IntegrationEvent
        import koine.runtime.NotFoundException
        import koine.runtime.ValidationException
        import kotlin.coroutines.Continuation
        import kotlin.coroutines.EmptyCoroutineContext
        import kotlin.coroutines.startCoroutine

        fun <T> await(block: suspend () -> T): T {
            var outcome: Result<T>? = null
            block.startCoroutine(Continuation(EmptyCoroutineContext) { outcome = it })
            return outcome!!.getOrThrow()
        }

        class Repo(private val log: MutableList<String>) : OrderRepository {
            val rows = HashMap<OrderId, Order>()
            override fun getById(id: OrderId): Order? = rows[id]
            override fun add(aggregate: Order) { log += "add"; rows[aggregate.id] = aggregate }
            override fun update(aggregate: Order) { log += "update"; rows[aggregate.id] = aggregate }
        }

        class Uow(private val log: MutableList<String>) : UnitOfWork {
            override val orders = Repo(log)
            override fun enqueue(integrationEvent: IntegrationEvent) { log += "enqueue ${integrationEvent::class.simpleName}" }
            override fun saveChanges(): Int { log += "commit"; return 1 }
        }

        """;

    [Fact]
    public void Emitted_kotlin_application_handlers_commit_then_dispatch_and_guard_their_requests()
    {
        string output = RunDriver(KotlinApplicationLayerTests.Emitter(), Harness("koine.generated.sales", "koine.generated.sales.application") + """
            fun main() {
                val log = mutableListOf<String>()
                val dispatcher = object : DomainEventDispatcher {
                    override suspend fun dispatch(event: DomainEvent) { log += "dispatch ${event::class.simpleName}" }
                }
                val app = SalesHandlers(Uow(log), dispatcher)

                val order = await { app.orderOpen.handle(OrderOpenRequest(CustomerId(java.util.UUID.randomUUID()), Money(java.math.BigDecimal.TEN, "EUR"))) }
                println("OPEN $log ${order.domainEvents().size}")
                log.clear()

                await { app.orderPlace.handle(OrderPlaceRequest(order.id)) }
                println("PLACE $log ${order.status}")
                log.clear()

                println("DISCOUNT ${await { app.orderDiscount.handle(OrderDiscountRequest(order.id, 5)) }} $log")
                log.clear()

                await { app.orderShip.handle(OrderShipRequest(order.id)) }
                println("SHIP $log")
                log.clear()

                try { await { app.orderDiscount.handle(OrderDiscountRequest(order.id, 0)) } } catch (e: ValidationException) { println("INVALID ${e.errors} $log") }
                try { await { app.orderPlace.handle(OrderPlaceRequest(OrderId.generate())) } } catch (e: NotFoundException) { println("MISSING ${e.typeName}") }

                println("SUMMARY ${app.orderById.handle(OrderById(order.id)).status}")
                try { app.ordersByStatus.handle(OrdersByStatus(OrderStatus.Draft)) } catch (e: NotImplementedError) { println("UNBOUND query") }
                try { await { CheckoutApplication().reprice(order.id, order.total) } } catch (e: NotImplementedError) { println("UNBOUND usecase") }
            }
            """);

        output.ShouldContain("OPEN [add, commit, dispatch OrderPlaced] 0");
        output.ShouldContain("PLACE [update, commit, dispatch OrderPlaced] Placed");
        output.ShouldContain("DISCOUNT 5 [update, commit]");
        output.ShouldContain("SHIP [enqueue OrderShipped, update, commit]");
        output.ShouldContain("INVALID [discount must be positive] []");
        output.ShouldContain("MISSING Order");
        output.ShouldContain("SUMMARY Shipped");
        output.ShouldContain("UNBOUND query");
        output.ShouldContain("UNBOUND usecase");
    }

    [Fact]
    public void Emitted_kotlin_application_layer_runs_under_the_layer_first_layout()
    {
        IEmitter emitter = KotlinApplicationLayerTests.Emitter(EmitterOptions.Empty with { Layout = "layerFirst", EmitArchTest = true });
        string output = RunDriver(emitter, Harness("koine.generated.domain.sales", "koine.generated.application.sales") + """
            fun main() {
                val log = mutableListOf<String>()
                val app = SalesHandlers(Uow(log), object : DomainEventDispatcher {
                    override suspend fun dispatch(event: DomainEvent) { log += "dispatch" }
                })
                val order = await { app.orderOpen.handle(OrderOpenRequest(CustomerId(java.util.UUID.randomUUID()), Money(java.math.BigDecimal.ONE, "EUR"))) }
                println("OPEN $log ${order.status}")
            }
            """);

        output.ShouldContain("OPEN [add, commit, dispatch] Draft");
    }
}
