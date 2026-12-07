using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Conformance harness for the Java backend (issue #858, Task 8). It exercises the
/// <see cref="TestSupport.CompileJava"/> plumbing — write the emitted <c>.java</c> tree and run
/// <c>javac --release 17</c> — proving a representative model emits Java that a real compiler accepts,
/// and that the harness genuinely type-checks (a corrupted file is rejected). The emitted code targets
/// Java 17 (records, sealed types), so when no JDK 17+ <c>javac</c> is present the compile is funneled
/// through <see cref="TestSupport.RequireOrSkip"/>, which reports the test as <c>Skipped</c> (not a false
/// Passed) — keeping <c>dotnet test</c> green without a modern JDK while surfacing the gap. It NEVER
/// silently passes a real error: a real error is only assertable when <c>javac</c> is usable, and then it
/// IS asserted. CI sets <c>KOINE_REQUIRE_CONFORMANCE</c> and installs a JDK 17+, so a missing/old
/// toolchain there is a hard <c>Failed</c> rather than a silent skip.
/// </summary>
public class JavaConformanceTests
{
    private const string NoToolchainNotice =
        "No usable JDK 17+ toolchain (javac >= 17) available; javac not run. " +
        "Install a JDK 17+ (or set KOINE_JAVAC to a javac >= 17) — CI runs this for real.";

    /// <summary>
    /// A representative bounded context that exercises the whole Phase-1 tactical core: value objects
    /// with invariants (records + validating compact constructors, a <c>BigDecimal</c> <c>compareTo</c>
    /// guard and a regex <c>matches</c> guard), a smart enum carrying associated data, an entity with a
    /// branded identity, an optional field, and an invariant-guarded behavior that raises an event, a
    /// domain event (a record implementing the sealed <c>DomainEvent</c> interface), a foreign identity,
    /// and an aggregate-root repository interface.
    /// </summary>
    private const string BillingFixture = """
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

          aggregate Invoicing root Invoice {
            repository {
              operations: getById, add, update
              find byCustomer(customer: CustomerId): List<Invoice>
            }

            event InvoiceIssued {
              invoiceId: InvoiceId
              total:     Money
            }

            enum InvoiceStatus { Draft, Issued, Paid }

            entity Invoice identified by InvoiceId {
              total:  Money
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

    /// <summary>
    /// A two-context model exercising the three javac-17 gaps closed after the initial Java backend
    /// landed (verification against a real JDK 17): (1) a <b>cross-context type reference</b> — <c>Sales</c>
    /// references <c>Catalog</c>'s <c>Currency</c> enum and <c>Topping</c> value object, which must emit
    /// package-qualified (<c>koine.generated.catalog.…</c>) since they live in another package; (2) a
    /// <c>Range&lt;Instant&gt;</c> field, which must resolve to the emitted <c>koine.runtime.Range</c>; and
    /// (3) <b>value-object arithmetic</b> — <c>unitPrice * quantity</c> (a <c>value-object * scalar</c>) and
    /// <c>lines.sum(l =&gt; l.subtotal)</c> (a <c>sum</c> fold over a value object), which must lower to the
    /// demand-generated <c>times</c>/<c>plus</c> methods (Java reference types carry no operators).
    /// </summary>
    private const string CrossContextArithmeticFixture = """
        contextmap {
          Catalog -> Sales : conformist
        }

        context Catalog {
          /// A pizza topping — owned by Catalog, referenced cross-context by Sales.
          value Topping {
            name: String
          }

          /// A currency — owned by Catalog, referenced cross-context by Sales.
          enum Currency { EUR, USD }
        }

        context Sales {
          import Catalog.{ Topping, Currency }

          /// A monetary amount. `Currency` is owned by Catalog (a cross-context reference).
          value Money {
            amount:   Decimal
            currency: Currency
          }

          /// One order line: value-object arithmetic (`unitPrice * quantity`) and a
          /// cross-context `Topping` collection.
          value OrderLine {
            quantity:  Int
            unitPrice: Money
            toppings:  List<Topping>
            subtotal:  Money = unitPrice * quantity
          }

          /// A basket: a `sum` fold over a value object and a `Range<Instant>` field.
          value Basket {
            lines:  List<OrderLine>
            window: Range<Instant>
            total:  Money = lines.sum(l => l.subtotal)
          }
        }
        """;

    /// <summary>
    /// The regression coverage for the three javac-17 gaps: a cross-context (package-qualified) type
    /// reference, a <c>Range&lt;T&gt;</c> field, and value-object arithmetic (<c>vo * scalar</c> plus a
    /// <c>sum</c> of a value object) must all emit Java that <c>javac --release 17</c> accepts (skipped if
    /// no JDK 17+). Before the fix each of these was a hard <c>javac</c> error.
    /// </summary>
    [Fact]
    public void Harness_accepts_cross_context_arithmetic_and_range()
    {
        var result = new KoineCompiler().Compile(CrossContextArithmeticFixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // The three fixed shapes, asserted directly (independent of whether a JDK is present).
        var money = result.Files.Single(f => f.RelativePath.EndsWith("sales/Money.java", StringComparison.Ordinal)).Contents;
        money.ShouldContain("koine.generated.catalog.Currency currency"); // (1) cross-context qualification
        money.ShouldContain("public Money times(long factor)");           // (3) demand-driven scalar op
        money.ShouldContain("public Money plus(Money other)");            // (3) demand-driven additive op

        var basket = result.Files.Single(f => f.RelativePath.EndsWith("Basket.java", StringComparison.Ordinal)).Contents;
        basket.ShouldContain("koine.runtime.Range<java.time.Instant> window"); // (2) Range<T> field
        basket.ShouldContain(".reduce(Money::plus)");                          // (3) sum folds with plus

        var orderLine = result.Files.Single(f => f.RelativePath.EndsWith("OrderLine.java", StringComparison.Ordinal)).Contents;
        orderLine.ShouldContain("this.unitPrice().times(this.quantity())");     // (3) vo * scalar lowering
        orderLine.ShouldContain("java.util.List<koine.generated.catalog.Topping>"); // (1) cross-context element

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// A regression fixture for the ordinary-model javac-17 bugs the billing/pizzeria templates don't hit,
    /// each of which produced INVALID or semantically-WRONG Java before the fix:
    /// <list type="bullet">
    ///   <item>plain Decimal <c>/</c> lowered to a bare <c>BigDecimal.divide(x)</c> — a runtime
    ///   <c>ArithmeticException</c> on a non-terminating quotient; now carries
    ///   <c>MathContext.DECIMAL128</c>;</item>
    ///   <item>a negated Decimal literal emitted the ill-typed <c>-new BigDecimal("…")</c> (no unary
    ///   <c>-</c> on <c>BigDecimal</c>) — as an invariant bound, an enum associated value, and an entity
    ///   member default; now folds the sign into the literal string;</item>
    ///   <item>a domain member named <c>count</c> read via member access emitted <c>.size()</c>, a method
    ///   the record lacks; now reads its accessor;</item>
    ///   <item>a Decimal comparison against an int literal above <c>Integer.MAX_VALUE</c> emitted
    ///   <c>valueOf(5000000000)</c> — "integer number too large"; now suffixes <c>L</c>;</item>
    ///   <item>record components named after the record-illegal <c>Object</c> methods (<c>notify</c>,
    ///   <c>wait</c>, <c>hashCode</c>, <c>toString</c>, …) were emitted verbatim — "illegal record
    ///   component name"; now escaped;</item>
    ///   <item>equality on two optional primitives used a raw reference <c>==</c> on two <c>Optional</c>s
    ///   (wrong); now routes through <c>Objects.equals</c>.</item>
    /// </list>
    /// </summary>
    private const string RegressionFixture = """
        context Regression {
          /// Decimal division (MathContext) and a Decimal comparison against a large int literal.
          value Ratio {
            numerator:   Decimal
            denominator: Decimal
            quotient:    Decimal = numerator / denominator
            invariant numerator <= 5000000000 "numerator cap exceeded"
          }

          /// A negated Decimal literal as an invariant bound.
          value Temperature {
            celsius: Decimal
            invariant celsius >= -273.15 "below absolute zero"
          }

          /// A negated Decimal literal as an enum associated value.
          enum Adjustment(delta: Decimal) {
            REFUND(-5.00)
            FEE(5.00)
          }

          /// A domain member named `count` read via member access must resolve to its accessor, not `.size()`.
          value Segment {
            count: Int
            invariant count >= 0 "a segment count cannot be negative"
          }

          value SegmentPair {
            first:  Segment
            second: Segment
            total:  Int = first.count + second.count
          }

          /// Record components named after the record-illegal Object methods must be escaped.
          value Reserved {
            notify:   Bool
            wait:     Int
            hashCode: Int
            toString: String
          }

          /// Equality on two optional primitives must route through Objects.equals, not a raw ==.
          value OptionalMatch {
            left:    Int?
            right:   Int?
            matched: Bool = left == right
          }

          /// A negated Decimal literal as an entity member default.
          entity Account identified by AccountId {
            balance:     Decimal
            creditLimit: Decimal = -100.00
          }
        }
        """;

    /// <summary>
    /// The regression coverage for the ordinary-model javac-17 bugs (Decimal division, negated Decimal
    /// literals, a domain member named <c>count</c>, a large int literal in a Decimal comparison, a
    /// <c>notify</c>/<c>wait</c> record component, and an optional-primitive equality): all must emit Java
    /// that <c>javac --release 17</c> accepts (skipped if no JDK 17+). Before the fixes each was a hard
    /// <c>javac</c> error (or, for Decimal division, a latent runtime throw).
    /// </summary>
    [Fact]
    public void Harness_accepts_ordinary_model_javac_17_regressions()
    {
        var result = new KoineCompiler().Compile(RegressionFixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // The fixed shapes, asserted directly (independent of whether a JDK is present).
        var ratio = result.Files.Single(f => f.RelativePath.EndsWith("Ratio.java", StringComparison.Ordinal)).Contents;
        ratio.ShouldContain(".divide(this.denominator(), java.math.MathContext.DECIMAL128)"); // Decimal `/`
        ratio.ShouldContain("java.math.BigDecimal.valueOf(5000000000L)");                     // large int literal

        var temperature = result.Files.Single(f => f.RelativePath.EndsWith("Temperature.java", StringComparison.Ordinal)).Contents;
        temperature.ShouldContain("new java.math.BigDecimal(\"-273.15\")");                    // negated literal (invariant)

        var adjustment = result.Files.Single(f => f.RelativePath.EndsWith("Adjustment.java", StringComparison.Ordinal)).Contents;
        adjustment.ShouldContain("REFUND(new java.math.BigDecimal(\"-5.00\"))");               // negated literal (enum)

        var account = result.Files.Single(f => f.RelativePath.EndsWith("Account.java", StringComparison.Ordinal)).Contents;
        account.ShouldContain("this.creditLimit = new java.math.BigDecimal(\"-100.00\")");     // negated literal (entity default)

        var pair = result.Files.Single(f => f.RelativePath.EndsWith("SegmentPair.java", StringComparison.Ordinal)).Contents;
        pair.ShouldContain("this.first().count() + this.second().count()");                    // member-op shadowed by a real field

        var reserved = result.Files.Single(f => f.RelativePath.EndsWith("Reserved.java", StringComparison.Ordinal)).Contents;
        reserved.ShouldContain("boolean notify_, long wait_, long hashCode_, String toString_"); // record-illegal names escaped

        var optionalMatch = result.Files.Single(f => f.RelativePath.EndsWith("OptionalMatch.java", StringComparison.Ordinal)).Contents;
        optionalMatch.ShouldContain("java.util.Objects.equals(this.left(), this.right())");    // optional == optional

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>A representative model must emit Java that <c>javac --release 17</c> accepts (skipped if no JDK 17+).</summary>
    [Fact]
    public void Harness_accepts_well_formed_java()
    {
        var result = new KoineCompiler().Compile(BillingFixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1289 cross-target audit: <c>JavaExpressionTranslator.TryWriteValueObjectArithmetic</c> lowers
    /// a value-object scalar <c>*</c>/<c>/</c> to <c>.times</c>/<c>.dividedBy</c> based on the operand's
    /// FULL inferred type (<c>_resolver.Infer</c>), so it already recognized a compound (conditional)
    /// operand as a value object — but the demand-generation walker (the shared
    /// <c>OperatorNeedsAnalyzer.ScalarOpWalker</c>, fixed by #1289's Task 1) only recognized a bare
    /// identifier/literal, so the <c>.times</c> method it called was never actually generated for a
    /// conditional operand — a compile-time "cannot find symbol" analogous to Rust's <c>cargo check</c>
    /// E0369. Fixed for free by the shared analyzer fix; this pins the regression on the Java side too.
    /// </summary>
    [Fact]
    public void Plain_value_object_scalar_multiply_with_conditional_operand_emits_compiling_java()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "  }\n" +
            "  value Bag {\n" +
            "    a: Money\n" +
            "    b: Money\n" +
            "    flag: Bool\n" +
            "    scaledConditional: Money = (if flag then a else b) * 2\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no JDK required): the demand-generated method the call site relies on.
        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.java", StringComparison.Ordinal)).Contents;
        money.ShouldContain("public Money times(long factor)");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1344: a <c>ConditionalExpr</c> derived-member body whose branches disagree ONLY in numeric
    /// type (a non-optional <c>Int</c> branch against a <c>Decimal</c> sibling) must widen the <c>Int</c>
    /// branch to <c>BigDecimal.valueOf(...)</c> so both ternary arms share a type — Java's <c>?:</c>
    /// (unlike C#'s implicit numeric conversions) rejects a bare <c>long</c>/<c>BigDecimal</c> mismatch
    /// with "incompatible types". Before the fix this emitted an unreconciled
    /// <c>flag ? this.amount() : this.amountDecimal()</c> that does not compile.
    /// </summary>
    [Fact]
    public void Conditional_branch_numeric_widen_emits_compiling_java()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Int\n" +
            "    amountDecimal: Decimal\n" +
            "    total: Decimal = if amount > 0 then amount else amountDecimal\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.java", StringComparison.Ordinal)).Contents;
        money.ShouldContain("java.math.BigDecimal.valueOf(");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1344: a <c>ConditionalExpr</c> derived-member body whose branches disagree ONLY in
    /// optionality (a non-optional branch against an optional sibling of the SAME underlying type) must
    /// render both ternary arms in the same Java type — the non-optional branch <c>Optional.of(...)</c>-
    /// wrapped to match its optional sibling — or <c>javac</c> rejects the mismatch between a bare
    /// <c>long</c> and <c>Optional&lt;Long&gt;</c>.
    /// </summary>
    [Fact]
    public void Conditional_branch_optionality_mismatch_emits_compiling_java()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Int\n" +
            "    bonus: Int?\n" +
            "    total: Int? = if amount > 0 then amount else bonus\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.java", StringComparison.Ordinal)).Contents;
        money.ShouldContain("java.util.Optional.of(");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1344 (the issue's exact repro): a <c>ConditionalExpr</c> derived-member body whose branches
    /// disagree in BOTH numeric type and optionality at once — a non-optional <c>Decimal</c> branch
    /// against an optional <c>Int</c> sibling — must <c>Optional.of(...)</c>-wrap the <c>Decimal</c> branch
    /// and <c>.map(java.math.BigDecimal::valueOf)</c> the optional <c>Int</c> branch so both ternary arms
    /// are <c>Optional&lt;BigDecimal&gt;</c>. Before the fix Java rendered a bare
    /// <c>cond ? this.decimalAmount() : this.intBonus()</c> — a <c>BigDecimal</c> against an
    /// <c>Optional&lt;Long&gt;</c> — which <c>javac</c> rejects outright.
    /// </summary>
    [Fact]
    public void Conditional_branch_with_optional_int_widen_emits_compiling_java()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    decimalAmount: Decimal\n" +
            "    intBonus: Int?\n" +
            "    total: Decimal? = if decimalAmount > 0 then decimalAmount else intBonus\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.java", StringComparison.Ordinal)).Contents;
        money.ShouldContain("java.util.Optional.of(");
        money.ShouldContain(".map(java.math.BigDecimal::valueOf)");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1344: the <c>needsWiden</c>/<c>needsSomeWrap</c> COMPOSITION — a non-optional <c>Int</c>
    /// branch against an optional <c>Decimal?</c> sibling must both widen AND wrap
    /// (<c>Optional.of(BigDecimal.valueOf(...))</c>, widen inside so the value is a <c>BigDecimal</c>
    /// before it becomes an <c>Optional&lt;BigDecimal&gt;</c>), distinct from either transformation alone.
    /// Mirrors the Rust <c>Cash</c> fixture in
    /// <c>RustConformanceTests.Conditional_branch_optionality_mismatch_emits_compiling_rust</c>.
    /// </summary>
    [Fact]
    public void Conditional_branch_numeric_widen_composes_with_optional_wrap_emits_compiling_java()
    {
        const string src =
            "context Shop {\n" +
            "  value Cash {\n" +
            "    amount: Int\n" +
            "    bonusAmount: Decimal?\n" +
            "    total: Decimal? = if amount > 0 then amount else bonusAmount\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var cash = result.Files.Single(f => f.RelativePath.EndsWith("Cash.java", StringComparison.Ordinal)).Contents;
        cash.ShouldContain("java.util.Optional.of(java.math.BigDecimal.valueOf(");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1344: a nested <c>ConditionalExpr</c> used as one branch of an outer conditional must itself
    /// reconcile its own two arms BEFORE the outer branch is emitted, so the inner ternary's inferred
    /// (joined, #975) type lines up with the outer sibling's type. Here the inner <c>if</c> widens
    /// <c>amount</c> (<c>Int</c>) against <c>bonus</c> (<c>Decimal</c>) to <c>Decimal</c>, which then
    /// already matches the outer <c>else</c> branch <c>fallback: Decimal</c> with no further outer-level
    /// wrapping needed.
    /// </summary>
    [Fact]
    public void Conditional_branch_with_nested_conditional_emits_compiling_java()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Int\n" +
            "    bonus: Decimal\n" +
            "    fallback: Decimal\n" +
            "    total: Decimal = if amount > 0 then (if amount > 10 then amount else bonus) else fallback\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.java", StringComparison.Ordinal)).Contents;
        money.ShouldContain("java.math.BigDecimal.valueOf(");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1479 — <c>BuildFactoryCtorArgs</c>'s <c>required</c> loop's explicit-init branch never
    /// <c>Optional.of(...)</c>-wraps a value for a member whose declared type is optional but has no
    /// member-level default (e.g. <c>total: Decimal?</c>), even though that identical member shape is
    /// already handled correctly by this same loop's <c>unset</c> branch three lines below
    /// (<c>m.Type.IsOptional</c> → <c>"java.util.Optional.empty()"</c>). The constructor signature
    /// correctly declares the parameter <c>Optional&lt;BigDecimal&gt;</c> (an optional-declared,
    /// default-less member still needs <c>Optional&lt;T&gt;</c> since it can be legitimately unset), but
    /// the explicit-init branch passed the bare, un-wrapped value — a real <c>javac</c> "incompatible
    /// types" error. Mirrors the Rust fix for the identical bug shape (#1452/PR #1464).
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_an_optional_declared_required_member_is_optional_of_wrapped()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal?\n" +
            "\n" +
            "    create make() {\n" +
            "      total -> 5.0\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no JDK required): the optional-declared required member's explicit init must
        // be Optional.of(...)-wrapped to match the constructor's Optional<BigDecimal> parameter, not
        // passed through as the bare, un-wrapped value.
        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("new Product(id, java.util.Optional.of(new java.math.BigDecimal(\"5.0\")))");
        product.ShouldNotContain("new Product(id, new java.math.BigDecimal(\"5.0\"))");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Code-review follow-up shape to #1479 itself (mirroring the Rust precedent, #1452's own follow-up):
    /// the validator legally allows a <c>required</c>-bucket optional-declared member to be explicitly
    /// initialized from an already-<c>Optional</c>-typed source expression (e.g. a same-shaped
    /// <c>T?</c> factory parameter, <c>total -&gt; rate</c>). A naive
    /// <c>m.Type.IsOptional ? Optional.of(value) : value</c> wrap would unconditionally wrap that value,
    /// producing <c>Optional.of(rate)</c> against the constructor's <c>Optional&lt;BigDecimal&gt;</c>
    /// parameter where <c>rate</c> is itself <c>Optional&lt;BigDecimal&gt;</c> — a real <c>javac</c>
    /// "incompatible types" error (<c>Optional&lt;Optional&lt;BigDecimal&gt;&gt;</c>).
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_a_required_member_from_an_already_optional_source_does_not_double_wrap()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal?\n" +
            "\n" +
            "    create make(rate: Decimal?) {\n" +
            "      total -> rate\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no JDK required): an already-Optional-typed source value must be passed
        // through as-is, never re-wrapped in another Optional.of(...).
        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldNotContain("Optional.of(rate");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1480 — <c>BuildFactoryCtorArgs</c>'s <c>required</c> loop's auto-bound branch never
    /// <c>Optional.of(...)</c>-wraps a same-named factory parameter for a member whose declared type is
    /// optional but has no member-level default (e.g. <c>total: Decimal?</c>), when the auto-bound
    /// parameter itself is declared non-optional (e.g. <c>total: Decimal</c>). The constructor signature
    /// correctly declares the parameter <c>Optional&lt;BigDecimal&gt;</c>, but the auto-bound branch
    /// passed the bare, un-wrapped field — a real <c>javac</c> "incompatible types" error. Mirrors the
    /// Rust fix for the identical bug shape (#1467/PR #1476) and this issue's own companion explicit-init
    /// fix (#1479/PR #1518).
    /// </summary>
    [Fact]
    public void Factory_autobound_parameter_binding_to_an_optional_declared_required_member_is_optional_of_wrapped()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal?\n" +
            "\n" +
            "    create make(total: Decimal) {\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no JDK required): the auto-bound non-optional parameter must be
        // Optional.of(...)-wrapped to match the constructor's Optional<BigDecimal> parameter, not passed
        // through as the bare, un-wrapped field.
        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("new Product(id, java.util.Optional.of(total))");
        product.ShouldNotContain("new Product(id, total)");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Same-optionality regression guard: an auto-bound parameter that is itself declared optional (e.g.
    /// <c>create make(total: Decimal?)</c>) binding to an optional-declared required member of the same
    /// shape must be passed through unwrapped — it is already <c>Optional&lt;BigDecimal&gt;</c>-typed, so
    /// wrapping it again would double-wrap into <c>Optional&lt;Optional&lt;BigDecimal&gt;&gt;</c>, a real
    /// <c>javac</c> "incompatible types" error.
    /// </summary>
    [Fact]
    public void Factory_autobound_optional_parameter_binding_to_an_optional_declared_required_member_does_not_double_wrap()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal?\n" +
            "\n" +
            "    create make(total: Decimal?) {\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no JDK required): an already-Optional-typed auto-bound parameter must be
        // passed through as-is, never re-wrapped in another Optional.of(...).
        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("new Product(id, total)");
        product.ShouldNotContain("Optional.of(total)");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1519 — <c>BuildFactoryCtorArgs</c>'s <c>required</c> loop's explicit-init branch never
    /// numerically coerced the translated value against the member's declared type — unlike the Rust
    /// emitter's own <c>BuildFactoryCtorArgs</c>, which applies <c>CoerceNumericBody</c> before passing
    /// the value on (#1491). A factory that explicitly initializes a <c>Decimal</c> member from an
    /// <c>Int</c> literal emitted a bare Java <c>long</c> where a <c>BigDecimal</c> is required — a real
    /// <c>javac</c> "incompatible types" error.
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_a_decimal_member_from_an_int_literal_is_bigdecimal_coerced()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal\n" +
            "\n" +
            "    create make() {\n" +
            "      total -> 5\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no JDK required): the Int-typed initializer must be widened to BigDecimal to
        // match the constructor's BigDecimal parameter, not passed through as a bare `long` literal.
        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("new Product(id, java.math.BigDecimal.valueOf(5L))");
        product.ShouldNotContain("new Product(id, 5L)");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1519 composed with #1479: an <c>Int</c> literal explicit-initializing an optional-declared
    /// <c>Decimal?</c> member must be widened to <c>BigDecimal</c> BEFORE the <c>Optional.of(...)</c> wrap
    /// — mirroring the Rust emitter's <c>CoerceNumericBody</c>-then-<c>Some(...)</c> ordering — so the
    /// coercion composes correctly rather than emitting <c>Optional.of(5L)</c> against an
    /// <c>Optional&lt;BigDecimal&gt;</c> parameter.
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_an_optional_decimal_member_from_an_int_literal_widens_inside_the_optional_wrap()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal?\n" +
            "\n" +
            "    create make() {\n" +
            "      total -> 5\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no JDK required): widen inside, wrap outside.
        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("new Product(id, java.util.Optional.of(java.math.BigDecimal.valueOf(5L)))");
        product.ShouldNotContain("Optional.of(5L)");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Zero-change regression guard: a <c>Decimal</c>-typed value explicit-initializing a
    /// <c>Decimal</c>-declared member must be unaffected by #1519's coercion — no extra
    /// <c>BigDecimal.valueOf(...)</c> wrap added around an already-<c>BigDecimal</c> value.
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_a_decimal_member_from_a_decimal_literal_is_unaffected()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal\n" +
            "\n" +
            "    create make() {\n" +
            "      total -> 5.0\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("new Product(id, new java.math.BigDecimal(\"5.0\"))");
        product.ShouldNotContain("BigDecimal.valueOf(new java.math.BigDecimal");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Code-review follow-up to #1519 itself: an ALREADY-<c>Optional</c>-typed initializing expression
    /// (e.g. an <c>Int?</c> factory parameter) that is ALSO numerically mismatched against an
    /// optional-declared <c>Decimal?</c> member needs a <c>.map(...)</c>-based coercion — a bare
    /// <c>BigDecimal.valueOf(...)</c> wrap around an <c>Optional&lt;Long&gt;</c> value does not compile.
    /// This is the exact edge case the issue's own spec flagged (mirroring the Rust translator's
    /// <c>OptionBodyNumericCoercionMap</c>) and the initial fix missed; caught by code review before ready.
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_an_optional_decimal_member_from_an_already_optional_int_source_is_map_coerced()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal?\n" +
            "\n" +
            "    create make(discount: Int?) {\n" +
            "      total -> discount\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no JDK required): the already-Optional<Long> value must be mapped to
        // Optional<BigDecimal> via .map(...), never bare-wrapped (which would double-wrap into
        // Optional<Optional<...>>) nor left as Optional<Long> (a real javac "incompatible types" error).
        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("new Product(id, discount.map(java.math.BigDecimal::valueOf))");
        product.ShouldNotContain("new Product(id, discount)");
        product.ShouldNotContain("Optional.of(discount");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// #1520: a coalesce (<c>??</c>) whose right operand is ITSELF <c>Optional</c>-typed (here, another
    /// <c>Decimal?</c> factory parameter) must lower to <c>Optional&lt;T&gt;.or(() -&gt; ...)</c>, which
    /// keeps the result <c>Optional</c>-shaped — not the bare-value <c>Optional&lt;T&gt;.orElse(T)</c>,
    /// which requires a non-<c>Optional</c> argument and is a real <c>javac</c> "incompatible types"
    /// error when handed an <c>Optional&lt;T&gt;</c>. Matches <see cref="TypeResolver.VisitCoalesce"/>'s
    /// own <c>right.IsOptional</c> propagation, which already allows this shape.
    /// </summary>
    [Fact]
    public void Coalesce_with_an_optional_typed_fallback_operand_stays_optional_shaped()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal?\n" +
            "\n" +
            "    create make(a: Decimal?, b: Decimal?) {\n" +
            "      total -> a ?? b\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no JDK required): pins the exact defect — an Optional-typed fallback must
        // route through `.or(() -> ...)`, never the bare-value `.orElse(...)`.
        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("a.or(() -> b)");
        product.ShouldNotContain("a.orElse(b)");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Zero-change regression guard: a coalesce whose right operand is NOT optional-typed (the common,
    /// already-correct case) must keep emitting the bare-value <c>.orElse(...)</c>, unaffected by #1520's
    /// fix.
    /// </summary>
    [Fact]
    public void Coalesce_with_a_non_optional_fallback_operand_still_unwraps_via_orElse()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal\n" +
            "\n" +
            "    create make(a: Decimal?, b: Decimal) {\n" +
            "      total -> a ?? b\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("a.orElse(b)");
        product.ShouldNotContain("a.or(() -> b)");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// #1548: a coalesce whose two operands are BOTH <c>Optional</c>-typed but of DIFFERENT numeric types
    /// (<c>Int?</c> vs <c>Decimal?</c>) must reconcile that mismatch before emitting <c>.or(() -&gt; ...)</c>
    /// — #1520's fix alone picks the right method (<c>.or</c> vs <c>.orElse</c>) but leaves the two
    /// operands' element types unreconciled, which is a real <c>javac</c> "incompatible types" error:
    /// <c>Optional&lt;Long&gt;.or(Supplier&lt;? extends Optional&lt;? extends Long&gt;&gt;)</c> cannot accept
    /// a lambda returning <c>Optional&lt;BigDecimal&gt;</c>. The narrower <c>Int?</c> receiver must widen via
    /// <c>.map(BigDecimal::valueOf)</c> before <c>.or(...)</c> is called on it.
    /// </summary>
    [Fact]
    public void Coalesce_reconciles_a_numeric_type_mismatch_between_optional_operands()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal?\n" +
            "\n" +
            "    create make(a: Int?, b: Decimal?) {\n" +
            "      total -> a ?? b\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no JDK required): the narrower Int? receiver is widened inside its own Optional
        // before `.or(...)` is called, so both sides agree on Optional<BigDecimal>.
        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("a.map(java.math.BigDecimal::valueOf).or(() -> b)");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// #1548's symmetric operand order: the LEFT operand (the <c>.or(...)</c> receiver) is already the
    /// wider <c>Decimal?</c>, so it needs no widening — instead the narrower <c>Int?</c> right operand must
    /// widen INSIDE its own <c>Optional</c> (<c>.map(BigDecimal::valueOf)</c>) before it's returned from the
    /// <c>.or(() -&gt; ...)</c> lambda, since the receiver's <c>Optional&lt;BigDecimal&gt;</c> constrains the
    /// lambda's required return type.
    /// </summary>
    [Fact]
    public void Coalesce_reconciles_a_numeric_type_mismatch_symmetric_operand_order()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal?\n" +
            "\n" +
            "    create make(a: Decimal?, b: Int?) {\n" +
            "      total -> a ?? b\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("a.or(() -> b.map(java.math.BigDecimal::valueOf))");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// #1548: the same numeric-type-mismatch reconciliation must also apply on the bare-value
    /// <c>.orElse(...)</c> path (right operand NOT optional-typed), widening the narrower side with a plain
    /// (non-<c>Optional</c>) <c>BigDecimal.valueOf(...)</c>/<c>.map(...)</c> as appropriate.
    /// </summary>
    [Fact]
    public void Coalesce_reconciles_a_numeric_type_mismatch_on_the_orElse_path()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal\n" +
            "\n" +
            "    create make(a: Int?, b: Decimal) {\n" +
            "      total -> a ?? b\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("a.map(java.math.BigDecimal::valueOf).orElse(b)");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// #1548 (Task 2): the same numeric-type-mismatch reconciliation must also hold through a
    /// <c>field -&gt; a ?? b</c> STATE TRANSITION (a mutating behavior), not just a factory ctor arg —
    /// so this exercises that the fix living inside the shared <c>CoalesceExpr</c> case covers this call
    /// site for free. (At the time this test was written <c>WriteTransition</c> applied no numeric
    /// reconciliation of its own, only an <c>Optional.of(...)</c> wrap for a bare value into an optional
    /// field; #1887 has since routed it through <c>ReconcileAgainstDeclared</c> like every sibling call
    /// site. The rendering here is unaffected — <c>a ?? b</c> with <c>a: Int?</c> and <c>b: Decimal?</c>
    /// already infers <c>Decimal?</c>, so the added reconcile is a no-op on this fixture.)
    /// </summary>
    [Fact]
    public void Coalesce_numeric_reconciliation_covers_state_transitions()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal?\n" +
            "\n" +
            "    command adjust(a: Int?, b: Decimal?) {\n" +
            "      total -> a ?? b\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("a.map(java.math.BigDecimal::valueOf).or(() -> b)");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// #1548 (Task 2): the same numeric-type-mismatch reconciliation must also hold through a DERIVED
    /// (computed) member body — <c>WriteDerivedMethod</c> applies no reconciliation at all (it just returns
    /// the translated body verbatim), so this exercises that the fix living inside the shared
    /// <c>CoalesceExpr</c> case covers this call site for free too.
    /// </summary>
    [Fact]
    public void Coalesce_numeric_reconciliation_covers_derived_members()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    a: Int?\n" +
            "    b: Decimal?\n" +
            "    total: Decimal? = a ?? b\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("this.a.map(java.math.BigDecimal::valueOf).or(() -> this.b)");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// #1944: <c>WriteCoalesce</c> unconditionally treated a coalesce's LEFT operand as
    /// <c>Optional</c>-typed, but Koine's <c>??</c> is legal over any left operand. Here <c>a: Int</c> is
    /// non-optional, so Java renders it as the unboxed primitive <c>long</c> — calling <c>.or(...)</c> on it
    /// is a hard <c>javac</c> "long cannot be dereferenced" error. Since <c>a</c> can never be null, the
    /// <c>?? b</c> fallback is provably dead: the fix must collapse to bare <c>a</c> (widened to
    /// <c>BigDecimal</c> against the <c>Decimal?</c> right operand) wrapped in <c>Optional.of(...)</c> at the
    /// call site, since the declared member is optional — no <c>.or</c>/<c>.orElse</c> at all.
    /// </summary>
    [Fact]
    public void Coalesce_collapses_when_left_operand_is_never_null()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal?\n" +
            "\n" +
            "    create make(a: Int, b: Decimal?) {\n" +
            "      total -> a ?? b\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("new Product(id, java.util.Optional.of(java.math.BigDecimal.valueOf(a)))");
        product.ShouldNotContain(".or(");
        product.ShouldNotContain(".orElse(");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// #1944: the same non-optional-left collapse, but with matching non-numeric types (no widen needed) —
    /// the declared member is still optional, so the caller-side <c>InferReconcilableValueType</c> must
    /// still wrap the bare <c>a</c> in <c>Optional.of(...)</c> even though <c>WriteCoalesce</c> itself emits
    /// no <c>.or</c>/<c>.orElse</c>.
    /// </summary>
    [Fact]
    public void Coalesce_collapses_a_non_optional_left_with_no_widen_needed()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    label: String?\n" +
            "\n" +
            "    create make(a: String, b: String?) {\n" +
            "      label -> a ?? b\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("new Product(id, java.util.Optional.of(a))");
        product.ShouldNotContain(".or(");
        product.ShouldNotContain(".orElse(");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// #1944: a non-optional left against a non-optional DECLARED target member — no wrap and no widen
    /// needed, so the whole coalesce collapses to the bare left operand with no <c>Optional</c> involvement
    /// at all. <c>b</c> is deliberately non-optional too (not <c>Decimal?</c> as in the issue's edge case
    /// 3): a non-optional-left/optional-right pair here would trip a pre-existing, unrelated
    /// <c>TypeResolver.VisitCoalesce</c> gap (it derives <c>a ?? b</c>'s optionality solely from the RIGHT
    /// operand, so an optional right makes the whole expression look optional even though a non-optional
    /// left already guarantees a value) and get rejected by KOI0401 before this fix's emitter code ever
    /// runs. This still exercises the exact same <c>leftType?.IsOptional == false</c> bare-emission branch.
    /// </summary>
    [Fact]
    public void Coalesce_collapses_a_non_optional_left_against_a_non_optional_declared_member()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal\n" +
            "\n" +
            "    create make(a: Decimal, b: Decimal) {\n" +
            "      total -> a ?? b\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("new Product(id, a)");
        product.ShouldNotContain(".or(");
        product.ShouldNotContain(".orElse(");
        product.ShouldNotContain("Optional.of(");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// A real compile error must be reported, not silently swallowed — this proves the harness is a
    /// genuine <c>javac</c> check (the analogue of the Rust/Python negative fixtures). We take the same
    /// well-formed emit and corrupt one file's contents with a deliberate syntax error; the compile must
    /// FAIL. (This asserts the harness type-checks, not that the emitter is wrong.)
    /// </summary>
    [Fact]
    public void Harness_rejects_ill_formed_java()
    {
        var result = new KoineCompiler().Compile(BillingFixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Replace one emitted type with syntactically invalid Java (a stray statement where a type
        // declaration is expected) — everything else stays byte-identical to the accepted emit.
        var corrupted = result.Files
            .Select(f => f.RelativePath.EndsWith("Money.java", StringComparison.Ordinal)
                ? new EmittedFile(f.RelativePath, "package koine.generated.billing;\n\nthis is not valid java;\n")
                : f)
            .ToList();

        var r = TestSupport.CompileJava(corrupted);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeFalse();
        r.Errors.ShouldNotBeEmpty();
    }

    /// <summary>
    /// The outcome contract <see cref="TestSupport.RequireOrSkip"/> relies on: a missing/old toolchain
    /// yields a <see cref="TestSupport.JavaCheck.Skipped"/> result whose <c>ToolchainAvailable</c> and
    /// <c>Ok</c> are both <c>false</c> — so it can never be mistaken for a real pass.
    /// </summary>
    [Fact]
    public void Skipped_result_does_not_claim_success()
    {
        TestSupport.JavaCheck skipped = TestSupport.JavaCheck.Skipped;
        skipped.ToolchainAvailable.ShouldBeFalse();
        skipped.Ok.ShouldBeFalse();
    }

    /// <summary>
    /// Issue #1536 — a nested same-name <c>let</c> shadowing a same-named MEMBER must emit Java that a
    /// real <c>javac</c> accepts: before the fix, both bindings spelled themselves <c>var n</c>, a hard
    /// redeclaration error (JLS §6.4); the inner binding now alpha-renames to <c>n$1</c>. Closes the
    /// verification gap #1497's own regression test could not close (it had no compiling shape to check).
    /// </summary>
    [Fact]
    public void Harness_accepts_a_nested_same_name_let_shadowing_a_member()
    {
        const string src =
            """
            context Shop {
              value Money {
                n:    String
                base: Int
                calc: Int = base + (let n = 10 in (let n = 20 in n) + n)
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.java", StringComparison.Ordinal)).Contents;
        money.ShouldContain("var n$1 = 20L;");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1621 (the Java analogue of #1560/PR #1612's Rust fix): <c>ModelIndex.Classify</c> is
    /// context-blind — its flat, last-write-wins <c>_byName</c> index can resolve a same-named enum
    /// declared in a DIFFERENT context (R13.2 legally permits this), so a qualified enum default value
    /// (<c>status: Status = Status.Open</c>, exercising <c>JavaExpressionTranslator.WriteMemberAccess</c>'s
    /// qualified-enum-member fast path) risks misclassifying its qualifier depending on registration order
    /// relative to a same-named enum in another context.
    /// <para>
    /// <b>Ordering note:</b> <c>Shipping</c> is declared BEFORE <c>Billing</c> deliberately. Issue #1621's
    /// own literal minimal model (Billing first) does not currently validate at all: a separate,
    /// pre-existing bug (filed as a follow-up — see the PR description) makes <c>ModelIndex.AllTypes()</c>
    /// enumerate only the flat <c>_byName</c> winner for a shared simple name, so the LOSING context's own
    /// enum members are never indexed into <c>EnumsDeclaring</c>/<c>_enumMemberToType</c> at all — the
    /// losing context's own qualified member reference then fails semantic validation
    /// (<c>KOI0106 unknown enum member</c>) before any emitter runs, for BOTH the C# and Java targets
    /// alike. Declaring <c>Billing</c> second makes it the flat winner, so its own enum members ARE
    /// indexed and the model validates — letting this test reach and pin the Java-emitter-specific
    /// call site instead.
    /// </para>
    /// </summary>
    [Fact]
    public void Same_named_enum_across_two_contexts_resolves_the_correct_context_for_a_qualified_default_value()
    {
        const string src =
            """
            context Shipping {
              enum Status {
                Pending
                Delivered
              }
            }

            context Billing {
              enum Status {
                Open
                Closed
              }
              aggregate Invoicing root Invoice {
                repository {
                  operations: getById, add
                }
                entity Invoice identified by InvoiceId {
                  status: Status = Status.Open
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("billing/Invoice.java", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain("this.status = Status.Open;");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1635 (the value-object analogue of #1621's own entity-based test/fix): a <c>value</c>
    /// object's stored member with a default <c>Initializer</c> must have that default applied, mirroring
    /// how <c>WriteEntityConstructor</c> already applies one for entities. Before the fix,
    /// <c>EmitValueObject</c> only ever routed a member's <c>Initializer</c> through a <c>derived</c>
    /// member's accessor (<c>WriteDerivedAccessor</c>) — a defaulted STORED member became a bare,
    /// always-required record component with the declared default silently dropped.
    /// </summary>
    [Fact]
    public void Value_object_applies_a_stored_member_default_initializer()
    {
        const string src =
            """
            context Billing {
              enum Status {
                Open
                Closed
              }
              value Invoice {
                status: Status = Status.Open
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain("public record Invoice(Status status) {"); // canonical constructor unchanged
        invoice.ShouldContain("public Invoice() {");                     // secondary, no-arg (every member defaulted)
        invoice.ShouldContain("this(Status.Open);");                     // delegates, applying the default

        var r2 = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r2.ToolchainAvailable, NoToolchainNotice);

        r2.Ok.ShouldBeTrue(string.Join("\n", r2.Errors));
    }

    /// <summary>
    /// A defaulted stored member is NOT required to be a trailing/independent subset: this pins a
    /// value object whose FIRST stored member is defaulted and whose SECOND is required (interleaved,
    /// the shape the issue's own spec flagged as a possible limitation). The secondary constructor's
    /// delegating <c>this(...)</c> call must still fill each argument by its position in the record's
    /// declared component order — the defaulted member's initializer first, then the required
    /// parameter — never mis-ordered.
    /// </summary>
    [Fact]
    public void Value_object_applies_an_interleaved_stored_member_default_initializer()
    {
        const string src =
            """
            context Billing {
              value Discount {
                percent: Int = 10
                reason:  String
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var discount = result.Files.Single(f => f.RelativePath.EndsWith("Discount.java", StringComparison.Ordinal)).Contents;
        discount.ShouldContain("public record Discount(long percent, String reason) {"); // canonical constructor unchanged
        discount.ShouldContain("public Discount(String reason) {");                      // secondary, over just the required member
        discount.ShouldContain("this(10L, reason);");                                    // default first, required second — matches declaration order

        var r2 = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r2.ToolchainAvailable, NoToolchainNotice);

        r2.Ok.ShouldBeTrue(string.Join("\n", r2.Errors));
    }

    /// <summary>
    /// Every shipped template must emit Java that actually <b>compiles</b>, not merely Java the
    /// compiler was willing to write out. Issue #1763: <c>templates/saas-subscription</c>
    /// (<c>UsageMeter.overage</c>) and <c>templates/library</c> (<c>FinePolicy.fineCents</c>) both
    /// shipped emitted Java containing an invariant over a derived member — a dangling
    /// <c>cannot find symbol</c> — because <see cref="TemplatesValidationTests.Template_compiles_green_in_directory_mode"/>
    /// only proves the MODEL is valid and the Java snapshot suites only proved the emitted text was
    /// STABLE; nothing ran it through <c>javac</c>. Mirrors the C# counterpart added by #1756/PR #1760
    /// (<c>Template_emits_csharp_that_compiles</c>), over every template rather than just the two known
    /// to be affected, so a future template hitting the same or a different Java-only gap is caught here
    /// too.
    /// <para>
    /// <c>saas-subscription</c> and <c>library</c> were skipped here pending issue #1771: fixing #1763's
    /// derived-member bug uncovered that both templates ALSO hit a separate, pre-existing Java-only
    /// defect — a shared enum member (e.g. <c>Active</c>, declared by two
    /// different contexts' enums) resolved against the wrong one — unrelated to #1763's scope
    /// (<c>NameMode.Parameter</c> derived-body substitution). #1771 ported
    /// <c>CSharpExpressionTranslator</c>'s sibling-operand <c>enumHint</c> mechanism into
    /// <c>JavaExpressionTranslator</c>, so both templates now compile and run through this theory like
    /// every other template.
    /// </para>
    /// </summary>
    [Theory]
    [MemberData(nameof(TemplatesValidationTests.TemplateFolders), MemberType = typeof(TemplatesValidationTests))]
    public void Template_emits_java_that_compiles(string folder)
    {
        string name = Path.GetFileName(folder);

        var sources = Directory
            .EnumerateFiles(folder, "*.koi", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => new SourceFile(p, File.ReadAllText(p)))
            .ToList();

        var result = new KoineCompiler().Compile(sources, new JavaEmitter());
        var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        errors.ShouldBeEmpty(
            $"template '{name}' did not compile cleanly for the java target:\n" +
            string.Join("\n", errors.Select(d => $"{d.File}:{d.Line}:{d.Column}: {d.Code}: {d.Message}")));

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue($"template '{name}' emitted Java that does not compile:\n" + string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1838, the Java half. The <c>__result</c> hoist introduces a TYPED local declaration, which
    /// is the one construct in the port that a textual parity assertion cannot vouch for — a declaration
    /// can read perfectly and still be rejected by <c>javac</c>. This runs the three hoisting shapes
    /// through the real compiler: an <c>emit</c>-shared result, an <c>emit</c>+<c>publish</c>-shared one
    /// (ONE local serving both payloads and the return), and a sibling argument that merely shares the
    /// result's prefix and must survive untouched.
    /// <para>The <c>javac</c> run is the real assertion; the shape pins above it only say what it is
    /// checking. Their absence is what let the Kotlin regression in this issue's review ship — the two
    /// typed-declaration targets were the only ones with no compile coverage of the hoist at all.</para>
    /// </summary>
    [Fact]
    public void Result_hoisted_into_an_emit_and_a_publish_payload_compiles()
    {
        const string src =
            "context Sales {\n" +
            "  publishes Settled\n" +
            "  integration event Settled {\n" +
            "    at: Instant\n" +
            "  }\n" +
            "  aggregate Ordering root Order {\n" +
            "    event Stamped { at: Instant }\n" +
            "    event Quoted { amount: Int  rate: Int }\n" +
            "    entity Order identified by OrderId {\n" +
            "      tax:     Int = 0\n" +
            "      taxRate: Int = 0\n" +
            "      command stamp: Instant {\n" +
            "        emit Stamped(at: now)\n" +
            "        publish Settled(at: now)\n" +
            "        result now\n" +
            "      }\n" +
            "      command quote: Int {\n" +
            "        emit Quoted(amount: tax, rate: taxRate)\n" +
            "        result tax\n" +
            "      }\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guards (no javac required): one binding per command, read by both payloads and the
        // return, with the prefix-sharing sibling left verbatim.
        var order = result.Files
            .Single(f => f.RelativePath.EndsWith("sales/Order.java", StringComparison.Ordinal)).Contents;
        order.ShouldContain("java.time.Instant __result = java.time.Instant.now();");
        order.ShouldContain("this.domainEvents.add(new Stamped(__result));");
        order.ShouldContain("this.integrationEvents.add(new Settled(__result));");
        order.ShouldContain("long __result = this.tax;");
        order.ShouldContain("new Quoted(__result, this.taxRate)");
        order.ShouldNotContain("__resultRate");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1838 code review, upgraded by #1865: <c>command maybeStamp: Instant?</c> emitting a
    /// NON-optional <c>Stamped.at</c> is a MISMATCHED-optionality shape — the payload target stays bare
    /// <c>Instant</c> while the return target is <c>Optional&lt;Instant&gt;</c>. Before #1865 neither side
    /// bridged the mismatch at all, so both renderings were the identical unwrapped <c>now()</c> call and
    /// the <c>#1838</c> hoist fired (this test originally pinned that its declared type followed the
    /// value's own bare type, not blindly the return type). #1865 lifts the RETURN side into
    /// <c>Optional.of(...)</c> while correctly leaving the non-optional-declared PAYLOAD side unwrapped
    /// (<c>ReconcileAgainstDeclared</c> reconciles each site against its OWN declared target) — the two
    /// renderings now genuinely differ, so the hoist correctly declines to fire at all, and each site
    /// renders and compiles independently. <c>Optional</c>-typed hoisting itself is covered by
    /// <see cref="Result_hoisted_into_an_optional_lifted_payload_declares_the_local_with_the_optional_type"/>,
    /// the matching-optionality analogue of <see cref="Result_hoisted_into_a_widened_payload_declares_the_local_with_the_widened_type"/>.
    /// <para>Was asserted textually only, because this fixture did not compile on either side of the
    /// original hoist fix (the Java emitter's separate, pre-existing Optional-bridging gap, #1865) — that
    /// gap is now closed, so this upgrades to a real <c>javac</c> gate.</para>
    /// </summary>
    [Fact]
    public void Result_hoist_declines_when_the_payload_and_return_targets_disagree_on_optionality()
    {
        const string src =
            "context Sales {\n" +
            "  aggregate Ordering root Order {\n" +
            "    event Stamped { at: Instant }\n" +
            "    entity Order identified by OrderId {\n" +
            "      command maybeStamp: Instant? {\n" +
            "        emit Stamped(at: now)\n" +
            "        result now\n" +
            "      }\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var order = result.Files
            .Single(f => f.RelativePath.EndsWith("sales/Order.java", StringComparison.Ordinal)).Contents;
        order.ShouldNotContain("__result");
        order.ShouldContain("new Stamped(java.time.Instant.now())");
        order.ShouldContain("return java.util.Optional.of(java.time.Instant.now());");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1865, the optional-lift analogue of
    /// <see cref="Result_hoisted_into_a_widened_payload_declares_the_local_with_the_widened_type"/>: when
    /// the payload target and the return target agree on optionality (both <c>Optional&lt;Instant&gt;</c>
    /// here, matching the issue's own repro model), the two reconciled renderings are identical and the
    /// <c>#1838</c> hoist fires — the hoisted local must then be declared with the LIFTED
    /// <c>Optional&lt;Instant&gt;</c> type, not the value's pre-lift bare <c>Instant</c>, or its own
    /// initializer, the payload constructor, and the <c>return</c> all fail to compile.
    /// </summary>
    [Fact]
    public void Result_hoisted_into_an_optional_lifted_payload_declares_the_local_with_the_optional_type()
    {
        const string src =
            "context Sales {\n" +
            "  event ClosedAt { at: Instant? }\n" +
            "  entity Order identified by OrderId {\n" +
            "    command maybeStamp: Instant? {\n" +
            "      emit ClosedAt(at: now)\n" +
            "      result now\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var order = result.Files.Single(f => f.RelativePath.EndsWith("Order.java", StringComparison.Ordinal)).Contents;
        order.ShouldContain("java.util.Optional<java.time.Instant> __result = java.util.Optional.of(java.time.Instant.now());");
        order.ShouldNotContain("java.time.Instant __result = java.util.Optional");
        order.ShouldContain("new ClosedAt(__result)");
        order.ShouldContain("return __result;");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1866 — the #1511 fix (Rust) never ported to Java: a command's <c>result</c> expression never
    /// numerically reconciled against the command's declared return type, unlike the identical decision
    /// already applied at factory ctor args (#1519) and coalesce operands (#1548). An <c>Int</c>-typed
    /// member returned against a <c>: Decimal</c> return type emitted a bare <c>long return</c> where a
    /// <c>BigDecimal</c> is required — a real <c>javac</c> "incompatible types" error.
    /// </summary>
    [Fact]
    public void Result_expression_widens_an_int_member_to_bigdecimal_against_a_decimal_return_type()
    {
        const string src =
            "context Billing {\n" +
            "  entity Invoice identified by InvoiceId {\n" +
            "    tax: Int\n" +
            "    command chargeC: Decimal {\n" +
            "      result tax\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain("public java.math.BigDecimal chargeC() {\n        return java.math.BigDecimal.valueOf(this.tax);\n    }");
        invoice.ShouldNotContain("return java.math.BigDecimal.valueOf(java.math.BigDecimal");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1880 — a member's OWN default initializer (<c>total: Decimal = 5</c>) never numerically
    /// reconciled against its declared type, the seventh call site of the family #1519/#1732 (factory
    /// ctor args), #1548 (coalesce) and #1866 (result/payload) closed one by one. Java renders it in the
    /// entity constructor body (<c>this.total = 5L;</c>) and in a value object's defaulting convenience
    /// constructor (<c>this(7L);</c>) — both a hard <c>javac</c> "incompatible types: long cannot be
    /// converted to BigDecimal". Routed through the same <c>ReconcileAgainstDeclared</c> helper #1866
    /// added. Rust closed the same site at #1319/#1324/#1325.
    /// </summary>
    [Fact]
    public void Member_default_initializer_widens_an_int_to_bigdecimal_against_its_declared_type()
    {
        const string src =
            "context Billing {\n" +
            "  entity Invoice identified by InvoiceId {\n" +
            "    total: Decimal = 5\n" +
            "\n" +
            "    create make() {\n" +
            "    }\n" +
            "  }\n" +
            "\n" +
            "  value Money {\n" +
            "    amount: Decimal = 7\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain("this.total = java.math.BigDecimal.valueOf(5L);");
        invoice.ShouldNotContain("this.total = 5L;");

        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.java", StringComparison.Ordinal)).Contents;
        money.ShouldContain("this(java.math.BigDecimal.valueOf(7L));");
        money.ShouldNotContain("this(7L);");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1880 — the optional-declared half. Java's optional is a real <c>java.util.Optional&lt;T&gt;</c>
    /// field, so the shared decision's <c>NeedsSomeWrap</c> dimension applies here too and composes with
    /// the widen exactly as <c>BranchReconciliation</c> documents (widen inside, lift outside). That also
    /// closes the non-numeric sibling of the same defect at this one call site — a <c>String? = "hi"</c>
    /// default previously emitted a bare <c>String</c> into an <c>Optional&lt;String&gt;</c> field.
    /// Mirrors #1325's optional-constant-default fix for Rust.
    /// </summary>
    [Fact]
    public void Optional_declared_member_default_initializer_widens_and_lifts_into_optional()
    {
        const string src =
            "context Billing {\n" +
            "  entity Invoice identified by InvoiceId {\n" +
            "    total: Decimal? = 5\n" +
            "    note: String? = \"hi\"\n" +
            "\n" +
            "    create make() {\n" +
            "    }\n" +
            "  }\n" +
            "\n" +
            "  value Money {\n" +
            "    amount: Decimal? = 5\n" +
            "    tag: String = \"t\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain("this.total = java.util.Optional.of(java.math.BigDecimal.valueOf(5L));");
        invoice.ShouldContain("this.note = java.util.Optional.of(\"hi\");");

        // The value object's defaulting convenience constructor forwards into the canonical record
        // constructor, whose optional components are declared `Optional<T>` — so it needs the same
        // widen-inside/lift-outside composition, and a non-optional component must NOT be lifted.
        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.java", StringComparison.Ordinal)).Contents;
        money.ShouldContain("this(java.util.Optional.of(java.math.BigDecimal.valueOf(5L)), \"t\");");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1880's zero-change guard — a matching-type (<c>Decimal</c>) default and a non-numeric
    /// (<c>String</c>/<c>Int</c>) default on a NON-optional member must render byte-identically to
    /// before the reconciliation was wired in. Every sibling fix in this family carries the same guard.
    /// </summary>
    [Fact]
    public void Matching_type_and_non_numeric_member_defaults_render_unchanged()
    {
        const string src =
            "context Billing {\n" +
            "  entity Invoice identified by InvoiceId {\n" +
            "    exact: Decimal = 2.5\n" +
            "    label: String = \"x\"\n" +
            "    count: Int = 3\n" +
            "\n" +
            "    create make() {\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain("this.exact = new java.math.BigDecimal(\"2.5\");");
        invoice.ShouldContain("this.label = \"x\";");
        invoice.ShouldContain("this.count = 3L;");
        invoice.ShouldNotContain("java.math.BigDecimal.valueOf");
        invoice.ShouldNotContain("java.util.Optional.of");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1888 — the SIBLING HALF of the <c>if</c> #1880 fixed. <c>MemberAnalysis.IsDerived</c> splits
    /// <c>total: Decimal = amount + surcharge</c> (references siblings → a derived accessor) from
    /// <c>total: Decimal = 5</c> (a constant → a stored default); #1880 reconciled only the stored half,
    /// leaving the derived accessor's BODY unreconciled against the accessor's own declared return type.
    /// Java emitted <c>public java.math.BigDecimal total() { return this.amount() + this.surcharge(); }</c>
    /// — a <c>long</c> body under a <c>BigDecimal</c> return type, a hard <c>javac</c> "incompatible types".
    /// Routed through the very same <c>ReconcileAgainstDeclared</c> the stored half uses, so the two halves
    /// cannot drift apart. Rust closed this site at #961 (and #1329 for the optional variant).
    /// </summary>
    [Fact]
    public void Derived_member_body_widens_an_int_to_bigdecimal_against_its_declared_type()
    {
        const string src =
            "context Billing {\n" +
            "  value Money {\n" +
            "    amount: Int\n" +
            "    surcharge: Int\n" +
            "    total: Decimal = amount + surcharge\n" +
            "  }\n" +
            "\n" +
            "  entity Invoice identified by InvoiceId {\n" +
            "    amount: Int\n" +
            "    surcharge: Int\n" +
            "    total: Decimal = amount + surcharge\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // A value object's derived accessor reads siblings through the record's component accessors.
        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.java", StringComparison.Ordinal)).Contents;
        money.ShouldContain("return java.math.BigDecimal.valueOf(this.amount() + this.surcharge());");
        money.ShouldNotContain("return this.amount() + this.surcharge();");

        // An entity's reads its own fields directly — same reconciliation, different NameMode.
        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain("return java.math.BigDecimal.valueOf(this.amount + this.surcharge);");
        invoice.ShouldNotContain("return this.amount + this.surcharge;");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1888 — the optional-declared variant (Rust's #1329 shape). Java's optional is a real
    /// <c>java.util.Optional&lt;T&gt;</c> return type, so the shared decision's <c>NeedsSomeWrap</c>
    /// dimension applies here too and composes with the widen exactly as <c>BranchReconciliation</c>
    /// documents (widen inside, lift outside). That also closes the non-numeric sibling of the same defect
    /// at this call site — a <c>String? = tag</c> derived member previously returned a bare <c>String</c>
    /// from an <c>Optional&lt;String&gt;</c> accessor.
    /// </summary>
    [Fact]
    public void Optional_declared_derived_member_body_widens_and_lifts_into_optional()
    {
        const string src =
            "context Billing {\n" +
            "  value Money {\n" +
            "    amount: Int\n" +
            "    surcharge: Int\n" +
            "    tag: String\n" +
            "    total: Decimal? = amount + surcharge\n" +
            "    label: String? = tag\n" +
            "  }\n" +
            "\n" +
            "  entity Invoice identified by InvoiceId {\n" +
            "    amount: Int\n" +
            "    surcharge: Int\n" +
            "    total: Decimal? = amount + surcharge\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.java", StringComparison.Ordinal)).Contents;
        money.ShouldContain("return java.util.Optional.of(java.math.BigDecimal.valueOf(this.amount() + this.surcharge()));");
        money.ShouldContain("return java.util.Optional.of(this.tag());");

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain("return java.util.Optional.of(java.math.BigDecimal.valueOf(this.amount + this.surcharge));");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1888's zero-change guard — a matching-type (<c>Decimal</c>) derived body and non-numeric
    /// (<c>String</c>/<c>Int</c>) ones on NON-optional members must render byte-identically to before the
    /// reconciliation was wired in. Every sibling fix in this family carries the same guard.
    /// </summary>
    [Fact]
    public void Matching_type_and_non_numeric_derived_member_bodies_render_unchanged()
    {
        const string src =
            "context Billing {\n" +
            "  value Money {\n" +
            "    price: Decimal\n" +
            "    qty: Int\n" +
            "    tag: String\n" +
            "    exact: Decimal = price\n" +
            "    label: String = tag\n" +
            "    count: Int = qty\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.java", StringComparison.Ordinal)).Contents;
        money.ShouldContain("return this.price();");
        money.ShouldContain("return this.tag();");
        money.ShouldContain("return this.qty();");
        money.ShouldNotContain("java.math.BigDecimal.valueOf");
        money.ShouldNotContain("java.util.Optional.of");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1887 — a command <c>transition</c> (<c>amount -&gt; 5</c>) is never numerically reconciled
    /// against the target member's declared type. Java emitted a bare <c>this.amount = 5L;</c> into a
    /// <c>java.math.BigDecimal</c>-typed field — a hard <c>javac</c> "incompatible types: long cannot be
    /// converted to BigDecimal". Routed through the very same <c>ReconcileAgainstDeclared</c> the
    /// derived-member body (#1888) and member-default (#1880) halves already use. Rust closed this call
    /// site at #1511.
    /// </summary>
    [Fact]
    public void Command_transition_widens_an_int_value_into_a_decimal_member()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    qty: Int\n" +
            "    amount: Decimal\n" +
            "\n" +
            "    command bump() {\n" +
            "      amount -> 5\n" +
            "    }\n" +
            "\n" +
            "    command scale() {\n" +
            "      amount -> qty * 2\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("this.amount = java.math.BigDecimal.valueOf(5L);");
        product.ShouldContain("this.amount = java.math.BigDecimal.valueOf(this.qty * 2L);");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1887 — the optional-declared variant (Rust's #1511 shape), and the important half of this
    /// family for Java specifically: it is the only target where the widen COMPOSES with a lift. Java's
    /// optional is a real <c>java.util.Optional&lt;T&gt;</c> field, so <c>note: Decimal?</c> + <c>note -&gt;
    /// 7</c> must become <c>Optional.of(BigDecimal.valueOf(7L))</c>, not <c>Optional.of(7L)</c>. Pre-fix,
    /// <c>WriteTransition</c> had its OWN hand-rolled <c>Optional.of(...)</c> lift that covered only the
    /// <c>NeedsSomeWrap</c> dimension, so this emitted <c>this.note = Optional.of(7L);</c> — an
    /// <c>Optional&lt;Long&gt;</c> into an <c>Optional&lt;BigDecimal&gt;</c> field, a hard <c>javac</c>
    /// error. The fix DELETED that hand-rolled lift and replaced it with <c>ReconcileAgainstDeclared</c>,
    /// which applies both dimensions (widen inside, lift outside) in one place, so the two can no longer
    /// drift apart.
    /// </summary>
    [Fact]
    public void Optional_declared_command_transition_composes_the_widen_with_the_lift()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    qty: Int\n" +
            "    amount: Decimal\n" +
            "    note: Decimal?\n" +
            "\n" +
            "    command annotate() {\n" +
            "      note -> 7\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("this.note = java.util.Optional.of(java.math.BigDecimal.valueOf(7L));");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1887's zero-change guard — a matching-type (<c>Decimal</c>) command transition and a
    /// non-numeric (<c>String</c>) one must render byte-identically to before the reconciliation was
    /// wired in. Every sibling fix in this family carries the same guard.
    /// </summary>
    [Fact]
    public void Matching_type_and_non_numeric_command_transitions_render_unchanged()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    amount: Decimal\n" +
            "    label: String\n" +
            "\n" +
            "    command hold(d: Decimal) {\n" +
            "      amount -> d\n" +
            "    }\n" +
            "\n" +
            "    command retitle(t: String) {\n" +
            "      label -> t\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("this.amount = d;");
        product.ShouldContain("this.label = t;");
        product.ShouldNotContain("java.math.BigDecimal.valueOf");
        product.ShouldNotContain("java.util.Optional.of");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1887 — the REGRESSION guard for the hand-rolled <c>Optional.of(...)</c> lift that #1887
    /// DELETED from <c>WriteTransition</c>. That lift was type-agnostic: it wrapped any bare value
    /// flowing into an optional-declared field, numeric or not. Replacing it with
    /// <c>ReconcileAgainstDeclared</c> is only safe if the helper's <c>NeedsSomeWrap</c> dimension still
    /// covers the NON-NUMERIC case the lift originally existed for — and nothing else in the suite
    /// pinned that: the sibling #1887 tests all widen a <c>Decimal</c>, and the only other
    /// <c>Optional.of</c> transition assertions belong to the #1880 constructor site.
    /// <para>So this fixes a <c>String?</c>-declared member with a plain <c>String</c> transition: no
    /// widening is possible, and the ONLY thing standing between the emitted code and a hard
    /// <c>javac</c> "incompatible types: String cannot be converted to Optional&lt;String&gt;" is the
    /// lift. Drop it and this test goes red.</para>
    /// </summary>
    [Fact]
    public void Optional_declared_non_numeric_command_transition_still_lifts_into_optional()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    note: String?\n" +
            "\n" +
            "    command retitle(t: String) {\n" +
            "      note -> t\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.java", StringComparison.Ordinal)).Contents;
        product.ShouldContain("this.note = java.util.Optional.of(t);");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>Issue #1866: the same widening applies to an <c>Int</c> literal <c>result</c> expression.</summary>
    [Fact]
    public void Result_expression_widens_an_int_literal_to_bigdecimal_against_a_decimal_return_type()
    {
        const string src =
            "context Billing {\n" +
            "  entity Invoice identified by InvoiceId {\n" +
            "    tax: Int\n" +
            "    command chargeFlat: Decimal {\n" +
            "      result 5\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain("return java.math.BigDecimal.valueOf(5L);");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1866: an <c>emit</c> payload argument never numerically reconciled against the event
    /// member's declared type either — the payload-argument dual of the <c>result</c> gap above, sharing
    /// <c>BuildEventExpression</c> with <c>publish</c>.
    /// </summary>
    [Fact]
    public void Emit_payload_argument_widens_an_int_member_to_bigdecimal_against_a_decimal_declared_field()
    {
        const string src =
            "context Billing {\n" +
            "  event Charged { amount: Decimal }\n" +
            "  entity Invoice identified by InvoiceId {\n" +
            "    tax: Int\n" +
            "    command raiseCharge {\n" +
            "      emit Charged(amount: tax)\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain("new Charged(java.math.BigDecimal.valueOf(this.tax))");
        invoice.ShouldNotContain("new Charged(this.tax)");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1866: the <c>publish</c> half of the shared <c>BuildEventExpression</c> gets the same
    /// widening as <c>emit</c> above — a published integration event's <c>Decimal</c>-declared field fed an
    /// <c>Int</c>-typed argument emitted an uncoerced value too.
    /// </summary>
    [Fact]
    public void Publish_payload_argument_widens_an_int_member_to_bigdecimal_against_a_decimal_declared_field()
    {
        const string src =
            "context Billing {\n" +
            "  publishes ChargedOut\n" +
            "  integration event ChargedOut { amount: Decimal }\n" +
            "  aggregate Invoicing root Invoice {\n" +
            "    entity Invoice identified by InvoiceId {\n" +
            "      tax: Int\n" +
            "      command raiseCharge {\n" +
            "        publish ChargedOut(amount: tax)\n" +
            "      }\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain("new ChargedOut(java.math.BigDecimal.valueOf(this.tax))");
        invoice.ShouldNotContain("new ChargedOut(this.tax)");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1866, the <c>NeedsOptionalWiden</c> composition: an already-<c>Optional</c>-typed
    /// <c>Int?</c> member <c>result</c>-ed into an optional-declared <c>Decimal?</c> return must widen
    /// via <c>.map(BigDecimal::valueOf)</c>, never a bare <c>BigDecimal.valueOf(...)</c> wrap around an
    /// <c>Optional&lt;Long&gt;</c> — the #1335/#1343 bug class the ctor-arg reconciler already guards.
    /// </summary>
    [Fact]
    public void Result_expression_widens_an_optional_int_member_via_map_against_an_optional_decimal_return_type()
    {
        const string src =
            "context Billing {\n" +
            "  entity Invoice identified by InvoiceId {\n" +
            "    maybeTax: Int?\n" +
            "    command chargeOpt: Decimal? {\n" +
            "      result maybeTax\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain("return this.maybeTax.map(java.math.BigDecimal::valueOf);");
        invoice.ShouldNotContain("java.math.BigDecimal.valueOf(this.maybeTax)");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1866, the <c>CoalesceExpr</c> double-widen guard (mirrors #1548/#1615 at the ctor-arg site):
    /// a coalesce already widened by <c>WriteCoalesce</c> must not be widened a SECOND time by this new
    /// result-expression reconciliation — a real <c>javac</c> "no suitable method found for
    /// valueOf(BigDecimal)" error.
    /// </summary>
    [Fact]
    public void Result_expression_over_a_coalesce_widens_exactly_once()
    {
        const string src =
            "context Billing {\n" +
            "  entity Invoice identified by InvoiceId {\n" +
            "    maybeTax: Int?\n" +
            "    command chargeOrZero: Decimal {\n" +
            "      result maybeTax ?? 0\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents;
        invoice.ShouldNotContain("BigDecimal.valueOf(java.math.BigDecimal");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1866 zero-change regression guard: a matching-type <c>Decimal</c> result and a non-numeric
    /// <c>String</c> payload argument must render byte-identical to before this fix — no reconciliation
    /// wrap where none is needed.
    /// </summary>
    [Fact]
    public void Result_and_payload_of_matching_or_non_numeric_types_are_unaffected()
    {
        const string src =
            "context Billing {\n" +
            "  event Noted { note: String }\n" +
            "  entity Invoice identified by InvoiceId {\n" +
            "    total: Decimal\n" +
            "    memo:  String\n" +
            "    command grandTotal: Decimal {\n" +
            "      result total\n" +
            "    }\n" +
            "    command annotate {\n" +
            "      emit Noted(note: memo)\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain("public java.math.BigDecimal grandTotal() {\n        return this.total;\n    }");
        invoice.ShouldContain("new Noted(this.memo)");
        invoice.ShouldNotContain("BigDecimal.valueOf(this.total)");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1866 code review: a widened <c>result</c> expression that is ALSO hoisted into the
    /// <c>#1838</c> <c>__result</c> local (because it's shared verbatim with an <c>emit</c> payload)
    /// must declare that local with the WIDENED type, not the value's raw pre-widen inferred type. The
    /// initial fix widened <c>resultExpr</c>'s RENDERING but left the hoist-binding type computation
    /// reading the unwidened <c>InferType(hoisted.Value)</c> — producing <c>long __result =
    /// java.math.BigDecimal.valueOf(this.tax);</c>, a real <c>javac</c> "incompatible types" error on
    /// the declaration, the payload argument, AND the return statement (three errors from one bug).
    /// Caught by code review before ready; this pins the fix.
    /// </summary>
    [Fact]
    public void Result_hoisted_into_a_widened_payload_declares_the_local_with_the_widened_type()
    {
        const string src =
            "context Billing {\n" +
            "  event Charged { amount: Decimal }\n" +
            "  entity Invoice identified by InvoiceId {\n" +
            "    tax: Int\n" +
            "    command chargeC: Decimal {\n" +
            "      emit Charged(amount: tax)\n" +
            "      result tax\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain("java.math.BigDecimal __result = java.math.BigDecimal.valueOf(this.tax);");
        invoice.ShouldNotContain("long __result");
        invoice.ShouldContain("new Charged(__result)");
        invoice.ShouldContain("return __result;");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1865: a command's <c>result</c> expression never lifted a bare value into
    /// <c>java.util.Optional.of(...)</c> against the command's <c>Optional</c>-declared return type.
    /// <see cref="ReconcileAgainstDeclared"/> already computes this dimension via
    /// <c>BranchReconciliation.NeedsSomeWrap</c> for the numeric call sites (#1866), but the result/payload
    /// call sites passed <c>allowOptionalWrap: false</c> to keep the numeric fix scoped — this closes that
    /// gate, mirroring the already-correct <c>WriteTransition</c> gate for state transitions.
    /// </summary>
    [Fact]
    public void Result_expression_lifts_a_bare_value_into_optional_of_against_an_optional_declared_return_type()
    {
        const string src =
            "context Sales {\n" +
            "  entity Order identified by OrderId {\n" +
            "    command maybeStamp: Instant? {\n" +
            "      result now\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var order = result.Files.Single(f => f.RelativePath.EndsWith("Order.java", StringComparison.Ordinal)).Contents;
        order.ShouldContain("return java.util.Optional.of(java.time.Instant.now());");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1865: an <c>emit</c> payload argument never lifted a bare value into
    /// <c>java.util.Optional.of(...)</c> against the event member's <c>Optional</c>-declared type — the
    /// payload-argument dual of the <c>result</c> gap above, sharing <c>BuildEventExpression</c> with
    /// <c>publish</c>.
    /// </summary>
    [Fact]
    public void Emit_payload_argument_lifts_a_bare_value_into_optional_of_against_an_optional_declared_member()
    {
        const string src =
            "context Sales {\n" +
            "  event ClosedAt { at: Instant? }\n" +
            "  entity Order identified by OrderId {\n" +
            "    command close {\n" +
            "      emit ClosedAt(at: now)\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var order = result.Files.Single(f => f.RelativePath.EndsWith("Order.java", StringComparison.Ordinal)).Contents;
        order.ShouldContain("new ClosedAt(java.util.Optional.of(java.time.Instant.now()))");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1865: the <c>publish</c> half of the shared <c>BuildEventExpression</c> gets the same
    /// optional lift as <c>emit</c> above — a published integration event's <c>Optional</c>-declared field
    /// fed a bare argument emitted an unwrapped value too.
    /// </summary>
    [Fact]
    public void Publish_payload_argument_lifts_a_bare_value_into_optional_of_against_an_optional_declared_member()
    {
        const string src =
            "context Sales {\n" +
            "  publishes ClosedOut\n" +
            "  integration event ClosedOut { at: Instant? }\n" +
            "  aggregate Ordering root Order {\n" +
            "    entity Order identified by OrderId {\n" +
            "      command close {\n" +
            "        publish ClosedOut(at: now)\n" +
            "      }\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var order = result.Files.Single(f => f.RelativePath.EndsWith("Order.java", StringComparison.Ordinal)).Contents;
        order.ShouldContain("new ClosedOut(java.util.Optional.of(java.time.Instant.now()))");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1865 zero-change regression guards on the <c>result</c> path: an already-<c>Optional</c>-typed
    /// value flows into an optional-declared return unwrapped (no <c>Optional&lt;Optional&lt;T&gt;&gt;</c>
    /// double-wrap), and a non-optional-declared return renders byte-identical to before this fix.
    /// </summary>
    [Fact]
    public void Result_optional_lift_zero_change_regression_guards()
    {
        const string src =
            "context Sales {\n" +
            "  entity Order identified by OrderId {\n" +
            "    command echoStamp(at: Instant?): Instant? {\n" +
            "      result at\n" +
            "    }\n" +
            "    command stamp: Instant {\n" +
            "      result now\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var order = result.Files.Single(f => f.RelativePath.EndsWith("Order.java", StringComparison.Ordinal)).Contents;
        order.ShouldContain("return at;");
        order.ShouldNotContain("Optional.of(at)");
        order.ShouldContain("return java.time.Instant.now();");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1865 zero-change regression guards on the payload path: an already-<c>Optional</c>-typed
    /// argument flows into an optional-declared member unwrapped, and a non-optional-declared member
    /// renders byte-identical to before this fix.
    /// </summary>
    [Fact]
    public void Emit_payload_optional_lift_zero_change_regression_guards()
    {
        const string src =
            "context Sales {\n" +
            "  event ClosedAt { at: Instant? }\n" +
            "  event Noted { note: String }\n" +
            "  entity Order identified by OrderId {\n" +
            "    command relay(at: Instant?) {\n" +
            "      emit ClosedAt(at: at)\n" +
            "    }\n" +
            "    command note(msg: String) {\n" +
            "      emit Noted(note: msg)\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var order = result.Files.Single(f => f.RelativePath.EndsWith("Order.java", StringComparison.Ordinal)).Contents;
        order.ShouldContain("new ClosedAt(at)");
        order.ShouldNotContain("Optional.of(at)");
        order.ShouldContain("new Noted(msg)");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1865: a coalesce (<c>??</c>) whose right operand is ITSELF <c>Optional</c>-typed already
    /// renders <c>Optional</c>-shaped via <c>.or(() -&gt; ...)</c> (#1520) — the <c>result</c> path's new
    /// optional lift must NOT wrap that a second time into
    /// <c>Optional&lt;Optional&lt;T&gt;&gt;</c>. <c>InferReconcilableValueType</c> already reads the
    /// coalesce's own optionality off its right operand (mirrors <c>WriteCoalesce</c>'s own choice), so this
    /// pins that the two stay in sync.
    /// </summary>
    [Fact]
    public void Result_expression_over_an_optional_shaped_coalesce_does_not_double_wrap()
    {
        const string src =
            "context Sales {\n" +
            "  entity Order identified by OrderId {\n" +
            "    command combine(a: Instant?, b: Instant?): Instant? {\n" +
            "      result a ?? b\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var order = result.Files.Single(f => f.RelativePath.EndsWith("Order.java", StringComparison.Ordinal)).Contents;
        order.ShouldContain("a.or(() -> b)");
        order.ShouldNotContain("Optional.of(a.or");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1865 code review: the numeric widen dimension (#1866) and the optional lift dimension (#1865)
    /// compose — widen inside, wrap outside — at a hoisted call site too. A non-optional <c>Int</c> member
    /// <c>result</c>-ed AND emitted against a <c>Decimal?</c> return/payload must hoist a SINGLE
    /// <c>Optional&lt;BigDecimal&gt;</c>-typed <c>__result</c> local initialized with
    /// <c>Optional.of(BigDecimal.valueOf(...))</c>, exercising the same
    /// <c>needs.NeedsOptionalWiden || needs.NeedsSomeWrap</c> composition in the hoisted-local type fix as
    /// the non-hoisted case, but through the <c>#1838</c> hoist path.
    /// </summary>
    [Fact]
    public void Result_hoisted_into_a_widened_and_optional_lifted_payload_declares_the_local_with_both()
    {
        const string src =
            "context Billing {\n" +
            "  event Charged { amount: Decimal? }\n" +
            "  entity Invoice identified by InvoiceId {\n" +
            "    tax: Int\n" +
            "    command chargeC: Decimal? {\n" +
            "      emit Charged(amount: tax)\n" +
            "      result tax\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain("java.util.Optional<java.math.BigDecimal> __result = java.util.Optional.of(java.math.BigDecimal.valueOf(this.tax));");
        invoice.ShouldContain("new Charged(__result)");
        invoice.ShouldContain("return __result;");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1889 — a read-model PROJECTED field (<c>total: Decimal = lines</c>, projected from an
    /// <c>Int</c>-declared source member <c>lines</c>) is never numerically reconciled against its own
    /// declared type, unlike every sibling call site in this family: the factory ctor arg (#1732), the
    /// <c>result</c> expression and the emit/publish payload (#1866/#1865), the member default
    /// initializer (#1880), the derived-member body (#1888) and the command transition (#1887). Java
    /// emitted a bare <c>src.lines()</c> into a <c>java.math.BigDecimal</c> record component — a hard
    /// <c>javac</c> "incompatible types" error. Routed through the same <c>ReconcileAgainstDeclared</c>
    /// the sibling call sites already use. Rust closed this call site at #1378.
    /// </summary>
    [Fact]
    public void Readmodel_projected_field_widens_an_int_value_into_a_decimal_field()
    {
        const string src =
            "context Sales {\n" +
            "  aggregate Sales root Order {\n" +
            "    entity Order identified by OrderId {\n" +
            "      lines: Int\n" +
            "    }\n" +
            "  }\n" +
            "\n" +
            "  readmodel OrderRow from Order {\n" +
            "    id\n" +
            "    total: Decimal = lines\n" +
            "    totalOptional: Decimal? = lines\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var orderRow = result.Files.Single(f => f.RelativePath.EndsWith("OrderRow.java", StringComparison.Ordinal)).Contents;
        orderRow.ShouldContain("java.math.BigDecimal.valueOf(src.lines())");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1889 — the optional-declared variant (Rust's #1378 shape), and the important half of this
    /// family for Java specifically: it is the only target where the widen COMPOSES with a lift. Java's
    /// optional read-model component is a real <c>java.util.Optional&lt;T&gt;</c>, so <c>totalOptional:
    /// Decimal? = lines</c> (<c>lines: Int</c>) must become <c>Optional.of(BigDecimal.valueOf(src.lines()))</c>,
    /// not <c>Optional.of(src.lines())</c>.
    /// </summary>
    [Fact]
    public void Optional_declared_readmodel_projected_field_composes_the_widen_with_the_lift()
    {
        const string src =
            "context Sales {\n" +
            "  aggregate Sales root Order {\n" +
            "    entity Order identified by OrderId {\n" +
            "      lines: Int\n" +
            "    }\n" +
            "  }\n" +
            "\n" +
            "  readmodel OrderRow from Order {\n" +
            "    id\n" +
            "    total: Decimal = lines\n" +
            "    totalOptional: Decimal? = lines\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var orderRow = result.Files.Single(f => f.RelativePath.EndsWith("OrderRow.java", StringComparison.Ordinal)).Contents;
        orderRow.ShouldContain("java.util.Optional.of(java.math.BigDecimal.valueOf(src.lines()))");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1889's zero-change guard — a matching-type (<c>Decimal</c>) projected field and a
    /// non-numeric (<c>String</c>) one must render byte-identically to before the reconciliation was
    /// wired in. Every sibling fix in this family carries the same guard.
    /// </summary>
    [Fact]
    public void Matching_type_and_non_numeric_readmodel_projected_fields_render_unchanged()
    {
        const string src =
            "context Sales {\n" +
            "  aggregate Sales root Order {\n" +
            "    entity Order identified by OrderId {\n" +
            "      price: Decimal\n" +
            "      label: String\n" +
            "    }\n" +
            "  }\n" +
            "\n" +
            "  readmodel OrderRow2 from Order {\n" +
            "    id\n" +
            "    exact: Decimal = price\n" +
            "    tag: String = label\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var orderRow = result.Files.Single(f => f.RelativePath.EndsWith("OrderRow2.java", StringComparison.Ordinal)).Contents;
        orderRow.ShouldContain("src.price(), src.label()");
        orderRow.ShouldNotContain("BigDecimal.valueOf");

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1727 — the whole-target audit of the explicit-qualifier / wrong-owning-context bug family
    /// (already fixed construct-by-construct in PHP/Python: #1700, #1701, #1711, #1712, #1716, #1718)
    /// against the Java emitter. <c>Ordering</c> declares its own <c>value Money</c> — the SAME simple
    /// name as <c>Shipping</c>'s — so any call site that silently drops an explicit <c>Shipping.Money</c>
    /// qualifier resolves through <see cref="Ast.ModelIndex.ResolveOwner"/>'s rule 3 ("a reference from
    /// within one of the type's own owning contexts binds locally") straight back to <c>Ordering</c>'s
    /// OWN same-named copy — printed bare (same package as the emitting context) instead of
    /// package-qualified to <c>Shipping</c>. This single fixture exercises every cross-context resolution
    /// call site the audit enumerated (entity member, factory + command parameters, repository finder
    /// parameter, domain-service operation + application-service use-case parameters, read-model direct
    /// and derived fields, an ACL translator endpoint, and an integration-event subscriber) plus the one
    /// the audit found defective: <c>JavaExpressionTranslator.WriteSum</c>'s value-object fold selector.
    /// A <c>policy</c> trigger is deliberately NOT included — <c>KoineParser.g4</c>'s <c>policyDecl</c>
    /// takes a bare <c>Identifier</c>, so no <c>Context.Event</c> qualifier syntax reaches it at all.
    /// </summary>
    private const string QualifierResolutionAuditFixture = """
        contextmap {
          Legacy -> Billing : anti-corruption-layer
            acl { Legacy.Account -> Billing.Customer }
          Payments -> Notifications : open-host
        }

        context Shipping {
          value Money {
            amount: Decimal
          }
        }

        context Ordering {
          // Same simple name as Shipping.Money — the collision that exposes a dropped qualifier: a
          // fallback that ignores an explicit Context.T qualifier binds locally to THIS copy instead.
          value Money {
            amount: Decimal
          }

          event OrderPlaced {
            order: OrderId
          }

          value OrderLine {
            unitPrice: Shipping.Money
          }

          // The WriteSum defect: the sum-fold selector's type must resolve to Shipping.Money, not
          // Ordering's own same-named copy.
          value Basket {
            lines: List<OrderLine>
            total: Shipping.Money = lines.sum(l => l.unitPrice)
          }

          aggregate Sales root Order {
            repository {
              operations: getById, add
              find byMinCost(floor: Shipping.Money): List<Order>
            }

            entity Order identified by OrderId {
              quantity: Int
              cost:     Shipping.Money

              command setShippingCost(newCost: Shipping.Money): Shipping.Money {
                result newCost
              }

              create place(quantity: Int, cost: Shipping.Money) {
                emit OrderPlaced(order: id)
              }
            }
          }

          service PricingRouter {
            operation currentPrice(price: Shipping.Money): Shipping.Money = price
            usecase RecordShippingCost(order: OrderId, cost: Shipping.Money)
          }

          readmodel OrderLineSummary from OrderLine {
            unitPrice
            doubledPrice: Shipping.Money = unitPrice
          }
        }

        context Legacy {
          value Account { reference: String }
        }

        context Billing {
          value Customer { name: String }
        }

        context Payments {
          integration event ChargeSettled {
            reference: String
          }

          publishes ChargeSettled
        }

        context Notifications {
          subscribes Payments.ChargeSettled
        }
        """;

    /// <summary>
    /// Every emitted reference to the colliding <c>Money</c> type — across every call-site family the
    /// fixture exercises — must carry <c>Shipping</c>'s package, never <c>Ordering</c>'s own same-named
    /// copy nor a bare (unqualified) name. The ACL translator and the integration-event handler are
    /// asserted too, even though they carry no name collision (their qualifier is grammar-mandatory), so
    /// a regression there fails loudly in the same fixture.
    /// </summary>
    [Fact]
    public void Cross_context_qualifier_resolution_is_honored_across_every_java_call_site()
    {
        var result = new KoineCompiler().Compile(QualifierResolutionAuditFixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string shippingMoney = "koine.generated.shipping.Money";

        var orderLine = result.Files.Single(f => f.RelativePath.EndsWith("OrderLine.java", StringComparison.Ordinal)).Contents;
        orderLine.ShouldContain($"{shippingMoney} unitPrice"); // member field

        var basket = result.Files.Single(f => f.RelativePath.EndsWith("Basket.java", StringComparison.Ordinal)).Contents;
        basket.ShouldContain($".reduce({shippingMoney}::plus)"); // #1727's own defect: the sum-fold selector
        basket.ShouldNotContain(".reduce(Money::plus)");         // would print bare if it fell back to Ordering's own Money

        var order = result.Files.Single(f => f.RelativePath.EndsWith("ordering/Order.java", StringComparison.Ordinal)).Contents;
        order.ShouldContain($"{shippingMoney} cost");                          // entity member
        order.ShouldContain($"public static Order place(long quantity, {shippingMoney} cost)"); // factory parameter
        order.ShouldContain($"public {shippingMoney} setShippingCost({shippingMoney} newCost)"); // command parameter + return

        var repository = result.Files.Single(f => f.RelativePath.EndsWith("ordering/OrderRepository.java", StringComparison.Ordinal)).Contents;
        repository.ShouldContain($"List<Order> byMinCost({shippingMoney} floor)"); // repository finder parameter

        var pricingRouter = result.Files.Single(f => f.RelativePath.EndsWith("PricingRouter.java", StringComparison.Ordinal)).Contents;
        pricingRouter.ShouldContain($"{shippingMoney} currentPrice({shippingMoney} price)"); // domain-service operation
        pricingRouter.ShouldContain($"recordShippingCost(OrderId order, {shippingMoney} cost)"); // application-service use case

        var summary = result.Files.Single(f => f.RelativePath.EndsWith("OrderLineSummary.java", StringComparison.Ordinal)).Contents;
        summary.ShouldContain($"{shippingMoney} unitPrice");    // read-model direct field
        summary.ShouldContain($"{shippingMoney} doubledPrice"); // read-model derived field

        var translator = result.Files.Single(f => f.RelativePath.EndsWith("billing/LegacyToBillingTranslator.java", StringComparison.Ordinal)).Contents;
        translator.ShouldContain("Customer translateAccountToCustomer(koine.generated.legacy.Account source)"); // ACL endpoint

        var handler = result.Files.Single(f => f.RelativePath.EndsWith("notifications/HandleChargeSettled.java", StringComparison.Ordinal)).Contents;
        handler.ShouldContain("handle(koine.generated.payments.ChargeSettled event)"); // subscriber event

        var r = TestSupport.CompileJava(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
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

    /// <summary>
    /// Issue #2184: <c>lines.distinctBy(l =&gt; l.pizza)</c> lowers to a real distinct-count check. Compiled AND
    /// executed: distinct lines are accepted, a duplicate is rejected with the declared message.
    /// </summary>
    [Fact]
    public void DistinctBy_invariant_accepts_distinct_and_rejects_duplicate_at_runtime()
    {
        var result = new KoineCompiler().Compile(DistinctByFixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var order = result.Files.Single(f => f.RelativePath.EndsWith("Order.java", StringComparison.Ordinal)).Contents;
        order.ShouldContain(".distinct().count() ==");
        order.ShouldNotContain("unsupported call");

        const string driver = """
            import java.util.List;
            import koine.generated.shop.Line;
            import koine.generated.shop.Order;

            public class DistinctByDriver {
                public static void main(String[] args) {
                    new Order(List.of(new Line("margherita"), new Line("funghi"))); // distinct: must not throw
                    try {
                        new Order(List.of(new Line("margherita"), new Line("margherita")));
                    } catch (koine.runtime.DomainException e) {
                        if (!e.getMessage().contains("no duplicate pizzas")) throw new AssertionError(e.getMessage());
                        return;
                    }
                    throw new AssertionError("a duplicate pizza must be rejected");
                }
            }
            """;

        var files = result.Files.Append(new EmittedFile("DistinctByDriver.java", driver)).ToList();
        var r = TestSupport.CompileJava(files, "DistinctByDriver");
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #2178: a quantity's <c>plus</c> rejects mixed units and <c>Range</c> rejects <c>start &gt; end</c>.
    /// Compiled AND executed.
    /// </summary>
    [Fact]
    public void Quantity_mixed_unit_and_inverted_range_are_rejected_at_runtime()
    {
        var result = new KoineCompiler().Compile("""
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
              }
            }
            """, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var weight = result.Files.Single(f => f.RelativePath.EndsWith("Weight.java", StringComparison.Ordinal)).Contents;
        weight.ShouldContain("cannot add quantities of different units");

        const string driver = """
            import java.math.BigDecimal;
            import koine.generated.shop.MassUnit;
            import koine.generated.shop.Weight;
            import koine.runtime.DomainException;
            import koine.runtime.Range;

            public class QuantityRangeDriver {
                public static void main(String[] args) {
                    Weight sum = new Weight(BigDecimal.ONE, MassUnit.Gram).plus(new Weight(BigDecimal.ONE, MassUnit.Gram));
                    if (sum.amount().compareTo(new BigDecimal("2")) != 0) throw new AssertionError("same unit must add");
                    try {
                        new Weight(BigDecimal.ONE, MassUnit.Gram).plus(new Weight(BigDecimal.ONE, MassUnit.Kilogram));
                        throw new AssertionError("mixed units must be rejected");
                    } catch (DomainException e) { /* expected */ }
                    new Range<Long>(1L, 1L);
                    try {
                        new Range<Long>(5L, 1L);
                        throw new AssertionError("an inverted range must be rejected");
                    } catch (DomainException e) { /* expected */ }
                }
            }
            """;

        var files = result.Files.Append(new EmittedFile("QuantityRangeDriver.java", driver)).ToList();
        var r = TestSupport.CompileJava(files, "QuantityRangeDriver");
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #2185: <c>@deprecated</c> renders the Java <c>@Deprecated</c> annotation (and a Javadoc tag) on a
    /// type and on a record component. Compiled AND executed: the annotations are read back by reflection.
    /// </summary>
    [Fact]
    public void Deprecated_type_and_member_carry_the_Deprecated_annotation_at_runtime()
    {
        var result = new KoineCompiler().Compile("""
            context Shop {
              @deprecated("use Money") value OldMoney {
                amount: Decimal
                @deprecated("use amount") legacyAmount: Decimal
              }
            }
            """, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var oldMoney = result.Files.Single(f => f.RelativePath.EndsWith("OldMoney.java", StringComparison.Ordinal)).Contents;
        oldMoney.ShouldContain(" * @deprecated use Money");
        oldMoney.ShouldContain("@Deprecated java.math.BigDecimal legacyAmount");

        const string driver = """
            import koine.generated.shop.OldMoney;

            public class DeprecatedDriver {
                public static void main(String[] args) {
                    if (!OldMoney.class.isAnnotationPresent(Deprecated.class)) throw new AssertionError("type not @Deprecated");
                    // @Deprecated cannot target a record component: javac propagates it to the accessor.
                    try {
                        if (OldMoney.class.getMethod("amount").isAnnotationPresent(Deprecated.class)) throw new AssertionError("amount must not be deprecated");
                        if (!OldMoney.class.getMethod("legacyAmount").isAnnotationPresent(Deprecated.class)) throw new AssertionError("legacyAmount not @Deprecated");
                    } catch (NoSuchMethodException e) { throw new AssertionError(e); }
                }
            }
            """;

        var files = result.Files.Append(new EmittedFile("DeprecatedDriver.java", driver)).ToList();
        var r = TestSupport.CompileJava(files, "DeprecatedDriver");
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #2181: <c>clearDomainEvents()</c> / <c>clearIntegrationEvents()</c> empty the recorded lists.
    /// Compiled AND executed: a factory records one of each, clearing empties them.
    /// </summary>
    [Fact]
    public void ClearDomainEvents_empties_the_recorded_events_at_runtime()
    {
        var result = new KoineCompiler().Compile("""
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
            """, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var order = result.Files.Single(f => f.RelativePath.EndsWith("shop/Order.java", StringComparison.Ordinal)).Contents;
        order.ShouldContain("public void clearDomainEvents() {");
        order.ShouldContain("public void clearIntegrationEvents() {");

        const string driver = """
            import koine.generated.shop.Order;

            public class ClearEventsDriver {
                public static void main(String[] args) {
                    Order order = Order.open("ada");
                    order.place();
                    if (order.domainEvents().size() != 1) throw new AssertionError("one domain event expected");
                    if (order.integrationEvents().size() != 1) throw new AssertionError("one integration event expected");
                    order.clearDomainEvents();
                    if (!order.domainEvents().isEmpty()) throw new AssertionError("domain events not cleared");
                    if (order.integrationEvents().size() != 1) throw new AssertionError("clearDomainEvents must keep integration events");
                    order.clearIntegrationEvents();
                    if (!order.integrationEvents().isEmpty()) throw new AssertionError("integration events not cleared");
                }
            }
            """;

        var files = result.Files.Append(new EmittedFile("ClearEventsDriver.java", driver)).ToList();
        var r = TestSupport.CompileJava(files, "ClearEventsDriver");
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #2179: the root entity of an aggregate implements <c>koine.runtime.AggregateRoot&lt;ID&gt;</c>; a
    /// non-root nested entity does not. Compiled AND executed: the root is assignable to the marker.
    /// </summary>
    [Fact]
    public void Aggregate_root_implements_the_AggregateRoot_marker_at_runtime()
    {
        var result = new KoineCompiler().Compile("""
            context Shop {
              aggregate Ordering root Order {
                entity Order identified by OrderId {
                  customer: String
                  create open(customer: String) {}
                }
                entity Line identified by LineId {
                  sku: String
                }
              }
            }
            """, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        result.Files.ShouldContain(f => f.RelativePath == "koine/runtime/AggregateRoot.java");
        var line = result.Files.Single(f => f.RelativePath.EndsWith("shop/Line.java", StringComparison.Ordinal)).Contents;
        line.ShouldNotContain("AggregateRoot");

        const string driver = """
            import koine.generated.shop.Line;
            import koine.generated.shop.Order;
            import koine.generated.shop.OrderId;
            import koine.runtime.AggregateRoot;

            public class AggregateRootDriver {
                public static void main(String[] args) {
                    Order order = Order.open("ada");
                    AggregateRoot<OrderId> root = order;
                    if (!root.id().equals(order.id())) throw new AssertionError("id() must read the root identity");
                    if (AggregateRoot.class.isAssignableFrom(Line.class)) throw new AssertionError("a nested entity is not a root");
                }
            }
            """;

        var files = result.Files.Append(new EmittedFile("AggregateRootDriver.java", driver)).ToList();
        var r = TestSupport.CompileJava(files, "AggregateRootDriver");
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #2187: an integration event implements the runtime <c>IntegrationEvent</c> marker and is NOT part of the
    /// sealed <c>DomainEvent</c> sum; the entity's published list is typed on the marker. Compiled AND executed.
    /// </summary>
    [Fact]
    public void Integration_event_implements_the_IntegrationEvent_marker_at_runtime()
    {
        var result = new KoineCompiler().Compile("""
            context Shop {
              publishes OrderPlaced
              integration event OrderPlaced { at: Instant }
              aggregate Ordering root Order {
                event Opened { order: OrderId }
                entity Order identified by OrderId {
                  customer: String
                  command place {
                    emit Opened(order: id)
                    publish OrderPlaced(at: now)
                  }
                  create open(customer: String) {}
                }
              }
            }
            """, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var order = result.Files.Single(f => f.RelativePath.EndsWith("shop/Order.java", StringComparison.Ordinal)).Contents;
        order.ShouldContain("public java.util.List<koine.runtime.IntegrationEvent> integrationEvents()");

        const string driver = """
            import koine.generated.shop.DomainEvent;
            import koine.generated.shop.Order;
            import koine.generated.shop.OrderPlaced;
            import koine.runtime.IntegrationEvent;

            public class IntegrationEventDriver {
                public static void main(String[] args) {
                    Order order = Order.open("ada");
                    order.place();
                    IntegrationEvent published = order.integrationEvents().get(0);
                    if (!(published instanceof OrderPlaced)) throw new AssertionError("OrderPlaced expected");
                    if (DomainEvent.class.isAssignableFrom(OrderPlaced.class)) throw new AssertionError("an integration event is not a DomainEvent");
                    if (order.domainEvents().size() != 1) throw new AssertionError("only the domain event is recorded as one");
                }
            }
            """;

        var files = result.Files.Append(new EmittedFile("IntegrationEventDriver.java", driver)).ToList();
        var r = TestSupport.CompileJava(files, "IntegrationEventDriver");
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #2182: an entity with a factory can only be built through it (private constructor); an entity
    /// without one keeps its public constructor. Compiled AND executed, constructors read back by reflection.
    /// </summary>
    [Fact]
    public void Factory_entity_has_a_private_constructor_at_runtime()
    {
        var result = new KoineCompiler().Compile("""
            context Shop {
              aggregate Ordering root Order {
                entity Order identified by OrderId {
                  customer: String
                  create open(customer: String) {}
                }
                entity Line identified by LineId {
                  sku: String
                }
              }
            }
            """, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string driver = """
            import java.lang.reflect.Modifier;
            import koine.generated.shop.Line;
            import koine.generated.shop.Order;

            public class FactoryCtorDriver {
                public static void main(String[] args) {
                    if (Order.open("ada") == null) throw new AssertionError("the factory must build the entity");
                    for (var ctor : Order.class.getDeclaredConstructors())
                        if (!Modifier.isPrivate(ctor.getModifiers())) throw new AssertionError("Order constructor must be private");
                    for (var ctor : Line.class.getDeclaredConstructors())
                        if (!Modifier.isPublic(ctor.getModifiers())) throw new AssertionError("Line (no factory) keeps a public constructor");
                }
            }
            """;

        var files = result.Files.Append(new EmittedFile("FactoryCtorDriver.java", driver)).ToList();
        var r = TestSupport.CompileJava(files, "FactoryCtorDriver");
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #2186: the domain layer declares a <c>&lt;Context&gt;UnitOfWork</c> contract, and the infrastructure
    /// <c>UnitOfWork</c> implements it. Compiled AND executed: domain code holds the contract, reads a repository
    /// through it and commits.
    /// </summary>
    [Fact]
    public void Infrastructure_unit_of_work_satisfies_the_domain_contract_at_runtime()
    {
        const string src = """
            context Shop {
              aggregate Ordering root Order {
                repository { operations: getById, add }
                entity Order identified by OrderId {
                  customer: String
                  create open(customer: String) {}
                }
              }
            }
            """;
        var domainOnly = new KoineCompiler().Compile(src, new JavaEmitter());
        domainOnly.Success.ShouldBeTrue(string.Join("\n", domainOnly.Diagnostics.Select(d => d.ToString())));
        domainOnly.Files.ShouldContain(f => f.RelativePath.EndsWith("shop/ShopUnitOfWork.java", StringComparison.Ordinal));
        domainOnly.Files.ShouldNotContain(f => f.RelativePath.EndsWith("shop/UnitOfWork.java", StringComparison.Ordinal));

        var result = new KoineCompiler().Compile(
            src, new JavaEmitterProvider().Create(EmitterOptions.Empty with { Layers = "domain,infrastructure" }));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string driver = """
            import koine.generated.shop.Order;
            import koine.generated.shop.ShopUnitOfWork;
            import koine.generated.shop.UnitOfWork;

            public class UnitOfWorkDriver {
                public static void main(String[] args) throws Exception {
                    ShopUnitOfWork uow = new UnitOfWork();
                    Order order = Order.open("ada");
                    uow.orders().add(order);
                    if (uow.orders().getById(order.id()).isEmpty()) throw new AssertionError("the added order must be found");
                    uow.saveChanges().get();
                }
            }
            """;

        var files = result.Files.Append(new EmittedFile("UnitOfWorkDriver.java", driver)).ToList();
        var r = TestSupport.CompileJava(files, "UnitOfWorkDriver");
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #2190: a shared-kernel enum / value object is emitted once into <c>&lt;base&gt;.&lt;a&gt;__&lt;b&gt;.kernel</c>
    /// and both partner contexts use that single type. Compiled AND executed.
    /// </summary>
    [Fact]
    public void Shared_kernel_types_live_in_one_kernel_package_at_runtime()
    {
        var result = new KoineCompiler().Compile("""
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
            """, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string driver = """
            import java.math.BigDecimal;
            import koine.generated.sales.Price;
            import koine.generated.sales__shipping.kernel.Currency;
            import koine.generated.sales__shipping.kernel.Money;
            import koine.generated.shipping.Tariff;

            public class KernelDriver {
                public static void main(String[] args) {
                    Money money = new Money(BigDecimal.TEN, Currency.EUR);
                    Price price = new Price(money);
                    Tariff tariff = new Tariff(money, Currency.USD);
                    if (price.total() != money || tariff.cost() != money) throw new AssertionError("both contexts share the kernel Money");
                    if (!Money.class.getPackageName().equals("koine.generated.sales__shipping.kernel")) throw new AssertionError("wrong package");
                }
            }
            """;

        var files = result.Files.Append(new EmittedFile("KernelDriver.java", driver)).ToList();
        var r = TestSupport.CompileJava(files, "KernelDriver");
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>Issue #2195 — runtime behaviour: invariant rejection, regex match, a command guard and <c>distinctBy</c>.</summary>
    private const string BehaviourFixture = """
        context Billing {
          value Money {
            amount:   Decimal
            invariant amount >= 0 "a monetary amount cannot be negative"
          }
          value Email {
            raw: String
            invariant raw matches /^[^@]+@[^@]+$/ "invalid email address"
          }
          value Line {
            sku: String
          }
          value Basket {
            lines: List<Line>
            invariant lines.distinctBy(l => l.sku) "distinct lines only"
          }
          aggregate Invoicing root Invoice {
            repository { operations: getById, add, update }
            enum InvoiceStatus { Draft, Issued }
            entity Invoice identified by InvoiceId {
              total:  Money
              status: InvoiceStatus = Draft
              command issue {
                requires status == Draft "only a draft invoice can be issued"
                status -> Issued
              }
            }
          }
        }
        """;

    private const string BehaviourDriver = """
        import koine.generated.billing.*;
        import koine.runtime.DomainException;
        import java.math.BigDecimal;
        import java.util.List;

        public class Driver {
            static void rejects(Runnable r, String message) {
                try { r.run(); } catch (DomainException e) {
                    if (!e.getMessage().contains(message)) throw new IllegalStateException("wrong message: " + e.getMessage());
                    return;
                }
                throw new IllegalStateException("expected rejection: " + message);
            }
            public static void main(String[] args) {
                new Money(BigDecimal.ONE);
                rejects(() -> new Money(BigDecimal.ONE.negate()), "cannot be negative");
                new Email("a@b.c");
                rejects(() -> new Email("nope"), "invalid email");
                new Basket(List.of(new Line("a"), new Line("b")));
                rejects(() -> new Basket(List.of(new Line("a"), new Line("a"))), "distinct lines");
                Invoice inv = new Invoice(InvoiceId.generate(), new Money(BigDecimal.TEN));
                inv.issue();
                rejects(inv::issue, "only a draft");
                System.out.println("behaviour ok");
            }
        }
        """;

    [Fact]
    public void Emitted_java_executes_invariants_guards_and_distinctBy()
    {
        var result = new KoineCompiler().Compile(BehaviourFixture, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.RunJava(result.Files, BehaviourDriver);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
        r.Output.ShouldContain("behaviour ok");
    }

    /// <summary>Issue #2180 — a stale write to a <c>versioned</c> aggregate is rejected by its in-memory repository.</summary>
    [Fact]
    public void Versioned_aggregate_rejects_a_stale_update_at_runtime()
    {
        const string model = """
            context Lending {
              aggregate Lending root Loan versioned {
                repository { operations: getById, add, update }
                entity Loan identified by LoanId {
                  title: String
                }
              }
            }
            """;
        const string driver = """
            import koine.generated.lending.*;
            import koine.runtime.ConcurrencyConflictException;

            public class Driver {
                public static void main(String[] args) {
                    InMemoryLoanRepository repo = new InMemoryLoanRepository();
                    Loan loan = new Loan(LoanId.generate(), "Dune");
                    repo.add(loan);
                    if (loan.version() != 0) throw new IllegalStateException("fresh version");
                    repo.update(loan, 0);
                    if (loan.version() != 1) throw new IllegalStateException("bumped version");
                    try {
                        repo.update(loan, 0);
                    } catch (ConcurrencyConflictException e) {
                        if (e.expectedVersion() != 0 || e.actualVersion() != 1) throw new IllegalStateException("versions");
                        System.out.println("conflict ok");
                        return;
                    }
                    throw new IllegalStateException("expected a conflict");
                }
            }
            """;
        var result = new KoineCompiler().Compile(
            model, new JavaEmitterProvider().Create(EmitterOptions.Empty with { Layers = "domain,infrastructure" }));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.RunJava(result.Files, driver);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
        r.Output.ShouldContain("conflict ok");
    }

    /// <summary>Issue #2183 — specifications: static predicates, a spec call in an invariant, a spec referencing a spec.</summary>
    [Fact]
    public void Specifications_execute_at_runtime()
    {
        const string model = """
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
        const string driver = """
            import koine.generated.shop.*;
            import java.math.BigDecimal;

            public class Driver {
                public static void main(String[] args) {
                    Discount free = new Discount(new BigDecimal("150"), BigDecimal.ZERO);
                    Discount paid = new Discount(new BigDecimal("150"), BigDecimal.TEN);
                    if (!ShopSpecifications.isFree(free)) throw new IllegalStateException("free");
                    if (ShopSpecifications.isFree(paid)) throw new IllegalStateException("paid");
                    if (!ShopSpecifications.isBigFree(free)) throw new IllegalStateException("bigFree");
                    if (ShopSpecifications.isBigFree(new Discount(BigDecimal.ONE, BigDecimal.ZERO))) throw new IllegalStateException("small");
                    new Order(free);
                    System.out.println("specs ok");
                }
            }
            """;
        var result = new KoineCompiler().Compile(model, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.RunJava(result.Files, driver);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
        r.Output.ShouldContain("specs ok");
    }

    /// <summary>Issue #2177 — a <c>matches</c> guard is timeout-bounded: a catastrophic pattern fails fast instead of hanging.</summary>
    [Fact]
    public void Regex_match_is_timeout_bounded_at_runtime()
    {
        const string model = """
            context Shop {
              value Code {
                raw: String
                invariant raw matches /^[A-Z]{3}$/ "bad code"
              }
              value Evil {
                raw: String
                invariant raw matches /^(a+)+$/ "bad evil"
              }
            }
            """;
        const string driver = """
            import koine.generated.shop.*;
            import koine.runtime.DomainException;
            import koine.runtime.KoineRegex;

            public class Driver {
                public static void main(String[] args) {
                    new Code("ABC");
                    try { new Code("abc"); throw new IllegalStateException("expected rejection"); }
                    catch (DomainException e) { }
                    String hostile = "a".repeat(5000) + "!";
                    long start = System.nanoTime();
                    try {
                        KoineRegex.matches("^(a+)+$", hostile, 150);
                        throw new IllegalStateException("expected a timeout");
                    } catch (KoineRegex.MatchTimeoutException e) { }
                    if ((System.nanoTime() - start) / 1_000_000L > 5000) throw new IllegalStateException("not bounded");
                    System.out.println("regex ok");
                }
            }
            """;
        var result = new KoineCompiler().Compile(model, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.RunJava(result.Files, driver);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
        r.Output.ShouldContain("regex ok");
    }

    /// <summary>Issue #2254 (b) — a failed store write must not leave the aggregate's version bumped.</summary>
    [Fact]
    public void Versioned_update_does_not_advance_the_version_when_the_write_fails()
    {
        const string model = """
            context Lending {
              aggregate Lending root Loan versioned {
                repository { operations: getById, add, update }
                entity Loan identified by LoanId {
                  title: String
                }
              }
            }
            """;
        const string driver = """
            import koine.generated.lending.*;
            import koine.runtime.AggregateStore;
            import koine.runtime.InMemoryStore;

            public class Driver {
                public static void main(String[] args) {
                    InMemoryStore<LoanId, Loan> inner = new InMemoryStore<>(Loan::id);
                    AggregateStore<LoanId, Loan> failing = new AggregateStore<>() {
                        public java.util.Optional<Loan> get(LoanId id) { return inner.get(id); }
                        public void add(Loan a) { inner.add(a); }
                        public void update(Loan a) { throw new IllegalStateException("disk full"); }
                        public void remove(LoanId id) { inner.remove(id); }
                        public java.util.List<Loan> all() { return inner.all(); }
                    };
                    InMemoryLoanRepository repo = new InMemoryLoanRepository(failing);
                    Loan loan = new Loan(LoanId.generate(), "Dune");
                    repo.add(loan);
                    try { repo.update(loan, 0); throw new IllegalArgumentException("expected the write to fail"); }
                    catch (IllegalStateException e) { if (!e.getMessage().equals("disk full")) throw e; }
                    if (loan.version() != 0) throw new IllegalArgumentException("version advanced on a failed write: " + loan.version());
                    System.out.println("rollback ok");
                }
            }
            """;
        var result = new KoineCompiler().Compile(
            model, new JavaEmitterProvider().Create(EmitterOptions.Empty with { Layers = "domain,infrastructure" }));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.RunJava(result.Files, driver);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
        r.Output.ShouldContain("rollback ok");
    }

    /// <summary>Issue #2254 (c) — a huge per-call timeout is clamped instead of overflowing into an instant deadline.</summary>
    [Fact]
    public void Regex_timeout_does_not_overflow_for_a_huge_value()
    {
        const string model = """
            context Shop {
              value Code {
                raw: String
                invariant raw matches /^[A-Z]{3}$/ "bad code"
              }
            }
            """;
        const string driver = """
            import koine.runtime.KoineRegex;

            public class Driver {
                public static void main(String[] args) {
                    if (!KoineRegex.matches("^[A-Z]{3}$", "ABC", Long.MAX_VALUE)) throw new IllegalStateException("max");
                    if (!KoineRegex.matches("^[A-Z]{3}$", "ABC", Long.MAX_VALUE / 1_000_000L + 1)) throw new IllegalStateException("wrap");
                    System.out.println("clamp ok");
                }
            }
            """;
        var result = new KoineCompiler().Compile(model, new JavaEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.RunJava(result.Files, driver);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
        r.Output.ShouldContain("clamp ok");
    }

    /// <summary>Issue #2254 (a) — a separator-variant of <c>version</c> collides with the generated token and is rejected.</summary>
    [Fact]
    public void Versioned_root_rejects_an_underscore_variant_of_the_version_member()
    {
        const string model = """
            context Lending {
              aggregate Lending root Loan versioned {
                entity Loan identified by LoanId {
                  _version: Int
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(model, new JavaEmitter());
        result.Diagnostics.ShouldContain(d => d.Code == DiagnosticCodes.ReservedVersionMember);
    }
}
