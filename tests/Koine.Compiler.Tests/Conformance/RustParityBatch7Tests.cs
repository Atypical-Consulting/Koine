using Koine.Cli;
using Koine.Cli.Commands;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Rust emitter parity batch 7 (epic #2099): the infrastructure layer under <c>--layers infrastructure</c> —
/// in-memory repositories and unit of work (#2169), the transactional outbox (#2170), the pipeline behaviors and
/// composition root (#2171) — plus the #2276 follow-ups (layer-module collisions, duplicate behavior and accessor
/// names, the ignored <c>--app-*</c> flags). The snapshot pins the emitted module; the cargo facts compile it and
/// drive it for real where the toolchain is present.
/// </summary>
public class RustParityBatch7Tests
{
    private const string NoToolchainNotice =
        "No usable Rust toolchain (cargo, networked) available; compile not run.";

    private const string NoopTest = "#[test]\nfn noop() {}\n";

    private static readonly EmitterOptions Infrastructure = EmitterOptions.Empty with { Layers = "domain,infrastructure" };

    private static readonly EmitterOptions Application = EmitterOptions.Empty with { Layers = "application" };

    internal const string Fixture = """
        context Sales {
          enum OrderStatus { Draft, Placed }
          value Money {
            amount: Decimal
            currency: String
            invariant amount >= 0 "amount cannot be negative"
          }
          integration event OrderPlaced { orderId: OrderId  total: Decimal }
          publishes OrderPlaced

          aggregate Ordering root Order {
            repository {
              operations: getById, add, update, remove
              find byCustomer(customer: String): List<Order>
              find firstWithStatus(status: OrderStatus): Order
              find byNote(note: String): List<Order>
            }
            event OrderOpened { orderId: OrderId }
            entity Order identified by OrderId {
              customer: String
              total: Money
              status: OrderStatus = Draft
              command place {
                requires status == Draft "order must be a draft to place"
                status -> Placed
                publish OrderPlaced(orderId: id, total: total.amount)
              }
              create open(customer: String, total: Money) {
                requires customer != "" "a customer is required"
                emit OrderOpened(orderId: id)
              }
            }
          }

          aggregate Books root Ledger versioned {
            repository { operations: getById, add, update, remove }
            entity Ledger identified by LedgerId {
              balance: Int = 0
              command credit(amount: Int) { balance -> balance + amount }
              create start() { }
            }
          }
        }
        """;

    private static IReadOnlyList<EmittedFile> Emit(string src, EmitterOptions? options = null)
    {
        IEmitter emitter = options is null ? new RustEmitter() : new RustEmitterProvider().Create(options);
        var result = new KoineCompiler().Compile(src, emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static void CompileOrSkip(IEnumerable<EmittedFile> files)
    {
        var r = TestSupport.CompileRust(files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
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

    // ----------------------------------------------------------------------
    // #2169 / #2170 / #2171: the infrastructure layer
    // ----------------------------------------------------------------------

    [Fact]
    public Task Infrastructure_layer_emits_repositories_unit_of_work_outbox_and_behaviors()
    {
        var files = Emit(Fixture, Infrastructure);
        var paths = files.Select(f => f.RelativePath).ToList();
        paths.ShouldContain("src/infrastructure/mod.rs");
        paths.ShouldContain("src/infrastructure/sales.rs");
        paths.ShouldContain("src/application/sales.rs");
        var lib = files.Single(f => f.RelativePath == "src/lib.rs").Contents;
        lib.ShouldContain("pub mod application;\npub mod infrastructure;\n");
        files.Single(f => f.RelativePath == "src/sales.rs").Contents.ShouldContain("Invalid { errors: Vec<String> },");
        files.Single(f => f.RelativePath == "src/application/mod.rs").Contents.ShouldContain("pub trait Rollback {");
        return Snapshot.Match(TestSupport.Render(files.Where(f => f.RelativePath.StartsWith("src/infrastructure/", StringComparison.Ordinal))), "Snapshots");
    }

    [Fact]
    public void Without_the_layer_the_application_output_is_unchanged()
    {
        var app = TestSupport.Render(Emit(Fixture, Application));
        app.ShouldNotContain("infrastructure");
        app.ShouldNotContain("Rollback");
        app.ShouldNotContain("Invalid {");
    }

    [Fact]
    public void Toggling_the_layer_busts_the_emit_cache() =>
        new RustEmitterProvider().Create(Infrastructure).CacheDiscriminator
            .ShouldNotBe(new RustEmitterProvider().Create(Application).CacheDiscriminator);

    [Fact]
    public void A_context_without_an_aggregate_gets_no_infrastructure_module()
    {
        const string src = """
            context Catalog { value Sku { code: String } }
            """;
        Emit(src, Infrastructure).ShouldAllBe(f => !f.RelativePath.StartsWith("src/infrastructure/", StringComparison.Ordinal));
    }

    [Fact]
    public void An_aggregate_without_any_request_still_compiles_with_the_infrastructure_layer()
    {
        const string src = """
            context Catalog {
              aggregate Products root Product {
                entity Product identified by ProductId { name: String }
              }
            }
            """;
        RunOrSkip(Emit(src, Infrastructure), NoopTest);
    }

    [Fact]
    public void Infrastructure_layer_persists_relays_validates_and_rolls_back_at_runtime()
    {
        string driver = """
            use koine_domain::application::sales::*;
            use koine_domain::application::{Handler, Rollback};
            use koine_domain::infrastructure::sales::*;
            use koine_domain::infrastructure::{IntegrationEventDispatcher, OutboxMessage};
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::sales::*;
            use std::future::Future;
            use std::pin::pin;
            use std::task::{Context, Poll, RawWaker, RawWakerVTable, Waker};

            """ + BlockOn + """

            fn open(customer: &str, amount: i64) -> OrderOpenRequest {
                OrderOpenRequest {
                    customer: customer.to_string(),
                    total: Money::new(Decimal::from(amount), "EUR".to_string()).unwrap(),
                }
            }

            /// Writes through the unit of work, then fails: the transaction behavior must undo the write.
            struct RemoveThenFail<'a>(&'a mut InMemorySalesUnitOfWork, OrderId);

            impl Handler<()> for RemoveThenFail<'_> {
                type Output = ();
                type Error = DomainError;
                async fn handle(&mut self, _request: ()) -> Result<(), DomainError> {
                    self.0.order_repository().remove(&self.1);
                    Err(DomainError::Unimplemented { operation: "boom" })
                }
            }

            impl Rollback for RemoveThenFail<'_> {
                fn rollback(&mut self) {
                    self.0.rollback()
                }
            }

            #[test]
            fn infrastructure_runs() {
                let mut log: Vec<String> = Vec::new();
                {
                    let mut app = sales_infrastructure(|e: &DomainEvent| log.push(format!("{e:?}")));
                    let id = block_on(app.order_open().handle(open("c-1", 5))).unwrap();
                    block_on(app.order_open().handle(open("c-2", 7))).unwrap();

                    // Finders: equality on a matching field, the first match, and an ignored parameter.
                    let orders = &app.unit_of_work.order_repository;
                    assert_eq!(orders.by_customer(&"c-1".to_string()).len(), 1);
                    assert_eq!(orders.first_with_status(OrderStatus::Draft).unwrap().id(), &id);
                    assert_eq!(orders.by_note(&"ignored".to_string()).len(), 2);

                    // A published integration event lands in the outbox on commit; the dispatcher drains it once.
                    block_on(app.order_place().handle(OrderPlaceRequest { id: id.clone() })).unwrap();
                    assert_eq!(app.unit_of_work.order_repository.get(&id).unwrap().status(), OrderStatus::Placed);
                    assert_eq!(app.unit_of_work.outbox.messages().len(), 1);
                    assert_eq!(app.unit_of_work.outbox.messages()[0].event_type, "OrderPlaced");
                    let mut delivered: Vec<&'static str> = Vec::new();
                    let mut dispatcher = IntegrationEventDispatcher::new(|m: &OutboxMessage<DomainEvent>| {
                        delivered.push(m.event_type);
                        Ok(())
                    });
                    assert_eq!(dispatcher.dispatch_pending(&mut app.unit_of_work.outbox), Ok(1));
                    assert_eq!(dispatcher.dispatch_pending(&mut app.unit_of_work.outbox), Ok(0));
                    drop(dispatcher);
                    assert_eq!(delivered, vec!["OrderPlaced"]);
                    assert_eq!(app.unit_of_work.outbox.pending().count(), 0);

                    // A failed delivery stays pending.
                    block_on(app.order_open().handle(open("c-3", 1))).unwrap();
                    let mut failing = IntegrationEventDispatcher::new(|_: &OutboxMessage<DomainEvent>| Err("bus down".to_string()));
                    assert_eq!(failing.dispatch_pending(&mut app.unit_of_work.outbox), Ok(0));

                    // The validation behavior rejects before the handler runs.
                    let err = block_on(ValidationBehavior::new(OrderOpenRequestValidator, app.order_open()).handle(open("", 1))).unwrap_err();
                    assert_eq!(err, DomainError::Invalid { errors: vec!["a customer is required".to_string()] });
                    assert_eq!(app.unit_of_work.order_repository.all().len(), 3);

                    // The transaction behavior rolls a failed request's writes back to the last commit.
                    let failed = block_on(TransactionBehavior::new(RemoveThenFail(&mut app.unit_of_work, id.clone())).handle(()));
                    assert!(failed.is_err());
                    assert!(app.unit_of_work.order_repository.get(&id).is_some());
                    assert_eq!(app.unit_of_work.outbox.messages().len(), 1);
                    let replaced = block_on(TransactionBehavior::new(ValidationBehavior::new(OrderPlaceRequestValidator, app.order_place()))
                        .handle(OrderPlaceRequest { id: id.clone() }));
                    assert!(replaced.is_err());

                    // A versioned root: update bumps the version, a stale write is a conflict.
                    let ledger = block_on(app.ledger_start().handle(LedgerStartRequest {})).unwrap();
                    block_on(app.ledger_credit().handle(LedgerCreditRequest { id: ledger.clone(), amount: 3 })).unwrap();
                    let stored = app.unit_of_work.ledger_repository.get(&ledger).unwrap();
                    assert_eq!((stored.version(), stored.balance()), (1, 3));
                    let stale = stored.clone().with_version(0);
                    assert!(matches!(app.unit_of_work.ledger_repository.update(stale), Err(DomainError::ConcurrencyConflict { .. })));
                    assert!(matches!(app.unit_of_work.ledger_repository.remove(&stored.clone().with_version(0)), Err(DomainError::ConcurrencyConflict { .. })));
                    assert_eq!(app.unit_of_work.ledger_repository.remove(&stored), Ok(()));
                    assert!(app.unit_of_work.ledger_repository.get(&ledger).is_none());
                }
                assert_eq!(log.len(), 3);
                assert!(log.iter().all(|e| e.starts_with("OrderOpened")));
            }
            """;
        RunOrSkip(Emit(Fixture, Infrastructure), driver);
    }

    [Theory]
    [InlineData("flat")]
    [InlineData("layerFirst")]
    public void Pizzeria_template_compiles_with_the_infrastructure_layer(string layout)
    {
        var sources = TemplateSources("pizzeria");
        var layered = layout == "layerFirst";
        IEmitter emitter = new RustEmitterProvider().Create(Infrastructure with { Layout = layered ? layout : null, EmitArchTest = layered });
        var result = new KoineCompiler().Compile(sources, emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        result.Files.ShouldContain(f => f.RelativePath == "src/infrastructure/mod.rs");
        RunOrSkip(result.Files, NoopTest); // under layer-first this also runs the emitted architecture test
    }

    private static IReadOnlyList<SourceFile> TemplateSources(string template)
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var folder = Path.Combine(dir.FullName, "templates", template);
            if (File.Exists(Path.Combine(dir.FullName, "Koine.slnx")))
            {
                return Directory.GetFiles(folder, "*.koi", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
                    .Select(p => new SourceFile(p, File.ReadAllText(p))).ToList();
            }
        }

        throw new DirectoryNotFoundException("no Koine.slnx above the test output");
    }

    // ----------------------------------------------------------------------
    // #2276 follow-ups
    // ----------------------------------------------------------------------

    [Fact]
    public void A_context_named_like_a_layer_moves_the_layer_module_aside()
    {
        const string src = """
            context Application {
              aggregate Job root Job {
                entity Job identified by JobId {
                  done: Bool = false
                  command finish { done -> true }
                  create post() { }
                }
              }
            }
            context Infrastructure {
              aggregate Server root Server {
                entity Server identified by ServerId { create boot() { } }
              }
            }
            """;
        var files = Emit(src, Infrastructure);
        var paths = files.Select(f => f.RelativePath).ToList();
        paths.ShouldContain("src/application.rs");
        paths.ShouldContain("src/application_layer/application.rs");
        paths.ShouldContain("src/infrastructure.rs");
        paths.ShouldContain("src/infrastructure_layer/infrastructure.rs");
        files.Single(f => f.RelativePath == "src/lib.rs").Contents.ShouldContain("pub mod application_layer;\npub mod infrastructure_layer;\n");

        // Under the layer-first layout the contexts live under `domain::`, so the layers keep their names.
        var layered = Emit(src, Infrastructure with { Layout = "layerFirst" }).Select(f => f.RelativePath).ToList();
        layered.ShouldContain("src/application/application.rs");
        layered.ShouldContain("src/infrastructure/infrastructure.rs");
        CompileOrSkip(files);
    }

    [Fact]
    public void Colliding_behavior_and_accessor_names_take_a_numeric_suffix()
    {
        // `Order.lineAdd` and `OrderLine.add` both PascalCase to `OrderLineAdd`; the query `orderLineAdd` lands on
        // the first handler's accessor.
        const string src = """
            context Sales {
              aggregate Ordering root Order {
                entity Order identified by OrderId {
                  lines: Int = 0
                  command lineAdd { lines -> lines + 1 }
                  create open() { }
                }
              }
              aggregate OrderLine root OrderLine {
                entity OrderLine identified by OrderLineId {
                  qty: Int = 0
                  command add { qty -> qty + 1 }
                  create open() { }
                }
              }
              readmodel LineView from OrderLine { id  qty }
              query OrderLineAdd(id: OrderLineId): LineView
            }
            """;
        var files = Emit(src, Application);
        var app = files.Single(f => f.RelativePath == "src/application/sales.rs").Contents;
        app.ShouldContain("pub struct OrderLineAddHandler<");
        app.ShouldContain("pub struct OrderLineAdd2Handler<");
        app.ShouldContain("pub struct OrderLineAdd2Request {");
        app.ShouldContain("pub fn order_line_add(&mut self) -> OrderLineAddHandler<");
        app.ShouldContain("pub fn order_line_add2(&mut self) -> OrderLineAdd2Handler<");
        app.ShouldContain("pub fn order_line_add3(&mut self) -> OrderLineAddQueryHandler<");
        CompileOrSkip(files);
    }

    [Fact]
    public void App_flags_warn_that_they_are_ignored_for_rust()
    {
        var options = TargetOptions.Empty with { ApplicationMediatr = true, ApplicationMapping = "plain" };
        var warning = BuildCommand.RustIgnoredAppOptionsWarning("rust", options).ShouldNotBeNull();
        warning.ShouldContain("--app-mediatr");
        warning.ShouldContain("--app-mapping");
        warning.ShouldContain("'rust'");
        BuildCommand.RustIgnoredAppOptionsWarning("rust", TargetOptions.Empty).ShouldBeNull();
        BuildCommand.RustIgnoredAppOptionsWarning("csharp", options).ShouldBeNull();
    }
}
