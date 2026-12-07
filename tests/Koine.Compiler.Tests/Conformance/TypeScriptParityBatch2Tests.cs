using System.Text.RegularExpressions;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// TypeScript emitter parity batch 2 (epic #2099): optimistic concurrency (#2102), state-machine
/// transition guards (#2103) and the layer-first layout + boundary rule (#2111). Snapshots plus real
/// <c>tsc --strict</c> / <c>node</c> runs where behaviour is asserted.
/// </summary>
public class TypeScriptParityBatch2Tests
{
    private const string NoToolchainNotice =
        "No TypeScript toolchain (tsc) available locally; check not run. " +
        "Install TypeScript (or set KOINE_TSC) — CI runs this for real.";

    private static readonly TsEmitterOptions InfraOptions = TypeScriptInfrastructureSnapshotTests.InfraOptions;

    private static CompileResult Compile(string source, TsEmitterOptions? options = null)
    {
        var result = new KoineCompiler().Compile(source, new TypeScriptEmitter(options ?? TsEmitterOptions.Empty));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result;
    }

    private static string Find(CompileResult result, string fileName) =>
        result.Files.Single(f => f.RelativePath.EndsWith(fileName, StringComparison.Ordinal)).Contents;

    private static void RunsOk(CompileResult result, string driver, string expectedStdout)
    {
        var run = TestSupport.RunTypeScript(result.Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoToolchainNotice);
        run.Ok.ShouldBeTrue(run.Stdout + string.Join("\n", run.Errors));
        run.Stdout.ShouldContain(expectedStdout);
    }

    // ---- #2102 optimistic concurrency ------------------------------------------------------------

    private const string VersionedFixture = """
        context Shop {
          aggregate Cart root Cart versioned {
            entity Cart identified by CartId {
              owner: String
            }
          }
          aggregate Plain root Plain {
            entity Plain identified by PlainId {
              n: Int
            }
          }
        }
        """;

    [Fact]
    public Task TypeScript_versioned_aggregate_emits_version_and_checked_repository()
    {
        var result = Compile(VersionedFixture, InfraOptions);
        var files = result.Files
            .Where(f => f.RelativePath.EndsWith("Cart.ts", StringComparison.Ordinal)
                || f.RelativePath.EndsWith("CartRepository.ts", StringComparison.Ordinal)
                || f.RelativePath.EndsWith("ICartRepository.ts", StringComparison.Ordinal)
                || f.RelativePath.EndsWith("PlainRepository.ts", StringComparison.Ordinal))
            .ToList();
        return Snapshot.Match(TestSupport.Render(files), "Snapshots");
    }

    [Fact]
    public void Versioned_aggregate_rejects_a_stale_write_at_runtime()
    {
        var result = Compile(VersionedFixture, InfraOptions);
        const string driver = """
            import { Cart } from './Shop/Cart';
            import { CartIdNew } from './Shop/value-objects/CartId';
            import { CartRepository } from './Shop/infrastructure/CartRepository';
            import { ConcurrencyConflictError } from './infrastructure-runtime';
            (async () => {
              const repo = new CartRepository();
              const cart = new Cart(CartIdNew(), 'me');
              await repo.add(cart);
              const loadedVersion = cart.version;
              await repo.update(cart, loadedVersion);
              console.log('version=' + cart.version);
              try {
                await repo.update(cart, loadedVersion);
                console.log('no-throw');
              } catch (e) {
                console.log('stale=' + (e instanceof ConcurrencyConflictError));
              }
            })();
            """;
        RunsOk(result, driver, "version=1");
        var run = TestSupport.RunTypeScript(result.Files, driver);
        if (run.ToolchainAvailable)
        {
            run.Stdout.ShouldContain("stale=true");
        }
    }

