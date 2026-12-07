using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// The Kotlin infrastructure layer (issues #2211–#2213) under a real <c>kotlinc</c>: the emitted repositories, unit of
/// work, outbox, dispatcher, behaviors and composition root are EXECUTED, so finders, optimistic concurrency, the
/// outbox relay/retry and the pipeline order are asserted at runtime, not only type-checked. Skipped (not failed)
/// without a toolchain.
/// </summary>
public class KotlinInfrastructureConformanceTests
{
    private const string NoToolchainNotice =
        "No usable kotlinc toolchain available; kotlinc not run. Install kotlinc (or set KOINE_KOTLINC) — CI runs this for real.";

    private static string RunDriver(IEmitter emitter, string driver)
    {
        var result = new KoineCompiler().Compile(KotlinInfrastructureTests.Fixture, emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.RunKotlin(result.Files.Append(new EmittedFile("Driver.kt", driver)).ToList(), "DriverKt");
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
        return r.Output;
    }

    [Fact]
    public void Emitted_kotlin_repositories_unit_of_work_and_outbox_run()
    {
        string output = RunDriver(KotlinInfrastructureTests.Emitter(), """
            import koine.generated.sales.*
            import koine.generated.sales.infrastructure.*
            import koine.generated.stock.Item
            import koine.generated.stock.ItemId
            import koine.generated.stock.infrastructure.InMemoryItemRepository

            fun main() {
                val uow = InMemoryUnitOfWork()
                val a = Order.open(CustomerId(java.util.UUID.randomUUID()))
                val b = Order.open(CustomerId(java.util.UUID.randomUUID()))
                uow.orders.add(a)
                uow.orders.add(b)
                println("GET ${uow.orders.getById(a.id) === a} ${uow.orders.getById(OrderId.generate()) == null}")
                a.ship()
                uow.orders.update(a)
                println("FIND ${uow.orders.byStatus(OrderStatus.Shipped).map { it.id } == listOf(a.id)} ${uow.orders.forCustomer(b.customer, "any")?.id == b.id}")
                uow.orders.remove(b.id)
                println("REMOVE ${uow.orders.getById(b.id) == null}")

                val outbox = koine.runtime.InMemoryOutboxStore()
                val relay = InMemoryUnitOfWork(outbox = outbox)
                relay.enqueue(OrderShipped(a.id))
                println("BEFORE ${outbox.unprocessed().size}")
                println("SAVE ${relay.saveChanges()} ${outbox.unprocessed().map { it.type }}")
                val delivered = mutableListOf<String>()
                var brokerDown = true
                val dispatcher = IntegrationEventDispatcher(outbox) { message ->
                    if (brokerDown) { brokerDown = false; throw IllegalStateException("broker down") }
                    delivered += message.type
                }
                try { dispatcher.dispatchPending() } catch (e: IllegalStateException) { println("RETRY ${outbox.unprocessed().size}") }
                println("DISPATCH ${dispatcher.dispatchPending()} $delivered ${outbox.unprocessed().size}")

                val store = koine.runtime.InMemoryStore<ItemId, Item> { it.id }
                val first = InMemoryItemRepository(store)
                val second = InMemoryItemRepository(store)
                val item = Item.receive(3)
                first.add(item)
                second.getById(item.id)!!.restock(1)
                second.update(item)
                println("VERSION ${item.version}")
                try { first.update(item) } catch (e: koine.runtime.ConcurrencyConflictException) { println("CONFLICT ${e.expectedVersion} ${e.actualVersion}") }
                try { first.remove(item.id) } catch (e: koine.runtime.ConcurrencyConflictException) { println("STALE REMOVE") }
                second.remove(item.id)
                println("GONE ${first.getById(item.id) == null}")
            }
            """);

        output.ShouldContain("GET true true");
        output.ShouldContain("FIND true true");
        output.ShouldContain("REMOVE true");
        output.ShouldContain("BEFORE 0");
        output.ShouldContain("SAVE 0 [OrderShipped]");
        output.ShouldContain("RETRY 1");
        output.ShouldContain("DISPATCH 1 [OrderShipped] 0");
        output.ShouldContain("VERSION 1");
        output.ShouldContain("CONFLICT 0 1");
        output.ShouldContain("STALE REMOVE");
        output.ShouldContain("GONE true");
    }

    /// <summary>The layer compiles beside the application layer and under the layer-first layout with its arch test.</summary>
    [Fact]
    public void Emitted_kotlin_infrastructure_compiles_with_the_application_layer_under_the_layer_first_layout()
    {
        var emitter = new KotlinEmitterProvider().Create(EmitterOptions.Empty with
        {
            Layers = "domain,application,infrastructure",
            Layout = "layerFirst",
            EmitArchTest = true,
        });
        var result = new KoineCompiler().Compile(KotlinInfrastructureTests.Fixture, emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileKotlin(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }
}
