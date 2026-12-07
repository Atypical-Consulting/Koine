using System.Diagnostics;
using System.Reflection;
using System.Text;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Cross-emitter BEHAVIORAL conformance: for a small corpus of <c>.koi</c> models the C# and
/// TypeScript backends must AGREE on observable domain semantics — for the same input, both must
/// either accept it (no invariant violation) or reject it (a <c>DomainInvariantViolation*</c> is
/// thrown). Per-backend snapshots can prove each emitter is stable, but only running the SAME model
/// through BOTH targets can prove they encode the SAME domain.
/// </summary>
/// <remarks>
/// <para>
/// Each <see cref="Scenario"/> is expressed twice — once as a C# expression, once as a TypeScript
/// expression — that exercises the emitted domain and returns <c>true</c> when the operation was
/// accepted. The harness:
/// </para>
/// <list type="number">
///   <item>emits C# for the model, injects a generated driver, compiles it in-memory with Roslyn
///   (the existing meta-test plumbing) and invokes the driver via reflection to get accept/reject
///   per scenario;</item>
///   <item>emits TypeScript for the same model, writes a generated driver module, transpiles
///   everything with <c>tsc</c> and runs the driver under <c>node</c> (an ESM resolve hook supplies
///   the <c>.js</c> extension the emitted extensionless imports omit), reading accept/reject from
///   stdout;</item>
///   <item>asserts, per scenario, that the C# outcome, the TypeScript outcome, and the declared
///   expected outcome all agree.</item>
/// </list>
/// <para>
/// The C# half always runs (Roslyn ships with the test host). The TypeScript half needs a Node +
/// <c>tsc</c> toolchain; when none is present locally the TS comparison is funneled through
/// <see cref="TestSupport.RequireOrSkip"/>, which reports the test as <c>Skipped</c> (not a false
/// Passed) so <c>dotnet test</c> stays green without a Node toolchain — but the C#-vs-expected
/// assertions still run first, and a real cross-emitter divergence is asserted whenever the toolchain
/// IS present (as it is in CI, which also sets <c>KOINE_REQUIRE_CONFORMANCE</c> to make a missing
/// toolchain a hard <c>Failed</c>). It NEVER silently passes a genuine mismatch.
/// </para>
/// </remarks>
public class CrossEmitterConformanceTests
{
    private const string NoToolchainNotice =
        "No Node/TypeScript toolchain (tsc + node) available locally; the TypeScript " +
        "half of the cross-emitter comparison was not run. The C#-vs-expected outcomes were still " +
        "asserted. Install Node + TypeScript (or set KOINE_TSC) — CI runs the full comparison.";

    private const string NoPythonToolchainNotice =
        "No mypy toolchain available locally; the Python half of the cross-emitter comparison was not " +
        "run. The C# (and, where available, TypeScript) outcomes were still asserted. Install mypy " +
        "(or set KOINE_MYPY) — CI runs the full comparison.";

    private const string NoKotlinToolchainNotice =
        "No kotlinc toolchain available locally; the Kotlin half of the cross-emitter comparison was not " +
        "run. The C# (and, where available, TypeScript/Python) outcomes were still asserted. Install kotlinc " +
        "(or set KOINE_KOTLINC) — CI runs the full comparison.";

    private const string NoJavaToolchainNotice =
        "No usable JDK 17+ toolchain (javac >= 17) available locally; the Java half of the cross-emitter " +
        "comparison was not run. Install a JDK 17+ (or set KOINE_JAVAC) — CI runs the full comparison.";

    private const string NoRustToolchainNotice =
        "No cargo toolchain available locally; the Rust half of the cross-emitter comparison was not " +
        "run. Install a Rust toolchain (or set KOINE_CARGO) — CI runs the full comparison.";

    private const string NoPhpToolchainNotice =
        "No phpstan toolchain available locally; the PHP half of the cross-emitter comparison was not " +
        "run. Install phpstan (or set KOINE_PHPSTAN) — CI runs the full comparison.";

    private const string NoPhpInterpreterNotice =
        "No PHP interpreter available locally; the PHP syntax check (php -l) was not run. Install PHP " +
        "(or set KOINE_PHP) — CI runs the full comparison.";

    // ---- The corpus -----------------------------------------------------------------------------

    /// <summary>
    /// A value object whose constructor enforces an invariant. The simplest cross-emitter contract:
    /// the same numeric input must be accepted or rejected identically by both backends.
    /// </summary>
    private const string MoneyModel = """
        context Sales {
          value Money {
            amount: Int
            invariant amount >= 0 "an amount cannot be negative"
          }
        }
        """;

    /// <summary>
    /// An aggregate with a state-machine command that BOTH guards a precondition AND raises a domain
    /// event (the rec #2 event-raising case). Exercises: factory invariant, command guard accept,
    /// command guard reject, and that a successful command records exactly one event in both targets.
    /// </summary>
    private const string OrderModel = """
        context Sales {
          enum OrderStatus { Draft, Placed }

          aggregate Order root Order {
            event OrderPlaced {
              lineCount: Int
            }

            entity Order identified by OrderId {
              lineCount: Int
              status:    OrderStatus = Draft

              invariant lineCount >= 1 "an order must have at least one line"

              command place {
                requires status == Draft "only a draft order can be placed"
                status -> Placed
                emit OrderPlaced(lineCount: lineCount)
              }
            }
          }
        }
        """;

    /// <summary>
    /// A command that BOTH returns a <c>result</c> AND <c>emit</c>s a domain event whose payload
    /// reuses that result (<c>tax</c>) ALONGSIDE a sibling argument whose rendering shares the
    /// result's prefix (<c>taxRate</c>). This is the result/emit hoisting case (issue #60) plus the
    /// regression guard for the substring-splice bug found in review: the hoist must rewrite only
    /// the whole-argument match (<c>tax</c> → the hoisted local) and leave <c>taxRate</c> intact. A
    /// blind substring replace would emit <c>__resultRate</c> and the generated code would not
    /// compile — so this fixture fails the harness in BOTH backends if the bug ever returns.
    /// </summary>
    private const string QuoteModel = """
        context Sales {
          event Quoted {
            amount: Int
            rate:   Int
          }

          aggregate Order root Order {
            entity Order identified by OrderId {
              tax:     Int = 0
              taxRate: Int = 0

              command quote(): Int {
                emit Quoted(amount: tax, rate: taxRate)
                result tax
              }
            }
          }
        }
        """;

    /// <summary>
    /// A read model (R12.3) projected from an entity, exercising the CQRS application layer's runtime
    /// behavior: the projection mapper copies direct fields (<c>id</c>, <c>status</c>) and computes a
    /// derived field (<c>lineCount = lines.count</c>). Both backends must produce the SAME projected
    /// value — the read-model parity case. The service/use-case interface and the query DTO are
    /// interface-only (no runtime behavior) so they are locked by the snapshot + tsc-compile alone;
    /// the projection mapper is the one CQRS construct that CAN be behaviorally exercised, so it is.
    /// </summary>
    private const string ReadModelModel = """
        context Sales {
          enum OrderStatus { Draft, Placed }

          value OrderLine {
            sku:      String
            quantity: Int
            invariant quantity >= 1 "a line needs at least one unit"
          }

          aggregate Order root Order {
            entity Order identified by OrderId {
              lines:  List<OrderLine>
              status: OrderStatus = Draft
            }
          }

          readmodel OrderSummary from Order {
            id
            status
            lineCount: Int = lines.count
          }
        }
        """;

    /// <summary>
    /// A reusable specification (R10.1) and a stateless domain service (R10.2), exercising the
    /// behavioral layer's runtime: the <c>large</c> spec is a boolean predicate over an order's
    /// subtotal, and the service's pure <c>net</c> operation computes <c>subtotal - discount</c>.
    /// Both backends must agree — the spec must return the SAME truth value and the operation the SAME
    /// computed number for the same order. These are the R10 parity cases (the only behavioral CQRS
    /// counterpart not yet covered cross-emitter).
    /// </summary>
    private const string BehaviorModel = """
        context Pricing {
          value Order {
            subtotal: Int
            discount: Int
            invariant subtotal >= 0 "a subtotal cannot be negative"
          }

          spec large on Order = subtotal >= 100

          service PricingService {
            operation net(order: Order): Int = order.subtotal - order.discount
          }
        }
        """;

    public static IEnumerable<object[]> Corpus()
    {
        yield return ["Money invariant", MoneyModel, MoneyScenarios()];
        yield return ["Order command + event", OrderModel, OrderScenarios()];
        yield return ["Quote result + emit hoist (prefix-safe)", QuoteModel, QuoteScenarios()];
        yield return ["Read-model projection mapper", ReadModelModel, ReadModelScenarios()];
        yield return ["Specification + domain service", BehaviorModel, BehaviorScenarios()];
    }

    /// <summary>
    /// The <c>large</c> spec and the <c>net</c> domain-service operation. An order of subtotal 150
    /// satisfies <c>large</c>; one of subtotal 50 does not — both backends must agree on the predicate.
    /// The service's <c>net</c> must compute <c>subtotal - discount</c> identically. A scenario is
    /// ACCEPTED only when the backend's spec/operation outcome matches the asserted expectation, so an
    /// accept means C# and TS computed the SAME behavioral result.
    /// </summary>
    private static IReadOnlyList<Scenario> BehaviorScenarios()
    {
        const string tsImports =
            "import { Order } from './Pricing/value-objects/Order';\n" +
            "import { isLarge } from './Pricing/specifications/PricingSpecifications';\n" +
            "import { PricingService } from './Pricing/services/PricingService';";

        return
        [
            // Specification: subtotal 150 is large.
            new("large(subtotal=150) is true", Accept: true,
                Cs: "{ var o = new Pricing.Order(150, 10); " +
                    "if (!Pricing.PricingSpecifications.Large(o)) throw new System.Exception(\"expected large\"); }",
                Ts: "{ const o = new Order(150, 10); " +
                    "if (!isLarge(o)) throw new Error('expected large'); }",
                TsImports: tsImports,
                CsIsStatement: true,
                TsIsStatement: true),

            // Specification: subtotal 50 is NOT large (assert the false branch agrees).
            new("large(subtotal=50) is false", Accept: true,
                Cs: "{ var o = new Pricing.Order(50, 10); " +
                    "if (Pricing.PricingSpecifications.Large(o)) throw new System.Exception(\"expected not large\"); }",
                Ts: "{ const o = new Order(50, 10); " +
                    "if (isLarge(o)) throw new Error('expected not large'); }",
                TsImports: tsImports,
                CsIsStatement: true,
                TsIsStatement: true),

            // Domain service: net = subtotal - discount = 150 - 10 = 140 in both targets.
            new("net(order) computes subtotal - discount = 140", Accept: true,
                Cs: "{ var o = new Pricing.Order(150, 10); " +
                    "if (new Pricing.PricingService().Net(o) != 140) throw new System.Exception(\"wrong net\"); }",
                Ts: "{ const o = new Order(150, 10); " +
                    "if (new PricingService().net(o) !== 140) throw new Error('wrong net'); }",
                TsImports: tsImports,
                CsIsStatement: true,
                TsIsStatement: true),
        ];
    }

