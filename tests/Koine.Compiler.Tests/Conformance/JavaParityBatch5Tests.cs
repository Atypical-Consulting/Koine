using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Emitter-parity batch 5 for Java (epic #2099): the API layer under <c>--layers api</c> (#2191) and the realtime
/// layer under <c>--layers realtime</c> (#2192), plus two application-layer follow-ups from #2267 (colliding
/// behavior names, a <c>module Application</c>). Each snapshot is paired with a real-toolchain fact
/// (<c>javac --release 17</c>, and a run where behaviour is asserted) funneled through
/// <see cref="TestSupport.RequireOrSkip"/>.
/// </summary>
public class JavaParityBatch5Tests
{
    private const string NoToolchain = "No usable JDK 17+ toolchain (javac >= 17) available; javac not run.";

    private static IReadOnlyList<EmittedFile> Emit(string source, IEmitter emitter)
    {
        var result = new KoineCompiler().Compile(source, emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static IEmitter WithLayers(string layers, string? layout = null) =>
        new JavaEmitterProvider().Create(EmitterOptions.Empty with { Layers = layers, Layout = layout, EmitArchTest = layout is not null });

    private static void Ok(TestSupport.JavaCheck r)
    {
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchain);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    // ---- #2191 api layer ------------------------------------------------------------------------

    [Fact]
    public Task Api_layer_emits_a_route_table_over_the_application_handlers()
    {
        var files = Emit(R18CSharpApplicationTests.Fixture, WithLayers("api"));
        var api = files.Where(f => f.RelativePath.Contains("/api/", StringComparison.Ordinal)).ToList();
        api.Select(f => f.RelativePath).ShouldBe(["koine/generated/sales/api/SalesRoutes.java"]);
        // api implies the application layer it calls, and ships the runtime seam.
        files.Select(f => f.RelativePath).ShouldContain("koine/generated/sales/application/SalesApplication.java");
        files.Select(f => f.RelativePath).ShouldContain(JavaRuntime.KoineApiFileName);
        return Snapshot.Match(TestSupport.Render(api), "Snapshots");
    }

    [Fact]
    public void Layers_add_nothing_to_a_model_without_routes_or_events()
    {
        const string plain = "context Shop { value Money { amount: Decimal } }";
        TestSupport.Render(Emit(plain, WithLayers("api,realtime"))).ShouldBe(TestSupport.Render(Emit(plain, new JavaEmitter())));
    }

    [Fact]
    public void Request_routed_through_the_api_reaches_the_handler_and_maps_400_and_404()
    {
        const string driver = """
            import koine.generated.sales.*;
            import koine.generated.sales.application.*;
            import koine.generated.sales.api.*;
            import koine.runtime.KoineApi;
            import java.util.Map;

            public class Driver {
                static KoineApi.Response call(java.util.List<KoineApi.Route> routes, String method, String path, Map<String, Object> query, Object body) {
                    return KoineApi.dispatch(routes, new KoineApi.Call(method, path, query, body, null)).join();
                }

                public static void main(String[] args) {
                    var infra = SalesInfrastructure.create();
                    var routes = SalesRoutes.routes(SalesApplication.create(infra.unitOfWork, e -> {}));
                    String customer = java.util.UUID.randomUUID().toString();
                    var opened = call(routes, "POST", "/order/open", null, Map.of("customer", customer, "total", Map.of("amount", "5.50", "currency", "EUR")));
                    Order order = (Order) opened.body();
                    System.out.println("open=" + opened.status() + " " + order.total().amount());
                    String id = order.id().value().toString();
                    System.out.println("place=" + call(routes, "post", "/Order/Place", null, Map.of("id", id)).status());
                    var summary = call(routes, "GET", "/order-by-id", Map.of("id", id), null);
                    System.out.println("query=" + summary.status() + " " + ((OrderSummary) summary.body()).status());
                    var again = call(routes, "POST", "/order/place", null, Map.of("id", id));
                    System.out.println("again=" + again.status() + " " + again.body());
                    var badId = call(routes, "POST", "/order/open", null, Map.of("customer", "nope", "total", Map.of("amount", 1, "currency", "EUR")));
                    System.out.println("badId=" + badId.status() + " " + badId.body());
                    var negative = call(routes, "POST", "/order/open", null, Map.of("customer", customer, "total", Map.of("amount", -1, "currency", "EUR")));
                    System.out.println("negative=" + negative.status());
                    var missing = call(routes, "POST", "/order/place", null, Map.of("id", java.util.UUID.randomUUID().toString()));
                    System.out.println("missing=" + missing.status());
                    System.out.println("unknown=" + call(routes, "GET", "/nowhere", null, null).status());
                    System.out.println("verb=" + call(routes, "DELETE", "/order/place", null, null).status());
                    try {
                        call(routes, "GET", "/orders-by-status", Map.of("status", "Placed"), null);
                        System.out.println("byStatus=answered");
                    } catch (java.util.concurrent.CompletionException ex) {
                        System.out.println("byStatus=" + ex.getCause().getClass().getSimpleName());
                    }
                    System.out.println("badEnum=" + call(routes, "GET", "/orders-by-status", Map.of("status", "Lost"), null).body());
                }
            }
            """;
        var r = TestSupport.RunJava(Emit(R18CSharpApplicationTests.Fixture, WithLayers("domain,infrastructure,api")), driver);
        Ok(r);
        r.Output.ShouldContain("open=200 5.50");
        r.Output.ShouldContain("place=200");
        r.Output.ShouldContain("query=200 Placed");
        r.Output.ShouldContain("again=400 {errors=[order must be a draft to place]}");
        r.Output.ShouldContain("badId=400 {errors=[customer: expected a UUID]}");
        r.Output.ShouldContain("negative=400");
        r.Output.ShouldContain("missing=404");
        r.Output.ShouldContain("unknown=404");
        r.Output.ShouldContain("verb=404");
        r.Output.ShouldContain("byStatus=UnsupportedOperationException");
        r.Output.ShouldContain("badEnum={errors=[status: not a known value]}");
    }

    [Fact]
    public void Annotated_route_binds_the_identity_from_the_path_and_enforces_its_role()
    {
        var files = Emit(R18CSharpApplicationTests.AnnotatedApiFixture, WithLayers("domain,infrastructure,api"));
        var routes = files.Single(f => f.RelativePath == "koine/generated/sales/api/SalesRoutes.java").Contents;
        routes.ShouldContain("new koine.runtime.KoineApi.Route(\"PUT\", \"/orders/{id}\", \"admin\", request -> {");
        routes.ShouldContain("decodeOrderId(params.get(\"id\"), \"id\")");

        const string driver = """
            import koine.generated.sales.*;
            import koine.generated.sales.application.*;
            import koine.generated.sales.api.*;
            import koine.runtime.KoineApi;
            import java.util.Set;

            public class Driver {
                public static void main(String[] args) {
                    var infra = SalesInfrastructure.create();
                    var routes = SalesRoutes.routes(SalesApplication.create(infra.unitOfWork));
                    String id = java.util.UUID.randomUUID().toString();
                    String path = "/orders/" + id;
                    System.out.println("anonymous=" + KoineApi.dispatch(routes, new KoineApi.Call("PUT", path, null, null, null)).join().status());
                    System.out.println("forbidden=" + KoineApi.dispatch(routes, new KoineApi.Call("PUT", path, null, null, Set.of("guest"))).join().status());
                    var admin = KoineApi.dispatch(routes, new KoineApi.Call("PUT", path, null, null, Set.of("admin"))).join();
                    System.out.println("admin=" + admin.status() + " " + admin.body().toString().contains(id));
                }
            }
            """;
        var r = TestSupport.RunJava(files, driver);
        Ok(r);
        r.Output.ShouldContain("anonymous=401");
        r.Output.ShouldContain("forbidden=403");
        // The path's identity reached the handler: the miss names it.
        r.Output.ShouldContain("admin=404 true");
    }

    [Fact]
    public void Path_templates_match_tokens_optionals_and_catch_alls()
    {
        const string driver = """
            import koine.runtime.KoineApi;

            public class Driver {
                public static void main(String[] args) {
                    System.out.println("a=" + KoineApi.matchPath("/orders/{id:guid}", "/orders/a%20b?x=1"));
                    System.out.println("b=" + KoineApi.matchPath("/orders/{id?}", "/orders"));
                    System.out.println("c=" + KoineApi.matchPath("/files/{*rest}", "/files/a/b+c"));
                    System.out.println("d=" + KoineApi.matchPath("/orders/{id}", "/orders/1/extra"));
                    var routes = java.util.List.of(
                        new KoineApi.Route("GET", "/orders/{id}", null, r -> answer("token " + r.params().get("id"))),
                        new KoineApi.Route("GET", "/orders/open", null, r -> answer("literal")),
                        new KoineApi.Route("POST", "/check", null, r -> answer(KoineApi.input(() -> "x", v -> java.util.List.of("bad")))));
                    System.out.println("e=" + KoineApi.dispatch(routes, new KoineApi.Call("GET", "/orders/open", null, null, null)).join().body());
                    System.out.println("f=" + KoineApi.dispatch(routes, new KoineApi.Call("GET", "/orders/7", null, null, null)).join().body());
                    var invalid = KoineApi.dispatch(routes, new KoineApi.Call("POST", "/check", null, null, null)).join();
                    System.out.println("g=" + invalid.status() + " " + invalid.body());
                }

                static java.util.concurrent.CompletableFuture<KoineApi.Response> answer(Object body) {
                    return java.util.concurrent.CompletableFuture.completedFuture(new KoineApi.Response(200, body));
                }
            }
            """;
        var r = TestSupport.RunJava(Emit(R18CSharpApplicationTests.Fixture, WithLayers("api")), driver);
        Ok(r);
        r.Output.ShouldContain("a={id=a b}");
        r.Output.ShouldContain("b={}");
        r.Output.ShouldContain("c={rest=a/b+c}");
        r.Output.ShouldContain("d=null");
        // A literal segment outranks a token, and a failed validator is a 400 carrying its errors.
        r.Output.ShouldContain("e=literal");
        r.Output.ShouldContain("f=token 7");
        r.Output.ShouldContain("g=400 {errors=[bad]}");
    }

    [Fact]
    public void Optional_by_id_query_maps_a_miss_to_404_and_a_body_verb_query_reads_the_body()
    {
        const string model = """
            context Sales {
              aggregate Order root Order {
                repository { operations: getById, add }
                entity Order identified by OrderId {
                  status: String = "open"
                  create open() { }
                }
              }
              readmodel OrderSummary from Order { id  status }
              query FindOrder(id: OrderId): OrderSummary?
              @post
              query SearchOrders(text: String): List<OrderSummary>
            }
            """;
        const string driver = """
            import koine.generated.sales.*;
            import koine.generated.sales.application.*;
            import koine.generated.sales.api.*;
            import koine.runtime.KoineApi;
            import java.util.Map;

            public class Driver {
                public static void main(String[] args) {
                    var routes = SalesRoutes.routes(SalesApplication.create(SalesInfrastructure.create().unitOfWork));
                    Order order = (Order) KoineApi.dispatch(routes, new KoineApi.Call("POST", "/order/open", null, Map.of(), null)).join().body();
                    var found = KoineApi.dispatch(routes, new KoineApi.Call("GET", "/find-order", Map.of("id", order.id().value().toString()), null, null)).join();
                    System.out.println("found=" + found.status() + " " + ((OrderSummary) found.body()).status());
                    var miss = KoineApi.dispatch(routes, new KoineApi.Call("GET", "/find-order", Map.of("id", java.util.UUID.randomUUID().toString()), null, null)).join();
                    System.out.println("miss=" + miss.status());
                    var search = KoineApi.dispatch(routes, new KoineApi.Call("POST", "/search-orders", Map.of("text", "ignored"), "nope", null)).join();
                    System.out.println("search=" + search.status() + " " + search.body());
                }
            }
            """;
        var r = TestSupport.RunJava(Emit(model, WithLayers("domain,infrastructure,api")), driver);
        Ok(r);
        r.Output.ShouldContain("found=200 open");
        r.Output.ShouldContain("miss=404");
        r.Output.ShouldContain("search=400 {errors=[body: expected an object]}");
    }

    [Fact]
    public void Reserved_word_members_read_their_plain_json_key_and_each_context_decodes_its_own_identity()
    {
        // Two contexts own a same-named identity with different backings (Stock's UUID first, so a model-wide lookup
        // would pick it for Catalog's routes); `package`/`record` escape in Java only.
        const string model = """
            context Stock {
              aggregate Products root Product {
                repository { operations: getById, add }
                entity Product identified by ProductId {
                  create add() { }
                }
              }
            }
            context Catalog {
              value Doc { record: String }
              aggregate Products root Product {
                repository { operations: getById, add }
                entity Product identified by ProductId as natural(String) {
                  doc: Doc
                  create register(id: ProductId, package: String, doc: Doc) { }
                }
              }
            }
            """;
        const string driver = """
            import koine.runtime.KoineApi;
            import java.util.Map;

            public class Driver {
                public static void main(String[] args) {
                    var routes = koine.generated.catalog.api.CatalogRoutes.routes(
                        koine.generated.catalog.application.CatalogApplication.create(koine.generated.catalog.CatalogInfrastructure.create().unitOfWork));
                    var created = KoineApi.dispatch(routes, new KoineApi.Call("POST", "/product/register", null,
                        Map.of("id", "P-1", "package", "box", "doc", Map.of("record", "r1")), null)).join();
                    var product = (koine.generated.catalog.Product) created.body();
                    System.out.println("created=" + created.status() + " " + product.id().value() + " " + product.doc().record_());
                }
            }
            """;
        var files = Emit(model, WithLayers("domain,infrastructure,api"));
        var r = TestSupport.RunJava(files, driver);
        Ok(r);
        r.Output.ShouldContain("created=200 P-1 r1");
    }

    // ---- #2192 realtime layer -------------------------------------------------------------------

    [Fact]
    public Task Realtime_layer_emits_a_client_contract_hub_and_broadcaster()
    {
        var files = Emit(R18CSharpApplicationTests.Fixture, WithLayers("realtime"));
        var realtime = files.Where(f => f.RelativePath.Contains("/realtime/", StringComparison.Ordinal)).ToList();
        realtime.Select(f => f.RelativePath).Order(StringComparer.Ordinal).ShouldBe(
        [
            "koine/generated/sales/realtime/SalesRealtimeBroadcaster.java",
            "koine/generated/sales/realtime/SalesRealtimeClient.java",
            "koine/generated/sales/realtime/SalesRealtimeHub.java",
        ]);
        files.Select(f => f.RelativePath).ShouldContain(JavaRuntime.RealtimeTransportFileName);
        return Snapshot.Match(TestSupport.Render(realtime), "Snapshots");
    }

    [Fact]
    public void Committed_event_is_broadcast_to_its_aggregate_group()
    {
        const string driver = """
            import koine.generated.sales.*;
            import koine.generated.sales.application.*;
            import koine.generated.sales.realtime.*;

            public class Driver {
                public static void main(String[] args) {
                    var log = new java.util.ArrayList<String>();
                    koine.runtime.RealtimeTransport transport = new koine.runtime.RealtimeTransport() {
                        public void send(String group, String event, Object payload) { log.add(group + "|" + event + "|" + payload.getClass().getSimpleName()); }
                        public void join(String connection, String group) { log.add("join " + connection + " " + group); }
                        public void leave(String connection, String group) { log.add("leave " + connection + " " + group); }
                    };
                    var infra = SalesInfrastructure.create();
                    var app = SalesApplication.create(infra.unitOfWork, new SalesRealtimeBroadcaster(transport));
                    Order order = app.orderOpen().handle(new OrderOpenRequest(new CustomerId(java.util.UUID.randomUUID()), new Money(java.math.BigDecimal.ONE, "EUR"))).join();
                    String id = order.id().value().toString();
                    new SalesRealtimeHub(transport).joinOrder("c1", id);
                    app.orderPlace().handle(new OrderPlaceRequest(order.id())).join();
                    System.out.println("group=" + SalesRealtimeHub.orderGroup(id).equals("Order:" + id));
                    System.out.println("log=" + String.join(",", log).replace(id, "<id>"));
                }
            }
            """;
        var r = TestSupport.RunJava(Emit(R18CSharpApplicationTests.Fixture, WithLayers("domain,infrastructure,realtime")), driver);
        Ok(r);
        r.Output.ShouldContain("group=true");
        r.Output.ShouldContain("log=Order:<id>|OrderPlaced|OrderPlaced,join c1 Order:<id>,Order:<id>|OrderPlaced|OrderPlaced");
    }

    // ---- every layer, both layouts --------------------------------------------------------------

    [Fact]
    public void Pizzeria_template_compiles_with_every_java_layer_under_both_layouts()
    {
        string root = AppContext.BaseDirectory;
        while (!File.Exists(Path.Combine(root, "Koine.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }

        var sources = Directory.GetFiles(Path.Combine(root, "templates", "pizzeria"), "*.koi")
            .Order(StringComparer.Ordinal)
            .Select(f => new SourceFile(f, File.ReadAllText(f)))
            .ToList();
        foreach (var layout in new[] { "layerFirst", null })
        {
            var result = new KoineCompiler().Compile(sources, WithLayers("domain,infrastructure,application,api,realtime", layout));
            result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
            result.Files.ShouldContain(f => f.RelativePath.Contains("/api/", StringComparison.Ordinal));
            result.Files.ShouldContain(f => f.RelativePath.Contains("/realtime/", StringComparison.Ordinal));
            Ok(TestSupport.CompileJava(result.Files, layout is null ? null : "koine.generated.architecture.LayerBoundaryTest"));
        }
    }

    [Fact]
    public void Reference_only_api_and_realtime_layers_still_compile()
    {
        var emitter = new JavaEmitterProvider().Create(EmitterOptions.Empty with { Layers = "domain,infrastructure,api,realtime", ReferenceOnly = true });
        Ok(TestSupport.CompileJava(Emit(R18CSharpApplicationTests.Fixture, emitter)));
    }

    // ---- #2267 follow-ups -----------------------------------------------------------------------

    [Fact]
    public void Behaviors_whose_names_collide_take_a_numeric_suffix()
    {
        // `Order.placeLine` and `OrderPlace.line` both PascalCase to `OrderPlaceLine`.
        const string model = """
            context Sales {
              aggregate Orders root Order {
                repository { operations: getById, add }
                entity Order identified by OrderId {
                  lines: Int = 0
                  command placeLine { lines -> lines + 1 }
                  command place { lines -> lines + 1 }
                }
              }
              aggregate Places root OrderPlace {
                repository { operations: getById, add }
                entity OrderPlace identified by OrderPlaceId {
                  lines: Int = 0
                  command line { lines -> lines + 1 }
                }
              }
            }
            """;
        var files = Emit(model, WithLayers("domain,infrastructure,api"));
        var paths = files.Select(f => f.RelativePath).ToList();
        paths.ShouldContain("koine/generated/sales/application/OrderPlaceLineHandler.java");
        paths.ShouldContain("koine/generated/sales/application/OrderPlaceLine2Handler.java");
        // A stem equal to a domain type (the OrderPlace root) is no collision: only the derived names are claimed.
        paths.ShouldContain("koine/generated/sales/application/OrderPlaceHandler.java");
        files.Single(f => f.RelativePath.EndsWith("SalesRoutes.java", StringComparison.Ordinal)).Contents
            .ShouldContain("app.orderPlaceLine2().handle(input)");
        Ok(TestSupport.CompileJava(files));
    }

    [Fact]
    public void A_module_named_like_a_layer_keeps_its_package_and_the_layer_steps_aside()
    {
        const string model = """
            context Sales {
              module Application {
                value OrderPlaceRequest { note: String }
              }
              aggregate Orders root Order {
                repository { operations: getById, add }
                entity Order identified by OrderId {
                  note: OrderPlaceRequest
                  command place(note: OrderPlaceRequest) { note -> note }
                }
              }
            }
            """;
        var files = Emit(model, WithLayers("domain,infrastructure,api"));
        var paths = files.Select(f => f.RelativePath).ToList();
        // The module keeps `<context>.application`; the layer moves to `applicationlayer`, and its request takes a
        // suffix rather than shadowing the module's same-named value.
        paths.ShouldContain("koine/generated/sales/application/OrderPlaceRequest.java");
        paths.ShouldContain("koine/generated/sales/applicationlayer/OrderPlace2Request.java");
        paths.ShouldContain("koine/generated/sales/applicationlayer/SalesApplication.java");
        paths.ShouldContain("koine/generated/sales/api/SalesRoutes.java");
        Ok(TestSupport.CompileJava(files));
    }
}
