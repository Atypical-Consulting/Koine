using Koine.Compiler.Diagnostics;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Rust emitter parity batch 3 (epic #2099): versioned aggregates (#2151), state-machine transition
/// guards (#2152), specifications (#2154) and domain services (#2155). Each fact pins the emitted Rust
/// text and runs it for real through <c>cargo</c> where the toolchain is present.
/// </summary>
public class RustParityBatch3Tests
{
    private const string NoToolchainNotice =
        "No usable Rust toolchain (cargo, networked) available; compile not run.";

    private static IReadOnlyList<Koine.Compiler.Emit.EmittedFile> Emit(string src)
    {
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static string Module(IEnumerable<Koine.Compiler.Emit.EmittedFile> files, string name) =>
        files.Single(f => f.RelativePath == $"src/{name}.rs").Contents;

    private static void RunOrSkip(IEnumerable<Koine.Compiler.Emit.EmittedFile> files, string integrationTest)
    {
        var r = TestSupport.RunRust(files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    // ---- #2151 versioned aggregates ----

    private const string VersionedModel = """
        context Sales {
          aggregate Orders root Order versioned {
            entity Order identified by OrderId {
              total: Int
            }
          }
        }
        """;

    [Fact]
    public Task Versioned_root_carries_a_version_and_a_version_checked_repository()
    {
        var files = Emit(VersionedModel);
        var sales = Module(files, "sales");
        sales.ShouldContain("version: u64,");
        sales.ShouldContain("pub fn version(&self) -> u64 { self.version }");
        sales.ShouldContain("ConcurrencyConflict { type_name: &'static str, expected: u64, actual: u64 },");
        sales.ShouldContain("fn update(&mut self, aggregate: Order) -> Result<(), DomainError>;");
        sales.ShouldContain("fn remove(&mut self, aggregate: &Order) -> Result<(), DomainError>;");
        return Snapshot.Match(TestSupport.Render(files), "Snapshots");
    }

    [Fact]
    public void An_unversioned_aggregate_emits_no_version_surface()
    {
        var sales = Module(Emit("context Sales { aggregate Orders root Order { entity Order identified by OrderId { total: Int } } }"), "sales");
        sales.ShouldNotContain("version");
        sales.ShouldNotContain("ConcurrencyConflict");
    }

    [Fact]
    public void Versioned_root_rejects_a_stale_write_at_runtime()
    {
        RunOrSkip(Emit(VersionedModel),
            """
            use koine_domain::sales::*;

            struct Store { stored: Option<Order> }
            impl OrderRepository for Store {
                fn get(&self, _id: &OrderId) -> Option<Order> { self.stored.clone() }
                fn save(&mut self, aggregate: Order) { self.stored = Some(aggregate.with_version(1)); }
                fn update(&mut self, aggregate: Order) -> Result<(), DomainError> {
                    let expected = aggregate.version();
                    self.stored.as_ref().unwrap().check_version(expected)?;
                    self.stored = Some(aggregate.with_version(expected + 1));
                    Ok(())
                }
                fn remove(&mut self, aggregate: &Order) -> Result<(), DomainError> {
                    self.stored.as_ref().unwrap().check_version(aggregate.version())?;
                    self.stored = None;
                    Ok(())
                }
            }

            #[test]
            fn stale_version_is_rejected() {
                let mut repo = Store { stored: None };
                repo.save(Order::new(OrderId::new("o-1".to_string()), 5).unwrap());
                assert_eq!(repo.get(&OrderId::new("o-1".to_string())).unwrap().version(), 1);
                let loaded = repo.get(&OrderId::new("o-1".to_string())).unwrap();
                repo.update(loaded.clone()).unwrap();
                // The second writer still holds version 1, but storage is now at 2.
                let err = repo.update(loaded.clone()).unwrap_err();
                assert_eq!(err, DomainError::ConcurrencyConflict { type_name: "Order", expected: 1, actual: 2 });
                assert!(repo.remove(&loaded).is_err());
                let fresh = repo.get(&OrderId::new("o-1".to_string())).unwrap();
                repo.remove(&fresh).unwrap();
            }
            """);
    }

    [Fact]
    public void A_member_named_version_on_a_versioned_root_is_rejected()
    {
        var result = new KoineCompiler().Compile(
            "context Sales { aggregate Orders root Order versioned { entity Order identified by OrderId { version: Int } } }",
            new RustEmitter());
        result.Diagnostics.ShouldContain(d => d.Code == DiagnosticCodes.ReservedVersionMember);
    }

    // ---- #2152 state-machine transition guards ----

    private const string StateModel = """
        context Sales {
          enum OrderStatus { Draft, Placed, Shipped, Cancelled }

          aggregate Orders root Order {
            entity Order identified by OrderId {
              status: OrderStatus = Draft
              total: Int

              states status {
                Draft   -> Placed, Cancelled
                Placed  -> Shipped when total > 10
                Shipped
                Cancelled
              }

              command place()  { status -> Placed }
              command ship()   { status -> Shipped }
              command cancel() { status -> Cancelled }
            }
          }
        }
        """;

    [Fact]
    public Task State_machine_guards_each_transition_with_its_legal_sources()
    {
        var files = Emit(StateModel);
        var sales = Module(files, "sales");
        sales.ShouldContain("if !matches!(self.status, OrderStatus::Draft) {");
        sales.ShouldContain("rule: \"illegal transition of status to Placed\"");
        sales.ShouldContain("if !(matches!(self.status, OrderStatus::Placed) && (self.total > 10)) {");
        return Snapshot.Match(TestSupport.Render(files), "Snapshots");
    }

    [Fact]
    public void State_machine_guard_is_not_duplicated_by_an_identical_requires()
    {
        var sales = Module(Emit("""
            context Sales {
              enum S { Draft, Placed }
              aggregate Orders root Order {
                entity Order identified by OrderId {
                  status: S = Draft
                  states status { Draft -> Placed
                                  Placed }
                  command place() { requires status == Draft  status -> Placed }
                }
              }
            }
            """), "sales");
        sales.ShouldNotContain("illegal transition");
    }

    [Fact]
    public void State_machine_guard_returns_err_on_a_disallowed_transition()
    {
        RunOrSkip(Emit(StateModel),
            """
            use koine_domain::sales::*;

            fn order(total: i64) -> Order { Order::new(OrderId::new("o".to_string()), total, None).unwrap() }

            #[test]
            fn guards_hold() {
                let mut o = order(5);
                // Draft -> Shipped is not a rule.
                assert!(matches!(o.ship(), Err(DomainError::InvariantViolation { .. })));
                assert!(matches!(o.status(), OrderStatus::Draft));
                o.place().unwrap();
                // Placed -> Shipped is guarded by total > 10, and total is 5.
                assert!(o.ship().is_err());
                assert!(matches!(o.status(), OrderStatus::Placed));
                // A placed order cannot be placed again, nor cancelled.
                assert!(o.place().is_err());
                assert!(o.cancel().is_err());

                let mut big = order(50);
                big.place().unwrap();
                big.ship().unwrap();
                assert!(matches!(big.status(), OrderStatus::Shipped));
                assert!(big.cancel().is_err());
            }
            """);
    }

    // ---- #2154 specifications ----

    private const string SpecModel = """
        context Sales {
          value Discount {
            rate: Int
            invariant !IsFree || rate == 100
          }

          spec IsFree  on Discount = rate >= 100
          spec IsLarge on Discount = rate > 50 && !IsFree

          service Routing {
            operation isPriority(d: Discount): Bool = d.IsLarge()
            operation anyFree(ds: List<Discount>): Bool = ds.any(d => d.IsFree())
          }
        }
        """;

    [Fact]
    public Task Specifications_emit_free_predicates_and_resolve_references()
    {
        var files = Emit(SpecModel);
        var sales = Module(files, "sales");
        sales.ShouldContain("pub fn is_free(x: &Discount) -> bool {");
        sales.ShouldContain("pub fn is_large(x: &Discount) -> bool {");
        sales.ShouldContain("is_large(&d)");
        return Snapshot.Match(TestSupport.Render(files), "Snapshots");
    }

    [Fact]
    public void Specifications_accept_and_reject_at_runtime()
    {
        RunOrSkip(Emit(SpecModel),
            """
            use koine_domain::sales::*;

            #[test]
            fn specs_decide() {
                let free = Discount::new(100).unwrap();
                let mid = Discount::new(60).unwrap();
                let small = Discount::new(10).unwrap();
                assert!(is_free(&free));
                assert!(!is_free(&mid));
                assert!(is_large(&mid));
                assert!(!is_large(&small));
                // `is_large` excludes a free discount: the bare `IsFree` reference composed correctly.
                assert!(!is_large(&free));
                // Used through a service: a spec call on a parameter and on a lambda parameter.
                let routing = Routing;
                assert!(routing.is_priority(mid.clone()));
                assert!(!routing.is_priority(small.clone()));
                assert!(routing.any_free(vec![small, free]));
                assert!(!routing.any_free(vec![mid]));
            }
            """);
    }

    // ---- #2155 domain services ----

    private const string ServiceModel = """
        context Pricing {
          service DiscountService {
            operation rate(total: Int): Int = total * 2
          }

          service Calc {
            operation run(a: Int): Int
            operation twice(a: Int): Int = a + a
          }
        }
        """;

    [Fact]
    public Task Services_emit_a_unit_struct_for_pure_operations_and_a_trait_for_seams()
    {
        var files = Emit(ServiceModel);
        var pricing = Module(files, "pricing");
        pricing.ShouldContain("pub struct DiscountService;");
        pricing.ShouldContain("pub fn rate(&self, total: i64) -> i64 {");
        pricing.ShouldContain("pub trait Calc {");
        pricing.ShouldContain("fn run(&self, a: i64) -> i64;");
        pricing.ShouldContain("fn twice(&self, a: i64) -> i64 {");
        return Snapshot.Match(TestSupport.Render(files), "Snapshots");
    }

    [Fact]
    public void Domain_service_struct_and_seam_trait_behave_at_runtime()
    {
        RunOrSkip(Emit(ServiceModel),
            """
            use koine_domain::pricing::*;

            struct Triple;
            impl Calc for Triple {
                fn run(&self, a: i64) -> i64 { a * 3 }
            }

            #[test]
            fn services_work() {
                assert_eq!(DiscountService.rate(21), 42);
                // The seam is implemented by hand; the pure operation is a default method.
                assert_eq!(Triple.run(4), 12);
                assert_eq!(Triple.twice(4), 8);
            }
            """);
    }

    [Fact]
    public void A_service_operation_with_an_optional_return_wraps_a_present_value()
    {
        var files = Emit("""
            context C {
              service S {
                operation maybe(a: Int): Int? = a
              }
            }
            """);
        Module(files, "c").ShouldContain("Some(a)");
        var r = TestSupport.CompileRust(files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }
}