    /// <summary>
    /// Project an Order with two lines to an OrderSummary; the derived <c>lineCount</c> must be 2 in
    /// both targets, and the direct <c>status</c> must round-trip. A wrong projection (e.g. mapping
    /// the wrong field or miscounting) is REJECTED — so accept means both backends projected the same
    /// values from the same Order.
    /// </summary>
    private static IReadOnlyList<Scenario> ReadModelScenarios()
    {
        const string tsImports =
            "import { Order } from './Sales/Order';\n" +
            "import { OrderIdNew } from './Sales/value-objects/OrderId';\n" +
            "import { OrderLine } from './Sales/value-objects/OrderLine';\n" +
            "import { OrderStatus } from './Sales/enums/OrderStatus';\n" +
            "import { OrderSummaryProjection } from './Sales/read-models/OrderSummary';";

        return
        [
            new("projection computes lineCount=2 and carries status", Accept: true,
                Cs: "{ var id = Sales.OrderId.New(); " +
                    "var lines = new System.Collections.Generic.List<Sales.OrderLine> { new Sales.OrderLine(\"a\", 1), new Sales.OrderLine(\"b\", 3) }; " +
                    "var o = new Sales.Order(id, lines); " +
                    "var rm = Sales.OrderSummaryProjection.ToOrderSummary(o); " +
                    "if (rm.LineCount != 2) throw new System.Exception(\"wrong count\"); " +
                    "if (rm.Status != Sales.OrderStatus.Draft) throw new System.Exception(\"wrong status\"); " +
                    "if (!rm.Id.Equals(id)) throw new System.Exception(\"wrong id\"); }",
                Ts: "{ const id = OrderIdNew(); " +
                    "const lines = [new OrderLine('a', 1), new OrderLine('b', 3)]; " +
                    "const o = new Order(id, lines); " +
                    "const rm = OrderSummaryProjection(o); " +
                    "if (rm.lineCount !== 2) throw new Error('wrong count'); " +
                    "if (rm.status !== OrderStatus.Draft) throw new Error('wrong status'); " +
                    "if (!rm.id.equals(id)) throw new Error('wrong id'); }",
                TsImports: tsImports,
                CsIsStatement: true,
                TsIsStatement: true),
        ];
    }

    /// <summary>Money(amount): accepted iff amount &gt;= 0.</summary>
    private static IReadOnlyList<Scenario> MoneyScenarios() =>
    [
        new("Money(0) accepted", Accept: true,
            Cs: "new Sales.Money(0)",
            Ts: "new Money(0)",
            TsImports: "import { Money } from './Sales/value-objects/Money';"),
        new("Money(5) accepted", Accept: true,
            Cs: "new Sales.Money(5)",
            Ts: "new Money(5)",
            TsImports: "import { Money } from './Sales/value-objects/Money';"),
        new("Money(-1) rejected", Accept: false,
            Cs: "new Sales.Money(-1)",
            Ts: "new Money(-1)",
            TsImports: "import { Money } from './Sales/value-objects/Money';"),
    ];

    /// <summary>
    /// Order construction + the <c>place</c> command. The "place records one event" scenario asserts
    /// the event-raising parity from rec #2: a successful command must leave exactly one domain event
    /// recorded in BOTH targets (the expression evaluates to that boolean, which must be <c>true</c>).
    /// </summary>
    private static IReadOnlyList<Scenario> OrderScenarios()
    {
        // In C# the identity factory is a static `OrderId.New()`; in TS it is a standalone function
        // `OrderIdNew()` (emitted alongside the OrderId class) — both mint a fresh identity.
        const string tsImports =
            "import { Order } from './Sales/Order';\n" +
            "import { OrderIdNew } from './Sales/value-objects/OrderId';";

        return
        [
            // Factory/constructor invariant: an order needs at least one line.
            new("Order(1 line) accepted", Accept: true,
                Cs: "new Sales.Order(Sales.OrderId.New(), 1)",
                Ts: "new Order(OrderIdNew(), 1)",
                TsImports: tsImports),
            new("Order(0 lines) rejected", Accept: false,
                Cs: "new Sales.Order(Sales.OrderId.New(), 0)",
                Ts: "new Order(OrderIdNew(), 0)",
                TsImports: tsImports),

            // Command guard: a Draft order can be placed; a non-Draft order cannot.
            new("place() on Draft accepted", Accept: true,
                Cs: "{ var o = new Sales.Order(Sales.OrderId.New(), 1); o.Place(); }",
                Ts: "{ const o = new Order(OrderIdNew(), 1); o.place(); }",
                TsImports: tsImports,
                CsIsStatement: true,
                TsIsStatement: true),
            new("place() twice rejected", Accept: false,
                Cs: "{ var o = new Sales.Order(Sales.OrderId.New(), 1); o.Place(); o.Place(); }",
                Ts: "{ const o = new Order(OrderIdNew(), 1); o.place(); o.place(); }",
                TsImports: tsImports,
                CsIsStatement: true,
                TsIsStatement: true),

            // Event-raising parity (rec #2): a successful place() records exactly one domain event.
            new("place() records exactly one event", Accept: true,
                Cs: "{ var o = new Sales.Order(Sales.OrderId.New(), 1); o.Place(); " +
                    "if (o.DomainEvents.Count != 1) throw new System.Exception(\"expected one event\"); }",
                Ts: "{ const o = new Order(OrderIdNew(), 1); o.place(); " +
                    "if (o.domainEvents.length !== 1) throw new Error('expected one event'); }",
                TsImports: tsImports,
                CsIsStatement: true,
                TsIsStatement: true),
        ];
    }

    /// <summary>
    /// The <c>quote</c> command (result + emit reusing <c>tax</c>, beside the prefix-sharing sibling
    /// <c>taxRate</c>). The scenario reads BOTH event payload fields back: the hoisted result must
    /// flow into <c>amount</c> while <c>rate</c> keeps the un-rewritten <c>taxRate</c>. A
    /// substring-splice regression would emit uncompilable code or the wrong <c>rate</c>: the C#
    /// half (Roslyn) catches it on every run, and the TypeScript half catches it whenever the
    /// Node/tsc toolchain is present (CI). The unconditional TS guard is the text-shape unit test in
    /// <c>TypeScriptCommandReturnTests</c>.
    /// </summary>
    private static IReadOnlyList<Scenario> QuoteScenarios()
    {
        const string tsImports =
            "import { Order } from './Sales/Order';\n" +
            "import { OrderIdNew } from './Sales/value-objects/OrderId';\n" +
            "import { Quoted } from './Sales/events/Quoted';";

        return
        [
            // The returned result is `tax`; the event records `amount: tax` (hoisted) and
            // `rate: taxRate` (NOT hoisted). All three must read back uncorrupted in both targets.
            new("quote() returns tax and records both args uncorrupted", Accept: true,
                Cs: "{ var o = new Sales.Order(Sales.OrderId.New(), 5, 2); var r = o.Quote(); " +
                    "if (r != 5) throw new System.Exception(\"wrong result\"); " +
                    "var ev = (Sales.Quoted)o.DomainEvents[0]; " +
                    "if (ev.Amount != 5 || ev.Rate != 2) throw new System.Exception(\"payload corrupted\"); }",
                Ts: "{ const o = new Order(OrderIdNew(), 5, 2); const r = o.quote(); " +
                    "if (r !== 5) throw new Error('wrong result'); " +
                    "const ev = o.domainEvents[0] as Quoted; " +
                    "if (ev.amount !== 5 || ev.rate !== 2) throw new Error('payload corrupted'); }",
                TsImports: tsImports,
                CsIsStatement: true,
                TsIsStatement: true),
        ];
    }

    // ---- The test -------------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(Corpus))]
    public void Csharp_and_typescript_agree_on_domain_semantics(
        string name, string koi, IReadOnlyList<Scenario> scenarios)
    {
        _ = name; // surfaced in the test display name only.

        bool[] csOutcomes = RunCsharp(koi, scenarios);
        TsRun ts = RunTypeScript(koi, scenarios);

        for (int i = 0; i < scenarios.Count; i++)
        {
            Scenario s = scenarios[i];

            // 1) C# must match the declared expected outcome.
            (csOutcomes[i] == s.Accept).ShouldBeTrue($"C#: scenario '{s.Name}' expected {Verb(s.Accept)} but got {Verb(csOutcomes[i])}.");

            // 2) When the TS toolchain ran, TS must match C# (the cross-emitter assertion).
            if (ts.ToolchainAvailable)
            {
                (ts.Outcomes[i] == csOutcomes[i]).ShouldBeTrue($"CROSS-EMITTER DIVERGENCE on '{s.Name}': C# {Verb(csOutcomes[i])} but " +
                    $"TypeScript {Verb(ts.Outcomes[i])} the same input.");
            }
        }

        // The C#-vs-expected assertions above always run; only the cross-emitter (TypeScript) half
        // needs the toolchain. Funnel the absence through RequireOrSkip AFTER them, so a missing
        // toolchain reports the test as Skipped (or, under KOINE_REQUIRE_CONFORMANCE, fails) without
        // ever weakening the C# guarantee.
        TestSupport.RequireOrSkip(ts.ToolchainAvailable, NoToolchainNotice);
    }

    /// <summary>
    /// Issue #834 regression net: the canonical plain value-object arithmetic case —
    /// <c>combined: Money = base + base</c> and <c>diff: Money = base - base</c> over a non-quantity
    /// <c>Money</c> — must emit compiling / type-checking code on C#, TypeScript, AND Python in one
    /// place (PHP already proves this in <c>PhpConformanceTests</c>). The C# half always runs (Roslyn
    /// ships with the test host); the TS (<c>tsc</c>) and Python (<c>mypy --strict</c>) halves assert
    /// when their toolchain is present and are otherwise skipped — never a false pass on a missing
    /// toolchain, always a real assertion where one exists (as in CI). A regression on any of the
    /// three demand-driven operators (<c>operator +/-</c>, <c>add/subtract</c>, <c>__add__/__sub__</c>)
    /// is caught here.
    /// </summary>
    [Fact]
    public void Plain_value_object_arithmetic_compiles_across_targets()
    {
        const string koi = """
            context Shop {
              value Money {
                amount: Decimal
                invariant amount >= 0 "an amount cannot be negative"
              }
              value Line {
                base: Money
                combined: Money = base + base
                diff: Money = base - base
              }
            }
            """;

        // C#: emit + Roslyn compile. Always runs and always asserts (the strongest guarantee).
        CompileResult cs = new KoineCompiler().Compile(koi, new CSharpEmitter());
        cs.Success.ShouldBeTrue("C# emit failed:\n" + string.Join("\n", cs.Diagnostics.Select(d => d.ToString())));
        var (asm, csErrors) = TestSupport.Compile(cs.Files.ToList());
        (asm is not null).ShouldBeTrue("generated C# (plain VO arithmetic) failed to compile:\n" + string.Join("\n", csErrors));

        // TypeScript: emit + tsc --strict, asserted when the Node/tsc toolchain is present.
        CompileResult ts = new KoineCompiler().Compile(koi, new TypeScriptEmitter());
        ts.Success.ShouldBeTrue("TS emit failed:\n" + string.Join("\n", ts.Diagnostics.Select(d => d.ToString())));
        TestSupport.TypeScriptCheck tsCheck = TestSupport.TypeCheckTypeScript(ts.Files);
        if (tsCheck.ToolchainAvailable)
        {
            tsCheck.Ok.ShouldBeTrue("plain VO arithmetic should type-check under tsc --strict:\n" + string.Join("\n", tsCheck.Errors));
        }

        // Python: emit + mypy --strict, asserted when the mypy toolchain is present.
        CompileResult py = new KoineCompiler().Compile(koi, new PythonEmitter());
        py.Success.ShouldBeTrue("Python emit failed:\n" + string.Join("\n", py.Diagnostics.Select(d => d.ToString())));
        TestSupport.PythonCheck pyCheck = TestSupport.TypeCheckPython(py.Files);
        if (pyCheck.ToolchainAvailable)
        {
            pyCheck.Ok.ShouldBeTrue("plain VO arithmetic should type-check under mypy --strict:\n" + string.Join("\n", pyCheck.Errors));
        }

        // Kotlin: emit + kotlinc, asserted when the Kotlin toolchain is present. The `base + base` /
        // `base - base` lowers to the demand-driven `operator fun plus`/`minus` the Kotlin value-object slice
        // emits (a plain-VO-arithmetic path the billing/values templates don't hit).
        CompileResult kt = new KoineCompiler().Compile(koi, new KotlinEmitter());
        kt.Success.ShouldBeTrue("Kotlin emit failed:\n" + string.Join("\n", kt.Diagnostics.Select(d => d.ToString())));
        TestSupport.KotlinCheck ktCheck = TestSupport.CompileKotlin(kt.Files);
        if (ktCheck.ToolchainAvailable)
        {
            ktCheck.Ok.ShouldBeTrue("plain VO arithmetic should type-check under kotlinc:\n" + string.Join("\n", ktCheck.Errors));
        }

        // The C# half always asserts above; the TS, Python, and Kotlin halves only assert when their toolchain
        // ran. Funnel each absence through RequireOrSkip AFTER the assertions (mirrors the Theory and
        // satisfies the NoSilentToolchainGate meta-test) so a missing toolchain reports Skipped — or, under
        // KOINE_REQUIRE_CONFORMANCE, Failed — instead of silently passing.
        TestSupport.RequireOrSkip(tsCheck.ToolchainAvailable, NoToolchainNotice);
        TestSupport.RequireOrSkip(pyCheck.ToolchainAvailable, NoPythonToolchainNotice);
        TestSupport.RequireOrSkip(ktCheck.ToolchainAvailable, NoKotlinToolchainNotice);
    }

