using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// TypeScript emitter parity batch 3 (epic #2099): the application layer (#2107). Snapshots plus real
/// <c>tsc --strict</c> / <c>node</c> runs where behaviour is asserted.
/// </summary>
public class TypeScriptParityBatch3Tests
{
    private const string NoToolchainNotice =
        "No TypeScript toolchain (tsc) available locally; check not run. " +
        "Install TypeScript (or set KOINE_TSC) — CI runs this for real.";

    /// <summary>The application layer over the in-memory infrastructure, so the stack runs end to end.</summary>
    internal static readonly TsEmitterOptions AppOptions = new()
    {
        Layers = new HashSet<TsLayer> { TsLayer.Domain, TsLayer.Application, TsLayer.Infrastructure },
    };

    private static CompileResult Compile(string source, TsEmitterOptions? options = null)
    {
        var result = new KoineCompiler().Compile(source, new TypeScriptEmitter(options ?? AppOptions));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result;
    }

    private static string RunOk(CompileResult result, string driver)
    {
        var run = TestSupport.RunTypeScript(result.Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoToolchainNotice);
        run.Ok.ShouldBeTrue(run.Stdout + string.Join("\n", run.Errors));
        return run.Stdout;
    }

    // ---- #2107 application layer ------------------------------------------------------------------

    [Fact]
    public Task TypeScript_application_layer_emits_handlers_validators_and_wiring()
    {
        var result = Compile(R18CSharpApplicationTests.Fixture);
        return Snapshot.Match(TestSupport.Render(result.Files.Where(f => f.RelativePath.Contains("/application/", StringComparison.Ordinal)).ToList()), "Snapshots");
    }

    [Fact]
    public void Application_layer_type_checks_under_tsc_strict()
    {
        var check = TestSupport.TypeCheckTypeScript(Compile(R18CSharpApplicationTests.Fixture).Files);
        TestSupport.RequireOrSkip(check.ToolchainAvailable, NoToolchainNotice);
        check.Ok.ShouldBeTrue(string.Join("\n", check.Errors));
    }

    [Fact]
    public void Command_dispatched_through_the_application_handler_mutates_state_and_raises_events()
    {
        const string driver = """
            import { Decimal, DomainEvent, AggregateNotFoundError } from './runtime';
            import { registerSalesApplication } from './Sales/application/SalesApplication';
            import { UnitOfWork } from './Sales/infrastructure/UnitOfWork';
            import { CustomerIdNew } from './Sales/value-objects/CustomerId';
            import { Money } from './Sales/value-objects/Money';
            import { OrderIdNew } from './Sales/value-objects/OrderId';
            (async () => {
              const log: string[] = [];
              const uow = new UnitOfWork();
              const app = registerSalesApplication(uow, {
                dispatch: (e: DomainEvent) => { log.push(e.constructor.name); return Promise.resolve(); },
              });
              const order = await app.orderOpen.handle({ customer: CustomerIdNew(), total: new Money(new Decimal('5'), 'EUR') });
              await app.orderPlace.handle({ id: order.id });
              const stored = await uow.orders.getById(order.id);
              console.log('status=' + stored!.status.name);
              console.log('events=' + log.join(','));
              console.log('drained=' + order.domainEvents.length);
              const summary = await app.orderById.handle({ id: order.id });
              console.log('summary=' + summary.status.name);
              console.log('invalid=' + app.validators.orderOpen.validate({ customer: CustomerIdNew(), total: order.total }).length);
              try {
                await app.orderPlace.handle({ id: OrderIdNew() });
              } catch (e) {
                console.log('missing=' + (e instanceof AggregateNotFoundError));
              }
            })();
            """;
        var stdout = RunOk(Compile(R18CSharpApplicationTests.Fixture), driver);
        stdout.ShouldContain("status=Placed");
        stdout.ShouldContain("events=OrderPlaced,OrderPlaced");
        stdout.ShouldContain("drained=0");
        stdout.ShouldContain("summary=Placed");
        stdout.ShouldContain("invalid=0");
        stdout.ShouldContain("missing=true");
    }

    [Fact]
    public void Validator_rejects_a_request_violating_a_parameter_only_precondition()
    {
        const string source = """
            context Shop {
              aggregate Cart root Cart {
                entity Cart identified by CartId {
                  items: Int
                  command add(count: Int) {
                    requires count > 0 "count must be positive"
                    items -> items + count
                  }
                }
              }
            }
            """;
        const string driver = """
            import { CartAddRequestValidator } from './Shop/application/CartAddHandler';
            import { CartIdNew } from './Shop/value-objects/CartId';
            const v = new CartAddRequestValidator();
            console.log('bad=' + v.validate({ id: CartIdNew(), count: 0 }).join('|'));
            console.log('ok=' + v.validate({ id: CartIdNew(), count: 2 }).length);
            """;
        var stdout = RunOk(Compile(source), driver);
        stdout.ShouldContain("bad=count must be positive");
        stdout.ShouldContain("ok=0");
    }

