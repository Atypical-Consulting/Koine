using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// PHP parity batch 4 (epic #2099): the application layer (<c>--layers application</c>, #2136) and the namespace map
/// under the layer-first layout (#2270).
/// </summary>
public class PhpParityBatch4Tests
{
    private const string NoToolchainNotice =
        "No usable PHP toolchain (phpstan) available; phpstan --level max type-check not run. " +
        "Install phpstan (or set KOINE_PHPSTAN) — CI runs this for real.";

    private const string Fixture = """
        context Sales {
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

              command discount(amount: Int) {
                requires amount > 0   "discount must be positive"
                discounts -> discounts + amount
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

          service OrderDesk {
            usecase Escalate(order: OrderId): Int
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
        string? layers = "application", string? layout = null, bool archTest = false, Dictionary<string, string>? namespaces = null) =>
        new(namespaces ?? new Dictionary<string, string>(), Layout: layout, EmitArchTest: archTest, Layers: layers);

    private static string Render(IEnumerable<EmittedFile> files) =>
        TestSupport.Render(files.Where(f => f.RelativePath.Contains("/Application/", StringComparison.Ordinal)
                                            || f.RelativePath.StartsWith("src/Application/", StringComparison.Ordinal)));

    private static void RunDriver(IEnumerable<EmittedFile> files, string driver)
    {
        var run = TestSupport.RunPhp(files, "<?php\ndeclare(strict_types=1);\nrequire __DIR__ . '/KoineRuntime.php';\n" +
            "spl_autoload_register(function (string $c): void { if (str_starts_with($c, 'Koine\\\\')) { $f = __DIR__ . '/src/' . str_replace('\\\\', '/', substr($c, 6)) . '.php'; if (is_file($f)) { require $f; } } });\n" + driver);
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

    // ---- #2136 application layer --------------------------------------------------------------

    [Fact]
    public Task Application_layer_emits_requests_validators_handlers_and_the_bundle() =>
        Snapshot.Match(Render(Emit(Fixture, Options())), "Snapshots");

    [Fact]
    public void Application_layer_typechecks_on_its_own_and_alongside_infrastructure()
    {
        TypeChecks(Emit(Fixture, Options()));
        TypeChecks(Emit(Fixture, Options(layers: "application,infrastructure")));
        TypeChecks(Emit(Fixture, new EmitterOptions(new Dictionary<string, string>(), ReferenceOnly: true, Layers: "application")));
    }

    [Fact]
    public void Application_layer_is_off_by_default()
    {
        var plain = Emit(Fixture, Options(layers: null));
        plain.ShouldNotContain(f => f.RelativePath.Contains("/Application/", StringComparison.Ordinal));
        plain.Single(f => f.RelativePath == "KoineRuntime.php").Contents.ShouldNotContain("DomainEventDispatcher");
    }

    [Fact]
    public void Application_handlers_commit_dispatch_project_and_reject_at_runtime()
    {
        var files = Emit(Fixture, Options(layers: "application,infrastructure"));
        RunDriver(files, """
            final class MemoryOrders implements Koine\Sales\Repositories\OrderRepository
            {
                /** @var array<string, Koine\Sales\Entities\Order> */
                public array $items = [];
                public int $updates = 0;
                public function get(Koine\Sales\ValueObjects\OrderId $id): ?Koine\Sales\Entities\Order { return $this->items[$id->value] ?? null; }
                public function save(Koine\Sales\Entities\Order $aggregate): void { $this->items[$aggregate->id->value] = $aggregate; }
                public function update(Koine\Sales\Entities\Order $aggregate): void { $this->updates++; }
            }

            final class MemoryUnitOfWork implements Koine\Sales\Abstractions\SalesUnitOfWork
            {
                public int $commits = 0;
                public function __construct(public MemoryOrders $repo = new MemoryOrders()) {}
                public function orders(): Koine\Sales\Repositories\OrderRepository { return $this->repo; }
                public function commit(): void { $this->commits++; }
            }