    /// <summary>
    /// Issue #1866/#1875 — the cross-target guard against the next target drifting out of the
    /// numeric-reconciliation family again (the exact failure mode #1344 → #1732 → #1548/#1615 →
    /// #1761 → #1762 → #1829 → #1511 → #1866 → #1875 kept repeating). Compiles ONE Int-into-Decimal
    /// <c>result</c>/payload model through every code emitter that reconciles this pair of call sites
    /// TODAY, asserting each one's own widening idiom is present and, where a toolchain is available,
    /// that the emitted code actually compiles/type-checks.
    /// <para><b>Covers all seven code emitters</b>: C# needs no widening at all (a built-in implicit
    /// <c>long</c>-to-<c>decimal</c> conversion makes it genuinely decimal-transparent), Rust was
    /// fixed at #1511 (the reference implementation), Java and Kotlin are fixed by #1866 (PR #1872),
    /// and TypeScript, Python, and PHP are fixed by #1875 — the follow-up #1866 itself filed after
    /// discovering, while building this very guard, that those three targets had the IDENTICAL
    /// unreconciled gap despite #1866's own "Non-goals" section originally assuming they were
    /// "already covered, or Decimal-transparent" (a real <c>tsc --strict</c> run against the emitted
    /// TypeScript proved that assumption wrong: TS2322/TS2345 "number is not assignable to
    /// Decimal").</para>
    /// </summary>
    [Fact]
    public void Result_and_payload_int_decimal_reconciliation_agrees_across_reconciled_targets()
    {
        const string koi =
            "context Billing {\n" +
            "  event Charged { amount: Decimal }\n" +
            "  entity Invoice identified by InvoiceId {\n" +
            "    tax: Int\n" +
            "    command chargeC: Decimal {\n" +
            "      result tax\n" +
            "    }\n" +
            "    command raiseCharge {\n" +
            "      emit Charged(amount: tax)\n" +
            "    }\n" +
            "  }\n" +
            "}\n";

        // C#: always runs and always asserts — genuinely decimal-transparent, no widening idiom to pin.
        CompileResult cs = new KoineCompiler().Compile(koi, new CSharpEmitter());
        cs.Success.ShouldBeTrue("C# emit failed:\n" + string.Join("\n", cs.Diagnostics.Select(d => d.ToString())));
        var (asm, csErrors) = TestSupport.Compile(cs.Files.ToList());
        (asm is not null).ShouldBeTrue("C# result/payload reconciliation model failed to compile:\n" + string.Join("\n", csErrors));

        // Rust: emit + cargo check, asserted when the toolchain is present (#1511's own widening idiom).
        CompileResult rs = new KoineCompiler().Compile(koi, new RustEmitter());
        rs.Success.ShouldBeTrue("Rust emit failed:\n" + string.Join("\n", rs.Diagnostics.Select(d => d.ToString())));
        var rustInvoice = rs.Files.Single(f => f.RelativePath.EndsWith("billing.rs", StringComparison.Ordinal)).Contents;
        rustInvoice.ShouldContain("Ok(Decimal::from(self.tax))");
        rustInvoice.ShouldContain("Decimal::from(self.tax)");
        TestSupport.RustCheck rsCheck = TestSupport.CompileRust(rs.Files);
        if (rsCheck.ToolchainAvailable)
        {
            rsCheck.Ok.ShouldBeTrue("Rust result/payload reconciliation should compile under cargo check:\n" + string.Join("\n", rsCheck.Errors));
        }

        // Java: emit + javac, asserted when the toolchain is present (#1866's widening idiom).
        CompileResult java = new KoineCompiler().Compile(koi, new JavaEmitter());
        java.Success.ShouldBeTrue("Java emit failed:\n" + string.Join("\n", java.Diagnostics.Select(d => d.ToString())));
        var javaInvoice = java.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents;
        javaInvoice.ShouldContain("java.math.BigDecimal.valueOf(this.tax)");
        TestSupport.JavaCheck javaCheck = TestSupport.CompileJava(java.Files);
        if (javaCheck.ToolchainAvailable)
        {
            javaCheck.Ok.ShouldBeTrue("Java result/payload reconciliation should compile under javac:\n" + string.Join("\n", javaCheck.Errors));
        }

        // Kotlin: emit + kotlinc, asserted when the toolchain is present (#1866's widening idiom).
        CompileResult kotlin = new KoineCompiler().Compile(koi, new KotlinEmitter());
        kotlin.Success.ShouldBeTrue("Kotlin emit failed:\n" + string.Join("\n", kotlin.Diagnostics.Select(d => d.ToString())));
        var kotlinInvoice = kotlin.Files.Single(f => f.RelativePath.EndsWith("Invoice.kt", StringComparison.Ordinal)).Contents;
        kotlinInvoice.ShouldContain("java.math.BigDecimal.valueOf(this.tax)");
        TestSupport.KotlinCheck kotlinCheck = TestSupport.CompileKotlin(kotlin.Files);
        if (kotlinCheck.ToolchainAvailable)
        {
            kotlinCheck.Ok.ShouldBeTrue("Kotlin result/payload reconciliation should compile under kotlinc:\n" + string.Join("\n", kotlinCheck.Errors));
        }

        // TypeScript: emit + tsc --strict, asserted when the toolchain is present (#1875's widening idiom).
        CompileResult ts = new KoineCompiler().Compile(koi, new TypeScriptEmitter());
        ts.Success.ShouldBeTrue("TS emit failed:\n" + string.Join("\n", ts.Diagnostics.Select(d => d.ToString())));
        var tsInvoice = ts.Files.Single(f => f.RelativePath.EndsWith("Invoice.ts", StringComparison.Ordinal)).Contents;
        tsInvoice.ShouldContain("Decimal.fromInt(this.tax)");
        TestSupport.TypeScriptCheck tsCheck = TestSupport.TypeCheckTypeScript(ts.Files);
        if (tsCheck.ToolchainAvailable)
        {
            tsCheck.Ok.ShouldBeTrue("TypeScript result/payload reconciliation should type-check under tsc --strict:\n" + string.Join("\n", tsCheck.Errors));
        }

        // Python: emit + mypy --strict, asserted when the toolchain is present (#1875's widening idiom).
        CompileResult py = new KoineCompiler().Compile(koi, new PythonEmitter());
        py.Success.ShouldBeTrue("Python emit failed:\n" + string.Join("\n", py.Diagnostics.Select(d => d.ToString())));
        var pyInvoice = py.Files.Single(f => f.RelativePath.EndsWith("invoice.py", StringComparison.Ordinal)).Contents;
        pyInvoice.ShouldContain("Decimal(self.tax)");
        TestSupport.PythonCheck pyCheck = TestSupport.TypeCheckPython(py.Files);
        if (pyCheck.ToolchainAvailable)
        {
            pyCheck.Ok.ShouldBeTrue("Python result/payload reconciliation should type-check under mypy --strict:\n" + string.Join("\n", pyCheck.Errors));
        }

        // PHP: emit + phpstan --level max, asserted when the toolchain is present (#1875's widening idiom).
        CompileResult php = new KoineCompiler().Compile(koi, new PhpEmitter());
        php.Success.ShouldBeTrue("PHP emit failed:\n" + string.Join("\n", php.Diagnostics.Select(d => d.ToString())));
        var phpInvoice = php.Files.Single(f => f.RelativePath.EndsWith("Invoice.php", StringComparison.Ordinal)).Contents;
        phpInvoice.ShouldContain(@"new \Koine\Runtime\Decimal($this->tax)");
        TestSupport.PhpCheck phpSyntax = TestSupport.SyntaxCheckPhp(php.Files);
        TestSupport.PhpCheck phpCheck = TestSupport.TypeCheckPhp(php.Files);
        if (phpSyntax.ToolchainAvailable)
        {
            phpSyntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", phpSyntax.Errors));
        }
        if (phpCheck.ToolchainAvailable)
        {
            phpCheck.Ok.ShouldBeTrue("PHP result/payload reconciliation should type-check under phpstan --level max:\n" + string.Join("\n", phpCheck.Errors));
        }

        // The C# half always asserts above; Rust/Java/Kotlin/TypeScript/Python/PHP only assert when
        // their toolchain ran. Funnel each absence through RequireOrSkip AFTER the assertions so a
        // missing toolchain reports Skipped — or, under KOINE_REQUIRE_CONFORMANCE, Failed — instead
        // of silently passing.
        TestSupport.RequireOrSkip(rsCheck.ToolchainAvailable, NoRustToolchainNotice);
        TestSupport.RequireOrSkip(javaCheck.ToolchainAvailable, NoJavaToolchainNotice);
        TestSupport.RequireOrSkip(kotlinCheck.ToolchainAvailable, NoKotlinToolchainNotice);
        TestSupport.RequireOrSkip(tsCheck.ToolchainAvailable, NoToolchainNotice);
        TestSupport.RequireOrSkip(pyCheck.ToolchainAvailable, NoPythonToolchainNotice);
        TestSupport.RequireOrSkip(phpSyntax.ToolchainAvailable, NoPhpInterpreterNotice);
        TestSupport.RequireOrSkip(phpCheck.ToolchainAvailable, NoPhpToolchainNotice);
    }

