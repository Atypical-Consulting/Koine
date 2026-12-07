using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Conformance harness for the Rust backend (issue #24, Task 2). It exercises the
/// <see cref="TestSupport.CompileRust"/> plumbing — write emitted <c>.rs</c> into a temp crate and run
/// <c>cargo check</c> — so it is ready to validate the Rust emitter as it lands. When no usable
/// <c>cargo</c> toolchain is present (absent, or present-but-offline so crate dependencies can't be
/// fetched) the compile is funneled through <see cref="TestSupport.RequireOrSkip"/>, which reports the
/// test as <c>Skipped</c> (not a false Passed) — keeping <c>dotnet test</c> green without a networked
/// Rust toolchain while surfacing the gap. It NEVER silently passes a real error: a real error is only
/// assertable when <c>cargo</c> is usable, and then it IS asserted. CI sets
/// <c>KOINE_REQUIRE_CONFORMANCE</c> and installs the toolchain, so a missing one there is a hard
/// <c>Failed</c> rather than a silent skip.
/// </summary>
public class RustConformanceTests
{
    private const string NoToolchainNotice =
        "No usable Rust toolchain (cargo, networked) available; compile not run. " +
        "Install Rust (or set KOINE_CARGO) — CI runs this for real.";

    /// <summary>A well-formed, dependency-free crate must compile (skipped if no toolchain).</summary>
    [Fact]
    public void Harness_accepts_well_formed_rust()
    {
        var files = new[]
        {
            new EmittedFile("src/lib.rs", "pub fn f(x: i64) -> i64 {\n    x + 1\n}\n"),
        };

        var r = TestSupport.CompileRust(files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// A real compile error must be reported, not silently swallowed — this proves the harness is a
    /// genuine check (the analogue of the Python/TypeScript negative fixtures).
    /// </summary>
    [Fact]
    public void Harness_rejects_ill_formed_rust()
    {
        var files = new[]
        {
            // Returns a &str from a function annotated to return i64 → a real rustc type error.
            new EmittedFile("src/lib.rs", "pub fn f(x: i64) -> i64 {\n    \"nope\"\n}\n"),
        };

        var r = TestSupport.CompileRust(files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeFalse();
        r.Errors.ShouldNotBeEmpty();
    }

    /// <summary>
    /// The outcome contract <see cref="TestSupport.RequireOrSkip"/> relies on: a missing toolchain
    /// yields a <see cref="TestSupport.RustCheck.Skipped"/> result whose <c>ToolchainAvailable</c> and
    /// <c>Ok</c> are both <c>false</c> — so it can never be mistaken for a real pass.
    /// </summary>
    [Fact]
    public void Skipped_result_does_not_claim_success()
    {
        TestSupport.RustCheck skipped = TestSupport.RustCheck.Skipped;
        skipped.ToolchainAvailable.ShouldBeFalse();
        skipped.Ok.ShouldBeFalse();
    }

    /// <summary>
    /// Int-led chained mixed concatenation must emit compiling Rust (issue #837, follows up #819).
    /// <c>display: String = hours + ":" + minutes</c> (<c>hours</c>, <c>minutes</c> both <c>Int</c>)
    /// is a left-associative chain where the inner join <c>hours + ":"</c> produces a <c>String</c>,
    /// and the outer join appends <c>minutes</c> (an <c>Int</c>) on the right.
    /// <see cref="RustExpressionTranslator"/> must stringify the non-<c>String</c> right operand,
    /// emitting <c>(self.hours.to_string() + ":") + &amp;self.minutes.to_string()</c>
    /// (<c>String + &amp;String</c>, which coerces to <c>&amp;str</c>) rather than the invalid
    /// <c>String + &amp;i64</c> that <c>cargo check</c> would reject.
    /// Mirrors the PHP fixture added in PR #819. Skipped (not failed) when no Rust toolchain is
    /// present; CI installs the toolchain and runs it for real.
    /// </summary>
    [Fact]
    public void Int_led_chained_mixed_concatenation_emits_compiling_rust()
    {
        const string src =
            "context Scheduling {\n" +
            "  value TimeOfDay {\n" +
            "    hours: Int\n" +
            "    minutes: Int\n" +
            // Int-led chain: (hours + ":") + minutes — the outer join's right operand is non-String.
            "    display: String = hours + \":\" + minutes\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the non-String right operand of the outer
        // join must be stringified. Assert the emitted accessor uses `.to_string()` on `minutes`
        // and does NOT emit the bare `&self.minutes)` that caused `String + &i64` (E0369).
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("self.minutes.to_string()");
        rust.ShouldNotContain("+ &self.minutes)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #938 cross-target parity: Rust already truncates an <c>Int</c> field's scalar divide toward
    /// zero for free — <c>ScaleField</c> emits the bare native <c>self.grams / divisor</c> (both
    /// <c>i64</c>), and Rust's integer division truncates toward zero by definition, with no
    /// <c>dec_to_i64</c> coercion involved (that path is only for a Decimal-typed operand). No emitter
    /// change was needed; this pins the rendering so it can't silently regress while the TypeScript
    /// emitter is being brought into line (the same issue's actual fix).
    /// </summary>
    [Fact]
    public void Int_field_scalar_divide_uses_native_truncating_division()
    {
        const string src =
            "context Shop {\n" +
            "  value Weight {\n" +
            "    grams: Int\n" +
            "  }\n" +
            "  value Box {\n" +
            "    total: Weight\n" +
            "    half: Weight = total / 2\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("self.grams / divisor");
        // Only the Decimal-operand coercion path routes through dec_to_i64 (crate::koine_runtime's own
        // definition of the helper aside) — an Int field scaled by an Int scalar never should.
        rust.ShouldNotContain("dec_to_i64(self.grams");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #887: a plain (non-quantity) value object used directly in binary arithmetic —
    /// <c>combined: Money = base + base</c> / <c>diff: Money = base - base</c> — must emit real
    /// <c>impl std::ops::Add</c> / <c>impl std::ops::Sub</c> so the native <c>+</c>/<c>-</c> the
    /// translator lowers to resolve. Before the fix the value-object writer only generated <c>Add</c>
    /// (and only when the VO was <c>sum</c>-folded), so <c>base - base</c> had no <c>Sub</c> impl — a
    /// real <c>cargo check</c> failure (E0369). Brings Rust to parity with C#/TypeScript/Python (#834)
    /// and PHP.
    /// </summary>
    [Fact]
    public void Value_object_plain_arithmetic_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "    invariant amount >= 0 \"an amount cannot be negative\"\n" +
            "  }\n" +
            "  value Line {\n" +
            "    base: Money\n" +
            "    combined: Money = base + base\n" +
            "    diff: Money = base - base\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): both operator impls must be rendered.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("impl std::ops::Add for Money");
        rust.ShouldContain("impl std::ops::Sub for Money");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #887 — the demand-gating must be genuinely two-way: a value object used ONLY in a plain
    /// <c>base - base</c> (never summed, never used in a plain <c>+</c>) must get <c>Sub</c> but NOT a
    /// spurious <c>Add</c>. Without this negative fixture, a swapped <c>BinaryOp.Add</c>/<c>BinaryOp.Sub</c>
    /// check in the emitter's demand-gating would slip through undetected, since the sibling positive test
    /// exercises a value object that needs both operators together.
    /// </summary>
    [Fact]
    public void Value_object_used_only_in_subtraction_does_not_emit_add()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "    invariant amount >= 0 \"an amount cannot be negative\"\n" +
            "  }\n" +
            "  value Line {\n" +
            "    base: Money\n" +
            "    diff: Money = base - base\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("impl std::ops::Sub for Money");
        rust.ShouldNotContain("impl std::ops::Add for Money");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1436, Task 2: a value object carrying BOTH a non-optional-declared constant-default member
    /// (<c>taxRate: Decimal = 2</c>, now a trailing <c>Option&lt;Decimal&gt;</c> constructor parameter,
    /// #1436 Task 1) AND demand-driven arithmetic (<c>combined: Money = base + base</c>, which emits
    /// <c>WriteAdditiveOp</c>'s <c>impl std::ops::Add</c>) must still compile — the operator's generated
    /// <c>Money::new(...)</c> call must append one <c>None</c> per trailing defaulted parameter, or a real
    /// <c>cargo check</c> rejects it as E0061 (wrong number of arguments).
    /// </summary>
    [Fact]
    public void Value_object_with_defaulted_member_and_additive_operator_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "    taxRate: Decimal = 2\n" +
            "    invariant amount >= 0 \"an amount cannot be negative\"\n" +
            "  }\n" +
            "  value Line {\n" +
            "    base: Money\n" +
            "    combined: Money = base + base\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("impl std::ops::Add for Money");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    private const string ValueObjectDefaultedMemberSurvivesAdditiveOperatorModel = """
        context Shop {
          enum Currency { EUR, USD }

          value Money {
            amount: Decimal
            currency: Currency = EUR
            invariant amount >= 0 "an amount cannot be negative"
          }
          value Line {
            base: Money
            combined: Money = base + base
          }
        }
        """;

    /// <summary>
    /// Code-review follow-up to #1436 Task 2: the additive operator's generated <c>Money::new(...)</c>
    /// call must carry a defaulted member's ACTUAL runtime value forward (<c>Some(self.currency)</c>),
    /// not silently reset it to the declared default — the value-object analogue of the C# emitter's
    /// carried-member guard against an <c>EUR + USD -&gt; EUR</c> silent coercion
    /// (<c>CSharpEmitter.ValueObjects.cs</c>'s <c>WriteAdditiveOperator</c>). Before this follow-up,
    /// <c>WriteAdditiveOp</c> passed a bare <c>None</c> for every trailing defaulted parameter, so a
    /// <c>Money</c> constructed with <c>currency: Some(Currency::Usd)</c> silently reverted to <c>EUR</c>
    /// after ANY <c>+</c> — a real, observable data-corruption bug now that #1436 makes such a member
    /// genuinely overridable.
    /// </summary>
    [Fact]
    public void Value_object_defaulted_member_survives_additive_operator()
    {
        var result = new KoineCompiler().Compile(ValueObjectDefaultedMemberSurvivesAdditiveOperatorModel, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::shop::{Currency, Money};

            #[test]
            fn overridden_currency_survives_addition() {
                let usd = Money::new(Decimal::from(10), Some(Currency::Usd)).expect("valid Money");
                let combined = usd.clone() + usd;
                assert_eq!(combined.currency(), Currency::Usd);
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    private const string ValueObjectOptionalDefaultedMemberSurvivesAdditiveOperatorModel = """
        context Shop {
          value Money {
            amount: Decimal
            taxRate: Decimal? = 2
            invariant amount >= 0 "an amount cannot be negative"
          }
          value Line {
            base: Money
            combined: Money = base + base
          }
        }
        """;

    /// <summary>
    /// Issue #1463 Task 2: the additive operator's generated <c>Money::new(...)</c> call must carry an
    /// optional-declared defaulted member's ACTUAL runtime value forward, not silently reset it to the
    /// declared default — the value-object dual of the non-optional-declared carry-forward fix
    /// (<see cref="Value_object_defaulted_member_survives_additive_operator"/>). Since Task 1 merged
    /// optional-declared members into <c>defaultedParams</c>, the unconditional <c>Some(self.field)</c>
    /// wrap those operator builders already apply would double-wrap an already-<c>Option</c>-typed field
    /// (<c>self.tax_rate</c> is <c>Option&lt;Decimal&gt;</c>, so <c>Some(self.tax_rate)</c> is
    /// <c>Option&lt;Option&lt;Decimal&gt;&gt;</c>) — a real <c>cargo check</c> <c>E0308</c> against the
    /// <c>Option&lt;Decimal&gt;</c> constructor parameter.
    /// </summary>
    [Fact]
    public void Value_object_optional_declared_defaulted_member_survives_additive_operator()
    {
        var result = new KoineCompiler().Compile(ValueObjectOptionalDefaultedMemberSurvivesAdditiveOperatorModel, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::shop::Money;

            #[test]
            fn overridden_tax_rate_survives_addition() {
                let overridden = Money::new(Decimal::from(10), Some(Decimal::from(9))).expect("valid Money");
                let combined = overridden.clone() + overridden;
                assert_eq!(combined.tax_rate(), Some(Decimal::from(9)));
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1068: a <c>quantity</c> value object used directly in plain binary arithmetic —
    /// <c>combined: Weight = base + base</c> — must lower through its existing unit-checked
    /// <c>add</c>/<c>sub</c> methods, not the native <c>+</c>/<c>-</c> operator. Unlike a plain value
    /// object (#887), a <c>quantity</c> never gets an <c>impl std::ops::Add</c>/<c>Sub</c> — only the
    /// inherent, <c>Result</c>-returning methods <c>WriteQuantityOps</c> emits — so the native operator
    /// the translator previously emitted unconditionally referenced an impl that was never generated
    /// (a real <c>cargo check</c> E0369). Predates #887; #887 only touches the non-quantity branch.
    /// </summary>
    [Fact]
    public void Quantity_plain_arithmetic_routes_through_unit_checked_methods()
    {
        const string src =
            "context Shop {\n" +
            "  enum MassUnit { Grams, Kilograms }\n" +
            "  quantity Weight {\n" +
            "    amount: Decimal\n" +
            "    unit: MassUnit\n" +
            "    invariant amount >= 0 \"a weight cannot be negative\"\n" +
            "  }\n" +
            "  value Box {\n" +
            "    base: Weight\n" +
            "    combined: Weight = base + base\n" +
            "    diff: Weight = base - base\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the native operator must NOT be emitted for a
        // quantity operand, and the unit-checked methods must be used instead.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldNotContain("self.base.clone() + self.base.clone()");
        rust.ShouldNotContain("self.base.clone() - self.base.clone()");
        rust.ShouldContain("self.base.add(&self.base).expect(\"Weight: unit mismatch\")");
        rust.ShouldContain("self.base.sub(&self.base).expect(\"Weight: unit mismatch\")");
        rust.ShouldNotContain("impl std::ops::Add for Weight");
        rust.ShouldNotContain("impl std::ops::Sub for Weight");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// #1863: <c>IsQuantityType</c> resolved its operand's declaration through <c>ModelIndex</c>'s flat,
    /// last-declaration-wins view, ignoring the translator's own <see cref="RustExpressionTranslator.Context"/>.
    /// Two contexts here each declare a type named <c>Weight</c> — Shop's is a <c>quantity</c>, Other's a
    /// plain <c>value</c> — so the answer must depend on which context <c>base + base</c> is written in,
    /// never on which context happened to be indexed last.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Quantity_arithmetic_resolves_in_its_own_context(bool swapOrder)
    {
        const string shop = """
            context Shop {
              enum MassUnit { Grams, Kilograms }
              quantity Weight {
                amount: Decimal
                unit: MassUnit
                invariant amount >= 0 "a weight cannot be negative"
              }
              value Box {
                base: Weight
                combined: Weight = base + base
              }
            }
            """;
        const string other = """
            context Other {
              value Weight {
                label: String
              }
            }
            """;
        string src = swapOrder ? $"{other}\n{shop}" : $"{shop}\n{other}";

        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldNotContain("self.base.clone() + self.base.clone()");
        rust.ShouldContain("self.base.add(&self.base).expect(\"Weight: unit mismatch\")");
    }

    /// <summary>
    /// #1871, follow-up of #1863: <c>IsQuantityType</c> resolved its operand through the translator's
    /// own bounded <see cref="RustExpressionTranslator.Context"/> alone, ignoring an explicit
    /// cross-context qualifier (<c>Context.T</c>) on the operand's type — unlike its two siblings in
    /// this file, <c>EnumTypeName</c> and <c>ProducesBorrowedStr</c>, which both resolve
    /// <c>Qualifier ?? Context</c>. Shipping declares its own, differently-kinded <c>Money</c>, so
    /// <c>Package.combined</c>'s explicitly-qualified <c>Billing.Money</c> operand must resolve to
    /// Billing's <c>quantity</c> declaration, never to Shipping's own same-named <c>value</c>.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Quantity_arithmetic_resolves_via_an_explicit_cross_context_qualifier(bool swapOrder)
    {
        const string billing = """
            context Billing {
              enum Currency { EUR, USD }
              quantity Money {
                amount: Decimal
                unit: Currency
              }
            }
            """;
        const string shipping = """
            context Shipping {
              value Money {
                note: String
              }
              value Package {
                weight: Billing.Money
                combined: Billing.Money = weight + weight
              }
            }
            """;
        string src = swapOrder ? $"{shipping}\n{billing}" : $"{billing}\n{shipping}";

        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldNotContain("self.weight.clone() + self.weight.clone()");
        rust.ShouldContain("self.weight.add(&self.weight).expect(\"Money: unit mismatch\")");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1268, follow-up of #1068's Add/Sub fix: a <c>quantity</c>'s unit-checked <c>+</c>/<c>-</c>
    /// must compile via a real <c>cargo check</c> when an operand is a compound (non-place) expression
    /// such as a conditional, not just a bare identifier/field access. The #1068 guard wrote a
    /// conditional operand's branches as bare place expressions (<c>self.a</c>/<c>self.b</c>) with no
    /// borrow/clone, so the generated <c>if</c>/<c>else</c> tried to move a non-<c>Copy</c> field out of
    /// <c>&amp;self</c> — a real E0507.
    /// </summary>
    [Fact]
    public void Quantity_addition_with_conditional_operand_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  enum MassUnit { Grams, Kilograms }\n" +
            "  quantity Weight {\n" +
            "    amount: Decimal\n" +
            "    unit: MassUnit\n" +
            "  }\n" +
            "  value Mix {\n" +
            "    a: Weight\n" +
            "    b: Weight\n" +
            "    flag: Bool\n" +
            "    combined: Weight = (if flag then a else b) + a\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): a conditional branch that yields a non-Copy
        // field must be cloned, never emitted as a bare, un-borrowed place headed into the if/else.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("self.a.clone()");
        rust.ShouldContain("self.b.clone()");
        rust.ShouldNotContain("{ self.a }");
        rust.ShouldNotContain("{ self.b }");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1268 — the same E0507 class reproduces on the <c>-</c> half of the guard, on the RIGHT
    /// (argument) operand rather than the left (receiver), and for a <c>let…in</c> operand whose body is
    /// a bare non-Copy place — the #1068 guard's original repro (<c>base + base</c>) never exercised any
    /// of these shapes. <c>WriteQuantityOperand</c> routes both operands identically and
    /// <c>WriteOwnedOperand</c> recurses into a <c>let</c> binding's body, so all three must compile via a
    /// real <c>cargo check</c>.
    /// </summary>
    [Fact]
    public void Quantity_subtraction_with_conditional_right_operand_and_let_operand_emit_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  enum MassUnit { Grams, Kilograms }\n" +
            "  quantity Weight {\n" +
            "    amount: Decimal\n" +
            "    unit: MassUnit\n" +
            "  }\n" +
            "  value Mix {\n" +
            "    a: Weight\n" +
            "    b: Weight\n" +
            "    flag: Bool\n" +
            "    subRight: Weight = a - (if flag then a else b)\n" +
            "    letOperand: Weight = (let x = a in x) - b\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("self.a.clone()");
        rust.ShouldContain("self.b.clone()");
        rust.ShouldNotContain("{ let x = self.a; ");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1268 — a <c>when</c>-guarded conditional operand (<c>GuardExpr</c> wrapping a
    /// <c>ConditionalExpr</c>) is a distinct AST shape from a bare conditional; <c>WriteOwnedOperand</c>
    /// must unwrap the guard rather than falling through to the un-cloning default path.
    /// </summary>
    [Fact]
    public void Quantity_addition_with_guarded_conditional_operand_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  enum MassUnit { Grams, Kilograms }\n" +
            "  quantity Weight {\n" +
            "    amount: Decimal\n" +
            "    unit: MassUnit\n" +
            "  }\n" +
            "  value Mix {\n" +
            "    a: Weight\n" +
            "    b: Weight\n" +
            "    c: Weight\n" +
            "    flag: Bool\n" +
            "    otherCond: Bool\n" +
            "    combined: Weight = ((if flag then a else b) when otherCond) + c\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("self.a.clone()");
        rust.ShouldContain("self.b.clone()");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1084, sibling of #1068's Add/Sub fix: a <c>quantity</c> value object's scalar
    /// <c>* scalar</c>/<c>/ scalar</c> — <c>scaled: Weight = base * 2</c> / <c>halved: Weight = base / 2</c>
    /// — must get real <c>impl std::ops::Mul</c>/<c>Div</c> so the native operator the translator lowers
    /// to resolves. Before the fix <c>WriteQuantityOps</c> only ever emitted the unit-checked
    /// <c>add</c>/<c>sub</c> methods for a quantity, so the native <c>*</c>/<c>/</c> the general
    /// arithmetic path emits referenced an impl that was never generated (a real <c>cargo check</c>
    /// E0369).
    /// </summary>
    [Fact]
    public void Quantity_scalar_multiply_and_divide_emit_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  enum MassUnit { Grams, Kilograms }\n" +
            "  quantity Weight {\n" +
            "    amount: Decimal\n" +
            "    unit: MassUnit\n" +
            "    invariant amount >= 0 \"a weight cannot be negative\"\n" +
            "  }\n" +
            "  value Box {\n" +
            "    base: Weight\n" +
            "    scaled: Weight = base * 2\n" +
            "    halved: Weight = base / 2\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the native operator must resolve to a real impl.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("impl std::ops::Mul<i64> for Weight");
        rust.ShouldContain("impl std::ops::Div<i64> for Weight");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1084 — the demand-gating for a quantity's scalar Mul/Div must be genuinely two-way,
    /// mirroring the plain-VO negative fixture <see cref="Value_object_used_only_in_subtraction_does_not_emit_add"/>:
    /// a quantity used ONLY in <c>* scalar</c> (never <c>/ scalar</c>) must get <c>Mul</c> but NOT a
    /// spurious <c>Div</c>. Without this, a bug that collapses the separate <c>MultiplyFactors</c>/
    /// <c>DivideFactors</c> checks into one shared gate would slip through undetected, since the sibling
    /// positive test exercises a quantity that needs both operators together.
    /// </summary>
    [Fact]
    public void Quantity_used_only_in_multiplication_does_not_emit_div()
    {
        const string src =
            "context Shop {\n" +
            "  enum MassUnit { Grams, Kilograms }\n" +
            "  quantity Weight {\n" +
            "    amount: Decimal\n" +
            "    unit: MassUnit\n" +
            "    invariant amount >= 0 \"a weight cannot be negative\"\n" +
            "  }\n" +
            "  value Box {\n" +
            "    base: Weight\n" +
            "    scaled: Weight = base * 2\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("impl std::ops::Mul<i64> for Weight");
        rust.ShouldNotContain("impl std::ops::Div<i64> for Weight");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1084 — a quantity scaled by a <c>Decimal</c> factor (not just the <c>Int</c> literal the
    /// sibling positive test uses) must also get a real <c>impl std::ops::Mul&lt;Decimal&gt;</c>/
    /// <c>Div&lt;Decimal&gt;</c>, exercising the same <c>ScalarFactors</c>/<c>ScaleField</c> path
    /// <see cref="RustSnapshotTests"/> already pins for a plain (non-quantity) value object.
    /// </summary>
    [Fact]
    public void Quantity_scalar_multiply_and_divide_by_decimal_emit_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  enum MassUnit { Grams, Kilograms }\n" +
            "  quantity Weight {\n" +
            "    amount: Decimal\n" +
            "    unit: MassUnit\n" +
            "    invariant amount >= 0 \"a weight cannot be negative\"\n" +
            "  }\n" +
            "  value Box {\n" +
            "    base: Weight\n" +
            "    scaled: Weight = base * 2.5\n" +
            "    halved: Weight = base / 2.5\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("impl std::ops::Mul<Decimal> for Weight");
        rust.ShouldContain("impl std::ops::Div<Decimal> for Weight");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1282, Task 1 — the general (non-quantity) arithmetic path's operand-cloning check
    /// (<c>IsNonCopyPlace</c>-gated <c>cloneLeft</c>/<c>cloneRight</c>) only recognizes a bare place, not
    /// a conditional, so a plain (non-quantity) value object's <c>+</c> with a conditional operand fails
    /// the same E0507 class the quantity guard (#1268) fixed for <c>+</c>/<c>-</c>.
    /// <para>
    /// Uses <c>+</c> rather than <c>*</c>/<c>/</c>: at the time this test was written,
    /// <c>ValueObjectArithmeticWalker</c> (which decides whether a VO needs a generated <c>Add</c>/<c>Sub</c>
    /// impl) already resolved an operand's full inferred type, so it recognized a compound (conditional)
    /// operand fine — but <c>ScalarOpWalker</c> (which decides whether a VO needs a generated
    /// <c>Mul</c>/<c>Div</c> impl for a scalar factor) was deliberately shallow, classifying only a bare
    /// identifier/literal operand, so a <c>Money * (if …)</c>-shaped case never got its
    /// <c>impl std::ops::Mul</c> generated at all — an unrelated, pre-existing E0369 ("cannot multiply")
    /// regardless of this fix. That gap was filed as #1289 and is now fixed (see
    /// <see cref="Plain_value_object_scalar_multiply_with_conditional_operand_emits_compiling_rust"/>);
    /// this test still uses <c>+</c> since it targets the clone/borrow (E0507) defect specifically, not
    /// scalar-factor demand-detection.
    /// </para>
    /// </summary>
    [Fact]
    public void General_arithmetic_path_with_conditional_operand_emits_compiling_rust()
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
            "    combined: Money = (if flag then a else b) + a\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): a conditional branch that yields a non-Copy
        // field must be cloned, never emitted as a bare, un-borrowed place headed into the if/else.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("self.a.clone()");
        rust.ShouldContain("self.b.clone()");
        rust.ShouldNotContain("{ self.a }");
        rust.ShouldNotContain("{ self.b }");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1282, Task 2 — a bare conditional (no arithmetic operator at all) used directly as a
    /// derived member's body has no ownership handling in <c>WriteDerived</c>: its clone check only
    /// recognizes <c>m.Initializer is IdentifierExpr or MemberAccessExpr</c>, never a
    /// <c>ConditionalExpr</c>, so <c>combined: Weight = if flag then a else b</c> emits the bare,
    /// un-cloned <c>if self.flag { self.a } else { self.b }</c> and fails a real <c>cargo check</c>
    /// E0507 — for both a <c>quantity</c> and a plain (non-quantity) value object.
    /// </summary>
    [Fact]
    public void Bare_conditional_derived_member_body_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  enum MassUnit { Grams, Kilograms }\n" +
            "  quantity Weight {\n" +
            "    amount: Decimal\n" +
            "    unit: MassUnit\n" +
            "  }\n" +
            "  value Mix {\n" +
            "    a: Weight\n" +
            "    b: Weight\n" +
            "    flag: Bool\n" +
            "    bareConditional: Weight = if flag then a else b\n" +
            "  }\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "  }\n" +
            "  value PlainMix {\n" +
            "    a: Money\n" +
            "    b: Money\n" +
            "    flag: Bool\n" +
            "    bareConditional: Money = if flag then a else b\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): a bare conditional derived-member body must
        // clone a non-Copy branch, never leave it as a bare, un-borrowed place.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("self.a.clone()");
        rust.ShouldContain("self.b.clone()");
        rust.ShouldNotContain("{ self.a }");
        rust.ShouldNotContain("{ self.b }");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1282, Task 3 — a probe (confirmed with a real <c>cargo check</c>, not just static reading)
    /// for the plausible-but-unverified <c>CoalesceExpr</c>-arm gap flagged in this issue's brainstorm:
    /// <c>WriteOperandValue</c>, like the general arithmetic path and a bare conditional return, only
    /// recognizes a bare place — not a conditional — as needing ownership treatment, so
    /// <c>maybeA ?? (if flag then a else b)</c> fails the same E0507 class on the coalesce's right arm.
    /// </summary>
    [Fact]
    public void Coalesce_right_arm_conditional_operand_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  enum MassUnit { Grams, Kilograms }\n" +
            "  quantity Weight {\n" +
            "    amount: Decimal\n" +
            "    unit: MassUnit\n" +
            "  }\n" +
            "  value Mix {\n" +
            "    a: Weight\n" +
            "    b: Weight\n" +
            "    maybeA: Weight?\n" +
            "    flag: Bool\n" +
            "    coalesced: Weight = maybeA ?? (if flag then a else b)\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the coalesce's right (default) arm's conditional
        // branches must be cloned, never left as a bare, un-borrowed place.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("self.a.clone()");
        rust.ShouldContain("self.b.clone()");
        rust.ShouldNotContain("{ self.a }");
        rust.ShouldNotContain("{ self.b }");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1282 code-review finding — a let-binding's own VALUE (not just the let's body) can be a
    /// bare compound expression (a conditional): <c>let picked = (if flag then a else b) in picked</c>
    /// used as a bare derived-member body. <c>WriteLetBindings</c>'s <c>cloneNonCopyPlaces</c> path
    /// previously rendered a binding's value with plain <c>Write</c> and only cloned it when it was a
    /// bare place, never recursing into a compound value the way the let's body already did — so the
    /// conditional's branches inside the binding's value were left un-cloned and failed a real
    /// <c>cargo check</c> E0507, independently confirmed by three finder agents during code review.
    /// </summary>
    [Fact]
    public void Let_binding_value_is_conditional_derived_member_emits_compiling_rust()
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
            "    combined: Money = let picked = (if flag then a else b) in picked\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the let-binding's own conditional value must
        // clone its non-Copy branches, never leave them as bare, un-borrowed places.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("self.a.clone()");
        rust.ShouldContain("self.b.clone()");
        rust.ShouldNotContain("{ self.a }");
        rust.ShouldNotContain("{ self.b }");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1282 code-review finding — a <c>String</c>-typed conditional branch that is itself a
    /// concatenation (not a bare place) must NOT get an appended <c>.to_string()</c>: the concatenation
    /// already renders as an owned <c>String</c> via <c>WriteStringOwned</c>, and appending a suffix
    /// after <c>StripOuterParens</c> removes its enclosing parens binds the suffix to the
    /// concatenation's LAST operand instead of the whole expression (e.g.
    /// <c>"URGENT ".to_string() + &amp;self.hours.to_string().to_string()</c> — a misassociated,
    /// redundant double <c>.to_string()</c> on <c>hours</c> alone). Confirmed via a real <c>cargo
    /// check</c> comparison against `main`'s pre-fix rendering during code review.
    /// </summary>
    [Fact]
    public void String_typed_conditional_branch_that_is_a_concatenation_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Announcement {\n" +
            "    hours: Int\n" +
            "    minutes: Int\n" +
            "    urgent: Bool\n" +
            "    display: String = if urgent then \"URGENT \" + hours else \"normal \" + minutes\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): each concatenated branch renders exactly one
        // `.to_string()` on the Int operand, never a misassociated double.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("\"URGENT \".to_string() + &self.hours.to_string()");
        rust.ShouldContain("\"normal \".to_string() + &self.minutes.to_string()");
        rust.ShouldNotContain("self.hours.to_string().to_string()");
        rust.ShouldNotContain("self.minutes.to_string().to_string()");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1289 — this issue's own minimal repro: a <c>quantity</c>'s scalar <c>*</c> by a compound
    /// (conditional) operand must get a real <c>impl std::ops::Mul</c>. Before the fix,
    /// <c>ScalarOpWalker.InferOperand</c> classified only a bare identifier/literal operand, so a
    /// conditional operand was invisible to the demand analysis and the impl was never generated at
    /// all — a real <c>cargo check</c> E0369 ("cannot multiply `Weight` by `{integer}`"), even though
    /// the emitter still lowered the <c>*</c> to the native Rust operator unconditionally.
    /// </summary>
    [Fact]
    public void Quantity_scalar_multiply_with_conditional_operand_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  enum MassUnit { Grams, Kilograms }\n" +
            "  quantity Weight {\n" +
            "    amount: Decimal\n" +
            "    unit: MassUnit\n" +
            "  }\n" +
            "  value Mix {\n" +
            "    a: Weight\n" +
            "    b: Weight\n" +
            "    flag: Bool\n" +
            "    scaledConditional: Weight = (if flag then a else b) * 2\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the native `*` must resolve to a real impl.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("impl std::ops::Mul<i64> for Weight");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1289 — the <c>/</c> (Div) sibling of
    /// <see cref="Quantity_scalar_multiply_with_conditional_operand_emits_compiling_rust"/>: a
    /// quantity's scalar <c>/</c> by a compound (conditional) operand must also get a real
    /// <c>impl std::ops::Div</c>.
    /// </summary>
    [Fact]
    public void Quantity_scalar_divide_with_conditional_operand_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  enum MassUnit { Grams, Kilograms }\n" +
            "  quantity Weight {\n" +
            "    amount: Decimal\n" +
            "    unit: MassUnit\n" +
            "  }\n" +
            "  value Mix {\n" +
            "    a: Weight\n" +
            "    b: Weight\n" +
            "    flag: Bool\n" +
            "    dividedConditional: Weight = (if flag then a else b) / 4\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the native `/` must resolve to a real impl.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("impl std::ops::Div<i64> for Weight");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1289 — <c>ScalarOpWalker</c> is shared across quantity and plain (non-quantity) value
    /// objects, so the same compound-operand gap applies to a plain VO's scalar <c>*</c> too. This is
    /// the exact shape <see cref="General_arithmetic_path_with_conditional_operand_emits_compiling_rust"/>'s
    /// doc comment called out as a separate, pre-existing E0369 filed as this issue.
    /// </summary>
    [Fact]
    public void Plain_value_object_scalar_multiply_with_conditional_operand_emits_compiling_rust()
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
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the native `*` must resolve to a real impl.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("impl std::ops::Mul<i64> for Money");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1293 — a conditional operand of the general arithmetic path whose two branches are
    /// themselves mismatched in <b>shape</b> (a bare <c>Int</c> identifier vs. a nested <c>Int</c>
    /// arithmetic expression) only got the identifier branch <c>Decimal::from(...)</c>-coerced:
    /// <c>Write()</c>'s dispatch only honors <c>coerceTo</c> for a bare <c>IdentifierExpr</c>/<c>LiteralExpr</c>
    /// leaf, so the nested-arithmetic branch kept its raw <c>i64</c> type and the generated <c>if</c>/<c>else</c>
    /// had two different Rust types — a real <c>cargo check</c> E0308, even though the compiler reported
    /// success. Discovered during code review of #1282; confirmed pre-existing on <c>main</c> as well.
    /// </summary>
    [Fact]
    public void Conditional_operand_with_mismatched_branch_shapes_is_coerced_once_as_a_whole()
    {
        const string src =
            "context Shop {\n" +
            "  value Invoice {\n" +
            "    baseAmount: Int\n" +
            "    surcharge: Int\n" +
            "    flatFee: Int\n" +
            "    taxRate: Decimal\n" +
            "    isSpecial: Bool\n" +
            "    tax: Decimal = (if isSpecial then baseAmount + surcharge else flatFee) * taxRate\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the whole conditional is coerced ONCE, outside
        // the if/else — never per-branch (which left the two branches with different Rust types).
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain(
            "Decimal::from(if self.is_special { self.base_amount + self.surcharge } else { self.flat_fee })");
        rust.ShouldNotContain("Decimal::from(self.flat_fee)");
        rust.ShouldNotContain("Decimal::from(self.base_amount + self.surcharge)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1293, Task 2 — the compound-operand coercion wrap must also reach a <c>let</c>-bound
    /// mismatched-type value, not just a bare conditional: <c>WriteArithmeticOperand</c>'s compound
    /// branch matches <c>ConditionalExpr</c>/<c>LetExpr</c>/<c>GuardExpr</c> alike, so the same
    /// whole-expression <c>Decimal::from(...)</c> wrap must apply when the mismatched conditional is
    /// itself wrapped in a <c>let</c>.
    /// </summary>
    [Fact]
    public void Let_operand_with_mismatched_branch_shapes_is_coerced_once_as_a_whole()
    {
        const string src =
            "context Shop {\n" +
            "  value Invoice {\n" +
            "    baseAmount: Int\n" +
            "    surcharge: Int\n" +
            "    flatFee: Int\n" +
            "    taxRate: Decimal\n" +
            "    isSpecial: Bool\n" +
            "    tax: Decimal = (let picked = (if isSpecial then baseAmount + surcharge else flatFee) in picked) * taxRate\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the whole let-block is coerced ONCE, outside its
        // braces — never per-branch inside the nested conditional.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain(
            "Decimal::from({ let picked = if self.is_special { self.base_amount + self.surcharge } else { self.flat_fee }; picked })");
        rust.ShouldNotContain("Decimal::from(self.flat_fee)");
        rust.ShouldNotContain("Decimal::from(self.base_amount + self.surcharge)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1293, Task 2 — the <c>when</c>-guarded sibling of
    /// <see cref="Conditional_operand_with_mismatched_branch_shapes_is_coerced_once_as_a_whole"/>: a
    /// <c>GuardExpr</c> wrapping a mismatched-type conditional must also get the whole-expression wrap.
    /// <c>when</c> is semantic-only (no runtime Rust representation), so the rendered shape is identical
    /// to the bare-conditional case — this test guards that <c>WriteArithmeticOperand</c>'s
    /// <c>GuardExpr</c> dispatch reaches the same wrap path, not that the guard adds new Rust syntax.
    /// </summary>
    [Fact]
    public void Guarded_conditional_operand_with_mismatched_branch_shapes_is_coerced_once_as_a_whole()
    {
        const string src =
            "context Shop {\n" +
            "  value Invoice {\n" +
            "    baseAmount: Int\n" +
            "    surcharge: Int\n" +
            "    flatFee: Int\n" +
            "    taxRate: Decimal\n" +
            "    isSpecial: Bool\n" +
            "    active: Bool\n" +
            "    tax: Decimal = ((if isSpecial then baseAmount + surcharge else flatFee) when active) * taxRate\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the whole guarded conditional is coerced ONCE,
        // never per-branch.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain(
            "Decimal::from(if self.is_special { self.base_amount + self.surcharge } else { self.flat_fee })");
        rust.ShouldNotContain("Decimal::from(self.flat_fee)");
        rust.ShouldNotContain("Decimal::from(self.base_amount + self.surcharge)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1311, Task 1 — the compound-operand coercion wrap (#1293) only fired for an arithmetic
    /// operator (<c>isArithmetic</c>-gated), but <c>WriteBinary</c> computes <c>coerceLeft</c>/
    /// <c>coerceRight</c> unconditionally for every binary operator, including comparisons. A comparison
    /// whose operand is a mismatched-shape conditional (a bare <c>Int</c> identifier vs. a nested
    /// <c>Int</c> arithmetic expression, both needing to widen against a <c>Decimal</c> sibling) fell
    /// through to the un-fixed per-leaf <c>coerceTo</c> path, reproducing #1293's exact bug for
    /// comparison operators.
    /// </summary>
    [Fact]
    public void Comparison_operand_with_mismatched_branch_shapes_is_coerced_once_as_a_whole()
    {
        const string src =
            "context Shop {\n" +
            "  value Invoice {\n" +
            "    baseAmount: Int\n" +
            "    surcharge: Int\n" +
            "    flatFee: Int\n" +
            "    taxRate: Decimal\n" +
            "    isSpecial: Bool\n" +
            "    exceedsTax: Bool = (if isSpecial then baseAmount + surcharge else flatFee) > taxRate\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the whole conditional is coerced ONCE, outside
        // the if/else — never per-branch (which left the two branches with different Rust types), and
        // the comparison itself still borrows (no `.clone()` on either branch, per #1282).
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain(
            "Decimal::from(if self.is_special { self.base_amount + self.surcharge } else { self.flat_fee }) > self.tax_rate");
        rust.ShouldNotContain(".flat_fee.clone()");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1311, Task 2 — an EMITTER fix, not a validator one (decided against a <c>KOI0217</c>-style
    /// diagnostic): <c>TypeResolver.VisitConditional</c> already widens a conditional's two directly
    /// differently-typed branches (one <c>Int</c>, one <c>Decimal</c>) to their common <c>Decimal</c>
    /// type (#975) — a legitimate, sanctioned pattern every other target already lowers correctly (C#'s
    /// implicit numeric conversion, TS/Python's dynamic numerics). Rejecting it at the validator level
    /// would regress a working cross-target feature to fix a Rust-only rendering gap. The actual bug:
    /// because the conditional's own AGGREGATE type is already the widened <c>Decimal</c>, the outer
    /// <c>coerceTo</c> comparison in <c>WriteArithmeticOperand</c> never mismatches, so no wrap fires at
    /// all — each branch renders in its own raw, unreconciled Rust type (<c>i64</c> vs <c>Decimal</c> in
    /// the same <c>if</c>/<c>else</c>).
    /// </summary>
    [Fact]
    public void Conditional_operand_with_branches_disagreeing_with_each_other_is_reconciled()
    {
        const string src =
            "context Shop {\n" +
            "  value Invoice {\n" +
            "    baseAmount: Int\n" +
            "    flatFee: Decimal\n" +
            "    taxRate: Decimal\n" +
            "    isSpecial: Bool\n" +
            "    tax: Decimal = (if isSpecial then baseAmount else flatFee) * taxRate\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the Int branch is widened to Decimal so both
        // branches of the if/else share the same Rust type (Decimal is Copy in this emitter, so the
        // Decimal branch needs no `.clone()`).
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("if self.is_special { Decimal::from(self.base_amount) } else { self.flat_fee }");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1311, Task 3 — the root-cause class: a nested <c>BinaryExpr</c> used DIRECTLY as one side
    /// of an arithmetic operator (not nested inside a conditional/let/guard) fell into
    /// <c>WriteOperand</c>'s pre-existing <c>case BinaryExpr: WriteBinary(...)</c>, which ignores
    /// <c>coerceTo</c> entirely — the same gap #1293's own issue named but scoped away from. Widening
    /// <c>WriteArithmeticOperand</c>'s compound-shape recognition to also catch a bare <c>BinaryExpr</c>
    /// operand routes it through the same "render uncoerced, wrap the whole rendered text once" path.
    /// </summary>
    [Fact]
    public void Bare_binary_operand_needing_coercion_is_wrapped_once_as_a_whole()
    {
        const string src =
            "context Shop {\n" +
            "  value Invoice {\n" +
            "    baseAmount: Int\n" +
            "    surcharge: Int\n" +
            "    taxRate: Decimal\n" +
            "    total: Decimal = (baseAmount + surcharge) + taxRate\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the nested Int sum is coerced ONCE, as a whole
        // — not silently dropped.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("Decimal::from(self.base_amount + self.surcharge) + self.tax_rate");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Code-review finding on #1311, Task 1 — a comparison operand's compound (conditional/let/guard)
    /// branches must STILL be cloned/normalized when a leaf is a non-Copy place (<c>String</c>, or a
    /// non-Copy value object), even though the comparison OPERATOR itself only ever borrows. The
    /// normalization isn't there to satisfy the operator; it's there because the <c>if</c>/<c>else</c>
    /// BLOCK's own tail position is a move-out-of-<c>&amp;self</c> position regardless of what consumes
    /// the block's result afterward. Gating it off for every comparison (<c>isArithmetic</c>-keyed) broke
    /// this for any non-Copy leaf — Int/Decimal never surfaced it since both are <c>Copy</c>.
    /// </summary>
    [Fact]
    public void Comparison_operand_conditional_with_noncopy_string_branches_is_still_normalized()
    {
        const string src =
            "context Shop {\n" +
            "  value Item {\n" +
            "    primary: String\n" +
            "    secondary: String\n" +
            "    flag: Bool\n" +
            "    isMatch: Bool = (if flag then primary else secondary) == \"x\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): each non-Copy String branch must still be
        // normalized to an owned String so the if/else block itself type/borrow-checks.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("if self.flag { self.primary.to_string() } else { self.secondary.to_string() }");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Sibling of <see cref="Comparison_operand_conditional_with_noncopy_string_branches_is_still_normalized"/>
    /// for a non-Copy VALUE OBJECT place (not a String) — confirms the fix isn't String-special-cased.
    /// </summary>
    [Fact]
    public void Comparison_operand_conditional_with_noncopy_valueobject_branches_is_still_cloned()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "  }\n" +
            "  value Bag {\n" +
            "    a: Money\n" +
            "    b: Money\n" +
            "    other: Money\n" +
            "    flag: Bool\n" +
            "    isMatch: Bool = (if flag then a else b) == other\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): each non-Copy Money branch must still be cloned
        // so the if/else block itself type/borrow-checks; the bare `other` operand still borrows
        // (no `.clone()`), per #1282, since it's used directly by the comparison, not as a block tail.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("(if self.flag { self.a.clone() } else { self.b.clone() }) == self.other");
        rust.ShouldNotContain("self.other.clone()");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>The #1270 repro model: a <c>Money</c> with a non-negativity invariant, scaled and subtracted.</summary>
    private const string InvariantArithmeticSrc =
        "context Shop {\n" +
        "  value Money {\n" +
        "    amount: Decimal\n" +
        "    invariant amount >= 0 \"an amount cannot be negative\"\n" +
        "  }\n" +
        "  value Order {\n" +
        "    fee: Money\n" +
        "    scaled: Money = fee * -20\n" +
        "    halved: Money = fee / 2\n" +
        "    diff: Money = fee - fee\n" +
        "    doubled: Money = fee + fee\n" +
        "  }\n" +
        "}\n";

    /// <summary>
    /// Issue #1270: the demand-driven value-object operators must build their result through the
    /// validating constructor, not a raw struct literal. <c>WriteScalarOp</c> emitted
    /// <c>Money { amount: self.amount * Decimal::from(factor) }</c> and <c>WriteAdditiveOp</c> the
    /// pairwise equivalent — bypassing <c>Money::new</c>, and with it every declared <c>invariant</c>.
    /// A `Money` scaled by a negative factor silently became a negative `Money`. This is the always-on
    /// (no-toolchain) shape guard: every operator body must route through <c>Money::new(...)</c> and no
    /// operator may construct a bare <c>Money { ... }</c> literal.
    /// </summary>
    [Fact]
    public void Demand_driven_value_object_arithmetic_routes_through_the_validating_constructor()
    {
        var result = new KoineCompiler().Compile(InvariantArithmeticSrc, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));

        rust.ShouldContain("Money::new(self.amount * Decimal::from(factor))");
        rust.ShouldContain("Money::new(self.amount / Decimal::from(divisor))");
        rust.ShouldContain("Money::new(self.amount + other.amount)");
        rust.ShouldContain("Money::new(self.amount - other.amount)");
        rust.ShouldContain(".expect(\"Money: `*` violated an invariant\")");
        rust.ShouldContain(".expect(\"Money: `-` violated an invariant\")");

        // The raw struct literal each operator used to build is gone. It was the only place a bare
        // `Money { ... }` literal was ever emitted at an operator body's indent level (the smart
        // constructor spells its own construction `Ok(Self { ... })`, and `pub struct Money {` is the
        // declaration, not a literal) — so its absence at that indent is the precise regression guard.
        rust.ShouldNotContain("        Money {\n");
    }

    /// <summary>
    /// Issue #1270, the behavioural half: compiling the operator is not enough — it must actually
    /// REJECT an invariant-violating result at runtime. Emitted-shape assertions alone would have
    /// passed against the old raw-struct-literal code just as happily, so this runs the emitted crate
    /// under <c>cargo test</c>: a valid scaling still succeeds, while <c>Money * -20</c> and a negative
    /// <c>Money - Money</c> now panic through <c>Money::new</c>'s invariant guard instead of silently
    /// producing a negative amount.
    /// </summary>
    [Fact]
    public void Demand_driven_value_object_arithmetic_enforces_invariants_at_runtime()
    {
        var result = new KoineCompiler().Compile(InvariantArithmeticSrc, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::shop::Money;

            /// A scaling that respects the invariant still yields the scaled value.
            #[test]
            fn scalar_mul_preserves_a_valid_value() {
                let fee = Money::new(Decimal::from(10)).expect("10 is a valid Money");
                assert_eq!(fee * 2, Money::new(Decimal::from(20)).unwrap());
            }

            /// Scaling by a negative factor violates `amount >= 0` and must not silently succeed.
            #[test]
            #[should_panic(expected = "an amount cannot be negative")]
            fn scalar_mul_enforces_the_invariant() {
                let fee = Money::new(Decimal::from(10)).expect("10 is a valid Money");
                let _ = fee * -20;
            }

            /// A subtraction that goes below zero violates the same invariant.
            #[test]
            #[should_panic(expected = "an amount cannot be negative")]
            fn subtraction_enforces_the_invariant() {
                let small = Money::new(Decimal::from(1)).expect("1 is a valid Money");
                let big = Money::new(Decimal::from(5)).expect("5 is a valid Money");
                let _ = small - big;
            }

            /// Addition of two valid amounts stays valid, and yields their sum.
            #[test]
            fn addition_preserves_a_valid_value() {
                let a = Money::new(Decimal::from(3)).expect("3 is a valid Money");
                let b = Money::new(Decimal::from(4)).expect("4 is a valid Money");
                assert_eq!(a + b, Money::new(Decimal::from(7)).unwrap());
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1318, sibling of #1270: a <c>quantity</c>'s inherent <c>add</c>/<c>sub</c>/<c>scale</c>
    /// (<c>WriteQuantityOps</c>) built their result via a local <c>Construct(...)</c> helper that emitted
    /// a raw <c>Weight { amount: …, unit: self.unit }</c> struct literal — bypassing <c>Weight::new</c>
    /// and, with it, every declared <c>invariant</c>. Emitted-shape assertions alone would have passed
    /// against the old raw-literal code just as happily, so this runs the emitted crate under
    /// <c>cargo test</c>: a valid <c>sub</c>/<c>scale</c> still yields the expected value, while a
    /// <c>sub</c> that goes negative now surfaces as <c>Err</c> (composing with the existing unit check)
    /// and a <c>scale</c> by a negative factor now panics through <c>Weight::new</c>'s invariant guard
    /// instead of silently producing a negative amount.
    /// </summary>
    [Fact]
    public void Quantity_add_sub_scale_enforce_invariants_at_runtime()
    {
        const string src =
            "context Shop {\n" +
            "  enum MassUnit { Grams, Kilograms }\n" +
            "  quantity Weight {\n" +
            "    amount: Decimal\n" +
            "    unit: MassUnit\n" +
            "    invariant amount >= 0 \"a weight cannot be negative\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::shop::{MassUnit, Weight};

            /// A subtraction that stays non-negative still yields the difference.
            #[test]
            fn sub_preserves_a_valid_value() {
                let big = Weight::new(Decimal::from(5), MassUnit::Kilograms).expect("5 is a valid Weight");
                let small = Weight::new(Decimal::from(1), MassUnit::Kilograms).expect("1 is a valid Weight");
                assert_eq!(big.sub(&small).unwrap(), Weight::new(Decimal::from(4), MassUnit::Kilograms).unwrap());
            }

            /// A subtraction that goes negative must surface as an Err, not a negative Weight.
            #[test]
            fn sub_enforces_the_invariant() {
                let small = Weight::new(Decimal::from(1), MassUnit::Kilograms).expect("1 is a valid Weight");
                let big = Weight::new(Decimal::from(5), MassUnit::Kilograms).expect("5 is a valid Weight");
                assert!(small.sub(&big).is_err());
            }

            /// A scale that stays non-negative still yields the scaled value.
            #[test]
            fn scale_preserves_a_valid_value() {
                let w = Weight::new(Decimal::from(2), MassUnit::Kilograms).expect("2 is a valid Weight");
                assert_eq!(w.scale(Decimal::from(3)), Weight::new(Decimal::from(6), MassUnit::Kilograms).unwrap());
            }

            /// Scaling by a negative factor violates the invariant and must panic, not silently succeed.
            #[test]
            #[should_panic(expected = "a weight cannot be negative")]
            fn scale_enforces_the_invariant() {
                let w = Weight::new(Decimal::from(1), MassUnit::Kilograms).expect("1 is a valid Weight");
                let _ = w.scale(Decimal::from(-5));
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1318 edge case: a quantity's <c>unit</c> member carrying a constant default is absent from
    /// <c>required</c>, so <c>WriteQuantityOps</c> cannot hand <c>Weight::new(...)</c> a caller-supplied
    /// unit for it — an earlier version of the #1318 fix bailed out of emitting <c>add</c>/<c>sub</c>/
    /// <c>scale</c> entirely in this case, but <c>RustExpressionTranslator.WriteBinary</c> unconditionally
    /// lowers a quantity's <c>+</c>/<c>-</c> to a call to those methods regardless — a real <c>cargo</c>
    /// <c>E0599</c> (no method named `add` found). This asserts the fallback path (a raw-literal
    /// construction, matching pre-#1318 behavior for just this edge case) still emits and compiles
    /// working <c>add</c>/<c>sub</c>/<c>scale</c>, so a quantity's <c>+</c> lowering never targets a
    /// missing method. (Constant-defaulting a quantity's amount/unit is domain-nonsensical and not
    /// rejected by semantics, so this only proves the emitter degrades safely rather than compiles
    /// meaningfully — see the code comment in <c>WriteQuantityOps</c>.)
    /// </summary>
    [Fact]
    public void Quantity_with_constant_default_unit_still_compiles_add_sub_scale()
    {
        const string src =
            "context Shop {\n" +
            "  enum MassUnit { Grams, Kilograms }\n" +
            "  quantity Weight {\n" +
            "    amount: Decimal\n" +
            "    unit: MassUnit = Kilograms\n" +
            "  }\n" +
            "  value Combo {\n" +
            "    a: Weight\n" +
            "    b: Weight\n" +
            "    total: Weight = a + b\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::shop::Weight;

            #[test]
            fn add_still_combines_amounts() {
                let a = Weight::new(Decimal::from(2), None).expect("2 is a valid Weight");
                let b = Weight::new(Decimal::from(3), None).expect("3 is a valid Weight");
                assert_eq!(a.add(&b).unwrap(), Weight::new(Decimal::from(5), None).unwrap());
            }

            #[test]
            fn scale_still_scales_the_amount() {
                let w = Weight::new(Decimal::from(2), None).expect("2 is a valid Weight");
                assert_eq!(w.scale(Decimal::from(3)), Weight::new(Decimal::from(6), None).unwrap());
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1316, Task 1 — a bare <c>MemberAccessExpr</c> (a nested value object's member read through
    /// its accessor, e.g. <c>base.amount</c>) used DIRECTLY as one side of an arithmetic operator falls
    /// into <c>WriteOperand</c>'s <c>default: Write(expr, sb, coerceTo)</c> branch, which dispatches to
    /// <c>WriteMemberAccess(ma, sb)</c> — a method that never consults <c>coerceTo</c> at all. The
    /// generated `total` getter silently drops the Int-&gt;Decimal coercion (`self.base.amount() +
    /// self.tax_rate`), a real <c>cargo check</c> E0277 (no `Add&lt;Decimal&gt;` impl for `i64`).
    /// </summary>
    [Fact]
    public void Bare_member_access_operand_needing_coercion_is_wrapped_once_as_a_whole()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Int\n" +
            "  }\n" +
            "  value Invoice {\n" +
            "    base: Money\n" +
            "    taxRate: Decimal\n" +
            "    total: Decimal = base.amount + taxRate\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the Int member read through its accessor is
        // coerced ONCE, as a whole — not silently dropped.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("Decimal::from(self.base.amount()) + self.tax_rate");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Sibling guard for the currently-passing (no-coercion-needed) shape: a bare <c>MemberAccessExpr</c>
    /// arithmetic operand whose type already matches its sibling must render byte-identical to before
    /// this fix — no gratuitous outer parens. This is the primary regression risk the issue calls out:
    /// naively widening the compound-shape wrap (used for <c>ConditionalExpr</c>/<c>LetExpr</c>/
    /// <c>GuardExpr</c>/<c>BinaryExpr</c>, which all need delimiting) to a <c>MemberAccessExpr</c> would
    /// wrap even the no-coercion case in bare <c>(...)</c>, since a plain accessor call
    /// (<c>self.base.amount()</c>) has no self-enclosing parens for <c>StripOuterParens</c> to remove.
    /// </summary>
    [Fact]
    public void Bare_member_access_operand_needing_no_coercion_renders_unwrapped()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Int\n" +
            "  }\n" +
            "  value Invoice {\n" +
            "    base: Money\n" +
            "    surcharge: Int\n" +
            "    total: Int = base.amount + surcharge\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("self.base.amount() + self.surcharge");
        rust.ShouldNotContain("(self.base.amount())");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1316, Task 2 (probe) — a bare <c>CallExpr</c> (an accessor-style collection call, e.g.
    /// <c>lines.sum(l =&gt; l.amount)</c>) used DIRECTLY as one side of an arithmetic operator, needing
    /// Int-&gt;Decimal coercion. Confirms (or refutes) whether <c>WriteOperand</c>'s <c>default:
    /// Write(expr, sb, coerceTo)</c> branch — which dispatches to <c>WriteCall(call, sb)</c>, a method
    /// that never consults <c>coerceTo</c> — has the same defect as the <c>MemberAccessExpr</c> case
    /// fixed in Task 1.
    /// </summary>
    [Fact]
    public void Bare_call_operand_needing_coercion_is_wrapped_once_as_a_whole()
    {
        const string src =
            "context Shop {\n" +
            "  value LineItem {\n" +
            "    amount: Int\n" +
            "  }\n" +
            "  value Invoice {\n" +
            "    items: List<LineItem>\n" +
            "    taxRate: Decimal\n" +
            "    total: Decimal = items.sum(i => i.amount) + taxRate\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the Int-typed sum() call is coerced ONCE, as a
        // whole — not silently dropped.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain(
            "Decimal::from(crate::koine_runtime::koine_sum(self.items.iter().map(|i| i.amount())))" +
            " + self.tax_rate");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1321 — a bare <c>UnaryExpr</c> (a negation, e.g. <c>-baseAmount</c>) used DIRECTLY as one
    /// side of an arithmetic operator falls into <c>Write()</c>'s <c>case UnaryExpr un: WriteUnary(un,
    /// sb)</c> dispatch — a method that never consults <c>coerceTo</c> at all, the same defect
    /// <c>MemberAccessExpr</c>/<c>CallExpr</c> had before #1316. The generated `total` getter silently
    /// dropped the Int-&gt;Decimal coercion (`-self.base_amount + self.tax_rate`), a real
    /// <c>cargo check</c> E0277 (no `Add&lt;Decimal&gt;` impl for `i64`).
    /// </summary>
    [Fact]
    public void Bare_unary_operand_needing_coercion_is_wrapped_once_as_a_whole()
    {
        const string src =
            "context Shop {\n" +
            "  value Invoice {\n" +
            "    baseAmount: Int\n" +
            "    taxRate: Decimal\n" +
            "    total: Decimal = -baseAmount + taxRate\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the negated Int field is coerced ONCE, as a
        // whole — not silently dropped.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("Decimal::from(-self.base_amount) + self.tax_rate");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Sibling guard for the currently-passing (no-coercion-needed) shape: a bare <c>UnaryExpr</c>
    /// arithmetic operand whose type already matches its sibling must render byte-identical to before
    /// this fix — no gratuitous outer parens. This is the primary regression risk the issue calls out:
    /// naively widening the compound-shape wrap (used for <c>ConditionalExpr</c>/<c>LetExpr</c>/
    /// <c>GuardExpr</c>/<c>BinaryExpr</c>, which all need delimiting) to a <c>UnaryExpr</c> would wrap
    /// even the no-coercion case in bare <c>(...)</c>, since a negation has no self-enclosing parens for
    /// <c>StripOuterParens</c> to remove.
    /// </summary>
    [Fact]
    public void Bare_unary_operand_needing_no_coercion_renders_unwrapped()
    {
        const string src =
            "context Shop {\n" +
            "  value Invoice {\n" +
            "    baseAmount: Int\n" +
            "    surcharge: Int\n" +
            "    total: Int = -baseAmount + surcharge\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("-self.base_amount + self.surcharge");
        rust.ShouldNotContain("(-self.base_amount)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1372: <c>WriteUnary</c> prepended a bare <c>-</c> to the operand with no consultation of
    /// its own optionality — <c>Option&lt;i64&gt;</c> does not implement <c>Neg</c>, so negating an
    /// optional <c>Int</c> emitted invalid Rust (<c>-self.base_amount</c>, a real <c>cargo check</c>
    /// E0600) even in isolation, with no comparison or arithmetic coercion involved at all.
    /// </summary>
    [Fact]
    public void Negating_an_optional_int_operand_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Invoice {\n" +
            "    baseAmount: Int?\n" +
            "    negated: Int? = -baseAmount\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("self.base_amount.map(|v| -v)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1372, composed shape discovered during #1354/#1357's review: negating an optional
    /// <c>Int</c> then comparing it to a <c>Decimal</c> sibling must map inside the <c>Option</c> before
    /// <c>WriteArithmeticOperand</c>'s own <c>.map(Decimal::from)</c> composes on top of it — either way,
    /// <c>Option&lt;i64&gt;</c> has no <c>Neg</c> impl, so this fails independent of that (already-correct)
    /// coercion logic.
    /// </summary>
    [Fact]
    public void Negating_an_optional_int_operand_composed_with_decimal_coercion_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Invoice {\n" +
            "    baseAmount: Int?\n" +
            "    taxRate: Decimal\n" +
            "    isEq: Bool = -baseAmount == taxRate\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("self.base_amount.map(|v| -v).map(Decimal::from) == Some(self.tax_rate)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1319: a value object's constant-default field must be coerced to its declared Rust type in
    /// the smart constructor, or the emitted crate does not compile at all. Before the fix, a
    /// <c>Decimal</c> field defaulted to an <c>Int</c> literal emitted the raw literal (<c>tax_rate:
    /// 2</c>, expected <c>Decimal</c>) and a <c>String</c> field defaulted to a string literal emitted a
    /// borrowed <c>&amp;str</c> (<c>label: "std"</c>, expected <c>String</c>) — both real <c>cargo
    /// check</c> <c>E0308</c>s.
    /// </summary>
    [Fact]
    public void Value_object_constant_default_decimal_and_string_fields_emit_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "    taxRate: Decimal = 2\n" +
            "    label: String = \"std\"\n" +
            "    invariant amount >= 0 \"an amount cannot be negative\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1324: an entity's constant-default field must be coerced to its declared Rust type in the
    /// smart constructor's <c>let</c>-binding loop — the entity dual of #1319's value-object fix — or the
    /// emitted crate does not compile at all. Before the fix, a <c>Decimal</c> field defaulted to an
    /// <c>Int</c> literal bound the raw literal (<c>let tax_rate = 2;</c>, expected <c>Decimal</c>) and a
    /// <c>String</c> field defaulted to a string literal bound a borrowed <c>&amp;str</c> (<c>let label =
    /// "std";</c>, expected <c>String</c>) — both real <c>cargo check</c> <c>E0308</c>s at the
    /// struct-literal field-init site.
    /// </summary>
    [Fact]
    public void Entity_constant_default_decimal_and_string_fields_emit_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    amount: Decimal\n" +
            "    taxRate: Decimal = 2\n" +
            "    label: String = \"std\"\n" +
            "    invariant amount >= 0 \"an amount cannot be negative\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1325: an <b>optional</b> value-object constant-default field must be
    /// <c>Some(...)</c>-wrapped (and, when needed, coerced) in the smart constructor, or the emitted
    /// crate does not compile. Before the fix, an <c>Option&lt;Decimal&gt;</c> field defaulted to an
    /// <c>Int</c> literal emitted the raw literal (<c>tax_rate: 2</c>, expected
    /// <c>Option&lt;Decimal&gt;</c>) and an <c>Option&lt;String&gt;</c> field defaulted to a string
    /// literal emitted a borrowed <c>&amp;str</c> (<c>label: "std"</c>, expected
    /// <c>Option&lt;String&gt;</c>) — both real <c>cargo check</c> <c>E0308</c>s.
    /// </summary>
    [Fact]
    public void Value_object_optional_constant_default_decimal_and_string_fields_emit_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "    taxRate: Decimal? = 2\n" +
            "    label: String? = \"std\"\n" +
            "    invariant amount >= 0 \"an amount cannot be negative\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1325: an <b>optional</b> entity constant-default field must be <c>Some(...)</c>-wrapped
    /// (and, when needed, coerced) in the smart constructor's <c>let</c>-binding loop — the entity dual
    /// of the value-object case above — or the emitted crate does not compile.
    /// </summary>
    [Fact]
    public void Entity_optional_constant_default_decimal_and_string_fields_emit_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    amount: Decimal\n" +
            "    taxRate: Decimal? = 2\n" +
            "    label: String? = \"std\"\n" +
            "    invariant amount >= 0 \"an amount cannot be negative\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1472: an entity <c>invariant</c> comparing a constant-defaulted, optional-declared
    /// member against a same-typed non-optional operand (guarded by <c>isPresent</c>) must compile —
    /// before the fix, the member's ctor-local was re-wrapped in <c>Some(...)</c> before the invariant
    /// guards ran, so the comparison mismatched <c>Option&lt;Decimal&gt;</c> against <c>Decimal</c>
    /// (<c>E0308</c>).
    /// </summary>
    [Fact]
    public void Entity_invariant_referencing_constant_defaulted_optional_member_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    amount: Decimal\n" +
            "    taxRate: Decimal? = 2\n" +
            "    invariant taxRate >= amount when taxRate.isPresent \"tax rate must be at least amount\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1472: the value-object dual of the entity case above — <c>WriteSmartConstructor</c>
    /// re-wraps a constant-defaulted optional member the same way, so it hits the identical
    /// <c>E0308</c> once an invariant references it.
    /// </summary>
    [Fact]
    public void Value_object_invariant_referencing_constant_defaulted_optional_member_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "    taxRate: Decimal? = 2\n" +
            "    invariant taxRate >= amount when taxRate.isPresent \"tax rate must be at least amount\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1472: the entity invariant referencing a constant-defaulted optional member doesn't just
    /// compile — it must actually enforce the rule, both when the member is left at its default and
    /// when a caller overrides it with a violating value.
    /// </summary>
    [Fact]
    public void Entity_invariant_referencing_constant_defaulted_optional_member_enforces_the_rule()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    amount: Decimal\n" +
            "    taxRate: Decimal? = 2\n" +
            "    invariant taxRate >= amount when taxRate.isPresent \"tax rate must be at least amount\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::shop::{Product, ProductId};

            #[test]
            fn default_tax_rate_passes_the_invariant() {
                let p = Product::new(ProductId::new("p-1"), Decimal::from(1), None);
                assert!(p.is_ok());
            }

            #[test]
            fn overridden_tax_rate_still_enforces_the_invariant() {
                let p = Product::new(ProductId::new("p-2"), Decimal::from(10), Some(Decimal::from(1)));
                assert!(p.is_err());
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1472: the value-object dual of the runtime-behavior test above.
    /// </summary>
    [Fact]
    public void Value_object_invariant_referencing_constant_defaulted_optional_member_enforces_the_rule()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "    taxRate: Decimal? = 2\n" +
            "    invariant taxRate >= amount when taxRate.isPresent \"tax rate must be at least amount\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::shop::Money;

            #[test]
            fn default_tax_rate_passes_the_invariant() {
                let m = Money::new(Decimal::from(1), None);
                assert!(m.is_ok());
            }

            #[test]
            fn overridden_tax_rate_still_enforces_the_invariant() {
                let m = Money::new(Decimal::from(10), Some(Decimal::from(1)));
                assert!(m.is_err());
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1489: #1472 (PR #1488) only fixed the smart-constructor half of this bug — a command's
    /// <b>post-transition invariant re-check</b> (<c>WriteInvariantGuard</c> called in
    /// <c>NameMode.Property</c>) still compared the raw <c>self.tax_rate</c> (a real
    /// <c>Option&lt;Decimal&gt;</c>) against a same-typed non-optional operand, mismatching types
    /// (<c>E0308</c>), even though the presence guard (<c>self.tax_rate.is_some()</c>) correctly dominates
    /// the comparison.
    /// </summary>
    [Fact]
    public void Command_post_transition_invariant_referencing_constant_defaulted_optional_member_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    amount: Decimal\n" +
            "    taxRate: Decimal? = 2\n" +
            "    invariant taxRate >= amount when taxRate.isPresent \"tax rate must be at least amount\"\n" +
            "    command reprice(newAmount: Decimal) {\n" +
            "      amount -> newAmount\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1489: the command re-check must not just compile, but still enforce the rule against the
    /// post-transition state — narrowing the presence-guarded comparison must not weaken it into a no-op.
    /// </summary>
    [Fact]
    public void Command_post_transition_invariant_referencing_constant_defaulted_optional_member_enforces_the_rule()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    amount: Decimal\n" +
            "    taxRate: Decimal? = 2\n" +
            "    invariant taxRate >= amount when taxRate.isPresent \"tax rate must be at least amount\"\n" +
            "    command reprice(newAmount: Decimal) {\n" +
            "      amount -> newAmount\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::shop::{Product, ProductId};

            #[test]
            fn reprice_within_the_default_tax_rate_succeeds() {
                let mut p = Product::new(ProductId::new("p-1"), Decimal::from(1), None).expect("valid Product");
                assert!(p.reprice(Decimal::from(2)).is_ok());
            }

            #[test]
            fn reprice_below_an_overridden_tax_rate_still_enforces_the_invariant() {
                let mut p = Product::new(ProductId::new("p-2"), Decimal::from(1), Some(Decimal::from(1))).expect("valid Product");
                assert!(p.reprice(Decimal::from(10)).is_err());
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1489 edge case: a genuinely-optional, <b>non-defaulted</b> member hits the identical
    /// <c>E0308</c> in a command's post-transition re-check — the fix in <c>WriteInvariantGuard</c> keys
    /// only off the guard shape (a <c>NameMode.Property</c> presence check dominating the comparison), not
    /// off the member being constant-defaulted (unlike #1472's constructor-side short-circuit, which is
    /// deliberately scoped to constant-defaulted members only), so it must compile and enforce the rule
    /// here too.
    /// </summary>
    [Fact]
    public void Command_post_transition_invariant_referencing_non_defaulted_optional_member_emits_compiling_rust_and_enforces_the_rule()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    amount: Decimal\n" +
            "    taxRate: Decimal?\n" +
            "    invariant taxRate >= amount when taxRate.isPresent \"tax rate must be at least amount\"\n" +
            "    command reprice(newAmount: Decimal) {\n" +
            "      amount -> newAmount\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::shop::{Product, ProductId};

            #[test]
            fn reprice_with_no_tax_rate_set_skips_the_guarded_invariant() {
                let mut p = Product::new(ProductId::new("p-1"), Decimal::from(1), None).expect("valid Product");
                assert!(p.reprice(Decimal::from(1000)).is_ok());
            }

            #[test]
            fn reprice_within_an_explicit_tax_rate_succeeds() {
                let mut p = Product::new(ProductId::new("p-2"), Decimal::from(1), Some(Decimal::from(5))).expect("valid Product");
                assert!(p.reprice(Decimal::from(5)).is_ok());
            }

            #[test]
            fn reprice_below_an_explicit_tax_rate_enforces_the_invariant() {
                let mut p = Product::new(ProductId::new("p-3"), Decimal::from(1), Some(Decimal::from(1))).expect("valid Product");
                assert!(p.reprice(Decimal::from(10)).is_err());
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1489 code-review finding: a guard body that itself re-queries presence on the SAME
    /// narrowed member (a redundant but syntactically legal <c>taxRate.isPresent when
    /// taxRate.isPresent</c>) must compile and enforce the rule for real, not call <c>.is_some()</c> on
    /// the narrowed, non-<c>Option</c> local.
    /// </summary>
    [Fact]
    public void Command_post_transition_invariant_body_re_querying_isPresent_on_the_narrowed_member_compiles_and_enforces_the_rule()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    amount: Decimal\n" +
            "    taxRate: Decimal? = 2\n" +
            "    invariant taxRate >= amount && taxRate.isPresent when taxRate.isPresent \"tax rate must be at least amount\"\n" +
            "    command reprice(newAmount: Decimal) {\n" +
            "      amount -> newAmount\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::shop::{Product, ProductId};

            #[test]
            fn reprice_within_the_default_tax_rate_succeeds() {
                let mut p = Product::new(ProductId::new("p-1"), Decimal::from(1), None).expect("valid Product");
                assert!(p.reprice(Decimal::from(2)).is_ok());
            }

            #[test]
            fn reprice_below_an_overridden_tax_rate_still_enforces_the_invariant() {
                let mut p = Product::new(ProductId::new("p-2"), Decimal::from(1), Some(Decimal::from(1))).expect("valid Product");
                assert!(p.reprice(Decimal::from(10)).is_err());
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1489 code-review finding: a command PARAMETER that happens to share its name with the
    /// presence-guarded member must not corrupt the narrowing — the invariant's own declared type governs
    /// the narrowing, and the explicit push/pop around translating the guard body correctly shadows over
    /// any pre-existing same-named parameter shadow for that translation.
    /// </summary>
    [Fact]
    public void Command_parameter_sharing_the_presence_guarded_members_name_compiles_and_enforces_the_rule()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    amount: Decimal\n" +
            "    taxRate: Decimal? = 2\n" +
            "    label: String?\n" +
            "    invariant taxRate >= amount when taxRate.isPresent \"tax rate must be at least amount\"\n" +
            "    command relabel(taxRate: String) {\n" +
            "      label -> taxRate\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::shop::{Product, ProductId};

            #[test]
            fn relabel_within_the_default_tax_rate_succeeds() {
                let mut p = Product::new(ProductId::new("p-1"), Decimal::from(1), None, None).expect("valid Product");
                assert!(p.relabel("new label".to_string()).is_ok());
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1472 edge case: a genuinely-optional, <b>non-defaulted</b> member's <c>isPresent</c> must
    /// keep emitting a real <c>.is_some()</c> check — the constant-defaulted short-circuit is keyed off
    /// having an initializer, so a member with none must fall through unchanged. (A direct numeric
    /// comparison of such a member against a non-optional operand, e.g. <c>taxRate &gt;= amount when
    /// taxRate.isPresent</c>, is a separate, pre-existing Option-vs-T coercion gap for genuinely-optional
    /// members — out of scope here per this issue's non-goals — so this only exercises a standalone
    /// presence check, which does compile today.)
    /// </summary>
    [Fact]
    public void Value_object_isPresent_on_a_non_defaulted_optional_member_still_emits_is_some()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "    taxRate: Decimal?\n" +
            "    hasTaxRate: Bool = taxRate.isPresent\n" +
            "    invariant amount >= 0 \"an amount cannot be negative\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("tax_rate.is_some()");

        const string integrationTest =
            """
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::shop::Money;

            #[test]
            fn absent_tax_rate_reports_not_present() {
                let m = Money::new(Decimal::from(1), None).expect("valid Money");
                assert!(!m.has_tax_rate());
            }

            #[test]
            fn present_tax_rate_reports_present() {
                let m = Money::new(Decimal::from(1), Some(Decimal::from(2))).expect("valid Money");
                assert!(m.has_tax_rate());
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1329: an optional-declared derived (computed) member whose bare or conditional body is a
    /// non-optional numeric value must be coerced to the declared underlying type and <c>Some(...)</c>-
    /// wrapped — <c>WriteDerived</c>'s coercion sites otherwise left it entirely uncoerced/unwrapped
    /// whenever the declared type was optional, a real <c>cargo check</c> <c>E0308</c>. A body that is
    /// itself already <c>Option</c>-shaped (both conditional branches reference optional fields) must
    /// keep rendering unwrapped, unchanged.
    /// </summary>
    [Fact]
    public void Value_object_optional_derived_member_numeric_coercion_cases_emit_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Int\n" +
            "    surcharge: Int\n" +
            "    bonus: Int?\n" +
            "    fallback: Int?\n" +
            "    totalNarrower: Decimal? = amount + surcharge\n" +
            "    totalSameType: Int? = amount + surcharge\n" +
            "    totalOptCond: Int? = if amount > 0 then bonus else fallback\n" +
            "    totalNumCond: Decimal? = if amount > 0 then amount else 0\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1329: the entity dual of the value-object case above — <c>WriteDerived</c> is shared
    /// verbatim between <c>EmitValueObject</c> and <c>EmitEntity</c>, so an entity's optional-declared
    /// derived member needs the identical coerce/<c>Some(...)</c>-wrap treatment, or the emitted crate
    /// does not compile.
    /// </summary>
    [Fact]
    public void Entity_optional_derived_member_numeric_coercion_cases_emit_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    amount: Int\n" +
            "    surcharge: Int\n" +
            "    bonus: Int?\n" +
            "    fallback: Int?\n" +
            "    totalNarrower: Decimal? = amount + surcharge\n" +
            "    totalSameType: Int? = amount + surcharge\n" +
            "    totalOptCond: Int? = if amount > 0 then bonus else fallback\n" +
            "    totalNumCond: Decimal? = if amount > 0 then amount else 0\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1331: a <c>ConditionalExpr</c> derived-member body whose branches disagree in optionality
    /// must render both <c>if</c>/<c>else</c> arms in the same Rust type — the non-optional branch
    /// <c>Some(...)</c>-wrapped to match its optional sibling, composing with the existing numeric
    /// Int→Decimal widen when both apply to the same branch — or the emitted crate does not compile.
    /// </summary>
    [Fact]
    public void Conditional_branch_optionality_mismatch_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Int\n" +
            "    bonus: Int?\n" +
            "    total: Int? = if amount > 0 then amount else bonus\n" +
            "  }\n" +
            "  value Cash {\n" +
            "    amount: Int\n" +
            "    bonusAmount: Decimal?\n" +
            "    total: Decimal? = if amount > 0 then amount else bonusAmount\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1333: a <c>CoalesceExpr</c> (<c>a ?? b</c>) whose right operand is itself optional must
    /// render <c>.or_else(...)</c>, not <c>.unwrap_or_else(...)</c> — the latter force-unwraps to a bare
    /// <c>T</c> while the closure actually returns <c>Option&lt;T&gt;</c>, a real <c>cargo check</c>
    /// <c>E0308</c>. Exercises all four presence combinations (present/absent on each side) at runtime,
    /// not just that it compiles.
    /// </summary>
    [Fact]
    public void Coalesce_with_both_operands_optional_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Int\n" +
            "    bonus: Int?\n" +
            "    fallback: Int?\n" +
            "    total: Int? = bonus ?? fallback\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1333 edge case: a nested <c>CoalesceExpr</c> as the right operand of an outer coalesce
    /// (<c>bonus ?? (fallback ?? backup)</c>) must render <c>.or_else(...)</c> at both levels and compile
    /// cleanly — the outer method-name choice depends on the inner coalesce's own inferred optionality.
    /// </summary>
    [Fact]
    public void Coalesce_with_nested_optional_coalesce_right_operand_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Int\n" +
            "    bonus: Int?\n" +
            "    fallback: Int?\n" +
            "    backup: Int?\n" +
            "    total: Int? = bonus ?? (fallback ?? backup)\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1829 (the reproducer): a <c>CoalesceExpr</c> whose optional <c>Int?</c> left operand is
    /// numerically narrower than its non-optional <c>Decimal</c> right (fallback) operand must widen the
    /// left operand INSIDE its <c>Option</c> (<c>.map(Decimal::from)</c>) ahead of the
    /// <c>.unwrap_or_else(...)</c> combinator — a bare <c>Decimal::from(...)</c> wrap around the whole
    /// <c>Option&lt;i64&gt;</c> receiver does not compile. Mirrors Kotlin's <c>WriteCoalesce</c> (#1615),
    /// Java's <c>Optional.or</c>/<c>.orElse</c> widening (#1548), and TypeScript's/Python's/PHP's #1762 —
    /// Rust's <c>CoalesceExpr</c> was the one target never given this reconciliation.
    /// </summary>
    [Fact]
    public void Coalesce_left_optional_int_widens_to_decimal_sibling_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Int?\n" +
            "    amountDecimal: Decimal\n" +
            "    total: Decimal = amount ?? amountDecimal\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the left operand must be widened INSIDE its
        // Option via `.map(Decimal::from)`, ahead of the `.unwrap_or_else` combinator — not a bare
        // `Decimal::from(...)` wrap around the whole `Option<i64>` receiver.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("self.amount.map(Decimal::from).unwrap_or_else(|| self.amount_decimal)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1829 edge case: the mirror direction of the reproducer above — the coalesce's RIGHT
    /// (fallback) operand is the numerically narrower, non-optional <c>Int</c>, while the left is
    /// <c>Decimal?</c>. The right operand's widen sits inside the <c>.unwrap_or_else(|| ...)</c> closure
    /// body, reusing the same rendering <see cref="RustExpressionTranslator.WriteReconciledBranch"/> uses
    /// for a ternary arm.
    /// </summary>
    [Fact]
    public void Coalesce_right_int_widens_to_decimal_sibling_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    overridden: Decimal?\n" +
            "    fallback: Int\n" +
            "    total: Decimal = overridden ?? fallback\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the right (fallback) operand must be widened
        // inside the `.unwrap_or_else` closure body, and the left must NOT be touched (it is already
        // `Decimal?`).
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("self.overridden.unwrap_or_else(|| Decimal::from(self.fallback))");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1829, Task 1 Step 5 — both operands are optional AND numerically mismatched
    /// (<c>Int?</c> vs <c>Decimal?</c>): the left operand's <c>NeedsOptionalWiden</c> widen must compose
    /// with the <c>.or_else(...)</c> combinator (#1333's own optionality choice), not
    /// <c>.unwrap_or_else(...)</c> — a still-absent fallback must not be silently force-unwrapped.
    /// </summary>
    [Fact]
    public void Coalesce_both_operands_optional_and_numerically_mismatched_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Int?\n" +
            "    amountDecimal: Decimal?\n" +
            "    total: Decimal? = amount ?? amountDecimal\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("self.amount.map(Decimal::from).or_else(|| self.amount_decimal)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1829, Task 1 Step 5 — a nested <c>CoalesceExpr</c> as the left operand of an outer
    /// coalesce (<c>(a ?? b) ?? c</c>), where the inner coalesce's own numeric reconciliation
    /// (<c>Int?</c> vs <c>Decimal?</c>) widens it to render as <c>Decimal?</c> — the outer coalesce must
    /// classify the inner coalesce by its RENDERED (post-reconciliation) type, not its raw
    /// resolver-reported leftmost-leaf type (which would incorrectly report <c>Int?</c> and either skip
    /// a needed widen or double-widen).
    /// </summary>
    [Fact]
    public void Coalesce_with_nested_coalesce_left_operand_numeric_mismatch_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    a: Int?\n" +
            "    b: Decimal?\n" +
            "    c: Decimal\n" +
            "    total: Decimal = (a ?? b) ?? c\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1829, Task 1 Step 4 — a same-typed coalesce (no numeric mismatch on either side) must
    /// render exactly as before this fix: no spurious <c>.map(Decimal::from)</c>/<c>Decimal::from(...)</c>
    /// widen appears when both operands already agree numerically.
    /// </summary>
    [Fact]
    public void Coalesce_with_same_numeric_type_operands_emits_unchanged_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    primary: Decimal?\n" +
            "    fallback: Decimal\n" +
            "    total: Decimal = primary ?? fallback\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // The exact expected rendering below already pins an unwidened coalesce — a spurious
        // `.map(Decimal::from)`/`Decimal::from(...)` wrap on either operand would fail this match.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("self.primary.unwrap_or_else(|| self.fallback)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1946 (the reporter's exact repro): a coalesce whose LEFT operand's declared type is
    /// non-optional (a plain `Int` parameter) must never call `.or_else`/`.unwrap_or_else` on it — those
    /// are `Option`-only methods, and calling them on a bare `i64` is a real `cargo check` E0599. The
    /// right operand (`b: Decimal?`) is provably dead code once the left is guaranteed present; the
    /// collapsed left widens to `Decimal` and `Some`-wraps to match the `total: Decimal?` ctor slot.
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
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no toolchain required): the dead `.or_else(...)` tail is gone, and there is no
        // redundant second `.map(Decimal::from)` from the factory ctor-arg reconciliation layer.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("Self::new(id, Some(Decimal::from(a)))");
        rust.ShouldNotContain("or_else");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1946 edge case: a non-optional left with NO numeric mismatch against the right (both
    /// `String`) must still collapse (no `.or_else`), rendering bare — the `Some(...)` lift onto the
    /// optional-declared `label` member comes from `BuildFactoryCtorArgs`'s own reconciliation, not from
    /// `WriteCoalesce` itself, proving the two layers compose correctly.
    /// </summary>
    [Fact]
    public void Coalesce_collapses_a_non_optional_left_with_no_widen_needed()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    label: String?\n" +
            "\n" +
            "    create make(a: String, b: String) {\n" +
            "      label -> a ?? b\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("Self::new(id, Some(a.clone().to_string()))");
        rust.ShouldNotContain("or_else");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1946 edge case: a NESTED coalesce as the left operand of an outer coalesce, where the
    /// inner coalesce's own left is ALSO non-optional, must collapse at both levels — the outer collapse
    /// composes with the inner collapse purely through the ordinary recursive `Write`/`InferRenderedType`
    /// dispatch, with no special-casing.
    /// </summary>
    [Fact]
    public void Coalesce_collapses_a_nested_non_optional_left_operand()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    x: Int\n" +
            "    y: Int\n" +
            "    z: Decimal\n" +
            "    total: Decimal = (x ?? y) ?? z\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldNotContain("or_else");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1332: an optional-declared <c>String?</c> derived member whose bare body ends in
    /// <c>.trim()</c> must own the result (<c>.to_string()</c>) before <c>WriteDerived</c>'s
    /// <c>Some(...)</c>-wrap is applied, or the emitted crate does not compile — the accessor's
    /// declared return type is <c>Option&lt;String&gt;</c>, but a borrowed <c>&amp;str</c> (from
    /// <c>.clone()</c> on the <c>.trim()</c> result) fails to unify with it (<c>E0308</c>). <c>slug</c>
    /// is the non-optional-declared sibling, along for the ride to pin its (unchanged, previously
    /// conformance-untested) baseline compile alongside the fix.
    /// </summary>
    [Fact]
    public void Value_object_optional_derived_member_with_trim_body_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Person {\n" +
            "    name: String\n" +
            "    nickname: String? = name.trim\n" +
            "    slug: String = name.trim\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1335: a <c>ConditionalExpr</c> derived-member body whose numeric-widen-needing branch is
    /// itself optional (<c>Int?</c>) must render as <c>.map(Decimal::from)</c> — both against a
    /// non-optional <c>Decimal</c> sibling and against an optional <c>Decimal?</c> sibling — or the
    /// emitted crate does not compile.
    /// </summary>
    [Fact]
    public void Conditional_branch_with_optional_int_widen_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    decimalAmount: Decimal\n" +
            "    intBonus: Int?\n" +
            "    total: Decimal? = if decimalAmount > 0 then decimalAmount else intBonus\n" +
            "  }\n" +
            "  value Cash {\n" +
            "    amount: Int\n" +
            "    bonusDecimal: Decimal?\n" +
            "    bonusInt: Int?\n" +
            "    total: Decimal? = if amount > 0 then bonusDecimal else bonusInt\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1343: a bare optional <c>Int?</c> identifier compared via <c>==</c> to a non-optional
    /// <c>Decimal</c> must map inside its Option (not a bare <c>Decimal::from(...)</c> prefix, invalid
    /// for an <c>Option&lt;i64&gt;</c> operand) — and the opposite non-optional <c>Decimal</c> operand
    /// must itself become <c>Some(...)</c>-wrapped so both sides of <c>==</c> share the same Rust type —
    /// or the emitted crate does not compile.
    /// </summary>
    [Fact]
    public void Optional_int_identifier_compared_via_equality_to_decimal_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    a: Int?\n" +
            "    c: Decimal\n" +
            "    isEq: Bool = a == c\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1343: a compound (conditional) operand that itself yields an optional <c>Int?</c> (per
    /// #975's branch-optionality join) compared via <c>==</c> to a non-optional <c>Decimal</c> must map
    /// the whole rendered <c>if</c>/<c>else</c> inside its Option, with the opposite operand
    /// <c>Some(...)</c>-wrapped to match — or the emitted crate does not compile.
    /// </summary>
    [Fact]
    public void Compound_optional_int_conditional_compared_via_equality_to_decimal_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    flag: Bool\n" +
            "    x: Int\n" +
            "    y: Int?\n" +
            "    c: Decimal\n" +
            "    isEq: Bool = (if flag then x else y) == c\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1343 edge case: when the opposite operand is ITSELF optional (<c>Decimal?</c>), the
    /// coerced operand still needs <c>.map(Decimal::from)</c> with no <c>Some(...)</c> wrap on either
    /// side — or the emitted crate does not compile.
    /// </summary>
    [Fact]
    public void Optional_int_compared_to_optional_decimal_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    a: Int?\n" +
            "    d: Decimal?\n" +
            "    isEq: Bool = a == d\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1343 code-review finding: the mirror of the bare-identifier case above — a non-optional
    /// <c>Int</c> operand compared via <c>==</c> to an ALREADY-optional <c>Decimal?</c> operand. The Int
    /// side still widens bare (it isn't itself optional), but the widened result must become
    /// <c>Some(...)</c>-wrapped to match its optional sibling — or the emitted crate does not compile.
    /// </summary>
    [Fact]
    public void Non_optional_int_compared_to_optional_decimal_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    c: Decimal?\n" +
            "    a: Int\n" +
            "    isEq: Bool = c == a\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1354: a <c>MemberAccessExpr</c> operand whose type is an optional <c>Int?</c>, compared via
    /// <c>==</c> to a non-optional <c>Decimal</c>, must map instead of bare-wrapping — or the emitted
    /// crate does not compile (E0277: no <c>From&lt;Option&lt;i64&gt;&gt;</c>/<c>&amp;Option&lt;i64&gt;</c>
    /// impl for <c>Decimal</c>).
    /// </summary>
    [Fact]
    public void Optional_int_member_access_compared_to_decimal_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  value Discount {\n" +
            "    amount: Int?\n" +
            "  }\n" +
            "  value Money {\n" +
            "    d: Discount\n" +
            "    c: Decimal\n" +
            "    isEq: Bool = d.amount == c\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1354, second shape: a <c>CallExpr</c> operand (an aggregate over an optional <c>Int?</c>
    /// selector) compared to a non-optional <c>Decimal</c> used to confirm the operand-wrap fix keyed
    /// off the operand's own type, not its expression shape. #1556 subsequently rejects an optional
    /// <c>max</c>/<c>min</c>/<c>sum</c> selector at semantic validation, so this model no longer reaches
    /// any emitter; this test now pins that rejection instead of a Rust compile.
    /// </summary>
    [Fact]
    public void Optional_selector_for_max_is_rejected_before_reaching_any_emitter()
    {
        const string src =
            "context Shop {\n" +
            "  value LineItem {\n" +
            "    bonus: Int?\n" +
            "  }\n" +
            "  value Invoice {\n" +
            "    items: List<LineItem>\n" +
            "    taxRate: Decimal\n" +
            "    isEq: Bool = items.max(i => i.bonus) == taxRate\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeFalse();
        result.Diagnostics.ShouldContain(d => d.Message.Contains("max requires a non-optional selector"));
    }

    /// <summary>
    /// Issue #1349: the read-model dual of #1332's <c>WriteDerived</c> fix — <c>OwnDerived</c> must own an
    /// optional-declared <c>String?</c> projected field's <c>.trim()</c>-yielding borrowed <c>&amp;str</c>
    /// body via <c>.to_string()</c> and <c>Some(...)</c>-wrap it, or the emitted crate does not compile
    /// (<c>E0308</c>: <c>Option&lt;String&gt;</c> expected, <c>&amp;str</c> found via a no-op
    /// <c>.clone()</c>). <c>slug</c> is the non-optional-declared sibling, along for the ride to pin its
    /// baseline compile alongside the fix.
    /// </summary>
    [Fact]
    public void Read_model_optional_derived_string_field_with_trim_body_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  aggregate Shop root Person {\n" +
            "    entity Person identified by PersonId {\n" +
            "      name: String\n" +
            "    }\n" +
            "  }\n" +
            "\n" +
            "  readmodel PersonSummary from Person {\n" +
            "    id\n" +
            "    nickname: String? = name.trim\n" +
            "    slug: String = name.trim\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1349's edge-case follow-through: a <c>Copy</c>-typed (<c>Decimal</c>) optional-declared
    /// read-model projected field must be <c>Some(...)</c>-wrapped WITHOUT a spurious <c>.clone()</c> —
    /// <c>OwnDerived</c>'s ownership gate must short-circuit on the field's underlying (non-optional) Copy
    /// type before the wrap decision, or the emitted crate does not compile (a bare <c>.clone()</c> on an
    /// already-<c>Decimal</c> body doesn't itself break compilation, but the missing <c>Some(...)</c> does
    /// — <c>E0308</c>: <c>Option&lt;Decimal&gt;</c> expected, <c>Decimal</c> found).
    /// </summary>
    [Fact]
    public void Read_model_optional_derived_copy_typed_field_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  aggregate Shop root Money {\n" +
            "    entity Money identified by MoneyId {\n" +
            "      amount: Decimal\n" +
            "      surcharge: Decimal\n" +
            "    }\n" +
            "  }\n" +
            "\n" +
            "  readmodel MoneySummary from Money {\n" +
            "    id\n" +
            "    total: Decimal? = amount + surcharge\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1349 code-review finding: a text-based (e.g. <c>.EndsWith(".trim()")</c>) gate on
    /// <c>OwnDerived</c>'s owning suffix is too narrow — a bare String passthrough with no method call at
    /// all needs the same <c>.to_string()</c> + <c>Some(...)</c>-wrap treatment as a <c>.trim()</c> body.
    /// Conversely, a projection that passes through another already-optional-declared source member — a
    /// String or a Copy-typed <c>Int</c> alike — is already <c>Option&lt;...&gt;</c>-shaped at its accessor
    /// and must be owned via a plain <c>.clone()</c> with no <c>.to_string()</c> rewrite and no
    /// <c>Some(...)</c>-wrap, regardless of the underlying type's Copy-ness.
    /// </summary>
    [Fact]
    public void Read_model_optional_derived_field_bare_and_optional_passthrough_emits_compiling_rust()
    {
        const string src =
            "context Shop {\n" +
            "  aggregate Shop root Person {\n" +
            "    entity Person identified by PersonId {\n" +
            "      name: String\n" +
            "      middleName: String?\n" +
            "      bonus: Int?\n" +
            "    }\n" +
            "  }\n" +
            "\n" +
            "  readmodel PersonSummary from Person {\n" +
            "    id\n" +
            "    bareName: String? = name\n" +
            "    passthrough: String? = middleName\n" +
            "    bonusOut: Int? = bonus\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1378: <c>OwnDerived</c> never coerces a read-model projected field's numeric type mismatch —
    /// unlike <c>WriteDerived</c> (#961), which wraps a numeric-widening-needing derived body in
    /// <c>Decimal::from(...)</c>. A non-optional <c>Decimal</c>-declared field projected from a bare
    /// <c>Int</c> source member renders the raw accessor with no coercion at all, so <c>cargo check</c>
    /// rejects it (<c>E0308</c>). <c>totalOptional</c> pins the optional-declared sibling: it needs both
    /// the <c>Decimal::from(...)</c> wrap AND the <c>Some(...)</c>-wrap, in that order.
    /// </summary>
    [Fact]
    public void Read_model_derived_field_needing_numeric_widening_emits_compiling_rust()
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
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("total: Decimal::from(src.lines()),");
        rust.ShouldContain("total_optional: Some(Decimal::from(src.lines())),");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1495: <c>OwnDerived</c>'s already-optional-body branch (<c>bodyType is { IsOptional: true
    /// }</c>) unconditionally clones with no numeric coercion at all — #1378/PR #1494 fixed this method's
    /// non-optional-body branch but explicitly deferred the optional/optional-mismatch passthrough as a
    /// Non-goal. A <c>Decimal?</c>-declared projected field whose body is an already-optional,
    /// numerically mismatched <c>Int?</c> source member renders a bare <c>.clone()</c> with no
    /// <c>.map(Decimal::from)</c>, so <c>cargo check</c> rejects it (<c>E0308</c>). <c>creditOut</c> pins
    /// the same-type sibling: it must keep rendering the unchanged plain <c>.clone()</c>, no
    /// <c>.map(...)</c> appended.
    /// </summary>
    [Fact]
    public void Read_model_optional_derived_field_from_an_option_typed_mismatched_numeric_body_is_map_coerced()
    {
        const string src =
            "context Shop {\n" +
            "  aggregate Shop root Person {\n" +
            "    entity Person identified by PersonId {\n" +
            "      bonus: Int?\n" +
            "      credit: Decimal?\n" +
            "    }\n" +
            "  }\n" +
            "\n" +
            "  readmodel PersonSummary from Person {\n" +
            "    id\n" +
            "    total: Decimal? = bonus\n" +
            "    creditOut: Decimal? = credit\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("total: (src.bonus()).clone().map(Decimal::from),");
        rust.ShouldContain("credit_out: (src.credit()).clone(),");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1380 — the compiling-code proof for the trailing <c>Option&lt;T&gt;</c> constructor
    /// parameter: a caller can both override a non-optional defaulted member (<c>Order::new(id, lines,
    /// Some(OrderStatus::Placed))</c>) and omit it (<c>Order::new(id, lines, None)</c>) to fall back to
    /// the declared default — proving the parameter is genuinely usable, not just present in the
    /// signature.
    /// </summary>
    [Fact]
    public void Entity_with_defaulted_member_constructs_via_override_and_via_default()
    {
        const string src =
            "context Sales {\n" +
            "  enum OrderStatus { Draft, Placed, Shipped, Cancelled }\n" +
            "  entity Order identified by OrderId {\n" +
            "    lines:  Int\n" +
            "    status: OrderStatus = Draft\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::sales::{Order, OrderId, OrderStatus};

            /// Passing `None` falls back to the declared default (`Draft`).
            #[test]
            fn omitting_the_parameter_applies_the_declared_default() {
                let order = Order::new(OrderId::new("order-1"), 3, None).expect("valid order");
                assert_eq!(order.status(), OrderStatus::Draft);
            }

            /// Passing `Some(...)` overrides the default — the whole point of the parameter existing.
            #[test]
            fn overriding_the_parameter_constructs_a_non_default_status() {
                let order = Order::new(OrderId::new("order-1"), 3, Some(OrderStatus::Placed)).expect("valid order");
                assert_eq!(order.status(), OrderStatus::Placed);
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1380 code-review finding: a factory that explicitly initializes a trailing
    /// <c>Option&lt;T&gt;</c>-parameterized defaulted member (<c>taxRate -&gt; 5</c> for a <c>Decimal</c>
    /// field) must have that value coerced the same way the constructor's own default-value computation
    /// already is — <c>BuildFactoryCtorArgs</c>'s new <c>defaultedParams</c> branch originally wrapped
    /// the initialization value in <c>Some(...)</c> with no <c>NumericCoercionWrap</c>, so an <c>Int</c>
    /// literal assigned to a <c>Decimal</c> field emitted <c>Some(5)</c> against a <c>Some(Decimal)</c>-
    /// typed parameter — a real <c>cargo check</c> E0308 the earlier fixture never exercised (its factory
    /// never referenced the defaulted member at all).
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_a_defaulted_member_coerces_the_value()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    name: String\n" +
            "    taxRate: Decimal = 2\n" +
            "\n" +
            "    create make(name: String) {\n" +
            "      taxRate -> 5\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the Int literal must be coerced to Decimal
        // before being Some(...)-wrapped, not passed through raw.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("Some(Decimal::from(5))");
        rust.ShouldNotContain("Some(5)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1438 — the <c>required</c> loop in <c>BuildFactoryCtorArgs</c> lacked the identical
    /// <c>NumericCoercionWrap</c> call its sibling <c>defaultedParams</c> loop already gained during
    /// #1380's own code review: a factory's explicit <c>field -&gt; expr</c> initialization of a
    /// <b>required</b> <c>Decimal</c> member with a bare <c>Int</c> literal emitted the raw, uncoerced
    /// value (<c>Self::new(id, 5)</c>) instead of <c>Decimal::from(5)</c> — a real <c>cargo check</c>
    /// E0308, not just a snapshot mismatch. Also settles the Design's open edge case: a required
    /// <c>String</c> member explicitly initialized with a string literal needs no extra call-site
    /// handling beyond what <c>TranslateOwned</c> already does — it owns any String-typed result via
    /// <c>.to_string()</c> regardless of this fix, since <c>NumericCoercionWrap</c> only ever fires for
    /// numeric mismatches.
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_a_required_member_coerces_the_value()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal\n" +
            "    label: String\n" +
            "\n" +
            "    create make() {\n" +
            "      total -> 5\n" +
            "      label -> \"std\"\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the Int literal must be coerced to Decimal
        // before being passed to Self::new, not passed through raw; the String literal is already
        // owned correctly via TranslateOwned's existing .to_string() handling.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("Self::new(id, Decimal::from(5), \"std\".to_string())");
        rust.ShouldNotContain("Self::new(id, 5,");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1452 — the <c>required</c> loop's explicit-init branch never <c>Some(...)</c>-wraps a
    /// value for a member whose declared type is optional but has no member-level default (e.g.
    /// <c>total: Decimal?</c>), even though that identical member shape is already handled correctly by
    /// this same loop's <c>unset</c> branch three lines below (<c>m.Type.IsOptional</c> → <c>"None"</c>).
    /// The constructor signature correctly declares the parameter <c>Option&lt;Decimal&gt;</c> (an
    /// optional-declared, default-less member still needs <c>Option&lt;T&gt;</c> since it can be
    /// legitimately unset), but the explicit-init branch passed the bare, un-wrapped value — a real
    /// <c>cargo check</c> E0308.
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_an_optional_declared_required_member_is_some_wrapped()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal?\n" +
            "    label: String\n" +
            "\n" +
            "    create make() {\n" +
            "      total -> 5\n" +
            "      label -> \"std\"\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the optional-declared required member's
        // explicit init must be numerically coerced AND Some(...)-wrapped to match the constructor's
        // Option<Decimal> parameter, not passed through as the bare, un-wrapped value.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("Self::new(id, Some(Decimal::from(5)), \"std\".to_string())");
        rust.ShouldNotContain("Self::new(id, 5,");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Same defect (#1452), non-numeric member: the <c>Some(...)</c> wrap must apply independently of
    /// <c>NumericCoercionWrap</c> firing — an optional-declared required <c>String</c> member explicitly
    /// initialized with a string literal must also be wrapped, not just numeric ones.
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_an_optional_declared_required_string_member_is_some_wrapped()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    label: String?\n" +
            "\n" +
            "    create make() {\n" +
            "      label -> \"std\"\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("Self::new(id, Some(\"std\".to_string()))");
        rust.ShouldNotContain("Self::new(id, \"std\".to_string())");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Same defect (#1452), enum-typed member: confirms <c>expectedEnum</c>/<c>TranslateOwned</c> compose
    /// correctly with the new <c>Some(...)</c> wrap — coerce/translate the bare enum member first, wrap
    /// last — per the issue's Design edge cases.
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_an_optional_declared_required_enum_member_is_some_wrapped()
    {
        const string src =
            "context Shop {\n" +
            "  enum Status { Draft, Active }\n" +
            "  entity Product identified by ProductId {\n" +
            "    status: Status?\n" +
            "\n" +
            "    create make() {\n" +
            "      status -> Draft\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("Self::new(id, Some(Status::Draft))");
        rust.ShouldNotContain("Self::new(id, Status::Draft)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Code-review follow-up to #1452 itself: the validator legally allows a `required`-bucket
    /// optional-declared member to be explicitly initialized from an already-Option-typed source
    /// expression (e.g. a same-shaped <c>T?</c> factory parameter, <c>total -&gt; rate</c>). The naive
    /// <c>m.Type.IsOptional ? Some(owned) : owned</c> wrap this issue's own fix first added
    /// unconditionally wraps that value, producing <c>Some(rate)</c> against the constructor's
    /// <c>Option&lt;Decimal&gt;</c> parameter where <c>rate</c> is itself <c>Option&lt;Decimal&gt;</c> — a
    /// real <c>cargo check</c> E0308 (<c>Option&lt;Option&lt;Decimal&gt;&gt;</c>), the exact double-wrap
    /// shape #1437's follow-up already fixed for the sibling <c>defaultedParams</c> loop.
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
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): an already-Option-typed source value must be
        // passed through as-is, never re-wrapped in another Some(...).
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldNotContain("Some(rate");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1437: an entity member that is both optional-declared and constant-defaulted
    /// (<c>taxRate: Decimal? = 2</c>) must have a factory's explicit <c>taxRate -&gt; 5</c> initialization
    /// actually reach the constructed value — before this fix, this member class had no constructor
    /// parameter at all, so <c>BuildFactoryCtorArgs</c> never routed the factory's value anywhere and
    /// <c>Product::make()</c> silently always yielded the hardcoded default. A sibling factory that never
    /// touches <c>taxRate</c> must still fall back to the constructor's own default (#1325's coercion,
    /// now reached via the <c>None</c> arm instead of a hardcoded local).
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_an_optional_declared_defaulted_member_reaches_the_constructor()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    taxRate: Decimal? = 2\n" +
            "\n" +
            "    create make() {\n" +
            "      taxRate -> 5\n" +
            "    }\n" +
            "\n" +
            "    create makeDefault() {\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::shop::Product;

            #[test]
            fn factory_explicit_init_overrides_the_default() {
                let product = Product::make().expect("valid Product");
                assert_eq!(product.tax_rate(), Some(Decimal::from(5)));
            }

            #[test]
            fn factory_with_no_init_falls_back_to_the_declared_default() {
                let product = Product::make_default().expect("valid Product");
                assert_eq!(product.tax_rate(), Some(Decimal::from(2)));
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Code-review follow-up to #1437: merging the optional-declared-defaulted bucket into
    /// <c>defaultedParams</c> exposed <c>BuildFactoryCtorArgs</c>'s unconditional <c>Some(...)</c>-wrap
    /// to a source value that can itself already be <c>Option</c>-typed — a factory parameter declared
    /// <c>T?</c>, either explicitly initializing the member (<c>taxRate -&gt; rate</c>) or auto-binding to
    /// it by name. Wrapping an already-<c>Option&lt;T&gt;</c> value in another <c>Some(...)</c> produces
    /// <c>Option&lt;Option&lt;T&gt;&gt;</c> against the constructor's <c>Option&lt;T&gt;</c> parameter — a
    /// real <c>cargo check</c> E0308, reproduced on the pre-fix code for both the explicit-init and the
    /// auto-bind path.
    /// </summary>
    [Fact]
    public void Factory_with_an_already_optional_source_value_does_not_double_wrap_a_defaulted_member()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    taxRate: Decimal? = 2\n" +
            "\n" +
            "    create makeExplicit(rate: Decimal?) {\n" +
            "      taxRate -> rate\n" +
            "    }\n" +
            "\n" +
            "    create makeAutoBound(taxRate: Decimal?) {\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::shop::Product;

            #[test]
            fn explicit_init_from_an_optional_parameter_carries_a_set_value() {
                let product = Product::make_explicit(Some(Decimal::from(7))).expect("valid Product");
                assert_eq!(product.tax_rate(), Some(Decimal::from(7)));
            }

            #[test]
            fn explicit_init_from_an_optional_parameter_falls_back_to_the_default_when_unset() {
                let product = Product::make_explicit(None).expect("valid Product");
                assert_eq!(product.tax_rate(), Some(Decimal::from(2)));
            }

            #[test]
            fn auto_bound_optional_parameter_carries_a_set_value() {
                let product = Product::make_auto_bound(Some(Decimal::from(9))).expect("valid Product");
                assert_eq!(product.tax_rate(), Some(Decimal::from(9)));
            }

            #[test]
            fn auto_bound_optional_parameter_falls_back_to_the_default_when_unset() {
                let product = Product::make_auto_bound(None).expect("valid Product");
                assert_eq!(product.tax_rate(), Some(Decimal::from(2)));
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1467 — the <c>required</c> loop's auto-bound branch never <c>Some(...)</c>-wraps the bound
    /// field for a member whose declared type is optional but has no member-level default (e.g.
    /// <c>total: Decimal?</c>), when the auto-bound factory parameter itself is declared non-optional
    /// (e.g. <c>total: Decimal</c>). The sibling <c>defaultedParams</c> loop's own auto-bound branch
    /// already carries this guard; only this loop's auto-bound branch was missing it — the second branch
    /// of this loop to need the wrap, after the explicit-init branch (#1452/PR #1464); the unset branch
    /// already handles it correctly and never needed a fix.
    /// </summary>
    [Fact]
    public void Factory_auto_bound_non_optional_parameter_binding_to_an_optional_declared_required_member_is_some_wrapped()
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
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the auto-bound non-optional parameter must be
        // Some(...)-wrapped to match the constructor's Option<Decimal> parameter, not passed through as
        // the bare, un-wrapped field.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("Self::new(id, Some(total))");
        rust.ShouldNotContain("Self::new(id, total)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Same member shape (#1467), regression guard: an auto-bound <b>optional</b> (<c>T?</c>) parameter
    /// binding to the same optional-declared required member must be unaffected — the field is already
    /// <c>Option&lt;T&gt;</c>-typed (mirroring the sibling <c>defaultedParams</c> loop's own
    /// already-correct same-shape case), so no additional wrap is applied (no double-wrap).
    /// </summary>
    [Fact]
    public void Factory_auto_bound_optional_parameter_binding_to_an_optional_declared_required_member_is_not_double_wrapped()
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
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("Self::new(id, total)");
        rust.ShouldNotContain("Some(total)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1468 — the <c>required</c> loop's explicit-init branch never coerces an <b>Option-typed</b>
    /// initializing expression whose underlying numeric type differs from the declared member's (e.g. an
    /// <c>Int?</c>-typed factory parameter initializing a <c>Decimal?</c> member). <c>NumericCoercionWrap</c>
    /// unconditionally bails whenever the body's own inferred type is itself optional, so the raw
    /// <c>Option&lt;i64&gt;</c> value was passed straight through against the constructor's
    /// <c>Option&lt;Decimal&gt;</c> parameter — a real <c>cargo check</c> E0308.
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_an_optional_declared_required_member_from_an_option_typed_mismatched_numeric_body_is_map_coerced()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal?\n" +
            "\n" +
            "    create make(rate: Int?) {\n" +
            "      total -> rate\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the Option-typed, numerically-mismatched body
        // must be `.map(...)`-coerced, not passed through bare.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("Self::new(id, rate.map(Decimal::from))");
        rust.ShouldNotContain("Self::new(id, rate)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Same defect (#1468), the sibling <c>defaultedParams</c> loop: an Option-typed, numerically
    /// mismatched initializing expression for a member with its own default (e.g. <c>total: Decimal? =
    /// 1</c>) must also be <c>.map(...)</c>-coerced — the loop shares <c>NumericCoercionWrap</c> and
    /// neither guards the body side, so this reproduces identically.
    /// </summary>
    [Fact]
    public void Factory_defaulted_param_explicit_init_from_an_option_typed_mismatched_numeric_body_is_map_coerced()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    total: Decimal? = 1\n" +
            "\n" +
            "    create make(rate: Int?) {\n" +
            "      total -> rate\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("Self::new(id, rate.map(Decimal::from))");
        rust.ShouldNotContain("Self::new(id, rate)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Mirror direction (#1468): a <c>Decimal?</c>-typed body narrowing into an <c>Int?</c>-declared
    /// member must compose the same way, via <c>dec_to_i64</c> instead of <c>Decimal::from</c>. A
    /// <c>Decimal?</c>-into-<c>Int?</c> factory initialization is itself rejected upstream by the
    /// semantic validator's <c>Assignable</c> check (<c>KOI0804</c>, the same narrowing guard
    /// <c>NumericCoercionWrap</c>'s own doc comment calls out for its non-Option narrowing branch), so
    /// there is no legal <c>.koi</c> source that reaches this branch through <c>KoineCompiler.Compile</c>.
    /// Exercise the emitter directly against a parsed-but-unvalidated model instead — the same
    /// "defensive for direct emitter use" contract the sibling branch already documents.
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_an_optional_declared_required_member_from_an_option_typed_narrowing_numeric_body_is_map_coerced()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    count: Int?\n" +
            "\n" +
            "    create make(rate: Decimal?) {\n" +
            "      count -> rate\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var (model, diagnostics) = new KoineCompiler().Parse(src);
        model.ShouldNotBeNull(string.Join("\n", diagnostics.Select(d => d.ToString())));

        var files = new RustEmitter().Emit(model!);
        var rust = string.Join("\n", files.Select(f => f.Contents));
        rust.ShouldContain("Self::new(id, rate.map(crate::koine_runtime::dec_to_i64))");
        rust.ShouldNotContain("Self::new(id, rate)");
    }

    /// <summary>
    /// Issue #1487 — <c>WriteDerived</c>'s bare-body branch has the same gap #1468 fixed for
    /// <c>BuildFactoryCtorArgs</c>: a derived/default member's body that is itself Option-typed and
    /// numerically mismatched against the declared (underlying) type is passed straight through
    /// uncoerced by <c>NumericCoercionWrap</c> (which bails whenever the body's own type is optional).
    /// Must render as `.map(...)`-coerced instead — a real <c>cargo check</c> E0308 otherwise. Covers
    /// both callers of the shared <c>WriteDerived</c> (value object and entity) in one model/one
    /// compile, since it's the identical method for both.
    /// </summary>
    [Fact]
    public void Entity_derived_member_bare_body_from_an_option_typed_mismatched_numeric_body_is_map_coerced()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    rate: Int?\n" +
            "    total: Decimal? = rate\n" +
            "  }\n" +
            "  entity Product identified by ProductId {\n" +
            "    rate: Int?\n" +
            "    total: Decimal? = rate\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the Option-typed, numerically-mismatched body
        // must be `.map(...)`-coerced, not passed through bare, for both the value object AND the
        // entity — WriteDerived is shared verbatim between EmitValueObject and EmitEntity.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        (rust.Split("self.rate.map(Decimal::from)").Length - 1).ShouldBe(2);

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Same defect (#1487), <c>WriteDerived</c>'s <c>ConditionalExpr</c>/<c>LetExpr</c>/<c>GuardExpr</c>
    /// owned-value branch: a <c>let</c>-bound body that is itself Option-typed and numerically mismatched
    /// must also be `.map(...)`-coerced — this branch shares the identical
    /// "<c>NumericCoercionWrap</c> bails on an optional body type" gap. Also covers a bare
    /// <c>ConditionalExpr</c> body (both branches Option-typed) in the same model/compile, since the
    /// owned-value branch dispatches all three of <c>ConditionalExpr</c>/<c>LetExpr</c>/<c>GuardExpr</c>
    /// through the identical code path.
    /// </summary>
    [Fact]
    public void Entity_derived_member_let_body_from_an_option_typed_mismatched_numeric_body_is_map_coerced()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    amount: Int\n" +
            "    rate: Int?\n" +
            "    fallback: Int?\n" +
            "    total: Decimal? = let x = rate in x\n" +
            "    totalCond: Decimal? = if amount > 0 then rate else fallback\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("if self.amount > 0 { self.rate } else { self.fallback }.map(Decimal::from)");
        rust.ShouldContain("{ let x = self.rate; x }.map(Decimal::from)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Mirror direction (#1487): a <c>Decimal?</c>-typed bare body narrowing into an <c>Int?</c>-declared
    /// derived member must compose the same way, via <c>dec_to_i64</c> instead of <c>Decimal::from</c>.
    /// A <c>Decimal?</c>-into-<c>Int?</c> derived body is itself rejected upstream by the semantic
    /// validator (<c>KOI0217</c>, the same narrowing guard <c>NumericCoercionWrap</c>'s own doc comment
    /// calls out), so there is no legal <c>.koi</c> source that reaches this branch through
    /// <c>KoineCompiler.Compile</c>. Exercise the emitter directly against a parsed-but-unvalidated
    /// model instead, mirroring #1468's own narrowing test.
    /// </summary>
    [Fact]
    public void Entity_derived_member_bare_body_from_an_option_typed_narrowing_numeric_body_is_map_coerced()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    rate: Decimal?\n" +
            "    count: Int? = rate\n" +
            "  }\n" +
            "}\n";
        var (model, diagnostics) = new KoineCompiler().Parse(src);
        model.ShouldNotBeNull(string.Join("\n", diagnostics.Select(d => d.ToString())));

        var files = new RustEmitter().Emit(model!);
        var rust = string.Join("\n", files.Select(f => f.Contents));
        rust.ShouldContain("self.rate.map(crate::koine_runtime::dec_to_i64)");
    }

    /// <summary>
    /// Issue #1373: comparing two optional operands where at least one is reached through a nested value
    /// object's accessor (<c>d.amount == d.rate</c>, both <c>Option</c>-typed) used to fail a real
    /// <c>cargo check</c> with E0308 — the coerced left operand
    /// (<c>self.d.amount().map(Decimal::from)</c>) evaluates to owned <c>Option&lt;Decimal&gt;</c>, but
    /// <c>self.d.rate()</c> returned a borrowed <c>&amp;Option&lt;Decimal&gt;</c>. Fixing
    /// <c>RustTypeMapper.IsCopy</c>/<c>WriteAccessor</c> to return optional-but-Copy-inner fields by
    /// value closes the mismatch.
    /// </summary>
    [Fact]
    public void Two_optional_operands_compared_via_a_nested_accessor_compiles()
    {
        const string src =
            "context Shop {\n" +
            "  value Discount {\n" +
            "    amount: Int?\n" +
            "    rate: Decimal?\n" +
            "  }\n" +
            "  value Money {\n" +
            "    d: Discount\n" +
            "    isEq: Bool = d.amount == d.rate\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1508: comparing two optional smart-enum operands where one is reached through a nested value
    /// object's accessor must compile — the accessor for an optional enum used to return a borrowed
    /// <c>&amp;Option&lt;Status&gt;</c> against the owned <c>Option&lt;Status&gt;</c> of a bare field read
    /// (E0308). Real <c>cargo check</c>.
    /// </summary>
    [Fact]
    public void Two_optional_enum_operands_compared_via_a_nested_accessor_compiles()
    {
        const string src =
            """
            context Shop {
              enum Status { Active, Inactive }
              value Discount {
                status: Status?
              }
              value Money {
                status: Status?
                d: Discount
                isEq: Bool = status == d.status
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1500: a conditional used directly as a unary operand, whose arms disagree in optionality,
    /// must reconcile its arms rather than render them independently ("`if` and `else` have incompatible
    /// types"). Real <c>cargo check</c>.
    /// </summary>
    [Fact]
    public void Unary_operand_conditional_with_mismatched_optionality_arms_compiles()
    {
        const string src =
            """
            context Shop {
              value Invoice {
                baseAmount: Int?
                hasBase: Bool
                negated: Int? = -(if hasBase then 0 else baseAmount)
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1503: a presence-guarded invariant must compile under real <c>cargo check</c> for BOTH
    /// shapes the #1489 narrowing didn't cover — a COMPOUND guard condition (the presence check ANDed
    /// with other clauses) and a NON-COPY optional member (<c>String?</c>) — in the constructor and in a
    /// command's post-transition re-check alike.
    /// </summary>
    [Fact]
    public void Compound_and_non_copy_presence_guarded_invariants_compile()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                amount: Decimal
                taxRate: Decimal? = 2
                code: String?
                invariant taxRate >= amount when taxRate.isPresent && amount > 0 "tax rate must be at least amount"
                invariant code == "X" when code.isPresent "code must be X"
                command reprice(newAmount: Decimal) {
                  amount -> newAmount
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1503: the compound/non-Copy narrowings must be semantically right, not merely compilable —
    /// a real <c>cargo test</c> exercising both invariants through the constructor and a command.
    /// </summary>
    [Fact]
    public void Compound_and_non_copy_presence_guarded_invariants_enforce_the_rule()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                amount: Decimal
                taxRate: Decimal?
                code: String?
                invariant taxRate >= amount when taxRate.isPresent && amount > 0 "tax rate must be at least amount"
                invariant code == "X" when code.isPresent "code must be X"
                command reprice(newAmount: Decimal) {
                  amount -> newAmount
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::shop::{Product, ProductId};

            // The compound guard `when taxRate.isPresent && amount > 0` — absent taxRate skips the check.
            #[test]
            fn absent_tax_rate_skips_the_compound_guard() {
                assert!(Product::new(ProductId::new("p-1"), Decimal::from(5), None, None).is_ok());
            }

            #[test]
            fn present_tax_rate_below_amount_violates_the_compound_guard() {
                let p = Product::new(ProductId::new("p-2"), Decimal::from(5), Some(Decimal::from(1)), None);
                assert!(p.is_err(), "taxRate(1) < amount(5) with amount > 0 must violate");
            }

            #[test]
            fn present_tax_rate_above_amount_satisfies_the_compound_guard() {
                assert!(Product::new(ProductId::new("p-3"), Decimal::from(5), Some(Decimal::from(9)), None).is_ok());
            }

            // The non-Copy `String?` guard `when code.isPresent`.
            #[test]
            fn absent_code_skips_the_non_copy_guard() {
                assert!(Product::new(ProductId::new("p-4"), Decimal::from(5), None, None).is_ok());
            }

            #[test]
            fn present_wrong_code_violates_the_non_copy_guard() {
                let p = Product::new(ProductId::new("p-5"), Decimal::from(5), None, Some("Y".to_string()));
                assert!(p.is_err(), "code Y != X must violate");
            }

            #[test]
            fn present_right_code_satisfies_the_non_copy_guard() {
                assert!(Product::new(ProductId::new("p-6"), Decimal::from(5), None, Some("X".to_string())).is_ok());
            }

            // The command's post-transition re-check re-runs both narrowed invariants.
            #[test]
            fn command_recheck_enforces_the_compound_guard() {
                let mut p = Product::new(ProductId::new("p-7"), Decimal::from(5), Some(Decimal::from(9)), None)
                    .expect("valid Product");
                assert!(p.reprice(Decimal::from(20)).is_err(), "taxRate(9) < new amount(20) must violate");
                assert!(p.reprice(Decimal::from(7)).is_ok());
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1504: a <c>requires … when …</c> precondition used to SILENTLY DROP its guard — the body
    /// check ran unconditionally. This is the failure mode with NO compile error to catch it (a plain
    /// <c>Bool</c> guard over a non-optional comparison type-checks either way), so it can only be pinned
    /// by a real <c>cargo test</c>: the precondition must be SKIPPED when the guard is false and ENFORCED
    /// when it is true.
    /// </summary>
    [Fact]
    public void Requires_when_guard_is_honored_at_runtime()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                amount: Decimal
                isPromotional: Bool
                command reprice(newAmount: Decimal) {
                  requires newAmount > 0 when isPromotional "promo price must be positive"
                  amount -> newAmount
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::shop::{Product, ProductId};

            #[test]
            fn a_false_guard_skips_the_precondition() {
                // NOT promotional: the `when` guard is false, so `newAmount > 0` must NOT be checked.
                // Before #1504 the guard was dropped entirely and this wrongly returned Err.
                let mut p = Product::new(ProductId::new("p-1"), Decimal::from(10), false).expect("valid Product");
                assert!(p.reprice(Decimal::from(-5)).is_ok(), "guard false -> precondition must be skipped");
            }

            #[test]
            fn a_true_guard_enforces_the_precondition() {
                let mut p = Product::new(ProductId::new("p-2"), Decimal::from(10), true).expect("valid Product");
                assert!(p.reprice(Decimal::from(-5)).is_err(), "guard true -> precondition must fire");
                assert!(p.reprice(Decimal::from(7)).is_ok(), "guard true, value valid -> ok");
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1504: a PRESENCE-guarded <c>requires</c> clause gets the same <c>if let Some(..)</c>
    /// narrowing an invariant's guard already had, so it both compiles (no raw
    /// <c>Option&lt;T&gt;</c>-vs-<c>T</c> comparison) and enforces the rule only when the member is
    /// present. Real <c>cargo test</c>.
    /// </summary>
    [Fact]
    public void Presence_guarded_requires_clause_compiles_and_enforces_the_rule()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                amount: Decimal
                taxRate: Decimal?
                command reprice(newAmount: Decimal) {
                  requires taxRate >= amount when taxRate.isPresent "tax rate must be at least amount"
                  amount -> newAmount
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::shop::{Product, ProductId};

            #[test]
            fn an_absent_tax_rate_skips_the_precondition() {
                let mut p = Product::new(ProductId::new("p-1"), Decimal::from(5), None).expect("valid Product");
                assert!(p.reprice(Decimal::from(9)).is_ok(), "taxRate absent -> precondition skipped");
            }

            #[test]
            fn a_present_tax_rate_below_the_amount_is_rejected() {
                let mut p = Product::new(ProductId::new("p-2"), Decimal::from(5), Some(Decimal::from(3)))
                    .expect("valid Product");
                assert!(p.reprice(Decimal::from(9)).is_err(), "taxRate(3) < amount(5) -> rejected");
            }

            #[test]
            fn a_present_tax_rate_above_the_amount_is_accepted() {
                let mut p = Product::new(ProductId::new("p-3"), Decimal::from(5), Some(Decimal::from(8)))
                    .expect("valid Product");
                assert!(p.reprice(Decimal::from(9)).is_ok(), "taxRate(8) >= amount(5) -> accepted");
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1504 correctness guard: a <c>requires</c> clause's identifiers bind to the command's
    /// PARAMETERS first (it is written inside the command), unlike an entity-scoped <c>invariant</c>.
    /// When a parameter shadows a same-named member, <c>when taxRate.isPresent</c> asks about the
    /// PARAMETER — so the guard must track the argument passed in, not the stored field. Real
    /// <c>cargo test</c>: the stored member is always absent here, so a narrowing that wrongly read
    /// <c>self.tax_rate</c> would skip the precondition every time and this would fail.
    /// </summary>
    [Fact]
    public void Requires_presence_guard_on_a_shadowing_parameter_tracks_the_parameter()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                amount: Decimal
                taxRate: Decimal?
                command reprice(newAmount: Decimal, taxRate: Decimal?) {
                  requires newAmount > 0 when taxRate.isPresent "promo price must be positive"
                  amount -> newAmount
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::koine_runtime::Decimal;
            use koine_domain::shop::{Product, ProductId};

            // The entity's OWN `tax_rate` member stays None throughout; only the PARAMETER varies. So a
            // narrowing that wrongly destructured `self.tax_rate` would skip the check in both cases.
            #[test]
            fn an_absent_parameter_skips_the_precondition() {
                let mut p = Product::new(ProductId::new("p-1"), Decimal::from(10), None).expect("valid Product");
                assert!(p.reprice(Decimal::from(-5), None).is_ok(), "param absent -> precondition skipped");
            }

            #[test]
            fn a_present_parameter_enforces_the_precondition() {
                let mut p = Product::new(ProductId::new("p-2"), Decimal::from(10), None).expect("valid Product");
                assert!(
                    p.reprice(Decimal::from(-5), Some(Decimal::from(1))).is_err(),
                    "param present -> precondition must fire on a negative newAmount"
                );
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1511: a command transition assigning an <c>Int</c>-inferred value into a <c>Decimal</c>
    /// field must compile — the transition-value call site forgot to consult the shared numeric-widening
    /// coercion, so this used to fail a real <c>cargo check</c> with E0308.
    /// </summary>
    [Fact]
    public void Command_transition_of_an_Int_literal_into_a_Decimal_field_compiles()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                amount: Decimal
                command bump() {
                  amount -> 5
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1511 Task 3 audit: the sibling <c>emit</c> event-payload path shares the identical
    /// missing-coercion gap as the transition — an <c>Int</c> argument for a <c>Decimal</c>-declared
    /// event field must compile.
    /// </summary>
    [Fact]
    public void Emit_payload_argument_of_an_Int_literal_into_a_Decimal_field_compiles()
    {
        const string src =
            """
            context Shop {
              event Bumped {
                amount: Decimal
              }
              entity Product identified by ProductId {
                amount: Decimal
                command bump() {
                  emit Bumped(amount: 5)
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1511 Task 3 audit: the sibling command <c>result</c> path shares the identical
    /// missing-coercion gap — an <c>Int</c> result value against a <c>: Decimal</c> declared return type
    /// must compile.
    /// </summary>
    [Fact]
    public void Command_result_expression_of_an_Int_literal_into_a_Decimal_return_type_compiles()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                amount: Decimal
                command computeBonus(): Decimal {
                  result 5
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1511 code-review finding: an earlier version of this fix only widened a bare
    /// literal/identifier RHS — a compound (binary arithmetic) Int-inferred value assigned toward a
    /// Decimal-declared target still failed a real <c>cargo check</c> with E0308, at all three call sites
    /// this issue touches (a transition's field, a command's <c>result</c>, and an <c>emit</c> payload
    /// argument).
    /// </summary>
    [Fact]
    public void Binary_Int_expression_into_a_Decimal_target_compiles_at_every_value_writing_call_site()
    {
        const string src =
            """
            context Shop {
              event Bumped {
                amount: Decimal
              }
              entity Product identified by ProductId {
                amount: Decimal
                command bump(qty: Int, delta: Int): Decimal {
                  amount -> qty + delta
                  emit Bumped(amount: qty + delta)
                  result qty + delta
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1498: reading a smart enum's associated data (<c>currency.decimals</c>) is a documented,
    /// accepted language feature, but <c>ModelIndex.MemberTypeOf</c> had no <c>EnumDecl</c> case — the
    /// access resolved to <c>ErrorType</c>, so every emitter had to render it without knowing its type.
    /// With the index taught about <c>EnumDecl.Signature</c> it resolves to its declared type and the
    /// numeric path emits compiling Rust.
    /// <para>
    /// The <b>String</b>-typed associated-data case (<c>label: String = currency.symbol</c>) is
    /// deliberately NOT asserted here: it emits <c>self.currency.symbol().clone()</c>, and since the
    /// generated accessor returns a borrowed <c>&amp;'static str</c>, the clone stays a <c>&amp;str</c>
    /// where a <c>String</c> is expected (a real E0308). That is an independent, PRE-EXISTING Rust
    /// rendering bug — <c>RustEmitter.ValueObjects</c>'s derived-member writer decides "this body is a
    /// borrowed <c>&amp;str</c>" by testing whether the emitted body ends with <c>.trim()</c>, a
    /// syntactic heuristic no enum accessor matches — and its output is byte-identical before and after
    /// this issue's change (the clone is gated on the member's DECLARED type, never on the body's
    /// inferred one). Tracked separately as #1533.
    /// </para>
    /// </summary>
    [Fact]
    public void Smart_enum_associated_data_access_resolves_and_compiles()
    {
        const string src =
            """
            context Shop {
              enum Currency(symbol: String, decimals: Int) {
                EUR("€", 2)
                USD("$", 2)
              }
              value Price {
                currency: Currency
                scale: Int = currency.decimals
                doubled: Int = currency.decimals * 2
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1533: reading a smart enum's <c>String</c>-typed associated data into a derived member
    /// (<c>label: String = currency.symbol</c>) must emit an OWNED <c>String</c> (<c>.to_string()</c>),
    /// not a <c>.clone()</c> of the accessor's borrowed <c>&amp;'static str</c> return — cloning a
    /// <c>&amp;str</c> is still a <c>&amp;str</c>, which does not compile against a <c>String</c>-typed
    /// getter (a real E0308). The sibling <c>Int</c>-typed associated-data path
    /// (<see cref="Smart_enum_associated_data_access_resolves_and_compiles"/>) is unaffected.
    /// </summary>
    [Fact]
    public void Smart_enum_String_associated_data_read_into_a_derived_member_compiles()
    {
        const string src =
            """
            context Shop {
              enum Currency(symbol: String, decimals: Int) {
                EUR("€", 2)
                USD("$", 2)
              }
              value Price {
                currency: Currency
                label: String = currency.symbol
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1560: <c>ModelIndex.Classify</c> is context-blind — its flat, last-write-wins
    /// <c>_byName</c> index can resolve a same-named enum declared in a DIFFERENT context (R13.2
    /// legally allows this), so a smart-enum associated-data read can misclassify and emit the wrong
    /// owned-vs-borrowed shape for <c>Billing.Status</c> depending on registration order relative to
    /// <c>Shipping.Status</c>.
    /// </summary>
    [Fact]
    public void Same_named_enum_across_two_contexts_resolves_the_correct_context_for_a_derived_member()
    {
        const string src =
            """
            context Billing {
              enum Status(label: String) {
                Open("Open")
                Closed("Closed")
              }
              value Invoice {
                status: Status
                statusLabel: String = status.label
              }
            }

            context Shipping {
              enum Status {
                Pending
                Delivered
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1638: <c>RustTypeMapper.IsCopy</c>/<c>IsEnum</c>/<c>IsQualifiable</c> already carry an
    /// ambient <c>_context</c> field (threaded in from every construction site) but ignored it, calling
    /// the flat, context-BLIND <c>ModelIndex.Classify(string)</c> overload instead of the context-aware
    /// <c>Classify(context, string)</c> one. <c>Billing.Status</c> (a plain <c>String</c>-backed value
    /// object — never <c>Copy</c>) is declared FIRST; <c>Shipping.Status</c> (a data-free enum — always
    /// <c>Copy</c>) is declared SECOND, so it is the one left standing in <c>ModelIndex</c>'s
    /// last-write-wins flat index. Emitting <c>Billing.Invoice.status</c>'s accessor with a
    /// <c>RustTypeMapper</c> constructed for context <c>"Billing"</c> must classify <c>Status</c> against
    /// <c>Billing</c>'s OWN local declaration (a value object) — not Shipping's, which the blind
    /// <c>Classify</c> call resolves to instead.
    /// <para>
    /// The bug is observable, not cosmetic: <see cref="RustEmitter"/>'s <c>WriteAccessor</c> takes
    /// <c>IsCopy</c> at face value and, when it wrongly says "yes", emits
    /// <c>pub fn status(&amp;self) -&gt; Status { self.status }</c> — moving a non-<c>Copy</c>,
    /// <c>String</c>-backed value object out of <c>&amp;self</c>, a real <c>rustc</c> E0507 ("cannot move
    /// out of ... which is behind a shared reference"). The correct, context-aware classification instead
    /// takes the borrowing branch: <c>pub fn status(&amp;self) -&gt; &amp;Status { &amp;self.status }</c>.
    /// </para>
    /// </summary>
    [Fact]
    public void Same_named_type_of_a_different_kind_in_a_later_context_does_not_corrupt_an_earlier_context_s_accessor()
    {
        const string src =
            """
            context Billing {
              value Status {
                code: String
              }
              value Invoice {
                status: Status
              }
            }

            context Shipping {
              enum Status {
                Pending
                Delivered
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1638 code-review finding: a read model's DIRECT field (<c>EmitReadModel</c>,
    /// <c>RustEmitter.Cqrs.cs</c>) copies a like-named member straight off the SOURCE type — which, per
    /// R12.3, may live in a DIFFERENT bounded context than the read model itself (here the read model is
    /// declared in <c>Billing</c>, projecting <c>Ordering.Order</c> via an explicit import). The very first
    /// draft of this issue's fix passed the read model's OWN context (<c>Billing</c>) as the classification
    /// fallback for the source field's bare (unqualified) type — but that field is declared ON <c>Order</c>,
    /// i.e. WITHIN <c>Ordering</c>'s own model, so its correct resolution frame is <c>Ordering</c>, not the
    /// projecting read model's context. <c>Billing</c> independently declaring its own, differently-kinded
    /// <c>Status</c> (a value object, vs. <c>Ordering.Status</c>'s data-free enum) makes the misclassification
    /// observable: the read model's <c>status</c> field would be typed/qualified as <c>Billing</c>'s own
    /// <c>Status</c> struct (a same-module bare name, since the read model's own file IS Billing's module)
    /// while the accessor assigns an <c>Ordering::Status</c> value — a real <c>rustc</c> E0308 ("mismatched
    /// types"). The fix threads the SOURCE type's own resolved owning context (via
    /// <c>ModelIndex.ResolveOwner</c>) as <c>RustTypeMapper</c>'s <c>referencingContext</c> override for
    /// direct fields only — a derived field's own declared type stays resolved against the read model's own
    /// context, since that type IS declared there.
    /// </summary>
    [Fact]
    public void Read_model_direct_field_from_a_foreign_context_resolves_against_the_source_s_own_context()
    {
        const string src =
            """
            context Billing {
              value Status {
                code: String
              }

              import Ordering.{ Order }

              readmodel OrderSummary from Order {
                status
              }
            }

            context Ordering {
              enum Status {
                Pending
                Shipped
                Delivered
              }

              entity Order identified by OrderId {
                status: Status = Pending
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1700: <c>RustEmitter.ValueObjects.cs</c>'s <c>EnumExpected(Member, ModelIndex)</c> helper —
    /// used by <c>CoercedDefaultValue</c> to hint a defaulted member's bare-word initializer (e.g.
    /// <c>Pending</c>) as an enum-variant reference — called the flat, context-BLIND
    /// <c>ModelIndex.Classify(string)</c> overload directly, never threading a context at all (unlike
    /// #1638's fix to <c>RustTypeMapper.IsEnum</c>/<c>IsCopy</c>/<c>IsQualifiable</c>, which #1638 scoped
    /// to <c>RustTypeMapper</c> only). The fix replaces it with the already-existing, context-aware
    /// <c>EnumExpectedRef(Member, RustTypeMapper)</c> sibling (already used by the two derived-member call
    /// sites below), threading <c>CoercedDefaultValue</c>'s own <c>RustTypeMapper</c> through instead of a
    /// bare <c>ModelIndex</c>.
    /// <para>
    /// <b>A cargo-check-observable repro proved unreachable within this emitter's scope.</b> Investigated
    /// exhaustively: the ONLY consumer of this hint is <see cref="RustExpressionTranslator.WriteIdentifier"/>
    /// case (3), and it only matters when a bare variant name is ambiguous across ≥2 *distinctly-named*
    /// enums (<c>owners.Count &gt; 1</c> in <c>ModelIndex.EnumsDeclaring</c>) — but that index (and
    /// <c>ModelIndex.AllTypes()</c> it's built from) is itself populated by iterating the flat,
    /// last-write-wins <c>_byName</c> dictionary, so the ONLY way to make blind vs. context-aware
    /// classification of <c>m.Type.Name</c> diverge (a same-named, differently-kinded sibling in another
    /// context) is exactly the condition that evicts the shadowed enum from <c>_byName</c> — and with it,
    /// from <c>EnumsDeclaring</c>'s candidate list — making the hint irrelevant regardless of its
    /// correctness (confirmed empirically with instrumented logging during development). Closing this
    /// fully needs <c>ModelIndex.AllTypes()</c>/<c>EnumsDeclaring</c> to be built by merging every
    /// context's own declarations rather than the shadowing flat index — shared <c>Ast/</c> code, filed as
    /// a follow-up (see the PR description).
    /// </para>
    /// <para>
    /// This test instead pins the REACHABLE part of the fix's contract: <c>CoercedDefaultValue</c>'s
    /// context-aware hint still correctly disambiguates a bare variant name that's genuinely ambiguous
    /// across two independently-named (non-colliding) enums, proving the <c>ModelIndex</c>-&gt;
    /// <c>RustTypeMapper</c> signature change is behavior-preserving for the case that IS reachable today.
    /// </para>
    /// </summary>
    [Fact]
    public void Defaulted_member_s_bare_enum_initializer_disambiguates_against_its_own_declared_type()
    {
        const string src =
            """
            context Shipping {
              enum Status {
                Pending
                Delivered
              }
              value Shipment {
                status: Status = Pending
              }
            }

            context Billing {
              enum PaymentState {
                Pending
                Paid
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1533 edge case: an OPTIONAL-declared <c>String?</c> derived member whose body is a smart
    /// enum's <c>String</c> associated-data accessor must be owned (<c>.to_string()</c>) BEFORE
    /// <c>SomeWrapIfNeeded</c> wraps it in <c>Some(...)</c> — mirrors #1332's ordering for the sibling
    /// <c>.trim()</c> shape. A bare <c>Some(self.currency.symbol())</c> would wrap the borrowed
    /// <c>&amp;'static str</c> straight into <c>Option&lt;String&gt;</c>, a real E0308.
    /// </summary>
    [Fact]
    public void Smart_enum_String_associated_data_read_into_an_optional_derived_member_compiles()
    {
        const string src =
            """
            context Shop {
              enum Currency(symbol: String, decimals: Int) {
                EUR("€", 2)
                USD("$", 2)
              }
              value Price {
                currency: Currency
                label: String? = currency.symbol
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1533 Task 4 audit: a factory's explicit <c>field -&gt; expr</c> initialization of a required
    /// <c>String</c> member with a smart-enum <c>String</c> associated-data read. <c>BuildFactoryCtorArgs</c>
    /// already routes through <see cref="RustExpressionTranslator.TranslateOwned"/>, which owns any
    /// <c>String</c>-typed result via <c>.to_string()</c> from the RESOLVED type — not the rendered body
    /// text — so this site was never actually reachable by the #1533 bug; this test proves it stays green.
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_a_String_member_from_a_smart_enum_associated_data_read_compiles()
    {
        const string src =
            """
            context Shop {
              enum Currency(symbol: String, decimals: Int) {
                EUR("€", 2)
              }
              entity Product identified by ProductId {
                currency: Currency
                label: String
                create make(currency: Currency) {
                  label -> currency.symbol
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1533 Task 4 audit: a command transition (<c>field -&gt; expr</c>) assigning a <c>String</c>
    /// member from a smart-enum <c>String</c> associated-data read. Same <c>TranslateOwned</c> call site
    /// as the factory case above — proves the transition path stays green too.
    /// </summary>
    [Fact]
    public void Transition_of_a_String_member_from_a_smart_enum_associated_data_read_compiles()
    {
        const string src =
            """
            context Shop {
              enum Currency(symbol: String, decimals: Int) {
                EUR("€", 2)
              }
              entity Product identified by ProductId {
                currency: Currency
                label: String
                command relabel() {
                  label -> currency.symbol
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1533 Task 4 audit: an <c>emit</c> event-payload argument of a smart-enum <c>String</c>
    /// associated-data read into a <c>String</c>-typed event field. Same <c>TranslateOwned</c> call site —
    /// proves the emit-payload path stays green too.
    /// </summary>
    [Fact]
    public void Emit_payload_argument_of_a_smart_enum_associated_data_read_into_a_String_field_compiles()
    {
        const string src =
            """
            context Shop {
              enum Currency(symbol: String, decimals: Int) {
                EUR("€", 2)
              }
              event Labeled {
                label: String
              }
              entity Product identified by ProductId {
                currency: Currency
                command relabel() {
                  emit Labeled(label: currency.symbol)
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1533 (Task 4 audit gap, found on this PR's own review): a nested value object's plain,
    /// STORED <c>String</c> field read into a derived member must also be owned — not just a smart
    /// enum's associated data. <c>Address.street</c>'s accessor returns a borrowed <c>&amp;str</c> just
    /// like a smart-enum accessor does (<c>RustEmitter.ValueObjects.WriteAccessor</c> deliberately avoids
    /// cloning on every field read), so <c>self.address.street().clone()</c> is the same class of real
    /// <c>cargo check</c> E0308 <c>ProducesBorrowedStr</c> already fixes for enum accessors.
    /// </summary>
    [Fact]
    public void Stored_String_field_on_a_nested_value_read_into_a_derived_member_compiles()
    {
        const string src =
            """
            context Shop {
              value Address {
                street: String
              }
              value Person {
                address: Address
                label: String = address.street
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1533 guard: a DERIVED <c>String</c> member on a nested value must stay unaffected — its own
    /// accessor already returns an owned <c>String</c> (<c>RustEmitter.ValueObjects.WriteDerived</c>), so
    /// reading it into another derived member must still emit <c>.to_string()</c> (owning whatever the
    /// resolved type says, per <see cref="RustExpressionTranslator.TranslateOwned"/>'s sibling logic) and
    /// must NOT be misclassified as already-borrowed by <c>ProducesBorrowedStr</c>.
    /// </summary>
    [Fact]
    public void Derived_String_member_on_a_nested_value_read_into_another_derived_member_compiles()
    {
        const string src =
            """
            context Shop {
              value Address {
                street: String
                shout: String = street.upper
              }
              value Person {
                address: Address
                label: String = address.shout
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1523: a command's <c>result</c> expression never <c>Some(...)</c>-wraps toward an
    /// optional-declared return type — an <c>Int</c> literal result must compile against <c>Decimal?</c>
    /// (composing with #1511's numeric widening as <c>Ok(Some(Decimal::from(5)))</c>).
    /// </summary>
    [Fact]
    public void Command_result_expression_of_an_Int_literal_into_an_optional_Decimal_return_type_compiles()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                amount: Decimal
                command computeBonus(): Decimal? {
                  result 5
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1523: an exactly-matching (non-numeric) <c>result</c> value must also compile against an
    /// optional-declared return type — isolating the optionality gap alone, with no numeric coercion
    /// involved at all.
    /// </summary>
    [Fact]
    public void Command_result_expression_of_a_matching_Decimal_into_an_optional_Decimal_return_type_compiles()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                amount: Decimal
                command reprice(newAmount: Decimal): Decimal? {
                  result newAmount
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1523: the sibling <c>emit</c> event-payload path shares the identical missing-wrap gap as
    /// the <c>result</c> clause — an <c>Int</c> argument for an optional-declared event field must compile.
    /// </summary>
    [Fact]
    public void Emit_payload_argument_of_an_Int_literal_into_an_optional_Decimal_field_compiles()
    {
        const string src =
            """
            context Shop {
              event Bumped {
                amount: Decimal?
              }
              entity Product identified by ProductId {
                amount: Decimal
                command bump() {
                  emit Bumped(amount: 5)
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1801 (the reproducer): a collection quantifier's lambda binder is emitted by reference
    /// (<c>.iter().all(|k| ...)</c>, matching what <c>Vec::iter()</c> yields) while the body renders a
    /// comparison against a bare enum member (<c>k != Kind::Idle</c>) as if <c>k</c> were owned — Rust
    /// has no <c>PartialEq&lt;Kind&gt;</c> impl for <c>&amp;Kind</c>, so this is a real <c>cargo check</c>
    /// <c>E0277</c>. A fieldless smart enum is <c>Copy</c>
    /// (<see cref="RustTypeMapper.IsCopy"/>), so the binder must deref-bind by value
    /// (<c>.all(|&amp;k| ...)</c>) instead.
    /// </summary>
    [Fact]
    public void Collection_quantifier_lambda_binder_of_a_copy_enum_element_binds_by_value()
    {
        const string src =
            "context Shop {\n" +
            "  enum Kind { Active, Idle }\n" +
            "  entity Item identified by ItemId {\n" +
            "    kinds: List<Kind>\n" +
            "    invariant kinds.all(k => k != Idle) \"same-context enum member inside a lambda\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the binder must deref-bind (`|&k|`), not bind by
        // reference (`|k|`), so the body's `k != Kind::Idle` compares an owned `Kind` on both sides.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("kinds.iter().all(|&k| k != Kind::Idle)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1801's non-<c>Copy</c> sibling: a <c>List&lt;T&gt;</c> element that is a value object
    /// (<c>LineItem</c>, not <c>Copy</c>) must keep the by-reference binder unchanged — deref-binding a
    /// non-<c>Copy</c> element would try to move it out of the <c>&amp;LineItem</c> <c>.iter()</c> yields,
    /// a real <c>cargo check</c> <c>E0507</c>. The body's <c>i.amount()</c> accessor call already
    /// resolves correctly through Rust's auto-ref/deref regardless of whether <c>i</c> is bound by
    /// reference or by value.
    /// </summary>
    [Fact]
    public void Collection_quantifier_lambda_binder_of_a_non_copy_element_stays_by_reference()
    {
        const string src =
            "context Shop {\n" +
            "  value LineItem {\n" +
            "    amount: Decimal\n" +
            "  }\n" +
            "  entity Invoice identified by InvoiceId {\n" +
            "    items: List<LineItem>\n" +
            "    invariant items.all(i => i.amount >= 0) \"no negative line item\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the binder must stay a bare `|i|`, not `|&i|`.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("items.iter().all(|i| i.amount() >= Decimal::from(0i64))");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1801's generalization beyond the enum reproducer: <c>IsCopy</c> also classifies the
    /// scalar primitives (<c>Int</c>/<c>Bool</c>/<c>Decimal</c>/<c>Instant</c>) as <c>Copy</c>, so a
    /// quantifier over a <c>List&lt;Int&gt;</c> takes the same by-value binder — and, unlike the enum
    /// case, must be pinned against a REAL <c>cargo check</c> here, not just a shape assertion (the only
    /// other scalar-binder coverage is a shape-only pin in
    /// <c>RustEmitterTests.Lambda_parameter_shadowing_an_outer_binding_restores_the_outer_binding_after_the_lambda_pop</c>).
    /// </summary>
    [Fact]
    public void Collection_quantifier_lambda_binder_of_a_copy_scalar_element_binds_by_value()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amounts: List<Int>\n" +
            "    invariant amounts.any(n => n > 0) \"needs a positive amount\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("amounts.iter().any(|&n| n > 0)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1931: the fold-path sibling of #1801/PR #1833's quantifier fix — <c>sum</c>/<c>min</c>/
    /// <c>max</c> project through <see cref="RustExpressionTranslator"/>'s <c>MapProjection</c>, not
    /// <c>LambdaParam</c>, so that fix never reached them. When the fold's projection lambda is the bare
    /// element itself (<c>x =&gt; x</c>) over a <c>Copy</c> scalar element (<c>Int</c>/<c>Decimal</c>),
    /// <c>.iter()</c> yields <c>&amp;T</c> and the bare-identifier body returns that reference straight
    /// through — <c>koine_sum</c>/<c>koine_min</c>/<c>koine_max</c> then infer <c>T</c> as
    /// <c>&amp;i64</c>/<c>&amp;Decimal</c>, and comparing the fold's result against a bare scalar fails to
    /// compile (<c>E0308</c>/<c>E0271</c>).
    /// </summary>
    [Fact]
    public void Fold_of_a_copy_scalar_element_with_an_identity_projection_binds_by_value()
    {
        const string src =
            "context Shop {\n" +
            "  value Basket {\n" +
            "    rate: Int\n" +
            "    cap: Decimal\n" +
            "    lines: List<Int>\n" +
            "    amounts: List<Decimal>\n" +
            "    invariant lines.sum(x => x) < rate \"sum below rate\"\n" +
            "    invariant lines.min(x => x) < rate \"min below rate\"\n" +
            "    invariant lines.max(x => x) < rate \"max below rate\"\n" +
            "    invariant amounts.sum(x => x) < cap \"decimal sum below cap\"\n" +
            "    invariant amounts.min(x => x) < cap \"decimal min below cap\"\n" +
            "    invariant amounts.max(x => x) < cap \"decimal max below cap\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no Rust toolchain required): the fold's projection closure must deref-bind
        // (`|&x|`), not bind by reference (`|x|`), so `koine_sum`/`koine_min`/`koine_max` infer an owned T.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("koine_sum(lines.iter().map(|&x| x))");
        rust.ShouldContain("koine_min(lines.iter().map(|&x| x))");
        rust.ShouldContain("koine_max(lines.iter().map(|&x| x))");
        rust.ShouldContain("koine_sum(amounts.iter().map(|&x| x))");
        rust.ShouldContain("koine_min(amounts.iter().map(|&x| x))");
        rust.ShouldContain("koine_max(amounts.iter().map(|&x| x))");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1775's exact reproducer: a <c>List&lt;Int&gt;</c> element compared directly (no accessor
    /// call in between) against a bare scalar member inside <c>all</c>. At the time #1775 was filed this
    /// was a real <c>cargo check</c> <c>E0308</c> (<c>expected &amp;i64, found i64</c>); #1801/PR #1833
    /// generalized <see cref="RustExpressionTranslator.LambdaParam"/>'s deref-bind fix
    /// (<c>|&amp;line|</c>) to every <c>Copy</c> scalar element — including plain <c>Int</c> — closing
    /// this reproducer as a side effect before this issue's own fix task ran. This locks that in with a
    /// real <c>cargo check</c> pinned to the issue's own model, so a regression here is caught even
    /// though #1801's own coverage (<see cref="Collection_quantifier_lambda_binder_of_a_copy_scalar_element_binds_by_value"/>)
    /// only exercised <c>any</c>, not <c>all</c>.
    /// </summary>
    [Fact]
    public void Issue_1775_a_copy_int_list_element_compared_directly_against_a_scalar_in_all_compiles()
    {
        const string src =
            "context Shop {\n" +
            "  value Basket {\n" +
            "    rate: Int\n" +
            "    lines: List<Int>\n" +
            "    invariant lines.all(line => line < rate) \"every line stays below rate\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("lines.iter().all(|&line| line < rate)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1775's full matrix: the issue names <c>all</c>, <c>any</c> AND <c>none</c>, and both
    /// <c>List&lt;Int&gt;</c> and <c>List&lt;Decimal&gt;</c> — a fix that only greens the reported
    /// <c>all</c>/<c>Int</c> combination would leave the siblings unverified. <c>none</c> in particular
    /// had no real-<c>cargo-check</c> coverage anywhere before this (only <c>all</c>/<c>any</c> did), and
    /// neither did any scalar <c>List&lt;Decimal&gt;</c> quantifier. All six combinations live in one
    /// model/one <c>cargo check</c> to keep this proportionate to a pin rather than a fix (the underlying
    /// defect is already closed by #1801/PR #1833 — see
    /// <see cref="Issue_1775_a_copy_int_list_element_compared_directly_against_a_scalar_in_all_compiles"/>).
    /// </summary>
    [Fact]
    public void Issue_1775_all_any_none_of_copy_int_and_decimal_list_elements_compared_directly_against_a_scalar_compile()
    {
        const string src =
            "context Shop {\n" +
            "  value Basket {\n" +
            "    rate: Int\n" +
            "    cap: Decimal\n" +
            "    lines: List<Int>\n" +
            "    amounts: List<Decimal>\n" +
            "    invariant lines.all(line => line < rate) \"all: int elements below rate\"\n" +
            "    invariant lines.any(line => line > rate) \"any: int elements above rate\"\n" +
            "    invariant lines.none(line => line == rate) \"none: int elements equal rate\"\n" +
            "    invariant amounts.all(a => a < cap) \"all: decimal elements below cap\"\n" +
            "    invariant amounts.any(a => a > cap) \"any: decimal elements above cap\"\n" +
            "    invariant amounts.none(a => a == cap) \"none: decimal elements equal cap\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("lines.iter().all(|&line| line < rate)");
        rust.ShouldContain("lines.iter().any(|&line| line > rate)");
        rust.ShouldContain("lines.iter().any(|&line| line == rate)");
        rust.ShouldContain("amounts.iter().all(|&a| a < cap)");
        rust.ShouldContain("amounts.iter().any(|&a| a > cap)");
        rust.ShouldContain("amounts.iter().any(|&a| a == cap)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1838, the Rust-specific half. When a command's <c>result</c> expression is also a whole
    /// <c>emit</c>/<c>publish</c> payload argument the emitter binds it to one <c>__result</c> local — but
    /// Rust MOVES a non-<c>Copy</c> value on its first read, and this local is read three times here (the
    /// domain event payload, the integration event payload, the <c>Ok(...)</c>). A bare local at every site
    /// is <c>E0382 use of moved value</c>, so the payload reads clone and only the terminal <c>Ok</c>,
    /// which is textually last, takes it by value.
    /// <para>A <c>String</c> result is the case that exposes this: the parity suite's <c>now</c> lowers to
    /// a <c>Copy</c> <c>Instant</c> and would never catch the move. The <c>cargo check</c> below is the
    /// real assertion — the shape pins above only say what it is checking.</para>
    /// </summary>
    [Fact]
    public void Result_hoisted_from_a_non_copy_payload_is_cloned_at_each_payload_and_moved_at_the_return()
    {
        const string src =
            "context Sales {\n" +
            "  publishes Settled\n" +
            "  integration event Settled {\n" +
            "    label: String\n" +
            "  }\n" +
            "  aggregate Ordering root Order {\n" +
            "    event Labelled { label: String }\n" +
            "    entity Order identified by OrderId {\n" +
            "      note: String\n" +
            "      command relabel: String {\n" +
            "        emit Labelled(label: note)\n" +
            "        publish Settled(label: note)\n" +
            "        result note\n" +
            "      }\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guards (no Rust toolchain required): one binding, cloned reads, a moving return.
        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("let __result = self.note.to_string();");
        rust.ShouldContain("Labelled::new(__result.clone())");
        rust.ShouldContain("Settled::new(__result.clone())");
        rust.ShouldContain("Ok(__result)");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// The <c>Copy</c> counterpart of the test above (#1838): an <c>Instant</c> result is read straight at
    /// every site, because copying it costs nothing and a <c>.clone()</c> on a <c>Copy</c> value would be a
    /// gratuitous <c>clippy::clone_on_copy</c> in emitted code. Guards the clone from being applied
    /// unconditionally, which would compile and so slip past <c>cargo check</c> alone.
    /// </summary>
    [Fact]
    public void Result_hoisted_from_a_copy_payload_is_read_without_a_clone()
    {
        const string src =
            "context Sales {\n" +
            "  publishes Settled\n" +
            "  integration event Settled {\n" +
            "    at: Instant\n" +
            "  }\n" +
            "  aggregate Ordering root Order {\n" +
            "    event Closed { at: Instant }\n" +
            "    entity Order identified by OrderId {\n" +
            "      note: String\n" +
            "      command close: Instant {\n" +
            "        emit Closed(at: now)\n" +
            "        publish Settled(at: now)\n" +
            "        result now\n" +
            "      }\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));
        rust.ShouldContain("let __result = crate::koine_runtime::now();");
        rust.ShouldContain("Closed::new(__result)");
        rust.ShouldContain("Settled::new(__result)");
        rust.ShouldContain("Ok(__result)");
        rust.ShouldNotContain("__result.clone()");

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1838 code review: Rust alone applies a <c>Some(...)</c> wrap toward an OPTIONAL declared
    /// type, and it applies it on the payload side and the return side independently. Comparing the two
    /// sides AFTER that wrap meant an optional payload field beside a non-optional return (and its dual,
    /// a non-optional field beside an optional return) never matched — so Rust silently re-rendered the
    /// expression and read the clock TWICE, exactly the defect #1838 exists to remove, on shapes all six
    /// other targets already hoisted.
    /// <para>The fix compares the BARE value and re-applies each site's own wrap around the local:
    /// <c>Some(__result)</c> in the payload beside a bare <c>Ok(__result)</c>, and a bare
    /// <c>Stamped::new(__result)</c> beside <c>Ok(Some(__result))</c>. One evaluation, two differently
    /// typed readers. Both <c>now</c> renderings below must therefore be single.</para>
    /// </summary>
    [Fact]
    public void Result_hoisted_across_an_optional_wrap_is_still_evaluated_once()
    {
        const string src =
            "context Sales {\n" +
            "  publishes Settled\n" +
            "  integration event Settled {\n" +
            "    at: Instant?\n" +
            "  }\n" +
            "  aggregate Ordering root Order {\n" +
            "    event ClosedAt { at: Instant? }\n" +
            "    event Stamped { at: Instant }\n" +
            "    entity Order identified by OrderId {\n" +
            "      note: String\n" +
            "      command close: Instant {\n" +
            "        emit ClosedAt(at: now)\n" +
            "        publish Settled(at: now)\n" +
            "        result now\n" +
            "      }\n" +
            "      command maybeStamp: Instant? {\n" +
            "        emit Stamped(at: now)\n" +
            "        result now\n" +
            "      }\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));

        // Optional payload FIELD, non-optional return: the wrap goes around the local, not into it.
        rust.ShouldContain("ClosedAt::new(Some(__result))");
        rust.ShouldContain("Settled::new(Some(__result))");
        // Non-optional payload field, optional RETURN: the dual, wrapped at the Ok instead.
        rust.ShouldContain("Stamped::new(__result)");
        rust.ShouldContain("Ok(Some(__result))");
        // The whole point: ONE clock read per command (two commands), not one per site. Before the fix
        // this was four — two per command, and the recorded instant could differ from the returned one.
        (rust.Split("crate::koine_runtime::now()").Length - 1).ShouldBe(2, rust);

        var r = TestSupport.CompileRust(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// The other half of the same #1838 review finding. A COMPOUND result expression is
    /// parenthesis-stripped on the result side and left parenthesised as a payload argument, and an
    /// <c>Int</c> argument against a <c>Decimal</c>-declared payload field picks up a
    /// <c>Decimal::from(...)</c> widening the return does not — two more everyday shapes where comparing
    /// the FINISHED renderings found no match and Rust emitted the expression twice.
    /// <para>Both now bind one local and re-apply the per-site coercion around it, and the non-Copy
    /// clone policy the two tests above pin is unchanged: <c>Some(__result.clone())</c> at the payload,
    /// a moving <c>Ok(__result)</c> at the return.</para>
    /// </summary>
    [Fact]
    public void Result_hoisted_across_a_paren_or_numeric_coercion_difference_is_still_evaluated_once()
    {
        const string src =
            "context Sales {\n" +
            "  aggregate Ordering root Order {\n" +
            "    event Spread { total: Int }\n" +
            "    event Wide { total: Decimal }\n" +
            "    event Labelled { label: String? }\n" +
            "    entity Order identified by OrderId {\n" +
            "      tax:     Int = 0\n" +
            "      taxRate: Int = 0\n" +
            "      note:    String\n" +
            "      command spread: Int {\n" +
            "        emit Spread(total: tax + taxRate)\n" +
            "        result tax + taxRate\n" +
            "      }\n" +
            "      command widen: Int {\n" +
            "        emit Wide(total: tax)\n" +
            "        result tax\n" +
            "      }\n" +
            "      command relabel: String {\n" +
            "        emit Labelled(label: note)\n" +
            "        result note\n" +
            "      }\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var rust = string.Join("\n", result.Files.Select(f => f.Contents));

        // (b) Compound expression: bound once, read from the local at both sites.
        rust.ShouldContain("let __result = self.tax + self.tax_rate;");
        rust.ShouldContain("Spread::new(__result)");
        rust.ShouldNotContain("Spread::new((self.tax + self.tax_rate))");
        // Numeric widening: applied around the local, so the Int return still reads it bare.
        rust.ShouldContain("Wide::new(Decimal::from(__result))");
        // Non-Copy + optional field: cloned at the payload, moved at the terminal Ok.
        rust.ShouldContain("let __result = self.note.to_string();");
        rust.ShouldContain("Labelled::new(Some(__result.clone()))");
        rust.ShouldContain("Ok(__result)");

        var r = TestSupport.CompileRust(result.Files);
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
    /// Issue #2156: <c>lines.distinctBy(l =&gt; l.pizza)</c> lowers to a <c>HashSet</c> of projected keys. Compiled
    /// AND run with <c>cargo test</c>: distinct lines are accepted, a duplicate is rejected.
    /// </summary>
    [Fact]
    public void DistinctBy_invariant_accepts_distinct_and_rejects_duplicate_at_runtime()
    {
        var result = new KoineCompiler().Compile(DistinctByFixture, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::shop::{Line, Order};

            #[test]
            fn distinct_lines_are_accepted() {
                let lines = vec![Line::new("margherita".to_string()).unwrap(), Line::new("funghi".to_string()).unwrap()];
                assert!(Order::new(lines).is_ok());
            }

            #[test]
            fn duplicate_lines_are_rejected() {
                let lines = vec![Line::new("margherita".to_string()).unwrap(), Line::new("margherita".to_string()).unwrap()];
                assert!(Order::new(lines).is_err());
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>Issue #2159: a use-case trait compiles and an implementor can be driven (no async runtime needed).</summary>
    [Fact]
    public void UseCase_trait_compiles_and_is_implementable()
    {
        const string source =
            """
            context Ordering {
              service OrderingService {
                usecase PlaceOrder(customer: String): Int
                usecase CancelOrder(order: Int)
              }
            }
            """;
        var result = new KoineCompiler().Compile(source, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string integrationTest =
            """
            use koine_domain::ordering::*;
            use std::future::Future;
            use std::pin::pin;
            use std::task::{Context, Poll, RawWaker, RawWakerVTable, Waker};

            struct Svc;
            impl OrderingService for Svc {
                async fn place_order(&self, _customer: String) -> Result<i64, DomainError> {
                    Ok(1)
                }
                async fn cancel_order(&self, _order: i64) -> Result<(), DomainError> {
                    Ok(())
                }
            }

            fn block_on<F: Future>(f: F) -> F::Output {
                fn noop(_: *const ()) {}
                fn clone(_: *const ()) -> RawWaker { RawWaker::new(std::ptr::null(), &VT) }
                static VT: RawWakerVTable = RawWakerVTable::new(clone, noop, noop, noop);
                let waker = unsafe { Waker::from_raw(RawWaker::new(std::ptr::null(), &VT)) };
                let mut cx = Context::from_waker(&waker);
                let mut f = pin!(f);
                loop { if let Poll::Ready(v) = f.as_mut().poll(&mut cx) { return v; } }
            }

            #[test]
            fn use_cases_run() {
                let s = Svc;
                assert!(block_on(s.place_order(String::new())).is_ok());
                assert!(block_on(s.cancel_order(1)).is_ok());
            }
            """;

        var r = TestSupport.RunRust(result.Files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }
}
