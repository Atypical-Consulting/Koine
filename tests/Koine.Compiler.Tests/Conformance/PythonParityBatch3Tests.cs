using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Emitter-parity batch 3 for Python (epic #2099): the application layer (#2119), the realtime layer
/// (#2122) and the API layer (#2121). Each snapshot is paired with a real-toolchain fact
/// (<c>mypy --strict</c>, and a <c>python</c> run asserting behaviour) funneled through
/// <see cref="TestSupport.RequireOrSkip"/>.
/// </summary>
public class PythonParityBatch3Tests
{
    private const string NoMypy = "No Python toolchain (mypy) available locally; type-check not run. CI runs this for real.";
    private const string NoPython = "No Python interpreter available locally; run not performed. CI runs this for real.";

    internal const string Fixture = """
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
        }
        """;

    private static PythonEmitter WithLayers(string layers) =>
        (PythonEmitter)new PythonEmitterProvider().Create(new EmitterOptions(new Dictionary<string, string>(), Layers: layers));

    private static IReadOnlyList<EmittedFile> Emit(string source, string layers)
    {
        var result = new KoineCompiler().Compile(source, WithLayers(layers));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static void TypeChecks(IReadOnlyList<EmittedFile> files)
    {
        var r = TestSupport.TypeCheckPython(files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoMypy);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    private static void Runs(IReadOnlyList<EmittedFile> files, string driver)
    {
        var r = TestSupport.RunPython(files, driver);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoPython);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    private static string Render(IReadOnlyList<EmittedFile> files, params string[] paths) =>
        TestSupport.Render(files.Where(f => paths.Contains(f.RelativePath)));

    // ---- #2256 empty command body --------------------------------------------------------------

    private const string EmptyCommandFixture = """
        context Sales {
          aggregate Order root Order {
            entity Order identified by OrderId {
              total: Int
              command submit {}
            }
          }
        }
        """;

    [Fact]
    public Task An_empty_command_body_emits_pass()
    {
        var files = Emit(EmptyCommandFixture, "domain");
        return Snapshot.Match(Render(files, "sales/order.py"), "Snapshots");
    }

    [Fact]
    public void An_empty_command_compiles_typechecks_and_runs()
    {
        var files = Emit(EmptyCommandFixture, "domain");
        TypeChecks(files);
        Runs(files, """
            from sales.order import Order
            from sales.value_objects.order_id import OrderId

            order = Order(OrderId.new(), 1)
            assert order.submit() is None
            """);
    }

    // ---- #2119 application layer --------------------------------------------------------------

    [Fact]
    public Task Application_layer_emits_handlers_validators_and_wiring()
    {
        var files = Emit(Fixture, "application");
        return Snapshot.Match(Render(files, "sales/application/handlers.py", "koine_application.py"), "Snapshots");
    }

    [Fact]
    public void Application_layer_typechecks_on_its_own()
    {
        TypeChecks(Emit(Fixture, "application"));
    }

    [Fact]
    public void Application_handlers_commit_dispatch_project_and_reject_at_runtime()
    {
        var files = Emit(Fixture, "application,infrastructure");
        TypeChecks(files);
        Runs(files, """
            import asyncio
            from decimal import Decimal

            from koine_application import NotFoundError, ValidationError
            from sales.application.handlers import (
                OrderDiscountRequest, OrderDiscountValidator, OrderOpenRequest, OrderPlaceRequest, create_sales_handlers,
            )
            from sales.value_objects.customer_id import CustomerId
            from sales.enums.order_status import OrderStatus
            from sales.infrastructure.unit_of_work import UnitOfWork
            from sales.value_objects.order_id import OrderId
            from sales.queries.order_by_id import OrderById
            from sales.queries.orders_by_status import OrdersByStatus
            from sales.value_objects.money import Money


            class Recorder:
                def __init__(self) -> None:
                    self.events: list[str] = []

                async def dispatch(self, event: object) -> None:
                    self.events.append(type(event).__name__)


            async def main() -> None:
                uow, recorder = UnitOfWork(), Recorder()
                handlers = create_sales_handlers(uow, recorder)

                order = await handlers.order_open.handle(OrderOpenRequest(CustomerId.new(), Money(Decimal("10"), "EUR")))
                assert await uow.orders.get(order.id) is order, "the factory handler adds the aggregate"
                assert recorder.events == ["OrderPlaced"] and order.domain_events == (), "dispatched after commit, then cleared"

                await handlers.order_place.handle(OrderPlaceRequest(order.id))
                summary = await handlers.order_by_id.handle(OrderById(order.id))
                assert summary.status == OrderStatus.PLACED, summary

                for missing in (handlers.order_place.handle(OrderPlaceRequest(OrderId.new())), handlers.order_by_id.handle(OrderById(OrderId.new()))):
                    try:
                        await missing
                    except NotFoundError:
                        pass
                    else:
                        raise SystemExit("expected NotFoundError for an unknown order")

                try:
                    await handlers.orders_by_status.handle(OrdersByStatus(OrderStatus.DRAFT))
                except NotImplementedError:
                    pass
                else:
                    raise SystemExit("a non-identity query has no read store to answer from")

                validator = OrderDiscountValidator()
                assert validator.validate(OrderDiscountRequest(order.id, 0)) == ["discount must be positive"]
                assert validator.validate(OrderDiscountRequest(order.id, 5)) == []
                try:
                    await handlers.order_discount.handle(OrderDiscountRequest(order.id, 0))
                except ValidationError as error:
                    assert error.errors == ["discount must be positive"], error.errors
                else:
                    raise SystemExit("the handler must run its validator before touching the aggregate")
                assert order.discounts == 0

                await handlers.order_discount.handle(OrderDiscountRequest(order.id, 5))
                assert order.discounts == 5


            asyncio.run(main())
            """);
    }

    private const string PublishingFixture = """
        context Billing {
          publishes ChargedOut
          integration event ChargedOut { amount: Decimal }
          aggregate Invoicing root Invoice {
            entity Invoice identified by InvoiceId {
              tax: Int
              command raiseCharge {
                publish ChargedOut(amount: tax)
              }
            }
          }
        }
        """;

    [Fact]
    public void A_publishing_command_handler_relays_integration_events_to_the_unit_of_work_before_commit()
    {
        var files = Emit(PublishingFixture, "application,infrastructure");
        var handlers = files.Single(f => f.RelativePath == "billing/application/handlers.py").Contents;
        handlers.IndexOf("self._uow.enqueue(integration_event)", StringComparison.Ordinal)
            .ShouldBeLessThan(handlers.IndexOf("await self._uow.save_changes()", StringComparison.Ordinal));
        files.Single(f => f.RelativePath == "billing/abstractions/billing_unit_of_work.py").Contents
            .ShouldContain("def enqueue(self, integration_event: object) -> None: ...");
        TypeChecks(files);
        Runs(files, """
            import asyncio

            from billing.application.handlers import InvoiceRaiseChargeRequest, create_billing_handlers
            from billing.infrastructure.unit_of_work import UnitOfWork
            from billing.invoice import Invoice
            from billing.value_objects.invoice_id import InvoiceId
            from koine_infrastructure import InMemoryOutboxStore


            async def main() -> None:
                outbox = InMemoryOutboxStore()
                uow = UnitOfWork(outbox=outbox)
                invoice = Invoice(InvoiceId.new(), 7)
                await uow.invoices.save(invoice)
                await create_billing_handlers(uow).invoice_raise_charge.handle(InvoiceRaiseChargeRequest(invoice.id))
                assert invoice.integration_events == ()
                assert len(await outbox.unprocessed()) == 1


            asyncio.run(main())
            """);
    }

    [Fact]
    public void Without_the_application_layer_the_unit_of_work_contract_is_unchanged()
    {
        Emit(PublishingFixture, "infrastructure")
            .Single(f => f.RelativePath == "billing/abstractions/billing_unit_of_work.py").Contents
            .ShouldNotContain("enqueue");
    }

    [Fact]
    public void Layer_first_roots_the_application_layer_and_its_arch_test_still_passes()
    {
        var emitter = (PythonEmitter)new PythonEmitterProvider().Create(new EmitterOptions(
            new Dictionary<string, string>(), Layout: "layerFirst", Layers: "application,infrastructure", EmitArchTest: true));
        var result = new KoineCompiler().Compile(Fixture, emitter);
        result.Success.ShouldBeTrue();
        var files = result.Files;
        files.Select(f => f.RelativePath).ShouldContain("application/sales/handlers.py");
        TypeChecks(files);
        Runs(files.Append(new EmittedFile("tests/__init__.py", "")).ToList(),
            "from tests.test_layer_boundaries import test_domain_does_not_depend_on_outer_layers as t\nt()\n");
    }

    private const string ServiceFixture = """
        context Sales {
          aggregate Order root Order {
            repository { operations: getById, add }
            entity Order identified by OrderId {
              total: Int
              command discount(amount: Int) {
                requires amount > 0   "discount must be positive"
                total -> total - amount
              }
              create open(total: Int) {}
            }
          }
          service OrderAppService {
            usecase Reprice(order: OrderId, total: Int): OrderId
            usecase Archive(order: OrderId)
          }
        }
        """;

    [Fact]
    public Task A_service_with_use_cases_gets_an_application_stub_implementation()
    {
        var files = Emit(ServiceFixture, "application");
        return Snapshot.Match(Render(files, "sales/application/order_app_service_application.py"), "Snapshots");
    }

    [Fact]
    public void The_service_stub_typechecks_and_raises_until_wired()
    {
        var files = Emit(ServiceFixture, "application,infrastructure");
        TypeChecks(files);
        Runs(files, """
            import asyncio

            from sales.application.order_app_service_application import OrderAppServiceApplication
            from sales.value_objects.order_id import OrderId


            async def main() -> None:
                service = OrderAppServiceApplication()
                try:
                    await service.archive(OrderId.new())
                except NotImplementedError as error:
                    assert "OrderAppService.Archive" in str(error), error
                else:
                    raise SystemExit("an unbound use case must raise")


            asyncio.run(main())
            """);
    }

    [Fact]
    public void The_router_answers_a_failed_validator_with_a_422()
    {
        var files = Emit(ServiceFixture, "api,infrastructure");
        TypeChecks(files);
        Runs(files, FakeFastApi + """
            import asyncio

            from fastapi import HTTPException
            from sales.api.router import create_sales_router
            from sales.application.handlers import OrderDiscountRequest, OrderOpenRequest, create_sales_handlers
            from sales.infrastructure.unit_of_work import UnitOfWork


            async def main() -> None:
                router = create_sales_router(create_sales_handlers(UnitOfWork()))
                order = await router.routes[("POST", "/order/open")][0](OrderOpenRequest(5))
                discount = router.routes[("POST", "/order/discount")][0]
                try:
                    await discount(OrderDiscountRequest(order.id, 0))
                except HTTPException as error:
                    assert error.status_code == 422 and error.detail == ["discount must be positive"], error.detail
                else:
                    raise SystemExit("a failed validator must surface as a 422")
                await discount(OrderDiscountRequest(order.id, 2))
                assert order.total == 3


            asyncio.run(main())
            """);
    }

    // ---- #2256 stale-version catch ----------------------------------------------------------------

    private const string VersionedFixture = """
        context Shop {
          aggregate Cart root Cart versioned {
            repository { operations: getById, add, update }
            entity Cart identified by CartId { owner: String }
          }
        }
        """;

    [Fact]
    public Task A_versioned_repository_remembers_the_version_it_loaded()
    {
        var files = Emit(VersionedFixture, "domain,infrastructure");
        return Snapshot.Match(Render(files, "shop/infrastructure/cart_repository_impl.py"), "Snapshots");
    }

    [Fact]
    public void A_stale_writer_sharing_a_store_is_rejected_at_runtime()
    {
        var files = Emit(VersionedFixture, "domain,infrastructure");
        TypeChecks(files);
        Runs(files, """
            import asyncio

            from koine_infrastructure import InMemoryStore
            from koine_runtime import ConcurrencyConflictError
            from shop.cart import Cart
            from shop.infrastructure.cart_repository_impl import CartRepositoryImpl
            from shop.value_objects.cart_id import CartId


            async def main() -> None:
                store = InMemoryStore[CartId, Cart](lambda entity: entity.id)
                first, second = CartRepositoryImpl(store), CartRepositoryImpl(store)
                cart = Cart(CartId.new(), "me")
                await first.save(cart)

                stale = await first.get(cart.id)
                fresh = await second.get(cart.id)
                assert stale is not None and fresh is not None
                await second.update(fresh)
                assert cart.version == 1

                try:
                    await first.update(stale)
                except ConcurrencyConflictError as error:
                    assert (error.expected, error.actual) == (0, 1), (error.expected, error.actual)
                else:
                    raise SystemExit("a writer that loaded version 0 must not overwrite version 1")

                await second.update(fresh)
                assert cart.version == 2


            asyncio.run(main())
            """);
    }

    // ---- #2263 versioned command handlers persist through update -------------------------------

    private const string VersionedCommandFixture = """
        context Shop {
          aggregate Cart root Cart versioned {
            repository { operations: getById, add, update }
            entity Cart identified by CartId {
              owner: String
              command rename(name: String) { owner -> name }
            }
          }
          aggregate Note root Note {
            repository { operations: getById, add, update }
            entity Note identified by NoteId {
              text: String
              command edit(body: String) { text -> body }
            }
          }
        }
        """;

    [Fact]
    public Task A_versioned_command_handler_persists_through_update()
    {
        var files = Emit(VersionedCommandFixture, "domain,application");
        var handlers = Render(files, "shop/application/handlers.py");
        handlers.ShouldContain("await self._uow.carts.update(aggregate)");
        handlers.ShouldNotContain("notes.update");
        return Snapshot.Match(handlers, "Snapshots");
    }

    [Fact]
    public void A_stale_command_handler_is_rejected_at_runtime()
    {
        var files = Emit(VersionedCommandFixture, "domain,application,infrastructure");
        TypeChecks(files);
        Runs(files, """
            import asyncio

            from koine_runtime import ConcurrencyConflictError
            from shop.application.handlers import CartRenameHandler, CartRenameRequest
            from shop.cart import Cart
            from shop.infrastructure.unit_of_work import UnitOfWork
            from shop.value_objects.cart_id import CartId


            async def main() -> None:
                first, second = UnitOfWork(), UnitOfWork()
                second.carts = type(second.carts)(first.carts._store)  # type: ignore[attr-defined]
                cart = Cart(CartId.new(), "me")
                await first.carts.save(cart)
                stale = CartRenameHandler(first)
                fresh = CartRenameHandler(second)
                request = CartRenameRequest(cart.id, "you")
                original_get = first.carts.get

                async def racing_get(id: CartId) -> Cart | None:
                    loaded = await original_get(id)
                    await fresh.handle(request)  # another writer commits between this load and the update
                    return loaded

                first.carts.get = racing_get  # type: ignore[method-assign]
                try:
                    await stale.handle(request)
                except ConcurrencyConflictError:
                    pass
                else:
                    raise SystemExit("a stale command handler must not overwrite a newer version")


            asyncio.run(main())
            """);
    }

    // ---- #2256 request-name collisions -------------------------------------------------------------

    private const string CollisionFixture = """
        context Sales {
          aggregate Order root Order {
            repository { operations: getById, add }
            entity Order identified by OrderId {
              total: Int
              command placeLine { total -> total + 1 }
            }
          }
          aggregate Shipment root OrderPlace {
            repository { operations: getById, add }
            entity OrderPlace identified by OrderPlaceId {
              lines: Int
              command line { lines -> lines + 1 }
            }
          }
        }
        """;

    [Fact]
    public void Colliding_request_names_are_disambiguated_instead_of_shadowing()
    {
        var files = Emit(CollisionFixture, "application,infrastructure");
        var handlers = files.Single(f => f.RelativePath == "sales/application/handlers.py").Contents;
        handlers.ShouldContain("class OrderPlaceLineRequest:");
        handlers.ShouldContain("class OrderPlaceLine2Request:");
        handlers.Split("class OrderPlaceLineRequest:").Length.ShouldBe(2);
        TypeChecks(files);
        Runs(files, """
            import asyncio

            from sales.application.handlers import OrderPlaceLine2Request, OrderPlaceLineRequest, create_sales_handlers
            from sales.infrastructure.unit_of_work import UnitOfWork
            from sales.order import Order
            from sales.order_place import OrderPlace
            from sales.value_objects.order_id import OrderId
            from sales.value_objects.order_place_id import OrderPlaceId


            async def main() -> None:
                uow = UnitOfWork()
                handlers = create_sales_handlers(uow)
                order, place = Order(OrderId.new(), 0), OrderPlace(OrderPlaceId.new(), 0)
                await uow.orders.save(order)
                await uow.order_places.save(place)
                await handlers.order_place_line.handle(OrderPlaceLineRequest(order.id))
                await handlers.order_place_line2.handle(OrderPlaceLine2Request(place.id))
                assert (order.total, place.lines) == (1, 1)


            asyncio.run(main())
            """);
    }

    // ---- #2256 imports follow code, not string literals ----------------------------------------------

    [Fact]
    public void A_name_that_only_appears_inside_a_string_literal_drives_no_import()
    {
        const string src = """
            context Sales {
              aggregate Order root Order {
                entity Order identified by OrderId {
                  total: Int
                  command discount(amount: Int) {
                    requires amount > 0   "Decimal # amounts and uuid values must be positive"
                    total -> total - amount
                  }
                }
              }
            }
            """;
        var files = Emit(src, "domain");
        var order = files.Single(f => f.RelativePath == "sales/order.py").Contents;
        order.ShouldContain("Decimal # amounts and uuid values must be positive");
        order.ShouldNotContain("from decimal import");
        order.ShouldNotContain("import uuid");
        TypeChecks(files);
    }

    // ---- #2122 realtime layer -----------------------------------------------------------------

    [Fact]
    public Task Realtime_layer_emits_group_helpers_and_a_broadcaster()
    {
        var files = Emit(Fixture, "realtime");
        files.Select(f => f.RelativePath).ShouldContain("sales/application/handlers.py"); // realtime implies application
        return Snapshot.Match(Render(files, "sales/realtime/broadcaster.py", "koine_realtime.py"), "Snapshots");
    }

    [Fact]
    public void Realtime_broadcaster_pushes_committed_events_to_the_aggregate_group_only()
    {
        var files = Emit(Fixture, "realtime,infrastructure");
        TypeChecks(files);
        Runs(files, """
            import asyncio
            from decimal import Decimal

            from koine_realtime import ConnectionManager
            from sales.application.handlers import OrderOpenRequest, OrderPlaceRequest, create_sales_handlers
            from sales.infrastructure.unit_of_work import UnitOfWork
            from sales.realtime.broadcaster import SalesRealtimeBroadcaster, order_group
            from sales.value_objects.customer_id import CustomerId
            from sales.value_objects.money import Money
            from sales.value_objects.order_id import OrderId


            class Socket:
                def __init__(self) -> None:
                    self.sent: list[object] = []

                async def send_json(self, data: object) -> None:
                    self.sent.append(data)


            async def main() -> None:
                manager, uow = ConnectionManager(), UnitOfWork()
                handlers = create_sales_handlers(uow, SalesRealtimeBroadcaster(manager))
                order = await handlers.order_open.handle(OrderOpenRequest(CustomerId.new(), Money(Decimal("10"), "EUR")))

                follower, bystander = Socket(), Socket()
                manager.join(order_group(order.id), follower)
                manager.join(order_group(OrderId.new()), bystander)
                await handlers.order_place.handle(OrderPlaceRequest(order.id))

                assert follower.sent == [{"type": "OrderPlaced", "data": {"order_id": {"value": str(order.id.value)}, "total": {"amount": "10", "currency": "EUR"}}}], follower.sent
                assert bystander.sent == []
                manager.leave(order_group(order.id), follower)
                await manager.broadcast(order_group(order.id), {"type": "ping"})
                assert len(follower.sent) == 1


            asyncio.run(main())
            """);
    }

    [Fact]
    public void An_event_without_its_aggregate_identity_is_not_broadcast()
    {
        const string src = """
            context Inbox {
              aggregate Thread root Thread {
                event Pinged { note: String }
                entity Thread identified by ThreadId {
                  note: String
                  command ping { emit Pinged(note: note) }
                }
              }
            }
            """;
        Emit(src, "realtime").ShouldNotContain(f => f.RelativePath.Contains("realtime", StringComparison.Ordinal));
    }

    // ---- #2121 API layer ----------------------------------------------------------------------

    private const string ApiFixture = """
        context Sales {
          aggregate Order root Order {
            repository { operations: getById, add }
            entity Order identified by OrderId {
              total: Int
              @route("/orders/{id}/submit")
              @put
              @auth("admin")
              command submit {}
              create open(total: Int) {}
            }
          }
          readmodel OrderSummary from Order { id  total }
          query OrderById(id: OrderId): OrderSummary
        }
        """;

    /// <summary>A stand-in <c>fastapi</c> module recording each route, so the router runs without FastAPI installed.</summary>
    private const string FakeFastApi = """
        import sys
        import types

        fastapi = types.ModuleType("fastapi")


        class APIRouter:
            def __init__(self) -> None:
                self.routes: dict[tuple[str, str], tuple[object, list[object]]] = {}

            def add_api_route(self, path, endpoint, methods, dependencies=()):
                self.routes[(methods[0], path)] = (endpoint, list(dependencies))


        class HTTPException(Exception):
            def __init__(self, status_code, detail=None):
                super().__init__(detail)
                self.status_code = status_code
                self.detail = detail


        fastapi.APIRouter = APIRouter
        fastapi.HTTPException = HTTPException
        fastapi.Depends = lambda dependency=None: ("depends", dependency)
        sys.modules["fastapi"] = fastapi

        """;

    [Fact]
    public Task Api_layer_emits_one_router_per_context_from_the_derived_routes()
    {
        var files = Emit(ApiFixture, "api");
        files.Single(f => f.RelativePath == "mypy.ini").Contents.ShouldContain("[mypy-fastapi.*]");
        files.Single(f => f.RelativePath == "pyproject.toml").Contents.ShouldContain("dependencies = [\"fastapi\"]");
        return Snapshot.Match(Render(files, "sales/api/router.py"), "Snapshots");
    }

    [Fact]
    public void Api_router_binds_verbs_paths_and_auth_to_the_handlers_at_runtime()
    {
        var files = Emit(ApiFixture, "api,infrastructure");
        TypeChecks(files);
        Runs(files, FakeFastApi + """
            import asyncio

            from koine_application import NotFoundError
            from sales.api.router import create_sales_router
            from sales.api.router import OrderSubmitBody
            from sales.application.handlers import OrderOpenRequest, create_sales_handlers
            from sales.infrastructure.unit_of_work import UnitOfWork
            from sales.value_objects.order_id import OrderId


            async def main() -> None:
                handlers = create_sales_handlers(UnitOfWork())
                router = create_sales_router(handlers, require_role=lambda role: (lambda: role))
                assert sorted(router.routes) == [("GET", "/order-by-id"), ("POST", "/order/open"), ("PUT", "/orders/{id}/submit")], sorted(router.routes)

                submit, guards = router.routes[("PUT", "/orders/{id}/submit")]
                assert len(guards) == 1 and guards[0][1]() == "admin", guards
                assert router.routes[("POST", "/order/open")][1] == []

                open_order = router.routes[("POST", "/order/open")][0]
                order = await open_order(OrderOpenRequest(5))
                # The id comes from the path alone: the body model has no id, so a URL-only call works.
                await submit(order.id.value)
                summary = await router.routes[("GET", "/order-by-id")][0](order.id)
                assert summary.total == 5, summary
                try:
                    await submit(OrderId.new().value, OrderSubmitBody())
                except NotFoundError:
                    pass
                else:
                    raise SystemExit("the path id must decide which order is hit")


            asyncio.run(main())
            """);
    }

    [Fact]
    public void A_route_token_of_a_query_becomes_a_wrapped_path_parameter()
    {
        const string src = """
            context Sales {
              aggregate Order root Order {
                repository { operations: getById, add }
                entity Order identified by OrderId {
                  total: Int
                  create open(total: Int) {}
                }
              }
              readmodel OrderSummary from Order { id  total }
              @route("/orders/{id}")
              query OrderById(id: OrderId): OrderSummary
            }
            """;
        var files = Emit(src, "api,infrastructure");
        files.Single(f => f.RelativePath == "sales/api/router.py").Contents
            .ShouldContain("async def order_by_id(id: uuid.UUID) -> OrderSummary:");
        TypeChecks(files);
        Runs(files, FakeFastApi + """
            import asyncio

            from sales.api.router import create_sales_router
            from sales.application.handlers import OrderOpenRequest, create_sales_handlers
            from sales.infrastructure.unit_of_work import UnitOfWork


            async def main() -> None:
                router = create_sales_router(create_sales_handlers(UnitOfWork()))
                order = await router.routes[("POST", "/order/open")][0](OrderOpenRequest(7))
                summary = await router.routes[("GET", "/orders/{id}")][0](order.id.value)
                assert summary.total == 7, summary


            asyncio.run(main())
            """);
    }

    [Fact]
    public void Without_the_api_layer_no_router_or_fastapi_dependency_is_emitted()
    {
        var files = Emit(ApiFixture, "application");
        files.ShouldNotContain(f => f.RelativePath.Contains("/api/", StringComparison.Ordinal));
        files.Single(f => f.RelativePath == "mypy.ini").Contents.ShouldNotContain("fastapi");
    }

    [Fact]
    public void Without_the_application_layer_no_handlers_are_emitted()
    {
        var files = Emit(Fixture, "domain,infrastructure");
        files.ShouldNotContain(f => f.RelativePath.Contains("application", StringComparison.Ordinal));
    }
}
