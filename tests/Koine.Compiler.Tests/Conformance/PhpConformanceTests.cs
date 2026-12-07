using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Conformance harness for the PHP backend. This exercises the
/// <see cref="TestSupport.TypeCheckPhp"/> plumbing (write emitted <c>.php</c> → run
/// <c>phpstan analyse --level max</c>) plus the always-on <see cref="TestSupport.SyntaxCheckPhp"/>
/// (<c>php -l</c> over every emitted <c>.php</c> file) so it is ready to validate the PHP emitter
/// as it lands. When no <c>phpstan</c>/<c>php</c> toolchain is present locally the check is funneled
/// through <see cref="TestSupport.RequireOrSkip"/>, which reports the test as <c>Skipped</c> (not a
/// false Passed) — keeping <c>dotnet test</c> green without a PHP toolchain while surfacing the gap.
/// It NEVER silently passes a real error: a real error is only assertable when <c>phpstan</c> is
/// present, and then it IS asserted. CI sets <c>KOINE_REQUIRE_CONFORMANCE</c> and installs the
/// toolchain, so a missing one there is a hard <c>Failed</c> rather than a silent skip.
/// </summary>
public class PhpConformanceTests
{
    private const string NoToolchainNotice =
        "No PHP toolchain (phpstan) available locally; type-check not run. " +
        "Install phpstan (or set KOINE_PHPSTAN) — CI runs this for real.";

    private const string NoInterpreterNotice =
        "No PHP interpreter available locally; syntax check not run. " +
        "Install PHP (or set KOINE_PHP) — CI runs this for real.";

