using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Rust emitter parity batch 6 (epic #2099): the concrete application layer under <c>--layers application</c>
/// (#2164). The snapshot pins the emitted module; the cargo facts compile it and drive its handlers for real
/// where the toolchain is present.
/// </summary>
public class RustParityBatch6Tests
{
    private const string NoToolchainNotice =
        "No usable Rust toolchain (cargo, networked) available; compile not run.";

    private const string NoopTest = "#[test]\nfn noop() {}\n";

    private static readonly EmitterOptions Application = EmitterOptions.Empty with { Layers = "application" };

    private static IReadOnlyList<EmittedFile> Emit(string src, EmitterOptions? options = null)
    {
        IEmitter emitter = options is null ? new RustEmitter() : new RustEmitterProvider().Create(options);
        var result = new KoineCompiler().Compile(src, emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static void RunOrSkip(IEnumerable<EmittedFile> files, string integrationTest)
    {
        var r = TestSupport.RunRust(files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    private const string BlockOn = """
        fn block_on<F: Future>(f: F) -> F::Output {
            fn noop(_: *const ()) {}
            fn clone(_: *const ()) -> RawWaker { RawWaker::new(std::ptr::null(), &VT) }
            static VT: RawWakerVTable = RawWakerVTable::new(clone, noop, noop, noop);
            let waker = unsafe { Waker::from_raw(RawWaker::new(std::ptr::null(), &VT)) };
            let mut cx = Context::from_waker(&waker);
            let mut f = pin!(f);
            loop { if let Poll::Ready(v) = f.as_mut().poll(&mut cx) { return v; } }
        }
        """;

    [Fact]
    public Task Application_layer_emits_handlers_validators_and_wiring()
    {
        var files = Emit(R18CSharpApplicationTests.Fixture, Application);
        var paths = files.Select(f => f.RelativePath).ToList();
        paths.ShouldContain("src/application/mod.rs");
        paths.ShouldContain("src/application/sales.rs");
        files.Single(f => f.RelativePath == "src/lib.rs").Contents.ShouldContain("pub mod application;");
        files.Single(f => f.RelativePath == "src/sales.rs").Contents.ShouldContain("NotFound { type_name: &'static str, id: String },");
        return Snapshot.Match(TestSupport.Render(files.Where(f => f.RelativePath.StartsWith("src/application/", StringComparison.Ordinal))), "Snapshots");
    }

    [Fact]
    public void Domain_only_output_is_unchanged_without_the_application_layer()
    {
        var plain = Emit(R18CSharpApplicationTests.Fixture);
        var domain = Emit(R18CSharpApplicationTests.Fixture, EmitterOptions.Empty with { Layers = "domain" });
        TestSupport.Render(domain).ShouldBe(TestSupport.Render(plain));
        plain.ShouldAllBe(f => !f.RelativePath.StartsWith("src/application/", StringComparison.Ordinal));
    }

    [Fact]
    public void A_command_is_not_wired_without_an_update_to_save_it_back()
    {
        // A Rust `get` returns an owned copy, so a command whose aggregate cannot be updated would commit nothing.
        const string src = """
            context Kitchen {
              aggregate Crew root Cook {
                repository { operations: getById, add }
                entity Cook identified by CookId {
                  busy: Bool = false
                  command start { busy -> true }
                  create hire() { }
                }
              }
            }
            """;
        var app = Emit(src, Application).Single(f => f.RelativePath == "src/application/kitchen.rs").Contents;
        app.ShouldNotContain("CookStartHandler");
        app.ShouldContain("pub struct CookHireHandler");
    }

    [Fact]
    public void Toggling_the_layer_busts_the_emit_cache() =>
        new RustEmitterProvider().Create(Application).CacheDiscriminator
            .ShouldNotBe(new RustEmitterProvider().Create(EmitterOptions.Empty).CacheDiscriminator);

    [Fact]
    public void Handlers_commit_then_dispatch_project_and_reject_at_runtime()
    {
        string driver = """
            use koine_domain::application::sales::*;
            use koine_domain::application::{Handler, Validator};
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::sales::*;
            use std::collections::HashMap;
            use std::future::Future;
            use std::pin::pin;
            use std::task::{Context, Poll, RawWaker, RawWakerVTable, Waker};

            #[derive(Default)]
            struct Orders(HashMap<OrderId, Order>);

            impl OrderRepository for Orders {
                fn get(&self, id: &OrderId) -> Option<Order> { self.0.get(id).cloned() }
                fn save(&mut self, aggregate: Order) { self.0.insert(aggregate.id().clone(), aggregate); }
                fn update(&mut self, aggregate: Order) { self.save(aggregate) }
            }

            #[derive(Default)]
            struct Uow { orders: Orders, commits: usize, fail: bool }

            impl UnitOfWork for Uow {
                type OrderRepo = Orders;
                fn order_repository(&mut self) -> &mut Orders { &mut self.orders }
                fn commit(&mut self) -> Result<(), DomainError> {
                    if self.fail {
                        return Err(DomainError::Unimplemented { operation: "commit" });
                    }
                    self.commits += 1;
                    Ok(())
                }
            }

            """ + BlockOn + """

            fn open(customer: &str) -> OrderOpenRequest {
                OrderOpenRequest {
                    customer: CustomerId::new(customer),
                    total: Money::new(Decimal::from(5), "EUR".to_string()).unwrap(),
                }
            }

            #[test]
            fn handlers_run() {
                let mut log: Vec<String> = Vec::new();
                {
                    let mut app = SalesApplication::new(Uow::default(), |e: &DomainEvent| log.push(format!("{e:?}")));
                    let id = block_on(app.order_open().handle(open("c-1"))).unwrap();
                    block_on(app.order_place().handle(OrderPlaceRequest { id: id.clone() })).unwrap();
                    let stored = app.unit_of_work.orders.0.get(&id).unwrap();
                    assert_eq!(stored.status(), OrderStatus::Placed);
                    assert!(stored.events().is_empty());
                    assert_eq!(app.unit_of_work.commits, 2);

                    let summary = block_on(app.order_by_id().handle(OrderById::new(id.clone()))).unwrap();
                    assert_eq!(summary.status, OrderStatus::Placed);
                    assert!(app.order_open_validator().validate(&open("c-2")).is_empty());

                    let missing = block_on(app.order_place().handle(OrderPlaceRequest { id: OrderId::generate() }));
                    assert!(matches!(missing, Err(DomainError::NotFound { type_name: "Order", .. })));
                    let unknown = block_on(app.order_by_id().handle(OrderById::new(OrderId::generate())));
                    assert!(matches!(unknown, Err(DomainError::NotFound { type_name: "Order", .. })));

                    // A violated guard fails before the commit.
                    let again = block_on(app.order_place().handle(OrderPlaceRequest { id: id.clone() }));
                    assert_eq!(again, Err(DomainError::InvariantViolation { type_name: "Order", rule: "order must be a draft to place" }));
                    assert_eq!(app.unit_of_work.commits, 2);

                    let by_status = block_on(app.orders_by_status().handle(OrdersByStatus::new(OrderStatus::Placed)));
                    assert_eq!(by_status, Err(DomainError::Unimplemented { operation: "OrdersByStatus" }));
                    assert!(block_on(app.order_service().place_order(id.clone())).is_err());

                    // A failed commit dispatches nothing.
                    app.unit_of_work.fail = true;
                    assert!(block_on(app.order_open().handle(open("c-3"))).is_err());
                }
                // Open and place each recorded one OrderPlaced, dispatched after their commits.
                assert_eq!(log.len(), 2);
                assert!(log.iter().all(|e| e.starts_with("OrderPlaced")));
            }
            """;
        RunOrSkip(Emit(R18CSharpApplicationTests.Fixture, Application), driver);
    }

    // Nested modules, an integration event, a versioned root, a command parameter named `id`, an optional
    // query result and a service named after its context.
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
    public void Edge_shapes_compile_and_validate_under_both_layouts()
    {
        var flat = Emit(EdgeModel, Application);
        var app = flat.Single(f => f.RelativePath == "src/application/billing.rs").Contents;
        app.ShouldContain("pub aggregate_id: InvoiceId,");
        app.ShouldContain("self.unit_of_work.invoice_repository().update(aggregate)?;");
        app.ShouldContain("pub struct BillingApplicationService;");
        app.ShouldContain("impl BillingUseCases for BillingApplicationService");
        app.ShouldContain("Ok(found)");

        const string driver = """
            use koine_domain::application::Validator;
            use koine_domain::application::billing::*;
            use koine_domain::billing::*;

            #[test]
            fn validator_keeps_the_parameter_only_requires() {
                let v = InvoicePayRequestValidator;
                let blank = InvoicePayRequest { aggregate_id: InvoiceId::new("i-1"), id: String::new() };
                assert_eq!(v.validate(&blank), vec!["a payment reference is required".to_string()]);
                let given = InvoicePayRequest { aggregate_id: InvoiceId::new("i-1"), id: "ref".to_string() };
                assert!(v.validate(&given).is_empty());
            }
            """;
        RunOrSkip(flat, driver);

        // Layer-first: the application layer sits beside `domain`, which the arch test keeps clean of it.
        var layered = Emit(EdgeModel, EmitterOptions.Empty with { Layout = "layerFirst", EmitArchTest = true, Layers = "application" });
        layered.Single(f => f.RelativePath == "src/application/billing.rs").Contents.ShouldContain("use crate::domain::billing::*;");
        RunOrSkip(layered, NoopTest);
    }

    [Fact]
    public void Pizzeria_template_compiles_with_the_application_layer()
    {
        string root = AppContext.BaseDirectory;
        while (!System.IO.File.Exists(Path.Combine(root, "Koine.slnx")))
        {
            root = Path.GetDirectoryName(root)!;
        }

        var sources = Directory.GetFiles(Path.Combine(root, "templates", "pizzeria"), "*.koi")
            .Order(StringComparer.Ordinal)
            .Select(f => new SourceFile(f, System.IO.File.ReadAllText(f)))
            .ToList();
        var emitter = new RustEmitterProvider().Create(EmitterOptions.Empty with { Layout = "layerFirst", EmitArchTest = true, Layers = "application" });
        var result = new KoineCompiler().Compile(sources, emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        result.Files.ShouldContain(f => f.RelativePath.StartsWith("src/application/", StringComparison.Ordinal) && f.RelativePath != "src/application/mod.rs");
        RunOrSkip(result.Files, NoopTest);
    }
}
