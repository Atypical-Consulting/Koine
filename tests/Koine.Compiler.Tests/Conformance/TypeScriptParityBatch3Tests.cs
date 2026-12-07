using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// TypeScript emitter parity batch 3 (epic #2099): the application (#2107), realtime (#2110) and API (#2109)
/// layers. Snapshots plus real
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

    // ---- #2109 API layer --------------------------------------------------------------------------

    /// <summary>The API layer (it implies the application layer) over the in-memory infrastructure.</summary>
    internal static readonly TsEmitterOptions ApiOptions = new()
    {
        Layers = new HashSet<TsLayer> { TsLayer.Domain, TsLayer.Application, TsLayer.Api, TsLayer.Infrastructure },
    };

    /// <summary>R19 annotations: a PUT whose <c>{id}</c> binds the aggregate identity behind an admin role, a
    /// parameterless factory, and a GET query whose criterion binds from the route with an optional result.</summary>
    private const string AnnotatedApiSource = """
        context Sales {
          enum OrderStatus { Draft, Placed }
          aggregate Order root Order {
            entity Order identified by OrderId {
              status: OrderStatus = Draft

              @route("/orders/{id}")
              @put
              @auth("admin")
              command place {
                requires status == Draft   "order must be a draft to place"
                status -> Placed
              }

              create open { }
            }
          }
          readmodel OrderSummary from Order { id status }

          @route("/orders/{id}")
          query OrderById(id: OrderId): OrderSummary?
        }
        """;

    [Fact]
    public Task TypeScript_api_layer_maps_routes_onto_the_application_handlers()
    {
        var result = Compile(R18CSharpApplicationTests.Fixture, ApiOptions);
        return Snapshot.Match(TestSupport.Render(result.Files.Where(f => f.RelativePath.Contains("/api/", StringComparison.Ordinal)).ToList()), "Snapshots");
    }

    [Fact]
    public void Api_layer_type_checks_under_tsc_strict()
    {
        foreach (var source in new[] { R18CSharpApplicationTests.Fixture, AnnotatedApiSource })
        {
            var check = TestSupport.TypeCheckTypeScript(Compile(source, ApiOptions).Files);
            TestSupport.RequireOrSkip(check.ToolchainAvailable, NoToolchainNotice);
            check.Ok.ShouldBeTrue(string.Join("\n", check.Errors));
        }
    }

    [Fact]
    public void Request_routed_through_the_api_reaches_the_handler_and_maps_400_and_404()
    {
        const string driver = """
            import { dispatchApi } from './runtime';
            import { salesRoutes } from './Sales/api/SalesRoutes';
            import { registerSalesApplication } from './Sales/application/SalesApplication';
            import { UnitOfWork } from './Sales/infrastructure/UnitOfWork';
            (async () => {
              const routes = salesRoutes(registerSalesApplication(new UnitOfWork(), { dispatch: () => Promise.resolve() }));
              const opened = await dispatchApi(routes, { method: 'POST', path: '/order/open', body: { customer: 'c-1', total: { amount: '5', currency: 'EUR' } } });
              const id = (opened.body as { id: { value: string } }).id.value;
              console.log('open=' + opened.status);
              const placed = await dispatchApi(routes, { method: 'post', path: '/order/place', body: { id } });
              console.log('place=' + placed.status + ' ' + JSON.stringify(placed.body));
              const found = await dispatchApi(routes, { method: 'GET', path: '/order-by-id', query: { id } });
              console.log('query=' + found.status + ' ' + (found.body as { status: { name: string } }).status.name);
              const missing = await dispatchApi(routes, { method: 'POST', path: '/order/place', body: { id: 'nope' } });
              console.log('missing=' + missing.status);
              const negative = await dispatchApi(routes, { method: 'POST', path: '/order/open', body: { customer: 'c-1', total: { amount: '-1', currency: 'EUR' } } });
              console.log('negative=' + negative.status + ' ' + JSON.stringify(negative.body));
              const malformed = await dispatchApi(routes, { method: 'POST', path: '/order/open', body: { total: 3 } });
              console.log('malformed=' + malformed.status + ' ' + JSON.stringify(malformed.body));
              console.log('unknown=' + (await dispatchApi(routes, { method: 'GET', path: '/nowhere' })).status);
            })();
            """;
        var stdout = RunOk(Compile(R18CSharpApplicationTests.Fixture, ApiOptions), driver);
        stdout.ShouldContain("open=200");
        stdout.ShouldContain("place=200 undefined");
        stdout.ShouldContain("query=200 Placed");
        stdout.ShouldContain("missing=404");
        stdout.ShouldContain("negative=400 {\"errors\":[\"amount cannot be negative\"]}");
        stdout.ShouldContain("malformed=400 {\"errors\":[\"customer: expected a string\"]}");
        stdout.ShouldContain("unknown=404");
    }

    [Fact]
    public void Annotated_route_binds_the_identity_from_the_path_and_enforces_its_role()
    {
        const string driver = """
            import { dispatchApi } from './runtime';
            import { salesRoutes } from './Sales/api/SalesRoutes';
            import { registerSalesApplication } from './Sales/application/SalesApplication';
            import { UnitOfWork } from './Sales/infrastructure/UnitOfWork';
            (async () => {
              const routes = salesRoutes(registerSalesApplication(new UnitOfWork()));
              const opened = await dispatchApi(routes, { method: 'POST', path: '/order/open' });
              const id = (opened.body as { id: { value: string } }).id.value;
              const path = '/orders/' + id;
              console.log('anonymous=' + (await dispatchApi(routes, { method: 'PUT', path })).status);
              console.log('forbidden=' + (await dispatchApi(routes, { method: 'PUT', path, roles: ['clerk'] })).status);
              // The body's id is ignored: the route value wins, as in C#'s `with { Id = id }` rebind.
              const placed = await dispatchApi(routes, { method: 'PUT', path, roles: ['admin'], body: { id: 'ignored' } });
              console.log('placed=' + placed.status);
              const found = await dispatchApi(routes, { method: 'GET', path });
              console.log('found=' + found.status + ' ' + (found.body as { status: { name: string } }).status.name);
              console.log('miss=' + (await dispatchApi(routes, { method: 'GET', path: '/orders/nope' })).status);
              const again = await dispatchApi(routes, { method: 'PUT', path, roles: ['admin'] });
              console.log('again=' + again.status + ' ' + JSON.stringify(again.body));
            })();
            """;
        var stdout = RunOk(Compile(AnnotatedApiSource, ApiOptions), driver);
        stdout.ShouldContain("anonymous=401");
        stdout.ShouldContain("forbidden=403");
        stdout.ShouldContain("placed=200");
        stdout.ShouldContain("found=200 Placed");
        stdout.ShouldContain("miss=404");
        stdout.ShouldContain("again=400 {\"errors\":[\"order must be a draft to place\"]}");
    }

    [Fact]
    public void Dispatcher_prefers_a_literal_segment_and_honours_optional_and_catch_all_tokens()
    {
        const string driver = """
            import { ApiRoute, dispatchApi } from './runtime';
            const route = (path: string): ApiRoute => ({
              method: 'GET', path, handle: (r) => Promise.resolve({ status: 200, body: path + ' ' + JSON.stringify(r.params) }),
            });
            const routes = [route('/orders/{id}'), route('/orders/pending'), route('/files/{*rest}'), route('/pages/{page?}')];
            (async () => {
              for (const path of ['/orders/pending', '/ORDERS/42', '/files/a/b%20c', '/pages', '/pages/2']) {
                console.log((await dispatchApi(routes, { method: 'get', path })).body);
              }
            })();
            """;
        var stdout = RunOk(Compile(R18CSharpApplicationTests.Fixture, ApiOptions), driver);
        stdout.ShouldContain("/orders/pending {}");
        stdout.ShouldContain("/orders/{id} {\"id\":\"42\"}");
        stdout.ShouldContain("/files/{*rest} {\"rest\":\"a/b c\"}");
        stdout.ShouldContain("/pages/{page?} {}");
        stdout.ShouldContain("/pages/{page?} {\"page\":\"2\"}");
    }

    [Fact]
    public void Api_layer_is_off_by_default_and_implied_by_the_api_selector()
    {
        var off = Compile(R18CSharpApplicationTests.Fixture);
        off.Files.ShouldNotContain(f => f.RelativePath.Contains("/api/", StringComparison.Ordinal));
        off.Files.Single(f => f.RelativePath == "runtime.ts").Contents.ShouldNotContain("ApiRoute");

        var emitter = new TypeScriptEmitterProvider().Create(new Koine.Compiler.Emit.EmitterOptions(
            new Dictionary<string, string>(StringComparer.Ordinal), Layers: "api"));
        var on = new KoineCompiler().Compile(R18CSharpApplicationTests.Fixture, emitter);
        on.Files.ShouldContain(f => f.RelativePath == "Sales/api/SalesRoutes.ts");
        on.Files.ShouldContain(f => f.RelativePath == "Sales/application/SalesApplication.ts");
    }
}