    /// <summary>
    /// Issue #1880 — the SAME seven-target guard as
    /// <see cref="Result_and_payload_int_decimal_reconciliation_agrees_across_reconciled_targets"/>,
    /// pointed at the next (and, at the time of writing, last uncovered) call site of the numeric
    /// reconciliation family: a member's OWN default initializer (<c>total: Decimal = 5</c>). Extending
    /// the one guard rather than adding a seventh parallel test file is deliberate — a single test that
    /// walks every target at every call site is what stops the family reopening a ninth time (this guard
    /// is itself how #1880 was found).
    /// <para>The initializer renders at up to two textual sites per target: the generated
    /// constructor/dataclass/property parameter's own DEFAULT VALUE, and — for the targets whose factory
    /// builds an all-args constructor call — that factory's ctor-arg FALLBACK branch. Java and Kotlin
    /// have no fallback branch (their factories pass only required members; defaults are assigned in the
    /// constructor itself), and PHP's parameter-default site was already correct via
    /// <c>FoldDecimalConstantDefault</c> (#1030) — so the per-target idioms below differ in WHERE they
    /// appear, not in what they mean.</para>
    /// <para><b>Covers all seven code emitters</b>: C# needs no widening at all (a built-in implicit
    /// <c>long</c>-to-<c>decimal</c> conversion), Rust was fixed at #1319/#1324/#1325 (the reference
    /// implementation for THIS call site), and TypeScript, Python, PHP, Java and Kotlin are fixed
    /// here.</para>
    /// </summary>
    [Fact]
    public void Member_default_initializer_int_decimal_reconciliation_agrees_across_reconciled_targets()
    {
        const string koi =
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

        // C#: always runs and always asserts — genuinely decimal-transparent, no widening idiom to pin.
        CompileResult cs = new KoineCompiler().Compile(koi, new CSharpEmitter());
        cs.Success.ShouldBeTrue("C# emit failed:\n" + string.Join("\n", cs.Diagnostics.Select(d => d.ToString())));
        var (asm, csErrors) = TestSupport.Compile(cs.Files.ToList());
        (asm is not null).ShouldBeTrue("C# member default-initializer model failed to compile:\n" + string.Join("\n", csErrors));

        // Rust: emit + cargo check, asserted when the toolchain is present (#1319/#1324/#1325's idiom).
        CompileResult rs = new KoineCompiler().Compile(koi, new RustEmitter());
        rs.Success.ShouldBeTrue("Rust emit failed:\n" + string.Join("\n", rs.Diagnostics.Select(d => d.ToString())));
        var rustBilling = rs.Files.Single(f => f.RelativePath.EndsWith("billing.rs", StringComparison.Ordinal)).Contents;
        rustBilling.ShouldContain("unwrap_or_else(|| Decimal::from(5))");
        rustBilling.ShouldContain("unwrap_or_else(|| Decimal::from(7))");
        TestSupport.RustCheck rsCheck = TestSupport.CompileRust(rs.Files);
        if (rsCheck.ToolchainAvailable)
        {
            rsCheck.Ok.ShouldBeTrue("Rust member default-initializer reconciliation should compile under cargo check:\n" + string.Join("\n", rsCheck.Errors));
        }

        // Java: emit + javac, asserted when the toolchain is present (#1880's widening idiom).
        CompileResult java = new KoineCompiler().Compile(koi, new JavaEmitter());
        java.Success.ShouldBeTrue("Java emit failed:\n" + string.Join("\n", java.Diagnostics.Select(d => d.ToString())));
        java.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents
            .ShouldContain("this.total = java.math.BigDecimal.valueOf(5L);");
        java.Files.Single(f => f.RelativePath.EndsWith("Money.java", StringComparison.Ordinal)).Contents
            .ShouldContain("this(java.math.BigDecimal.valueOf(7L));");
        TestSupport.JavaCheck javaCheck = TestSupport.CompileJava(java.Files);
        if (javaCheck.ToolchainAvailable)
        {
            javaCheck.Ok.ShouldBeTrue("Java member default-initializer reconciliation should compile under javac:\n" + string.Join("\n", javaCheck.Errors));
        }

        // Kotlin: emit + kotlinc, asserted when the toolchain is present (#1880's widening idiom).
        CompileResult kotlin = new KoineCompiler().Compile(koi, new KotlinEmitter());
        kotlin.Success.ShouldBeTrue("Kotlin emit failed:\n" + string.Join("\n", kotlin.Diagnostics.Select(d => d.ToString())));
        kotlin.Files.Single(f => f.RelativePath.EndsWith("Invoice.kt", StringComparison.Ordinal)).Contents
            .ShouldContain("val total: java.math.BigDecimal = java.math.BigDecimal.valueOf(5L)");
        kotlin.Files.Single(f => f.RelativePath.EndsWith("Money.kt", StringComparison.Ordinal)).Contents
            .ShouldContain("val amount: java.math.BigDecimal = java.math.BigDecimal.valueOf(7L)");
        TestSupport.KotlinCheck kotlinCheck = TestSupport.CompileKotlin(kotlin.Files);
        if (kotlinCheck.ToolchainAvailable)
        {
            kotlinCheck.Ok.ShouldBeTrue("Kotlin member default-initializer reconciliation should compile under kotlinc:\n" + string.Join("\n", kotlinCheck.Errors));
        }

        // TypeScript: emit + tsc --strict, asserted when the toolchain is present (#1880's idiom, at
        // BOTH the constructor-parameter default and the factory's ctor-arg fallback).
        CompileResult ts = new KoineCompiler().Compile(koi, new TypeScriptEmitter());
        ts.Success.ShouldBeTrue("TS emit failed:\n" + string.Join("\n", ts.Diagnostics.Select(d => d.ToString())));
        var tsInvoice = ts.Files.Single(f => f.RelativePath.EndsWith("Invoice.ts", StringComparison.Ordinal)).Contents;
        tsInvoice.ShouldContain("total: Decimal = Decimal.fromInt(5)");
        tsInvoice.ShouldContain("return new Invoice(id, Decimal.fromInt(5));");
        ts.Files.Single(f => f.RelativePath.EndsWith("Money.ts", StringComparison.Ordinal)).Contents
            .ShouldContain("amount: Decimal = Decimal.fromInt(7)");
        TestSupport.TypeScriptCheck tsCheck = TestSupport.TypeCheckTypeScript(ts.Files);
        if (tsCheck.ToolchainAvailable)
        {
            tsCheck.Ok.ShouldBeTrue("TypeScript member default-initializer reconciliation should type-check under tsc --strict:\n" + string.Join("\n", tsCheck.Errors));
        }

        // Python: emit + mypy --strict, asserted when the toolchain is present (#1880's idiom, at BOTH
        // the dataclass-field default and the factory's ctor-arg fallback).
        CompileResult py = new KoineCompiler().Compile(koi, new PythonEmitter());
        py.Success.ShouldBeTrue("Python emit failed:\n" + string.Join("\n", py.Diagnostics.Select(d => d.ToString())));
        var pyInvoice = py.Files.Single(f => f.RelativePath.EndsWith("invoice.py", StringComparison.Ordinal)).Contents;
        pyInvoice.ShouldContain("total: Decimal = Decimal(5)");
        pyInvoice.ShouldContain("total=Decimal(5)");
        py.Files.Single(f => f.RelativePath.EndsWith("money.py", StringComparison.Ordinal)).Contents
            .ShouldContain("amount: Decimal = Decimal(7)");
        TestSupport.PythonCheck pyCheck = TestSupport.TypeCheckPython(py.Files);
        if (pyCheck.ToolchainAvailable)
        {
            pyCheck.Ok.ShouldBeTrue("Python member default-initializer reconciliation should type-check under mypy --strict:\n" + string.Join("\n", pyCheck.Errors));
        }

        // PHP: emit + php -l + phpstan --level max. The parameter-default site was already correct via
        // FoldDecimalConstantDefault (#1030); the factory's ctor-arg fallback is #1880's own gap.
        CompileResult php = new KoineCompiler().Compile(koi, new PhpEmitter());
        php.Success.ShouldBeTrue("PHP emit failed:\n" + string.Join("\n", php.Diagnostics.Select(d => d.ToString())));
        var phpInvoice = php.Files.Single(f => f.RelativePath.EndsWith("Invoice.php", StringComparison.Ordinal)).Contents;
        phpInvoice.ShouldContain(@"\Koine\Runtime\Decimal $total = new \Koine\Runtime\Decimal('5')");
        phpInvoice.ShouldContain(@"new self($id, (new \Koine\Runtime\Decimal('5')))");
        php.Files.Single(f => f.RelativePath.EndsWith("Money.php", StringComparison.Ordinal)).Contents
            .ShouldContain(@"\Koine\Runtime\Decimal $amount = new \Koine\Runtime\Decimal('7')");
        TestSupport.PhpCheck phpSyntax = TestSupport.SyntaxCheckPhp(php.Files);
        TestSupport.PhpCheck phpCheck = TestSupport.TypeCheckPhp(php.Files);
        if (phpSyntax.ToolchainAvailable)
        {
            phpSyntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", phpSyntax.Errors));
        }
        if (phpCheck.ToolchainAvailable)
        {
            phpCheck.Ok.ShouldBeTrue("PHP member default-initializer reconciliation should type-check under phpstan --level max:\n" + string.Join("\n", phpCheck.Errors));
        }

        // Same trailing gate as the sibling guard above: funnel every absent toolchain through
        // RequireOrSkip AFTER the assertions so a missing one reports Skipped — or, under
        // KOINE_REQUIRE_CONFORMANCE, Failed — instead of silently passing.
        TestSupport.RequireOrSkip(rsCheck.ToolchainAvailable, NoRustToolchainNotice);
        TestSupport.RequireOrSkip(javaCheck.ToolchainAvailable, NoJavaToolchainNotice);
        TestSupport.RequireOrSkip(kotlinCheck.ToolchainAvailable, NoKotlinToolchainNotice);
        TestSupport.RequireOrSkip(tsCheck.ToolchainAvailable, NoToolchainNotice);
        TestSupport.RequireOrSkip(pyCheck.ToolchainAvailable, NoPythonToolchainNotice);
        TestSupport.RequireOrSkip(phpSyntax.ToolchainAvailable, NoPhpInterpreterNotice);
        TestSupport.RequireOrSkip(phpCheck.ToolchainAvailable, NoPhpToolchainNotice);
    }

