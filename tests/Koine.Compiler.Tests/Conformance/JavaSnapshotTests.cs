using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Snapshot + <c>javac</c> coverage for the Java backend (issue #858), the Java analogue of
/// <see cref="RustSnapshotTests"/>. Each fixture is snapshot-tested (the diff is the review of the
/// generated Java) AND compiled with <see cref="TestSupport.CompileJava"/> when a JDK 17+ toolchain is
/// present — so a green build proves the emitted sources compile. The emitted code targets Java 17
/// (records, sealed types); when no JDK 17+ is present the compile is funneled through
/// <see cref="TestSupport.RequireOrSkip"/>, which reports the test as <c>Skipped</c> (not a false Passed)
/// — and a hard <c>Failed</c> in CI, where <c>KOINE_REQUIRE_CONFORMANCE</c> is set and a JDK 17+
/// installed. The snapshot tests themselves need no JDK: they lock the emitted strings and run for real
/// everywhere.
/// </summary>
public class JavaSnapshotTests
{
    private const string NoToolchainNotice =
        "No usable JDK 17+ toolchain (javac >= 17) available; javac not run.";

    /// <summary>Value objects with invariants (a <c>BigDecimal</c> guard + a regex <c>matches</c> guard) and a smart enum with associated data.</summary>
    private const string ValueObjectFixture = """
        context Billing {
          /// A monetary amount in a currency. Never negative.
          value Money {
            amount:   Decimal
            currency: Currency
            invariant amount >= 0 "a monetary amount cannot be negative"
          }

          /// Currencies with their ISO code and minor-unit count.
          enum Currency(code: String, decimals: Int) {
            EUR("EUR", 2)
            USD("USD", 2)
          }

          /// An email address, shape-validated.
          value Email {
            raw: String
            invariant raw matches /^[^@]+@[^@]+$/ "invalid email address"
          }
        }
        """;

    [Fact]
    public Task Java_value_objects_emit_expected_java()
    {
        var result = new KoineCompiler().Compile(ValueObjectFixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // The value objects are records with validating compact constructors; the failing-invariant path
        // is reachable and the Decimal guard compares via compareTo (never `>=` on BigDecimal directly).
        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.java", StringComparison.Ordinal)).Contents;
        money.ShouldContain("public record Money(java.math.BigDecimal amount, Currency currency)");
        money.ShouldContain("if (!(amount.compareTo(java.math.BigDecimal.ZERO) >= 0)) {");
        money.ShouldContain("throw new koine.runtime.DomainException(\"a monetary amount cannot be negative\");");

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    [Fact]
    public void Java_value_objects_compile()
    {
        var result = new KoineCompiler().Compile(ValueObjectFixture, new JavaEmitter());
        result.Success.ShouldBeTrue();

        var check = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(check.ToolchainAvailable, NoToolchainNotice);

        check.Ok.ShouldBeTrue(string.Join("\n", check.Errors));
    }

    /// <summary>
    /// An aggregate that exercises the entity/event/repository core: an entity with a branded identity,
    /// an optional field, and an invariant-guarded behavior that raises a domain event; the event as a
    /// record implementing the per-context sealed <c>DomainEvent</c> interface; a foreign identity
    /// materialized as a branded record; and the aggregate-root repository interface.
    /// </summary>
    private const string EntityEventFixture = """
        context Billing {
          aggregate Invoicing root Invoice {
            repository {
              operations: getById, add, update
              find byCustomer(customer: CustomerId): List<Invoice>
            }

            event InvoiceIssued {
              invoiceId: InvoiceId
              total:     Decimal
            }

            enum InvoiceStatus { Draft, Issued, Paid }

            entity Invoice identified by InvoiceId {
              total:  Decimal
              status: InvoiceStatus = Draft
              note:   String?
              command issue {
                requires status == Draft "only a draft invoice can be issued"
                status -> Issued
                emit InvoiceIssued(invoiceId: id, total: total)
              }
            }
          }
        }
        """;

    [Fact]
    public Task Java_entities_and_events_emit_expected_java()
    {
        var result = new KoineCompiler().Compile(EntityEventFixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Identity-equality entity class with an invariant-guarded behavior that records the event.
        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain("public final class Invoice implements koine.runtime.AggregateRoot<InvoiceId> {");
        invoice.ShouldContain("public void issue() {");
        invoice.ShouldContain("this.domainEvents.add(new InvoiceIssued(this.id, this.total));");

        // The event is a record implementing the sealed DomainEvent, whose `permits` names it.
        var domainEvent = result.Files.Single(f => f.RelativePath.EndsWith("DomainEvent.java", StringComparison.Ordinal)).Contents;
        domainEvent.ShouldContain("public sealed interface DomainEvent permits InvoiceIssued {}");

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    [Fact]
    public void Java_entities_and_events_compile()
    {
        var result = new KoineCompiler().Compile(EntityEventFixture, new JavaEmitter());
        result.Success.ShouldBeTrue();

        var check = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(check.ToolchainAvailable, NoToolchainNotice);

        check.Ok.ShouldBeTrue(string.Join("\n", check.Errors));
    }

    /// <summary>
    /// Phase 2 (issue #1090, Task 1) — the application/CQRS layer: a <c>service</c> with use cases, a
    /// <c>readmodel</c> with direct and derived fields (so the projection has real behavior), and a
    /// <c>query</c>. The snapshot is the review of the emitted application interface, the read-model
    /// record + its static <c>from</c> projection, and the query record + its <c>QueryHandler</c> seam.
    /// Shares <see cref="JavaCqrsTests.Fixture"/> so the string assertions there and this reviewed
    /// snapshot can never drift apart.
    /// </summary>
    [Fact]
    public Task Java_cqrs_fixture_emits_expected_java()
    {
        var result = new KoineCompiler().Compile(JavaCqrsTests.Fixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    /// <summary>
    /// The CQRS emit must be real Java: the record + static projection, the
    /// <c>CompletableFuture</c>-returning service boundary, and the <c>QueryHandler</c> specialization all
    /// have to type-check against a real <c>javac --release 17</c> — a string/snapshot assertion alone
    /// cannot see, say, a generic argument left as an unboxable primitive.
    /// </summary>
    [Fact]
    public void Java_cqrs_fixture_compiles()
    {
        var result = new KoineCompiler().Compile(JavaCqrsTests.Fixture, new JavaEmitter());
        result.Success.ShouldBeTrue();

        var check = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(check.ToolchainAvailable, NoToolchainNotice);

        check.Ok.ShouldBeTrue(string.Join("\n", check.Errors));
    }

    /// <summary>
    /// Phase 2 (issue #1090, Task 2) — a cross-aggregate <c>policy</c>: the reviewed snapshot locks the
    /// emitted <c>&lt;Name&gt;Policy</c> reactor interface and, crucially, the reaction sketch that
    /// translates the triggering event's fields into the target command's named arguments.
    /// </summary>
    [Fact]
    public Task Java_policy_fixture_emits_expected_java()
    {
        var result = new KoineCompiler().Compile(JavaPoliciesTests.Fixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    /// <summary>
    /// The policy emit must be real Java — in particular the Javadoc sketch, which interpolates a
    /// translated expression and so is the one place an emitted comment could be malformed enough to
    /// break the parse.
    /// </summary>
    [Fact]
    public void Java_policy_fixture_compiles()
    {
        var result = new KoineCompiler().Compile(JavaPoliciesTests.Fixture, new JavaEmitter());
        result.Success.ShouldBeTrue();

        var check = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(check.ToolchainAvailable, NoToolchainNotice);

        check.Ok.ShouldBeTrue(string.Join("\n", check.Errors));
    }

    /// <summary>
    /// Phase 2 (issue #1090, Task 3) — an entity <c>states</c> machine: the reviewed snapshot locks the
    /// reachability guard preceding each governed transition (a multi-source target, a <c>when</c>-guarded
    /// rule, and the single-source guard suppressed because a <c>requires</c> already states it).
    /// </summary>
    [Fact]
    public Task Java_state_machine_fixture_emits_expected_java()
    {
        var result = new KoineCompiler().Compile(JavaBehaviorsTests.Fixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    /// <summary>
    /// The reachability guards must be real Java: a <c>when</c> guard is a translated boolean expression
    /// spliced into an <c>if</c>, which is exactly the kind of shape a string assertion can accept and
    /// <c>javac</c> reject (an unboxed <c>Optional</c>, a missing paren, a non-boolean operand).
    /// </summary>
    [Fact]
    public void Java_state_machine_fixture_compiles()
    {
        var result = new KoineCompiler().Compile(JavaBehaviorsTests.Fixture, new JavaEmitter());
        result.Success.ShouldBeTrue();

        var check = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(check.ToolchainAvailable, NoToolchainNotice);

        check.Ok.ShouldBeTrue(string.Join("\n", check.Errors));
    }

    /// <summary>
    /// Phase 2 (issue #1090, Task 4) — an <c>anti-corruption-layer</c> context-map relation: the reviewed
    /// snapshot locks the translator interface emitted into the downstream package, including the
    /// package-qualified upstream parameter types.
    /// </summary>
    [Fact]
    public Task Java_acl_fixture_emits_expected_java()
    {
        var result = new KoineCompiler().Compile(JavaAclTests.Fixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    /// <summary>
    /// The ACL translator is where cross-package references are unavoidable — the downstream package
    /// names an upstream type — so <c>javac</c> is the only check that proves the qualification is right;
    /// a bare simple name would read fine in a string assertion and fail to resolve for real.
    /// </summary>
    [Fact]
    public void Java_acl_fixture_compiles()
    {
        var result = new KoineCompiler().Compile(JavaAclTests.Fixture, new JavaEmitter());
        result.Success.ShouldBeTrue();

        var check = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(check.ToolchainAvailable, NoToolchainNotice);

        check.Ok.ShouldBeTrue(string.Join("\n", check.Errors));
    }

    /// <summary>
    /// Phase 2 (issue #1090, Task 5) — the full wiring slice under <c>--layers infrastructure</c>: the
    /// reviewed snapshot locks the in-memory repository (its finders included), the outbox dispatcher, the
    /// subscriber delivery seam, and the shared infrastructure runtime types.
    /// </summary>
    [Fact]
    public Task Java_infrastructure_fixture_emits_expected_java()
    {
        var result = new KoineCompiler().Compile(
            JavaInfrastructureTests.Fixture,
            new JavaEmitterProvider().Create(EmitterOptions.Empty with { Layers = "domain,infrastructure" }));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    /// <summary>
    /// The infrastructure layer is the one Phase-2 slice with real implementation bodies — generics,
    /// <c>@Override</c>s that must actually match the contract, a method reference, and stream pipelines —
    /// so <c>javac</c> is doing genuine work here, not just parsing.
    /// </summary>
    [Fact]
    public void Java_infrastructure_fixture_compiles()
    {
        var result = new KoineCompiler().Compile(
            JavaInfrastructureTests.Fixture,
            new JavaEmitterProvider().Create(EmitterOptions.Empty with { Layers = "domain,infrastructure" }));
        result.Success.ShouldBeTrue();

        var check = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(check.ToolchainAvailable, NoToolchainNotice);

        check.Ok.ShouldBeTrue(string.Join("\n", check.Errors));
    }

    /// <summary>#2184/#2156: <c>distinctBy</c> used to lower to <c>/* unsupported call */ false</c>, so the invariant ALWAYS rejected.</summary>
    private const string DistinctByFixture = """
        context Shop {
          value Line {
            pizza: String
          }
          value Order {
            lines: List<Line>
            invariant lines.distinctBy(l => l.pizza) "no duplicate pizzas in an order"
          }
        }
        """;

    [Fact]
    public Task Java_distinctBy_emits_expected_java()
    {
        var result = new KoineCompiler().Compile(DistinctByFixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    /// <summary>#2178: a quantity's additive operators check the unit; the shared <c>Range</c> rejects <c>start &gt; end</c>.</summary>
    private const string QuantityRangeFixture = """
        context Shop {
          enum MassUnit { Gram, Kilogram }
          quantity Weight {
            amount: Decimal
            unit:   MassUnit
          }
          value Parcel {
            a: Weight
            b: Weight
            total: Weight = a + b
            span: Range<Int>
          }
        }
        """;

    [Fact]
    public Task Java_quantity_unit_check_and_range_guard_emit_expected_java()
    {
        var result = new KoineCompiler().Compile(QuantityRangeFixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    /// <summary>#2185: a <c>@deprecated</c> type and member carry the Java <c>@Deprecated</c> annotation and a Javadoc tag.</summary>
    private const string DeprecatedFixture = """
        context Shop {
          @deprecated("use Money") value OldMoney {
            amount: Decimal
            @deprecated("use amount") legacyAmount: Decimal
          }
          @deprecated("use Opened") event Closed { order: String }
        }
        """;

    [Fact]
    public Task Java_deprecated_emits_expected_java()
    {
        var result = new KoineCompiler().Compile(DeprecatedFixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    /// <summary>#2181: an entity that records domain and integration events can forget them again.</summary>
    private const string ClearEventsFixture = """
        context Shop {
          publishes OrderPlaced
          integration event OrderPlaced { at: Instant }
          aggregate Ordering root Order {
            event Opened { order: OrderId }
            entity Order identified by OrderId {
              customer: String
              command place {
                publish OrderPlaced(at: now)
              }
              create open(customer: String) {
                emit Opened(order: id)
              }
            }
          }
        }
        """;

    [Fact]
    public Task Java_clear_domain_events_emit_expected_java()
    {
        var result = new KoineCompiler().Compile(ClearEventsFixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    [Fact]
    public Task Java_aggregate_root_marker_emit_expected_java()
    {
        // #2179: the aggregate's root entity implements the runtime AggregateRoot<ID> marker.
        var result = new KoineCompiler().Compile(EntityEventFixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain("public final class Invoice implements koine.runtime.AggregateRoot<InvoiceId> {");

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    [Fact]
    public Task Java_integration_event_marker_emit_expected_java()
    {
        // #2187: an integration event implements koine.runtime.IntegrationEvent, not the sealed DomainEvent.
        var result = new KoineCompiler().Compile(ClearEventsFixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var placed = result.Files.Single(f => f.RelativePath.EndsWith("OrderPlaced.java", StringComparison.Ordinal)).Contents;
        placed.ShouldContain("implements koine.runtime.IntegrationEvent");
        var domainEvent = result.Files.Single(f => f.RelativePath.EndsWith("DomainEvent.java", StringComparison.Ordinal)).Contents;
        domainEvent.ShouldNotContain("OrderPlaced");

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    [Fact]
    public Task Java_factory_only_construction_emit_expected_java()
    {
        // #2182: an entity with a `create` factory has a private all-args constructor.
        var result = new KoineCompiler().Compile(ClearEventsFixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var order = result.Files.Single(f => f.RelativePath.EndsWith("Order.java", StringComparison.Ordinal)).Contents;
        order.ShouldContain("    private Order(OrderId id, String customer) {");
        order.ShouldContain("public static Order open(String customer)");

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    [Fact]
    public Task Java_unit_of_work_contract_emit_expected_java()
    {
        // #2186: a domain-level `<Context>UnitOfWork` interface, implemented by the infrastructure `UnitOfWork`.
        var result = new KoineCompiler().Compile(
            ClearEventsFixture,
            new JavaEmitterProvider().Create(EmitterOptions.Empty with { Layers = "domain,infrastructure" }));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var contract = result.Files.Single(f => f.RelativePath.EndsWith("shop/ShopUnitOfWork.java", StringComparison.Ordinal)).Contents;
        contract.ShouldContain("OrderRepository orders();");
        contract.ShouldContain("void enqueue(Object integrationEvent);");
        var impl = result.Files.Single(f => f.RelativePath.EndsWith("shop/UnitOfWork.java", StringComparison.Ordinal)).Contents;
        impl.ShouldContain("public final class UnitOfWork implements ShopUnitOfWork {");

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    /// <summary>#2190: a shared-kernel enum and value object emit once into a dedicated kernel package.</summary>
    private const string SharedKernelFixture = """
        context Sales {
          enum Currency { EUR, USD }
          value Money { amount: Decimal  currency: Currency }
          value Price { total: Money }
        }
        context Shipping {
          enum Currency { EUR, USD }
          value Money { amount: Decimal  currency: Currency }
          value Tariff { cost: Money  c: Currency }
        }
        contextmap { Sales <-> Shipping : shared-kernel { Currency, Money } }
        """;

    [Fact]
    public Task Java_shared_kernel_package_emit_expected_java()
    {
        var result = new KoineCompiler().Compile(SharedKernelFixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        result.Files.ShouldContain(f => f.RelativePath == "koine/generated/sales__shipping/kernel/Currency.java");
        result.Files.ShouldContain(f => f.RelativePath == "koine/generated/sales__shipping/kernel/Money.java");
        result.Files.Count(f => f.RelativePath.EndsWith("/Currency.java", StringComparison.Ordinal)).ShouldBe(1);

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    private const string VersionedFixture = """
        context Lending {
          aggregate Lending root Loan versioned {
            repository { operations: getById, add, update }
            entity Loan identified by LoanId {
              title: String
            }
          }
        }
        """;

    [Fact]
    public Task Java_versioned_aggregate_emit_expected_java()
    {
        var result = new KoineCompiler().Compile(VersionedFixture, new JavaEmitterProvider().Create(EmitterOptions.Empty with { Layers = "domain,infrastructure" }));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var loan = result.Files.Single(f => f.RelativePath.EndsWith("/Loan.java", StringComparison.Ordinal)).Contents;
        loan.ShouldContain("public long version()");

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    private const string SpecFixture = """
        context Shop {
          value Discount {
            total: Decimal
            discounted: Decimal
          }
          spec IsFree on Discount = discounted == 0
          spec IsBigFree on Discount = IsFree && total > 100
          value Order {
            discount: Discount
            invariant discount.IsFree() || discount.discounted > 0 "inconsistent"
          }
        }
        """;

    [Fact]
    public Task Java_specifications_emit_expected_java()
    {
        var result = new KoineCompiler().Compile(SpecFixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var specs = result.Files.Single(f => f.RelativePath.EndsWith("ShopSpecifications.java", StringComparison.Ordinal)).Contents;
        specs.ShouldContain("public static boolean isFree(Discount target)");

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    [Fact]
    public Task Java_regex_timeout_configured_emit_expected_java()
    {
        var result = new KoineCompiler().Compile(
            ValueObjectFixture,
            new JavaEmitterProvider().Create(EmitterOptions.Empty with { RegexMatchTimeoutMs = 250 }));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var regex = result.Files.Single(f => f.RelativePath.EndsWith("KoineRegex.java", StringComparison.Ordinal)).Contents;
        regex.ShouldContain("DEFAULT_TIMEOUT_MS = 250L");
        result.Files.Single(f => f.RelativePath.EndsWith("Email.java", StringComparison.Ordinal)).Contents
            .ShouldContain("koine.runtime.KoineRegex.matches(");

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    [Fact]
    public void Java_model_without_matches_emits_no_regex_runtime()
    {
        var result = new KoineCompiler().Compile(VersionedFixture, new JavaEmitter());
        result.Files.ShouldNotContain(f => f.RelativePath.EndsWith("KoineRegex.java", StringComparison.Ordinal));
    }
}