    [Fact]
    public void Optional_query_result_and_criterion_type_check_and_a_miss_is_undefined()
    {
        const string source = """
            context Sales {
              aggregate Order root Order {
                entity Order identified by OrderId { note: String }
              }
              service Sales { usecase Ping() }
              readmodel OrderCard from Order { id note }
              query FindOrder(id: OrderId): OrderCard?
              query MaybeOrder(id: OrderId?): OrderCard
            }
            """;
        const string driver = """
            import { registerSalesApplication } from './Sales/application/SalesApplication';
            import { UnitOfWork } from './Sales/infrastructure/UnitOfWork';
            import { OrderIdNew } from './Sales/value-objects/OrderId';
            (async () => {
              const app = registerSalesApplication(new UnitOfWork());
              console.log('miss=' + (await app.findOrder.handle({ id: OrderIdNew() })));
            })();
            """;
        RunOk(Compile(source), driver).ShouldContain("miss=undefined");
    }

    [Fact]
    public void Application_layer_is_off_by_default()
    {
        var result = Compile(R18CSharpApplicationTests.Fixture, TsEmitterOptions.Empty);
        result.Files.ShouldNotContain(f => f.RelativePath.Contains("/application/", StringComparison.Ordinal));
        result.Files.Single(f => f.RelativePath == "runtime.ts").Contents.ShouldNotContain("DomainEventDispatcher");
    }

    [Fact]
    public void Application_layer_lands_under_the_layer_root_in_the_layer_first_layout()
    {
        var result = Compile(R18CSharpApplicationTests.Fixture, AppOptions with { LayerFirst = true });
        result.Files.ShouldContain(f => f.RelativePath == "application/Sales/SalesApplication.ts");
        var check = TestSupport.TypeCheckTypeScript(result.Files);
        TestSupport.RequireOrSkip(check.ToolchainAvailable, NoToolchainNotice);
        check.Ok.ShouldBeTrue(string.Join("\n", check.Errors));
    }

    // ---- #2110 realtime layer -----------------------------------------------------------------------

    /// <summary>The realtime layer (it implies the application layer) over the in-memory infrastructure.</summary>
    internal static readonly TsEmitterOptions RealtimeOptions = new()
    {
        Layers = new HashSet<TsLayer> { TsLayer.Domain, TsLayer.Application, TsLayer.Realtime, TsLayer.Infrastructure },
    };

    [Fact]
    public Task TypeScript_realtime_layer_emits_client_contract_hub_and_broadcaster()
    {
        var result = Compile(R18CSharpApplicationTests.Fixture, RealtimeOptions);
        return Snapshot.Match(TestSupport.Render(result.Files.Where(f => f.RelativePath.Contains("/realtime/", StringComparison.Ordinal)).ToList()), "Snapshots");
    }

    [Fact]
    public void Committed_event_is_broadcast_to_its_aggregate_group()
    {
        const string driver = """
            import { Decimal, RealtimeTransport } from './runtime';
            import { registerSalesApplication } from './Sales/application/SalesApplication';
            import { UnitOfWork } from './Sales/infrastructure/UnitOfWork';
            import { SalesRealtimeBroadcaster, SalesRealtimeHub } from './Sales/realtime/SalesRealtime';
            import { CustomerIdNew } from './Sales/value-objects/CustomerId';
            import { Money } from './Sales/value-objects/Money';
            (async () => {
              const log: string[] = [];
              const transport: RealtimeTransport = {
                send: (group, event) => { log.push('send ' + group + ' ' + event); return Promise.resolve(); },
                join: (connection, group) => { log.push('join ' + connection + ' ' + group); return Promise.resolve(); },
                leave: (connection, group) => { log.push('leave ' + connection + ' ' + group); return Promise.resolve(); },
              };
              const app = registerSalesApplication(new UnitOfWork(), new SalesRealtimeBroadcaster(transport));
              const order = await app.orderOpen.handle({ customer: CustomerIdNew(), total: new Money(new Decimal('5'), 'EUR') });
              await new SalesRealtimeHub(transport).joinOrder('c1', order.id.value);
              await app.orderPlace.handle({ id: order.id });
              const group = 'Order:' + order.id.value;
              console.log('sends=' + log.filter((l) => l === 'send ' + group + ' OrderPlaced').length);
              console.log('joined=' + log.includes('join c1 ' + group));
            })();
            """;
        var stdout = RunOk(Compile(R18CSharpApplicationTests.Fixture, RealtimeOptions), driver);
        stdout.ShouldContain("sends=2");
        stdout.ShouldContain("joined=true");
    }

    [Fact]
    public void Realtime_layer_is_skipped_when_no_event_carries_its_root_identity()
    {
        const string source = """
            context Shop {
              event Pinged { note: String }
              aggregate Cart root Cart {
                entity Cart identified by CartId {
                  items: Int
                  command ping { emit Pinged(note: "hi") }
                }
              }
            }
            """;
        var result = Compile(source, RealtimeOptions);
        result.Files.ShouldNotContain(f => f.RelativePath.Contains("/realtime/", StringComparison.Ordinal));
        result.Files.Single(f => f.RelativePath == "runtime.ts").Contents.ShouldNotContain("RealtimeTransport");
    }
}