    /// <summary>
    /// Issue #1888 — the SAME seven-target guard again, pointed at the SIBLING HALF of the call site
    /// <see cref="Member_default_initializer_int_decimal_reconciliation_agrees_across_reconciled_targets"/>
    /// covers. <c>MemberAnalysis.IsDerived</c> splits one <c>if</c> two ways: a member whose initializer
    /// references siblings (<c>total: Decimal = amount + surcharge</c>) becomes a computed
    /// getter/accessor/property, and a constant one (<c>total: Decimal = 5</c>) becomes a stored default.
    /// #1880 reconciled only the stored arm; this pins the derived one, so the two arms of one branch can
    /// no longer disagree. Extending the one guard rather than adding an eighth parallel test file is
    /// deliberate — a single test that walks every target at every call site is what stops the family
    /// reopening again (this guard is itself how both #1880 and #1888 were found).
    /// <para><b>Covers all seven code emitters</b>: C# needs no widening at all (<c>Amount + Surcharge</c>
    /// is a <c>long</c> and C# has a built-in implicit <c>long</c>-to-<c>decimal</c> conversion — verified
    /// by the Roslyn compile below, not assumed), Rust was fixed at #961 (the reference implementation for
    /// THIS call site), and TypeScript, Python, PHP, Java and Kotlin are fixed here. Each target's
    /// assertion pins BOTH renderings of the site — a value object's and an entity's — because they live
    /// in separate emitter partials and were separately unreconciled.</para>
    /// </summary>
    [Fact]
    public void Derived_member_body_int_decimal_reconciliation_agrees_across_reconciled_targets()
    {
        const string koi =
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

        // C#: always runs and always asserts — genuinely decimal-transparent, no widening idiom to pin.
        CompileResult cs = new KoineCompiler().Compile(koi, new CSharpEmitter());
        cs.Success.ShouldBeTrue("C# emit failed:\n" + string.Join("\n", cs.Diagnostics.Select(d => d.ToString())));
        var (asm, csErrors) = TestSupport.Compile(cs.Files.ToList());
        (asm is not null).ShouldBeTrue("C# derived-member model failed to compile:\n" + string.Join("\n", csErrors));

        // Rust: emit + cargo check, asserted when the toolchain is present (#961's idiom).
        CompileResult rs = new KoineCompiler().Compile(koi, new RustEmitter());
        rs.Success.ShouldBeTrue("Rust emit failed:\n" + string.Join("\n", rs.Diagnostics.Select(d => d.ToString())));
        var rustBilling = rs.Files.Single(f => f.RelativePath.EndsWith("billing.rs", StringComparison.Ordinal)).Contents;
        rustBilling.ShouldContain("Decimal::from(self.amount + self.surcharge)");
        TestSupport.RustCheck rsCheck = TestSupport.CompileRust(rs.Files);
        if (rsCheck.ToolchainAvailable)
        {
            rsCheck.Ok.ShouldBeTrue("Rust derived-member reconciliation should compile under cargo check:\n" + string.Join("\n", rsCheck.Errors));
        }

        // Java: emit + javac, asserted when the toolchain is present (#1888's widening idiom).
        CompileResult java = new KoineCompiler().Compile(koi, new JavaEmitter());
        java.Success.ShouldBeTrue("Java emit failed:\n" + string.Join("\n", java.Diagnostics.Select(d => d.ToString())));
        java.Files.Single(f => f.RelativePath.EndsWith("Money.java", StringComparison.Ordinal)).Contents
            .ShouldContain("return java.math.BigDecimal.valueOf(this.amount() + this.surcharge());");
        java.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents
            .ShouldContain("return java.math.BigDecimal.valueOf(this.amount + this.surcharge);");
        TestSupport.JavaCheck javaCheck = TestSupport.CompileJava(java.Files);
        if (javaCheck.ToolchainAvailable)
        {
            javaCheck.Ok.ShouldBeTrue("Java derived-member reconciliation should compile under javac:\n" + string.Join("\n", javaCheck.Errors));
        }

        // Kotlin: emit + kotlinc, asserted when the toolchain is present (#1888's widening idiom).
        CompileResult kotlin = new KoineCompiler().Compile(koi, new KotlinEmitter());
        kotlin.Success.ShouldBeTrue("Kotlin emit failed:\n" + string.Join("\n", kotlin.Diagnostics.Select(d => d.ToString())));
        kotlin.Files.Single(f => f.RelativePath.EndsWith("Money.kt", StringComparison.Ordinal)).Contents
            .ShouldContain("val total: java.math.BigDecimal get() = java.math.BigDecimal.valueOf(this.amount + this.surcharge)");
        kotlin.Files.Single(f => f.RelativePath.EndsWith("Invoice.kt", StringComparison.Ordinal)).Contents
            .ShouldContain("val total: java.math.BigDecimal get() = java.math.BigDecimal.valueOf(this.amount + this.surcharge)");
        TestSupport.KotlinCheck kotlinCheck = TestSupport.CompileKotlin(kotlin.Files);
        if (kotlinCheck.ToolchainAvailable)
        {
            kotlinCheck.Ok.ShouldBeTrue("Kotlin derived-member reconciliation should compile under kotlinc:\n" + string.Join("\n", kotlinCheck.Errors));
        }

        // TypeScript: emit + tsc --strict, asserted when the toolchain is present (#1888's idiom).
        CompileResult ts = new KoineCompiler().Compile(koi, new TypeScriptEmitter());
        ts.Success.ShouldBeTrue("TS emit failed:\n" + string.Join("\n", ts.Diagnostics.Select(d => d.ToString())));
        ts.Files.Single(f => f.RelativePath.EndsWith("Money.ts", StringComparison.Ordinal)).Contents
            .ShouldContain("return Decimal.fromInt((this.amount + this.surcharge));");
        ts.Files.Single(f => f.RelativePath.EndsWith("Invoice.ts", StringComparison.Ordinal)).Contents
            .ShouldContain("return Decimal.fromInt((this.amount + this.surcharge));");
        TestSupport.TypeScriptCheck tsCheck = TestSupport.TypeCheckTypeScript(ts.Files);
        if (tsCheck.ToolchainAvailable)
        {
            tsCheck.Ok.ShouldBeTrue("TypeScript derived-member reconciliation should type-check under tsc --strict:\n" + string.Join("\n", tsCheck.Errors));
        }

        // Python: emit + mypy --strict, asserted when the toolchain is present (#1888's idiom).
        CompileResult py = new KoineCompiler().Compile(koi, new PythonEmitter());
        py.Success.ShouldBeTrue("Python emit failed:\n" + string.Join("\n", py.Diagnostics.Select(d => d.ToString())));
        py.Files.Single(f => f.RelativePath.EndsWith("money.py", StringComparison.Ordinal)).Contents
            .ShouldContain("return Decimal((self.amount + self.surcharge))");
        py.Files.Single(f => f.RelativePath.EndsWith("invoice.py", StringComparison.Ordinal)).Contents
            .ShouldContain("return Decimal((self.amount + self.surcharge))");
        TestSupport.PythonCheck pyCheck = TestSupport.TypeCheckPython(py.Files);
        if (pyCheck.ToolchainAvailable)
        {
            pyCheck.Ok.ShouldBeTrue("Python derived-member reconciliation should type-check under mypy --strict:\n" + string.Join("\n", pyCheck.Errors));
        }

        // PHP: emit + php -l + phpstan --level max (#1888's idiom).
        CompileResult php = new KoineCompiler().Compile(koi, new PhpEmitter());
        php.Success.ShouldBeTrue("PHP emit failed:\n" + string.Join("\n", php.Diagnostics.Select(d => d.ToString())));
        php.Files.Single(f => f.RelativePath.EndsWith("Money.php", StringComparison.Ordinal)).Contents
            .ShouldContain(@"return (new \Koine\Runtime\Decimal(($this->amount + $this->surcharge)));");
        php.Files.Single(f => f.RelativePath.EndsWith("Invoice.php", StringComparison.Ordinal)).Contents
            .ShouldContain(@"return (new \Koine\Runtime\Decimal(($this->amount + $this->surcharge)));");
        TestSupport.PhpCheck phpSyntax = TestSupport.SyntaxCheckPhp(php.Files);
        TestSupport.PhpCheck phpCheck = TestSupport.TypeCheckPhp(php.Files);
        if (phpSyntax.ToolchainAvailable)
        {
            phpSyntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", phpSyntax.Errors));
        }
        if (phpCheck.ToolchainAvailable)
        {
            phpCheck.Ok.ShouldBeTrue("PHP derived-member reconciliation should type-check under phpstan --level max:\n" + string.Join("\n", phpCheck.Errors));
        }

        // Same trailing gate as the sibling guards above: funnel every absent toolchain through
        // RequireOrSkip AFTER the assertions so a missing one reports Skipped — or, under
        // KOINE_REQUIRE_CONFORMANCE, Failed — instead of silently passing.
        TestSupport.RequireOrSkip(rsCheck.ToolchainAvailable, NoRustToolchainNotice);
        TestSupport.RequireOrSkip(javaCheck.ToolchainAvailable, NoJavaToolchainNotice);
        TestSupport.RequireOrSkip(kotlinCheck.ToolchainAvailable, NoKotlinToolchainNotice);
        TestSupport.RequireOrSkip(tsCheck.ToolchainAvailable, NoToolchainNotice);
        TestSupport.RequireOrSkip(pyCheck.ToolchainAvailable, NoPythonToolchainNotice);
        TestSupport.RequireOrSkip(phpSyntax.ToolchainAvailable, NoPhpInterpreterNotice);
        TestSupport.RequireOrSkip(phpCheck.ToolchainAvailable, NoPhpToolchainNotice);
    }

    /// <summary>
    /// Issue #1899 — a derived member declared on an <c>event</c> is a COMPUTED getter on every target, as
    /// on the C# reference emitter. Before, TypeScript and PHP dropped it silently, and Java, Kotlin and
    /// Rust stored it as a constructor component (a snapshot that can go stale against its inputs, and one
    /// the <c>emit</c> clause then had to supply). Pins, per target, that the member is a getter and is NOT
    /// a stored component, and that the emitted code still compiles where the toolchain is present.
    /// </summary>
    [Fact]
    public void Event_derived_member_is_a_computed_getter_on_every_target()
    {
        const string koi =
            "context Billing {\n" +
            "  event Charged {\n" +
            "    amount: Int\n" +
            "    doubled: Int = amount * 2\n" +
            "  }\n" +
            "  entity Invoice identified by InvoiceId {\n" +
            "    tax: Int\n" +
            "    command raiseCharge {\n" +
            "      emit Charged(amount: tax)\n" +
            "    }\n" +
            "  }\n" +
            "}\n";

        CompileResult cs = new KoineCompiler().Compile(koi, new CSharpEmitter());
        cs.Success.ShouldBeTrue(string.Join("\n", cs.Diagnostics.Select(d => d.ToString())));
        var (asm, csErrors) = TestSupport.Compile(cs.Files.ToList());
        (asm is not null).ShouldBeTrue("C# event derived-member model failed to compile:\n" + string.Join("\n", csErrors));

        CompileResult rs = new KoineCompiler().Compile(koi, new RustEmitter());
        rs.Success.ShouldBeTrue(string.Join("\n", rs.Diagnostics.Select(d => d.ToString())));
        string rust = rs.Files.Single(f => f.RelativePath.EndsWith("billing.rs", StringComparison.Ordinal)).Contents;
        rust.ShouldContain("pub fn doubled(&self)");
        rust.ShouldNotContain("pub doubled:");
        TestSupport.RustCheck rsCheck = TestSupport.CompileRust(rs.Files);
        if (rsCheck.ToolchainAvailable)
        {
            rsCheck.Ok.ShouldBeTrue("Rust event derived member should compile:\n" + string.Join("\n", rsCheck.Errors));
        }

        CompileResult java = new KoineCompiler().Compile(koi, new JavaEmitter());
        java.Success.ShouldBeTrue(string.Join("\n", java.Diagnostics.Select(d => d.ToString())));
        string javaEvent = java.Files.Single(f => f.RelativePath.EndsWith("Charged.java", StringComparison.Ordinal)).Contents;
        javaEvent.ShouldContain("public long doubled()");
        javaEvent.ShouldNotContain("long doubled)");
        TestSupport.JavaCheck javaCheck = TestSupport.CompileJava(java.Files);
        if (javaCheck.ToolchainAvailable)
        {
            javaCheck.Ok.ShouldBeTrue("Java event derived member should compile:\n" + string.Join("\n", javaCheck.Errors));
        }

        CompileResult kotlin = new KoineCompiler().Compile(koi, new KotlinEmitter());
        kotlin.Success.ShouldBeTrue(string.Join("\n", kotlin.Diagnostics.Select(d => d.ToString())));
        string ktEvent = kotlin.Files.Single(f => f.RelativePath.EndsWith("Charged.kt", StringComparison.Ordinal)).Contents;
        ktEvent.ShouldContain("val doubled: Long get()");
        ktEvent.ShouldNotContain("val doubled: Long,");
        TestSupport.KotlinCheck kotlinCheck = TestSupport.CompileKotlin(kotlin.Files);
        if (kotlinCheck.ToolchainAvailable)
        {
            kotlinCheck.Ok.ShouldBeTrue("Kotlin event derived member should compile:\n" + string.Join("\n", kotlinCheck.Errors));
        }

        CompileResult ts = new KoineCompiler().Compile(koi, new TypeScriptEmitter());
        ts.Success.ShouldBeTrue(string.Join("\n", ts.Diagnostics.Select(d => d.ToString())));
        ts.Files.Single(f => f.RelativePath.EndsWith("Charged.ts", StringComparison.Ordinal)).Contents
            .ShouldContain("get doubled(): number");
        TestSupport.TypeScriptCheck tsCheck = TestSupport.TypeCheckTypeScript(ts.Files);
        if (tsCheck.ToolchainAvailable)
        {
            tsCheck.Ok.ShouldBeTrue("TypeScript event derived member should type-check:\n" + string.Join("\n", tsCheck.Errors));
        }

        CompileResult py = new KoineCompiler().Compile(koi, new PythonEmitter());
        py.Success.ShouldBeTrue(string.Join("\n", py.Diagnostics.Select(d => d.ToString())));
        py.Files.Single(f => f.RelativePath.EndsWith("charged.py", StringComparison.Ordinal)).Contents
            .ShouldContain("def doubled(self) -> int:");
        TestSupport.PythonCheck pyCheck = TestSupport.TypeCheckPython(py.Files);
        if (pyCheck.ToolchainAvailable)
        {
            pyCheck.Ok.ShouldBeTrue("Python event derived member should type-check:\n" + string.Join("\n", pyCheck.Errors));
        }

        CompileResult php = new KoineCompiler().Compile(koi, new PhpEmitter());
        php.Success.ShouldBeTrue(string.Join("\n", php.Diagnostics.Select(d => d.ToString())));
        php.Files.Single(f => f.RelativePath.EndsWith("Charged.php", StringComparison.Ordinal)).Contents
            .ShouldContain("public function doubled(): int");
        TestSupport.PhpCheck phpSyntax = TestSupport.SyntaxCheckPhp(php.Files);
        TestSupport.PhpCheck phpCheck = TestSupport.TypeCheckPhp(php.Files);
        if (phpSyntax.ToolchainAvailable)
        {
            phpSyntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", phpSyntax.Errors));
        }
        if (phpCheck.ToolchainAvailable)
        {
            phpCheck.Ok.ShouldBeTrue("PHP event derived member should type-check:\n" + string.Join("\n", phpCheck.Errors));
        }

        TestSupport.RequireOrSkip(rsCheck.ToolchainAvailable, NoRustToolchainNotice);
        TestSupport.RequireOrSkip(javaCheck.ToolchainAvailable, NoJavaToolchainNotice);
        TestSupport.RequireOrSkip(kotlinCheck.ToolchainAvailable, NoKotlinToolchainNotice);
        TestSupport.RequireOrSkip(tsCheck.ToolchainAvailable, NoToolchainNotice);
        TestSupport.RequireOrSkip(pyCheck.ToolchainAvailable, NoPythonToolchainNotice);
        TestSupport.RequireOrSkip(phpSyntax.ToolchainAvailable, NoPhpInterpreterNotice);
        TestSupport.RequireOrSkip(phpCheck.ToolchainAvailable, NoPhpToolchainNotice);
    }

