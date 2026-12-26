using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// PHP parity batch 5 (epic #2099): the concrete infrastructure layer — repositories + unit of work (#2139) and the
/// transactional outbox (#2140) — plus the application-layer follow-ups from #2273 (aliased foreign imports, PSR-4 entries
/// for remapped namespaces, the service path collision, reserved application names).
/// </summary>
public class PhpParityBatch5Tests
{
    private const string NoToolchainNotice =
        "No usable PHP toolchain (phpstan) available; phpstan --level max type-check not run. " +
        "Install phpstan (or set KOINE_PHPSTAN) — CI runs this for real.";

    /// <summary>Two aggregates: Order with finders (list, single, unmatched parameter), Cart versioned with a finder.</summary>
    private const string Fixture = """
        context Sales {
          enum OrderStatus { Draft, Placed }

          aggregate Ordering root Order {
            repository {
              operations: getById, add, update, remove
              find byCustomer(customer: CustomerId): List<Order>
              find firstWithStatus(status: OrderStatus): Order
              find any(note: String): Order
            }
            entity Order identified by OrderId {
              customer: CustomerId
              status:   OrderStatus = Draft
              command place { status -> Placed }
            }
          }

          aggregate Baskets root Cart versioned {
            repository {
              find byOwner(owner: String): List<Cart>
            }
            entity Cart identified by CartId {
              owner: String
              qty:   Int
              command bump { qty -> qty + 1 }
            }
          }
        }
        """;

    /// <summary>A publishing context: its unit of work takes the outbox and it gets a dispatcher.</summary>
    private const string PublishingFixture = """
        context Ordering {
          integration event OrderPlaced {
            orderId: String
            total:   Decimal
          }

          publishes OrderPlaced

          aggregate Orders root Order {
            entity Order identified by OrderId {
              total: Int
            }
          }
        }
        """;

