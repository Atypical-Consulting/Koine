using System.Text;
using Koine.Compiler.Ast;

namespace Koine.Compiler;

/// <summary>
/// Translates the target-agnostic <see cref="Expr"/> sublanguage into PHP 8.1+ expression source,
/// the PHP counterpart of <see cref="Python.PythonExpressionTranslator"/> and
/// <see cref="TypeScript.TypeScriptExpressionTranslator"/>.
/// <para>
/// PHP uses NATIVE operators throughout: <c>&amp;&amp;</c>, <c>||</c>, <c>!</c>,
/// <c>===</c>/<c>!==</c> for equality, <c>&lt;</c>/<c>&lt;=</c>/<c>&gt;</c>/<c>&gt;=</c>
/// for ordering, and standard arithmetic operators. Decimal literals construct via the runtime
/// <c>\Koine\Runtime\Decimal</c> class (never a float literal).
/// </para>
/// <para>
/// Member identifiers render as <c>$this-&gt;camelProp</c> in <see cref="NameMode.Property"/>
/// (instance bodies: getters, computed properties, commands) or <c>$camelParam</c> in
/// <see cref="NameMode.Parameter"/> (constructor/invariant context). Enum members render as
/// <c>EnumName::UPPER_SNAKE</c>. Collection reductions use PHP's <c>array_reduce</c> /
/// <c>array_sum</c> / runtime <c>\Koine\Runtime\Decimal::sum</c> as appropriate.
/// Regex <c>matches</c> lowers to <c>preg_match</c>; <c>let…in</c> lowers to nested immediately-
/// invoked closures (<c>fn($x) =&gt; …</c>). All emitted member/param/local identifiers are run
/// through <see cref="PhpNaming.EscapeIdentifier"/> so reserved words get a trailing <c>_</c>.
/// </para>
/// </summary>
internal sealed class PhpExpressionTranslator
{
    /// <summary>How a member identifier should be rendered.</summary>
    public enum NameMode
    {
        /// <summary>Constructor/invariant context: a member renders as <c>$camelParam</c>.</summary>
        Parameter,
        /// <summary>Instance-body context (getters, commands): a member renders as <c>$this-&gt;camelProp</c>.</summary>
        Property
    }