    /// <summary>Issue #1899 — a derived event member is computed, so supplying it in an <c>emit</c> is rejected.</summary>
    [Fact]
    public void Emit_supplying_a_derived_event_member_is_rejected()
    {
        const string koi =
            "context Billing {\n" +
            "  event Charged {\n" +
            "    amount: Int\n" +
            "    doubled: Int = amount * 2\n" +
            "  }\n" +
            "  entity Invoice identified by InvoiceId {\n" +
            "    tax: Int\n" +
            "    command raiseCharge {\n" +
            "      emit Charged(amount: tax, doubled: tax)\n" +
            "    }\n" +
            "  }\n" +
            "}\n";

        CompileResult r = new KoineCompiler().Compile(koi, new CSharpEmitter());
        r.Success.ShouldBeFalse();
        r.Diagnostics.ShouldContain(d => d.Message.Contains("is derived (computed)"));
    }

    /// <summary>
    /// Issue #1890 — the same cross-target guard pointed at a domain-service <c>operation</c> body, never
    /// reconciled against its declared return type in TypeScript, Python, PHP or Java. C# is transparent
    /// (verified by the Roslyn compile); a matching-type and a non-numeric body must render unchanged.
    /// </summary>
    [Fact]
    public void Service_operation_body_int_decimal_reconciliation_agrees_across_reconciled_targets()
    {
        const string koi =
            "context Billing {\n" +
            "  service Calc {\n" +
            "    operation doubled(n: Int): Decimal = n * 2\n" +
            "    operation same(d: Decimal): Decimal = d\n" +
            "    operation maybe(n: Int): Decimal? = n * 2\n" +
            "    operation label(n: Int): String = \"x\"\n" +
            "  }\n" +
            "}\n";

        CompileResult cs = new KoineCompiler().Compile(koi, new CSharpEmitter());
        cs.Success.ShouldBeTrue("C# emit failed:\n" + string.Join("\n", cs.Diagnostics.Select(d => d.ToString())));
        var (asm, csErrors) = TestSupport.Compile(cs.Files.ToList());
        (asm is not null).ShouldBeTrue("C# service model failed to compile:\n" + string.Join("\n", csErrors));

        CompileResult java = new KoineCompiler().Compile(koi, new JavaEmitter());
        java.Success.ShouldBeTrue("Java emit failed:\n" + string.Join("\n", java.Diagnostics.Select(d => d.ToString())));
        var javaSrc = java.Files.Single(f => f.RelativePath.EndsWith("Calc.java", StringComparison.Ordinal)).Contents;
        javaSrc.ShouldContain("return java.math.BigDecimal.valueOf(n * 2L);");
        javaSrc.ShouldContain("return java.util.Optional.of(java.math.BigDecimal.valueOf(n * 2L));");
        javaSrc.ShouldContain("return d;");
        javaSrc.ShouldContain("return \"x\";");
        TestSupport.JavaCheck javaCheck = TestSupport.CompileJava(java.Files);
        if (javaCheck.ToolchainAvailable)
        {
            javaCheck.Ok.ShouldBeTrue("Java service reconciliation should compile under javac:\n" + string.Join("\n", javaCheck.Errors));
        }

        CompileResult ts = new KoineCompiler().Compile(koi, new TypeScriptEmitter());
        ts.Success.ShouldBeTrue("TS emit failed:\n" + string.Join("\n", ts.Diagnostics.Select(d => d.ToString())));
        var tsSrc = ts.Files.Single(f => f.RelativePath.EndsWith("Calc.ts", StringComparison.Ordinal)).Contents;
        tsSrc.ShouldContain("return Decimal.fromInt((n * 2));");
        tsSrc.ShouldContain("return d;");
        TestSupport.TypeScriptCheck tsCheck = TestSupport.TypeCheckTypeScript(ts.Files);
        if (tsCheck.ToolchainAvailable)
        {
            tsCheck.Ok.ShouldBeTrue("TypeScript service reconciliation should type-check under tsc --strict:\n" + string.Join("\n", tsCheck.Errors));
        }

        CompileResult py = new KoineCompiler().Compile(koi, new PythonEmitter());
        py.Success.ShouldBeTrue("Python emit failed:\n" + string.Join("\n", py.Diagnostics.Select(d => d.ToString())));
        var pySrc = py.Files.Single(f => f.RelativePath.EndsWith("calc.py", StringComparison.Ordinal)).Contents;
        pySrc.ShouldContain("return Decimal((n * 2))");
        pySrc.ShouldContain("return d\n");
        TestSupport.PythonCheck pyCheck = TestSupport.TypeCheckPython(py.Files);
        if (pyCheck.ToolchainAvailable)
        {
            pyCheck.Ok.ShouldBeTrue("Python service reconciliation should type-check under mypy --strict:\n" + string.Join("\n", pyCheck.Errors));
        }

        CompileResult php = new KoineCompiler().Compile(koi, new PhpEmitter());
        php.Success.ShouldBeTrue("PHP emit failed:\n" + string.Join("\n", php.Diagnostics.Select(d => d.ToString())));
        var phpSrc = php.Files.Single(f => f.RelativePath.EndsWith("Calc.php", StringComparison.Ordinal)).Contents;
        phpSrc.ShouldContain(@"return (new \Koine\Runtime\Decimal(($n * 2)));");
        phpSrc.ShouldContain("return $d;");
        TestSupport.PhpCheck phpCheck = TestSupport.TypeCheckPhp(php.Files);
        if (phpCheck.ToolchainAvailable)
        {
            phpCheck.Ok.ShouldBeTrue("PHP service reconciliation should type-check under phpstan --level max:\n" + string.Join("\n", phpCheck.Errors));
        }

        TestSupport.RequireOrSkip(javaCheck.ToolchainAvailable, NoJavaToolchainNotice);
        TestSupport.RequireOrSkip(tsCheck.ToolchainAvailable, NoToolchainNotice);
        TestSupport.RequireOrSkip(pyCheck.ToolchainAvailable, NoPythonToolchainNotice);
        TestSupport.RequireOrSkip(phpCheck.ToolchainAvailable, NoPhpToolchainNotice);
    }

