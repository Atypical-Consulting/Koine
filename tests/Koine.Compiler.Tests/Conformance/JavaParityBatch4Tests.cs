using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Emitter-parity batch 4 for Java (epic #2099): <c>module</c> sub-packages (#2189) and the concrete application
/// layer under <c>--layers application</c> (#2188). Each snapshot is paired
/// with a real-toolchain fact (<c>javac --release 17</c>, and a run where behaviour is asserted) funneled through
/// <see cref="TestSupport.RequireOrSkip"/>.
/// </summary>
public class JavaParityBatch4Tests
{
    private const string NoToolchain = "No usable JDK 17+ toolchain (javac >= 17) available; javac not run.";

    private static IReadOnlyList<EmittedFile> Emit(string source, IEmitter emitter)
    {
        var result = new KoineCompiler().Compile(source, emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static IEmitter Create(EmitterOptions options) => new JavaEmitterProvider().Create(options);

    // ---- #2189 module sub-packages --------------------------------------------------------------

    private const string ModuleModel = """
        context Kitchen {
          enum Heat { Low, High }
          value Ticket { heat: Heat }
          module Line {
            enum Station { Grill, Fry }
            value Order { station: Station  note: String }
            aggregate Crew root Cook {
              repository { operations: getById, add }
              event CookMoved { cookId: CookId  to: Station }
              entity Cook identified by CookId {
                station: Station = Grill
                command move(to: Station) {
                  emit CookMoved(cookId: id, to: to)
                  station -> to
                }
              }
            }
          }
          entity Chef identified by ChefId { favourite: Order  heat: Heat = High }
        }
        context Service {
          import Kitchen.{ Order }
          value Slip { order: Order }
        }
        """;

    [Fact]
    public Task Module_types_emit_into_sub_packages()
    {
        var files = Emit(ModuleModel, new JavaEmitter());
        var paths = files.Select(f => f.RelativePath).ToList();
        paths.ShouldContain("koine/generated/kitchen/line/Order.java");
        paths.ShouldContain("koine/generated/kitchen/line/Cook.java");
        paths.ShouldContain("koine/generated/kitchen/line/CookRepository.java");
        paths.ShouldContain("koine/generated/kitchen/Ticket.java");
        // Events stay beside the context's sealed DomainEvent.
        paths.ShouldContain("koine/generated/kitchen/CookMoved.java");
        paths.ShouldNotContain("koine/generated/kitchen/Order.java");

        var order = files.Single(f => f.RelativePath == "koine/generated/kitchen/line/Order.java").Contents;
        order.ShouldContain("package koine.generated.kitchen.line;");
        order.ShouldContain("import koine.generated.kitchen.*;");

        // A foreign context qualifies the module type with its sub-package.
        files.Single(f => f.RelativePath == "koine/generated/service/Slip.java").Contents
            .ShouldContain("koine.generated.kitchen.line.Order order");

        return Snapshot.Match(
            TestSupport.Render(files.Where(f => f.RelativePath.StartsWith("koine/generated/", StringComparison.Ordinal))),
            "Snapshots");
    }

    [Fact]
    public void Module_free_model_output_is_unchanged_by_the_module_pass()
    {
        // No module → no import lines anywhere (byte-identical to the pre-#2189 output).
        var files = Emit("context Shop { value Money { amount: Decimal } entity Cart identified by CartId { total: Money } }", new JavaEmitter());
        files.ShouldAllBe(f => !f.Contents.Contains("\nimport ", StringComparison.Ordinal));
    }

    [Fact]
    public void Emitted_module_sub_packages_compile_and_run()
    {
        const string driver = """
            import koine.generated.kitchen.*;
            import koine.generated.kitchen.line.*;

            public class Driver {
                public static void main(String[] args) {
                    Cook cook = new Cook(CookId.generate());
                    cook.move(Station.Fry);
                    System.out.println("COOK " + cook.station());
                    Chef chef = new Chef(ChefId.generate(), new Order(Station.Grill, "well done"));
                    System.out.println("CHEF " + chef.heat() + " " + chef.favourite().note());
                    var slip = new koine.generated.service.Slip(new Order(Station.Fry, "x"));
                    System.out.println("SLIP " + slip.order().station());
                }
            }
            """;
        var r = TestSupport.RunJava(Emit(ModuleModel, new JavaEmitter()), driver);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchain);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
        r.Output.ShouldContain("COOK Fry");
        r.Output.ShouldContain("CHEF High well done");
        r.Output.ShouldContain("SLIP Fry");
    }

    [Fact]
    public void Module_sub_packages_compile_under_the_layer_first_layout_with_infrastructure()
    {
        var files = Emit(ModuleModel, Create(EmitterOptions.Empty with { Layout = "layerFirst", Layers = "domain,infrastructure", EmitArchTest = true }));
        files.Select(f => f.RelativePath).ShouldContain("koine/generated/domain/kitchen/line/Cook.java");
        var r = TestSupport.CompileJava(files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchain);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    // ---- #2188 application layer ----------------------------------------------------------------

    private static IEmitter WithLayers(string layers) => Create(EmitterOptions.Empty with { Layers = layers });

    [Fact]
    public Task Application_layer_emits_handlers_validators_and_wiring()
    {
        var files = Emit(R18CSharpApplicationTests.Fixture, WithLayers("application"));
        var app = files.Where(f => f.RelativePath.Contains("/application/", StringComparison.Ordinal)).ToList();
        app.ShouldNotBeEmpty();
        app.ShouldAllBe(f => f.Contents.Contains("package koine.generated.sales.application;", StringComparison.Ordinal));
        // The runtime seams ship with the layer, even without infrastructure.
        files.Select(f => f.RelativePath).ShouldContain("koine/runtime/DomainEventDispatcher.java");
        files.Select(f => f.RelativePath).ShouldContain("koine/runtime/Validator.java");
        return Snapshot.Match(TestSupport.Render(app), "Snapshots");
    }

    [Fact]
    public void Domain_only_output_is_unchanged_without_the_application_layer()
    {
        var plain = Emit(R18CSharpApplicationTests.Fixture, new JavaEmitter());
        var domain = Emit(R18CSharpApplicationTests.Fixture, WithLayers("domain"));
        TestSupport.Render(domain).ShouldBe(TestSupport.Render(plain));
        plain.ShouldAllBe(f => !f.RelativePath.Contains("/application/", StringComparison.Ordinal));
    }

    [Fact]
    public void Application_layer_compiles_without_the_infrastructure_layer()
    {
        var r = TestSupport.CompileJava(Emit(R18CSharpApplicationTests.Fixture, WithLayers("application")));
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchain);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    [Fact]
    public void Command_dispatched_through_the_application_handler_mutates_state_and_raises_events()
    {
        const string driver = """
            import koine.generated.sales.*;
            import koine.generated.sales.application.*;

            public class Driver {
                public static void main(String[] args) {
                    var log = new java.util.ArrayList<String>();
                    var infra = SalesInfrastructure.create();
                    var app = SalesApplication.create(infra.unitOfWork, e -> log.add(e.getClass().getSimpleName()));
                    Order order = app.orderOpen().handle(new OrderOpenRequest(new CustomerId(java.util.UUID.randomUUID()), new Money(java.math.BigDecimal.valueOf(5), "EUR"))).join();
                    app.orderPlace().handle(new OrderPlaceRequest(order.id())).join();
                    System.out.println("status=" + infra.orders.getById(order.id()).orElseThrow().status());
                    System.out.println("events=" + String.join(",", log));
                    System.out.println("drained=" + order.domainEvents().size());
                    System.out.println("summary=" + app.orderById().handle(new OrderById(order.id())).status());
                    System.out.println("valid=" + app.orderOpenValidator().validate(new OrderOpenRequest(new CustomerId(java.util.UUID.randomUUID()), order.total())).size());
                    // Failures arrive through the returned future, never as a throw from handle().
                    var missing = app.orderPlace().handle(new OrderPlaceRequest(OrderId.generate()));
                    try {
                        missing.join();
                        System.out.println("missing=accepted");
                    } catch (java.util.concurrent.CompletionException ex) {
                        System.out.println("missing=" + ((koine.runtime.AggregateNotFoundException) ex.getCause()).aggregate());
                    }
                    var replace = app.orderPlace().handle(new OrderPlaceRequest(order.id()));
                    try {
                        replace.join();
                        System.out.println("replace=accepted");
                    } catch (java.util.concurrent.CompletionException ex) {
                        System.out.println("replace=" + ((koine.runtime.DomainException) ex.getCause()).getMessage());
                    }
                    try {
                        app.ordersByStatus().handle(new OrdersByStatus(OrderStatus.Placed));
                    } catch (UnsupportedOperationException ex) {
                        System.out.println("byStatus=unsupported");
                    }
                    System.out.println("service=" + app.orderService().placeOrder(order.id()).isCompletedExceptionally());
                }
            }
            """;
        var r = TestSupport.RunJava(Emit(R18CSharpApplicationTests.Fixture, WithLayers("domain,infrastructure,application")), driver);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchain);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
        r.Output.ShouldContain("status=Placed");
        r.Output.ShouldContain("events=OrderPlaced,OrderPlaced");
        r.Output.ShouldContain("drained=0");
        r.Output.ShouldContain("summary=Placed");
        r.Output.ShouldContain("valid=0");
        r.Output.ShouldContain("missing=Order");
        r.Output.ShouldContain("replace=order must be a draft to place");
        r.Output.ShouldContain("byStatus=unsupported");
        r.Output.ShouldContain("service=true");
    }

    // Nested modules, an integration event and a java.lang-named type inside a module, a versioned root.
    private const string EdgeModel = """
        context Billing {
          value Amount { value: Decimal  invariant value > 0 "amount must be positive" }
          module Ledger {
            integration event InvoicePaid { reference: String }
            module Archive { value Record { note: String } }
            aggregate Invoices root Invoice versioned {
              repository { operations: getById, add, update }
              entity Invoice identified by InvoiceId {
                total: Amount
                archived: Record
                paid: Bool = false
                command pay(id: String): Bool {
                  requires id != "" "a payment reference is required"
                  paid -> true
                  publish InvoicePaid(reference: id)
                  result paid
                }
              }
            }
          }
          readmodel InvoiceView from Invoice { id  paid }
          query FindInvoice(id: InvoiceId): InvoiceView?
          service Billing {
            operation fee(a: Amount): Decimal
            usecase Settle(invoice: InvoiceId): Bool
          }
          publishes InvoicePaid
        }
        """;

    [Fact]
    public void Application_layer_edge_shapes_compile_under_both_layouts()
    {
        var flat = Emit(EdgeModel, WithLayers("domain,infrastructure,application"));
        var paths = flat.Select(f => f.RelativePath).ToList();
        paths.ShouldContain("koine/generated/billing/ledger/archive/Record.java");
        paths.ShouldContain("koine/generated/billing/InvoicePaid.java");
        var handler = flat.Single(f => f.RelativePath == "koine/generated/billing/application/InvoicePayHandler.java").Contents;
        handler.ShouldContain("this.unitOfWork.enqueue(integrationEvent);");
        handler.ShouldContain(".update(aggregate, expectedVersion);");
        flat.Single(f => f.RelativePath == "koine/generated/billing/application/InvoicePayRequest.java").Contents
            .ShouldContain("record InvoicePayRequest(InvoiceId aggregateId, String id)");
        paths.ShouldContain("koine/generated/billing/application/BillingApplicationService.java");

        // The validator keeps the parameter-only `requires`, read through the request's accessors.
        const string driver = """
            import koine.generated.billing.ledger.*;
            import koine.generated.billing.application.*;

            public class Driver {
                public static void main(String[] args) {
                    var validator = new InvoicePayRequestValidator();
                    System.out.println("blank=" + validator.validate(new InvoicePayRequest(InvoiceId.generate(), "")));
                    System.out.println("given=" + validator.validate(new InvoicePayRequest(InvoiceId.generate(), "ref")).size());
                }
            }
            """;
        var r = TestSupport.RunJava(flat, driver);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchain);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
        r.Output.ShouldContain("blank=[a payment reference is required]");
        r.Output.ShouldContain("given=0");

        var layered = Emit(EdgeModel, Create(EmitterOptions.Empty with
        {
            Layout = "layerFirst",
            Layers = "domain,infrastructure,application",
            EmitArchTest = true,
        }));
        layered.Select(f => f.RelativePath).ShouldContain("koine/generated/application/billing/BillingApplication.java");
        layered.Single(f => f.RelativePath.EndsWith("LayerBoundaryTest.java", StringComparison.Ordinal)).Contents
            .ShouldContain("\"koine.generated.application.billing\"");
        Compiles(layered, "koine.generated.architecture.LayerBoundaryTest");
    }

    private static void Compiles(IReadOnlyList<EmittedFile> files, string? mainClass = null)
    {
        var r = TestSupport.CompileJava(files, mainClass);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchain);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    [Fact]
    public void Pizzeria_template_compiles_with_modules_and_every_java_layer()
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
        var emitter = Create(EmitterOptions.Empty with
        {
            Layout = "layerFirst",
            Layers = "domain,infrastructure,application",
            EmitArchTest = true,
        });
        var result = new KoineCompiler().Compile(sources, emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        Compiles(result.Files, "koine.generated.architecture.LayerBoundaryTest");
    }
}