    /// <summary>Clean, valid PHP must type-check (skipped if no toolchain).</summary>
    [Fact]
    public void Harness_accepts_valid_php()
    {
        var files = new[]
        {
            new EmittedFile("ok.php",
                "<?php\n" +
                "declare(strict_types=1);\n" +
                "function add(int $a, int $b): int {\n" +
                "    return $a + $b;\n" +
                "}\n"),
        };

        var r = TestSupport.TypeCheckPhp(files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// A real PHPStan error must be reported, not silently swallowed — this proves the
    /// harness is a genuine check (the analogue of the Python/TypeScript negative fixture).
    /// </summary>
    [Fact]
    public void Harness_rejects_invalid_php()
    {
        var files = new[]
        {
            // Calling an undefined function is a real PHPStan level-max error.
            new EmittedFile("bad.php",
                "<?php\n" +
                "declare(strict_types=1);\n" +
                "function broken(): int {\n" +
                "    return this_function_does_not_exist();\n" +
                "}\n"),
        };

        var r = TestSupport.TypeCheckPhp(files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeFalse();
        r.Errors.ShouldNotBeEmpty();
    }

    /// <summary>
    /// The outcome contract <see cref="TestSupport.RequireOrSkip"/> relies on: a missing toolchain
    /// yields a <see cref="TestSupport.PhpCheck.Skipped"/> result whose <c>ToolchainAvailable</c> and
    /// <c>Ok</c> are both <c>false</c> (and no errors) — so it can never be mistaken for a real pass,
    /// and the skip/fail branch is reached exactly when the toolchain is absent.
    /// </summary>
    [Fact]
    public void Skipped_result_does_not_claim_success()
    {
        TestSupport.PhpCheck.Skipped.ToolchainAvailable.ShouldBeFalse();
        TestSupport.PhpCheck.Skipped.Ok.ShouldBeFalse();
        TestSupport.PhpCheck.Skipped.Errors.ShouldBeEmpty();
    }

    /// <summary>
    /// Parity gate for the always-present <c>KoineRuntime.php</c>: the emitted runtime — including
    /// its bc-math <c>Decimal</c> helpers — must pass <c>phpstan analyse --level max</c> with zero
    /// findings, the same strict-type bar the TypeScript (<c>tsc --strict</c>) and Python
    /// (<c>mypy --strict</c>) outputs already hold. Before the runtime typed its bc-math operands as
    /// <c>numeric-string</c> this reported the four <c>bcadd</c>/<c>bcsub</c> findings (issue #478).
    /// <para>
    /// The runtime is type-checked <b>in isolation</b> so this stays a focused regression guard on
    /// the emitted runtime, independent of the per-model emitter (entities/enums/repositories/value
    /// objects), whose own level-max typing gaps are a separate, larger concern tracked as a
    /// follow-up. Skipped (not failed) only when no <c>phpstan</c> is present locally; CI installs the
    /// toolchain and runs it for real.
    /// </para>
    /// </summary>
    [Fact]
    public void Emitted_runtime_typechecks_at_phpstan_level_max()
    {
        // The runtime is self-contained (depends only on core PHP + its own namespace), so it can be
        // analysed on its own — exactly the surface issue #478 is about.
        var runtimeOnly = new[] { new EmittedFile(PhpRuntime.FileName, PhpRuntime.Source) };

        var r = TestSupport.TypeCheckPhp(runtimeOnly);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Full-model parity gate (issue #496): a complete emitted PHP model — entities, aggregates,
    /// enums, repositories, value objects, plus the always-present <c>KoineRuntime.php</c> — must pass
    /// <c>phpstan analyse --level max</c> with zero findings, the same strict-type bar the TypeScript
    /// (<c>tsc --strict</c>) and Python (<c>mypy --strict</c>) outputs already hold.
    /// <para>
    /// Where <see cref="Emitted_runtime_typechecks_at_phpstan_level_max"/> guards only the emitted
    /// runtime, this guards the per-model emitter. Before this issue it reported the per-model findings:
    /// untyped iterable <c>array</c> shapes (entity/aggregate/repository), the always-true entity
    /// <c>instanceof</c> guard, enum mixed-<c>$this->name</c> / always-true match arms, and the
    /// ungenericised <c>Range</c>. Skipped (not failed) only when no <c>phpstan</c> is present locally;
    /// CI installs the toolchain and runs it for real.
    /// </para>
    /// </summary>
    [Fact]
    public void Emitted_model_typechecks_at_phpstan_level_max()
    {
        var result = new KoineCompiler().Compile(PhpSnapshotTests.Fixture, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #676 acceptance: a <c>distinctBy</c> over a value-object selector must type-check under
    /// <c>phpstan --level max</c>. The fix lowers it to a structural distinct count over the generated
    /// <c>equals()</c> (never <c>array_unique</c>, whose <c>SORT_STRING</c> cast fatals on a VO with no
    /// <c>__toString</c>); this guards that the emitted fold is strict-type clean. Skipped (not failed)
    /// only when no <c>phpstan</c> is present locally; CI installs the toolchain and runs it for real.
    /// </summary>
    [Fact]
    public void DistinctBy_over_value_object_selector_typechecks_at_phpstan_level_max()
    {
        const string src =
            "context Shop {\n" +
            "  value Sku { code: String }\n" +
            "  value Line {\n" +
            "    sku: Sku\n" +
            "    tag: Sku?\n" +
            "  }\n" +
            "  value Basket {\n" +
            "    lines: List<Line>\n" +
            "    uniqueSkus: Bool = lines.distinctBy(l => l.sku)\n" +
            "    uniqueTags: Bool = lines.distinctBy(l => l.tag)\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #687 acceptance: a <c>distinctBy</c> over an <em>entity</em> selector must type-check
    /// under <c>phpstan --level max</c>. Like a value object, an entity is emitted as a class with no
    /// <c>__toString</c>, so the old <c>array_unique</c> path would fatal at runtime; the fix routes an
    /// entity selector through the same structural <c>equals()</c> fold as value objects. This guards
    /// that the emitted entity fold is strict-type clean. Skipped (not failed) only when no
    /// <c>phpstan</c> is present locally; CI installs the toolchain and runs it for real.
    /// </summary>
    [Fact]
    public void DistinctBy_over_entity_selector_typechecks_at_phpstan_level_max()
    {
        const string src =
            "context Shop {\n" +
            "  aggregate Cart root Basket {\n" +
            "    entity Line identified by LineId {\n" +
            "      qty: Int\n" +
            "    }\n" +
            "    entity Basket identified by BasketId {\n" +
            "      lines: List<Line>\n" +
            "      uniqueLines: Bool = lines.distinctBy(l => l)\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #692 acceptance: a <c>sum</c> fold whose element <em>and</em> result are a value object
    /// (the pizzeria-style <c>total: Money = lines.sum(l =&gt; l)</c>) must type-check under
    /// <c>phpstan --level max</c> and stay type-preserving — the getter returns the value-object type,
    /// not <c>Decimal</c>. Before the fix the emitted <c>Decimal::sum(array&lt;Money&gt;)</c> reported
    /// <c>return.type</c> (the getter returns <c>Decimal</c> where <c>Money</c> is declared) and
    /// <c>argument.type</c> (<c>array&lt;Money&gt;</c> given, <c>array&lt;Decimal&gt;</c> expected); the
    /// generic <c>@template T of Summable</c> helper makes the fold preserve the element type. The
    /// Decimal-element fold (issue #601) stays clean too — see the runtime/model gates above. Skipped
    /// (not failed) only when no <c>phpstan</c> is present locally; CI installs the toolchain and runs
    /// it for real.
    /// </summary>
    [Fact]
    public void Value_object_element_sum_typechecks_at_phpstan_level_max()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "    invariant amount >= 0 \"an amount cannot be negative\"\n" +
            "  }\n" +
            "  value Basket {\n" +
            "    lines: List<Money>\n" +
            "    total: Money = lines.sum(l => l)\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #717 (Bug 1) acceptance: a <c>sum</c>/<c>map</c> fold that projects a <em>derived</em>
    /// member of the element (the pizzeria-style <c>total: Money = lines.sum(l =&gt; l.payable)</c>,
    /// where <c>payable</c> is a computed getter) must type-check under <c>phpstan --level max</c>.
    /// Before the fix the lambda body emitted a property read <c>$l-&gt;payable</c> instead of the
    /// getter call <c>$l-&gt;payable()</c> — <c>property.notFound</c>, and the mapped array degrades to
    /// <c>list&lt;mixed&gt;</c> so the generic <c>Decimal::sum</c> helper cannot bind its
    /// <c>@template T</c> (defeating #692 for a derived-member projection). The sibling of #615 for the
    /// <c>array_map</c>/fold lambda path. Skipped (not failed) only when no <c>phpstan</c> is present
    /// locally; CI installs the toolchain and runs it for real.
    /// </summary>
    [Fact]
    public void Derived_member_fold_projection_typechecks_at_phpstan_level_max()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "    invariant amount >= 0 \"an amount cannot be negative\"\n" +
            "  }\n" +
            "  value Line {\n" +
            "    base: Money\n" +
            "    payable: Money = base\n" +
            "  }\n" +
            "  value Cart {\n" +
            "    lines: List<Line>\n" +
            "    total: Money = lines.sum(l => l.payable)\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #717 (Bug 2) acceptance: a <c>value-object × scalar</c> (and <c>scalar × value-object</c>)
    /// multiplication — the pizzeria-style <c>payable: Money = lineTotal * 0.9</c> — must type-check
    /// under <c>phpstan --level max</c> and be runtime-correct. Before the fix the translator routed it
    /// through the Decimal-arithmetic path, wrapping the value-object operand in
    /// <c>new \Koine\Runtime\Decimal($this-&gt;base())</c> (the <c>Decimal</c> ctor expects
    /// <c>string|int</c>) — <c>argument.type</c>, plus a wrong runtime value. The fix routes either
    /// operand-order to the value object's generated <c>multipliedBy(Decimal $factor): Money</c> scalar
    /// op (driven by <c>OperatorNeedsAnalyzer.BuildScalarOperatorNeeds</c>). Skipped (not failed) only
    /// when no <c>phpstan</c> is present locally; CI installs the toolchain and runs it for real.
    /// </summary>
    [Fact]
    public void Value_object_times_scalar_typechecks_at_phpstan_level_max()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "    invariant amount >= 0 \"an amount cannot be negative\"\n" +
            "  }\n" +
            "  value Line {\n" +
            "    base: Money\n" +
            "    discounted: Money = base * 0.9\n" +
            "    surcharged: Money = 1.1 * base\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #813 acceptance (plain face): a <c>value op value</c> arithmetic — the canonical
    /// <c>combined: Money = base + base</c> on a single-field decimal value object — must type-check
    /// under <c>phpstan --level max</c>. The call site already lowers to <c>$this-&gt;base-&gt;add(...)</c>
    /// (<see cref="PhpExpressionTranslator"/>'s value-object arithmetic path), but the PHP emitter does
    /// not generate the <c>add()</c> method unless the model folds the value object with <c>sum</c>
    /// (<c>OperatorNeedsAnalyzer.BuildAdditiveOperatorNeeds</c> only fires on a <c>sum(selector)</c>), so
    /// <c>add()</c> is undefined and phpstan reports <c>method.notFound</c>. The fix records a value
    /// object used in plain <c>+</c>/<c>-</c> arithmetic as needing the operator method and emits a
    /// concrete <c>add(self $other): self</c> delegating to the backing <c>Decimal</c>'s runtime
    /// <c>add</c>. Skipped (not failed) only when no <c>phpstan</c> is present locally; CI installs the
    /// toolchain and runs it for real.
    /// </summary>
    [Fact]
    public void Value_object_Decimal_arithmetic_typechecks_at_phpstan_level_max()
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
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #717 (Bug 3) acceptance: a <c>String + String</c> concatenation — the pizzeria-style
    /// <c>full: String = street + ", " + city</c> — must type-check under <c>phpstan --level max</c>
    /// and be runtime-correct. Before the fix the translator emitted PHP numeric <c>+</c>
    /// (<c>($this-&gt;street + ', ') + $this-&gt;city</c>), which phpstan rejects (a binary <c>+</c> on
    /// strings) and which throws a <c>TypeError</c> at runtime; the fix emits the PHP string operator
    /// <c>.</c> for a <c>String + String</c> chain while leaving <c>Decimal</c>/<c>Int</c> arithmetic
    /// untouched. Skipped (not failed) only when no <c>phpstan</c> is present locally; CI installs the
    /// toolchain and runs it for real.
    /// </summary>
    [Fact]
    public void String_concatenation_typechecks_at_phpstan_level_max()
    {
        const string src =
            "context Shop {\n" +
            "  value Address {\n" +
            "    street: String\n" +
            "    city: String\n" +
            "    full: String = street + \", \" + city\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #787 acceptance: a <c>String + String</c> concatenation whose left operand is a
    /// <b>guard-narrowed optional</b> <c>String?</c> — <c>if name.isPresent then name + "!" …</c> —
    /// must type-check under <c>phpstan --level max</c>. Narrowing in Koine is validator-only
    /// (<c>ExpressionChecker._present</c>) and never reaches <see cref="Koine.Compiler.Ast.TypeResolver"/>,
    /// so the operand still infers as <c>String?</c> and #717's routing (gated on
    /// <c>IsString(IsOptional: false)</c>) fell back to the numeric <c>+</c> — invalid PHP on strings
    /// (<c>binaryOp.invalid</c>). The fix relaxes the routing so an optional <c>String</c> operand still
    /// selects <c>.</c> and writes it through a null-coalescing wrapper (<c>($expr ?? '')</c>) so the
    /// <c>.</c> site is provably non-null. The result member is optional (and the <c>else</c> branch
    /// yields the optional <c>name</c>) because the narrowed concat itself still infers as <c>String?</c>,
    /// which <c>OptionalAssignedToNonOptional</c> rejects for a non-optional member. Skipped (not failed)
    /// only when no <c>phpstan</c> is present locally; CI installs the toolchain and runs it for real.
    /// </summary>
    [Fact]
    public void Guarded_optional_String_concatenation_typechecks_at_phpstan_level_max()
    {
        const string src =
            "context Shop {\n" +
            "  value Profile {\n" +
            "    name: String?\n" +
            "    label: String? = if name.isPresent then name + \"!\" else name\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #787 sibling: the guarded-optional <b>Decimal</b> arithmetic gap that shares the
    /// <c>IsDecimal(IsOptional: false)</c> shape. A guard-narrowed <c>Decimal?</c> operand
    /// (<c>if base.isPresent then base + base …</c>) still infers as <c>Decimal?</c>, so
    /// <c>TryWriteValueBinary</c> did not route it to the runtime <c>Decimal::add</c> and fell back to
    /// the native <c>+</c> — numeric arithmetic on a <c>\Koine\Runtime\Decimal</c> object, again
    /// <c>binaryOp.invalid</c>. The fix routes a guarded optional Decimal operand to <c>add</c>/… with a
    /// Decimal-non-null wrapper so the receiver/argument is never <c>Decimal|null</c>.
    /// <para>
    /// This fixture is an <b>entity</b> (not a value object) deliberately, to keep it focused on the
    /// guarded-optional <em>arithmetic</em> path: an entity's generated <c>equals()</c> compares its
    /// <c>id</c> alone, whereas a value object's structural <c>equals()</c> would <em>also</em> call
    /// <c>$this-&gt;base-&gt;equals(...)</c> on the nullable <c>Decimal?</c> member, dragging an unrelated
    /// concern into this fixture. When #787 landed, that structural-nullable-<c>equals()</c> concern was an
    /// independent untested gap (<c>method.nonObject</c> on <c>Decimal|null</c>); it is <b>now closed and
    /// locked</b> — the structural branch null-guards a nullable object member (shipped with #686 / PR
    /// #802) and is covered by
    /// <see cref="Value_object_nullable_member_equals_typechecks_at_phpstan_level_max"/> (#814). The entity
    /// here is retained only to keep this test on the arithmetic path. Skipped (not failed) only when no
    /// <c>phpstan</c> is present locally; CI runs it for real.
    /// </para>
    /// </summary>
    [Fact]
    public void Guarded_optional_Decimal_arithmetic_typechecks_at_phpstan_level_max()
    {
        const string src =
            "context Shop {\n" +
            "  entity Account identified by AccountId {\n" +
            "    base: Decimal?\n" +
            "    total: Decimal? = if base.isPresent then base + base else base\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #814 acceptance: a <c>value</c> with a nullable <em>object-typed</em> member — a
    /// <c>Decimal?</c> or a value-object-typed optional — emits a structural <c>equals()</c> that must
    /// type-check under <c>phpstan --level max</c>. An object-typed member compares via its own
    /// <c>equals()</c> (#686), so a <em>nullable</em> one would, unguarded, call
    /// <c>$this-&gt;low-&gt;equals(...)</c> on <c>Decimal|null</c> — <c>method.nonObject</c> at phpstan-max
    /// and a <c>TypeError</c> at runtime when the member is actually <c>null</c>.
    /// <para>
    /// The guard that makes this clean shipped with #686 (PR #802): the structural branch wraps a
    /// nullable member in a null-first ternary
    /// (<c>$this-&gt;m === null ? $other-&gt;m === null : ($other-&gt;m !== null &amp;&amp; $this-&gt;m-&gt;equals($other-&gt;m))</c>)
    /// — both-null equal, one-null unequal, both-present structural. This fixture is the regression lock
    /// that was missing: it lets a <c>Decimal?</c> member live on a <c>value</c> rather than forcing the
    /// entity workaround #799 used (see <see cref="Guarded_optional_Decimal_arithmetic_typechecks_at_phpstan_level_max"/>).
    /// It covers both object-typed nullable kinds at once — the scalar <c>Decimal?</c> and a value-object
    /// optional (<c>Money?</c>) — since both route through the same structural-nullable branch. Skipped
    /// (not failed) only when no <c>phpstan</c> is present locally; CI installs the toolchain and runs it
    /// for real.
    /// </para>
    /// </summary>
    [Fact]
    public void Value_object_nullable_member_equals_typechecks_at_phpstan_level_max()
    {
        const string src =
            "context Catalog {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "    invariant amount >= 0 \"an amount cannot be negative\"\n" +
            "  }\n" +
            "  value PriceRange {\n" +
            "    low:  Decimal?\n" +   // the issue's exact repro: a nullable scalar-runtime object member
            "    high: Decimal\n" +
            "    cap:  Money?\n" +     // a value-object-typed optional — same structural-nullable branch
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1377 acceptance: an entity's generated <c>equals()</c> must compare its <c>id</c> member
    /// by <em>value</em> — via the branded id value object's own <c>equals()</c> — not by PHP's
    /// <c>===</c> object-reference identity. Two <c>OrderId</c> instances wrapping the same underlying
    /// value are the same identity even when they are two separate PHP objects (exactly what a
    /// repository rehydrating an entity from a persisted id on two separate loads produces); <c>===</c>
    /// on two PHP objects is reference identity and would wrongly report them as different entities.
    /// Matches the TypeScript (<c>this.id.equals(other.id)</c>) and Python
    /// (<c>self.id == other.id</c>, structural via the frozen dataclass) backends, and mirrors #686's
    /// fix for nested value-object fields inside a value object's own <c>equals()</c>
    /// (<c>PhpEmitter.ValueObjects.cs</c>'s <c>WriteEquals</c>) — that fix never propagated to the
    /// entity-equals path. Always-on guard (no phpstan toolchain needed): asserts the emitted body calls
    /// <c>$this-&gt;id-&gt;equals($other-&gt;id)</c> and never reference-compares the id with <c>===</c>.
    /// </summary>
    [Fact]
    public void Entity_equals_compares_id_by_value_not_by_reference()
    {
        const string src =
            "context Ordering {\n" +
            "  aggregate Sales root Order {\n" +
            "    entity Order identified by OrderId {\n" +
            "      status: String = \"Draft\"\n" +
            "    }\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var orderPhp = result.Files.Single(f => f.RelativePath.EndsWith("Order.php", StringComparison.Ordinal)).Contents;
        orderPhp.ShouldContain("$this->id->equals($other->id)");
        orderPhp.ShouldNotContain("$this->id === $other->id");

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #813 acceptance (guarded-optional face — the #787 deferred half): a guard-narrowed
    /// optional value-object operand in arithmetic — <c>if base.isPresent then base + base else base</c>
    /// on a <c>Money?</c> member — must type-check under <c>phpstan --level max</c>. Narrowing in Koine
    /// is validator-only, so the operand still infers as <c>Money?</c> and
    /// <see cref="PhpExpressionTranslator"/>'s value-object arithmetic path (gated on the
    /// non-optional <c>IsArithmeticValueObject</c>) skipped it, falling back to the native <c>+</c> —
    /// invalid PHP on a class operand (<c>binaryOp.invalid</c>). The fix admits a guard-narrowed optional
    /// value-object operand to the method path and coalesces it to a non-null receiver/argument (mirror
    /// of the <c>Decimal</c> wrapper pattern in PR #799), so the <c>add()</c> site never sees
    /// <c>Money|null</c>. The fixture is an <b>entity</b> (its <c>equals()</c> compares its <c>id</c>
    /// alone) to isolate the guarded-optional arithmetic from the independent nullable-member structural
    /// <c>equals()</c> gap — identical reasoning to
    /// <see cref="Guarded_optional_Decimal_arithmetic_typechecks_at_phpstan_level_max"/>. Skipped (not
    /// failed) only when no <c>phpstan</c> is present locally; CI runs it for real.
    /// </summary>
    [Fact]
    public void Guarded_optional_value_object_arithmetic_typechecks_at_phpstan_level_max()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "  }\n" +
            "  entity Account identified by AccountId {\n" +
            "    base: Money?\n" +
            "    total: Money? = if base.isPresent then base + base else base\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #813 regression: an <b>unguarded</b> optional value-object operand in arithmetic —
    /// <c>total: Money? = base + base</c> with no <c>isPresent</c> guard — must stay a compile error.
    /// The guarded-optional fix relaxes only the PHP <em>emission/routing</em>; it must not weaken the
    /// validator, which still rejects dereferencing a possibly-absent optional in arithmetic (the same
    /// null-safety check that guards the <c>Decimal?</c> case). Guards the routing relaxation against
    /// silently accepting genuinely-nullable arithmetic.
    /// </summary>
    [Fact]
    public void Unguarded_optional_value_object_arithmetic_is_a_compile_error()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "  }\n" +
            "  entity Account identified by AccountId {\n" +
            "    base: Money?\n" +
            "    total: Money? = base + base\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());

        result.Success.ShouldBeFalse();
    }

    /// <summary>
    /// Issue #786 acceptance (the #778 follow-up for mixed operands): a
    /// <c>String + &lt;stringable-non-String&gt;</c> concatenation — and its reverse order — must
    /// type-check under <c>phpstan --level max</c> and be runtime-correct. PR #778 (#717, Bug 3)
    /// diverted only the <c>String + String</c> case to PHP's <c>.</c> operator and deliberately left
    /// the mixed case (e.g. <c>label: String = "Order #" + number</c>, where <c>number</c> is an
    /// <c>Int</c>) on numeric <c>+</c>, which phpstan rejects (<c>binaryOp.invalid</c>, "Binary
    /// operation + between string and int results in an error") and which throws a <c>TypeError</c> at
    /// runtime. The fix routes <c>String + Int</c> (in either operand order) to <c>.</c> too — PHP's
    /// <c>.</c> coerces an <c>int</c> on either side — while never routing a non-stringable operand
    /// (enum / value object / branded Id) to <c>.</c>. Skipped (not failed) only when no <c>phpstan</c>
    /// is present locally; CI installs the toolchain and runs it for real.
    /// </summary>
    [Fact]
    public void String_plus_non_string_concatenation_typechecks_at_phpstan_level_max()
    {
        const string src =
            "context Shop {\n" +
            "  value Ticket {\n" +
            "    number: Int\n" +
            // mixed String + Int (Int on the right)
            "    label: String = \"Order #\" + number\n" +
            // mixed Int + String (Int on the left) — exercises both operand orders
            "    caption: String = number + \" items\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #805 acceptance: a <b>chained</b> mixed concatenation whose chain is led by a
    /// <em>non-String</em> operand — <c>display: String = hours + ":" + minutes</c>, with
    /// <c>hours</c>/<c>minutes</c> both <c>Int</c> — must type-check under <c>phpstan --level max</c>.
    /// PR #800 (#786) routed a single <c>String + &lt;stringable-non-String&gt;</c> join to PHP's
    /// <c>.</c> operator in either order, so a String-led chain concatenates correctly end-to-end. But
    /// for the left-associative <c>(hours + ":") + minutes</c>, <see cref="Koine.Compiler.Ast.TypeResolver"/>
    /// inferred the inner <c>Int + String</c> as <c>Int</c> (its <c>+</c> fallback was left-biased), so the
    /// outer <c>(…) + minutes</c> looked like <c>Int + Int</c> and stayed on numeric <c>+</c> —
    /// <c>(($this-&gt;hours . ':') + $this-&gt;minutes)</c>, which phpstan rejects (<c>binaryOp.invalid</c>).
    /// The fix adds a target-agnostic "String wins" rule to <c>TypeResolver</c>: any <c>+</c> with at least
    /// one <c>String</c> operand infers <c>String</c>, so the chain carries <c>String</c> forward and every
    /// join routes to <c>.</c> — <c>(($this-&gt;hours . ':') . $this-&gt;minutes)</c>. No PHP emitter change is
    /// needed once the types are right. Skipped (not failed) only when no <c>phpstan</c> is present locally;
    /// CI installs the toolchain and runs it for real.
    /// </summary>
    [Fact]
    public void Int_led_chained_mixed_concatenation_typechecks_at_phpstan_level_max()
    {
        const string src =
            "context Scheduling {\n" +
            "  value TimeOfDay {\n" +
            "    hours: Int\n" +
            "    minutes: Int\n" +
            // Int-led chain: (hours + ":") + minutes — the inner join must carry String to the outer one.
            "    display: String = hours + \":\" + minutes\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (runs without a phpstan toolchain): the #805 regression surface is the OUTER
        // join staying on numeric `+`. Assert the emitted chain routes to PHP's `.` at both joins so the
        // target-agnostic "String wins" inference is locked everywhere, not only on a phpstan-equipped CI.
        var php = string.Join("\n", result.Files.Select(f => f.Contents));
        php.ShouldContain("($this->hours . ':') . $this->minutes");
        php.ShouldNotContain("+ $this->minutes");

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #806 acceptance: <c>String + Bool</c> (and <c>Bool + String</c>) concatenation must
    /// type-check under <c>phpstan --level max</c> and produce the canonical cross-target
    /// <c>"true"</c>/<c>"false"</c> strings. PR #800 (#786) routes <c>String + Int</c> to PHP's <c>.</c>
    /// operator but deliberately excluded <c>Bool</c> from the stringable allow-list because PHP's native
    /// bool→string coercion (<c>"1"</c>/<c>""</c>) diverges from C# (<c>"True"</c>/<c>"False"</c>) and
    /// TypeScript (<c>"true"</c>/<c>"false"</c>). The fix admits non-optional <c>Bool</c> behind an
    /// explicit <c>($expr ? 'true' : 'false')</c> ternary that yields the canonical cross-target strings
    /// and is provably <c>string</c>-typed at the <c>.</c> site. Always-on guard: asserts the emitted
    /// ternary shape regardless of the local phpstan toolchain so the lowering is locked end-to-end.
    /// </summary>
    [Fact]
    public void String_plus_bool_concatenation_typechecks_at_phpstan_level_max()
    {
        const string src =
            "context Account {\n" +
            "  value Membership {\n" +
            "    isActive: Bool\n" +
            // String-led: String + Bool
            "    label: String = \"active: \" + isActive\n" +
            // Bool-led: Bool + String
            "    caption: String = isActive + \" status\"\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard: the Bool operand must be lowered to a ternary in both operand orders,
        // so the emitted PHP is provably string-typed at the `.` site (not the raw bool, which
        // phpstan --level max rejects as `binaryOp.invalid`).
        var php = string.Join("\n", result.Files.Select(f => f.Contents));
        php.ShouldContain("($this->isActive ? 'true' : 'false')");
        php.ShouldNotContain("+ $this->isActive");
        php.ShouldNotContain("$this->isActive +");
        php.ShouldNotContain(". $this->isActive");
        php.ShouldNotContain("$this->isActive .");

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Follow-up to #825 acceptance: a <c>value-object / scalar</c> division — <c>perUnit: Money = base / 4</c>
    /// — must type-check under <c>phpstan --level max</c>. The translator lowers it to
    /// <c>$this-&gt;base-&gt;dividedBy(...)</c>, but the PHP emitter's scalar-scaling emitter
    /// (<c>WriteScalarOp</c>) emits only <c>multipliedBy</c>, so <c>dividedBy</c> is undefined and phpstan
    /// reports <c>method.notFound</c>. The fix emits a <c>dividedBy(\Koine\Runtime\Decimal $factor): self</c>
    /// method delegating to the runtime <c>Decimal::div</c>, mirroring the <c>multipliedBy</c> companion
    /// (#717) and the quantity path. Skipped (not failed) only when no <c>phpstan</c> is present locally.
    /// </summary>
    [Fact]
    public void Value_object_dividedBy_scalar_typechecks_at_phpstan_level_max()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "    invariant amount >= 0 \"an amount cannot be negative\"\n" +
            "  }\n" +
            "  value Line {\n" +
            "    base: Money\n" +
            "    scaled: Money = base * 2\n" +
            "    perUnit: Money = base / 4\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1301 acceptance: a <b>divide-only</b> non-quantity value object — divided by a scalar
    /// somewhere in the model, but never multiplied by one anywhere — must still get a
    /// <c>dividedBy(\Koine\Runtime\Decimal $factor): self</c> method. Before the fix, PHP's demand-driven
    /// scalar-scaling gate (<c>PhpEmitter.ValueObjects.cs</c>, <c>WriteScalarOp</c>'s call site) checked
    /// only <c>needs.MultiplyFactors.Count &gt; 0</c> — <c>needs.DivideFactors</c> was never independently
    /// consulted — so <c>WriteScalarOp</c> never fired at all for a divide-only VO and neither
    /// <c>multipliedBy</c> nor <c>dividedBy</c> was emitted, even though the translator still
    /// unconditionally lowers <c>vo / scalar</c> to <c>$this-&gt;dividedBy(...)</c>. Always-on guard (no
    /// phpstan toolchain needed): asserts the emitted <c>Money</c> class declares <c>dividedBy</c>.
    /// </summary>
    [Fact]
    public void Divide_only_value_object_emits_dividedBy_method()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "    invariant amount >= 0 \"an amount cannot be negative\"\n" +
            "  }\n" +
            "  value Line {\n" +
            "    base: Money\n" +
            "    perUnit: Money = base / 4\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var moneyPhp = result.Files.Single(f => f.RelativePath.EndsWith("Money.php", StringComparison.Ordinal)).Contents;
        moneyPhp.ShouldContain("public function dividedBy(\\Koine\\Runtime\\Decimal $factor): self");
    }

    /// <summary>
    /// Issue #1301, other half of the fix: a <b>multiply-only</b> non-quantity value object — multiplied
    /// by a scalar somewhere in the model, but never divided by one anywhere — must get exactly
    /// <c>multipliedBy</c>, NOT a dead, unreachable <c>dividedBy</c> alongside it. Before the fix,
    /// <c>WriteScalarOp</c> unconditionally emitted BOTH methods together once its combined gate fired on
    /// <c>MultiplyFactors</c> alone, so a multiply-only VO wastefully declared a <c>dividedBy</c> no call
    /// site ever reaches. Always-on guard (no phpstan toolchain needed).
    /// </summary>
    [Fact]
    public void Multiply_only_value_object_does_not_emit_dividedBy_method()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "    invariant amount >= 0 \"an amount cannot be negative\"\n" +
            "  }\n" +
            "  value Line {\n" +
            "    base: Money\n" +
            "    scaled: Money = base * 2\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var moneyPhp = result.Files.Single(f => f.RelativePath.EndsWith("Money.php", StringComparison.Ordinal)).Contents;
        moneyPhp.ShouldContain("public function multipliedBy(\\Koine\\Runtime\\Decimal $factor): self");
        moneyPhp.ShouldNotContain("dividedBy");
    }

    /// <summary>
    /// Issue #1301 real-toolchain regression: the issue's own minimal repro — a divide-only <c>Money</c>
    /// (<c>perUnit: Money = base / 4</c>, no <c>*</c> anywhere in the model) — must type-check under
    /// <c>phpstan analyse --level max</c>, not just pass the always-on static guard above. Before the
    /// fix, <c>phpstan</c> reported <c>Call to an undefined method …Money::dividedBy()</c> because the
    /// gate never fired at all for a divide-only value object. Skipped (not failed) only when no
    /// <c>phpstan</c> is present locally; CI installs the toolchain and runs it for real.
    /// </summary>
    [Fact]
    public void Divide_only_value_object_typechecks_at_phpstan_level_max()
    {
        const string src =
            "context Shop {\n" +
            "  value Money {\n" +
            "    amount: Decimal\n" +
            "    invariant amount >= 0 \"an amount cannot be negative\"\n" +
            "  }\n" +
            "  value Line {\n" +
            "    base: Money\n" +
            "    perUnit: Money = base / 4\n" +
            "  }\n" +
            "}\n";
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (runs without a phpstan toolchain): dividedBy must be declared on Money.
        var moneyPhp = result.Files.Single(f => f.RelativePath.EndsWith("Money.php", StringComparison.Ordinal)).Contents;
        moneyPhp.ShouldContain("public function dividedBy(\\Koine\\Runtime\\Decimal $factor): self");

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// The always-on syntax gate: a valid PHP snippet must pass <c>php -l</c>.
    /// Skipped (not failed) only when no interpreter is present; with one it MUST parse cleanly.
    /// </summary>
    [Fact]
    public void Syntax_check_parses_valid_php()
    {
        var files = new[]
        {
            new EmittedFile("syntax.php",
                "<?php\n" +
                "declare(strict_types=1);\n" +
                "final class Money {\n" +
                "    public function __construct(\n" +
                "        public readonly int $amount,\n" +
                "        public readonly string $currency,\n" +
                "    ) {}\n" +
                "}\n"),
        };

        var r = TestSupport.SyntaxCheckPhp(files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoInterpreterNotice);

        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Issue #1587 (PHP twin of #1558's TypeScript fix): bare <c>Int / Int</c> division in an ordinary
    /// derived member — no value object scalar method involved, just a plain binary expression — must
    /// truncate toward zero, matching the value-object scalar-divide rule #938 already established. Before
    /// the fix, <c>TryWriteValueBinary</c> declines (neither operand is Decimal or a Koine value object)
    /// and the plain-numeric fallback renders a bare PHP <c>/</c>; because PHP's <c>/</c> promotes to
    /// <c>float</c> on any inexact division and the emitted method is declared to return <c>int</c> under
    /// <c>declare(strict_types=1)</c>, this is a hard runtime <c>TypeError</c> — worse than TypeScript's
    /// silent fraction. A phpstan-only check cannot see this (the static return type is nominally
    /// <c>int</c>); only executing the emitted PHP proves it. Skipped (not failed) when no <c>php</c>
    /// interpreter is present locally; CI runs it for real.
    /// </summary>
    [Fact]
    public void Int_field_derived_division_truncates_toward_zero_at_runtime()
    {
        const string src =
            """
            context Shop {
              value Order {
                qty:  Int
                half: Int = qty / 2
              }
            }
            """;
        var result = new KoineCompiler().Compile(new[] { new SourceFile("shop.koi", src) }, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string driver = """
            <?php
            declare(strict_types=1);
            require __DIR__ . '/src/Shop/ValueObjects/Order.php';

            $positive = new Koine\Shop\ValueObjects\Order(7);
            if ($positive->half() !== 3) {
                fwrite(STDERR, "positive half expected 3, got " . var_export($positive->half(), true) . "\n");
                exit(1);
            }

            $negative = new Koine\Shop\ValueObjects\Order(-7);
            if ($negative->half() !== -3) {
                fwrite(STDERR, "negative half expected -3, got " . var_export($negative->half(), true) . "\n");
                exit(1);
            }
            """;

        TestSupport.PhpCheck run = TestSupport.RunPhp(result.Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoInterpreterNotice);

        run.Ok.ShouldBeTrue(
            "Int/Int derived-member division should truncate toward zero (7/2==3, -7/2==-3), not throw:\n"
            + string.Join("\n", run.Errors));
    }

    /// <summary>
    /// Issue #1598: the optional twin of #1587. A <b>guard-narrowed</b> <c>Int?</c> division — <c>qty / 2
    /// when qty.isPresent</c> — still infers as optional <c>Int?</c> at the binary-expression call site
    /// (guard narrowing is validator-only and never reaches <see cref="TypeResolver"/>), so before the fix
    /// <c>IsIntDivision</c>'s <c>IsOptional: false</c> gate excluded it and the plain-numeric fallback
    /// rendered a bare PHP <c>/</c> — the exact runtime <c>TypeError</c> #1587 fixed for the non-optional
    /// case, reachable again through the guarded path because the emitted member is still declared to
    /// return <c>?int</c> under <c>declare(strict_types=1)</c>. Skipped (not failed) when no <c>php</c>
    /// interpreter is present locally; CI runs it for real.
    /// </summary>
    [Fact]
    public void Guarded_optional_int_division_truncates_toward_zero_at_runtime()
    {
        const string src =
            """
            context Shop {
              value Order {
                qty:  Int?
                half: Int? = qty / 2 when qty.isPresent
              }
            }
            """;
        var result = new KoineCompiler().Compile(new[] { new SourceFile("shop.koi", src) }, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string driver = """
            <?php
            declare(strict_types=1);
            require __DIR__ . '/src/Shop/ValueObjects/Order.php';

            $positive = new Koine\Shop\ValueObjects\Order(7);
            if ($positive->half() !== 3) {
                fwrite(STDERR, "positive half expected 3, got " . var_export($positive->half(), true) . "\n");
                exit(1);
            }

            $negative = new Koine\Shop\ValueObjects\Order(-7);
            if ($negative->half() !== -3) {
                fwrite(STDERR, "negative half expected -3, got " . var_export($negative->half(), true) . "\n");
                exit(1);
            }
            """;

        TestSupport.PhpCheck run = TestSupport.RunPhp(result.Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoInterpreterNotice);

        run.Ok.ShouldBeTrue(
            "Guard-narrowed Int?/Int division should truncate toward zero (7/2==3, -7/2==-3), not throw:\n"
            + string.Join("\n", run.Errors));
    }

    /// <summary>
    /// Issue #1620: <c>ModelIndex.Classify</c> is context-blind — its flat, last-write-wins
    /// <c>_byName</c> index can answer for the WRONG context's same-named declaration (R13.2 legally
    /// lets two contexts each declare their own <c>Status</c>). Here <c>Shipping</c>'s <c>value Status</c>
    /// is registered after <c>Billing</c>'s <c>enum Status</c>, so a context-blind
    /// <c>Classify("Status")</c> answers <c>Value</c> for <c>Billing.Invoice</c>'s own <c>status</c>/
    /// <c>archivedStatus</c> members, and <see cref="PhpExpressionTranslator"/>'s
    /// <c>IsArithmeticValueObject</c>/<c>IsArithmeticValueObjectOperand</c> checks (which decide whether
    /// <c>==</c> between two Status-typed members routes to a value object's structural
    /// <c>-&gt;equals()</c> or PHP's <c>===</c>) wrongly pick the value-object path for an enum. Before
    /// the fix this emits <c>$this-&gt;status-&gt;equals($this-&gt;archivedStatus)</c> — a call to
    /// <c>equals()</c>, a method a PHP backed enum does not have — a runtime fatal <c>phpstan</c>/
    /// <c>php -l</c> alone cannot see (the emitted code is syntactically valid PHP); only executing it
    /// proves the bug.
    /// <para>
    /// Deliberately compares two MEMBERS (not a bare enum literal like <c>status == Open</c>): a bare
    /// enum-member reference resolves via <see cref="Koine.Compiler.Ast.ModelIndex.EnumsDeclaring"/>,
    /// which itself walks <see cref="Koine.Compiler.Ast.ModelIndex.AllTypes"/> — the SAME flat,
    /// last-write-wins <c>_byName</c> map, so a same-named-type collision silently drops the
    /// LOSING context's enum from that index entirely. That gap (and the sibling one in
    /// <see cref="Koine.Compiler.Ast.TypeResolver.IsValueLike"/>/<c>IsUserType</c>, used by this same
    /// value object's <c>equals()</c> method) is a separate, deeper context-blindness in the shared
    /// <c>Ast/</c> layer — out of scope for this issue's PHP-emitter-only call-site migration — so this
    /// fixture avoids it to isolate exactly the 13 call sites this issue migrates.
    /// </para>
    /// </summary>
    [Fact]
    public void Same_named_type_across_two_contexts_resolves_the_correct_context_for_an_equality_comparison()
    {
        const string src =
            """
            context Billing {
              enum Status { Open Closed }
              value Invoice {
                status: Status
                archivedStatus: Status
                sameStatus: Bool = status == archivedStatus
              }
            }
            context Shipping {
              value Status { code: Int }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string driver = """
            <?php
            declare(strict_types=1);
            require __DIR__ . '/src/Billing/Enums/Status.php';
            require __DIR__ . '/src/Billing/ValueObjects/Invoice.php';

            $same = new Koine\Billing\ValueObjects\Invoice(Koine\Billing\Enums\Status::OPEN, Koine\Billing\Enums\Status::OPEN);
            if ($same->sameStatus() !== true) {
                fwrite(STDERR, "expected sameStatus() true for two Status::OPEN, got " . var_export($same->sameStatus(), true) . "\n");
                exit(1);
            }

            $different = new Koine\Billing\ValueObjects\Invoice(Koine\Billing\Enums\Status::OPEN, Koine\Billing\Enums\Status::CLOSED);
            if ($different->sameStatus() !== false) {
                fwrite(STDERR, "expected sameStatus() false for Status::OPEN vs Status::CLOSED, got " . var_export($different->sameStatus(), true) . "\n");
                exit(1);
            }
            """;

        TestSupport.PhpCheck run = TestSupport.RunPhp(result.Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoInterpreterNotice);

        run.Ok.ShouldBeTrue(
            "A same-named Status in another context must not make Billing.Invoice's own Status "
            + "misclassify as a value object (a fatal call to the undefined Status::equals()):\n"
            + string.Join("\n", run.Errors));
    }

    /// <summary>
    /// Issue #1633: the sibling gap the previous test's doc comment flags as out of scope for #1620 —
    /// <see cref="Koine.Compiler.Ast.TypeResolver.IsValueLike"/>/<c>IsUserType</c>, used by
    /// <c>PhpEmitter.ValueObjects.cs</c>'s <c>WriteEquals</c> to decide whether a field compares via
    /// PHP <c>===</c> or a structural <c>-&gt;equals()</c> call. #1641 made <c>IsValueLike</c>/
    /// <c>IsUserType</c> themselves context-aware (routing through the resolver's own <c>Context</c>),
    /// but <c>WriteEquals</c>'s supporting <c>resolver</c> was constructed with no context at all
    /// (<c>new TypeResolver(emit.Index)</c>), so #1641 alone was a no-op for this call site:
    /// <c>ModelIndex.Classify(null, "Status")</c> still falls through to the context-blind global
    /// answer, and <c>Shipping</c>'s unrelated <c>value Status</c> (registered after <c>Billing</c>'s
    /// own <c>enum Status</c>) still wins. Before the fix, calling the generated
    /// <c>Invoice::equals()</c> itself (not just a derived member built from <c>==</c>, which
    /// <see cref="PhpExpressionTranslator"/> already resolves correctly since #1620) fatals on a call
    /// to the undefined <c>Status::equals()</c> — a PHP backed enum has no such method. Only executing
    /// the emitted PHP proves this; skipped (not failed) when no <c>php</c> interpreter is present
    /// locally, CI runs it for real.
    /// </summary>
    [Fact]
    public void Same_named_type_across_two_contexts_resolves_the_correct_context_for_structural_equals()
    {
        const string src =
            """
            context Billing {
              enum Status { Open Closed }
              value Invoice {
                status: Status
                archivedStatus: Status
              }
            }
            context Shipping {
              value Status { code: Int }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string driver = """
            <?php
            declare(strict_types=1);
            require __DIR__ . '/src/Billing/Enums/Status.php';
            require __DIR__ . '/src/Billing/ValueObjects/Invoice.php';

            $a = new Koine\Billing\ValueObjects\Invoice(Koine\Billing\Enums\Status::OPEN, Koine\Billing\Enums\Status::OPEN);
            $b = new Koine\Billing\ValueObjects\Invoice(Koine\Billing\Enums\Status::OPEN, Koine\Billing\Enums\Status::OPEN);
            if ($a->equals($b) !== true) {
                fwrite(STDERR, "expected equals() true for two identical Invoices, got " . var_export($a->equals($b), true) . "\n");
                exit(1);
            }

            $c = new Koine\Billing\ValueObjects\Invoice(Koine\Billing\Enums\Status::OPEN, Koine\Billing\Enums\Status::CLOSED);
            if ($a->equals($c) !== false) {
                fwrite(STDERR, "expected equals() false when archivedStatus differs, got " . var_export($a->equals($c), true) . "\n");
                exit(1);
            }
            """;

        TestSupport.PhpCheck run = TestSupport.RunPhp(result.Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoInterpreterNotice);

        run.Ok.ShouldBeTrue(
            "A same-named Status in another context must not make Billing.Invoice's generated equals() "
            + "misclassify its own enum-typed members as value-like (a fatal call to the undefined "
            + "Status::equals()):\n"
            + string.Join("\n", run.Errors));
    }

    /// <summary>
    /// Issue #1638: <c>PhpTypeMapper</c> is constructed ONCE per compile and reused across every
    /// context, so it carries no ambient context of its own — only the <c>TypeRef.Qualifier</c>,
    /// which the parser leaves <c>null</c> for the common, BARE (unqualified) same-context
    /// reference. Here <c>Billing</c> (declared FIRST) owns an ENUM named <c>Status</c>; a
    /// differently-KINDED sibling <c>Status</c> (a VALUE OBJECT) is declared in <c>Shipping</c>
    /// AFTER it, so the flat index's last-write-wins registration resolves a context-blind
    /// <c>Classify("Status")</c> to Shipping's value object, not Billing's own enum — exactly the
    /// TypeScript regression pinned by
    /// <c>TypeScriptConformanceTests.Bare_unqualified_member_field_resolves_the_correct_context_for_a_same_named_sibling_type</c>.
    /// <para>
    /// Unlike TypeScript — whose enum/non-enum branches emit visibly different strings (a bare
    /// <c>Status</c> value vs. a <c>StatusMember</c> type), so the misclassification breaks
    /// <c>tsc --strict</c> — PHP's <c>PhpTypeMapper.MapBase</c> enum/non-enum branches both return
    /// the identical <c>PhpNaming.ClassName(type.Name)</c> string (a PHP backed enum's own class name
    /// IS the type-hint, exactly like a value object's), and <c>IsEnum</c> itself has no emitter
    /// caller today. So this full-pipeline construct does NOT actually regress before the fix —
    /// phpstan already accepts the field as-is either way, and the type-catalog import resolver (a
    /// separate mechanism from <c>PhpTypeMapper.Classify</c> — see <c>PhpEmitter.Support.cs</c>'s
    /// <c>CollectUses</c>/<c>BuildTypeCatalog</c>) already resolves <c>Invoice.status</c>'s
    /// <c>use Koine\Billing\Enums\Status;</c> import correctly regardless. This test therefore pins
    /// the CORRECT, already-passing behavior (not a fail-before/pass-after reproduction); the actual
    /// observable gap this task closes lives one layer down, in
    /// <c>PhpTypeMapperTests.IsEnum_resolves_bare_reference_against_declaring_context_not_flat_last_writer</c>,
    /// which fails before the fix and passes after (verified directly against
    /// <see cref="PhpTypeMapper.IsEnum"/>). Threading <c>context</c> through
    /// <c>Map</c>/<c>MapBase</c>/<c>DocType</c>/<c>IsEnum</c> here is still the right fix: it keeps
    /// PHP's API consistent with the TS/Rust/Python mappers and protects <c>IsEnum</c> for any
    /// future caller.
    /// </para>
    /// </summary>
    [Fact]
    public void Bare_unqualified_member_field_resolves_the_correct_context_for_a_same_named_sibling_type()
    {
        const string src =
            """
            context Billing {
              enum Status {
                Open
                Closed
              }
              value Invoice {
                status: Status
              }
            }

            context Shipping {
              value Status {
                code: Int
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath == "src/Billing/ValueObjects/Invoice.php").Contents;
        invoice.ShouldContain("use Koine\\Billing\\Enums\\Status;");
        invoice.ShouldContain("public readonly Status $status");

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);

        r.Ok.ShouldBeTrue(
            "a bare, unqualified reference to Billing's OWN enum Status must not misclassify against "
            + "Shipping's differently-kinded, same-named sibling Status:\n" + string.Join("\n", r.Errors));
    }

    /// <summary>
    /// The <c>readmodel</c> fixture shared by
    /// <see cref="Read_model_direct_field_import_resolves_against_the_source_s_own_context"/> and
    /// <see cref="Read_model_direct_field_binds_the_source_s_own_type_at_runtime"/> (issue #1701):
    /// <c>Billing</c>'s <c>ItemSummary</c> projects <c>Ordering.Item</c>'s <c>status</c> (an
    /// <c>Ordering</c>-owned enum) while <c>Billing</c> separately declares its own, differently-kinded,
    /// same-named <c>Status</c> value object.
    /// </summary>
    private const string ReadModelCrossContextImportFixture = """
        context Billing {
          value Status {
            code: String
          }

          import Ordering.{ Item }

          readmodel ItemSummary from Item {
            status
          }
        }

        context Ordering {
          enum Status {
            Pending
            Shipped
            Delivered
          }

          value Item {
            status: Status = Pending
          }
        }
        """;

    /// <summary>
    /// Issue #1701 — a read model's DIRECT-field <c>use</c> import is a SEPARATE code path
    /// (<c>PhpEmitter.Support.cs</c>'s <c>CollectUses</c>/<c>Assemble</c>) from the
    /// <c>PhpTypeMapper.Map</c>/<c>Classify</c> calls #1638 already made context-aware. Before this
    /// fix, <c>EmitReadModel</c> called <c>Assemble</c> with no per-symbol hint, so a direct field's
    /// type always resolved its import against the read model's OWN declaring context, not the
    /// source member's, silently binding the unrelated local class. Skipped (not failed) when no
    /// <c>phpstan</c> toolchain is present locally; CI runs it for real.
    /// </summary>
    [Fact]
    public void Read_model_direct_field_import_resolves_against_the_source_s_own_context()
    {
        var result = new KoineCompiler().Compile(ReadModelCrossContextImportFixture, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var summary = result.Files.Single(f => f.RelativePath == "src/Billing/ReadModels/ItemSummary.php").Contents;
        summary.ShouldContain("use Koine\\Ordering\\Enums\\Status;");
        summary.ShouldNotContain("use Koine\\Billing\\ValueObjects\\Status;");

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(
            "ItemSummary's direct 'status' field must import Ordering's own Status enum, not Billing's "
            + "differently-kinded, same-named sibling value object:\n" + string.Join("\n", r.Errors));
    }

    /// <summary>
    /// The runtime twin of <see cref="Read_model_direct_field_import_resolves_against_the_source_s_own_context"/>
    /// (issue #1701): non-observable via <c>phpstan</c>/<c>php -l</c> alone today (PHP's enum/non-enum
    /// <c>Map</c> branches render the identical class-name string, per the earlier same-named-sibling
    /// test's comment), but a REAL bug — the wrong import means the promoted constructor parameter ends
    /// up type-hinted against Billing's own <c>Status</c> while the value actually passed is an
    /// <c>Ordering\Enums\Status</c> case, a hard runtime <c>TypeError</c> under
    /// <c>declare(strict_types=1)</c>. Only executing the emitted PHP proves it; skipped (not failed)
    /// when no <c>php</c> interpreter is present locally, CI runs it for real.
    /// </summary>
    [Fact]
    public void Read_model_direct_field_binds_the_source_s_own_type_at_runtime()
    {
        var result = new KoineCompiler().Compile(ReadModelCrossContextImportFixture, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string driver = """
            <?php
            declare(strict_types=1);
            require __DIR__ . '/src/Ordering/Enums/Status.php';
            require __DIR__ . '/src/Ordering/ValueObjects/Item.php';
            require __DIR__ . '/src/Billing/ValueObjects/Status.php';
            require __DIR__ . '/src/Billing/ReadModels/ItemSummary.php';

            $item = new Koine\Ordering\ValueObjects\Item(Koine\Ordering\Enums\Status::SHIPPED);
            $summary = Koine\Billing\ReadModels\toItemSummary($item);
            if ($summary->status !== Koine\Ordering\Enums\Status::SHIPPED) {
                fwrite(STDERR, "expected Ordering's own Status::SHIPPED, got " . var_export($summary->status, true) . "\n");
                exit(1);
            }
            """;

        TestSupport.PhpCheck run = TestSupport.RunPhp(result.Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoInterpreterNotice);
        run.Ok.ShouldBeTrue(
            "Projecting Item to ItemSummary must bind Ordering's own Status enum (not Billing's wrongly "
            + "imported same-named sibling value object) at runtime:\n" + string.Join("\n", run.Errors));
    }

    /// <summary>
    /// Issue #1701 Task 3 — a narrower sibling gap in the same area as the two tests above:
    /// <c>WriteMethodDoc</c>/<c>docParams</c> (the phpstan <c>@param</c>/<c>@return</c> PHPDoc
    /// refiner) passed the read model's own context UNIFORMLY to <c>DocType</c> for every field,
    /// including a direct one whose source lives in a foreign context. Here <c>Billing</c>'s
    /// <c>ItemSummary</c> directly projects <c>Ordering.Item</c>'s <c>statuses: List&lt;Status&gt;</c>
    /// (an <c>Ordering</c>-owned enum), while <c>Billing</c> separately declares its own,
    /// differently-kinded, same-named <c>Status</c> value object — exactly the collection-nested case
    /// <c>DocType</c> recurses into (a non-collection field's <c>DocType</c> call is null and skipped,
    /// per <see cref="PhpTypeMapper.DocType"/>'s doc comment).
    /// <para>
    /// Like the sibling same-named-sibling test above, this does NOT actually regress before the fix:
    /// <c>PhpTypeMapper.MapBase</c>'s enum/non-enum branches render the identical
    /// <c>PhpNaming.ClassName</c> string regardless of which context <c>Classify</c> resolves against,
    /// so <c>list&lt;Status&gt;</c> renders correctly either way today. This test pins that CORRECT
    /// behavior and guards it: threading the field's own resolved context through
    /// <c>WriteMethodDoc</c>'s per-parameter overload keeps this call site consistent with every other
    /// context-aware call site in the file (#1638) and protects it the moment <c>Map</c>/<c>DocType</c>
    /// ever gains a visible enum/non-enum divergence (the <c>IsEnum</c> gap the sibling test's own
    /// comment flags as the actually-observable layer, one level down in
    /// <c>PhpTypeMapperTests.IsEnum_resolves_bare_reference_against_declaring_context_not_flat_last_writer</c>).
    /// </para>
    /// </summary>
    [Fact]
    public void Read_model_direct_collection_field_doc_type_resolves_against_the_source_s_own_context()
    {
        const string src =
            """
            context Billing {
              value Status {
                code: String
              }

              import Ordering.{ Item }

              readmodel ItemSummary from Item {
                statuses
              }
            }

            context Ordering {
              enum Status {
                Pending
                Shipped
                Delivered
              }

              value Item {
                statuses: List<Status>
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var summary = result.Files.Single(f => f.RelativePath == "src/Billing/ReadModels/ItemSummary.php").Contents;
        summary.ShouldContain("@param list<Status> $statuses");

        var r = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(
            "ItemSummary's direct 'statuses' collection field must refine its phpstan doc tag against "
            + "Ordering's own Status enum, not Billing's differently-kinded, same-named sibling value "
            + "object:\n" + string.Join("\n", r.Errors));
    }

    /// <summary>
    /// Code-review finding on issue #1701's own PR: <c>CollectImportHints</c>'s <c>default</c> case
    /// recorded <c>symbolContext[name] = context</c> (the SOURCE type's resolved OWNER context)
    /// unconditionally — every other resolution call site in this emitter uses the
    /// <c>type.Qualifier ?? context</c> idiom instead, since a field's own declared type can carry an
    /// EXPLICIT <c>Context.Type</c> qualifier (R13.2) that wins over the ambient/owner context. Here
    /// <c>Ordering.Item</c>'s <c>status</c> field is declared <c>Shipping.Status</c> — an EXPLICIT
    /// qualifier to a THIRD context — while <c>Ordering</c> separately declares its own, unrelated
    /// <c>Status</c> enum (the type <c>ResolveOwner(rm.SourceType, ...)</c> would resolve to as
    /// <c>Item</c>'s owning context). Before the fix, the import hint ignored the qualifier and bound
    /// <c>Ordering</c>'s own <c>Status</c> instead of the field's actually-declared <c>Shipping.Status</c>.
    /// <para>
    /// Deliberately asserts only the emitted <c>use</c> line, not a full <c>phpstan</c> pass: this
    /// fixture's SOURCE field (<c>Item.status: Shipping.Status</c>) trips a separate, pre-existing,
    /// out-of-scope gap in <c>Item.php</c>'s OWN field emission (tracked as #1712) — a value
    /// object's own qualified-field import ignores its qualifier the same way this call site used to,
    /// but that call site is untouched by this PR. Gating on full <c>phpstan</c> here would make this
    /// test red for a DIFFERENT bug than the one it verifies.
    /// </para>
    /// </summary>
    [Fact]
    public void Read_model_direct_field_import_honors_an_explicit_qualifier_over_the_source_s_owning_context()
    {
        const string src =
            """
            context Billing {
              value Status {
                code: String
              }

              import Ordering.{ Item }

              readmodel ItemSummary from Item {
                status
              }
            }

            context Ordering {
              enum Status {
                Alpha
                Beta
                Gamma
              }

              value Item {
                status: Shipping.Status
              }
            }

            context Shipping {
              enum Status {
                Active
                Inactive
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var summary = result.Files.Single(f => f.RelativePath == "src/Billing/ReadModels/ItemSummary.php").Contents;
        summary.ShouldContain("use Koine\\Shipping\\Enums\\Status;");
        summary.ShouldNotContain("use Koine\\Ordering\\Enums\\Status;");
        summary.ShouldNotContain("use Koine\\Billing\\ValueObjects\\Status;");
    }

    /// <summary>
    /// Issue #1712 — the sibling gap the previous test's own comment flags as out-of-scope there: a
    /// value object's/entity's OWN field import ignores an EXPLICIT cross-context qualifier
    /// (R13.2's <c>Context.Type</c> syntax). <c>EmitValueObject</c>/<c>WriteConstructor</c> never
    /// built a <c>symbolContext</c> hint at all (unlike #1701's now-fixed read-model path), so
    /// <c>Assemble</c>/<c>CollectUses</c> always fell back to the declaring VO's own context. Here
    /// <c>Ordering.Item</c>'s <c>status</c> field is declared <c>Shipping.Status</c> — an EXPLICIT
    /// qualifier to a THIRD context — while <c>Ordering</c> separately declares its own, unrelated
    /// <c>Status</c> enum (the type <c>Item</c>'s own context would resolve to without a hint).
    /// Before the fix, <c>Item.php</c> imported <c>Ordering</c>'s own <c>Status</c> instead of the
    /// field's actually-declared <c>Shipping.Status</c>.
    /// </summary>
    [Fact]
    public void Value_object_own_field_import_honors_an_explicit_qualifier_over_the_owning_context()
    {
        const string src =
            """
            context Ordering {
              enum Status {
                Alpha
                Beta
                Gamma
              }

              value Item {
                status: Shipping.Status
              }
            }

            context Shipping {
              enum Status {
                Active
                Inactive
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var item = result.Files.Single(f => f.RelativePath == "src/Ordering/ValueObjects/Item.php").Contents;
        item.ShouldContain("use Koine\\Shipping\\Enums\\Status;");
        item.ShouldNotContain("use Koine\\Ordering\\Enums\\Status;");
    }

    /// <summary>
    /// The runtime twin of <see cref="Value_object_own_field_import_honors_an_explicit_qualifier_over_the_owning_context"/>:
    /// non-observable via <c>phpstan</c>/<c>php -l</c> alone (PHP's enum/non-enum <c>Map</c> branches
    /// render the identical class-name string regardless of which context resolves), but a REAL bug —
    /// the wrong import means the promoted constructor parameter ends up type-hinted against
    /// <c>Ordering</c>'s own <c>Status</c> while the value actually passed is a
    /// <c>Shipping\Enums\Status</c> case, a hard runtime <c>TypeError</c> under
    /// <c>declare(strict_types=1)</c>. Only executing the emitted PHP proves it; skipped (not failed)
    /// when no <c>php</c> interpreter is present locally, CI runs it for real.
    /// </summary>
    [Fact]
    public void Value_object_own_field_binds_the_qualified_type_at_runtime()
    {
        const string src =
            """
            context Ordering {
              enum Status {
                Alpha
                Beta
                Gamma
              }

              value Item {
                status: Shipping.Status
              }
            }

            context Shipping {
              enum Status {
                Active
                Inactive
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string driver = """
            <?php
            declare(strict_types=1);
            require __DIR__ . '/src/Shipping/Enums/Status.php';
            require __DIR__ . '/src/Ordering/Enums/Status.php';
            require __DIR__ . '/src/Ordering/ValueObjects/Item.php';

            $item = new Koine\Ordering\ValueObjects\Item(Koine\Shipping\Enums\Status::ACTIVE);
            if ($item->status !== Koine\Shipping\Enums\Status::ACTIVE) {
                fwrite(STDERR, "expected Shipping's own Status::ACTIVE, got " . var_export($item->status, true) . "\n");
                exit(1);
            }
            """;

        TestSupport.PhpCheck run = TestSupport.RunPhp(result.Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoInterpreterNotice);
        run.Ok.ShouldBeTrue(
            "Item's own 'status' field must bind Shipping's own Status enum (not Ordering's wrongly "
            + "imported, differently-cased same-named sibling enum) at runtime:\n" + string.Join("\n", run.Errors));
    }

    /// <summary>
    /// The entity-emission counterpart of
    /// <see cref="Value_object_own_field_import_honors_an_explicit_qualifier_over_the_owning_context"/>
    /// (issue #1712): <c>EmitEntityClass</c> shares the exact same qualifier-blind
    /// <c>Assemble</c>/<c>CollectUses</c> gap as <c>EmitValueObject</c> did.
    /// </summary>
    [Fact]
    public void Entity_own_field_import_honors_an_explicit_qualifier_over_the_owning_context()
    {
        const string src =
            """
            context Ordering {
              enum Status {
                Alpha
                Beta
                Gamma
              }

              aggregate Sales root Order {
                entity Order identified by OrderId {
                  status: Shipping.Status
                }
              }
            }

            context Shipping {
              enum Status {
                Active
                Inactive
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var order = result.Files.Single(f => f.RelativePath.EndsWith("Order.php", StringComparison.Ordinal)).Contents;
        order.ShouldContain("use Koine\\Shipping\\Enums\\Status;");
        order.ShouldNotContain("use Koine\\Ordering\\Enums\\Status;");
    }

    /// <summary>
    /// Issue #1716 — the THIRD call site of the #1701/#1712 qualifier-blind import gap: a command's
    /// own PARAMETER ignores an EXPLICIT cross-context qualifier (R13.2's <c>Context.Type</c> syntax).
    /// <c>WriteCommand</c> runs inside <c>EmitEntityClass</c>, but before this fix nothing fed
    /// command-parameter types into the <c>symbolContext</c> hint dictionary #1712 introduced for the
    /// entity's own fields — so <c>Assemble</c>/<c>CollectUses</c> fell back to the entity's own
    /// context for a parameter too. Here <c>setShippingStatus</c>'s <c>newStatus</c> parameter is
    /// declared <c>Shipping.Status</c> — an EXPLICIT qualifier — while <c>Ordering</c> separately
    /// declares its own, unrelated <c>Status</c> enum (what the entity's own context would resolve to
    /// without a hint). Before the fix, <c>Order.php</c> imported <c>Ordering</c>'s own <c>Status</c>
    /// instead of the parameter's actually-declared <c>Shipping.Status</c> (verified live: reverting
    /// this fix reproduces exactly that wrong import).
    /// </summary>
    [Fact]
    public void Command_parameter_import_honors_an_explicit_qualifier_over_the_owning_context()
    {
        const string src =
            """
            context Ordering {
              enum Status {
                Alpha
                Beta
                Gamma
              }

              aggregate Sales root Order {
                entity Order identified by OrderId {
                  quantity: Int

                  command setShippingStatus(newStatus: Shipping.Status): Shipping.Status {
                    result newStatus
                  }
                }
              }
            }

            context Shipping {
              enum Status {
                Active
                Inactive
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var order = result.Files.Single(f => f.RelativePath.EndsWith("Order.php", StringComparison.Ordinal)).Contents;
        order.ShouldContain("use Koine\\Shipping\\Enums\\Status;");
        order.ShouldNotContain("use Koine\\Ordering\\Enums\\Status;");
        order.ShouldContain("function setShippingStatus(Status $newStatus): Status");
    }

    /// <summary>
    /// The runtime twin of <see cref="Command_parameter_import_honors_an_explicit_qualifier_over_the_owning_context"/>:
    /// with the wrong import, <c>setShippingStatus</c>'s parameter is type-hinted against
    /// <c>Ordering</c>'s own <c>Status</c>, so calling it with <c>Shipping</c>'s own
    /// <c>Status::ACTIVE</c> is a hard runtime <c>TypeError</c> under <c>declare(strict_types=1)</c>
    /// — not observable via <c>phpstan</c>/<c>php -l</c> alone, since both branches render the
    /// identical short class name in source. Skipped (not failed) when no <c>php</c> interpreter is
    /// present locally; CI runs it for real.
    /// </summary>
    [Fact]
    public void Command_parameter_binds_the_qualified_type_at_runtime()
    {
        const string src =
            """
            context Ordering {
              enum Status {
                Alpha
                Beta
                Gamma
              }

              aggregate Sales root Order {
                entity Order identified by OrderId {
                  quantity: Int

                  command setShippingStatus(newStatus: Shipping.Status): Shipping.Status {
                    result newStatus
                  }
                }
              }
            }

            context Shipping {
              enum Status {
                Active
                Inactive
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string driver = """
            <?php
            declare(strict_types=1);
            require __DIR__ . '/src/Shipping/Enums/Status.php';
            require __DIR__ . '/src/Ordering/Enums/Status.php';
            require __DIR__ . '/src/Ordering/ValueObjects/OrderId.php';
            require __DIR__ . '/KoineRuntime.php';
            require __DIR__ . '/src/Ordering/Entities/Order.php';

            $order = new Koine\Ordering\Entities\Order(Koine\Ordering\ValueObjects\OrderId::generate(), 1);
            $result = $order->setShippingStatus(Koine\Shipping\Enums\Status::ACTIVE);
            if ($result !== Koine\Shipping\Enums\Status::ACTIVE) {
                fwrite(STDERR, "expected Shipping's own Status::ACTIVE, got " . var_export($result, true) . "\n");
                exit(1);
            }
            """;

        TestSupport.PhpCheck run = TestSupport.RunPhp(result.Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoInterpreterNotice);
        run.Ok.ShouldBeTrue(
            "setShippingStatus's 'newStatus' parameter must bind Shipping's own Status enum (not "
            + "Ordering's wrongly imported, differently-cased same-named sibling enum) at runtime:\n"
            + string.Join("\n", run.Errors));
    }

    /// <summary>
    /// The factory-emission counterpart of
    /// <see cref="Command_parameter_import_honors_an_explicit_qualifier_over_the_owning_context"/>
    /// (issue #1716): <c>WriteFactory</c> shares the exact same qualifier-blind parameter-hint gap as
    /// <c>WriteCommand</c> did — a <c>create</c> factory's own parameter, not just a command's.
    /// </summary>
    [Fact]
    public void Factory_parameter_import_honors_an_explicit_qualifier_over_the_owning_context()
    {
        const string src =
            """
            context Ordering {
              enum Status {
                Alpha
                Beta
                Gamma
              }

              aggregate Sales root Order {
                entity Order identified by OrderId {
                  quantity: Int

                  create place(quantity: Int, newStatus: Shipping.Status) {
                    emit OrderPlaced(order: id)
                  }
                }
              }

              event OrderPlaced {
                order: OrderId
              }
            }

            context Shipping {
              enum Status {
                Active
                Inactive
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var order = result.Files.Single(f => f.RelativePath.EndsWith("Order.php", StringComparison.Ordinal)).Contents;
        order.ShouldContain("use Koine\\Shipping\\Enums\\Status;");
        order.ShouldNotContain("use Koine\\Ordering\\Enums\\Status;");
        order.ShouldContain("public static function place(int $quantity, Status $newStatus): self");
    }


    /// <summary>
    /// Issue #1718 — the FOURTH call site of the #1701/#1712/#1716 qualifier-blind import gap, and
    /// structurally worse than the first three: <c>EmitRepository</c> passes NO <c>symbolContext</c>
    /// to <c>Assemble</c> at all (unlike the entity-file call sites #1712/#1716 extended, this one
    /// never had ANY qualifier-aware import resolution). A repository finder's own parameter, here
    /// <c>byShippingStatus</c>'s <c>status</c>, is declared with an EXPLICIT cross-context qualifier
    /// (<c>Shipping.Status</c>) while <c>Ordering</c> separately declares its own, unrelated
    /// <c>Status</c> enum — this is this issue's own repro model, verbatim.
    /// </summary>
    [Fact]
    public void Repository_finder_parameter_import_honors_an_explicit_qualifier_over_the_owning_context()
    {
        const string src =
            """
            context Ordering {
              enum Status {
                Alpha
                Beta
                Gamma
              }

              aggregate Sales root Order {
                entity Order identified by OrderId {
                  quantity: Int
                }

                repository {
                  find byShippingStatus(status: Shipping.Status): List<Order>
                }
              }
            }

            context Shipping {
              enum Status {
                Active
                Inactive
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var repo = result.Files.Single(f => f.RelativePath.EndsWith("OrderRepository.php", StringComparison.Ordinal)).Contents;
        repo.ShouldContain("use Koine\\Shipping\\Enums\\Status;");
        repo.ShouldNotContain("use Koine\\Ordering\\Enums\\Status;");
        repo.ShouldContain("public function byShippingStatus(Status $status): array;");
    }

    /// <summary>
    /// The application-service-boundary sibling of
    /// <see cref="Repository_finder_parameter_import_honors_an_explicit_qualifier_over_the_owning_context"/>
    /// (issue #1718): <c>EmitApplicationService</c> shares the exact same qualifier-blind
    /// parameter-hint gap — a <c>usecase</c>'s own parameter, not just a repository finder's.
    /// </summary>
    [Fact]
    public void Application_service_usecase_parameter_import_honors_an_explicit_qualifier_over_the_owning_context()
    {
        const string src =
            """
            context Ordering {
              enum Status {
                Alpha
                Beta
                Gamma
              }

              service OrderService {
                usecase SetShippingStatus(status: Shipping.Status)
              }
            }

            context Shipping {
              enum Status {
                Active
                Inactive
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var svc = result.Files.Single(f => f.RelativePath.EndsWith("OrderService.php", StringComparison.Ordinal)).Contents;
        svc.ShouldContain("use Koine\\Shipping\\Enums\\Status;");
        svc.ShouldNotContain("use Koine\\Ordering\\Enums\\Status;");
        svc.ShouldContain("public function setShippingStatus(Status $status): void;");
    }

    /// <summary>
    /// The domain-service (pure <c>operation</c>) sibling of the same gap (issue #1718):
    /// <c>EmitDomainService</c> shares the exact same qualifier-blind parameter-hint gap as
    /// <c>EmitRepository</c>/<c>EmitApplicationService</c>.
    /// </summary>
    [Fact]
    public void Domain_service_operation_parameter_import_honors_an_explicit_qualifier_over_the_owning_context()
    {
        const string src =
            """
            context Ordering {
              enum Status {
                Alpha
                Beta
                Gamma
              }

              service ShippingRouter {
                operation currentStatus(status: Shipping.Status): Shipping.Status = status
              }
            }

            context Shipping {
              enum Status {
                Active
                Inactive
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var svc = result.Files.Single(f => f.RelativePath.EndsWith("ShippingRouter.php", StringComparison.Ordinal)).Contents;
        svc.ShouldContain("use Koine\\Shipping\\Enums\\Status;");
        svc.ShouldNotContain("use Koine\\Ordering\\Enums\\Status;");
        svc.ShouldContain("public function currentStatus(Status $status): Status");
    }

    /// <summary>
    /// The runtime twin of
    /// <see cref="Domain_service_operation_parameter_import_honors_an_explicit_qualifier_over_the_owning_context"/>:
    /// with the wrong import, <c>currentStatus</c>'s parameter is type-hinted against
    /// <c>Ordering</c>'s own <c>Status</c>, so calling it with <c>Shipping</c>'s own
    /// <c>Status::ACTIVE</c> is a hard runtime <c>TypeError</c> under <c>declare(strict_types=1)</c>.
    /// Skipped (not failed) when no <c>php</c> interpreter is present locally; CI runs it for real.
    /// </summary>
    [Fact]
    public void Domain_service_operation_parameter_binds_the_qualified_type_at_runtime()
    {
        const string src =
            """
            context Ordering {
              enum Status {
                Alpha
                Beta
                Gamma
              }

              service ShippingRouter {
                operation currentStatus(status: Shipping.Status): Shipping.Status = status
              }
            }

            context Shipping {
              enum Status {
                Active
                Inactive
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string driver = """
            <?php
            declare(strict_types=1);
            require __DIR__ . '/src/Shipping/Enums/Status.php';
            require __DIR__ . '/src/Ordering/Enums/Status.php';
            require __DIR__ . '/src/Ordering/Services/ShippingRouter.php';

            $svc = new Koine\Ordering\Services\ShippingRouter();
            $result = $svc->currentStatus(Koine\Shipping\Enums\Status::ACTIVE);
            if ($result !== Koine\Shipping\Enums\Status::ACTIVE) {
                fwrite(STDERR, "expected Shipping's own Status::ACTIVE, got " . var_export($result, true) . "\n");
                exit(1);
            }
            """;

        TestSupport.PhpCheck run = TestSupport.RunPhp(result.Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoInterpreterNotice);
        run.Ok.ShouldBeTrue(
            "currentStatus's 'status' parameter must bind Shipping's own Status enum (not "
            + "Ordering's wrongly imported, differently-cased same-named sibling enum) at runtime:\n"
            + string.Join("\n", run.Errors));
    }

    /// <summary>
    /// Issue #1742 — the FIFTH call site of the #1701/#1712/#1716/#1718 qualifier-blind import gap:
    /// <c>EmitEvent</c>, like <c>EmitRepository</c>/<c>EmitApplicationService</c>/<c>EmitDomainService</c>
    /// (#1718), passes NO <c>symbolContext</c> to <c>Assemble</c> at all. An event member declared with
    /// an EXPLICIT cross-context qualifier (<c>Shipping.Status</c>) must import that exact type, not a
    /// same-named sibling from the event's own declaring context — this issue's own repro model,
    /// verbatim.
    /// </summary>
    [Fact]
    public void Event_member_import_honors_an_explicit_qualifier_over_the_owning_context()
    {
        const string src =
            """
            context Ordering {
              enum Status {
                Alpha
                Beta
                Gamma
              }

              event OrderShipped {
                status: Shipping.Status
              }
            }

            context Shipping {
              enum Status {
                Active
                Inactive
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var ev = result.Files.Single(f => f.RelativePath.EndsWith("OrderShipped.php", StringComparison.Ordinal)).Contents;
        ev.ShouldContain("use Koine\\Shipping\\Enums\\Status;");
        ev.ShouldNotContain("use Koine\\Ordering\\Enums\\Status;");
        ev.ShouldContain("public readonly Status $status");
    }

    /// <summary>
    /// The runtime twin of
    /// <see cref="Event_member_import_honors_an_explicit_qualifier_over_the_owning_context"/>: with
    /// the wrong import, <c>OrderShipped</c>'s constructor is type-hinted against <c>Ordering</c>'s own
    /// <c>Status</c>, so constructing it with <c>Shipping</c>'s own <c>Status::ACTIVE</c> is a hard
    /// runtime <c>TypeError</c> under <c>declare(strict_types=1)</c>. Skipped (not failed) when no
    /// <c>php</c> interpreter is present locally; CI runs it for real.
    /// </summary>
    [Fact]
    public void Event_member_binds_the_qualified_type_at_runtime()
    {
        const string src =
            """
            context Ordering {
              enum Status {
                Alpha
                Beta
                Gamma
              }

              event OrderShipped {
                status: Shipping.Status
              }
            }

            context Shipping {
              enum Status {
                Active
                Inactive
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string driver = """
            <?php
            declare(strict_types=1);
            require __DIR__ . '/src/Shipping/Enums/Status.php';
            require __DIR__ . '/src/Ordering/Enums/Status.php';
            require __DIR__ . '/src/Ordering/Events/OrderShipped.php';

            $event = new Koine\Ordering\Events\OrderShipped(Koine\Shipping\Enums\Status::ACTIVE);
            if ($event->status !== Koine\Shipping\Enums\Status::ACTIVE) {
                fwrite(STDERR, "expected Shipping's own Status::ACTIVE, got " . var_export($event->status, true) . "\n");
                exit(1);
            }
            """;

        TestSupport.PhpCheck run = TestSupport.RunPhp(result.Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoInterpreterNotice);
        run.Ok.ShouldBeTrue(
            "OrderShipped's 'status' member must bind Shipping's own Status enum (not "
            + "Ordering's wrongly imported, differently-cased same-named sibling enum) at runtime:\n"
            + string.Join("\n", run.Errors));
    }

    /// <summary>
    /// The query-criteria sibling of
    /// <see cref="Event_member_import_honors_an_explicit_qualifier_over_the_owning_context"/> (issue
    /// #1742, the SIXTH call site): <c>EmitQuery</c> shares the exact same qualifier-blind gap for a
    /// criteria parameter's own import.
    /// </summary>
    [Fact]
    public void Query_criteria_parameter_import_honors_an_explicit_qualifier_over_the_owning_context()
    {
        const string src =
            """
            context Ordering {
              enum Status {
                Alpha
                Beta
                Gamma
              }

              value OrderSummary {
                label: String
              }

              readmodel OrderSummaryView from OrderSummary {
                label
              }

              query OrdersByShippingStatus(status: Shipping.Status): OrderSummaryView
            }

            context Shipping {
              enum Status {
                Active
                Inactive
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var q = result.Files.Single(f => f.RelativePath.EndsWith("OrdersByShippingStatus.php", StringComparison.Ordinal)).Contents;
        q.ShouldContain("use Koine\\Shipping\\Enums\\Status;");
        q.ShouldNotContain("use Koine\\Ordering\\Enums\\Status;");
        q.ShouldContain("public Status $status");
    }

    /// <summary>
    /// The query-result-type sibling of the same gap (issue #1742): <c>EmitQuery</c>'s non-void result
    /// type must also resolve its own explicit qualifier, not the query's own declaring context.
    /// </summary>
    [Fact]
    public void Query_result_type_import_honors_an_explicit_qualifier_over_the_owning_context()
    {
        const string src =
            """
            context Ordering {
              value LocalThing {
                code: String
              }

              readmodel ShippingSummary from LocalThing {
                code
              }

              query CurrentShippingSummary(orderId: String): Shipping.ShippingSummary
            }

            context Shipping {
              value Item {
                status: String
              }

              readmodel ShippingSummary from Item {
                status
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var q = result.Files.Single(f => f.RelativePath.EndsWith("CurrentShippingSummary.php", StringComparison.Ordinal)).Contents;
        q.ShouldContain("use Koine\\Shipping\\ReadModels\\ShippingSummary;");
        q.ShouldNotContain("use Koine\\Ordering\\ReadModels\\ShippingSummary;");
        q.ShouldContain("@extends QueryHandler<CurrentShippingSummary, ShippingSummary>");
    }

    /// <summary>
    /// Issue #1531 (audit, Task 4) — the Rust (#1467/PR #1476) and Java (#1480/PR #1521) emitters both
    /// shipped the identical bug in their factory constructor-argument loop's auto-bound branch: a
    /// <c>required</c>-bucket member declared optional but carrying no member-level default
    /// (<c>total: Decimal?</c>), auto-bound to a NON-optional same-named factory parameter
    /// (<c>create make(total: Decimal)</c>), had its bare value passed straight into a constructor slot
    /// typed <c>Option&lt;T&gt;</c>/<c>Optional&lt;T&gt;</c> — a real <c>rustc</c> E0308 / <c>javac</c>
    /// "incompatible types" error, fixed by wrapping in <c>Some(…)</c>/<c>Optional.of(…)</c>.
    /// <para>
    /// PHP's <c>WriteFactory</c> likewise passes the bare value — but it maps <c>T?</c> to the NULLABLE
    /// type <c>?T</c> (<c>PhpTypeMapper</c>), not to a wrapper value, and a non-null <c>T</c> is
    /// directly assignable to a <c>?T</c> parameter. There is no wrap construct to apply and none is
    /// needed. This test records that negative audit result and locks it in: it asserts the
    /// nullable-typed constructor slot AND the bare, unwrapped argument, then proves with a real
    /// <c>phpstan analyse --level max</c> run (plus the always-on <c>php -l</c> gate) that the pair
    /// type-checks.
    /// </para>
    /// </summary>
    [Fact]
    public void Factory_autobound_parameter_binding_to_an_optional_declared_required_member_needs_no_wrap()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                total: Decimal?

                create make(total: Decimal) {
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no phpstan required): the optional-declared member's constructor slot is a
        // NULLABLE `?T`, so the auto-bound non-optional parameter is passed through bare.
        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        product.ShouldContain("?\\Koine\\Runtime\\Decimal $total = null");
        product.ShouldContain("$instance = new self($id, $total);");

        TestSupport.PhpCheck syntax = TestSupport.SyntaxCheckPhp(result.Files);
        TestSupport.RequireOrSkip(syntax.ToolchainAvailable, NoInterpreterNotice);
        syntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", syntax.Errors));

        TestSupport.PhpCheck types = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(types.ToolchainAvailable, NoToolchainNotice);
        types.Ok.ShouldBeTrue(
            "an auto-bound non-optional parameter must be assignable straight into an optional-declared "
            + "member's `?T` constructor slot:\n" + string.Join("\n", types.Errors));
    }

    /// <summary>
    /// The explicit-init half of the same #1531 audit — the branch Rust #1452/PR #1464 and Java
    /// #1479/PR #1518 fixed. A <c>total -&gt; 5.0</c> initialization of an optional-declared,
    /// default-less <c>required</c> member yields a non-optional value; Rust/Java must wrap it, PHP must
    /// not, for the same nullable-vs-wrapper reason. Since nothing is ever wrapped, the double-wrap
    /// hazard the Rust/Java fixes had to guard against cannot arise here at all.
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_an_optional_declared_required_member_needs_no_wrap()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                total: Decimal?

                create make() {
                  total -> 5.0
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        product.ShouldContain("?\\Koine\\Runtime\\Decimal $total = null");
        product.ShouldContain("$instance = new self($id, new \\Koine\\Runtime\\Decimal('5.0'));");

        TestSupport.PhpCheck syntax = TestSupport.SyntaxCheckPhp(result.Files);
        TestSupport.RequireOrSkip(syntax.ToolchainAvailable, NoInterpreterNotice);
        syntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", syntax.Errors));

        TestSupport.PhpCheck types = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(types.ToolchainAvailable, NoToolchainNotice);
        types.Ok.ShouldBeTrue(
            "an explicitly initialized non-optional value must be assignable straight into an "
            + "optional-declared member's `?T` constructor slot:\n" + string.Join("\n", types.Errors));
    }

    /// <summary>
    /// Issue #1731: the factory constructor-argument loop matched a same-named factory parameter to
    /// an entity member by NAME ONLY (<c>factoryParams.Contains(m.Name)</c>), not via the shared,
    /// target-agnostic <c>MemberAnalysis.AutoBinds</c> predicate already used by the C#, Kotlin,
    /// Java and Rust emitters — which additionally requires matching type shape and that an
    /// OPTIONAL parameter never auto-bind to a NON-optional member. This is the reverse direction from
    /// the #1531 audit pinned above (there the MEMBER was optional and the parameter was not); here the
    /// PARAMETER is optional (<c>total: Decimal?</c>) and the member is not (<c>total: Decimal = 0.0</c>).
    /// Before the fix, the optional parameter was bound straight into the non-optional constructor
    /// slot — a real <c>phpstan --level max</c> error (<c>Decimal|null</c> is not assignable to
    /// <c>Decimal</c>). The member carries its own literal default so that, once <c>AutoBinds</c>
    /// correctly rejects the auto-bind, the ctor-arg loop falls through to a real, working branch (the
    /// member's own default) instead of the unrelated "required field left uninitialized" gap a
    /// default-less member would hit (an omitted/missing-argument error, which would prove nothing
    /// about this fix).
    /// </summary>
    [Fact]
    public void Optional_parameter_does_not_auto_bind_a_non_optional_member()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                total: Decimal = 0.0

                create make(total: Decimal?) {
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no phpstan required): the optional parameter must NOT be passed directly
        // into the non-optional member's constructor slot.
        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        product.ShouldNotContain("$instance = new self($id, $total);");
        product.ShouldContain("$instance = new self($id, new \\Koine\\Runtime\\Decimal('0.0'));");

        TestSupport.PhpCheck syntax = TestSupport.SyntaxCheckPhp(result.Files);
        TestSupport.RequireOrSkip(syntax.ToolchainAvailable, NoInterpreterNotice);
        syntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", syntax.Errors));

        TestSupport.PhpCheck types = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(types.ToolchainAvailable, NoToolchainNotice);
        types.Ok.ShouldBeTrue(
            "an optional factory parameter must not auto-bind into a non-optional member's constructor "
            + "slot:\n" + string.Join("\n", types.Errors));
    }

    /// <summary>
    /// Issue #1732: the explicit-init branch of the factory ctor-args loop never reconciled the value's
    /// inferred type against the member's declared type, so an <c>Int</c> literal initializing a
    /// <c>Decimal</c> member emitted a bare PHP <c>int</c> where <c>\Koine\Runtime\Decimal</c> is
    /// required — a real <c>phpstan analyse --level max</c> "expects Decimal, int given" error. Mirrors
    /// Kotlin's/TypeScript's/Python's #1732 fix.
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_a_decimal_member_from_an_int_literal_is_decimal_coerced()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                total: Decimal

                create make() {
                  total -> 5
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no phpstan required): the Int-typed initializer must be widened to Decimal
        // to match the constructor's Decimal parameter, not passed through as a bare int literal.
        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        product.ShouldContain(@"$instance = new self($id, (new \Koine\Runtime\Decimal('5')));");
        product.ShouldNotContain("$instance = new self($id, 5);");

        TestSupport.PhpCheck syntax = TestSupport.SyntaxCheckPhp(result.Files);
        TestSupport.RequireOrSkip(syntax.ToolchainAvailable, NoInterpreterNotice);
        syntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", syntax.Errors));

        TestSupport.PhpCheck types = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(types.ToolchainAvailable, NoToolchainNotice);
        types.Ok.ShouldBeTrue(string.Join("\n", types.Errors));
    }

    /// <summary>
    /// Zero-change regression guard: a <c>Decimal</c>-typed value explicit-initializing a
    /// <c>Decimal</c>-declared member must be unaffected by #1732's coercion — no extra
    /// <c>Decimal(...)</c> wrap added around an already-<c>Decimal</c> value.
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_a_decimal_member_from_a_decimal_literal_is_unaffected()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                total: Decimal

                create make() {
                  total -> 5.0
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        product.ShouldContain(@"$instance = new self($id, new \Koine\Runtime\Decimal('5.0'));");
        product.ShouldNotContain(@"Decimal(new \Koine\Runtime\Decimal");

        TestSupport.PhpCheck syntax = TestSupport.SyntaxCheckPhp(result.Files);
        TestSupport.RequireOrSkip(syntax.ToolchainAvailable, NoInterpreterNotice);
        syntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", syntax.Errors));

        TestSupport.PhpCheck types = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(types.ToolchainAvailable, NoToolchainNotice);
        types.Ok.ShouldBeTrue(string.Join("\n", types.Errors));
    }

    /// <summary>
    /// Zero-change regression guard for the coalesce double-widen trap: a <c>CoalesceExpr</c> whose own
    /// effective type ALREADY matches the declared member (both <c>Decimal</c>-shaped) must be left
    /// entirely unwrapped by <c>TranslateReconciled</c>'s <c>InferCtorArgValueType</c> guard — pins that
    /// the guard degrades to "no reconciliation needed" rather than wrapping the whole
    /// <c>($a ?? $b)</c> in a <c>new \Koine\Runtime\Decimal(...)</c> call that would not type-check
    /// against a <c>Decimal</c>-typed right operand.
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_a_decimal_member_from_a_matching_coalesce_is_unaffected()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                total: Decimal

                create make(a: Decimal?, b: Decimal) {
                  total -> a ?? b
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        product.ShouldContain("$instance = new self($id, ($a ?? $b));");
        product.ShouldNotContain(@"Decimal(");

        TestSupport.PhpCheck syntax = TestSupport.SyntaxCheckPhp(result.Files);
        TestSupport.RequireOrSkip(syntax.ToolchainAvailable, NoInterpreterNotice);
        syntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", syntax.Errors));

        TestSupport.PhpCheck types = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(types.ToolchainAvailable, NoToolchainNotice);
        types.Ok.ShouldBeTrue(string.Join("\n", types.Errors));
    }

    /// <summary>
    /// Issue #1732: an ALREADY-nullable <c>?int</c> initializing expression (a factory parameter) that
    /// is ALSO numerically mismatched against an optional-declared <c>Decimal?</c> member needs the
    /// null-check-and-widen arrow-function shell — a bare <c>new \Koine\Runtime\Decimal(...)</c> wrap
    /// around a possibly-null value does not type-check. Mirrors Kotlin's/TypeScript's/Python's #1732
    /// fix and Java's #1519 follow-up.
    /// </summary>
    [Fact]
    public void Factory_explicit_init_of_an_optional_decimal_member_from_an_already_optional_int_source_is_null_check_widened()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                total: Decimal?

                create make(discount: Int?) {
                  total -> discount
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no phpstan required): the already-nullable int value must be null-check-and-
        // widened, never bare-wrapped (a real phpstan "not assignable" error).
        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        product.ShouldContain(@"(fn($__v) => $__v === null ? null : new \Koine\Runtime\Decimal($__v))($discount)");
        product.ShouldNotContain("$instance = new self($id, $discount);");

        TestSupport.PhpCheck syntax = TestSupport.SyntaxCheckPhp(result.Files);
        TestSupport.RequireOrSkip(syntax.ToolchainAvailable, NoInterpreterNotice);
        syntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", syntax.Errors));

        TestSupport.PhpCheck types = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(types.ToolchainAvailable, NoToolchainNotice);
        types.Ok.ShouldBeTrue(string.Join("\n", types.Errors));
    }

    /// <summary>
    /// Issue #1762: a coalesce (<c>??</c>) whose two operands are nullable but of DIFFERENT numeric
    /// types (<c>Int?</c> vs <c>Decimal?</c>) must reconcile that mismatch before emitting PHP's
    /// null-coalescing <c>??</c> — unreconciled, the expression's type is <c>int|Decimal|null</c>, a
    /// real <c>phpstan analyse --level max</c> error wherever the coalesce's value is consumed. The
    /// narrower <c>Int?</c> left operand must go through the null-check-and-widen arrow-function shell
    /// #1732 introduced, mirroring Kotlin's <c>WriteCoalesce</c> (#1615) and Java's <c>Optional.or</c>/
    /// <c>.orElse</c> fix (#1548).
    /// </summary>
    [Fact]
    public void Coalesce_reconciles_a_numeric_type_mismatch_between_nullable_operands()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                total: Decimal?

                create make(a: Int?, b: Decimal?) {
                  total -> a ?? b
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no phpstan required): the narrower ?int operand is null-check-and-widened
        // before the `??`, so both sides agree on `?Decimal`.
        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        product.ShouldContain(@"((fn($__v) => $__v === null ? null : new \Koine\Runtime\Decimal($__v))($a) ?? $b)");
        product.ShouldNotContain("($a ?? $b)");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// #1762's symmetric operand order: the LEFT operand is already the wider <c>Decimal?</c> (no widen
    /// needed), while the narrower <c>Int?</c> RIGHT operand must null-check-and-widen after the
    /// <c>??</c> — each side is classified against the OTHER'S type independently, exactly as Kotlin's
    /// <c>WriteCoalesce</c> does.
    /// </summary>
    [Fact]
    public void Coalesce_reconciles_a_numeric_type_mismatch_symmetric_operand_order()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                total: Decimal?

                create make(a: Decimal?, b: Int?) {
                  total -> a ?? b
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        product.ShouldContain(@"($a ?? (fn($__v) => $__v === null ? null : new \Koine\Runtime\Decimal($__v))($b))");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Zero-change regression guard for #1762: a coalesce whose two operands ALREADY agree in numeric
    /// type (the common, already-correct case) must keep emitting a bare <c>??</c> with no widening
    /// wrap — byte-identical to the pre-fix output.
    /// </summary>
    [Fact]
    public void Coalesce_with_same_typed_nullable_operands_emits_unchanged()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                total: Decimal?

                create make(a: Decimal?, b: Decimal?) {
                  total -> a ?? b
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        product.ShouldContain("$instance = new self($id, ($a ?? $b));");
        product.ShouldNotContain("$__v");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// #1762 edge case 2 (the shape #1615's own code review caught for Kotlin): a nested coalesce as the
    /// RIGHT operand must stay atomized when the widen attaches, so the widen covers the WHOLE nested
    /// coalesce rather than only its innermost operand. PHP's own <c>Write</c> already parenthesizes a
    /// <c>CoalesceExpr</c> and the arrow-function shell parenthesizes its argument slot, so the widen
    /// composes safely — this pins that.
    /// </summary>
    [Fact]
    public void Coalesce_reconciles_a_numeric_type_mismatch_against_a_nested_coalesce_right_operand()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                total: Decimal?

                create make(a: Decimal?, x: Int?, y: Int?) {
                  total -> a ?? (x ?? y)
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // The widen wraps the whole `($x ?? $y)`, not just `$x` or just `$y`.
        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        product.ShouldContain(@"new \Koine\Runtime\Decimal($__v))(($x ?? $y))");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// #1762: a nested coalesce as the LEFT operand is the case that forces the effective-type helper to
    /// RECURSE. <c>TypeResolver.VisitCoalesce</c> reports <c>(x ?? b)</c>'s type as <c>x</c>'s own
    /// <c>Int?</c>, but the fixed rendering widens <c>x</c>, so the nested coalesce actually renders as
    /// <c>?Decimal</c>. Classifying the outer operands against the RAW resolver types would see
    /// <c>Int?</c> vs <c>Int?</c>, leave the outer right operand unwidened, and emit an
    /// <c>int|Decimal|null</c> — the very mismatch this issue exists to fix.
    /// </summary>
    [Fact]
    public void Coalesce_reconciles_against_a_nested_coalesce_left_operand_s_widened_type()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                total: Decimal?

                create make(x: Int?, b: Decimal?, c: Int?) {
                  total -> (x ?? b) ?? c
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        product.ShouldContain(@"new \Koine\Runtime\Decimal($__v))($x) ?? $b)");   // inner widen
        product.ShouldContain(@"new \Koine\Runtime\Decimal($__v))($c))");         // outer widen — needs the recursion
        product.ShouldNotContain("?? $c)");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// #1762 edge case 4: the fix lives in the shared <c>CoalesceExpr</c> case, not a narrower call
    /// site, so a command-body state transition and a derived-member body get the reconciliation for
    /// free. Mirrors Java's #1548 Task 2 coverage.
    /// </summary>
    [Fact]
    public void Coalesce_reconciles_in_a_state_transition_and_a_derived_member()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                total: Decimal?
                fallback: Decimal?
                hint: Int?
                best: Decimal? = hint ?? fallback

                command adjust(a: Int?, b: Decimal?) {
                  total -> a ?? b
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        product.ShouldContain(@"new \Koine\Runtime\Decimal($__v))($this->hint) ?? $this->fallback)");  // derived member
        product.ShouldContain(@"new \Koine\Runtime\Decimal($__v))($a) ?? $b)");                        // command transition
        product.ShouldNotContain("($this->hint ?? $this->fallback)");
        product.ShouldNotContain("($a ?? $b)");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1770: a coalesce (<c>??</c>) whose LEFT operand can never be null is provably dead — PHP's
    /// <c>??</c> always yields the left, so <c>phpstan analyse --level max</c> rejects the redundant null
    /// check (<c>nullCoalesce.expr</c>). The fix drops the <c>?? $b</c> tail entirely and emits only the
    /// (still numerically reconciled, #1762) left operand. This is the issue's exact repro: a non-optional
    /// <c>Int</c> left against a <c>Decimal?</c> right, so the surviving operand must still widen to a
    /// runtime <c>Decimal</c> — only the fallback disappears.
    /// </summary>
    [Fact]
    public void Coalesce_collapses_when_left_operand_is_never_null()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                total: Decimal?

                create make(a: Int, b: Decimal?) {
                  total -> a ?? b
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no phpstan required): the dead `?? $b` tail is gone; the surviving left
        // operand still widens to a runtime Decimal (#1762 reconciliation must survive the collapse).
        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        var factory = product.Split('\n').Single(l => l.Contains("$instance = new self(", StringComparison.Ordinal));
        factory.Trim().ShouldBe(@"$instance = new self($id, ((new \Koine\Runtime\Decimal($a))));");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1770 edge case 3 (the spec's ordinary/no-widen path): a non-optional left operand whose
    /// type already agrees with the right — no numeric reconciliation needed — must still collapse to a
    /// bare reference to the left operand, with no <c>??</c> and no fallback reference at all.
    /// </summary>
    [Fact]
    public void Coalesce_collapses_a_non_optional_left_with_no_widen_needed()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                label: String?

                create make(a: String, b: String?) {
                  label -> a ?? b
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        var factory = product.Split('\n').Single(l => l.Contains("$instance = new self(", StringComparison.Ordinal));
        factory.Trim().ShouldBe(@"$instance = new self($id, ($a));");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1770 edge case 2: a NESTED coalesce as the left operand whose own rendered type is
    /// non-optional (its own right operand is non-optional too) must collapse the OUTER <c>??</c> as
    /// well — <see cref="InferRenderedType"/> already reports the nested coalesce's joined type
    /// correctly, and the recursive <c>Write</c> call collapses the inner coalesce for the same reason.
    /// </summary>
    [Fact]
    public void Coalesce_collapses_a_nested_non_optional_left_operand()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                total: Decimal?

                create make(x: Int, y: Int, z: Decimal?) {
                  total -> (x ?? y) ?? z
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        var factory = product.Split('\n').Single(l => l.Contains("$instance = new self(", StringComparison.Ordinal));
        factory.Trim().ShouldBe(@"$instance = new self($id, ((new \Koine\Runtime\Decimal(($x)))));");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// #1762 × #1732 regression: #1732's ctor-arg guard exists so the factory wrap does NOT misfire on a
    /// coalesce. Now that the coalesce rendering itself reconciles, the guard must still see the
    /// coalesce's own (joined) type and add NO second widen on top — exactly one arrow-function shell
    /// (the operand's), never a <c>new \Koine\Runtime\Decimal((… ?? …))</c> around the whole thing.
    /// </summary>
    [Fact]
    public void Factory_ctor_arg_guard_does_not_double_widen_a_reconciled_coalesce()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                total: Decimal?

                create make(a: Int?, b: Decimal?) {
                  total -> a ?? b
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        var factory = product.Split('\n').Single(l => l.Contains("$instance = new self(", StringComparison.Ordinal));

        factory.Trim().ShouldBe(@"$instance = new self($id, ((fn($__v) => $__v === null ? null : new \Koine\Runtime\Decimal($__v))($a) ?? $b));");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1761 (the issue's exact repro; the PHP counterpart of Kotlin's/TypeScript's/Python's
    /// #1344 fix): a <c>ConditionalExpr</c> derived-member body whose branches disagree ONLY in numeric
    /// type (a non-optional <c>Int</c> branch against a <c>Decimal</c> sibling) must widen the <c>Int</c>
    /// branch to a runtime <c>\Koine\Runtime\Decimal</c> so both ternary arms agree — before the fix PHP
    /// emitted a bare <c>$this-&gt;amount</c> in the <c>then</c> arm, a real <c>TypeError</c> under
    /// <c>declare(strict_types=1)</c> and a <c>phpstan analyse --level max</c> return-type mismatch.
    /// </summary>
    [Fact]
    public void Ternary_reconciles_a_numeric_type_mismatch_between_non_optional_branches()
    {
        const string src =
            """
            context Shop {
              value Money {
                amount: Int
                amountDecimal: Decimal
                total: Decimal = if amount > 0 then amount else amountDecimal
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        // Always-on guard (no toolchain required): the `then` arm widens to a Decimal; the `else` arm
        // (already Decimal) stays bare.
        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.php", StringComparison.Ordinal)).Contents;
        money.ShouldContain(@"new \Koine\Runtime\Decimal($this->amount)");
        money.ShouldNotContain("? $this->amount :");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1761: a <c>ConditionalExpr</c> whose two branches ALREADY agree in numeric type (the
    /// common, already-correct case) must keep emitting a bare ternary with no widening wrap —
    /// byte-identical to the pre-fix output.
    /// </summary>
    [Fact]
    public void Ternary_with_same_typed_branches_emits_unchanged()
    {
        const string src =
            """
            context Shop {
              value Money {
                amount: Decimal
                bonus: Decimal
                total: Decimal = if amount > 0 then amount else bonus
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.php", StringComparison.Ordinal)).Contents;
        money.ShouldContain("? $this->amount : $this->bonus");
        money.ShouldNotContain("Decimal($this->amount)");
        money.ShouldNotContain("$__v");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1761: a <c>ConditionalExpr</c> whose branches disagree ONLY in optionality (a non-optional
    /// branch against an optional sibling of the SAME underlying type) needs no rendering change — PHP's
    /// optional is a plain <c>?T</c> nullable union, and a bare non-nullable <c>T</c> value is already
    /// assignable wherever <c>?T</c> is expected, mirroring Kotlin's/TypeScript's/Python's own conclusion
    /// for this <c>NeedsSomeWrap</c>-shaped mismatch (out of scope per the issue's spec — confirmed by a
    /// regression test rather than assumed silently).
    /// </summary>
    [Fact]
    public void Ternary_with_optionality_only_mismatch_emits_unchanged()
    {
        const string src =
            """
            context Shop {
              value Money {
                amount: Int
                bonus: Int?
                total: Int? = if amount > 0 then amount else bonus
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.php", StringComparison.Ordinal)).Contents;
        money.ShouldContain("? $this->amount : $this->bonus");
        money.ShouldNotContain("$__v");
        money.ShouldNotContain("Decimal(");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1761: a <c>ConditionalExpr</c> whose branches disagree in BOTH numeric type and
    /// optionality at once — a non-optional <c>Decimal</c> branch against an optional <c>Int</c> sibling
    /// — must null-check-and-widen the optional <c>Int</c> branch (the arrow-function shell #1732
    /// introduced) rather than a bare <c>WriteAsDecimal</c> wrap, which would not type-check against a
    /// possibly-null value. Mirrors Kotlin's/TypeScript's/Python's #1344 counterpart for this shape.
    /// </summary>
    [Fact]
    public void Ternary_reconciles_an_optional_int_branch_against_a_non_optional_decimal_sibling()
    {
        const string src =
            """
            context Shop {
              value Money {
                decimalAmount: Decimal
                intBonus: Int?
                total: Decimal? = if decimalAmount > 0 then decimalAmount else intBonus
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.php", StringComparison.Ordinal)).Contents;
        money.ShouldContain(@"(fn($__v) => $__v === null ? null : new \Koine\Runtime\Decimal($__v))($this->intBonus)");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1761: a nested <c>ConditionalExpr</c> used as one branch of an outer conditional must
    /// itself reconcile its own two arms BEFORE the outer branch is emitted — the inner ternary's
    /// inferred (joined, #975) type must line up with the outer sibling's type. Here the inner ternary
    /// widens <c>amount</c> (<c>Int</c>) against <c>bonus</c> (<c>Decimal</c>) to <c>Decimal</c>, which
    /// already matches the outer <c>else</c> branch <c>fallback: Decimal</c> with no further outer-level
    /// reconciliation needed. Mirrors Kotlin's/TypeScript's/Python's own nested-conditional #1344 test.
    /// </summary>
    [Fact]
    public void Ternary_branch_with_nested_conditional_reconciles_its_own_arms_first()
    {
        const string src =
            """
            context Shop {
              value Money {
                amount: Int
                bonus: Decimal
                fallback: Decimal
                total: Decimal = if amount > 0 then (if amount > 10 then amount else bonus) else fallback
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.php", StringComparison.Ordinal)).Contents;
        money.ShouldContain(@"new \Koine\Runtime\Decimal($this->amount)");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1875 — the #1511 fix (Rust) never ported to PHP: a command's <c>result</c> expression
    /// never numerically reconciled against the command's declared return type, unlike the identical
    /// decision already applied at factory ctor args (#1732). An <c>Int</c>-typed member returned
    /// against a <c>: Decimal</c> return type emitted a bare <c>int</c> where a <c>Decimal</c> is
    /// required — a real <c>phpstan analyse --level max</c> error. Mirrors #1866's Java/Kotlin fix
    /// (PR #1872).
    /// </summary>
    [Fact]
    public void Result_expression_widens_an_int_member_to_decimal_against_a_decimal_return_type()
    {
        const string src =
            """
            context Billing {
              entity Invoice identified by InvoiceId {
                tax: Int
                command chargeC: Decimal {
                  result tax
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.php", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain(@"return (new \Koine\Runtime\Decimal($this->tax));");
        invoice.ShouldNotContain("return $this->tax;");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1880 — a member's OWN default initializer (<c>total: Decimal = 5</c>) never numerically
    /// reconciled against its declared type, the seventh call site of the family #1732 (factory ctor
    /// args), #1762 (coalesce), #1761 (ternary), #1875 (result/payload) closed one by one.
    /// <para>PHP is the partially-covered target: the constructor PARAMETER default was already correct
    /// — <c>FoldDecimalConstantDefault</c> (#1030) re-boxes an <c>Int</c>-kind literal on a
    /// <c>Decimal</c> member as a <c>Decimal</c> literal before it renders — but the factory's ctor-arg
    /// fallback (<c>new self($id, 5)</c>) never went through any reconciliation and emitted a bare
    /// <c>int</c> into a <c>Decimal</c> parameter: a real <c>phpstan analyse --level max</c>
    /// <c>argument.type</c> error. This test pins BOTH halves so the already-correct one can't
    /// regress.</para>
    /// </summary>
    [Fact]
    public void Member_default_initializer_widens_an_int_to_decimal_against_its_declared_type()
    {
        const string src =
            """
            context Billing {
              entity Invoice identified by InvoiceId {
                total: Decimal = 5

                create make() {
                }
              }

              value Money {
                amount: Decimal = 7
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.php", StringComparison.Ordinal)).Contents;
        // (a) the constructor parameter's own default — already correct via FoldDecimalConstantDefault.
        invoice.ShouldContain(@"\Koine\Runtime\Decimal $total = new \Koine\Runtime\Decimal('5')");
        // (b) the factory's ctor-arg fallback — the #1880 gap.
        invoice.ShouldContain(@"new self($id, (new \Koine\Runtime\Decimal('5')))");
        invoice.ShouldNotContain("new self($id, 5)");
        invoice.ShouldNotContain(@"\Koine\Runtime\Decimal $total = 5");

        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.php", StringComparison.Ordinal)).Contents;
        money.ShouldContain(@"\Koine\Runtime\Decimal $amount = new \Koine\Runtime\Decimal('7')");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1880 — the optional-declared half of the default-initializer fix: an <c>Int</c> default on
    /// a <c>Decimal?</c> member still needs the widen (PHP's optional is a plain <c>?T</c> nullable, so
    /// no extra lift), mirroring #1325's optional-constant-default fix for Rust.
    /// </summary>
    [Fact]
    public void Optional_declared_member_default_initializer_widens_an_int_to_decimal()
    {
        const string src =
            """
            context Billing {
              entity Invoice identified by InvoiceId {
                total: Decimal? = 5

                create make() {
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.php", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain(@"?\Koine\Runtime\Decimal $total = new \Koine\Runtime\Decimal('5')");
        invoice.ShouldContain(@"new self($id, (new \Koine\Runtime\Decimal('5')))");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1880's zero-change guard — a matching-type (<c>Decimal</c>) default and a non-numeric
    /// (<c>String</c>) default must render byte-identically to before the reconciliation was wired in.
    /// Every sibling fix in this family carries the same guard.
    /// </summary>
    [Fact]
    public void Matching_type_and_non_numeric_member_defaults_render_unchanged()
    {
        const string src =
            """
            context Billing {
              entity Invoice identified by InvoiceId {
                exact: Decimal = 2.5
                label: String = "x"
                count: Int = 3

                create make() {
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.php", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain(@"\Koine\Runtime\Decimal $exact = new \Koine\Runtime\Decimal('2.5')");
        invoice.ShouldContain("string $label = 'x'");
        invoice.ShouldContain("int $count = 3");
        invoice.ShouldContain(@"new self($id, new \Koine\Runtime\Decimal('2.5'), 'x', 3)");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1888 — the SIBLING HALF of the <c>if</c> #1880 fixed. <c>MemberAnalysis.IsDerived</c> splits
    /// <c>total: Decimal = amount + surcharge</c> (references siblings → a getter method) from
    /// <c>total: Decimal = 5</c> (a constant → a promoted-property default); #1880 reconciled only the
    /// stored half, leaving the getter's BODY unreconciled against its own declared return type. PHP
    /// emitted <c>public function total(): \Koine\Runtime\Decimal { return ($this->amount +
    /// $this->surcharge); }</c> — an <c>int</c> body under a <c>Decimal</c> return type, a real
    /// <c>phpstan analyse --level max</c> <c>return.type</c> error. Routed through the very same
    /// <c>TranslateReconciled</c> the stored half uses, so the two halves cannot drift apart. Rust closed
    /// this site at #961 (and #1329 for the optional variant).
    /// </summary>
    [Fact]
    public void Derived_member_body_widens_an_int_to_decimal_against_its_declared_type()
    {
        const string src =
            """
            context Billing {
              value Money {
                amount: Int
                surcharge: Int
                total: Decimal = amount + surcharge
              }

              entity Invoice identified by InvoiceId {
                amount: Int
                surcharge: Int
                total: Decimal = amount + surcharge
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.php", StringComparison.Ordinal)).Contents;
        money.ShouldContain(@"return (new \Koine\Runtime\Decimal(($this->amount + $this->surcharge)));");
        money.ShouldNotContain("return ($this->amount + $this->surcharge);");

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.php", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain(@"return (new \Koine\Runtime\Decimal(($this->amount + $this->surcharge)));");
        invoice.ShouldNotContain("return ($this->amount + $this->surcharge);");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1888 — the optional-declared variant (Rust's #1329 shape). PHP's optional is a plain
    /// <c>?T</c> nullable, so only the NUMERIC dimension renders: the body still widens to a runtime
    /// <c>Decimal</c>, and a non-optional value flows into the nullable return type unchanged (no
    /// <c>NeedsSomeWrap</c> lift, which is why the <c>String? = tag</c> member stays byte-identical here
    /// while Java's lifts).
    /// <para><b>Why this gates on the absence of <c>return.type</c> rather than on a fully clean
    /// <c>phpstan --level max</c>:</b> an optional-DECLARED derived member whose body can never be null
    /// makes phpstan report <c>Method …::total() never returns null so it can be removed from the return
    /// type</c> (<c>return.unusedType</c>) against the emitted <c>?T</c> signature. That is a SEPARATE,
    /// PRE-EXISTING defect, not this fix's: it reproduces byte-identically on <c>label(): ?string</c>,
    /// whose body this change does not touch at all, and it is present on the pre-fix emission too
    /// (verified on #1888's branch — pre-fix phpstan reports <c>return.unusedType</c> ×2 plus the
    /// <c>return.type</c> error this fix removes; post-fix only the <c>return.unusedType</c> pair
    /// remains). Tracked separately at #1895. So this test gates precisely on what #1888 owns — the
    /// <c>return.type</c> mismatch is gone — and stays a real toolchain check rather than being
    /// downgraded to a shape-only assertion.</para>
    /// </summary>
    [Fact]
    public void Optional_declared_derived_member_body_widens_without_a_lift()
    {
        const string src =
            """
            context Billing {
              value Money {
                amount: Int
                surcharge: Int
                tag: String
                total: Decimal? = amount + surcharge
                label: String? = tag
              }

              entity Invoice identified by InvoiceId {
                amount: Int
                surcharge: Int
                total: Decimal? = amount + surcharge
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.php", StringComparison.Ordinal)).Contents;
        // #1895: the bodies are provably non-null, so the getters drop the redundant `?`.
        money.ShouldContain(@"public function total(): \Koine\Runtime\Decimal");
        money.ShouldContain("public function label(): string");
        money.ShouldNotContain("public function total(): ?");
        money.ShouldNotContain("public function label(): ?");
        money.ShouldContain(@"return (new \Koine\Runtime\Decimal(($this->amount + $this->surcharge)));");
        money.ShouldContain("return $this->tag;");

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.php", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain(@"return (new \Koine\Runtime\Decimal(($this->amount + $this->surcharge)));");

        TestSupport.PhpCheck syntax = TestSupport.SyntaxCheckPhp(result.Files);
        TestSupport.RequireOrSkip(syntax.ToolchainAvailable, NoInterpreterNotice);
        syntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", syntax.Errors));

        // #1888 (no return.type) and #1895 (no return.unusedType): the run is fully clean.
        TestSupport.PhpCheck types = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(types.ToolchainAvailable, NoToolchainNotice);
        types.Ok.ShouldBeTrue("phpstan --level max should be clean:\n" + string.Join("\n", types.Errors));
    }

    /// <summary>
    /// Issue #1895 — an optional-declared derived member whose body CAN be null (it reads an optional
    /// sibling) keeps its <c>?T</c> getter return type.
    /// </summary>
    [Fact]
    public void Optional_declared_derived_member_with_a_nullable_body_keeps_its_nullable_return_type()
    {
        const string src =
            """
            context Billing {
              value Money {
                note: String?
                label: String? = note
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        result.Files.Single(f => f.RelativePath.EndsWith("Money.php", StringComparison.Ordinal)).Contents
            .ShouldContain("public function label(): ?string");
    }

    /// <summary>
    /// Issue #1888's zero-change guard — a matching-type (<c>Decimal</c>) derived body and non-numeric
    /// (<c>String</c>/<c>Int</c>) ones must render byte-identically to before the reconciliation was wired
    /// in. Every sibling fix in this family carries the same guard.
    /// </summary>
    [Fact]
    public void Matching_type_and_non_numeric_derived_member_bodies_render_unchanged()
    {
        const string src =
            """
            context Billing {
              value Money {
                price: Decimal
                qty: Int
                tag: String
                exact: Decimal = price
                label: String = tag
                count: Int = qty
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var money = result.Files.Single(f => f.RelativePath.EndsWith("Money.php", StringComparison.Ordinal)).Contents;
        money.ShouldContain("return $this->price;");
        money.ShouldContain("return $this->tag;");
        money.ShouldContain("return $this->qty;");
        money.ShouldNotContain(@"return (new \Koine\Runtime\Decimal(");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1887 — a command <c>transition</c> (<c>amount -&gt; 5</c>) is never numerically reconciled
    /// against the target member's declared type. PHP emitted a bare <c>$this->amount = 5;</c> into a
    /// <c>\Koine\Runtime\Decimal</c>-typed property — a real <c>phpstan analyse --level max</c>
    /// <c>assign.propertyType</c> error. Routed through the very same <c>TranslateReconciled</c> the
    /// derived-member body (#1888) and member-default (#1880) halves already use. Rust closed this call
    /// site at #1511.
    /// </summary>
    [Fact]
    public void Command_transition_widens_an_int_value_into_a_decimal_member()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                qty: Int
                amount: Decimal

                command bump() {
                  amount -> 5
                }

                command scale() {
                  amount -> qty * 2
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        product.ShouldContain(@"$this->amount = (new \Koine\Runtime\Decimal('5'));");
        product.ShouldContain(@"$this->amount = (new \Koine\Runtime\Decimal(($this->qty * 2)));");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1887 — the optional-declared variant (Rust's #1511 shape). PHP's optional is a plain
    /// <c>?T</c> nullable, so only the NUMERIC dimension renders: the transitioned value still widens to
    /// a runtime <c>Decimal</c>, with no lift on top (<c>NeedsSomeWrap</c> is ignored for PHP — the same
    /// conclusion the #1888 derived-member-body sibling test reaches).
    /// <para>Unlike that sibling test, a command transition's target is always a plain STORED property —
    /// <see cref="EmitEntityClass"/> only emits a getter method (with its own declared return type) for a
    /// DERIVED member, never for a stored one — so there is no accessor here for #1895's
    /// <c>return.unusedType</c> nullability noise to attach to. This gates on the full clean
    /// <see cref="AssertPhpIsWellTyped"/> run rather than the sibling's precise gate for that reason.</para>
    /// </summary>
    [Fact]
    public void Optional_declared_command_transition_widens_without_a_lift()
    {
        const string src =
            """
            context Shop {
              entity Product identified by ProductId {
                qty: Int
                amount: Decimal
                note: Decimal?

                command annotate() {
                  note -> 7
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        product.ShouldContain(@"$this->note = (new \Koine\Runtime\Decimal('7'));");

        AssertPhpIsWellTyped(result.Files);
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
            """
            context Shop {
              entity Product identified by ProductId {
                amount: Decimal
                label: String

                command hold(d: Decimal) {
                  amount -> d
                }

                command retitle(t: String) {
                  label -> t
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;
        product.ShouldContain("$this->amount = $d;");
        product.ShouldContain("$this->label = $t;");
        product.ShouldNotContain(@"new \Koine\Runtime\Decimal");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>Issue #1875: the same widening applies to an <c>Int</c> literal <c>result</c> expression.</summary>
    [Fact]
    public void Result_expression_widens_an_int_literal_to_decimal_against_a_decimal_return_type()
    {
        const string src =
            """
            context Billing {
              entity Invoice identified by InvoiceId {
                tax: Int
                command chargeFlat: Decimal {
                  result 5
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.php", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain(@"return (new \Koine\Runtime\Decimal('5'));");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1875: an <c>emit</c> payload argument never numerically reconciled against the event
    /// member's declared type either — the payload-argument dual of the <c>result</c> gap above.
    /// </summary>
    [Fact]
    public void Emit_payload_argument_widens_an_int_member_to_decimal_against_a_decimal_declared_field()
    {
        const string src =
            """
            context Billing {
              event Charged { amount: Decimal }
              entity Invoice identified by InvoiceId {
                tax: Int
                command raiseCharge {
                  emit Charged(amount: tax)
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.php", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain(@"new Charged((new \Koine\Runtime\Decimal($this->tax)))");
        invoice.ShouldNotContain("new Charged($this->tax)");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1875: the <c>publish</c> half of the payload builder gets the same widening as
    /// <c>emit</c> above — a published integration event's <c>Decimal</c>-declared field fed an
    /// <c>Int</c>-typed argument emitted an uncoerced value too.
    /// </summary>
    [Fact]
    public void Publish_payload_argument_widens_an_int_member_to_decimal_against_a_decimal_declared_field()
    {
        const string src =
            """
            context Billing {
              publishes ChargedOut
              integration event ChargedOut { amount: Decimal }
              aggregate Invoicing root Invoice {
                entity Invoice identified by InvoiceId {
                  tax: Int
                  command raiseCharge {
                    publish ChargedOut(amount: tax)
                  }
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.php", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain(@"new ChargedOut((new \Koine\Runtime\Decimal($this->tax)))");
        invoice.ShouldNotContain("new ChargedOut($this->tax)");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1875, the <c>NeedsOptionalWiden</c> composition: an already-nullable <c>?int</c> member
    /// <c>result</c>-ed into an optional-declared <c>Decimal?</c> return must widen via the null-check
    /// arrow-function shell, never a bare <c>new \Koine\Runtime\Decimal(...)</c> wrap around a
    /// possibly-null value — the #1335/#1343 bug class the ctor-arg reconciler already guards.
    /// </summary>
    [Fact]
    public void Result_expression_widens_an_optional_int_member_via_null_check_against_an_optional_decimal_return_type()
    {
        const string src =
            """
            context Billing {
              entity Invoice identified by InvoiceId {
                maybeTax: Int?
                command chargeOpt: Decimal? {
                  result maybeTax
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.php", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain(@"(fn($__v) => $__v === null ? null : new \Koine\Runtime\Decimal($__v))($this->maybeTax)");
        invoice.ShouldNotContain("return $this->maybeTax;");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1875, the <c>CoalesceExpr</c> double-widen guard (mirrors #1762 at the ctor-arg site): a
    /// coalesce already widened by <c>WriteCoalesce</c> must not be widened a SECOND time by this new
    /// result-expression reconciliation — a real <c>phpstan analyse --level max</c> error.
    /// </summary>
    [Fact]
    public void Result_expression_over_a_coalesce_widens_exactly_once()
    {
        const string src =
            """
            context Billing {
              entity Invoice identified by InvoiceId {
                maybeTax: Int?
                command chargeOrZero: Decimal {
                  result maybeTax ?? 0
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.php", StringComparison.Ordinal)).Contents;
        invoice.ShouldNotContain(@"Decimal(new \Koine\Runtime\Decimal");
        invoice.ShouldNotContain(@"Decimal((new \Koine\Runtime\Decimal");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1875 zero-change regression guard: a matching-type <c>Decimal</c> result and a
    /// non-numeric <c>String</c> payload argument must render byte-identical to before this fix — no
    /// reconciliation wrap where none is needed.
    /// </summary>
    [Fact]
    public void Result_and_payload_of_matching_or_non_numeric_types_are_unaffected()
    {
        const string src =
            """
            context Billing {
              event Noted { note: String }
              entity Invoice identified by InvoiceId {
                total: Decimal
                memo:  String
                command grandTotal: Decimal {
                  result total
                }
                command annotate {
                  emit Noted(note: memo)
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var invoice = result.Files.Single(f => f.RelativePath.EndsWith("Invoice.php", StringComparison.Ordinal)).Contents;
        invoice.ShouldContain("return $this->total;");
        invoice.ShouldContain("new Noted($this->memo)");
        invoice.ShouldNotContain(@"new \Koine\Runtime\Decimal($this->total)");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1889 — a read-model PROJECTED field (<c>total: Decimal = lines</c>, projected from an
    /// <c>Int</c>-declared source member <c>lines</c>) is never numerically reconciled against its own
    /// declared type, unlike every sibling call site in this family: the factory ctor arg (#1732), the
    /// <c>result</c> expression and the emit/publish payload (#1875), the member default initializer
    /// (#1880), the derived-member body (#1888) and the command transition (#1887). PHP emitted a bare
    /// <c>$src->lines</c> against a <c>\Koine\Runtime\Decimal</c>-typed promoted property — a real
    /// <c>phpstan analyse --level max</c> error. Routed through the same <c>TranslateReconciled</c> the
    /// sibling call sites already use. Rust closed this call site at #1378.
    /// </summary>
    [Fact]
    public void Readmodel_projected_field_widens_an_int_value_into_a_decimal_field()
    {
        const string src =
            """
            context Sales {
              aggregate Sales root Order {
                entity Order identified by OrderId {
                  lines: Int
                }
              }

              readmodel OrderRow from Order {
                id
                total: Decimal = lines
                totalOptional: Decimal? = lines
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var orderRow = result.Files.Single(f => f.RelativePath.EndsWith("OrderRow.php", StringComparison.Ordinal)).Contents;
        orderRow.ShouldContain(@"(new \Koine\Runtime\Decimal($src->lines)),");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Issue #1889 — the optional-declared variant (Rust's #1378 shape). PHP's optional is a plain
    /// <c>?T</c> nullable, so only the NUMERIC dimension renders: the projected value still widens to a
    /// runtime <c>Decimal</c>, with no lift on top.
    /// </summary>
    [Fact]
    public void Optional_declared_readmodel_projected_field_widens_without_a_lift()
    {
        const string src =
            """
            context Sales {
              aggregate Sales root Order {
                entity Order identified by OrderId {
                  lines: Int
                }
              }

              readmodel OrderRow from Order {
                id
                total: Decimal = lines
                totalOptional: Decimal? = lines
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var orderRow = result.Files.Single(f => f.RelativePath.EndsWith("OrderRow.php", StringComparison.Ordinal)).Contents;
        orderRow.ShouldContain("public ?\\Koine\\Runtime\\Decimal $totalOptional");
        orderRow.ShouldContain(@"(new \Koine\Runtime\Decimal($src->lines)),");

        AssertPhpIsWellTyped(result.Files);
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
            """
            context Sales {
              aggregate Sales root Order {
                entity Order identified by OrderId {
                  price: Decimal
                  label: String
                }
              }

              readmodel OrderRow2 from Order {
                id
                exact: Decimal = price
                tag: String = label
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var orderRow = result.Files.Single(f => f.RelativePath.EndsWith("OrderRow2.php", StringComparison.Ordinal)).Contents;
        orderRow.ShouldContain("$src->price,");
        orderRow.ShouldContain("$src->label,");
        orderRow.ShouldNotContain(@"new \Koine\Runtime\Decimal($src->");

        AssertPhpIsWellTyped(result.Files);
    }

    /// <summary>
    /// Runs the always-on <c>php -l</c> syntax gate and the <c>phpstan analyse --level max</c>
    /// type-check over the emitted tree. Skipped (not failed) when no toolchain is present; with one,
    /// BOTH must pass.
    /// </summary>
    private static void AssertPhpIsWellTyped(IReadOnlyList<EmittedFile> files)
    {
        TestSupport.PhpCheck syntax = TestSupport.SyntaxCheckPhp(files);
        TestSupport.RequireOrSkip(syntax.ToolchainAvailable, NoInterpreterNotice);
        syntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", syntax.Errors));

        TestSupport.PhpCheck types = TestSupport.TypeCheckPhp(files);
        TestSupport.RequireOrSkip(types.ToolchainAvailable, NoToolchainNotice);
        types.Ok.ShouldBeTrue("emitted PHP should type-check under phpstan --level max:\n" + string.Join("\n", types.Errors));
    }

    /// <summary>
    /// Issue #1733: a factory that leaves a required member unsourced must NOT omit its positional
    /// constructor argument — <c>WriteFactory</c>'s ctor-args loop builds a POSITIONAL
    /// <c>new self(...)</c> call, so omitting one argument shifts every later one a slot left and
    /// lands <c>$label</c> in the <c>$sku</c> parameter. The fix switches the WHOLE call to PHP 8
    /// named arguments once any member hits this branch — an omission is positionally inert for a
    /// named call — and drops just that one slot. A <c>throw</c>-expression placeholder (the Rust
    /// <c>todo!()</c> analogue) was tried first but rejected: phpstan flags the statements after it
    /// as <c>deadCode.unreachable</c> since a <c>never</c>-typed argument always terminates the call.
    /// So this fixture no longer type-checks clean — it now carries the honest, precise
    /// <c>Missing parameter $sku</c> diagnostic instead of either a silent shift or a misleading
    /// arity-count error. The arity-lines-up variant, where no toolchain reports anything even
    /// pre-fix, is covered separately.
    /// </summary>
    [Fact]
    public void Factory_with_an_unsourced_required_field_does_not_shift_positional_ctor_args()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    sku: String\n" +
            "    label: String\n" +
            "\n" +
            "    create make(label: String) {\n" +
            "    }\n" +
            "  }\n" +
            "}\n";

        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;

        // Always-on guard (runs with no PHP toolchain): $label must never occupy the $sku slot.
        product.ShouldNotContain("new self($id, $label)");
        product.ShouldContain("new self(id: $id, label: $label)");

        var syntax = TestSupport.SyntaxCheckPhp(result.Files);
        TestSupport.RequireOrSkip(syntax.ToolchainAvailable, NoInterpreterNotice);
        syntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", syntax.Errors));

        // The named-argument call is honest about the gap: phpstan reports a precise missing-parameter
        // diagnostic naming the exact field, rather than either silently mis-binding it or reporting a
        // misleading arity count.
        var types = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(types.ToolchainAvailable, NoToolchainNotice);
        types.Ok.ShouldBeFalse();
        types.Errors.ShouldContain(e => e.Contains("$sku", StringComparison.Ordinal) && e.Contains("Missing parameter", StringComparison.Ordinal));
    }

    /// <summary>
    /// The dangerous variant of the same bug (#1733): a trailing <em>defaulted</em> member
    /// (<c>note</c>) absorbs the shift, so — <b>pre-fix</b> — the positional call's argument count
    /// still matched the constructor (PHP lets a trailing defaulted parameter be omitted) and NO
    /// toolchain, not phpstan, not <c>php -l</c>, reported anything wrong: <c>new self($id, $label,
    /// 'n/a')</c> silently put <c>$label</c> in the <c>sku</c> slot and the literal <c>'n/a'</c> (meant
    /// as <c>note</c>'s default) in the <c>label</c> slot, while <c>note</c> quietly fell back to its
    /// own default. A textual guard is the only thing that can catch this — confirmed by checking out
    /// the pre-fix emitter for this exact fixture, which produces precisely that string. Post-fix, the
    /// same named-argument call as the simpler fixture applies (any required+unset member switches the
    /// whole call), so this is a regression guard rather than a second bug hunt.
    /// </summary>
    [Fact]
    public void Factory_with_an_unsourced_required_field_does_not_misbind_when_arity_lines_up()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    sku: String\n" +
            "    label: String\n" +
            "    note: String = \"n/a\"\n" +
            "\n" +
            "    create make(label: String) {\n" +
            "    }\n" +
            "  }\n" +
            "}\n";

        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;

        // Pre-fix this emitted `new self($id, $label, 'n/a')` — three args for three (of four)
        // parameters, every type matching (PHP lets a trailing default be omitted), so nothing flagged
        // it while `$label` sat in the `$sku` slot and `'n/a'` sat in the `$label` slot.
        product.ShouldNotContain("new self($id, $label, 'n/a')");
        product.ShouldContain("new self(id: $id, label: $label, note: 'n/a')");

        var syntax = TestSupport.SyntaxCheckPhp(result.Files);
        TestSupport.RequireOrSkip(syntax.ToolchainAvailable, NoInterpreterNotice);
        syntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", syntax.Errors));
    }

    /// <summary>
    /// Generalization guard for #1733: the fix must handle MULTIPLE required-and-unset members in
    /// one factory, not just a single one — each is independently dropped from the named-argument
    /// call, and the count of surviving named args still matches, so no value ever shifts into a
    /// wrong slot regardless of how many members are unsourced.
    /// </summary>
    [Fact]
    public void Factory_with_multiple_unsourced_required_fields_omits_each_without_shifting_the_rest()
    {
        const string src =
            "context Shop {\n" +
            "  entity Product identified by ProductId {\n" +
            "    sku: String\n" +
            "    label: String\n" +
            "    origin: String\n" +
            "\n" +
            "    create make(label: String) {\n" +
            "    }\n" +
            "  }\n" +
            "}\n";

        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;

        // Both `sku` and `origin` are required-and-unset; only `label` has a source. Named arguments
        // make each omission independent — there is no positional slot for a shift to land in.
        product.ShouldContain("new self(id: $id, label: $label)");

        var syntax = TestSupport.SyntaxCheckPhp(result.Files);
        TestSupport.RequireOrSkip(syntax.ToolchainAvailable, NoInterpreterNotice);
        syntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", syntax.Errors));

        var types = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(types.ToolchainAvailable, NoToolchainNotice);
        types.Ok.ShouldBeFalse();
        types.Errors.ShouldContain(e => e.Contains("$sku", StringComparison.Ordinal) && e.Contains("Missing parameter", StringComparison.Ordinal));
        types.Errors.ShouldContain(e => e.Contains("$origin", StringComparison.Ordinal) && e.Contains("Missing parameter", StringComparison.Ordinal));
    }

    /// <summary>
    /// #1928: an explicit-id factory (<c>FactoryIdSource.Alias</c>: the identity parameter
    /// <c>bookId</c> is aliased to <c>$id</c>) that also leaves a required member (<c>subtitle</c>)
    /// unsourced. The named-argument fallback must keep the aliased identity bound and omit only the
    /// unsourced slot.
    /// </summary>
    [Fact]
    public void Explicit_id_factory_with_an_unsourced_required_field_uses_named_args_and_keeps_the_id()
    {
        const string src =
            "context Catalog {\n" +
            "  entity Book identified by BookId as natural(String) {\n" +
            "    subtitle: String\n" +
            "    title: String\n" +
            "    create register(bookId: BookId, title: String) {\n" +
            "      title -> title\n" +
            "    }\n" +
            "  }\n" +
            "}\n";

        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var book = result.Files.Single(f => f.RelativePath.EndsWith("Book.php", StringComparison.Ordinal)).Contents;

        book.ShouldContain("$id = $bookId;");
        book.ShouldContain("new self(id: $id, title: $title)");
        book.ShouldNotContain("new self($id, $title)");
        book.ShouldNotContain("subtitle: ");

        var syntax = TestSupport.SyntaxCheckPhp(result.Files);
        TestSupport.RequireOrSkip(syntax.ToolchainAvailable, NoInterpreterNotice);
        syntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", syntax.Errors));

        var types = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(types.ToolchainAvailable, NoToolchainNotice);
        types.Ok.ShouldBeFalse();
        types.Errors.ShouldContain(e => e.Contains("$subtitle", StringComparison.Ordinal) && e.Contains("Missing parameter", StringComparison.Ordinal));
    }

    /// <summary>
    /// #1928: the unsourced required member is value-object-typed rather than a scalar. The emitter
    /// has no type-based branching, so the slot is omitted from the named call exactly as for a scalar.
    /// </summary>
    [Fact]
    public void Factory_with_an_unsourced_value_object_typed_required_field_omits_the_slot()
    {
        const string src =
            "context Shop {\n" +
            "  value Sku {\n" +
            "    code: String\n" +
            "  }\n" +
            "  entity Product identified by ProductId {\n" +
            "    sku: Sku\n" +
            "    label: String\n" +
            "    create make(label: String) {\n" +
            "    }\n" +
            "  }\n" +
            "}\n";

        var result = new KoineCompiler().Compile(src, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var product = result.Files.Single(f => f.RelativePath.EndsWith("Product.php", StringComparison.Ordinal)).Contents;

        product.ShouldContain("new self(id: $id, label: $label)");
        product.ShouldNotContain("new self($id, $label)");

        var syntax = TestSupport.SyntaxCheckPhp(result.Files);
        TestSupport.RequireOrSkip(syntax.ToolchainAvailable, NoInterpreterNotice);
        syntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", syntax.Errors));

        var types = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(types.ToolchainAvailable, NoToolchainNotice);
        types.Ok.ShouldBeFalse();
        types.Errors.ShouldContain(e => e.Contains("$sku", StringComparison.Ordinal) && e.Contains("Missing parameter", StringComparison.Ordinal));
    }

    /// <summary>
    /// Q03 / #2146: every shipped template emits PHP that parses (<c>php -l</c>) and passes
    /// <c>phpstan --level max</c>. Skipped locally without the toolchain; a hard failure in CI.
    /// </summary>
    [Theory]
    [MemberData(nameof(TemplatesValidationTests.TemplateFolders), MemberType = typeof(TemplatesValidationTests))]
    public void Template_emits_php_that_typechecks(string folder)
    {
        var sources = Directory
            .EnumerateFiles(folder, "*.koi", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => new SourceFile(p, File.ReadAllText(p)))
            .ToList();
        var result = new KoineCompiler().Compile(sources, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var syntax = TestSupport.SyntaxCheckPhp(result.Files);
        TestSupport.RequireOrSkip(syntax.ToolchainAvailable, NoInterpreterNotice);
        syntax.Ok.ShouldBeTrue("emitted PHP should parse (php -l):\n" + string.Join("\n", syntax.Errors));

        var types = TestSupport.TypeCheckPhp(result.Files);
        TestSupport.RequireOrSkip(types.ToolchainAvailable, NoToolchainNotice);
        types.Ok.ShouldBeTrue(string.Join("\n", types.Errors));
    }

    /// <summary>
    /// Bug exposed by #2146: <c>total == 0</c> (Decimal vs Int literal) used to emit a native strict
    /// <c>$total === 0</c>, which is always false for a Decimal OBJECT (phpstan caught it; a runtime
    /// never would). The Int operand is now promoted to a Decimal and compared through
    /// <c>equals()</c>. Executed, so the spec is proven true for a zero total and false otherwise.
    /// </summary>
    [Fact]
    public void Decimal_equals_Int_literal_is_true_for_a_zero_total_at_runtime()
    {
        const string src =
            """
            context Promo {
              value Discount {
                orderTotal: Decimal
                amountOff:  Decimal
                total:      Decimal = orderTotal - amountOff
              }
              spec IsFree on Discount = total == 0
              spec IsPaid on Discount = 0 != total
            }
            """;
        var result = new KoineCompiler().Compile(new[] { new SourceFile("promo.koi", src) }, new PhpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        const string driver = """
            <?php
            declare(strict_types=1);
            require __DIR__ . '/KoineRuntime.php';
            spl_autoload_register(function (string $c): void {
                $f = __DIR__ . '/src/' . str_replace('\\', '/', substr($c, 6)) . '.php';
                if (is_file($f)) { require $f; }
            });
            use Koine\Promo\Specifications\PromoSpecifications as S;
            use Koine\Promo\ValueObjects\Discount;
            use Koine\Runtime\Decimal;

            $free = new Discount(new Decimal('10'), new Decimal('10'));
            $paid = new Discount(new Decimal('10'), new Decimal('4'));
            if (S::isFree($free) !== true) { fwrite(STDERR, "isFree(zero total) must be true\n"); exit(1); }
            if (S::isFree($paid) !== false) { fwrite(STDERR, "isFree(non-zero total) must be false\n"); exit(1); }
            if (S::isPaid($free) !== false) { fwrite(STDERR, "isPaid(zero total) must be false\n"); exit(1); }
            if (S::isPaid($paid) !== true) { fwrite(STDERR, "isPaid(non-zero total) must be true\n"); exit(1); }
            """;

        TestSupport.PhpCheck run = TestSupport.RunPhp(result.Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoInterpreterNotice);
        run.Ok.ShouldBeTrue(string.Join("\n", run.Errors));
    }
}