    /// <summary>
    /// Issue #1887 — the SAME seven-target guard again, pointed at a command <c>transition</c>
    /// (<c>total -&gt; amount + surcharge</c>): the call site where a value is assigned STRAIGHT INTO the
    /// target member's declared slot, and arguably the most-used construct of the family. Every sibling
    /// site already reconciled — factory ctor args (#1732), the <c>result</c> expression and the
    /// emit/publish payload (#1866/#1875), coalesce (#1762/#1829), ternary (#1761), the member default
    /// initializer (#1880) and the derived-member body (#1888) — while the transition did not, so an
    /// <c>Int</c>-typed value on a <c>Decimal</c>-declared member emitted an unwidened integer into a
    /// decimal slot on all five reconciled targets at once.
    /// <para>Extending this one guard rather than adding an eighth parallel test file is deliberate: a
    /// single test that walks every target at every call site is what stops the family reopening, and
    /// this guard is itself how #1880 and #1888 were found.</para>
    /// <para><b>Covers all seven code emitters</b>: C# needs no widening at all (<c>Amount + Surcharge</c>
    /// is a <c>long</c> and C# has a built-in implicit <c>long</c>-to-<c>decimal</c> conversion — verified
    /// by the Roslyn compile below, not assumed), Rust was fixed at #1511 (the reference implementation
    /// for THIS call site), and TypeScript, Python, PHP, Java and Kotlin are fixed here.</para>
    /// </summary>
    [Fact]
    public void Command_transition_int_decimal_reconciliation_agrees_across_reconciled_targets()
    {
        const string koi =
            "context Billing {\n" +
            "  entity Invoice identified by InvoiceId {\n" +
            "    amount: Int\n" +
            "    surcharge: Int\n" +
            "    total: Decimal\n" +
            "\n" +
            "    command settle() {\n" +
            "      total -> amount + surcharge\n" +
            "    }\n" +
            "  }\n" +
            "}\n";

        // C#: always runs and always asserts — genuinely decimal-transparent, no widening idiom to pin.
        CompileResult cs = new KoineCompiler().Compile(koi, new CSharpEmitter());
        cs.Success.ShouldBeTrue("C# emit failed:\n" + string.Join("\n", cs.Diagnostics.Select(d => d.ToString())));
        var (asm, csErrors) = TestSupport.Compile(cs.Files.ToList());
        (asm is not null).ShouldBeTrue("C# transition model failed to compile:\n" + string.Join("\n", csErrors));

        // Rust: emit + cargo check, asserted when the toolchain is present (#1511's idiom).
        CompileResult rs = new KoineCompiler().Compile(koi, new RustEmitter());
        rs.Success.ShouldBeTrue("Rust emit failed:\n" + string.Join("\n", rs.Diagnostics.Select(d => d.ToString())));
        rs.Files.Single(f => f.RelativePath.EndsWith("billing.rs", StringComparison.Ordinal)).Contents
            .ShouldContain("self.total = Decimal::from(self.amount + self.surcharge);");
        TestSupport.RustCheck rsCheck = TestSupport.CompileRust(rs.Files);
        if (rsCheck.ToolchainAvailable)
        {
            rsCheck.Ok.ShouldBeTrue("Rust transition reconciliation should compile under cargo check:\n" + string.Join("\n", rsCheck.Errors));
        }

        // Java: emit + javac, asserted when the toolchain is present (#1887's widening idiom).
        CompileResult java = new KoineCompiler().Compile(koi, new JavaEmitter());
        java.Success.ShouldBeTrue("Java emit failed:\n" + string.Join("\n", java.Diagnostics.Select(d => d.ToString())));
        java.Files.Single(f => f.RelativePath.EndsWith("Invoice.java", StringComparison.Ordinal)).Contents
            .ShouldContain("this.total = java.math.BigDecimal.valueOf(this.amount + this.surcharge);");
        TestSupport.JavaCheck javaCheck = TestSupport.CompileJava(java.Files);
        if (javaCheck.ToolchainAvailable)
        {
            javaCheck.Ok.ShouldBeTrue("Java transition reconciliation should compile under javac:\n" + string.Join("\n", javaCheck.Errors));
        }

        // Kotlin: emit + kotlinc, asserted when the toolchain is present (#1887's widening idiom).
        CompileResult kotlin = new KoineCompiler().Compile(koi, new KotlinEmitter());
        kotlin.Success.ShouldBeTrue("Kotlin emit failed:\n" + string.Join("\n", kotlin.Diagnostics.Select(d => d.ToString())));
        kotlin.Files.Single(f => f.RelativePath.EndsWith("Invoice.kt", StringComparison.Ordinal)).Contents
            .ShouldContain("this.total = java.math.BigDecimal.valueOf(this.amount + this.surcharge)");
        TestSupport.KotlinCheck kotlinCheck = TestSupport.CompileKotlin(kotlin.Files);
        if (kotlinCheck.ToolchainAvailable)
        {
            kotlinCheck.Ok.ShouldBeTrue("Kotlin transition reconciliation should compile under kotlinc:\n" + string.Join("\n", kotlinCheck.Errors));
        }

        // TypeScript: emit + tsc --strict, asserted when the toolchain is present (#1887's idiom).
        CompileResult ts = new KoineCompiler().Compile(koi, new TypeScriptEmitter());
        ts.Success.ShouldBeTrue("TS emit failed:\n" + string.Join("\n", ts.Diagnostics.Select(d => d.ToString())));
        ts.Files.Single(f => f.RelativePath.EndsWith("Invoice.ts", StringComparison.Ordinal)).Contents
            .ShouldContain("this.total = Decimal.fromInt((this.amount + this.surcharge));");
        TestSupport.TypeScriptCheck tsCheck = TestSupport.TypeCheckTypeScript(ts.Files);
        if (tsCheck.ToolchainAvailable)
        {
            tsCheck.Ok.ShouldBeTrue("TypeScript transition reconciliation should type-check under tsc --strict:\n" + string.Join("\n", tsCheck.Errors));
        }

        // Python: emit + mypy --strict, asserted when the toolchain is present (#1887's idiom).
        CompileResult py = new KoineCompiler().Compile(koi, new PythonEmitter());
        py.Success.ShouldBeTrue("Python emit failed:\n" + string.Join("\n", py.Diagnostics.Select(d => d.ToString())));
        py.Files.Single(f => f.RelativePath.EndsWith("invoice.py", StringComparison.Ordinal)).Contents
            .ShouldContain("self.total = Decimal((self.amount + self.surcharge))");
        TestSupport.PythonCheck pyCheck = TestSupport.TypeCheckPython(py.Files);
        if (pyCheck.ToolchainAvailable)
        {
            pyCheck.Ok.ShouldBeTrue("Python transition reconciliation should type-check under mypy --strict:\n" + string.Join("\n", pyCheck.Errors));
        }

        // PHP: emit + php -l + phpstan --level max (#1887's idiom).
        CompileResult php = new KoineCompiler().Compile(koi, new PhpEmitter());
        php.Success.ShouldBeTrue("PHP emit failed:\n" + string.Join("\n", php.Diagnostics.Select(d => d.ToString())));
        php.Files.Single(f => f.RelativePath.EndsWith("Invoice.php", StringComparison.Ordinal)).Contents
            .ShouldContain(@"$this->total = (new \Koine\Runtime\Decimal(($this->amount + $this->surcharge)));");
        TestSupport.PhpCheck phpSyntax = TestSupport.SyntaxCheckPhp(php.Files);
        TestSupport.PhpCheck phpCheck = TestSupport.TypeCheckPhp(php.Files);
        if (phpSyntax.ToolchainAvailable)
        {
            phpSyntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", phpSyntax.Errors));
        }
        if (phpCheck.ToolchainAvailable)
        {
            phpCheck.Ok.ShouldBeTrue("PHP transition reconciliation should type-check under phpstan --level max:\n" + string.Join("\n", phpCheck.Errors));
        }

        // Same trailing gate as the sibling guards above: funnel every absent toolchain through
        // RequireOrSkip AFTER the assertions so a missing one reports Skipped — or, under
        // KOINE_REQUIRE_CONFORMANCE, Failed — instead of silently passing.
        TestSupport.RequireOrSkip(rsCheck.ToolchainAvailable, NoRustToolchainNotice);
        TestSupport.RequireOrSkip(javaCheck.ToolchainAvailable, NoJavaToolchainNotice);
        TestSupport.RequireOrSkip(kotlinCheck.ToolchainAvailable, NoKotlinToolchainNotice);
        TestSupport.RequireOrSkip(tsCheck.ToolchainAvailable, NoToolchainNotice);
        TestSupport.RequireOrSkip(pyCheck.ToolchainAvailable, NoPythonToolchainNotice);
        TestSupport.RequireOrSkip(phpSyntax.ToolchainAvailable, NoPhpInterpreterNotice);
        TestSupport.RequireOrSkip(phpCheck.ToolchainAvailable, NoPhpToolchainNotice);
    }

    /// <summary>
    /// Issue #1889 — the SAME guard again, pointed at a read-model PROJECTED field (<c>total: Decimal =
    /// lines</c>, projected from an <c>Int</c>-declared source member): a value copied out of a source
    /// aggregate into a flat DTO, unlike the transition (#1887, straight into a mutable slot) or the
    /// derived-member body (#1888, a getter over the SAME instance) — the read model's own new instance is
    /// built from a DIFFERENT instance (<c>src</c>) entirely. Every sibling site already reconciled while
    /// this one did not, so an <c>Int</c>-projected value on a <c>Decimal</c>-declared field emitted an
    /// unwidened integer on every reconciled target at once.
    /// <para><b>Only SIX targets</b> — Kotlin has no read-model emitter at all (unaffected, not merely
    /// already-correct), so this guard omits it rather than asserting a no-op. C# needs no widening
    /// (<c>src.Lines</c> is an <c>int</c> and C# has a built-in implicit <c>int</c>-to-<c>decimal</c>
    /// conversion — verified by the Roslyn compile below, not assumed); Rust was fixed at #1378 (the
    /// reference implementation for THIS call site); TypeScript, Python, PHP and Java are fixed here.</para>
    /// </summary>
    [Fact]
    public void Readmodel_projected_field_int_decimal_reconciliation_agrees_across_reconciled_targets()
    {
        const string koi =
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
            "  }\n" +
            "}\n";

        // C#: always runs and always asserts — genuinely decimal-transparent, no widening idiom to pin.
        CompileResult cs = new KoineCompiler().Compile(koi, new CSharpEmitter());
        cs.Success.ShouldBeTrue("C# emit failed:\n" + string.Join("\n", cs.Diagnostics.Select(d => d.ToString())));
        var (asm, csErrors) = TestSupport.Compile(cs.Files.ToList());
        (asm is not null).ShouldBeTrue("C# read-model projection failed to compile:\n" + string.Join("\n", csErrors));

        // Rust: emit + cargo check, asserted when the toolchain is present (#1378's idiom).
        CompileResult rs = new KoineCompiler().Compile(koi, new RustEmitter());
        rs.Success.ShouldBeTrue("Rust emit failed:\n" + string.Join("\n", rs.Diagnostics.Select(d => d.ToString())));
        rs.Files.Single(f => f.RelativePath.EndsWith("sales.rs", StringComparison.Ordinal)).Contents
            .ShouldContain("total: Decimal::from(src.lines()),");
        TestSupport.RustCheck rsCheck = TestSupport.CompileRust(rs.Files);
        if (rsCheck.ToolchainAvailable)
        {
            rsCheck.Ok.ShouldBeTrue("Rust read-model projection should compile under cargo check:\n" + string.Join("\n", rsCheck.Errors));
        }

        // Java: emit + javac, asserted when the toolchain is present (#1889's widening idiom).
        CompileResult java = new KoineCompiler().Compile(koi, new JavaEmitter());
        java.Success.ShouldBeTrue("Java emit failed:\n" + string.Join("\n", java.Diagnostics.Select(d => d.ToString())));
        java.Files.Single(f => f.RelativePath.EndsWith("OrderRow.java", StringComparison.Ordinal)).Contents
            .ShouldContain("java.math.BigDecimal.valueOf(src.lines())");
        TestSupport.JavaCheck javaCheck = TestSupport.CompileJava(java.Files);
        if (javaCheck.ToolchainAvailable)
        {
            javaCheck.Ok.ShouldBeTrue("Java read-model projection should compile under javac:\n" + string.Join("\n", javaCheck.Errors));
        }

        // TypeScript: emit + tsc --strict, asserted when the toolchain is present (#1889's idiom).
        CompileResult ts = new KoineCompiler().Compile(koi, new TypeScriptEmitter());
        ts.Success.ShouldBeTrue("TS emit failed:\n" + string.Join("\n", ts.Diagnostics.Select(d => d.ToString())));
        ts.Files.Single(f => f.RelativePath.EndsWith("OrderRow.ts", StringComparison.Ordinal)).Contents
            .ShouldContain("total: Decimal.fromInt(src.lines),");
        TestSupport.TypeScriptCheck tsCheck = TestSupport.TypeCheckTypeScript(ts.Files);
        if (tsCheck.ToolchainAvailable)
        {
            tsCheck.Ok.ShouldBeTrue("TypeScript read-model projection should type-check under tsc --strict:\n" + string.Join("\n", tsCheck.Errors));
        }

        // Python: emit + mypy --strict, asserted when the toolchain is present (#1889's idiom).
        CompileResult py = new KoineCompiler().Compile(koi, new PythonEmitter());
        py.Success.ShouldBeTrue("Python emit failed:\n" + string.Join("\n", py.Diagnostics.Select(d => d.ToString())));
        py.Files.Single(f => f.RelativePath.EndsWith("order_row.py", StringComparison.Ordinal)).Contents
            .ShouldContain("total=Decimal(src.lines),");
        TestSupport.PythonCheck pyCheck = TestSupport.TypeCheckPython(py.Files);
        if (pyCheck.ToolchainAvailable)
        {
            pyCheck.Ok.ShouldBeTrue("Python read-model projection should type-check under mypy --strict:\n" + string.Join("\n", pyCheck.Errors));
        }

        // PHP: emit + php -l + phpstan --level max (#1889's idiom).
        CompileResult php = new KoineCompiler().Compile(koi, new PhpEmitter());
        php.Success.ShouldBeTrue("PHP emit failed:\n" + string.Join("\n", php.Diagnostics.Select(d => d.ToString())));
        php.Files.Single(f => f.RelativePath.EndsWith("OrderRow.php", StringComparison.Ordinal)).Contents
            .ShouldContain(@"(new \Koine\Runtime\Decimal($src->lines)),");
        TestSupport.PhpCheck phpSyntax = TestSupport.SyntaxCheckPhp(php.Files);
        TestSupport.PhpCheck phpCheck = TestSupport.TypeCheckPhp(php.Files);
        if (phpSyntax.ToolchainAvailable)
        {
            phpSyntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", phpSyntax.Errors));
        }
        if (phpCheck.ToolchainAvailable)
        {
            phpCheck.Ok.ShouldBeTrue("PHP read-model projection should type-check under phpstan --level max:\n" + string.Join("\n", phpCheck.Errors));
        }

        // Same trailing gate as the sibling guards above: funnel every absent toolchain through
        // RequireOrSkip AFTER the assertions so a missing one reports Skipped — or, under
        // KOINE_REQUIRE_CONFORMANCE, Failed — instead of silently passing.
        TestSupport.RequireOrSkip(rsCheck.ToolchainAvailable, NoRustToolchainNotice);
        TestSupport.RequireOrSkip(javaCheck.ToolchainAvailable, NoJavaToolchainNotice);
        TestSupport.RequireOrSkip(tsCheck.ToolchainAvailable, NoToolchainNotice);
        TestSupport.RequireOrSkip(pyCheck.ToolchainAvailable, NoPythonToolchainNotice);
        TestSupport.RequireOrSkip(phpSyntax.ToolchainAvailable, NoPhpInterpreterNotice);
        TestSupport.RequireOrSkip(phpCheck.ToolchainAvailable, NoPhpToolchainNotice);
    }

