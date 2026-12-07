using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// PHP parity batch 2: <c>versioned</c> aggregates (#2129) and state-machine transition guards (#2130),
/// each executed with <c>php</c> and type-checked with <c>phpstan --level max</c> (skipped locally when
/// the toolchain is absent, a hard failure in CI).
/// </summary>
public class PhpParityBatch2Tests
{
    private const string NoPhp = "No PHP interpreter available locally; run not performed. CI runs this for real.";
    private const string NoPhpStan = "No phpstan available locally; type-check not run. CI runs this for real.";

    private const string Autoload = """
        <?php
        declare(strict_types=1);
        require __DIR__ . '/KoineRuntime.php';
        spl_autoload_register(function (string $c): void {
            $f = __DIR__ . '/src/' . str_replace('\\', '/', substr($c, 6)) . '.php';
            if (is_file($f)) { require $f; }
        });
        """;

    private static IReadOnlyList<EmittedFile> Emit(string src)
    {
        var result = new KoineCompiler().Compile(new[] { new SourceFile("m.koi", src) }, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        result.Diagnostics.ShouldNotContain(d => d.Code == "KOI1701", "PHP must no longer drop state-machine guards");
        return result.Files;
    }

    private static void TypeChecks(IReadOnlyList<EmittedFile> files)
    {
        var types = TestSupport.TypeCheckPhp(files);
        TestSupport.RequireOrSkip(types.ToolchainAvailable, NoPhpStan);
        types.Ok.ShouldBeTrue(string.Join("\n", types.Errors));
    }

    private static void Runs(IReadOnlyList<EmittedFile> files, string body)
    {
        var run = TestSupport.RunPhp(files, Autoload + "\n" + body);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoPhp);
        run.Ok.ShouldBeTrue(string.Join("\n", run.Errors));
    }

    private const string Versioned =
        """
        context Shop {
          aggregate Carts root Cart versioned {
            entity Cart identified by CartId {
              label: String
            }
          }
        }
        """;

    [Fact]
    public void Versioned_root_carries_a_version_and_a_concurrency_check()
    {
        var files = Emit(Versioned);
        var cart = files.Single(f => f.RelativePath.EndsWith("Entities/Cart.php", StringComparison.Ordinal)).Contents;
        cart.ShouldContain("public int $version = 0;");
        cart.ShouldContain("public function assertVersion(int $expected): void");

        TypeChecks(files);
        Runs(files, """
            use Koine\Shop\Entities\Cart;
            use Koine\Shop\ValueObjects\CartId;
            $cart = new Cart(CartId::generate(), 'x');
            $cart->assertVersion(0);
            $cart->version = 3;
            try { $cart->assertVersion(2); fwrite(STDERR, "stale write was accepted\n"); exit(1); }
            catch (\Koine\Runtime\ConcurrencyConflictException $e) {
                if ($e->expected !== 2 || $e->actual !== 3) { fwrite(STDERR, "wrong versions\n"); exit(1); }
            }
            """);
    }

    [Fact]
    public void Unversioned_root_has_no_version()
    {
        var files = Emit(Versioned.Replace(" versioned", ""));
        files.Single(f => f.RelativePath.EndsWith("Entities/Cart.php", StringComparison.Ordinal))
            .Contents.ShouldNotContain("$version");
    }

    private const string Machine =
        """
        context Shop {
          enum Status { Draft, Placed, Shipped, Cancelled }
          aggregate Orders root Order {
            entity Order identified by OrderId {
              status: Status = Draft
              paid:   Bool = false
              states status {
                Draft -> Placed, Cancelled
                Placed -> Shipped when paid
                Placed -> Cancelled
                Shipped
                Cancelled
              }
              command place { status -> Placed }
              command ship { status -> Shipped }
              command cancel { status -> Cancelled }
            }
          }
        }
        """;

    [Fact]
    public void State_machine_rejects_illegal_transitions_and_honours_guards_at_runtime()
    {
        var files = Emit(Machine);
        var order = files.Single(f => f.RelativePath.EndsWith("Entities/Order.php", StringComparison.Ordinal)).Contents;
        order.ShouldContain("illegal transition of status to Placed");
        order.ShouldContain("!\\in_array($this->status, [Status::DRAFT, Status::PLACED], true)");

        TypeChecks(files);
        Runs(files, """
            use Koine\Shop\Entities\Order;
            use Koine\Shop\ValueObjects\OrderId;
            use Koine\Runtime\DomainInvariantViolationException as V;
            function throws(callable $f): bool {
                try { $f(); } catch (V $e) { return true; }
                return false;
            }
            $o = new Order(OrderId::generate());
            if (!throws(fn() => $o->ship())) { fwrite(STDERR, "Draft -> Shipped must be illegal\n"); exit(1); }
            $o->place();
            if (!throws(fn() => $o->place())) { fwrite(STDERR, "Placed -> Placed must be illegal\n"); exit(1); }
            if (!throws(fn() => $o->ship())) { fwrite(STDERR, "unpaid Placed -> Shipped must be illegal\n"); exit(1); }
            $o->paid = true;
            $o->ship();
            if (!throws(fn() => $o->cancel())) { fwrite(STDERR, "Shipped -> Cancelled must be illegal\n"); exit(1); }
            $d = new Order(OrderId::generate());
            $d->cancel();
            """);
    }
}