    private static IReadOnlyList<EmittedFile> Emit(string source, EmitterOptions options)
    {
        var result = new KoineCompiler().Compile(source, new PhpEmitterProvider().Create(options));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static EmitterOptions Options(
        string? layers = "infrastructure", string? layout = null, Dictionary<string, string>? namespaces = null) =>
        new(namespaces ?? new Dictionary<string, string>(), Layout: layout, Layers: layers);

    private static string RenderInfrastructure(IEnumerable<EmittedFile> files) =>
        TestSupport.Render(files.Where(f => f.RelativePath.Contains("/Infrastructure/", StringComparison.Ordinal)
                                            && !f.RelativePath.EndsWith("Behavior.php", StringComparison.Ordinal)
                                            && !f.RelativePath.EndsWith("Infrastructure.php", StringComparison.Ordinal)));

    private static void RunDriver(IEnumerable<EmittedFile> files, string driver)
    {
        var run = TestSupport.RunPhp(files, "<?php\ndeclare(strict_types=1);\nrequire __DIR__ . '/KoineRuntime.php';\n" +
            "spl_autoload_register(function (string $c): void { if (str_starts_with($c, 'Koine\\\\')) { $f = __DIR__ . '/src/' . str_replace('\\\\', '/', substr($c, 6)) . '.php'; if (is_file($f)) { require $f; } } });\n" +
            "function check(bool $ok, string $message): void { if (!$ok) { fwrite(STDERR, $message . \"\\n\"); exit(1); } }\n" + driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, "No PHP interpreter available; runtime check not run.");
        run.Ok.ShouldBeTrue(string.Join("\n", run.Errors));
    }

    private static void TypeChecks(IEnumerable<EmittedFile> files)
    {
        var lint = TestSupport.SyntaxCheckPhp(files);
        TestSupport.RequireOrSkip(lint.ToolchainAvailable, "No PHP interpreter available; syntax check not run.");
        lint.Ok.ShouldBeTrue(string.Join("\n", lint.Errors));

        var check = TestSupport.TypeCheckPhp(files);
        TestSupport.RequireOrSkip(check.ToolchainAvailable, NoToolchainNotice);
        check.Ok.ShouldBeTrue(string.Join("\n", check.Errors));
    }

    // ---- #2139 repositories + unit of work -----------------------------------------------------

    [Fact]
    public Task Infrastructure_layer_emits_repositories_and_a_unit_of_work() =>
        Snapshot.Match(RenderInfrastructure(Emit(Fixture, Options())), "Snapshots");

    [Fact]
    public void Infrastructure_layer_typechecks_in_both_layouts_and_with_the_application_layer()
    {
        TypeChecks(Emit(Fixture, Options()));
        TypeChecks(Emit(Fixture, Options(layers: "application,infrastructure")));
        TypeChecks(Emit(Fixture, Options(layers: "application,infrastructure", layout: "layerFirst")));
    }

    [Fact]
    public void Php_no_longer_drops_the_infrastructure_layer()
    {
        var options = Options();
        var result = new KoineCompiler().Compile(
            [new SourceFile("m.koi", Fixture)], new PhpEmitterProvider().Create(options), DiagnosticFilterOptions.None, options);
        result.Diagnostics.ShouldNotContain(d => d.Code == "KOI1701");
    }

    [Fact]
    public void A_model_without_the_layer_emits_no_concrete_infrastructure()
    {
        var files = Emit(Fixture, Options(layers: null));
        files.ShouldNotContain(f => f.RelativePath.Contains("/Infrastructure/", StringComparison.Ordinal));
        files.Single(f => f.RelativePath == "KoineRuntime.php").Contents.ShouldNotContain("AggregateStore");
    }

    [Fact]
    public void Repositories_persist_query_and_reject_a_stale_write_at_runtime()
    {
        var files = Emit(Fixture, Options(layers: "application,infrastructure"));
        RunDriver(files, """
            $uow = new Koine\Sales\Infrastructure\UnitOfWork();
            $alice = new Koine\Sales\ValueObjects\CustomerId('alice');
            $a = new Koine\Sales\Entities\Order(Koine\Sales\ValueObjects\OrderId::generate(), $alice);
            $b = new Koine\Sales\Entities\Order(Koine\Sales\ValueObjects\OrderId::generate(), new Koine\Sales\ValueObjects\CustomerId('bob'));
            $c = new Koine\Sales\Entities\Order(Koine\Sales\ValueObjects\OrderId::generate(), new Koine\Sales\ValueObjects\CustomerId('alice'));
            foreach ([$a, $b, $c] as $order) { $uow->orders()->save($order); }

            check($uow->orders()->get(new Koine\Sales\ValueObjects\OrderId($a->id->value)) === $a, 'get compares the id by value');
            check($uow->orders()->byCustomer($alice) === [$a, $c], 'a list finder filters on the matching property');
            check($uow->orders()->firstWithStatus(Koine\Sales\Enums\OrderStatus::PLACED) === null, 'no placed order yet');

            // The application handlers run over the emitted unit of work, no hand-written double needed.
            $recorder = new class implements Koine\Runtime\DomainEventDispatcher { public function dispatch(object $event): void {} };
            $h = Koine\Sales\Application\SalesHandlers::create($uow, $recorder);
            ($h->orderPlace)(new Koine\Sales\Application\OrderPlaceRequest($b->id));
            check($uow->orders()->firstWithStatus(Koine\Sales\Enums\OrderStatus::PLACED) === $b, 'a single finder returns the first match');

            $uow->orders()->remove($c);
            check($uow->orders()->get($c->id) === null && $uow->orders()->byCustomer($alice) === [$a], 'remove deletes');

            // Optimistic concurrency: two repositories (sessions) over one store.
            $store = new Koine\Runtime\InMemoryStore(static fn (Koine\Sales\Entities\Cart $cart): Koine\Sales\ValueObjects\CartId => $cart->id);
            $writerA = new Koine\Sales\Infrastructure\InMemoryCartRepository($store);
            $writerB = new Koine\Sales\Infrastructure\InMemoryCartRepository($store);
            $id = Koine\Sales\ValueObjects\CartId::generate();
            $writerA->save(new Koine\Sales\Entities\Cart($id, 'me', 1));
            $cartA = $writerA->get($id);
            $cartB = $writerB->byOwner('me')[0];
            $writerA->update($cartA);
            check($cartA->version === 1, 'update advances the version');
            try {
                $writerB->update($cartB);
                check(false, 'a stale writer must be rejected');
            } catch (Koine\Runtime\ConcurrencyConflictException $e) {
                check($e->expected === 0 && $e->actual === 1, 'the conflict carries both versions');
            }
            $writerA->update($cartA);
            check($cartA->version === 2, 'the fresh writer keeps going');
            """);
    }

    // ---- #2140 transactional outbox ------------------------------------------------------------

    [Fact]
    public Task Publishing_context_emits_the_outbox_and_its_dispatcher() =>
        Snapshot.Match(RenderInfrastructure(Emit(PublishingFixture, Options())), "Snapshots");

    [Fact]
    public void Outbox_typechecks_and_only_a_publishing_context_gets_it()
    {
        var files = Emit(PublishingFixture, Options());
        files.Single(f => f.RelativePath == "KoineRuntime.php").Contents.ShouldContain("final class OutboxMessage");
        TypeChecks(files);

        var quiet = Emit(Fixture, Options());
        quiet.ShouldNotContain(f => f.RelativePath.EndsWith("IntegrationEventDispatcher.php", StringComparison.Ordinal));
        quiet.Single(f => f.RelativePath == "KoineRuntime.php").Contents.ShouldNotContain("OutboxMessage");
        quiet.Single(f => f.RelativePath == "src/Sales/Infrastructure/UnitOfWork.php").Contents.ShouldNotContain("outbox");
    }

    [Fact]
    public void Commit_writes_enqueued_events_to_the_outbox_and_the_dispatcher_drains_them_once()
    {
        var files = Emit(PublishingFixture, Options());
        RunDriver(files, """
            $uow = new Koine\Ordering\Infrastructure\UnitOfWork();
            $uow->enqueue(new Koine\Ordering\Events\OrderPlaced('o-1', new Koine\Runtime\Decimal('9.50')));
            check($uow->outbox->unprocessed() === [], 'nothing reaches the outbox before commit');
            $uow->commit();
            $pending = $uow->outbox->unprocessed();
            check(count($pending) === 1 && $pending[0]->type === Koine\Ordering\Events\OrderPlaced::class, 'commit writes the event');
            $uow->commit();
            check(count($uow->outbox->unprocessed()) === 1, 'a second commit does not write it again');

            $handler = new class implements Koine\Runtime\IntegrationEventHandler {
                /** @var list<object> */
                public array $seen = [];
                public function handle(Koine\Runtime\OutboxMessage $message): void { $this->seen[] = $message->deserialize(); }
            };
            $dispatcher = new Koine\Ordering\Infrastructure\IntegrationEventDispatcher($uow->outbox, $handler);
            $dispatcher->dispatchPending();
            $dispatcher->dispatchPending();
            check(count($handler->seen) === 1, 'each message is delivered once');
            $event = $handler->seen[0];
            check($event instanceof Koine\Ordering\Events\OrderPlaced && $event->orderId === 'o-1'
                && $event->total->getValue() === (new Koine\Runtime\Decimal('9.50'))->getValue(), 'the payload round-trips');
            check($uow->outbox->unprocessed() === [] && $pending[0]->processedOn !== null, 'delivered messages are marked processed');
            """);
    }

    // ---- #2273 follow-ups ----------------------------------------------------------------------

    [Fact]
    public void A_same_named_foreign_parameter_type_gets_an_aliased_import()
    {
        const string src = """
            context Billing {
              aggregate Invoices root Order { entity Order identified by OrderId { n: Int } }
            }
            context Sales {
              aggregate Orders root Order {
                entity Order identified by OrderId { n: Int  command link(prev: Billing.OrderId): Billing.OrderId { n -> n + 1  result prev } }
              }
            }
            """;
        var files = Emit(src, Options(layers: "application"));
        var request = files.Single(f => f.RelativePath == "src/Sales/Application/OrderLinkRequest.php").Contents;
        request.ShouldContain("use Koine\\Billing\\ValueObjects\\OrderId as BillingOrderId;");
        request.ShouldContain("use Koine\\Sales\\ValueObjects\\OrderId;");
        request.ShouldContain("public OrderId $id");
        request.ShouldContain("public BillingOrderId $prev");
        var handler = files.Single(f => f.RelativePath == "src/Sales/Application/OrderLinkHandler.php").Contents;
        handler.ShouldContain("use Koine\\Billing\\ValueObjects\\OrderId as BillingOrderId;");
        handler.ShouldContain("): BillingOrderId");
        handler.ShouldContain("use Koine\\Sales\\Entities\\Order;");
    }

    [Fact]
    public void Composer_maps_a_remapped_context_in_both_layouts()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal) { ["Sales"] = @"Acme\Sales" };
        string Composer(string? layout) => Emit(Fixture, Options(layers: "application,infrastructure", layout: layout, namespaces: map))
            .Single(f => f.RelativePath == "composer.json").Contents;