    /// <summary>
    /// Issue #1891 — the SAME guard pointed at a smart-enum associated-data argument (<c>Low(1)</c> on a
    /// <c>Decimal</c> field). The validator blesses the Int-to-Decimal widening; every code emitter used to
    /// render the literal unwidened. A decimal-shaped sibling (<c>Mid(0.5)</c>) pins the unchanged path.
    /// C# is transparent (implicit int-to-decimal), verified by the Roslyn compile.
    /// </summary>
    [Fact]
    public void Smart_enum_decimal_data_int_literal_reconciliation_agrees_across_targets()
    {
        const string koi =
            "context Billing {\n" +
            "  enum Rate(factor: Decimal) { Low(1) Mid(0.5) }\n" +
            "}\n";

        (string Name, CompileResult R, string File, string Needle)[] emitted =
        [
            ("Java", new KoineCompiler().Compile(koi, new JavaEmitter()), "Rate.java", "Low(java.math.BigDecimal.valueOf(1L))"),
            ("Kotlin", new KoineCompiler().Compile(koi, new KotlinEmitter()), "Rate.kt", "Low(java.math.BigDecimal.valueOf(1L))"),
            ("Rust", new KoineCompiler().Compile(koi, new RustEmitter()), "billing.rs", "crate::koine_runtime::dec(\"1\")"),
            ("TypeScript", new KoineCompiler().Compile(koi, new TypeScriptEmitter()), "Rate.ts", "factor: Decimal.fromInt(1)"),
            ("Python", new KoineCompiler().Compile(koi, new PythonEmitter()), "rate.py", "Decimal(1)"),
            ("PHP", new KoineCompiler().Compile(koi, new PhpEmitter()), "Rate.php", @"(new \Koine\Runtime\Decimal('1'))"),
        ];
        foreach (var (name, r, file, needle) in emitted)
        {
            r.Success.ShouldBeTrue(name + " emit failed:\n" + string.Join("\n", r.Diagnostics.Select(d => d.ToString())));
            r.Files.Single(f => f.RelativePath.EndsWith(file, StringComparison.Ordinal)).Contents.ShouldContain(needle, customMessage: name);
        }

        CompileResult cs = new KoineCompiler().Compile(koi, new CSharpEmitter());
        cs.Success.ShouldBeTrue("C# emit failed");
        var (asm, csErrors) = TestSupport.Compile(cs.Files.ToList());
        (asm is not null).ShouldBeTrue("C# smart-enum decimal data failed to compile:\n" + string.Join("\n", csErrors));

        TestSupport.RustCheck rsCheck = TestSupport.CompileRust(emitted[2].R.Files);
        TestSupport.JavaCheck javaCheck = TestSupport.CompileJava(emitted[0].R.Files);
        TestSupport.KotlinCheck kotlinCheck = TestSupport.CompileKotlin(emitted[1].R.Files);
        TestSupport.TypeScriptCheck tsCheck = TestSupport.TypeCheckTypeScript(emitted[3].R.Files);
        TestSupport.PythonCheck pyCheck = TestSupport.TypeCheckPython(emitted[4].R.Files);
        TestSupport.PhpCheck phpSyntax = TestSupport.SyntaxCheckPhp(emitted[5].R.Files);
        TestSupport.PhpCheck phpCheck = TestSupport.TypeCheckPhp(emitted[5].R.Files);
        if (rsCheck.ToolchainAvailable) { rsCheck.Ok.ShouldBeTrue("Rust:\n" + string.Join("\n", rsCheck.Errors)); }
        if (javaCheck.ToolchainAvailable) { javaCheck.Ok.ShouldBeTrue("Java:\n" + string.Join("\n", javaCheck.Errors)); }
        if (kotlinCheck.ToolchainAvailable) { kotlinCheck.Ok.ShouldBeTrue("Kotlin:\n" + string.Join("\n", kotlinCheck.Errors)); }
        if (tsCheck.ToolchainAvailable) { tsCheck.Ok.ShouldBeTrue("TypeScript:\n" + string.Join("\n", tsCheck.Errors)); }
        if (pyCheck.ToolchainAvailable) { pyCheck.Ok.ShouldBeTrue("Python:\n" + string.Join("\n", pyCheck.Errors)); }
        if (phpSyntax.ToolchainAvailable) { phpSyntax.Ok.ShouldBeTrue("PHP syntax:\n" + string.Join("\n", phpSyntax.Errors)); }
        if (phpCheck.ToolchainAvailable) { phpCheck.Ok.ShouldBeTrue("PHP phpstan:\n" + string.Join("\n", phpCheck.Errors)); }

        TestSupport.RequireOrSkip(rsCheck.ToolchainAvailable, NoRustToolchainNotice);
        TestSupport.RequireOrSkip(javaCheck.ToolchainAvailable, NoJavaToolchainNotice);
        TestSupport.RequireOrSkip(kotlinCheck.ToolchainAvailable, NoKotlinToolchainNotice);
        TestSupport.RequireOrSkip(tsCheck.ToolchainAvailable, NoToolchainNotice);
        TestSupport.RequireOrSkip(pyCheck.ToolchainAvailable, NoPythonToolchainNotice);
        TestSupport.RequireOrSkip(phpSyntax.ToolchainAvailable, NoPhpInterpreterNotice);
        TestSupport.RequireOrSkip(phpCheck.ToolchainAvailable, NoPhpToolchainNotice);
    }

    private static string Verb(bool accepted) => accepted ? "ACCEPTED" : "REJECTED";

    // ---- C# side: Roslyn compile + reflective invoke --------------------------------------------

    private static bool[] RunCsharp(string koi, IReadOnlyList<Scenario> scenarios)
    {
        CompileResult emit = new KoineCompiler().Compile(koi, new CSharpEmitter());
        emit.Success.ShouldBeTrue("C# emit failed:\n" + string.Join("\n", emit.Diagnostics.Select(d => d.ToString())));

        var driver = new StringBuilder();
        driver.Append("namespace __Conformance { public static class Driver {\n");
        driver.Append("  public static bool[] Run() => new bool[] {\n");
        foreach (Scenario s in scenarios)
        {
            // Each scenario becomes a lambda that returns true if no exception escaped.
            string body = s.CsIsStatement ? s.Cs : "_ = " + s.Cs + ";";
            driver.Append("    ((System.Func<bool>)(() => { try { ")
                  .Append(body)
                  .Append(" return true; } catch { return false; } }))(),\n");
        }
        driver.Append("  };\n} }\n");

        var files = emit.Files.ToList();
        files.Add(new EmittedFile("__ConformanceDriver.cs", driver.ToString()));

        var (asm, errors) = TestSupport.Compile(files);
        (asm is not null).ShouldBeTrue("generated C# (with driver) failed to compile:\n" + string.Join("\n", errors));

        MethodInfo run = asm.GetType("__Conformance.Driver")!.GetMethod("Run", BindingFlags.Public | BindingFlags.Static)!;
        return (bool[])run.Invoke(null, null)!;
    }

    // ---- TypeScript side: tsc transpile + node run ----------------------------------------------

    private readonly record struct TsRun(bool ToolchainAvailable, bool[] Outcomes);

    private static TsRun RunTypeScript(string koi, IReadOnlyList<Scenario> scenarios)
    {
        CompileResult emit = new KoineCompiler().Compile(koi, new TypeScriptEmitter());
        emit.Success.ShouldBeTrue("TS emit failed:\n" + string.Join("\n", emit.Diagnostics.Select(d => d.ToString())));

        // The driver prints one ACCEPT/REJECT line per scenario, in order. A scenario that throws (any
        // error — invariant violation or an explicit assertion failure) is a REJECT. Delegates the
        // transpile-with-tsc + run-with-node pipeline to the shared TestSupport helper (issue #938).
        TestSupport.NodeRun run = TestSupport.RunTypeScript(emit.Files, BuildTsDriver(scenarios));
        if (!run.ToolchainAvailable)
        {
            return new TsRun(ToolchainAvailable: false, Outcomes: Array.Empty<bool>());
        }

        run.Ok.ShouldBeTrue("TS transpile/run failed:\n" + string.Join("\n", run.Errors));

        bool[] outcomes = ParseDriverOutput(run.Stdout, scenarios.Count);
        return new TsRun(ToolchainAvailable: true, Outcomes: outcomes);
    }

    private static string BuildTsDriver(IReadOnlyList<Scenario> scenarios)
    {
        // Collect the union of imports the scenarios need (dedupe identical import lines).
        var imports = scenarios
            .SelectMany(s => s.TsImports.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            .Distinct()
            .ToList();

        var sb = new StringBuilder();
        foreach (string imp in imports)
        {
            sb.Append(imp).Append('\n');
        }
        sb.Append('\n');
        sb.Append("const results: string[] = [];\n");
        foreach (Scenario s in scenarios)
        {
            string body = s.TsIsStatement ? s.Ts : "void (" + s.Ts + ");";
            sb.Append("try { ").Append(body).Append(" results.push('ACCEPT'); } ")
              .Append("catch { results.push('REJECT'); }\n");
        }
        sb.Append("console.log(results.join('\\n'));\n");
        return sb.ToString();
    }

    private static bool[] ParseDriverOutput(string stdout, int expected)
    {
        var lines = stdout
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(l => l is "ACCEPT" or "REJECT")
            .ToList();

        (lines.Count == expected).ShouldBeTrue($"TS driver printed {lines.Count} ACCEPT/REJECT lines, expected {expected}. Raw output:\n{stdout}");

        return lines.Select(l => l == "ACCEPT").ToArray();
    }

    /// <summary>
    /// One cross-emitter scenario: a domain operation expressed in both C# and TypeScript, plus the
    /// outcome (<see cref="Accept"/>) both backends are expected to produce for it.
    /// </summary>
    public sealed record Scenario(
        string Name,
        bool Accept,
        string Cs,
        string Ts,
        string TsImports,
        bool CsIsStatement = false,
        bool TsIsStatement = false);
}