            final class Recorder implements Koine\Runtime\DomainEventDispatcher
            {
                /** @var list<string> */
                public array $events = [];
                public function dispatch(object $event): void { $this->events[] = (new ReflectionClass($event))->getShortName(); }
            }

            function check(bool $ok, string $message): void { if (!$ok) { fwrite(STDERR, $message . "\n"); exit(1); } }

            function expectThrows(string $class, callable $action, string $message): void
            {
                try { $action(); } catch (Throwable $e) { check($e instanceof $class, $message . ' (got ' . get_class($e) . ')'); return; }
                check(false, $message);
            }

            $uow = new MemoryUnitOfWork();
            $recorder = new Recorder();
            $h = Koine\Sales\Application\SalesHandlers::create($uow, $recorder);

            $order = ($h->orderOpen)(new Koine\Sales\Application\OrderOpenRequest(
                new Koine\Sales\ValueObjects\CustomerId('c1'), new Koine\Sales\ValueObjects\Money(new Koine\Runtime\Decimal('10'), 'EUR')));
            check(($uow->repo->items[$order->id->value] ?? null) === $order, 'the factory handler saves the aggregate');
            check($recorder->events === ['OrderPlaced'] && $order->domainEvents() === [], 'dispatched after commit, then cleared');
            check($uow->commits === 1, 'the factory handler commits');

            ($h->orderPlace)(new Koine\Sales\Application\OrderPlaceRequest($order->id));
            check($uow->repo->updates === 1, 'nothing tracks the loaded aggregate, so the handler writes it back through update');
            $summary = $h->orderById->handle(new Koine\Sales\Queries\OrderById($order->id));
            check($summary->status === Koine\Sales\Enums\OrderStatus::PLACED, 'the by-id query projects the aggregate');

            $missing = Koine\Sales\ValueObjects\OrderId::generate();
            expectThrows(Koine\Runtime\NotFoundException::class, fn () => ($h->orderPlace)(new Koine\Sales\Application\OrderPlaceRequest($missing)), 'unknown order (command)');
            expectThrows(Koine\Runtime\NotFoundException::class, fn () => $h->orderById->handle(new Koine\Sales\Queries\OrderById($missing)), 'unknown order (query)');
            expectThrows(LogicException::class, fn () => $h->ordersByStatus->handle(new Koine\Sales\Queries\OrdersByStatus(Koine\Sales\Enums\OrderStatus::DRAFT)), 'a non-identity query has no read store');

            $validator = new Koine\Sales\Application\OrderDiscountValidator();
            check($validator->validate(new Koine\Sales\Application\OrderDiscountRequest($order->id, 0)) === ['discount must be positive'], 'validator rejects');
            check($validator->validate(new Koine\Sales\Application\OrderDiscountRequest($order->id, 5)) === [], 'validator accepts');
            try {
                ($h->orderDiscount)(new Koine\Sales\Application\OrderDiscountRequest($order->id, 0));
                check(false, 'the handler must run its validator before touching the aggregate');
            } catch (Koine\Runtime\ValidationException $e) {
                check($e->errors === ['discount must be positive'], 'validation errors');
            }
            check($order->discounts === 0, 'a rejected request leaves the aggregate untouched');

            ($h->orderDiscount)(new Koine\Sales\Application\OrderDiscountRequest($order->id, 5));
            check($order->discounts === 5, 'the command handler runs the behavior');

            // The validators plug into the infrastructure pipeline too.
            $infra = Koine\Sales\Infrastructure\SalesInfrastructure::compose($uow, [$validator]);
            expectThrows(Koine\Runtime\ValidationException::class,
                fn () => $infra->dispatch(new Koine\Sales\Application\OrderDiscountRequest($order->id, 0), $h->orderDiscount), 'pipeline validation');