    [Fact]
    public void Model_without_a_versioned_aggregate_emits_no_concurrency_error()
    {
        var result = Compile("context Shop { aggregate Cart root Cart { entity Cart identified by CartId { owner: String } } }", InfraOptions);
        Find(result, "infrastructure-runtime.ts").ShouldNotContain("ConcurrencyConflictError");
        Find(result, "Cart.ts").ShouldNotContain("version");
    }

    // ---- #2241 follow-up: implicit stale-write detection --------------------------------------------

    [Fact]
    public void Versioned_repository_catches_a_stale_write_without_an_explicit_expected_version()
    {
        const string source = """
            context Shop {
              aggregate Basket root Cart versioned {
                entity Cart identified by CartId {
                  owner: String
                }
              }
            }
            """;
        const string driver = """
            import { Cart } from './Shop/Cart';
            import { CartId, CartIdNew } from './Shop/value-objects/CartId';
            import { CartRepository } from './Shop/infrastructure/CartRepository';
            import { ConcurrencyConflictError, InMemoryStore } from './infrastructure-runtime';
            (async () => {
              const store = new InMemoryStore<CartId, Cart>((c) => c.id);
              const writerA = new CartRepository(store);
              const writerB = new CartRepository(store);
              const id = CartIdNew();
              await writerA.add(new Cart(id, 'me'));
              const a = await writerA.getById(id);
              const b = await writerB.getById(id);
              await writerA.update(a!);
              console.log('version=' + a!.version);
              try {
                await writerB.update(b!);
                console.log('no-throw');
              } catch (e) {
                console.log('stale=' + (e instanceof ConcurrencyConflictError));
              }
              await writerA.update(a!);
              console.log('fresh=' + a!.version);
            })();
            """;
        var run = TestSupport.RunTypeScript(Compile(source, InfraOptions).Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoToolchainNotice);
        run.Ok.ShouldBeTrue(run.Stdout + string.Join("\n", run.Errors));
        run.Stdout.ShouldContain("version=1");
        run.Stdout.ShouldContain("stale=true");
        run.Stdout.ShouldContain("fresh=2");
    }

    // ---- #2103 state-machine transition guards ---------------------------------------------------

    private const string StatesFixture = """
        context Sales {
          enum OrderStatus { Draft, Placed, Shipped, Cancelled }
          aggregate Order root Order {
            entity Order identified by OrderId {
              status:      OrderStatus = Draft
              isFullyPaid: Bool

              states status {
                Draft  -> Placed, Cancelled
                Placed -> Shipped when isFullyPaid
                Placed -> Cancelled
                Shipped
                Cancelled
              }

              command place  { status -> Placed }
              command ship   { status -> Shipped }
              command cancel { status -> Cancelled }
            }
          }
        }
        """;

    [Fact]
    public Task TypeScript_state_machine_commands_guard_their_legal_sources()
    {
        var result = Compile(StatesFixture);
        return Snapshot.Match(TestSupport.Render(result.Files.Where(f => f.RelativePath.EndsWith("/Order.ts", StringComparison.Ordinal)).ToList()), "Snapshots");
    }

    [Fact]
    public void Illegal_transition_throws_at_runtime()
    {
        var result = Compile(StatesFixture);
        const string driver = """
            import { Order } from './Sales/Order';
            import { OrderIdNew } from './Sales/value-objects/OrderId';
            import { DomainInvariantViolationError } from './runtime';
            const attempt = (label: string, f: () => void) => {
              try { f(); console.log(label + '=ok'); }
              catch (e) { console.log(label + '=' + (e instanceof DomainInvariantViolationError ? 'illegal' : 'other')); }
            };
            const draft = new Order(OrderIdNew(), true);
            attempt('shipFromDraft', () => draft.ship());
            attempt('place', () => draft.place());
            attempt('placeAgain', () => draft.place());
            attempt('shipPaid', () => draft.ship());
            attempt('cancelShipped', () => draft.cancel());
            const unpaid = new Order(OrderIdNew(), false);
            unpaid.place();
            attempt('shipUnpaid', () => unpaid.ship());
            """;
        var run = TestSupport.RunTypeScript(result.Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoToolchainNotice);
        run.Ok.ShouldBeTrue(run.Stdout + string.Join("\n", run.Errors));
        run.Stdout.ShouldContain("shipFromDraft=illegal");
        run.Stdout.ShouldContain("place=ok");
        run.Stdout.ShouldContain("placeAgain=illegal");
        run.Stdout.ShouldContain("shipPaid=ok");
        run.Stdout.ShouldContain("cancelShipped=illegal");
        run.Stdout.ShouldContain("shipUnpaid=illegal");
    }

