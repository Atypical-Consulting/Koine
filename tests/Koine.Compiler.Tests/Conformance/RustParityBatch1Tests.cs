using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Rust emitter parity batch 1 (epic #2099): each fact pins the emitted Rust text and, where the
/// feature has observable behaviour, runs it for real through <c>cargo test</c>.
/// </summary>
public class RustParityBatch1Tests
{
    private const string NoToolchainNotice =
        "No usable Rust toolchain (cargo, networked) available; compile not run.";

    private static IReadOnlyList<Koine.Compiler.Emit.EmittedFile> Emit(string src)
    {
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static string Join(IEnumerable<Koine.Compiler.Emit.EmittedFile> files) =>
        string.Join("\n", files.Select(f => f.Contents));

    private static void RunOrSkip(IEnumerable<Koine.Compiler.Emit.EmittedFile> files, string integrationTest)
    {
        var r = TestSupport.RunRust(files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    private static void CheckOrSkip(IEnumerable<Koine.Compiler.Emit.EmittedFile> files)
    {
        var r = TestSupport.CompileRust(files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    // ---- #2158 UnitOfWork trait, #2160 query handler seam ----

    private const string CqrsModel = """
        context Sales {
          enum OrderStatus { Draft, Placed }
          aggregate Sales root Order {
            entity Order identified by OrderId {
              customer: String
              status:   OrderStatus = Draft
            }
          }
          readmodel OrderRow from Order {
            id
            customer
          }
          query OrdersByStatus(status: OrderStatus): List<OrderRow>
        }
        """;

    [Fact]
    public Task Unit_of_work_and_query_handler_seam_are_emitted()
    {
        var files = Emit(CqrsModel);
        var sales = files.Single(f => f.RelativePath.EndsWith("sales.rs", StringComparison.Ordinal)).Contents;
        sales.ShouldContain("pub trait UnitOfWork {");
        sales.ShouldContain("type OrderRepo: OrderRepository;");
        sales.ShouldContain("fn order_repository(&mut self) -> &mut Self::OrderRepo;");
        sales.ShouldContain("fn commit(&mut self) -> Result<(), DomainError>;");
        sales.ShouldContain("pub trait OrdersByStatusHandler: crate::koine_runtime::QueryHandler<OrdersByStatus, Output = Vec<OrderRow>> {}");
        files.Single(f => f.RelativePath.EndsWith("koine_runtime.rs", StringComparison.Ordinal))
            .Contents.ShouldContain("pub trait QueryHandler<Q>");
        return Snapshot.Match(TestSupport.Render(files), "Snapshots");
    }

    [Fact]
    public void Unit_of_work_and_query_handler_seam_behave()
    {
        RunOrSkip(Emit(CqrsModel),
            """
            use koine_domain::koine_runtime::QueryHandler;
            use koine_domain::sales::*;

            struct Repo;
            impl OrderRepository for Repo {
                fn get(&self, _id: &OrderId) -> Option<Order> { None }
                fn save(&mut self, _aggregate: Order) {}
                fn update(&mut self, _aggregate: Order) {}
                fn remove(&mut self, _id: &OrderId) {}
            }

            struct Uow { repo: Repo, committed: bool }
            impl UnitOfWork for Uow {
                type OrderRepo = Repo;
                fn order_repository(&mut self) -> &mut Repo { &mut self.repo }
                fn commit(&mut self) -> Result<(), DomainError> { self.committed = true; Ok(()) }
            }

            struct Handler;
            impl QueryHandler<OrdersByStatus> for Handler {
                type Output = Vec<OrderRow>;
                fn handle(&self, _q: &OrdersByStatus) -> Vec<OrderRow> { Vec::new() }
            }

            fn run<H: OrdersByStatusHandler>(h: &H, q: &OrdersByStatus) -> usize { h.handle(q).len() }

            #[test]
            fn uow_and_handler() {
                let mut uow = Uow { repo: Repo, committed: false };
                let _ = uow.order_repository();
                uow.commit().unwrap();
                assert!(uow.committed);
                assert_eq!(run(&Handler, &OrdersByStatus::new(OrderStatus::Draft)), 0);
            }
            """);
    }

    // ---- #2157 #[deprecated] ----

    private const string DeprecatedModel = """
        context Billing {
          @deprecated("use Invoice") value LegacyInvoice { total: Decimal }
          value Invoice {
            amount: Decimal
            @deprecated("use amount") legacyAmount: Decimal
          }
        }
        """;

    [Fact]
    public Task Deprecated_types_and_members_emit_deprecated_attribute()
    {
        var files = Emit(DeprecatedModel);
        var billing = files.Single(f => f.RelativePath.EndsWith("billing.rs", StringComparison.Ordinal)).Contents;
        billing.ShouldContain("#![allow(deprecated)]");
        billing.ShouldContain("#[deprecated(note = \"use Invoice\")]\n#[derive(Debug, Clone, PartialEq, Eq)]\npub struct LegacyInvoice");
        billing.ShouldContain("#[deprecated(note = \"use amount\")]\n    pub fn legacy_amount(");
        CheckOrSkip(files);
        return Snapshot.Match(TestSupport.Render(files), "Snapshots");
    }

    [Fact]
    public void Model_without_deprecation_emits_no_deprecated_attribute()
    {
        Join(Emit(EnumModel)).ShouldNotContain("deprecated");
    }

    // ---- #2150 AggregateRoot marker trait, #2153 factory-only construction ----

    private const string FactoryModel = """
        context Sales {
          enum OrderStatus { Draft, Placed }
          aggregate Sales root Order {
            entity Order identified by OrderId {
              lines:  Int
              status: OrderStatus = Draft

              create open(lines: Int) {
                requires lines >= 1   "an order needs at least one line"
              }
            }
          }
        }
        """;

    [Fact]
    public Task Aggregate_root_implements_marker_trait_and_factory_restricts_new()
    {
        var files = Emit(FactoryModel);
        var rust = Join(files);
        rust.ShouldContain("pub trait AggregateRoot");
        rust.ShouldContain("impl crate::koine_runtime::AggregateRoot for Order {");
        rust.ShouldContain("type Id = OrderId;");
        rust.ShouldContain("pub(crate) fn new(id: OrderId, lines: i64, status: Option<OrderStatus>)");
        rust.ShouldContain("pub fn open(lines: i64) -> Result<Self, DomainError>");
        return Snapshot.Match(TestSupport.Render(files), "Snapshots");
    }

    [Fact]
    public void Aggregate_root_trait_and_factory_behave()
    {
        RunOrSkip(Emit(FactoryModel),
            """
            use koine_domain::koine_runtime::AggregateRoot;
            use koine_domain::sales::Order;

            fn id_of<R: AggregateRoot>(r: &R) -> &R::Id { r.id() }

            #[test]
            fn factory_builds_and_root_exposes_id() {
                let order = Order::open(2).expect("valid order");
                let _ = id_of(&order);
                assert!(Order::open(0).is_err());
            }
            """);
    }

    [Fact]
    public void Factory_free_entity_keeps_public_new()
    {
        var rust = Join(Emit("""
            context Sales {
              aggregate Sales root Order {
                entity Order identified by OrderId { lines: Int }
              }
            }
            """));
        rust.ShouldContain("pub fn new(id: OrderId, lines: i64)");
        rust.ShouldNotContain("pub(crate) fn new");
    }

    // ---- #2149 Range start <= end ----

    [Fact]
    public void Range_new_rejects_start_after_end()
    {
        var files = Emit("""
            context Shop {
              value Window {
                span: Range<Int>
              }
            }
            """);
        files.Single(f => f.RelativePath.EndsWith("koine_runtime.rs", StringComparison.Ordinal))
            .Contents.ShouldContain("pub fn new(start: T, end: T) -> Result<Self, RangeError>");

        RunOrSkip(files,
            """
            use koine_domain::koine_runtime::Range;

            #[test]
            fn range_guard() {
                assert!(Range::new(1, 2).is_ok());
                assert!(Range::new(2, 2).is_ok());
                assert!(Range::new(3, 2).is_err());
            }
            """);
    }

    // ---- #2148 smart enum ALL / name() / value() ----

    private const string EnumModel = """
        context Shop {
          enum OrderStatus { Draft, Placed, Shipped }
        }
        """;

    [Fact]
    public Task Enum_emits_all_name_and_value()
    {
        var files = Emit(EnumModel);
        var rust = Join(files);
        rust.ShouldContain("pub const ALL: [OrderStatus; 3] = [Self::Draft, Self::Placed, Self::Shipped];");
        rust.ShouldContain("pub fn name(&self) -> &'static str");
        rust.ShouldContain("pub fn value(&self) -> i64");
        return Snapshot.Match(TestSupport.Render(files), "Snapshots");
    }

    [Fact]
    public void Enum_all_name_and_value_behave()
    {
        RunOrSkip(Emit(EnumModel),
            """
            use koine_domain::shop::OrderStatus;

            #[test]
            fn enum_surface() {
                assert_eq!(OrderStatus::ALL.len(), 3);
                assert_eq!(OrderStatus::Placed.name(), "Placed");
                assert_eq!(OrderStatus::Shipped.value(), 2);
                assert_eq!(OrderStatus::from_value(OrderStatus::Draft.value()), Some(OrderStatus::Draft));
            }
            """);
    }
}