            expectThrows(LogicException::class, fn () => (new Koine\Sales\Application\OrderDeskApplication())->escalate($order->id), 'unbound use case');
            """);
    }

    [Fact]
    public void A_versioned_aggregate_persists_through_update()
    {
        const string src = """
            context Shop {
              aggregate Cart root Cart versioned {
                entity Cart identified by CartId { qty: Int  command bump { qty -> qty + 1 } }
              }
            }
            """;
        var files = Emit(src, Options());
        files.Single(f => f.RelativePath == "src/Shop/Application/CartBumpHandler.php").Contents
            .ShouldContain("$this->unitOfWork->carts()->update($aggregate);");
        TypeChecks(files);
    }

    [Fact]
    public void A_same_named_foreign_parameter_type_never_redirects_the_loaded_aggregate()
    {
        const string src = """
            context Billing {
              aggregate Order root Order { entity Order identified by OrderId { n: Int } }
            }
            context Sales {
              aggregate Order root Order {
                entity Order identified by OrderId { n: Int  command link(prev: Billing.OrderId) { n -> n + 1 } }
              }
            }
            """;
        var files = Emit(src, Options());
        var request = files.Single(f => f.RelativePath == "src/Sales/Application/OrderLinkRequest.php").Contents;
        request.ShouldContain("use Koine\\Sales\\ValueObjects\\OrderId;");
        files.Single(f => f.RelativePath == "src/Sales/Application/OrderLinkHandler.php").Contents
            .ShouldContain("use Koine\\Sales\\Entities\\Order;");
        // The foreign `prev` keeps its own class through an aliased import (#2139 batch, follow-up of #2273).
        request.ShouldContain("use Koine\\Billing\\ValueObjects\\OrderId as BillingOrderId;");
        request.ShouldContain("public BillingOrderId $prev");
        TypeChecks(files);
    }

    [Fact]
    public void Layer_first_roots_the_application_layer_and_the_arch_rule_covers_it()
    {
        var files = Emit(Fixture, Options(layers: "application,infrastructure", layout: "layerFirst", archTest: true));
        var handler = files.Single(f => f.RelativePath == "src/Application/Sales/OrderPlaceHandler.php").Contents;
        handler.ShouldContain("namespace Koine\\Application\\Sales;");
        handler.ShouldContain("use Koine\\Domain\\Sales\\Abstractions\\SalesUnitOfWork;");
        files.ShouldNotContain(f => f.RelativePath.StartsWith("src/Domain/", StringComparison.Ordinal)
                                    && f.Contents.Contains("Koine\\Application", StringComparison.Ordinal));
        var yaml = files.Single(f => f.RelativePath == "deptrac.yaml").Contents;
        yaml.ShouldContain("value: src/Application/.*");
        yaml.ShouldContain("        Application:\n            - Domain\n");
        TypeChecks(files);
    }

    // ---- #2270 namespace map under the layer-first layout -------------------------------------

    [Fact]
    public void Layer_first_honours_the_namespace_map()
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal) { ["Sales"] = @"Acme\Sales" };
        var files = Emit(Fixture, Options(layers: "application,infrastructure", layout: "layerFirst", namespaces: map));

        // The files still move under the layer roots; the remapped context keeps its remapped namespaces.
        files.Single(f => f.RelativePath == "src/Domain/Sales/Entities/Order.php").Contents
            .ShouldContain("namespace Acme\\Sales\\Entities;");
        var handler = files.Single(f => f.RelativePath == "src/Application/Sales/OrderPlaceHandler.php").Contents;
        handler.ShouldContain("namespace Acme\\Sales\\Application;");
        handler.ShouldContain("use Acme\\Sales\\Abstractions\\SalesUnitOfWork;");
        files.Single(f => f.RelativePath == "src/Infrastructure/Sales/TransactionBehavior.php").Contents
            .ShouldContain("namespace Acme\\Sales\\Infrastructure;");
        files.ShouldNotContain(f => f.Contents.Contains("Koine\\Domain\\Sales", StringComparison.Ordinal));
        TypeChecks(files);
    }
}