    // ---- #2111 layer-first layout + boundary rule ------------------------------------------------

    private static readonly TsEmitterOptions LayerFirst = new()
    {
        Layers = InfraOptions.Layers,
        LayerFirst = true,
        EmitArchTest = true,
    };

    [Fact]
    public Task TypeScript_layer_first_layout_places_files_under_their_layer()
    {
        var result = Compile(TypeScriptInfrastructureSnapshotTests.Fixture, LayerFirst);
        var tree = string.Join("\n", result.Files.Select(f => f.RelativePath).OrderBy(p => p, StringComparer.Ordinal));
        return Snapshot.Match(tree + "\n\n" + Find(result, ".dependency-cruiser.cjs"), "Snapshots");
    }

    [Fact]
    public void Default_layout_is_unchanged_and_emits_no_arch_rule()
    {
        var result = Compile(TypeScriptInfrastructureSnapshotTests.Fixture, InfraOptions);
        result.Files.ShouldNotContain(f => f.RelativePath.StartsWith("domain/", StringComparison.Ordinal));
        result.Files.ShouldNotContain(f => f.RelativePath == ".dependency-cruiser.cjs");
    }

    [Fact]
    public void Layer_first_domain_modules_never_import_the_infrastructure_layer()
    {
        var result = Compile(TypeScriptInfrastructureSnapshotTests.Fixture, LayerFirst);
        var importRx = new Regex(@"from '(\.[^']*)'", RegexOptions.CultureInvariant);
        var domain = result.Files.Where(f => f.RelativePath.StartsWith("domain/", StringComparison.Ordinal)).ToList();
        domain.ShouldNotBeEmpty();
        foreach (var file in domain)
        {
            var dir = Path.GetDirectoryName(file.RelativePath)!;
            foreach (Match m in importRx.Matches(file.Contents))
            {
                var target = Path.GetFullPath(Path.Combine("/", dir, m.Groups[1].Value)).TrimStart('/');
                target.StartsWith("infrastructure", StringComparison.Ordinal).ShouldBeFalse($"{file.RelativePath} imports {m.Groups[1].Value}");
            }
        }

        result.Files.ShouldContain(f => f.RelativePath.StartsWith("infrastructure/", StringComparison.Ordinal));
    }

    [Fact]
    public void Layer_first_output_typechecks_and_runs()
    {
        var result = Compile(TypeScriptInfrastructureSnapshotTests.Fixture, LayerFirst);
        var check = TestSupport.TypeCheckTypeScript(result.Files);
        TestSupport.RequireOrSkip(check.ToolchainAvailable, NoToolchainNotice);
        check.Ok.ShouldBeTrue(string.Join("\n", check.Errors));

        const string driver = """
            import { Customer } from './domain/Sales/Customer';
            import { CustomerIdNew } from './domain/Sales/value-objects/CustomerId';
            import { CustomerRepository } from './infrastructure/Sales/CustomerRepository';
            (async () => {
              const repo = new CustomerRepository();
              const c = new Customer(CustomerIdNew(), 'ada');
              await repo.add(c);
              console.log('found=' + ((await repo.getById(c.id)) === c));
            })();
            """;
        RunsOk(result, driver, "found=true");
    }
}
