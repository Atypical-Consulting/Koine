using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>PHP parity batch 1 (epic #2099): one snapshot + phpstan fact per construct.</summary>
public class PhpParityBatch1Tests
{
    private const string NoToolchainNotice =
        "No usable PHP toolchain (phpstan) available; phpstan --level max type-check not run. " +
        "Install phpstan (or set KOINE_PHPSTAN) — CI runs this for real.";

    private static IReadOnlyList<EmittedFile> Emit(string source)
    {
        var result = new KoineCompiler().Compile(source, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    /// <summary>Snapshot text without the (large, shared) runtime/composer/phpstan scaffolding.</summary>
    private static string Render(IEnumerable<EmittedFile> files, bool withRuntime = false) =>
        TestSupport.Render(files.Where(f => withRuntime || f.RelativePath.StartsWith("src/", StringComparison.Ordinal)));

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

    // #2127
    [Fact]
    public async Task Set_fields_are_deduplicated_in_the_constructor()
    {
        var files = Emit("""
            context Catalog {
              value Tag { label: String }
              value Product { tags: Set<String>  related: Set<Tag> }
              aggregate Item root Item { entity Item identified by ItemId { labels: Set<String> } }
            }
            """);
        var text = Render(files);
        text.ShouldContain("array_values(array_unique($tags, SORT_REGULAR))");
        await Snapshot.Match(text, "Snapshots");
        RunDriver(files, """
            $p = new Koine\Catalog\ValueObjects\Product(['a', 'b', 'a'], []);
            if ($p->tags !== ['a', 'b']) { fwrite(STDERR, "set not de-duplicated\n"); exit(1); }
            """);
        TypeChecks(files);
    }

    // #2128
    [Fact]
    public async Task Aggregate_root_implements_the_AggregateRoot_marker()
    {
        var files = Emit("""
            context Shop {
              aggregate Order root Order {
                entity Order identified by OrderId { note: String }
                entity Line identified by LineId { qty: Int }
              }
            }
            """);
        var text = Render(files, withRuntime: true);
        text.ShouldContain("class Order implements \\Koine\\Runtime\\AggregateRoot");
        text.ShouldContain("class Line\n");
        await Snapshot.Match(Render(files), "Snapshots");
        RunDriver(files, """
            $o = new Koine\Shop\Entities\Order(new Koine\Shop\ValueObjects\OrderId('x'), 'n');
            if (!($o instanceof Koine\Runtime\AggregateRoot)) { fwrite(STDERR, "not a root\n"); exit(1); }
            """);
        TypeChecks(files);
    }

    // #2131
    [Fact]
    public async Task Entity_with_a_factory_has_a_private_constructor_and_a_reconstitute_path()
    {
        var files = Emit("""
            context Shop {
              aggregate Order root Order {
                entity Order identified by OrderId {
                  note: String
                  create open(note: String) { }
                }
              }
            }
            """);
        var text = Render(files);
        text.ShouldContain("private function __construct(");
        text.ShouldContain("public static function reconstitute(");
        await Snapshot.Match(text, "Snapshots");
        RunDriver(files, """
            $id = new Koine\Shop\ValueObjects\OrderId('x');
            try { new Koine\Shop\Entities\Order($id, 'n'); fwrite(STDERR, "ctor is public\n"); exit(1); } catch (Error $e) { }
            $o = Koine\Shop\Entities\Order::reconstitute($id, 'n');
            if ($o->note !== 'n') { fwrite(STDERR, "reconstitute failed\n"); exit(1); }
            """);
        TypeChecks(files);
    }

    // #2132
    [Fact]
    public async Task Spec_call_inside_an_expression_calls_the_context_specifications_class()
    {
        var files = Emit("""
            context Sales {
              value Order { lineCount: Int  total: Int }
              spec IsLarge on Order = lineCount > 10 || total > 1000
              service OrderRouting {
                operation prio(o: Order): Bool = o.IsLarge()
              }
            }
            """);
        var text = Render(files);
        text.ShouldNotContain("unsupported call");
        text.ShouldContain("SalesSpecifications::isLarge($o)");
        await Snapshot.Match(text, "Snapshots");
        RunDriver(files, """
            $svc = new Koine\Sales\Services\OrderRouting();
            if ($svc->prio(new Koine\Sales\ValueObjects\Order(20, 1)) !== true) { fwrite(STDERR, "large not detected\n"); exit(1); }
            if ($svc->prio(new Koine\Sales\ValueObjects\Order(1, 1)) !== false) { fwrite(STDERR, "small flagged\n"); exit(1); }
            """);
        TypeChecks(files);
    }

    // #2133
    [Fact]
    public async Task Deprecated_types_and_members_get_a_PHPDoc_deprecated_tag()
    {
        var files = Emit("""
            context Billing {
              @deprecated("use Money") value OldMoney { amount: Decimal }
              value Money {
                amount: Decimal
                @deprecated("use amount") legacyAmount: Decimal
              }
              aggregate Item root Item {
                entity Item identified by ItemId { @deprecated("use name") label: String  name: String }
              }
            }
            """);
        var text = Render(files);
        text.ShouldContain("@deprecated use Money");
        text.ShouldContain("/** @deprecated use amount */");
        text.ShouldContain("@deprecated use name");
        await Snapshot.Match(text, "Snapshots");
        TypeChecks(files);
    }

    // #2134
    [Fact]
    public async Task Context_with_aggregates_gets_a_unit_of_work_contract()
    {
        var files = Emit("""
            context Ordering {
              aggregate Order root Order {
                entity Order identified by OrderId { note: String }
              }
              aggregate Category root Category {
                entity Category identified by CategoryId { name: String }
              }
            }
            """);
        var text = Render(files);
        text.ShouldContain("interface OrderingUnitOfWork");
        text.ShouldContain("public function orders(): OrderRepository;");
        text.ShouldContain("public function categories(): CategoryRepository;");
        text.ShouldContain("public function commit(): void;");
        await Snapshot.Match(text, "Snapshots");
        TypeChecks(files);
    }

    // #2135
    [Fact]
    public async Task Integration_event_implements_the_IntegrationEvent_marker()
    {
        var files = Emit("""
            context Ordering {
              integration event OrderPlaced { orderId: String }
              event OrderOpened { orderId: String }
            }
            """);
        var text = Render(files, withRuntime: true);
        text.ShouldContain("final class OrderPlaced implements \\Koine\\Runtime\\IntegrationEvent");
        text.ShouldContain("final class OrderOpened\n");
        await Snapshot.Match(Render(files), "Snapshots");
        RunDriver(files, """
            if (!(new Koine\Ordering\Events\OrderPlaced('o') instanceof Koine\Runtime\IntegrationEvent)) { fwrite(STDERR, "no marker\n"); exit(1); }
            if (new Koine\Ordering\Events\OrderOpened('o') instanceof Koine\Runtime\IntegrationEvent) { fwrite(STDERR, "domain event marked\n"); exit(1); }
            """);
        TypeChecks(files);
    }

    // #2137
    [Fact]
    public async Task Module_types_land_in_a_module_sub_namespace()
    {
        var files = Emit("""
            context Billing {
              enum Currency { Eur, Usd }
              module Pricing { value Money { amount: Decimal  currency: Currency } }
              module Invoicing {
                aggregate Invoice root Invoice {
                  entity Invoice identified by InvoiceId { total: Money }
                }
              }
            }
            """);
        var text = Render(files);
        text.ShouldContain("namespace Koine\\Billing\\Pricing\\ValueObjects;");
        text.ShouldContain("namespace Koine\\Billing\\Invoicing\\Entities;");
        text.ShouldContain("use Koine\\Billing\\Pricing\\ValueObjects\\Money;");
        text.ShouldContain("namespace Koine\\Billing\\Enums;");
        files.ShouldContain(f => f.RelativePath == "src/Billing/Pricing/ValueObjects/Money.php");
        await Snapshot.Match(text, "Snapshots");
        RunDriver(files, """
            $m = new Koine\Billing\Pricing\ValueObjects\Money(new Koine\Runtime\Decimal('1'), Koine\Billing\Enums\Currency::EUR);
            $i = new Koine\Billing\Invoicing\Entities\Invoice(new Koine\Billing\Invoicing\ValueObjects\InvoiceId('x'), $m);
            if ($i->total !== $m) { fwrite(STDERR, "module wiring broken\n"); exit(1); }
            """);
        TypeChecks(files);
    }

    // #2138
    [Fact]
    public async Task Shared_kernel_types_emit_once_into_a_dedicated_kernel_namespace()
    {
        var files = Emit("""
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
            """);
        var text = Render(files);
        text.ShouldContain("namespace Koine\\Sales__Shipping\\Kernel\\ValueObjects;");
        text.ShouldContain("use Koine\\Sales__Shipping\\Kernel\\ValueObjects\\Money;");
        files.Count(f => f.RelativePath.EndsWith("/Money.php", StringComparison.Ordinal)).ShouldBe(1);
        files.ShouldContain(f => f.RelativePath == "src/Sales__Shipping/Kernel/ValueObjects/Money.php");
        await Snapshot.Match(text, "Snapshots");
        RunDriver(files, """
            $m = new Koine\Sales__Shipping\Kernel\ValueObjects\Money(new Koine\Runtime\Decimal('1'));
            $q = new Koine\Sales\ValueObjects\Quote($m);
            $l = new Koine\Shipping\ValueObjects\Label($m);
            if ($q->price !== $l->cost) { fwrite(STDERR, "kernel type not shared\n"); exit(1); }
            """);
        TypeChecks(files);
    }
}