    /// <summary>
    /// PHP rendering for each nullary value builtin — the PHP counterpart of the C#
    /// (<c>DateTimeOffset.UtcNow</c>) / Python / TypeScript (<c>Instant.now()</c>) tables. The
    /// dependency-free stdlib <c>new \DateTimeImmutable('now')</c> matches the <c>Instant</c> →
    /// <c>\DateTimeImmutable</c> mapping in <see cref="PhpTypeMapper"/>.
    /// </summary>
    private static readonly IReadOnlyDictionary<string, string> NullaryValueOpsPhp =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["now"] = @"new \DateTimeImmutable('now')" };

    private NameMode _mode = NameMode.Property;

    private readonly ModelIndex _index;
    private readonly TypeResolver _resolver;
    private readonly TypeScope _scope;
    private readonly ISet<string> _memberNames;

    // The in-scope members keyed by name, so a reference can tell a stored member from a DERIVED
    // (computed) one — the latter is emitted as a getter method, so a reference is a method call.
    private readonly IReadOnlyDictionary<string, Member> _membersByName;
    private readonly IReadOnlyDictionary<string, string> _enumMemberToType;

    // Per-name shadow stack: pushing a name that's already bound stacks the new binding on top rather
    // than evicting the outer one, so popping it back off restores whatever was there before (#1497).
    private readonly LocalScopeStack _locals = new();

    // The enum type the whole expression is expected to produce; qualifies a bare shared
    // enum member where a comparison hint does not reach.
    private string? _expectedEnum;

    // The receiver a `NameMode.Property` member renders against — `$this` inside a class body,
    // or a supplied parameter name (e.g. `src`) for a read-model projection rooted at the source.
    private readonly string _memberReceiver;

    // The neutral RegexMatchTimeoutMs author intent (#794/#812). PHP has no per-call wall-clock match
    // timeout, so when set the `matches` lowering annotates the emitted `preg_match` with the PCRE-limit
    // substitute note rather than honoring a literal timeout; null ⇒ today's plain `preg_match`.
    private readonly int? _regexMatchTimeoutMs;

    public PhpExpressionTranslator(
        ModelIndex index,
        IReadOnlyList<Member> members,
        IReadOnlyDictionary<string, string> enumMemberToType,
        string? context = null,
        string memberReceiver = "this",
        int? regexMatchTimeoutMs = null)
    {
        _index = index;
        _resolver = new TypeResolver(index, context);
        _scope = TypeScope.FromMembers(members, index);
        _memberNames = new HashSet<string>(members.Select(m => m.Name), StringComparer.Ordinal);

        // Last-wins so a duplicate (e.g. a synthetic `id` appended over a declared one) doesn't throw.
        var byName = new Dictionary<string, Member>(StringComparer.Ordinal);
        foreach (Member m in members)
        {
            byName[m.Name] = m;
        }

        _membersByName = byName;
        _enumMemberToType = enumMemberToType;
        _memberReceiver = memberReceiver;
        _regexMatchTimeoutMs = regexMatchTimeoutMs;
    }

    /// <summary>The bounded context this translator resolves unqualified types against (R13.2), for
    /// callers that hold the translator but not its resolver.</summary>
    internal string? Context => _resolver.Context;

    public void PushLocal(string name, TypeRef? type = null) => _locals.PushLocal(name, type);

    public void PopLocal(string name) => _locals.PopLocal(name);

    private TypeScope EffectiveScope()
        => _locals.Overlay(_scope, _index);

    /// <summary>Translates an expression to a PHP expression string (members render as <c>$this-&gt;x</c>).</summary>
    public string Translate(Expr expr, string? expectedEnum = null) => Translate(expr, NameMode.Property, expectedEnum);

    /// <summary>Translates an expression with an explicit member-rendering mode.</summary>
    public string Translate(Expr expr, NameMode mode, string? expectedEnum = null)
    {
        var prevMode = _mode;
        _mode = mode;
        _expectedEnum = expectedEnum;
        var sb = new StringBuilder();
        Write(expr, sb);
        _expectedEnum = null;
        _mode = prevMode;
        return sb.ToString();
    }

    /// <summary>
    /// Issue #1895: a DERIVED member declared optional (<c>total: Decimal? = amount + surcharge</c>)
    /// whose body is provably non-null must not keep a <c>?T</c> getter return type — phpstan
    /// (<c>--level max</c>) reports it as <c>return.unusedType</c>. Returns <paramref name="declared"/>
    /// with optionality dropped when the initializer's rendered type is KNOWN and non-optional; an
    /// unknown or optional body keeps the declared type untouched. PHP-emit only: the model keeps its
    /// declared optionality for every other emitter.
    /// </summary>
    internal TypeRef NarrowDerivedType(Expr initializer, TypeRef declared) =>
        declared.IsOptional && InferRenderedType(initializer) is { IsOptional: false }
            ? declared with { IsOptional = false }
            : declared;

    /// <summary>
    /// True when <paramref name="value"/> is positively inferred as a non-optional type, so a declared
    /// <c>?T</c> return type can never actually yield null (phpstan 2.4 reports such a return type as
    /// redundant). Unknown inference answers false, keeping the nullable declaration.
    /// </summary>
    internal bool IsDefinitelyNonNull(Expr value) => InferRenderedType(value) is { IsOptional: false };

    /// <summary>
    /// Issue #1732: like <see cref="Translate(Expr,NameMode,string?)"/>, but reconciles
    /// <paramref name="value"/>'s inferred type against the <paramref name="declared"/> type of the
    /// member it initializes — the factory ctor-arg counterpart of the ternary/coalesce reconciliation
    /// the other four code emitters already have (#1344), reusing the same shared
    /// <see cref="BranchReconciliation.Classify"/> decision (#1368) — mirroring Java's #1519
    /// <c>ReconcileFactoryCtorArg</c>, Rust's #1438/#1543, and Kotlin's/TypeScript's/Python's #1732
    /// counterparts. Unlike Kotlin/TypeScript/Python, PHP
    /// has no existing <c>WriteReconciledBranch</c> to route through, so <c>NeedsWiden</c> reuses the
    /// existing <see cref="WriteAsDecimal"/> arithmetic-operand primitive (its int-literal and generic
    /// fallthrough arms already produce exactly this widening, PHP-8.1-floor-safe parenthesisation
    /// included), and <c>NeedsOptionalWiden</c> is a new null-check-and-widen arrow-function shell —
    /// PHP's <c>??</c> cannot itself transform a present value, so this follows the same immediately-
    /// invoked-closure idiom <see cref="WriteLet"/> already uses.
    /// <para>It has since grown past that first caller to serve every site that reconciles a value
    /// against a declared type — including BOTH halves of a member's own initializer: the STORED-DEFAULT
    /// half at the factory's ctor-arg fallback (#1880 — the promoted-property default was already
    /// correct via <c>FoldDecimalConstantDefault</c>, #1030), and the DERIVED half at the entity's and
    /// the value object's getter methods (#1888, the site Rust closed at #961/#1329). Those last two are
    /// the two arms of one <c>MemberAnalysis.IsDerived</c> branch, so they route through this one method
    /// deliberately — reconciling them separately is exactly how they drifted apart between #1880 and
    /// #1888.</para>
    /// </summary>
    internal string TranslateReconciled(Expr value, NameMode mode, string? expectedEnum, TypeRef declared)
    {
        var prevMode = _mode;
        _mode = mode;
        _expectedEnum = expectedEnum;
        var sb = new StringBuilder();

        TypeRef? valueType = InferRenderedType(value);
        WriteReconciled(value, BranchReconciliation.Classify(valueType, declared), sb);

        _expectedEnum = null;
        _mode = prevMode;
        return sb.ToString();
    }

    /// <summary>
    /// Writes <paramref name="expr"/> widened to a runtime <c>Decimal</c> as <paramref name="needs"/>
    /// dictates — the single rendering half PHP's three reconciliation sites share
    /// (<see cref="TranslateReconciled"/>'s factory ctor arg, #1732; <see cref="WriteCoalesce"/>'s
    /// operands, #1762; the <c>ConditionalExpr</c> ternary branches in <see cref="Write"/>, #1761 — the
    /// #1344 fix the other four code emitters already had). <c>NeedsWiden</c> reuses the existing
    /// <see cref="WriteAsDecimal"/> arithmetic-operand primitive (its int-literal and generic fallthrough
    /// arms already produce exactly this widening, PHP-8.1-floor-safe parenthesisation included);
    /// <c>NeedsOptionalWiden</c> uses the null-check-and-widen arrow-function shell #1732 introduced —
    /// PHP has no <c>Option.map</c> and <c>??</c> cannot itself transform a present value, so this
    /// follows the same immediately-invoked-closure idiom <see cref="WriteLet"/> already uses. The shell
    /// parenthesises its own argument slot, so a compound operand (a nested coalesce or ternary)
    /// composes safely. <c>NeedsSomeWrap</c> is ignored: PHP's optional is a plain <c>?T</c> nullable,
    /// which needs no lift (the same conclusion TypeScript/Kotlin/Python reach for their union-shaped
    /// optionals).
    /// </summary>
    private void WriteReconciled(Expr expr, BranchReconciliation needs, StringBuilder sb)
    {
        if (needs.NeedsWiden)
        {
            WriteAsDecimal(expr, sb);
        }
        else if (needs.NeedsOptionalWiden)
        {
            sb.Append(@"(fn($__v) => $__v === null ? null : new \Koine\Runtime\Decimal($__v))(");
            Write(expr, sb);
            sb.Append(')');
        }
        else
        {
            Write(expr, sb);
        }
    }

    /// <summary>
    /// Issue #1762: renders a coalesce as <c>(&lt;left&gt; ?? &lt;right&gt;)</c> with each operand
    /// numerically reconciled against the OTHER'S type, mirroring Kotlin's <c>WriteCoalesce</c> (#1615)
    /// and Java's <c>Optional.or</c>/<c>.orElse</c> widening (#1548).
    /// <c>TypeResolver.VisitCoalesce</c> reports the coalesce's type as its LEFT operand's own,
    /// unreconciled against the right (the same latitude <c>VisitConditional</c> takes, #975), so
    /// reconciling the operands is the RENDERING's job: an unreconciled <c>Int?</c>/<c>Decimal?</c> pair
    /// emits an <c>int|Decimal|null</c>, a real <c>phpstan analyse --level max</c> error wherever the
    /// coalesce's value is consumed.
    /// <para>Each side is classified INDEPENDENTLY against the other rather than the whole expression
    /// being wrapped once, because a single outer wrap is wrong precisely when the operands render to
    /// different runtime shapes — a bare <c>int</c> on one side and a <c>Decimal</c> object on the other
    /// is exactly what needs fixing.</para>
    /// <para>Operand types come from <see cref="InferRenderedType"/>, not the raw resolver, so a NESTED
    /// coalesce operand is classified by what it actually renders as (its own joined type) rather than
    /// by its leftmost leaf.</para>
    /// <para>Issue #1770: when the LEFT operand's rendered type is non-optional, PHP's <c>??</c> is
    /// provably dead — it always yields the left, and the right operand was never evaluated (the
    /// sublanguage is pure, so dropping it changes no behaviour). <c>phpstan analyse --level max</c>
    /// rejects that redundant null check (<c>nullCoalesce.expr</c>), so the fallback is dropped and only
    /// the (still numerically reconciled) left operand is emitted. An unknown (<see langword="null"/>)
    /// rendered type is treated as "possibly optional" and falls through to the ordinary binary
    /// rendering — collapsing needs proof of non-optionality, not merely the absence of proof it's
    /// optional.</para>
    /// </summary>
    private void WriteCoalesce(CoalesceExpr co, StringBuilder sb)
    {
        TypeRef? leftType = InferRenderedType(co.Left);
        TypeRef? rightType = InferRenderedType(co.Right);

        sb.Append('(');
        WriteReconciled(co.Left, BranchReconciliation.Classify(leftType, rightType), sb);
        if (leftType?.IsOptional != false)
        {
            sb.Append(" ?? ");
            WriteReconciled(co.Right, BranchReconciliation.Classify(rightType, leftType), sb);
        }
        sb.Append(')');
    }

    /// <summary>
    /// An expression's type AS THIS TRANSLATOR RENDERS IT — the type any surrounding reconciliation
    /// (<see cref="TranslateReconciled"/>'s ctor-arg wrap, <see cref="WriteCoalesce"/>'s per-operand
    /// widen) must classify against. For most expressions this is just <see cref="InferType"/> — but a
    /// <see cref="CoalesceExpr"/> is special: <c>TypeResolver.VisitCoalesce</c> (target-agnostic, shared
    /// across every emitter) reports the coalesce's LEFT operand's own numeric type, unwidened against
    /// the right operand, whereas <see cref="WriteCoalesce"/> widens the narrower operand's RENDERED
    /// text to match the wider one (#1762, mirroring Kotlin's #1615). Classifying against the raw
    /// resolver type would therefore be wrong in both directions: it would DOUBLE-WIDEN an
    /// already-widened coalesce (wrapping the whole <c>($a ?? $b)</c> when the right operand is already
    /// <c>Decimal</c>-shaped — the trap #1732 built this guard for), and it would UNDER-widen a
    /// coalesce's sibling (an <c>Int?</c>-reported nested coalesce that in fact renders as
    /// <c>?Decimal</c>). Recursive for exactly that second reason: a nested coalesce's own effective
    /// type is the join of ITS operands, not its leftmost leaf's.
    /// </summary>
    private TypeRef? InferRenderedType(Expr value)
    {
        if (value is not CoalesceExpr co)
        {
            return InferType(value);
        }

        TypeRef? leftType = InferRenderedType(co.Left);
        TypeRef? rightType = InferRenderedType(co.Right);

        // Matches PHP's own `??` result: the coalesce stays possibly-null only when the right
        // (fallback) operand is itself possibly-null.
        var isOptional = rightType?.IsOptional == true;
        var name = leftType?.Name == "Decimal" || rightType?.Name == "Decimal" ? "Decimal" : leftType?.Name;
        return name is null ? null : new TypeRef(name, IsOptional: isOptional);
    }

    /// <summary>
    /// Renders the logical negation of a boolean condition, for guard emission where the
    /// assertion's failure is tested. Peels a leading <c>!</c>, flips a top-level comparison,
    /// simplifies a bool-literal ternary, else wraps once in <c>!(...)</c>.
    /// </summary>
    public string TranslateNegated(Expr expr, NameMode mode = NameMode.Property, string? expectedEnum = null)
    {
        var prevMode = _mode;
        _mode = mode;
        _expectedEnum = expectedEnum;
        var sb = new StringBuilder();
        switch (expr)
        {
            case UnaryExpr { Op: UnaryOp.Not } un:
                Write(un.Operand, sb);
                break;
            case BinaryExpr bin when FlipOp(bin.Op) is { } flippedOp:
                // A Decimal/value-object comparison can't be flipped with a native operator (PHP has
                // no operator overloading); render the logically-negated comparison as a method call.
                if (TryWriteValueBinary(new BinaryExpr(flippedOp, bin.Left, bin.Right), sb, parenthesize: false))
                {
                    break;
                }
                WriteOperand(bin.Left, sb, EnumTypeName(bin.Right));
                sb.Append(' ').Append(OperatorOf(flippedOp)).Append(' ');
                WriteOperand(bin.Right, sb, EnumTypeName(bin.Left));
                break;
            case ConditionalExpr c when TryBoolLiterals(c, out var whenTrue):
                if (whenTrue)
                {
                    sb.Append("!(");
                    Write(c.Condition, sb);
                    sb.Append(')');
                }
                else
                {
                    Write(c.Condition, sb);
                }
                break;
            default:
                sb.Append("!(");
                Write(expr, sb);
                sb.Append(')');
                break;
        }
        _expectedEnum = null;
        _mode = prevMode;
        return sb.ToString();
    }

    /// <summary>The logically-negated comparison operator, or <c>null</c> for a non-comparison op.</summary>
    private static BinaryOp? FlipOp(BinaryOp op) => op switch
    {
        BinaryOp.Eq => BinaryOp.Neq,
        BinaryOp.Neq => BinaryOp.Eq,
        BinaryOp.Lt => BinaryOp.Ge,
        BinaryOp.Le => BinaryOp.Gt,
        BinaryOp.Gt => BinaryOp.Le,
        BinaryOp.Ge => BinaryOp.Lt,
        _ => null
    };

    private string? EnumTypeName(Expr expr)
    {
        TypeRef? type = _resolver.Infer(expr, EffectiveScope());
        if (type is null)
        {
            return null;
        }

        string? context = type.Qualifier ?? _resolver.Context;
        return _index.Classify(context, type.Name) == TypeKind.Enum ? type.Name : null;
    }

    private void Write(Expr expr, StringBuilder sb)
    {
        switch (expr)
        {
            case IdentifierExpr id:
                WriteIdentifier(id.Name, sb);
                break;
            case LiteralExpr lit:
                WriteLiteral(lit, sb);
                break;
            case BinaryExpr bin:
                WriteBinary(bin, sb, parenthesize: true);
                break;
            case UnaryExpr un:
                WriteUnary(un, sb);
                break;
            case ConditionalExpr cond when TryBoolLiterals(cond, out var whenTrue):
                if (whenTrue)
                {
                    Write(cond.Condition, sb);
                }
                else
                {
                    sb.Append("!(");
                    Write(cond.Condition, sb);
                    sb.Append(')');
                }
                break;
            case ConditionalExpr cond:
                // PHP ternary: `(cond ? then : else)`, each branch numerically reconciled against its
                // sibling (#1761, the #1344 counterpart the other four code emitters already had).
                TypeRef? thenType = InferType(cond.Then);
                TypeRef? elseType = InferType(cond.Else);
                sb.Append('(');
                Write(cond.Condition, sb);
                sb.Append(" ? ");
                WriteReconciled(cond.Then, BranchReconciliation.Classify(thenType, elseType), sb);
                sb.Append(" : ");
                WriteReconciled(cond.Else, BranchReconciliation.Classify(elseType, thenType), sb);
                sb.Append(')');
                break;
            case CoalesceExpr co:
                // PHP null-coalescing operator: `($l ?? $r)`, each operand numerically reconciled.
                WriteCoalesce(co, sb);
                break;
            case MemberAccessExpr ma:
                WriteMemberAccess(ma, sb);
                break;
            case CallExpr call:
                WriteCall(call, sb);
                break;
            case MatchExpr m:
                // `raw matches /pat/` -> `(bool)preg_match('/pat/', $raw)`.
                // ReDoS note (#641): PCRE already bounds backtracking via `pcre.backtrack_limit` and
                // `pcre.recursion_limit` (set by default in PHP), so a catastrophic pattern fails the
                // match (preg_match returns false) rather than hanging — no extra guard is emitted; the
                // default-bounded behavior is documented in the `matches` reference.
                // When the neutral RegexMatchTimeoutMs key is set (#794/#812), PHP cannot honor a literal
                // per-call wall-clock timeout, so we annotate the match with the PCRE-limit substitute
                // (surfacing the author's budget) rather than silently dropping the key. Match semantics
                // are unchanged.
                sb.Append("(bool)preg_match('/").Append(EscapeRegex(m.Pattern)).Append("/', ");
                Write(m.Target, sb);
                if (_regexMatchTimeoutMs is { } ms)
                {
                    sb.Append(" /* regexMatchTimeoutMs=")
                      .Append(ms.ToString(System.Globalization.CultureInfo.InvariantCulture))
                      .Append("ms: PHP has no per-call wall-clock match timeout; matching is bounded via PCRE pcre.backtrack_limit/pcre.recursion_limit */");
                }

                sb.Append(')');
                break;
            case GuardExpr g:
                // The `when` condition is applied at the invariant/emit level; emit the body only.
                Write(g.Body, sb);
                break;
            case LetExpr let:
                WriteLet(let, sb);
                break;
            default:
                sb.Append("null /* unsupported expression */");
                break;
        }
    }

    private void WriteUnary(UnaryExpr un, StringBuilder sb)
    {
        if (un.Op == UnaryOp.Not)
        {
            // `!(operand)` — always parenthesize for safe precedence.
            sb.Append("!(");
            Write(un.Operand, sb);
            sb.Append(')');
            return;
        }

        // Negate: `-operand`; parenthesize a compound operand for safe precedence.
        sb.Append('-');
        if (un.Operand is IdentifierExpr or LiteralExpr or MemberAccessExpr or CallExpr)
        {
            Write(un.Operand, sb);
        }
        else
        {
            sb.Append('(');
            Write(un.Operand, sb);
            sb.Append(')');
        }
    }

    private void WriteBinary(BinaryExpr bin, StringBuilder sb, bool parenthesize)
    {
        // PHP has NO operator overloading, so a native operator on a runtime Decimal or a value
        // object is invalid — those lower to method calls (compareTo/equals/add/sub/mul/div, or the
        // VO's own add/subtract/multipliedBy/dividedBy). Plain primitives keep native operators.
        if (TryWriteValueBinary(bin, sb, parenthesize))
        {
            return;
        }

        if (parenthesize)
        {
            sb.Append('(');
        }

        if (IsStringConcat(bin))
        {
            // `String + String` is PHP string CONCATENATION (`.`), never the numeric `+` (which on
            // strings is a runtime TypeError and a phpstan `binaryOp.invalid`). A guard-narrowed
            // optional String operand still infers as optional — narrowing is validator-only and never
            // reaches TypeResolver.Infer — so each operand is written through WriteStringConcatOperand,
            // which coalesces an optional operand to a non-null string so the `.` site is never
            // `string|null` (#717 Bug 3, extended to the guarded-optional case in #787).
            WriteStringConcatOperand(bin.Left, sb);
            sb.Append(" . ");
            WriteStringConcatOperand(bin.Right, sb);
        }
        else if (IsIntDivision(bin))
        {
            sb.Append("intdiv(");
            WriteOperand(bin.Left, sb, EnumTypeName(bin.Right));
            sb.Append(", ");
            WriteOperand(bin.Right, sb, EnumTypeName(bin.Left));
            sb.Append(')');
        }
        else
        {
            WriteOperand(bin.Left, sb, EnumTypeName(bin.Right));
            sb.Append(' ').Append(OperatorOf(bin.Op)).Append(' ');
            WriteOperand(bin.Right, sb, EnumTypeName(bin.Left));
        }

        if (parenthesize)
        {
            sb.Append(')');
        }
    }

    /// <summary>
    /// True when a binary <c>+</c> is a PHP string concatenation, lowered to <c>.</c> rather than the
    /// numeric <c>+</c> (which between a string and any operand is a runtime <c>TypeError</c> and a
    /// phpstan <c>binaryOp.invalid</c>). At least one operand must be statically a <c>String</c> and the
    /// OTHER must be statically <em>stringable</em> (<see cref="IsStringableOperand"/>: a <c>String</c> or
    /// <c>Int</c>, which PHP's <c>.</c> coerces) — covering both <c>String + String</c> (e.g. a chained
    /// <c>street + ", " + city</c> — #717 Bug 3) and the mixed <c>String + Int</c> case in either operand
    /// order (e.g. <c>"Order #" + number</c> / <c>number + " items"</c> — #786). A guard-narrowed optional
    /// operand still infers as optional (narrowing is validator-only and never reaches
    /// <see cref="TypeResolver"/>), so optionals are admitted here and made non-null at the <c>.</c> site
    /// by <see cref="WriteStringConcatOperand"/>'s coalesce (#787). A non-stringable operand — an enum
    /// case, value object, or branded <c>Id</c> — is never routed to <c>.</c> (itself a
    /// <c>binaryOp.invalid</c>), and <c>Int + Int</c> keeps native <c>+</c> (neither side is a String).
    /// Decimal/value-object arithmetic is lowered to method calls by <see cref="TryWriteValueBinary"/>
    /// before reaching here.
    /// <para>
    /// Decided per binary node from each operand's <em>inferred</em> type, so a single mixed op in either
    /// order routes to <c>.</c>. A multi-op chain routes to <c>.</c> at every join regardless of which
    /// operand leads it: <see cref="TypeResolver"/>'s "String wins" rule infers any <c>+</c> with a String
    /// operand as <c>String</c> (#805), so an <b>Int-led</b> chain (e.g. <c>hours + ":" + minutes</c>)
    /// carries <c>String</c> forward — the inner <c>Int + String</c> infers <c>String</c>, so the outer
    /// <c>(…) + minutes</c> sees a String operand and stays on <c>.</c> too — matching the String-led chain.
    /// </para>
    /// </summary>
    private bool IsStringConcat(BinaryExpr bin)
    {
        if (bin.Op != BinaryOp.Add)
        {
            return false;
        }

        TypeRef? left = InferType(bin.Left);
        TypeRef? right = InferType(bin.Right);
        return (IsStringConcatOperand(left) || IsStringConcatOperand(right))
            && IsStringableOperand(left) && IsStringableOperand(right);
    }

    /// <summary>
    /// True when <paramref name="bin"/> is a plain <c>/</c> whose own inferred type is <c>Int</c> —
    /// Int/Int division reached via the plain-numeric fallback (neither operand is Decimal or a Koine
    /// value object, so <see cref="TryWriteValueBinary"/> already declined). PHP's native <c>/</c>
    /// promotes to <c>float</c> on any inexact division, but a Koine <c>Int</c> must stay whole — and
    /// because the emitted member is declared to return <c>int</c>/<c>?int</c> under
    /// <c>declare(strict_types=1)</c>, a bare <c>/</c> here is a hard runtime <c>TypeError</c>, not merely
    /// a silently wrong value. <c>intdiv()</c> is PHP's native truncating-integer-division primitive
    /// (truncates toward zero, operates on integers directly so it can't lose precision the way an
    /// intermediate-float <c>(int)</c> cast could near <c>PHP_INT_MAX</c>), matching the value-object
    /// scalar-divide rule already established (#938) and mirroring TypeScript's <c>Math.trunc</c> fix for
    /// the same defect class (#1558). Admits <c>IsOptional</c> too (#1598): a <b>guard-narrowed</b>
    /// <c>Int?</c> division still infers as optional here — narrowing is validator-only and never reaches
    /// <see cref="TypeResolver"/> — but the validator already guarantees the operand is provably present
    /// wherever this expression compiles, the same guarantee <see cref="TryWriteValueBinary"/>'s
    /// guarded-optional Decimal/value-object arithmetic already relies on (#787/#813); <c>intdiv()</c> and
    /// native <c>/</c> both accept the (guaranteed-present) <c>int</c> identically at this narrowed point,
    /// so admitting the optional case costs nothing while closing the #1587 gap it was otherwise still
    /// reachable through.
    /// </summary>
    private bool IsIntDivision(BinaryExpr bin)
        => bin.Op == BinaryOp.Div && InferType(bin) is { Name: "Int" };

    /// <summary>
    /// Writes one operand of a PHP string concatenation (<c>.</c>).
    ///
    /// <para>
    /// <b>Order of checks matters.</b> A <c>Bool</c>-typed operand is checked <em>first</em>,
    /// before the <c>BinaryExpr</c> guard, because a compound Boolean expression (e.g.
    /// <c>a &amp;&amp; b</c>) is both a <c>BinaryExpr</c> and a <c>Bool</c>. Routing it through
    /// <see cref="WriteBinary"/> would emit a raw PHP <c>bool</c> on the <c>.</c> site, which
    /// phpstan <c>--level max</c> rejects as <c>binaryOp.invalid</c>. The Bool case must win.
    /// </para>
    ///
    /// <para>
    /// A <c>Bool</c>-typed operand is lowered to a ternary <c>($expr ? 'true' : 'false')</c> —
    /// PHP's native bool→string coercion produces <c>"1"</c>/<c>""</c> for <c>true</c>/<c>false</c>,
    /// which diverges from C# (<c>"True"</c>/<c>"False"</c>) and TypeScript (<c>"true"</c>/<c>"false"</c>);
    /// the explicit ternary yields the canonical cross-target <c>"true"</c>/<c>"false"</c> strings (#806).
    /// <see cref="Write(Expr,StringBuilder)"/> adds inner parentheses when <paramref name="expr"/> is
    /// itself a composite, so the ternary condition is always correctly bounded.
    /// </para>
    ///
    /// <para>
    /// A nested string concatenation is already a non-null PHP string, so it is emitted via
    /// <see cref="WriteBinary"/> directly — wrapping it would produce a redundant <c>??</c>
    /// that phpstan rejects (<c>nullCoalesce.expr</c>).
    /// </para>
    ///
    /// <para>
    /// A guard-narrowed optional operand still infers as optional, so it is wrapped as
    /// <c>($expr ?? '')</c> to make the <c>.</c> site provably non-null. The validator's
    /// <c>OptionalDereference</c> check has already rejected any UNGUARDED optional in <c>+</c>,
    /// so the coalesce is a runtime no-op present only to satisfy phpstan (#787).
    /// </para>
    /// </summary>
    private void WriteStringConcatOperand(Expr expr, StringBuilder sb)
    {
        // Bool check MUST precede the BinaryExpr check: a compound Bool expression (e.g. `a && b`)
        // is a BinaryExpr, but routing it through WriteBinary yields a raw PHP bool on the `.` site
        // (phpstan binaryOp.invalid). Write(expr) wraps a BinaryExpr in parens, so the ternary
        // condition is always properly bounded regardless of the expr shape.
        // Optional Bool? is out of scope — it is excluded from IsStringableOperand and never reaches here.
        if (InferType(expr) is { Name: "Bool", IsOptional: false })
        {
            sb.Append('(');
            Write(expr, sb);
            sb.Append(" ? 'true' : 'false')");
            return;
        }

        // A nested string concatenation is already a non-null PHP string; emit it directly.
        if (expr is BinaryExpr nested)
        {
            WriteBinary(nested, sb, parenthesize: true);
            return;
        }

        if (InferType(expr) is { IsOptional: true })
        {
            sb.Append('(');
            Write(expr, sb);
            sb.Append(" ?? '')");
            return;
        }

        WriteOperand(expr, sb, enumHint: null);
    }

    /// <summary>
    /// Renders a binary expression whose operand(s) are a runtime <c>Decimal</c> or a value object,
    /// lowering it to method calls (PHP has no operator overloading). Returns <c>false</c> when both
    /// operands are plain primitives, leaving the native-operator path to the caller.
    /// </summary>
    private bool TryWriteValueBinary(BinaryExpr bin, StringBuilder sb, bool parenthesize)
    {
        TypeRef? left = InferType(bin.Left);
        TypeRef? right = InferType(bin.Right);

        // A value object exposes its OWN arithmetic methods (add/subtract/multipliedBy/dividedBy), so
        // when EITHER operand is one the value-object path must win — even when the OTHER operand is a
        // Decimal (e.g. `Money * 0.9`, where the `0.9` literal is a Decimal). Routing such a
        // `value-object × scalar` through the Decimal path below would wrap the value object in
        // `new \Koine\Runtime\Decimal($vo)` — a ctor that takes `string|int`, so a phpstan
        // `argument.type` error AND a wrong runtime value — instead of calling the VO's generated
        // `$vo->multipliedBy(...)` scalar op. Checking the value object FIRST routes it correctly
        // regardless of operand order (#717, Bug 2). A value-object-vs-raw-Decimal *comparison* never
        // reaches here — the semantic checker rejects it as IncomparableTypes — so the only VO
        // comparisons that arrive are VO-vs-same-VO, which the comparison arm already handles.
        // For ARITHMETIC (`+`/`-`/`*`/`/`) a guard-narrowed optional value-object operand still infers as
        // optional (narrowing is validator-only and never reaches TypeResolver), so it is admitted via
        // IsArithmeticValueObjectOperand — the validator GUARANTEES it is guarded (an unguarded optional
        // dereference in arithmetic is a compile error), so the lowered `$vo->add(...)` receiver is
        // provably non-null at the call site (phpstan narrows it from the enclosing `!== null` guard,
        // exactly as the native ternary did) (#813, the #787 deferred half). EQUALITY and COMPARISON keep
        // the strict non-optional gate: equality does NOT require a guard, so an optional operand may be
        // genuinely null and must NOT route to `$vo->equals(...)` (a `method.nonObject`); it stays on its
        // pre-existing path.
        bool routeValueObject = bin.Op is BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div
            ? IsArithmeticValueObjectOperand(left) || IsArithmeticValueObjectOperand(right)
            : IsArithmeticValueObject(left) || IsArithmeticValueObject(right);
        if (routeValueObject)
        {
            WriteValueObjectBinary(bin, left, right, sb, parenthesize);
            return true;
        }

        // Decimal arithmetic/comparison/equality. A guard-narrowed `Decimal?` operand still infers as
        // optional (narrowing is validator-only), so it is admitted here ONLY for the operators where
        // the validator GUARANTEES the optional is guarded — arithmetic (`+`/`-`/`*`/`/`, via
        // CheckArithmeticNullSafety) and relational comparison (`<`/`<=`/`>`/`>=`, which raise KOI0402
        // on an unguarded optional). For those, WriteAsDecimal / WriteReceiver coalesce the operand to
        // a non-null Decimal at the method site (a runtime no-op, since it is provably guarded), rather
        // than letting it fall back to a native operator on a runtime \Koine\Runtime\Decimal object —
        // invalid PHP (#787). EQUALITY (`==`/`!=`) is EXCLUDED: the validator does NOT require a guard
        // there, so an optional operand may be genuinely null at runtime, and coalescing it to
        // Decimal('0') would corrupt `null == 0` / `null == null` into a wrong `true`. Optional-Decimal
        // equality therefore keeps the strict both-non-optional gate and falls through to the native
        // null-distinguishing `===`/`!==` (its pre-#787 behaviour).
        bool routeDecimal = bin.Op is BinaryOp.Eq or BinaryOp.Neq
            // Either side a present Decimal and the other a present Int/Decimal: an Int operand is promoted
            // (`discountedTotal == 0`), because a native `===` against a Decimal OBJECT is always false.
            ? (IsDecimal(left) || IsDecimal(right)) && IsPresentNumber(left) && IsPresentNumber(right)
            : IsDecimalOperand(left) || IsDecimalOperand(right);
        if (routeDecimal)
        {
            // Whichever side is the Decimal is the receiver; the other operand is coerced to a Decimal.
            bool leftIsDecimal = IsDecimalOperand(left);
            Expr receiver = leftIsDecimal ? bin.Left : bin.Right;
            Expr operand = leftIsDecimal ? bin.Right : bin.Left;
            WriteDecimalBinary(bin.Op, receiver, operand, leftIsDecimal, sb, parenthesize);
            return true;
        }

        return false;
    }

    /// <summary>
    /// Lowers a binary op where one operand is a runtime <c>Decimal</c>. Comparisons go through
    /// <c>compareTo(...) OP 0</c>, equality through <c>equals(...)</c>, arithmetic through
    /// <c>add/sub/mul/div</c>. A non-Decimal operand is wrapped via <see cref="WriteAsDecimal"/>.
    /// </summary>
    private void WriteDecimalBinary(
        BinaryOp op, Expr receiver, Expr operand, bool receiverIsLeft, StringBuilder sb, bool parenthesize)
    {
        switch (op)
        {
            case BinaryOp.Eq:
            case BinaryOp.Neq:
                if (op == BinaryOp.Neq)
                {
                    sb.Append('!');
                }
                WriteReceiver(receiver, sb);
                sb.Append("->equals(");
                WriteAsDecimal(operand, sb);
                sb.Append(')');
                return;

            case BinaryOp.Lt:
            case BinaryOp.Le:
            case BinaryOp.Gt:
            case BinaryOp.Ge:
                // compareTo returns sign; keep the operator's orientation relative to the receiver.
                if (parenthesize)
                {
                    sb.Append('(');
                }
                WriteReceiver(receiver, sb);
                sb.Append("->compareTo(");
                WriteAsDecimal(operand, sb);
                sb.Append(") ").Append(CompareOperator(op, receiverIsLeft)).Append(" 0");
                if (parenthesize)
                {
                    sb.Append(')');
                }
                return;

            default:
                // Arithmetic: add/sub/mul/div. These are non-commutative for sub/div, so respect side.
                Expr left = receiverIsLeft ? receiver : operand;
                Expr right = receiverIsLeft ? operand : receiver;
                WriteAsDecimal(left, sb);
                sb.Append("->").Append(DecimalArithMethod(op)).Append('(');
                WriteAsDecimal(right, sb);
                sb.Append(')');
                return;
        }
    }

    /// <summary>
    /// Lowers a binary op where one operand is a value object that exposes arithmetic methods.
    /// VO+VO -&gt; <c>add</c>, VO-VO -&gt; <c>subtract</c>, VO*scalar -&gt; <c>multipliedBy</c>,
    /// VO/scalar -&gt; <c>dividedBy</c>, equality -&gt; <c>equals</c>, comparison -&gt; compare the
    /// underlying <c>amount</c> accessor (no comparison method is generated on the VO).
    /// </summary>
    private void WriteValueObjectBinary(
        BinaryExpr bin, TypeRef? left, TypeRef? right, StringBuilder sb, bool parenthesize)
    {
        // Prefer a strict (non-optional) value object as the receiver; only when neither side is a strict
        // VO (the both-guarded-optional arithmetic case) does an optional VO operand become the receiver.
        // This keeps the equality/comparison arms — only ever reached with a strict VO present — emitting
        // exactly as before, while letting `optionalMoney + optionalMoney` pick a (narrowed) receiver.
        bool leftIsVo = IsArithmeticValueObject(left)
            || (!IsArithmeticValueObject(right) && IsArithmeticValueObjectOperand(left));
        Expr vo = leftIsVo ? bin.Left : bin.Right;
        Expr other = leftIsVo ? bin.Right : bin.Left;

        switch (bin.Op)
        {
            case BinaryOp.Eq:
            case BinaryOp.Neq:
                if (bin.Op == BinaryOp.Neq)
                {
                    sb.Append('!');
                }
                WriteReceiver(vo, sb);
                sb.Append("->equals(");
                Write(other, sb);
                sb.Append(')');
                return;

            case BinaryOp.Add:
                // Receiver is the value object (whichever side it is on); the other operand is the
                // argument. Using bin.Left unconditionally would emit `1->add(...)` for a VO on the
                // right — a fatal PHP error.
                WriteReceiver(vo, sb);
                sb.Append("->add(");
                Write(other, sb);
                sb.Append(')');
                return;

            case BinaryOp.Sub:
                WriteReceiver(vo, sb);
                sb.Append("->subtract(");
                Write(other, sb);
                sb.Append(')');
                return;

            case BinaryOp.Mul:
                WriteReceiver(vo, sb);
                sb.Append("->multipliedBy(");
                WriteAsDecimal(other, sb);
                sb.Append(')');
                return;

            case BinaryOp.Div:
                WriteReceiver(vo, sb);
                sb.Append("->dividedBy(");
                WriteAsDecimal(other, sb);
                sb.Append(')');
                return;

            default:
                // Comparison: no comparison method is generated on the VO, so compare the underlying
                // Decimal `amount` accessor. Both operands are the same VO type here.
                if (parenthesize)
                {
                    sb.Append('(');
                }
                WriteReceiver(bin.Left, sb);
                sb.Append("->amount->compareTo(");
                WriteReceiver(bin.Right, sb);
                sb.Append("->amount) ").Append(CompareOperator(bin.Op, receiverIsLeft: true)).Append(" 0");
                if (parenthesize)
                {
                    sb.Append(')');
                }
                return;
        }
    }

    /// <summary>Writes an operand as a method receiver, parenthesizing a compound expression.</summary>
    private void WriteReceiver(Expr expr, StringBuilder sb)
    {
        // A guard-narrowed optional Decimal receiver still infers as optional, so coalesce it to a
        // non-null Decimal — otherwise the emitted `->equals(...)` / `->compareTo(...)` is a method
        // call on a `Decimal|null` (a phpstan `method.nonObject`). Safe and a runtime no-op for the
        // same reason as WriteAsDecimal's coalesce: only guarded (present) optionals reach emit. A
        // nested Decimal arithmetic sub-expression is already non-null, so it is left to the branch
        // below (wrapping it would be a redundant `??`) (#787).
        if (InferType(expr) is { Name: "Decimal", IsOptional: true } && expr is not BinaryExpr)
        {
            sb.Append('(');
            Write(expr, sb);
            sb.Append(@" ?? new \Koine\Runtime\Decimal('0'))");
            return;
        }

        if (expr is IdentifierExpr or MemberAccessExpr or CallExpr)
        {
            Write(expr, sb);
        }
        else
        {
            sb.Append('(');
            Write(expr, sb);
            sb.Append(')');
        }
    }

    /// <summary>
    /// Writes an operand coerced to a runtime <c>Decimal</c> expression. A Decimal operand is
    /// emitted as-is (a Decimal <em>literal</em> is parenthesised so it's a safe method receiver);
    /// an integer literal <c>n</c> becomes <c>new \Koine\Runtime\Decimal('n')</c>; any other (e.g.
    /// an <c>Int</c> member) is wrapped as <c>new \Koine\Runtime\Decimal(e)</c>.
    /// </summary>
    private void WriteAsDecimal(Expr expr, StringBuilder sb)
    {
        TypeRef? t = InferType(expr);

        if (IsDecimal(t))
        {
            // A Decimal LITERAL dispatches to WriteLiteral, which emits a bare
            // `new \Koine\Runtime\Decimal('n')`. When this arm's operand is the method RECEIVER (the
            // left operand of arithmetic), that construction must be parenthesised so
            // `(new \Koine\Runtime\Decimal('n'))->method()` parses on the documented PHP 8.1+ floor —
            // bare `new X(...)->m()` is PHP 8.4+-only syntax (#907, the IsDecimal-early-return sibling
            // of #815/#844's int-literal fix and #849's fallthrough fix). A Decimal MEMBER or nested
            // Decimal arithmetic sub-expression renders as a safe non-`new` receiver
            // (`$this->price->add(…)` / an already-parenthesised nested call), so it is written as-is.
            if (expr is LiteralExpr { Kind: LiteralKind.Decimal })
            {
                sb.Append('(');
                Write(expr, sb);
                sb.Append(')');
            }
            else
            {
                Write(expr, sb);
            }

            return;
        }

        // A guard-narrowed optional Decimal still infers as optional, so a bare operand would be a
        // `Decimal|null` at the method site (a phpstan `method.nonObject` / `argument.type`). A nested
        // Decimal/value-object arithmetic sub-expression already yields a non-null Decimal (it lowers
        // to add/sub/…), so it must NOT be coalesced — phpstan flags the redundant `??` as
        // `nullCoalesce.expr` — and is written directly. Otherwise coalesce to a non-null Decimal. Safe
        // and a runtime no-op because only guarded (present) optionals reach emit (#787).
        if (t is { Name: "Decimal", IsOptional: true })
        {
            if (expr is BinaryExpr)
            {
                Write(expr, sb);
            }
            else
            {
                sb.Append('(');
                Write(expr, sb);
                sb.Append(@" ?? new \Koine\Runtime\Decimal('0'))");
            }
            return;
        }

        if (expr is LiteralExpr { Kind: LiteralKind.Int } lit)
        {
            // Parenthesise the construction so `(new \Koine\Runtime\Decimal('n'))->method()`
            // parses on the documented PHP 8.1+ floor. Without parentheses, bare
            // `new X(...)->m()` is PHP 8.4+-only syntax. Wrapping uniformly (both receiver and
            // argument positions) is harmless: extra parentheses around an argument are valid PHP
            // and phpstan accepts them; the receiver case is the one that actually requires them.
            sb.Append(@"(new \Koine\Runtime\Decimal('").Append(lit.Text).Append("'))");
            return;
        }

        // Parenthesise the construction so `(new \Koine\Runtime\Decimal(expr))->method()` parses on
        // the documented PHP 8.1+ floor — same rationale as the int-literal arm above. This fallthrough
        // covers e.g. an Int member (`$this->quantity`), which becomes the method RECEIVER when it's
        // the left operand of arithmetic; without the parens, bare `new X(...)->m()` is PHP 8.4+-only
        // syntax (#849, sibling of #815/#844's int-literal fix).
        sb.Append(@"(new \Koine\Runtime\Decimal(");
        Write(expr, sb);
        sb.Append("))");
    }

    /// <summary>True when <paramref name="expr"/> infers as a present (non-optional) value.</summary>
    internal bool IsPresentValue(Expr expr) => InferType(expr) is { IsOptional: false };

    private TypeRef? InferType(Expr expr) => _resolver.Infer(expr, EffectiveScope());

    private static bool IsPresentNumber(TypeRef? t) => t is { Name: "Decimal" or "Int", IsOptional: false };

    private static bool IsDecimal(TypeRef? t) => t is { Name: "Decimal", IsOptional: false };

    // A String operand of a `+`, regardless of optionality: a guard-narrowed `String?` still infers as
    // optional but must still route to PHP string concatenation (`.`). The non-null guarantee at the
    // `.` site comes from WriteStringConcatOperand's coalesce, not from this predicate (#787).
    private static bool IsStringConcatOperand(TypeRef? t) => t is { Name: "String" };

    // A Decimal operand of an arithmetic/comparison op, regardless of optionality: a guard-narrowed
    // `Decimal?` still infers as optional but must still route to the runtime Decimal method path. The
    // non-null guarantee at the receiver/argument site comes from WriteAsDecimal / WriteReceiver (#787).
    private static bool IsDecimalOperand(TypeRef? t) => t is { Name: "Decimal" };

    /// <summary>
    /// True when a type is a valid operand of PHP's <c>.</c> string-concatenation operator — a closed
    /// allow-list of <c>String</c>, <c>Int</c>, and non-optional <c>Bool</c>. <c>String</c> and
    /// <c>Int</c> are coerced without a cast; <c>Bool</c> is admitted only when non-optional because
    /// it is lowered to a <c>($expr ? 'true' : 'false')</c> ternary by
    /// <see cref="WriteStringConcatOperand"/> (#806) — the ternary renders the canonical cross-target
    /// <c>"true"</c>/<c>"false"</c> strings that PHP's native bool→string coercion (<c>"1"</c>/<c>""</c>)
    /// would mangle. Optional <c>Bool?</c> is deliberately excluded (a future narrowing extension).
    /// Enums, value objects, and branded <c>Id</c>s are excluded (no <c>__toString</c> → <c>.</c> is a
    /// phpstan <c>binaryOp.invalid</c>). <c>Decimal</c> is also absent because a <c>Decimal</c> operand
    /// is intercepted by <see cref="TryWriteValueBinary"/> before string-concat routing runs.
    /// An OPTIONAL <c>String</c>/<c>Int</c> IS admitted (a guard-narrowed operand still infers as
    /// optional); <see cref="WriteStringConcatOperand"/> coalesces it to a non-null value at the
    /// <c>.</c> site so phpstan never sees a nullable operand (#787).
    /// </summary>
    private static bool IsStringableOperand(TypeRef? t)
        => t is { Name: "String" or "Int" }
        || t is { Name: "Bool", IsOptional: false };

    /// <summary>
    /// True when the type is a value object (or quantity) that exposes arithmetic methods — i.e. a
    /// declared <c>value</c>/<c>quantity</c>. (ID value objects do not get arithmetic.)
    /// </summary>
    private bool IsArithmeticValueObject(TypeRef? t)
    {
        if (t is null || t.IsOptional)
        {
            return false;
        }

        return _index.Classify(t.Qualifier ?? _resolver.Context, t.Name) == TypeKind.Value;
    }

    /// <summary>
    /// True when the type is a value object that exposes arithmetic methods, <b>regardless of
    /// optionality</b> — the operand-shaped sibling of <see cref="IsArithmeticValueObject"/>. A
    /// guard-narrowed optional value object still infers as optional (narrowing is validator-only), but
    /// in an arithmetic position the validator guarantees it is guarded, so it must still route to the
    /// VO method path; the non-null guarantee at the <c>add</c>/<c>subtract</c>/… site comes from the
    /// enclosing guard (phpstan narrows it), not from this predicate. Used only for the arithmetic
    /// operators — equality/comparison stay on the strict non-optional predicate (#813).
    /// </summary>
    private bool IsArithmeticValueObjectOperand(TypeRef? t) =>
        t is not null && _index.Classify(t.Qualifier ?? _resolver.Context, t.Name) == TypeKind.Value;

    /// <summary>The comparison operator to place after <c>compareTo(...)</c>, oriented to the receiver.</summary>
    private static string CompareOperator(BinaryOp op, bool receiverIsLeft)
    {
        BinaryOp effective = receiverIsLeft ? op : Mirror(op);
        return effective switch
        {
            BinaryOp.Lt => "<",
            BinaryOp.Le => "<=",
            BinaryOp.Gt => ">",
            BinaryOp.Ge => ">=",
            _ => "?"
        };
    }

    /// <summary>Mirrors a comparison when the Decimal receiver is on the right-hand side.</summary>
    private static BinaryOp Mirror(BinaryOp op) => op switch
    {
        BinaryOp.Lt => BinaryOp.Gt,
        BinaryOp.Le => BinaryOp.Ge,
        BinaryOp.Gt => BinaryOp.Lt,
        BinaryOp.Ge => BinaryOp.Le,
        _ => op
    };

    private static string DecimalArithMethod(BinaryOp op) => op switch
    {
        BinaryOp.Add => "add",
        BinaryOp.Sub => "sub",
        BinaryOp.Mul => "mul",
        BinaryOp.Div => "div",
        _ => throw new InvalidOperationException($"Not a Decimal arithmetic operator: {op}")
    };

    private void WriteOperand(Expr expr, StringBuilder sb, string? enumHint)
    {
        switch (expr)
        {
            case IdentifierExpr id:
                WriteIdentifier(id.Name, sb, enumHint);
                break;
            case BinaryExpr bin:
                // Sub-expression in operand position keeps its parentheses (cheap, always-correct).
                WriteBinary(bin, sb, parenthesize: true);
                break;
            default:
                Write(expr, sb);
                break;
        }
    }

    private void WriteLet(LetExpr let, StringBuilder sb)
    {
        // `let x = e1, y = e2 in body` -> nested immediately-invoked closures:
        //   (fn($x) => (fn($y) => <body>)(e2))(e1)
        var pushed = new List<string>();
        var argValues = new List<Expr>();

        foreach (LetBinding b in let.Bindings)
        {
            var camel = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(b.Name));
            sb.Append("(fn($").Append(camel).Append(") => ");
            argValues.Add(b.Value);
            PushLocal(b.Name, _resolver.Infer(b.Value, EffectiveScope()));
            pushed.Add(b.Name);
        }

        Write(let.Body, sb);

        // Close each closure and apply it to its argument, innermost (last binding) first.
        for (var i = let.Bindings.Count - 1; i >= 0; i--)
        {
            sb.Append(")(");
            Write(argValues[i], sb);
            sb.Append(')');
        }

        for (var i = pushed.Count - 1; i >= 0; i--)
        {
            PopLocal(pushed[i]);
        }
    }

    private void WriteIdentifier(string name, StringBuilder sb, string? enumHint = null)
    {
        // (1) Local (lambda/command/factory parameter, let binding): $camelCase.
        if (_locals.IsLocal(name))
        {
            sb.Append('$').Append(PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(name)));
            return;
        }

        // (2) Nullary value builtin such as `now` (unless shadowed by a real member). Without this
        // the bare identifier falls through to (6) and renders an undefined `$now` (issue #395).
        if (BuiltinOps.IsNullaryValueOp(name) && !_memberNames.Contains(name)
            && NullaryValueOpsPhp.TryGetValue(name, out var php))
        {
            sb.Append(php);
            return;
        }

        // (3) Enum member reference -> EnumName::UPPER_SNAKE. Owners are scoped to what's visible
        // from this translator's own context (#1739) so an enum only reachable through an
        // unrelated context can't win the last-write-wins fallback.
        if (!_memberNames.Contains(name))
        {
            IReadOnlyList<string> owners = _index.EnumsDeclaring(_resolver.Context, name);
            if (owners.Count > 0)
            {
                var hint = enumHint ?? _expectedEnum;
                var enumType = hint is not null && owners.Contains(hint)
                    ? hint
                    : owners.Count == 1
                        ? owners[0]
                        : _enumMemberToType.TryGetValue(name, out var fallback) && owners.Contains(fallback)
                            ? fallback
                            : owners[0];
                sb.Append(PhpNaming.ClassName(enumType)).Append("::").Append(PhpNaming.ConstName(name));
                return;
            }
        }

        // (4) Member of the enclosing type: `$this->camel` (or `$<receiver>->camel`) in a body,
        // `$camel` in a constructor/invariant (where the member is still the local parameter, not yet
        // a field). The receiver is `this` by default; a custom receiver (e.g. `src` for a read-model
        // projection) is set via the constructor parameter.
        if (_memberNames.Contains(name))
        {
            var camel = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(name));

            // A DERIVED (computed) member is emitted as a getter METHOD (see EmitValueObject /
            // EmitEntity), so a reference to it is a method CALL, not a property access — emitting
            // `$x->camel` would fatally read an undefined property in PHP. In Property mode the call
            // roots at the configured receiver (`$this`, `$target`, `$src`); in Parameter mode
            // (constructor/invariant) the stored siblings are bare params, but the computed getter
            // must still be called on the instance under construction (`$this`).
            if (IsDerivedMember(name))
            {
                var receiver = _mode == NameMode.Property ? _memberReceiver : "this";
                sb.Append('$').Append(receiver).Append("->").Append(camel).Append("()");
                return;
            }

            if (_mode == NameMode.Property)
            {
                sb.Append('$').Append(_memberReceiver).Append("->").Append(camel);
            }
            else
            {
                sb.Append('$').Append(camel);
            }
            return;
        }

        // (5) An enum *type* reference (the qualifier of `OrderStatus.Draft`): the PascalCase class.
        if (_index.Classify(_resolver.Context, name) == TypeKind.Enum)
        {
            sb.Append(PhpNaming.ClassName(name));
            return;
        }

        // (6) Unknown identifier: emit as $camelCase (best effort).
        sb.Append('$').Append(PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(name)));
    }

    /// <summary>
    /// True when the named in-scope member is <b>derived</b> — its initializer references a sibling
    /// member — so the emitter renders it as a getter method (and a reference must be a call). Uses
    /// the same <see cref="MemberAnalysis.IsDerived"/> the value-object/entity emitters use, over the
    /// translator's in-scope members, so classification stays identical to how the member was emitted.
    /// </summary>
    private bool IsDerivedMember(string name) =>
        _membersByName.TryGetValue(name, out Member? member)
        && MemberAnalysis.IsDerived(member, _memberNames);

    /// <summary>
    /// True when <paramref name="memberName"/> is a <b>derived</b> (computed) member of the named
    /// value/entity type <paramref name="targetType"/> — so that type's emitter renders it as a getter
    /// method and a reference reached through the target (e.g. a fold lambda body) must be a method
    /// call. Resolves the target type the same way the member-type lookup does (context-aware, then a
    /// global fallback) and classifies over that type's <em>own</em> members with the shared
    /// <see cref="MemberAnalysis.IsDerived"/>, so the verdict stays identical to how the member was
    /// emitted on the target class.
    /// </summary>
    private bool IsDerivedMemberOf(TypeRef targetType, string memberName)
    {
        // Resolve the target type the same context-then-global way the member-type lookup that gated
        // entry into this branch did (mirrors ReadModelSourceMembers and the validator's resolution).
        var context = targetType.Qualifier ?? _resolver.Context;
        if ((context is null || !_index.TryGetDeclIn(context, targetType.Name, out TypeDecl decl))
            && !_index.TryGetDecl(targetType.Name, out decl))
        {
            return false;
        }

        IReadOnlyList<Member> members = decl switch
        {
            ValueObjectDecl v => v.Members,
            EntityDecl e => e.Members,
            _ => Array.Empty<Member>()
        };

        Member? member = members.FirstOrDefault(m => m.Name == memberName);
        return member is not null
            && MemberAnalysis.IsDerived(member, members.Select(m => m.Name).ToHashSet(StringComparer.Ordinal));
    }

    private void WriteMemberAccess(MemberAccessExpr ma, StringBuilder sb)
    {
        // Qualified enum-member access: `OrderStatus::Cancelled` -> `OrderStatus::CANCELLED`.
        if (ma.Target is IdentifierExpr qualifier && !_memberNames.Contains(qualifier.Name)
            && !_locals.IsLocal(qualifier.Name) && _index.Classify(_resolver.Context, qualifier.Name) == TypeKind.Enum)
        {
            sb.Append(PhpNaming.ClassName(qualifier.Name)).Append("::")
              .Append(PhpNaming.ConstName(ma.MemberName));
            return;
        }

        var target = new StringBuilder();
        Write(ma.Target, target);
        var t = target.ToString();

        // Determine whether the target is a String type (to pick strlen vs count).
        TypeRef? targetType = _resolver.Infer(ma.Target, EffectiveScope());
        bool isString = targetType?.Name == "String";

        // A user type that declares a member named after a built-in member-op (isEmpty/trim/…)
        // shadows the op shortcut — emit a plain property access, exactly mirroring the #605
        // semantic resolution one layer down. Without this, a field named e.g. `isEmpty` would
        // resolve correctly yet still emit `count($t) === 0`, which is wrong PHP (#672).
        if (targetType is not null
            && _index.TryGetMemberType(targetType.Qualifier ?? _resolver.Context, targetType.Name, ma.MemberName, out _))
        {
            sb.Append(t).Append("->")
              .Append(PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(ma.MemberName)));

            // A DERIVED (computed) member of the target type is emitted as a getter METHOD (see
            // EmitValueObject / EmitEntity), so a reference reached THROUGH the target — e.g. a fold
            // lambda body `$l->payable` — must be a method CALL `$l->payable()`, never a property read
            // (an undefined property under strict_types, a phpstan --level max `property.notFound`).
            // This is the `array_map`/fold-lambda counterpart of the #615 read-model projection fix and
            // of WriteIdentifier's own stored-vs-derived rule for the enclosing type's members (#717).
            if (IsDerivedMemberOf(targetType, ma.MemberName))
            {
                sb.Append("()");
            }
            return;
        }

        switch (ma.MemberName)
        {
            case "isEmpty":
                sb.Append("count(").Append(t).Append(") === 0");
                return;
            case "isNotEmpty":
                sb.Append("count(").Append(t).Append(") !== 0");
                return;
            case "count":
                sb.Append("count(").Append(t).Append(')');
                return;
            case "length":
                // String length uses strlen(); array/collection uses count().
                if (isString)
                {
                    sb.Append("strlen(").Append(t).Append(')');
                }
                else
                {
                    sb.Append("count(").Append(t).Append(')');
                }
                return;
            case "trim":
                sb.Append("trim(").Append(t).Append(')');
                return;
            case "lower":
                sb.Append("strtolower(").Append(t).Append(')');
                return;
            case "upper":
                sb.Append("strtoupper(").Append(t).Append(')');
                return;
            case "isBlank":
                // Empty string or whitespace-only.
                sb.Append("(trim(").Append(t).Append(") === '')");
                return;
            case "isPresent":
                sb.Append(t).Append(" !== null");
                return;
            case "isNone":
            case "isAbsent":
                sb.Append(t).Append(" === null");
                return;
            default:
                // Fallthrough: `$target->camelMember` — treat as a PHP object property.
                var member = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(ma.MemberName));
                // If target is a local/var, use -> ; if it's already a $this-> or function call, -> as well.
                sb.Append(t).Append("->").Append(member);
                return;
        }
    }

    private void WriteCall(CallExpr call, StringBuilder sb)
    {
        var target = new StringBuilder();
        Write(call.Target, target);
        var t = target.ToString();

        // Determine if the target is a string type (to pick str_contains vs in_array).
        TypeRef? targetType = _resolver.Infer(call.Target, EffectiveScope());
        bool isStringTarget = targetType?.Name == "String";

        switch (call.Method)
        {
            case "startsWith":
                sb.Append("str_starts_with(").Append(t).Append(", ");
                Write(call.Args[0], sb);
                sb.Append(')');
                return;
            case "endsWith":
                sb.Append("str_ends_with(").Append(t).Append(", ");
                Write(call.Args[0], sb);
                sb.Append(')');
                return;
            case "contains":
                if (isStringTarget)
                {
                    // String membership: str_contains($str, $needle).
                    sb.Append("str_contains(").Append(t).Append(", ");
                    Write(call.Args[0], sb);
                    sb.Append(')');
                }
                else
                {
                    // Collection membership: in_array($needle, $arr, true) — strict.
                    sb.Append("in_array(");
                    Write(call.Args[0], sb);
                    sb.Append(", ").Append(t).Append(", true)");
                }
                return;
            case "all":
                sb.Append("array_reduce(").Append(t).Append(", ");
                WriteReduceLambda(call, sb, "&&", "true");
                sb.Append(')');
                return;
            case "any":
                sb.Append("array_reduce(").Append(t).Append(", ");
                WriteReduceLambda(call, sb, "||", "false");
                sb.Append(')');
                return;
            case "none":
                sb.Append("!array_reduce(").Append(t).Append(", ");
                WriteReduceLambda(call, sb, "||", "false");
                sb.Append(')');
                return;
            case "min":
                WriteMinMax(call, t, sb, isMin: true);
                return;
            case "max":
                WriteMinMax(call, t, sb, isMin: false);
                return;
            case "sum":
                WriteSum(call, t, sb);
                return;
            case "distinctBy":
                WriteDistinctBy(call, t, sb);
                return;
            default:
                // A spec call (#2132): `o.isLarge()` invokes a declared spec on a subject of the spec's
                // target type, which emits as `<Ctx>Specifications::isLarge($subject)`.
                if (call.Args.Count == 0
                    && targetType is { } receiverType
                    && _index.TryGetSpec(receiverType.Name, call.Method, out SpecDecl spec))
                {
                    var specCtx = receiverType.Qualifier ?? Context ?? "";
                    if (_index.TryGetDecl(specCtx, receiverType.Name, out TypeDecl targetDecl))
                    {
                        specCtx = _index.DeclaringContextOf(targetDecl) is { Length: > 0 } owner ? owner : specCtx;
                    }

                    sb.Append(PhpNaming.ToPascalCase(specCtx)).Append("Specifications::")
                      .Append(PhpNaming.MethodName("is" + PhpEmitter.SpecPredicateSubject(PhpNaming.ToPascalCase(spec.Name))))
                      .Append('(').Append(t).Append(')');
                    return;
                }

                // Unreachable for a validated model (every call is a builtin or a declared spec).
                throw new NotSupportedException($"PHP emitter has no lowering for call '{call.Method}'.");
        }
    }

    /// <summary>
    /// Writes an <c>fn($carry, $item) =&gt; $carry &lt;op&gt; &lt;predicate&gt;, &lt;seed&gt;</c>
    /// inline for <c>array_reduce</c>-based all/any/none.
    /// </summary>
    private void WriteReduceLambda(CallExpr call, StringBuilder sb, string op, string seed)
    {
        if (call.Args is not [LambdaExpr lambda])
        {
            sb.Append("fn($carry, $item) => null /* expected lambda */, ").Append(seed);
            return;
        }

        // Unconditional push/pop: the shadow stack restores whatever the parameter shadowed — an outer
        // `let`/parameter of the same name keeps BOTH its presence and its own type once the lambda
        // closes. The old name-only `wasPresent` guard preserved the name but left the parameter's
        // element type overwriting the outer binding's (#1497).
        TypeRef? element = TypeResolver.ElementOf(_resolver.Infer(call.Target, EffectiveScope()));
        PushLocal(lambda.Parameter, element);

        var param = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(lambda.Parameter));
        sb.Append("fn($carry, $").Append(param).Append(") => $carry ").Append(op).Append(' ');

        var body = new StringBuilder();
        Write(lambda.Body, body);
        sb.Append(body);

        PopLocal(lambda.Parameter);

        sb.Append(", ").Append(seed);
    }

    /// <summary>
    /// Lowers a <c>.sum(p =&gt; body)</c> call.
    /// When the projected element type is a bare <c>Int</c>, PHP's <c>array_sum</c> is used.
    /// For <c>Decimal</c> or value-object projections the runtime
    /// <c>\Koine\Runtime\Decimal::sum</c> is used (guards empty collection).
    /// </summary>
    private void WriteSum(CallExpr call, string target, StringBuilder sb)
    {
        TypeRef? selectorType = InferSelectorType(call);
        var mapped = RenderArrayMap(call, target);
        if (selectorType?.Name == "Int")
        {
            sb.Append("array_sum(").Append(mapped).Append(')');
        }
        else
        {
            sb.Append(@"\Koine\Runtime\Decimal::sum(").Append(mapped).Append(')');
        }
    }

    /// <summary>
    /// Lowers a <c>.min(p =&gt; body)</c> / <c>.max(p =&gt; body)</c> call.
    /// When the projected element type is a bare <c>Int</c>, PHP's builtin <c>min</c>/<c>max</c> is
    /// used (integer-exact — parity with the <c>Int</c> branch of <see cref="WriteSum"/>); the
    /// <c>Decimal</c> runtime helper would call <c>compareTo()</c> on raw ints (a fatal at runtime,
    /// <c>argument.type</c> under phpstan). The empty case is guarded so it raises the same
    /// <c>DomainInvariantViolationException</c> the <c>Decimal::min/max</c> helper (and the
    /// C#/TypeScript/Python targets) use — keeping the empty-min/max contract element-type-agnostic —
    /// and the guard also narrows the mapped array to non-empty so <c>phpstan --level max</c> types the
    /// builtin as <c>int</c> rather than <c>int|false</c>. For <c>Decimal</c> or value-object
    /// projections the runtime <c>\Koine\Runtime\Decimal::min/max</c> is kept (it guards empty itself).
    /// </summary>
    private void WriteMinMax(CallExpr call, string target, StringBuilder sb, bool isMin)
    {
        TypeRef? selectorType = InferSelectorType(call);
        var mapped = RenderArrayMap(call, target);
        var op = isMin ? "min" : "max";
        if (selectorType?.Name == "Int")
        {
            var rule = $"cannot take {op} of an empty collection (no value)";
            sb.Append("(fn($__xs) => $__xs === [] ? throw new \\Koine\\Runtime\\DomainInvariantViolationException('collection', '")
              .Append(rule).Append("') : ").Append(op).Append("($__xs))(").Append(mapped).Append(')');
        }
        else
        {
            sb.Append(@"\Koine\Runtime\Decimal::").Append(op).Append('(').Append(mapped).Append(')');
        }
    }

    /// <summary>
    /// <c>distinctBy</c> — "every projection is distinct", the PHP counterpart of C#'s
    /// <c>.Select(selector).Distinct().Count() == .Count</c>. <c>array_unique</c> defaults to
    /// <c>SORT_STRING</c>, which compares elements by their string cast <c>(string)$elem</c>; a
    /// value-object / branded-Id / entity selector projects to a class with no <c>__toString</c>,
    /// so the cast throws a fatal PHP <c>Error</c> at runtime (issue #676 for value objects, #687 for
    /// entities — the PHP counterpart of the TypeScript #609 fix). For any of those — value-like,
    /// entity, or <c>Decimal</c> — we therefore count distinct projections structurally via the
    /// generated <c>equals(self $other)</c> (entities carry it just like value objects) — keeping each
    /// value's first occurrence (O(n²), like the TS <c>structuralEquals</c> fold; invariant collections
    /// are small). A primitive selector (<c>string</c>/<c>int</c>/<c>bool</c>) already dedupes by value
    /// under <c>array_unique</c>, so it keeps the faster path.
    /// </summary>
    private void WriteDistinctBy(CallExpr call, string target, StringBuilder sb)
    {
        var mapped = RenderArrayMap(call, target);
        TypeRef? selectorType = InferSelectorType(call);

        // A value object, branded Id, or entity selector all project to a class without `__toString`,
        // so all three must dedupe structurally via `equals()` rather than string-cast under
        // `array_unique`. `IsValueLike` covers value objects + Ids; `IsUserType` adds entities; their
        // union (plus Decimal, whose runtime class also exposes `equals()`) is the structural set.
        bool isStructural = _resolver.IsValueLike(selectorType)
            || _resolver.IsUserType(selectorType)
            || selectorType?.Name == "Decimal";
        if (isStructural)
        {
            // The generated `equals(self $other)` is non-nullable, so an optional selector (whose
            // projection puts PHP `null`s into the mapped array) must guard null first: two nulls are
            // equal, a null and a value are not. This mirrors C#'s `.Distinct()`, which dedupes nulls
            // rather than crashing on them.
            var equalsPredicate = selectorType!.IsOptional
                ? "fn($__y) => $__x === null ? $__y === null : ($__y !== null && $__y->equals($__x))"
                : "fn($__y) => $__y->equals($__x)";

            // Bind the mapped array once, then keep an element only when it is the first occurrence
            // of its value under structural `equals()` — `array_key_first(array_filter(...))` is the
            // PHP analogue of TS's `findIndex(... structuralEquals ...) === i`.
            sb.Append("(fn($__xs) => count(array_filter($__xs, fn($__x, $__i) => ")
              .Append("array_key_first(array_filter($__xs, ").Append(equalsPredicate).Append(")) === $__i, ")
              .Append("ARRAY_FILTER_USE_BOTH)) === count($__xs))(").Append(mapped).Append(')');
        }
        else
        {
            sb.Append("count(array_unique(").Append(mapped).Append(")) === count(").Append(target).Append(')');
        }
    }

    /// <summary>
    /// Infers the type produced by the lambda body inside a <c>sum</c>/<c>min</c>/<c>max</c>
    /// call. Mirrors the identical method in <see cref="Python.PythonExpressionTranslator"/>.
    /// </summary>
    private TypeRef? InferSelectorType(CallExpr call)
    {
        TypeScope scope = EffectiveScope();
        TypeRef? element = TypeResolver.ElementOf(_resolver.Infer(call.Target, scope));
        if (element is not null && call.Args is [LambdaExpr lambda])
        {
            return _resolver.Infer(lambda.Body, scope.With(lambda.Parameter, KoineType.From(element, _index)));
        }

        return null;
    }

    /// <summary>
    /// Renders <c>array_map(fn($param) =&gt; body, $target)</c> for collection projections.
    /// The lambda parameter is pushed as a local while its body is written.
    /// </summary>
    private string RenderArrayMap(CallExpr call, string target)
    {
        if (call.Args is not [LambdaExpr lambda])
        {
            return "null /* expected lambda */";
        }

        // Unconditional push/pop — see WriteReduceLambda: the shadow stack restores both the outer
        // binding's presence AND its type, so the name-only `wasPresent` guard (which leaked the
        // element type into the outer binding) is no longer needed (#1497).
        TypeRef? element = TypeResolver.ElementOf(_resolver.Infer(call.Target, EffectiveScope()));
        PushLocal(lambda.Parameter, element);

        var param = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(lambda.Parameter));
        var body = new StringBuilder();
        Write(lambda.Body, body);

        PopLocal(lambda.Parameter);

        return $"array_map(fn(${param}) => {body}, {target})";
    }

    private static void WriteLiteral(LiteralExpr lit, StringBuilder sb)
    {
        switch (lit.Kind)
        {
            case LiteralKind.Int:
                sb.Append(lit.Text);
                break;
            case LiteralKind.Bool:
                // Koine `true`/`false` -> PHP `true`/`false` (lowercase).
                sb.Append(lit.Text == "true" ? "true" : "false");
                break;
            case LiteralKind.Decimal:
                // A Decimal literal is constructed from its exact textual form (money-safe, never float).
                sb.Append(@"new \Koine\Runtime\Decimal('").Append(lit.Text).Append("')");
                break;
            case LiteralKind.String:
                sb.Append(StringLiteral(lit.Text));
                break;
        }
    }

    /// <summary>
    /// Escapes a regex pattern for use inside a PHP single-quoted PCRE delimiter pattern
    /// <c>'/pattern/'</c>. Escapes single quotes and backslashes.
    /// </summary>
    private static string EscapeRegex(string pattern)
    {
        var sb = new StringBuilder(pattern.Length + 2);
        foreach (var c in pattern)
        {
            switch (c)
            {
                case '\'':
                    sb.Append("\\'");
                    break;
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '/':
                    // Escape the PCRE delimiter so a `/` in the pattern doesn't close `/.../` early.
                    sb.Append("\\/");
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// A PHP <em>single-quoted</em> string literal for an emitted expression. Single quotes are used
    /// so a <c>$</c> in the literal is reproduced verbatim instead of being interpolated as a PHP
    /// variable — double-quoted PHP turns <c>"$word"</c> into a reference to <c>$word</c>, yielding the
    /// wrong runtime value and a phpstan level-max failure. Inside single quotes only <c>\</c> and
    /// <c>'</c> are special, so just those are escaped (backslash first); every other character —
    /// including <c>$</c>, <c>"</c> and embedded control characters — is emitted as-is. Matches the
    /// Decimal/regex literal arms, the runtime, and the <c>RuleLiteral</c> fix for invariant/requires
    /// messages (#616); this is the sibling fix for the expression path (#655).
    /// </summary>
    private static string StringLiteral(string s) =>
        "'" + s.Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    private static bool TryBoolLiterals(ConditionalExpr c, out bool whenTrue)
    {
        whenTrue = false;
        if (c.Then is LiteralExpr { Kind: LiteralKind.Bool } t
            && c.Else is LiteralExpr { Kind: LiteralKind.Bool } e
            && t.Text != e.Text)
        {
            whenTrue = t.Text == "true";
            return true;
        }
        return false;
    }

    private static string OperatorOf(BinaryOp op) => op switch
    {
        BinaryOp.Or => "||",
        BinaryOp.And => "&&",
        BinaryOp.Eq => "===",
        BinaryOp.Neq => "!==",
        BinaryOp.Lt => "<",
        BinaryOp.Le => "<=",
        BinaryOp.Gt => ">",
        BinaryOp.Ge => ">=",
        BinaryOp.Add => "+",
        BinaryOp.Sub => "-",
        BinaryOp.Mul => "*",
        BinaryOp.Div => "/",
        _ => "?"
    };
}