        var contextFirst = Composer(null);
        contextFirst.ShouldContain("\"Koine\\\\\": \"src/\",\n            \"Acme\\\\Sales\\\\\": \"src/Sales/\"\n");

        var layerFirst = Composer("layerFirst");
        layerFirst.ShouldContain("\"Acme\\\\Sales\\\\\": \"src/Domain/Sales/\"");
        layerFirst.ShouldContain("\"Acme\\\\Sales\\\\Application\\\\\": \"src/Application/Sales/\"");
        layerFirst.ShouldContain("\"Acme\\\\Sales\\\\Infrastructure\\\\\": \"src/Infrastructure/Sales/\"");
        System.Text.Json.JsonDocument.Parse(layerFirst).RootElement.GetProperty("autoload").GetProperty("psr-4")
            .EnumerateObject().Count().ShouldBe(4);

        // No remap keeps the historical file byte-identical.
        Emit(Fixture, Options()).Single(f => f.RelativePath == "composer.json").Contents.ShouldBe(PhpRuntime.ComposerJson);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, "layerFirst")]
    public void Composer_autoloads_the_runtime(bool remapped, string? layout)
    {
        var map = remapped ? new Dictionary<string, string>(StringComparer.Ordinal) { ["Sales"] = @"Acme\Sales" } : null;
        var files = Emit(Fixture, Options(layout: layout, namespaces: map));

        // The runtime is one file of many types outside `src/`, so PSR-4 alone never finds it (#2292).
        using var composer = System.Text.Json.JsonDocument.Parse(files.Single(f => f.RelativePath == "composer.json").Contents);
        composer.RootElement.GetProperty("autoload").TryGetProperty("classmap", out var classmap).ShouldBeTrue();
        classmap.EnumerateArray().Select(e => e.GetString()).ShouldBe(["KoineRuntime.php"]);
        files.ShouldContain(f => f.RelativePath == "KoineRuntime.php");
    }

    [Fact]
    public void A_service_with_operations_and_use_cases_writes_two_files()
    {
        const string src = """
            context Sales {
              aggregate Orders root Order { entity Order identified by OrderId { n: Int } }
              service Pricing {
                operation double(x: Int): Int = x * 2
                usecase Quote(order: OrderId): Int
              }
            }
            """;
        var files = Emit(src, Options(layers: "application"));
        files.Select(f => f.RelativePath).ShouldBeUnique();
        files.Single(f => f.RelativePath == "src/Sales/Services/Pricing.php").Contents.ShouldContain("final class Pricing");
        files.Single(f => f.RelativePath == "src/Sales/Services/PricingUseCases.php").Contents.ShouldContain("interface PricingUseCases");
        files.Single(f => f.RelativePath == "src/Sales/Application/PricingApplication.php").Contents
            .ShouldContain("final class PricingApplication implements \\Koine\\Sales\\Services\\PricingUseCases");
        TypeChecks(files);
    }

    [Fact]
    public void Fixed_application_names_never_shadow_a_catalogued_type()
    {
        const string src = """
            context Other {
              value OrderByIdHandler { x: Int }
              value DeskApplication { x: Int }
              value SalesHandlers { x: Int }
            }
            context Sales {
              aggregate Orders root Order { entity Order identified by OrderId { n: Int  command bump { n -> n + 1 } } }
              readmodel OrderSummary from Order { id  n }
              query OrderById(id: OrderId): OrderSummary
              service Desk { usecase Escalate(order: OrderId): Int }
            }
            """;
        var files = Emit(src, Options(layers: "application"));
        var paths = files.Select(f => f.RelativePath).ToList();
        paths.ShouldContain("src/Sales/Application/OrderByIdHandler2.php");
        paths.ShouldContain("src/Sales/Application/DeskApplication2.php");
        paths.ShouldContain("src/Sales/Application/SalesHandlers2.php");
        files.Where(f => f.RelativePath.StartsWith("src/Sales/Application/", StringComparison.Ordinal))
            .ShouldAllBe(f => !f.Contents.Contains("Koine\\Other", StringComparison.Ordinal));

        // ponytail: a catalogued `<Query>Handler` already breaks the domain's own per-query interface (Queries/), so the
        // type-check runs without that clash.
        TypeChecks(Emit(src.Replace("value OrderByIdHandler { x: Int }", "", StringComparison.Ordinal), Options(layers: "application")));
    }
}
