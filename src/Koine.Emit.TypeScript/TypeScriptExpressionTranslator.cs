using System.Text;
using Koine.Compiler.Ast;

namespace Koine.Compiler;

/// <summary>
/// Translates the target-agnostic <see cref="Expr"/> sublanguage into TypeScript expression
/// source, the TS counterpart of <see cref="CSharp.CSharpExpressionTranslator"/>. Member
/// identifiers render as <c>this.&lt;camelCase&gt;</c> (a TS instance property has no
/// parameter/property split — fields ARE the constructor parameters), command/factory
/// parameters and lambda/let bindings render verbatim (camelCase), and enum members render as
/// the string-literal member object access (<c>EnumName.Member</c>). Regex <c>matches</c>
/// lowers to <c>RegExp.test</c>, <c>sum</c>/folds to <c>reduce</c>, and <c>let…in</c> to an IIFE.
/// </summary>
internal sealed class TypeScriptExpressionTranslator
{
    /// <summary>How a member identifier should be rendered.</summary>
    public enum NameMode
    {
        /// <summary>Constructor/invariant context: a member renders as its bare parameter (camelCase).</summary>
        Parameter,
        /// <summary>Instance-body context (getters, commands): a member renders as <c>this.&lt;camelCase&gt;</c>.</summary>
        Property
    }

    private NameMode _mode = NameMode.Property;

    /// <summary>TS rendering for each nullary value builtin (e.g. <c>now</c> -&gt; <c>Instant.now()</c>).</summary>
    private static readonly IReadOnlyDictionary<string, string> NullaryValueOpsTypeScript =
        new Dictionary<string, string>(StringComparer.Ordinal) { ["now"] = "Instant.now()" };

    private static readonly IReadOnlyDictionary<string, Expr> NoSpecs = new Dictionary<string, Expr>();

    private readonly ModelIndex _index;
    private readonly TypeResolver _resolver;
    private readonly TypeScriptTypeMapper _typeMapper;
    private readonly TypeScope _scope;
    private readonly ISet<string> _memberNames;
    private readonly IReadOnlyDictionary<string, Expr> _specBodies;
    private readonly HashSet<string> _inliningSpecs = new(StringComparer.Ordinal);
    private readonly IReadOnlyDictionary<string, string> _enumMemberToType;

    /// <summary>
    /// A derived member's defining expression, plus the enum type it is expected to produce when the
    /// member is enum-typed (<c>null</c> otherwise) — the same hint its own getter's translation
    /// receives (via <c>EnumExpected</c>, <c>TypeScriptEmitter.Types.cs:845</c>).
    /// </summary>
    private readonly record struct DerivedMember(Expr Body, string? ExpectedEnum);

    // Derived members of the current type (`name: T = <expr over siblings>`). A derived member has NO
    // constructor parameter — it is emitted as a get-only `get name(): T` accessor computed from the
    // stored ones — so in NameMode.Parameter a reference to one is INLINED rather than rendered as a
    // bare camelCase name that binds to nothing (tsc TS2663, issue #1756's TypeScript half). Empty for
    // a type with no derived members.
    private readonly IReadOnlyDictionary<string, DerivedMember> _derivedBodies;
    private readonly HashSet<string> _inliningDerived = new(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, DerivedMember> EmptyDerived =
        new Dictionary<string, DerivedMember>(StringComparer.Ordinal);

    // Per-name shadow stack: pushing a name that's already bound stacks the new binding on top rather
    // than evicting the outer one, so popping it back off restores whatever was there before (#1497).
    // Only ever holds lambda/let bindings (a stored member is never pushed here), so `_locals.IsLocal`
    // alone is exactly "is this name currently shadowed by a lambda/let binding" — no separate tracking
    // set is needed the way the Java emitter's `_lambdaOrLetLocals` was (Java's own `_locals` doubles as
    // its compact-constructor parameter registry, which this translator's does not).
    private readonly LocalScopeStack _locals = new();

    // When set, a member identifier renders as `receiver.<camelCase>` (e.g. a read-model projection
    // whose members read off the `src` parameter), the TS analogue of the C# translator's
    // memberReceiver. Overrides the `this.`/bare NameMode rendering for members.
    private readonly string? _memberReceiver;

    // The enum type the whole expression is expected to produce; qualifies a bare shared
    // enum member where a comparison hint does not reach.
    private string? _expectedEnum;

    private int _sumCounter;

    // The neutral RegexMatchTimeoutMs author intent (#794/#812). JS `RegExp` has no synchronous per-call
    // timeout, so this is ADVISORY: when set, the call site passes it to the runtime `regexMatch` seam's
    // `timeoutMs?` parameter (the documented RE2/linear-engine swap point); null ⇒ today's two-arg call.
    private readonly int? _regexMatchTimeoutMs;

    public TypeScriptExpressionTranslator(
        ModelIndex index,
        IReadOnlyList<Member> members,
        IReadOnlyDictionary<string, string> enumMemberToType,
        TypeScriptTypeMapper typeMapper,
        string? context = null,
        string? memberReceiver = null,
        int? regexMatchTimeoutMs = null,
        IReadOnlyDictionary<string, Expr>? specBodies = null)
    {
        _specBodies = specBodies ?? NoSpecs;
        _index = index;
        _resolver = new TypeResolver(index, context);
        _typeMapper = typeMapper;
        _scope = TypeScope.FromMembers(members, index);
        var memberNames = new HashSet<string>(members.Select(m => m.Name), StringComparer.Ordinal);
        _memberNames = memberNames;
        _enumMemberToType = enumMemberToType;
        _memberReceiver = memberReceiver;
        _regexMatchTimeoutMs = regexMatchTimeoutMs;

        // Classified with the SAME MemberAnalysis.IsDerived the emitter uses to split ctorMembers from
        // derived accessors (TypeScriptEmitter.Types.cs:25-26), so the translator and the emitted
        // property set never disagree about which members are computed (issue #1756).
        Dictionary<string, DerivedMember>? derived = null;
        foreach (Member m in members)
        {
            if (m.Initializer is not null && MemberAnalysis.IsDerived(m, memberNames))
            {
                var expectedEnum = index.Classify(m.Type.Qualifier ?? context, m.Type.Name) == TypeKind.Enum
                    ? m.Type.Name
                    : null;
                (derived ??= new Dictionary<string, DerivedMember>(StringComparer.Ordinal))[m.Name] =
                    new DerivedMember(m.Initializer, expectedEnum);
            }
        }

        _derivedBodies = derived ?? EmptyDerived;
    }

    public void PushLocal(string name, TypeRef? type = null) => _locals.PushLocal(name, type);

    public void PopLocal(string name) => _locals.PopLocal(name);

    private TypeScope EffectiveScope()
        => _locals.Overlay(_scope, _index);

    /// <summary>Translates an expression to a TS expression string (members render as <c>this.x</c>).</summary>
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
    /// Issue #1732: like <see cref="Translate(Expr,string?)"/>, but reconciles <paramref name="value"/>'s
    /// inferred type against the <paramref name="declared"/> type of the member it initializes — the
    /// factory ctor-arg counterpart of <see cref="WriteReconciledBranch"/> (#1344), reusing the same
    /// shared <see cref="BranchReconciliation.Classify"/> decision (#1368) and the same
    /// <c>Decimal.fromInt(...)</c>/<see cref="WriteOptionalMap"/> renderings, so a factory's explicit
    /// <c>field -&gt; expr</c> initialization emits a <c>tsc --strict</c>-clean value instead of a bare
    /// mismatched literal (mirrors Java's #1519 <c>ReconcileFactoryCtorArg</c>/Kotlin's #1732 counterpart).
    /// Type inference stays entirely inside the translator — <c>_resolver.Infer</c> is never exposed.
    /// <para>It has since grown past that first caller to serve every site that reconciles a value
    /// against a declared type — including BOTH halves of a member's own initializer: the STORED-DEFAULT
    /// half at the constructor parameter and the factory's ctor-arg fallback (#1880), and the DERIVED
    /// half at the entity's and the value object's get-only getters (#1888, the site Rust closed at
    /// #961/#1329). Those last two are the two arms of one <c>MemberAnalysis.IsDerived</c> branch, so
    /// they route through this one method deliberately — reconciling them separately is exactly how they
    /// drifted apart between #1880 and #1888.</para>
    /// </summary>
    internal string TranslateReconciled(Expr value, string? expectedEnum, TypeRef declared)
    {
        var prevMode = _mode;
        _mode = NameMode.Property;
        _expectedEnum = expectedEnum;
        var sb = new StringBuilder();

        TypeRef? valueType = InferRenderedType(value);
        BranchReconciliation needs = BranchReconciliation.Classify(valueType, declared);
        if (needs.NeedsWiden)
        {
            sb.Append("Decimal.fromInt(");
            Write(value, sb);
            sb.Append(')');
        }
        else if (needs.NeedsOptionalWiden)
        {
            WriteOptionalMap(value, valueType!, mapped => mapped.Append("Decimal.fromInt(__v)"), sb);
        }
        else
        {
            Write(value, sb);
        }

        _expectedEnum = null;
        _mode = prevMode;
        return sb.ToString();
    }

    /// <summary>
    /// An expression's type AS THIS TRANSLATOR RENDERS IT — the type any surrounding reconciliation
    /// (<see cref="TranslateReconciled"/>'s ctor-arg wrap, <see cref="WriteCoalesce"/>'s per-operand
    /// widen) must classify against. For most expressions this is just <c>_resolver.Infer(value, ...)</c>
    /// — but a <see cref="CoalesceExpr"/> is special: <c>TypeResolver.VisitCoalesce</c> (target-agnostic,
    /// shared across every emitter) reports the coalesce's LEFT operand's own numeric type, unwidened
    /// against the right operand, whereas <see cref="WriteCoalesce"/> widens the narrower operand's
    /// RENDERED text to match the wider one (#1762, mirroring Kotlin's #1615). Classifying against the
    /// raw resolver type would therefore be wrong in both directions: it would DOUBLE-WIDEN an
    /// already-widened coalesce (wrapping the whole <c>(a ?? b)</c> in <c>Decimal.fromInt(...)</c> when
    /// the right operand is already <c>Decimal</c>-shaped — the trap #1732 built this guard for), and it
    /// would UNDER-widen a coalesce's sibling (an <c>Int?</c>-reported nested coalesce that in fact
    /// renders as <c>Decimal | undefined</c>). Recursive for exactly that second reason: a nested
    /// coalesce's own effective type is the join of ITS operands, not its leftmost leaf's.
    /// </summary>
    private TypeRef? InferRenderedType(Expr value)
    {
        if (value is not CoalesceExpr co)
        {
            return _resolver.Infer(value, EffectiveScope());
        }

        TypeRef? leftType = InferRenderedType(co.Left);
        TypeRef? rightType = InferRenderedType(co.Right);

        // Matches the nullish-coalescing result type: the coalesce stays possibly-undefined only when
        // the right (fallback) operand is itself possibly-undefined.
        var isOptional = rightType?.IsOptional == true;
        var name = leftType?.Name == "Decimal" || rightType?.Name == "Decimal" ? "Decimal" : leftType?.Name;
        return name is null ? null : new TypeRef(name, IsOptional: isOptional);
    }

    /// <summary>
    /// Renders the logical negation of a boolean condition, for guard emission where the
    /// assertion's failure is tested. Mirrors the C# translator: peel a leading <c>!</c>,
    /// flip a top-level comparison, else wrap once in <c>!(...)</c>.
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
            // A Decimal/value-object comparison cannot be flipped with a plain operator (it lowers
            // to `.compareTo`/`.equals`), so negate it by wrapping the positive form once.
            case BinaryExpr vbin when Flip(vbin.Op) is not null && IsValueComparison(vbin):
                sb.Append("!(");
                WriteBinary(vbin, sb, parenthesize: false);
                sb.Append(')');
                break;
            case BinaryExpr bin when Flip(bin.Op) is { } flipped:
                WriteOperand(bin.Left, sb, EnumTypeName(bin.Right));
                sb.Append(' ').Append(flipped).Append(' ');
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

    private static string? Flip(BinaryOp op) => op switch
    {
        BinaryOp.Eq => "!==",
        BinaryOp.Neq => "===",
        BinaryOp.Lt => ">=",
        BinaryOp.Le => ">",
        BinaryOp.Gt => "<=",
        BinaryOp.Ge => "<",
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
                sb.Append(un.Op.Symbol());
                if (un.Operand is IdentifierExpr or LiteralExpr or BinaryExpr or ConditionalExpr or CoalesceExpr)
                {
                    Write(un.Operand, sb);
                }
                else
                {
                    sb.Append('(');
                    Write(un.Operand, sb);
                    sb.Append(')');
                }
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
                TypeScope condScope = EffectiveScope();
                TypeRef? thenType = _resolver.Infer(cond.Then, condScope);
                TypeRef? elseType = _resolver.Infer(cond.Else, condScope);
                sb.Append('(');
                Write(cond.Condition, sb);
                sb.Append(" ? ");
                WriteReconciledBranch(cond.Then, thenType, elseType, sb);
                sb.Append(" : ");
                WriteReconciledBranch(cond.Else, elseType, thenType, sb);
                sb.Append(')');
                break;
            case CoalesceExpr co:
                WriteCoalesce(co, sb);
                break;
            case MemberAccessExpr ma:
                WriteMemberAccess(ma, sb);
                break;
            case CallExpr call:
                WriteCall(call, sb);
                break;
            case MatchExpr m:
                // raw matches /pat/  ->  regexMatch(/pat/, raw)   (or `…, raw, <ms>)` when the key is set)
                // Routed through the runtime `regexMatch` seam (not an inline `/pat/.test(...)`) so an
                // author-supplied pattern over untrusted input has a single ReDoS chokepoint (#641).
                // The seam preserves `matches` semantics exactly (it IS `.test`) — JS has no synchronous
                // per-call regex timeout — and is the one place to swap in a linear-time engine (RE2).
                // When the neutral RegexMatchTimeoutMs key is set (#794/#812) the author's intent is
                // threaded into the seam's advisory `timeoutMs?` parameter so the future RE2 swap can honor
                // it; the default engine ignores it, so matching behavior is unchanged.
                sb.Append("regexMatch(/").Append(m.Pattern).Append("/, ");
                Write(m.Target, sb);
                if (_regexMatchTimeoutMs is { } ms)
                {
                    sb.Append(", ").Append(ms.ToString(System.Globalization.CultureInfo.InvariantCulture));
                }

                sb.Append(')');
                break;
            case GuardExpr g:
                // A bare `<body> when <condition>` narrows the same way `if <condition> then <body>
                // else undefined` would: TS has no lifted-optional arithmetic, so *something* must
                // render the `!== undefined` check or `tsc --strict` rejects any operator on the
                // guard-narrowed operand (#1604). Reuses ConditionalExpr's own ternary shape and
                // branch-reconciliation helper for structural consistency between the two guard forms.
                TypeScope guardScope = EffectiveScope();
                TypeRef? guardBodyType = _resolver.Infer(g.Body, guardScope);
                sb.Append('(');
                Write(g.Condition, sb);
                sb.Append(" ? ");
                WriteReconciledBranch(g.Body, guardBodyType, null, sb);
                sb.Append(" : undefined)");
                break;
            case LetExpr let:
                WriteLet(let, sb);
                break;
            default:
                sb.Append("/* unsupported expression */ undefined");
                break;
        }
    }

    /// <summary>
    /// Writes one <c>ConditionalExpr</c> branch (or a <c>GuardExpr</c>'s body, treated as the "then"
    /// of an implicit <c>undefined</c> else — <paramref name="siblingType"/> is <see langword="null"/>
    /// there, which degrades every dimension to "no reconciliation needed", per the remarks below),
    /// individually widened to <c>Decimal</c> when its own inferred type is a non-optional <c>Int</c>
    /// while the SIBLING branch is <c>Decimal</c>
    /// (<c>Decimal.fromInt(...)</c>), or null-check-widened when its own inferred type is an OPTIONAL
    /// <c>Int</c> while the SIBLING branch is <c>Decimal</c> — a JS <c>number | undefined</c> has no
    /// <c>Option.map</c>, so the widen is an inline arrow function that passes <c>undefined</c> through
    /// and widens the present value (<see cref="TsRuntime"/>'s <c>Decimal</c> has no <c>number</c>
    /// overload). <see cref="TypeResolver"/> already widens the conditional's own aggregate type to the
    /// wider/optional-joined type of the two branches (#975), so an unreconciled pair emits two
    /// disagreeing types in the same ternary — a real <c>tsc --strict</c> TS2322 (issue #1344; the
    /// numeric-only case, the optional-numeric case, and both at once). Reconciling per-branch (rather
    /// than a single wrap around the whole conditional) is required because the branches disagree with
    /// EACH OTHER, not with an externally supplied target type. Fixed here in the emitter (not the
    /// semantic validator): a widened or optional-joined conditional is a legitimate, cross-target-
    /// sanctioned pattern (#975) — this is a TypeScript-only rendering gap, not a modeling error.
    /// Unlike the Rust/Java siblings, TypeScript has NO analogue of <c>Some(...)</c>/<c>Optional.of(...)</c>
    /// wrapping: a Koine optional type maps to a plain union with <c>undefined</c> (<c>T | undefined</c>),
    /// and a bare, non-optional <c>T</c> value is already structurally assignable wherever
    /// <c>T | undefined</c> is expected — verified under <c>tsc --strict</c> — so a non-optional branch
    /// against an optional sibling needs no rendering change at all. <c>NeedsWiden</c> and
    /// <c>NeedsOptionalWiden</c> are mutually exclusive (they key off the same branch's own optionality).
    /// The DECISION — which dimensions apply — is the shared, cross-target
    /// <see cref="BranchReconciliation.Classify"/> (#1368); only the TypeScript RENDERING below is local
    /// (TS ignores the classifier's <see cref="BranchReconciliation.NeedsSomeWrap"/>, its optional being a
    /// plain <c>| undefined</c> union that needs no lift).
    /// <paramref name="branchType"/>/<paramref name="siblingType"/> are inferred once by the caller and
    /// passed in rather than re-inferred here — <c>Then</c>/<c>Else</c> would otherwise each be walked
    /// twice per conditional (#1369).
    /// </summary>
    /// <summary>
    /// Issue #1762: renders a coalesce as <c>(&lt;left&gt; ?? &lt;right&gt;)</c> with each operand
    /// numerically reconciled against the OTHER'S type — the coalesce counterpart of
    /// <see cref="WriteReconciledBranch"/>, mirroring Kotlin's <c>WriteCoalesce</c> (#1615) and Java's
    /// <c>Optional.or</c>/<c>.orElse</c> widening (#1548). <c>TypeResolver.VisitCoalesce</c> reports the
    /// coalesce's type as its LEFT operand's own, unreconciled against the right (the same latitude
    /// <c>VisitConditional</c> takes, #975), so reconciling the operands is the RENDERING's job: an
    /// unreconciled <c>Int?</c>/<c>Decimal?</c> pair emits a <c>number | Decimal | undefined</c> union,
    /// a real <c>tsc --strict</c> TS2345/TS2322 wherever the coalesce's value is consumed.
    /// <para>Each side is classified INDEPENDENTLY against the other (<c>Classify(left, right)</c> and
    /// <c>Classify(right, left)</c>) rather than the whole expression being wrapped once, because a
    /// single outer wrap is wrong precisely when the operands render to different runtime shapes — a
    /// bare <c>number</c> on one side and a <c>Decimal</c> object on the other is exactly what needs
    /// fixing.</para>
    /// <para>Operand types come from <see cref="InferRenderedType"/>, not the raw resolver, so a NESTED
    /// coalesce operand is classified by what it actually renders as (its own joined type) rather than
    /// by its leftmost leaf.</para>
    /// </summary>
    private void WriteCoalesce(CoalesceExpr co, StringBuilder sb)
    {
        TypeRef? leftType = InferRenderedType(co.Left);
        TypeRef? rightType = InferRenderedType(co.Right);

        sb.Append('(');
        WriteReconciledBranch(co.Left, leftType, rightType, sb);
        sb.Append(" ?? ");
        WriteReconciledBranch(co.Right, rightType, leftType, sb);
        sb.Append(')');
    }

    private void WriteReconciledBranch(Expr branch, TypeRef? branchType, TypeRef? siblingType, StringBuilder sb)
    {
        BranchReconciliation needs = BranchReconciliation.Classify(branchType, siblingType);

        if (needs.NeedsWiden)
        {
            sb.Append("Decimal.fromInt(");
            Write(branch, sb);
            sb.Append(')');
            return;
        }

        if (needs.NeedsOptionalWiden)
        {
            WriteOptionalMap(branch, branchType!, mapped => mapped.Append("Decimal.fromInt(__v)"), sb);
            return;
        }

        Write(branch, sb);
    }

    /// <summary>
    /// Writes <c>((__v: &lt;type&gt;) =&gt; (__v === undefined ? undefined : &lt;body&gt;))(&lt;sourceExpr&gt;)</c> —
    /// the shared shell every optional-widening rendering uses to map a present value while passing
    /// <c>undefined</c> through untouched (a JS <c>T | undefined</c> has no <c>Option.map</c>).
    /// <paramref name="writeBody"/> renders whatever consumes the mapped, now-non-optional bound
    /// variable (a bare <c>Decimal.fromInt(__v)</c> for a reconciled conditional branch; a whole
    /// <c>Decimal.fromInt(__v).add(...)</c>/<c>....add(Decimal.fromInt(__v))</c> method call for Decimal
    /// arithmetic, since a possibly-undefined value cannot itself become a method receiver or a strict
    /// <c>Decimal</c> argument). <paramref name="varName"/> defaults to <c>__v</c> and only needs
    /// overriding when two of these shells NEST (both operands of a Decimal arithmetic op are
    /// simultaneously optional) — the inner shell's parameter would otherwise shadow the outer's.
    /// </summary>
    private void WriteOptionalMap(Expr sourceExpr, TypeRef type, Action<StringBuilder> writeBody, StringBuilder sb, string varName = "__v")
    {
        sb.Append("((").Append(varName).Append(": ").Append(_typeMapper.Map(type, _resolver.Context)).Append(") => (")
          .Append(varName).Append(" === undefined ? undefined : ");
        writeBody(sb);
        sb.Append("))(");
        Write(sourceExpr, sb);
        sb.Append(')');
    }

    private void WriteBinary(BinaryExpr bin, StringBuilder sb, bool parenthesize)
    {
        // Decimal arithmetic must go through the runtime methods (a JS `+`/`*` on a string-backed
        // Decimal is meaningless), as must value-object additive folds.
        if (TryWriteValueArithmetic(bin, sb))
        {
            return;
        }

        // Decimal / value-object comparison and equality go through `.compareTo`/`.equals`, since a
        // string-backed Decimal cannot be ordered with `<`/`>` nor equated with `===`.
        if (TryWriteValueComparison(bin, sb, parenthesize))
        {
            return;
        }

        if (parenthesize)
        {
            sb.Append('(');
        }

        // A String-typed `+` (string concatenation) routes Bool operands through
        // WriteStringConcatOperand so they are rendered as `String(boolExpr)` — an explicit
        // conversion that makes the canonical cross-target "true"/"false" choice visible in
        // the emitted code, matching PHP's ternary lowering and C#'s explicit ternary (#806).
        if (IsStringConcat(bin))
        {
            WriteStringConcatOperand(bin.Left, sb);
            sb.Append(' ').Append(OperatorOf(bin.Op)).Append(' ');
            WriteStringConcatOperand(bin.Right, sb);
        }
        else if (IsIntDivision(bin))
        {
            sb.Append("Math.trunc(");
            WriteOperand(bin.Left, sb, EnumTypeName(bin.Right));
            sb.Append(' ').Append(OperatorOf(bin.Op)).Append(' ');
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
    /// True when <paramref name="bin"/> is a <c>+</c> whose inferred type is <c>String</c> —
    /// i.e. a string concatenation that may need Bool operand lowering (#806).
    /// </summary>
    private bool IsStringConcat(BinaryExpr bin)
        => bin.Op == BinaryOp.Add
        && _resolver.Infer(bin, EffectiveScope()) is { Name: "String" };

    /// <summary>
    /// True when <paramref name="bin"/> is a plain <c>/</c> whose own inferred type is <c>Int</c>
    /// (optional or not) — bare Int/Int division reached via the plain-numeric fallback (neither
    /// operand is Decimal or a Koine value object, so <see cref="TryWriteValueArithmetic"/> already
    /// declined). JS's native <c>/</c> yields a fraction, but a Koine <c>Int</c> must stay whole, so
    /// this truncates toward zero — matching the value-object scalar-divide rule already established
    /// (#938, #1558). The gate admits the OPTIONAL case too (#1597): a guard-narrowed <c>Int?</c>
    /// division still infers as optional here (guard narrowing is validator-only and never reaches
    /// <see cref="TypeResolver.Infer"/>), but the validator already guarantees the operand is present
    /// wherever this expression compiles, the same guarantee the Decimal/value-object arithmetic paths
    /// in this translator already rely on to admit a guard-narrowed optional operand.
    /// </summary>
    private bool IsIntDivision(BinaryExpr bin)
        => bin.Op == BinaryOp.Div
        && _resolver.Infer(bin, EffectiveScope()) is { Name: "Int" };

    /// <summary>
    /// Writes one operand of a String-typed <c>+</c>, lowering a non-optional <c>Bool</c>-typed
    /// operand to <c>String(boolExpr)</c> so the canonical cross-target <c>"true"</c>/<c>"false"</c>
    /// strings are produced explicitly (TypeScript's <c>+</c> already yields <c>"true"</c>/<c>"false"</c>
    /// implicitly, but the explicit <c>String()</c> call makes the lowering visible and consistent
    /// with PHP's ternary and C#'s ternary renderings) (#806).
    /// </summary>
    private void WriteStringConcatOperand(Expr expr, StringBuilder sb)
    {
        if (_resolver.Infer(expr, EffectiveScope()) is { Name: "Bool", IsOptional: false })
        {
            sb.Append("String(");
            Write(expr, sb);
            sb.Append(')');
            return;
        }

        WriteOperand(expr, sb, enumHint: null);
    }

    /// <summary>
    /// Renders ordering / equality of <c>Decimal</c> (and orderable value objects) via the runtime
    /// surface: <c>a.compareTo(b) &lt;op&gt; 0</c> for ordering, <c>a.equals(b)</c> for equality. A
    /// numeric literal on either side of a Decimal comparison is lifted to a <c>Decimal</c>.
    /// </summary>
    private bool TryWriteValueComparison(BinaryExpr bin, StringBuilder sb, bool parenthesize)
    {
        if (bin.Op is not (BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge or BinaryOp.Eq or BinaryOp.Neq))
        {
            return false;
        }

        TypeScope scope = EffectiveScope();
        TypeRef? left = _resolver.Infer(bin.Left, scope);
        TypeRef? right = _resolver.Infer(bin.Right, scope);
        var leftDecimal = left?.Name == "Decimal";
        var rightDecimal = right?.Name == "Decimal";
        var isDecimal = leftDecimal || rightDecimal;
        var isValue = _resolver.IsValueLike(left) || _resolver.IsValueLike(right);

        if (!isDecimal && !isValue)
        {
            return false;
        }

        if (parenthesize)
        {
            sb.Append('(');
        }

        // Equality maps to `.equals`; the receiver must be the value side (not a bare literal).
        if (bin.Op is BinaryOp.Eq or BinaryOp.Neq)
        {
            if (bin.Op == BinaryOp.Neq)
            {
                sb.Append('!');
            }
            WriteDecimalAware(bin.Left, isDecimal, sb);
            sb.Append(".equals(");
            WriteDecimalAware(bin.Right, isDecimal, sb);
            sb.Append(')');
        }
        else
        {
            WriteDecimalAware(bin.Left, isDecimal, sb);
            sb.Append(".compareTo(");
            WriteDecimalAware(bin.Right, isDecimal, sb);
            sb.Append(") ").Append(OperatorOf(bin.Op)).Append(" 0");
        }

        if (parenthesize)
        {
            sb.Append(')');
        }
        return true;
    }

    /// <summary>True when a binary comparison involves a <c>Decimal</c> or value-object operand (lowers to method calls).</summary>
    private bool IsValueComparison(BinaryExpr bin)
    {
        if (bin.Op is not (BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge or BinaryOp.Eq or BinaryOp.Neq))
        {
            return false;
        }
        TypeScope scope = EffectiveScope();
        TypeRef? left = _resolver.Infer(bin.Left, scope);
        TypeRef? right = _resolver.Infer(bin.Right, scope);
        return left?.Name == "Decimal" || right?.Name == "Decimal" || _resolver.IsValueLike(left) || _resolver.IsValueLike(right);
    }

    /// <summary>Writes an operand, lifting a bare numeric literal to a <c>Decimal</c> when the comparison is decimal-valued.</summary>
    private void WriteDecimalAware(Expr expr, bool isDecimal, StringBuilder sb)
    {
        if (isDecimal && expr is LiteralExpr { Kind: LiteralKind.Int or LiteralKind.Decimal } lit)
        {
            sb.Append("new Decimal('").Append(lit.Text).Append("')");
            return;
        }
        Write(expr, sb);
    }

    /// <summary>
    /// Renders Decimal / value-object arithmetic via the runtime's method surface
    /// (<c>.add</c>/<c>.subtract</c>/<c>.multiply</c>/<c>.divide</c>) instead of a JS operator.
    /// Equality and comparison still use the inline operators. Returns false for ordinary numeric
    /// arithmetic.
    /// </summary>
    private bool TryWriteValueArithmetic(BinaryExpr bin, StringBuilder sb)
    {
        if (bin.Op is not (BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div))
        {
            return false;
        }

        TypeScope scope = EffectiveScope();
        TypeRef? left = _resolver.Infer(bin.Left, scope);
        TypeRef? right = _resolver.Infer(bin.Right, scope);
        var leftValue = _resolver.IsValueLike(left);
        var rightValue = _resolver.IsValueLike(right);

        // Reversed operand order: `scalar * value-object` (the value object is on the RIGHT, e.g.
        // `0.9 * money`). A value object exposes its OWN scalar multiply, so it must be the receiver
        // regardless of which side it is on — mirroring PhpExpressionTranslator.TryWriteValueBinary's
        // value-object-first check (#778, the PHP Bug-2 fix). Without this the left-only inference
        // below takes the Decimal-receiver path and emits `new Decimal('0.9').multiply(this.money)`,
        // which treats the value object as a `Decimal | number` factor — a `tsc` type error and a
        // wrong runtime value (#788). Only `Mul` admits a scalar; `Decimal * Decimal` keeps its
        // left-receiver order via the path below, where neither side is value-like. Division is
        // non-commutative and the validator rejects `scalar / value-object` (#878), so `Div` never
        // takes this reversed branch.
        if (bin.Op == BinaryOp.Mul && rightValue && !leftValue)
        {
            Write(bin.Right, sb);
            sb.Append(".multiply(");
            WriteScalarArgument(bin.Left, sb);
            sb.Append(')');
            return true;
        }

        var method = bin.Op switch
        {
            BinaryOp.Add => "add",
            BinaryOp.Sub => "subtract",
            BinaryOp.Div => "divide",
            _ => "multiply"
        };

        // A Koine value object (Money, etc.) exposes its own scalar multiply/divide taking a plain
        // `number`, so its scalar argument renders bare rather than through the Decimal-widening path
        // below — the value object, not the runtime `Decimal`, owns that method's signature.
        if (leftValue)
        {
            Write(bin.Left, sb);
            sb.Append('.').Append(method).Append('(');
            if (bin.Op is BinaryOp.Mul or BinaryOp.Div)
            {
                WriteScalarArgument(bin.Right, sb);
            }
            else
            {
                Write(bin.Right, sb);
            }
            sb.Append(')');
            return true;
        }

        // True Decimal arithmetic — neither operand is a Koine value object, but at least one is
        // `Decimal`. The runtime's `Decimal` methods take another `Decimal`, so whichever side ISN'T
        // already Decimal (an Int literal, member, or any other non-optional-Int expression) is
        // widened via `Decimal.fromInt(...)` — driven off the inferred `TypeRef`, not `is LiteralExpr`,
        // so a member/local operand widens exactly like a literal (#1537). The LEFT operand is always
        // the receiver so operand order is preserved for the non-commutative `subtract`/`divide`
        // (`1 - rate` widens the LEFT into the receiver, not the right).
        if (left?.Name != "Decimal" && right?.Name != "Decimal")
        {
            return false;
        }

        WriteDecimalArithmetic(bin.Left, left, bin.Right, right, method, sb);
        return true;
    }

    /// <summary>
    /// Writes true Decimal arithmetic (<c>add</c>/<c>subtract</c>/<c>multiply</c>/<c>divide</c>),
    /// widening whichever side isn't already <c>Decimal</c> via <see cref="WriteDecimalOperand"/>.
    /// When a side is itself an OPTIONAL Int or an OPTIONAL Decimal, the WHOLE method call maps over
    /// that side's optionality instead of rendering it in place: Koine's <c>isPresent</c>/<c>??</c>
    /// narrowing updates only the semantic validator's own tracking, never the emitter's inferred
    /// <see cref="TypeRef"/> (mirroring the Rust #1343 / PHP #787 finding), and even where TypeScript's
    /// OWN control-flow narrowing of a guard (<c>this.qty !== undefined ? … : …</c>) would otherwise
    /// cover a bare operand, that narrowing does not cross a nested closure boundary — a guarded
    /// optional operand used inside a <c>.map</c>/<c>.sum</c>/<c>.distinctBy</c> lambda still
    /// type-checks as <c>T | undefined</c> at the point it's rendered (#1537 for optional Int, #1557
    /// for optional Decimal). A bare <c>Decimal.fromInt(...)</c> of that value, a method call on it as
    /// the receiver, or passing it as a strict <c>Decimal</c> argument would then be a <c>tsc</c>
    /// TS2345/TS2532. The optional-Int case reuses the shared <see cref="BranchReconciliation.Classify"/>
    /// decision (once per side, sides swapped); the optional-Decimal case is checked locally
    /// (<c>Classify</c>'s dimensions are Int-widen-specific, not a generic "is this optional" check —
    /// see <see cref="BranchReconciliation"/>'s own remarks). The LEFT operand stays the receiver
    /// regardless of which side(s) map, so operand order is preserved for the non-commutative
    /// <c>subtract</c>/<c>divide</c>. When BOTH sides are simultaneously optional (e.g. a guarded
    /// <c>Decimal?</c> opposite a guarded <c>Int?</c>), the two map shells NEST — the inner one uses a
    /// distinct bound-variable name so it doesn't shadow the outer's.
    /// </summary>
    private void WriteDecimalArithmetic(Expr leftExpr, TypeRef? left, Expr rightExpr, TypeRef? right, string method, StringBuilder sb)
    {
        var leftOptionalInt = BranchReconciliation.Classify(left, right).NeedsOptionalWiden;
        var rightOptionalInt = BranchReconciliation.Classify(right, left).NeedsOptionalWiden;
        var leftOptionalDecimal = left is { Name: "Decimal", IsOptional: true };
        var rightOptionalDecimal = right is { Name: "Decimal", IsOptional: true };
        var leftNeedsMap = leftOptionalInt || leftOptionalDecimal;
        var rightNeedsMap = rightOptionalInt || rightOptionalDecimal;

        if (leftNeedsMap && rightNeedsMap)
        {
            WriteOptionalMap(leftExpr, left!, mappedLeft =>
            {
                WriteOptionalMap(rightExpr, right!, mappedRight =>
                {
                    mappedRight.Append(leftOptionalInt ? "Decimal.fromInt(__vL)" : "__vL");
                    mappedRight.Append('.').Append(method).Append('(');
                    mappedRight.Append(rightOptionalInt ? "Decimal.fromInt(__vR)" : "__vR");
                    mappedRight.Append(')');
                }, mappedLeft, "__vR");
            }, sb, "__vL");
            return;
        }

        if (leftNeedsMap)
        {
            WriteOptionalMap(leftExpr, left!, mapped =>
            {
                mapped.Append(leftOptionalInt ? "Decimal.fromInt(__v)" : "__v");
                mapped.Append('.').Append(method).Append('(');
                WriteDecimalOperand(rightExpr, right, mapped);
                mapped.Append(')');
            }, sb);
            return;
        }

        if (rightNeedsMap)
        {
            WriteOptionalMap(rightExpr, right!, mapped =>
            {
                WriteDecimalOperand(leftExpr, left, mapped);
                mapped.Append('.').Append(method).Append('(');
                mapped.Append(rightOptionalInt ? "Decimal.fromInt(__v)" : "__v");
                mapped.Append(')');
            }, sb);
            return;
        }

        WriteDecimalOperand(leftExpr, left, sb);
        sb.Append('.').Append(method).Append('(');
        WriteDecimalOperand(rightExpr, right, sb);
        sb.Append(')');
    }

    /// <summary>
    /// Writes one operand of true Decimal arithmetic (<c>add</c>/<c>subtract</c>/<c>multiply</c>/
    /// <c>divide</c>): a <c>Decimal</c>-typed operand renders as-is, while a non-optional <c>Int</c>
    /// operand is widened via <c>Decimal.fromInt(...)</c> — the runtime's canonical literal/Int-to-
    /// Decimal construction, the same one <see cref="WriteReconciledBranch"/> uses to reconcile a
    /// conditional's numeric branch against a Decimal sibling. Reuses
    /// <see cref="BranchReconciliation.Classify"/>'s <c>NeedsWiden</c> dimension rather than
    /// re-deriving "does this need <c>Decimal.fromInt</c>" inline, so the plain and optional widen
    /// decisions (see <see cref="WriteDecimalArithmetic"/>) stay driven by the one shared classifier.
    /// Neither the optional-Int nor the optional-Decimal case reaches here
    /// (<see cref="WriteDecimalArithmetic"/> intercepts both via its own map-widen check first), so
    /// <c>NeedsWiden</c>'s non-optional requirement is always already satisfied by the caller.
    /// </summary>
    private void WriteDecimalOperand(Expr expr, TypeRef? type, StringBuilder sb)
    {
        if (!BranchReconciliation.Classify(type, DecimalType).NeedsWiden)
        {
            Write(expr, sb);
            return;
        }

        sb.Append("Decimal.fromInt(");
        Write(expr, sb);
        sb.Append(')');
    }

    /// <summary>The synthetic sibling <see cref="BranchReconciliation.Classify"/> compares an operand against when the OTHER side is already known to be <c>Decimal</c> (a plain name/optionality-agnostic marker; <c>Classify</c> only reads <c>sibling.Name</c>).</summary>
    private static readonly TypeRef DecimalType = new("Decimal");

    /// <summary>
    /// Writes the scalar argument of a value-object scalar multiply. A numeric literal renders bare
    /// (the value object's <c>multiply</c> takes a plain <c>number</c>, not a <c>Decimal</c>); any
    /// other scalar expression renders through <see cref="Write"/>.
    /// </summary>
    private void WriteScalarArgument(Expr scalar, StringBuilder sb)
    {
        if (scalar is LiteralExpr { Kind: LiteralKind.Int or LiteralKind.Decimal } scalarLit)
        {
            sb.Append(scalarLit.Text);
        }
        else
        {
            Write(scalar, sb);
        }
    }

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
        sb.Append("(() => { ");
        var pushed = new List<string>();
        foreach (LetBinding b in let.Bindings)
        {
            sb.Append("const ").Append(TypeScriptNaming.ToCamelCase(b.Name)).Append(" = ");
            Write(b.Value, sb);
            sb.Append("; ");
            PushLocal(b.Name, _resolver.Infer(b.Value, EffectiveScope()));
            pushed.Add(b.Name);
        }

        sb.Append("return ");
        Write(let.Body, sb);
        sb.Append("; })()");

        for (var i = pushed.Count - 1; i >= 0; i--)
        {
            PopLocal(pushed[i]);
        }
    }

    private void WriteIdentifier(string name, StringBuilder sb, string? enumHint = null)
    {
        // Local (lambda/command/factory parameter, let binding): verbatim camelCase.
        if (_locals.IsLocal(name))
        {
            sb.Append(TypeScriptNaming.ToCamelCase(name));
            return;
        }

        // Nullary value builtin such as `now` (unless shadowed by a real member).
        if (BuiltinOps.IsNullaryValueOp(name) && !_memberNames.Contains(name)
            && NullaryValueOpsTypeScript.TryGetValue(name, out var ts))
        {
            sb.Append(ts);
            return;
        }

        // Enum member reference -> EnumName.Member (the const member object). Owners are scoped to
        // what's visible from this translator's own context (#1739) so an enum only reachable
        // through an unrelated context can't win the last-write-wins fallback.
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
                sb.Append(TypeScriptNaming.ToPascalCase(enumType)).Append('.').Append(TypeScriptNaming.ToPascalCase(name));
                return;
            }
        }

        // Member of the enclosing type. A configured receiver (e.g. a read-model projection over
        // `src`) makes every member a property access on it; otherwise `this.<camelCase>` in a body,
        // bare `<camelCase>` in a constructor/invariant (where the member is still the local
        // parameter, not yet a field).
        if (_memberNames.Contains(name))
        {
            if (_memberReceiver is not null)
            {
                sb.Append(_memberReceiver).Append('.').Append(TypeScriptNaming.ToCamelCase(name));
                return;
            }
            // A derived member has no constructor parameter: substitute its derivation instead of a
            // bare name that binds to nothing (issue #1756).
            if (_mode == NameMode.Parameter && TryWriteDerivedBody(name, sb))
            {
                return;
            }
            if (_mode == NameMode.Property)
            {
                sb.Append("this.");
            }
            sb.Append(TypeScriptNaming.ToCamelCase(name));
            return;
        }

        // An enum *type* reference (the qualifier of `OrderStatus.Draft`): the const member object.
        if (_index.Classify(_resolver.Context, name) == TypeKind.Enum)
        {
            sb.Append(TypeScriptNaming.ToPascalCase(name));
            return;
        }

        // A spec reference (R10.1, #2104): inline its body, recursively, in the current mode. Spec
        // cycles are rejected at validation time (KOI1003), so this terminates.
        if (_specBodies.TryGetValue(name, out Expr? specBody) && _inliningSpecs.Add(name))
        {
            sb.Append('(');
            Write(specBody, sb);
            sb.Append(')');
            _inliningSpecs.Remove(name);
            return;
        }

        // Unknown identifier: emit verbatim (best effort).
        sb.Append(TypeScriptNaming.ToCamelCase(name));
    }

    /// <summary>
    /// Substitutes a <b>derived</b> member's defining expression at its reference site, parenthesized
    /// and translated in the same (parameter) scope, returning <c>false</c> when <paramref name="name"/>
    /// is not derived.
    /// <para>
    /// Issue #1756's TypeScript half (C# fix: PR #1760; Java port: PR #1772). A value object's
    /// <c>invariant</c> guards are emitted at the TOP of the constructor, before the fields are
    /// assigned — deliberately, so an invalid instance is never even partially constructed — and every
    /// member reference in them renders as the bare constructor parameter of the same name. That is
    /// exact for a <em>stored</em> member, which IS a parameter, but a derived member has neither a
    /// parameter nor an assigned property to read at that point: the guard used to emit a bare name
    /// that bound to nothing (<c>tsc</c> <c>TS2663</c>). Inlining the derivation over the parameters
    /// keeps the validate-before-assign ordering and evaluates exactly what the getter will later
    /// compute.
    /// </para>
    /// <para>
    /// Substitution recurses (a derived member may be defined over another one) and is bounded by a
    /// visited set. The set is scoped to the path currently being expanded — released in the
    /// <c>finally</c> — so a diamond (one guard reaching a derivation along two paths) substitutes on
    /// both, and only genuine re-entry, i.e. a <em>cyclic</em> derivation, hits the bail-out. A cycle is
    /// not rejected upstream today (the only cycle validator is <c>KOI1003</c>, for specs), so that
    /// bail-out degrades to the pre-fix bare name and its <c>TS2663</c> rather than recursing forever —
    /// a loud failure on a model that is already broken (it also emits mutually-recursive get-only
    /// accessors). Tracked separately; this method's job here is only to not hang.
    /// </para>
    /// <para>
    /// Substitution is also refused where the reference site would <b>capture</b> the derivation's free
    /// names. A lambda/<c>let</c> binding and a member render into one JS identifier space —
    /// <c>lines.all(rate =&gt; rate &lt; total)</c> emits a lambda parameter literally named <c>rate</c>,
    /// which shadows the outer <c>rate</c> member within its own body — so splicing <c>total = rate * 2</c>
    /// in there would read the ELEMENT and silently admit an instance violating the very invariant that
    /// let it through. Bailing out leaves the pre-fix bare name and its loud <c>tsc</c> error instead of
    /// trading a compile error for an unsound guard. Only an ACTUAL collision refuses; a binding that
    /// shadows nothing the body needs (<c>lines.all(x =&gt; x &lt; total)</c>) still substitutes.
    /// </para>
    /// </summary>
    private bool TryWriteDerivedBody(string name, StringBuilder sb)
    {
        if (!_derivedBodies.TryGetValue(name, out DerivedMember member) || !_inliningDerived.Add(name))
        {
            return false;
        }

        if (WouldBeCaptured(member.Body, new HashSet<string>(StringComparer.Ordinal)))
        {
            _inliningDerived.Remove(name);
            return false;
        }

        // A derived member of enum type expects its own enum, exactly as its own getter body does
        // (EnumExpected, TypeScriptEmitter.Types.cs:845), so a bare shared enum member qualifies
        // correctly once substituted.
        var outerExpectedEnum = _expectedEnum;
        _expectedEnum = member.ExpectedEnum;

        try
        {
            sb.Append('(');
            Write(member.Body, sb);   // _mode is already Parameter — recursion inherits it
            sb.Append(')');
        }
        finally
        {
            _expectedEnum = outerExpectedEnum;
            _inliningDerived.Remove(name);
        }

        return true;
    }

    /// <summary>
    /// Whether any name reachable from <paramref name="body"/> — following references to further
    /// derived members — is currently bound as a local, i.e. whether splicing the body here would
    /// rebind it. Deliberately conservative: a name bound by the body's OWN lambda/<c>let</c> also
    /// counts, which can only refuse a substitution that would have been safe, never allow one that
    /// isn't.
    /// </summary>
    private bool WouldBeCaptured(Expr body, HashSet<string> visited)
    {
        foreach (var referenced in MemberAnalysis.ReferencedIdentifiers(body))
        {
            if (_locals.IsLocal(referenced))
            {
                return true;
            }

            if (_derivedBodies.TryGetValue(referenced, out DerivedMember nested)
                && visited.Add(referenced)
                && WouldBeCaptured(nested.Body, visited))
            {
                return true;
            }
        }

        return false;
    }

    private void WriteMemberAccess(MemberAccessExpr ma, StringBuilder sb)
    {
        // Qualified enum-member access: `OrderStatus.Cancelled` -> the PascalCase const member.
        if (ma.Target is IdentifierExpr qualifier && !_memberNames.Contains(qualifier.Name)
            && !_locals.IsLocal(qualifier.Name) && _index.Classify(_resolver.Context, qualifier.Name) == TypeKind.Enum)
        {
            sb.Append(TypeScriptNaming.ToPascalCase(qualifier.Name)).Append('.')
              .Append(TypeScriptNaming.ToPascalCase(ma.MemberName));
            return;
        }

        var target = new StringBuilder();
        Write(ma.Target, target);
        var t = target.ToString();

        // A user type that declares a member named after a built-in member-op (isEmpty/trim/…)
        // shadows the op shortcut — emit a plain property access, exactly mirroring the #605
        // semantic resolution one layer down. Without this, a field named e.g. `isEmpty` would
        // resolve correctly yet still emit `t.length === 0`, which is wrong TypeScript (#672).
        if (_resolver.Infer(ma.Target, EffectiveScope()) is { } receiverType
            && _index.TryGetMemberType(receiverType.Qualifier ?? _resolver.Context, receiverType.Name, ma.MemberName, out _))
        {
            sb.Append(t).Append('.').Append(TypeScriptNaming.ToCamelCase(ma.MemberName));
            return;
        }

        switch (ma.MemberName)
        {
            case "isEmpty":
                // List -> .length; Set/Map -> .size (ReadonlySet/ReadonlyMap have no .length).
                sb.Append(t).Append(IsSizeBacked(ma.Target) ? ".size === 0" : ".length === 0");
                return;
            case "isNotEmpty":
                sb.Append(t).Append(IsSizeBacked(ma.Target) ? ".size !== 0" : ".length !== 0");
                return;
            case "count":
                // List -> .length; Set/Map -> .size.
                sb.Append(t).Append(IsSizeBacked(ma.Target) ? ".size" : ".length");
                return;
            case "length":
                sb.Append(t).Append(".length");
                return;
            case "trim":
                sb.Append(t).Append(".trim()");
                return;
            case "lower":
                sb.Append(t).Append(".toLowerCase()");
                return;
            case "upper":
                sb.Append(t).Append(".toUpperCase()");
                return;
            case "isBlank":
                sb.Append("(").Append(t).Append(".trim().length === 0)");
                return;
            case "isPresent":
                sb.Append(t).Append(" !== undefined");
                return;
            case "isNone":
                sb.Append(t).Append(" === undefined");
                return;
            default:
                sb.Append(t).Append('.').Append(TypeScriptNaming.ToCamelCase(ma.MemberName));
                return;
        }
    }

    /// <summary>True when a collection target is a Set/Map (size-backed) rather than a list/string.</summary>
    private bool IsSizeBacked(Expr target)
    {
        TypeRef? type = _resolver.Infer(target, EffectiveScope());
        if (type is null)
        {
            return false;
        }

        string? context = type.Qualifier ?? _resolver.Context;
        return _index.Classify(context, type.Name) is TypeKind.Set or TypeKind.Map;
    }

    private void WriteCall(CallExpr call, StringBuilder sb)
    {
        var target = new StringBuilder();
        Write(call.Target, target);
        var t = target.ToString();

        // A Set maps to ReadonlySet<T>, which has none of the JS Array methods the lambda/aggregate
        // ops below lower to (every/some/map/reduce). Normalize a Set receiver to an array first so
        // those methods exist. The validator restricts these ops (and `contains`) to List/Set — never
        // Map — so a size-backed receiver here is always a Set; `[...set]` spreads its values.
        var sizeBacked = IsSizeBacked(call.Target);
        var iter = sizeBacked ? $"[...{t}]" : t;

        switch (call.Method)
        {
            case "startsWith":
                sb.Append(t).Append(".startsWith(");
                Write(call.Args[0], sb);
                sb.Append(')');
                return;
            case "endsWith":
                sb.Append(t).Append(".endsWith(");
                Write(call.Args[0], sb);
                sb.Append(')');
                return;
            case "contains":
                // String/List membership -> .includes; Set membership -> .has (ReadonlySet has no .includes).
                sb.Append(t).Append(sizeBacked ? ".has(" : ".includes(");
                Write(call.Args[0], sb);
                sb.Append(')');
                return;
            case "all":
                sb.Append(iter).Append(".every(").Append(RenderLambda(call)).Append(')');
                return;
            case "any":
                sb.Append(iter).Append(".some(").Append(RenderLambda(call)).Append(')');
                return;
            case "none":
                sb.Append('!').Append(iter).Append(".some(").Append(RenderLambda(call)).Append(')');
                return;
            case "min":
                WriteMinMax(call, iter, sb, isMin: true);
                return;
            case "max":
                WriteMinMax(call, iter, sb, isMin: false);
                return;
            case "sum":
                WriteSum(call, iter, sb);
                return;
            case "distinctBy":
                WriteDistinctBy(call, iter, sb);
                return;
            default:
                // Unreachable for a validated model; a gap must fail loudly, never emit a wrong value.
                throw new NotSupportedException($"The TypeScript emitter does not support the call '{call.Method}'.");
        }
    }

    private void WriteSum(CallExpr call, string target, StringBuilder sb)
    {
        TypeRef? selectorType = InferSelectorType(call);
        if (_resolver.IsValueLike(selectorType) || selectorType?.Name == "Decimal")
        {
            // No neutral zero for a value object/Decimal fold: guard emptiness with a clear
            // domain error, then reduce with the runtime additive op.
            var voName = selectorType!.Name;
            var rule = $"cannot sum an empty collection of {voName} (no zero value)";
            var bind = "__sum" + _sumCounter++;
            sb.Append('(').Append(target).Append(".map(").Append(RenderLambda(call))
              .Append(") as readonly ").Append(_typeMapper.Map(selectorType, _resolver.Context)).Append("[]).length === 0\n")
              .Append("        ? (() => { throw new DomainInvariantViolationError('")
              .Append(voName).Append("', '").Append(rule.Replace("'", "\\'")).Append("'); })()\n")
              .Append("        : ").Append(target).Append(".map(").Append(RenderLambda(call))
              .Append(").reduce((").Append(bind).Append("a, ").Append(bind).Append("b) => ")
              .Append(bind).Append("a.add(").Append(bind).Append("b))");
        }
        else
        {
            sb.Append(target).Append(".map(").Append(RenderLambda(call)).Append(").reduce((a, b) => a + b, 0)");
        }
    }

    /// <summary>
    /// <c>distinctBy</c> — "every projection is distinct", the TS counterpart of C#'s
    /// <c>.Select(selector).Distinct().Count() == .Count</c>. A JS <c>Set</c> dedupes by reference
    /// identity (SameValueZero) and cannot take a custom equality, so for a value-object / branded-Id
    /// / entity / <c>Decimal</c> selector — all emitted as classes carrying an <c>equals</c> method —
    /// two distinct instances that the type considers equal would survive as separate entries and the
    /// invariant would never fire, diverging from C#'s <c>Distinct()</c> (issue #609 for value objects,
    /// #712 for entities). For those selectors we count distinct projections via the runtime
    /// <c>structuralEquals</c>, which delegates to the element's own <c>equals</c> when present — so a
    /// value object compares structurally and an entity compares by id (<c>this.id.equals(other.id)</c>),
    /// each matching its C#/PHP counterpart. (Keeps each value's first occurrence, O(n²) like
    /// <c>structuralEquals</c> is used elsewhere; invariant collections are small.) A primitive selector
    /// (<c>string</c>/<c>number</c>/<c>boolean</c>) already dedupes by value under SameValueZero, so it
    /// keeps the fast Set path.
    /// </summary>
    private void WriteDistinctBy(CallExpr call, string target, StringBuilder sb)
    {
        TypeRef? selectorType = InferSelectorType(call);

        // A value object, branded Id, or entity selector all project to a class with an `equals`
        // method (value-likes structural, entities by id), so all three must dedupe via that method
        // through `structuralEquals` rather than a reference-identity Set. `IsValueLike` covers value
        // objects + Ids; `IsUserType` adds entities; their union (plus Decimal, whose runtime class
        // also exposes `equals`) is the structural set.
        if (_resolver.IsValueLike(selectorType) || _resolver.IsUserType(selectorType) || selectorType?.Name == "Decimal")
        {
            sb.Append(target).Append(".map(").Append(RenderLambda(call))
              .Append(").filter((__x, __i, __xs) => __xs.findIndex((__y) => structuralEquals(__x, __y)) === __i).length === ")
              .Append(target).Append(".length");
        }
        else
        {
            sb.Append("new Set(").Append(target).Append(".map(").Append(RenderLambda(call))
              .Append(")).size === ").Append(target).Append(".length");
        }
    }

    /// <summary>
    /// <c>min</c>/<c>max</c>. Both branches guard an empty collection (issue #610): a numeric (Int)
    /// selector maps to <c>number</c> then folds with a seedless <c>.reduce</c> over <c>Math.min/max</c>
    /// — never a bare <c>Math.min(...spread)</c>, which returns <c>±Infinity</c> on empty (and risks an
    /// arity <c>RangeError</c>); a <c>Decimal</c>/value-object selector would be both type-unsound
    /// (<c>Math.*</c> wants <c>number</c>) and money-lossy, so it reduces via <c>compareTo</c>. Either
    /// way the empty case throws <c>DomainInvariantViolationError</c>, matching the C#/Python targets.
    /// </summary>
    private void WriteMinMax(CallExpr call, string target, StringBuilder sb, bool isMin)
    {
        TypeRef? selectorType = InferSelectorType(call);
        if (_resolver.IsValueLike(selectorType) || selectorType?.Name == "Decimal")
        {
            var voName = selectorType!.Name;
            var op = isMin ? "min" : "max";
            var rule = $"cannot take {op} of an empty collection of {voName} (no value)";
            var cmp = isMin ? "<= 0" : ">= 0";
            var bind = "__mm" + _sumCounter++;
            sb.Append('(').Append(target).Append(".map(").Append(RenderLambda(call))
              .Append(") as readonly ").Append(_typeMapper.Map(selectorType, _resolver.Context)).Append("[]).length === 0\n")
              .Append("        ? (() => { throw new DomainInvariantViolationError('")
              .Append(voName).Append("', '").Append(rule.Replace("'", "\\'")).Append("'); })()\n")
              .Append("        : ").Append(target).Append(".map(").Append(RenderLambda(call))
              .Append(").reduce((").Append(bind).Append("a, ").Append(bind).Append("b) => ")
              .Append(bind).Append("a.compareTo(").Append(bind).Append("b) ").Append(cmp)
              .Append(" ? ").Append(bind).Append("a : ").Append(bind).Append("b)");
        }
        else
        {
            // Numeric (Int) selector. `Math.min(...[])` returns Infinity and `Math.max(...[])`
            // returns -Infinity, so a bare spread silently yields a nonsense extreme on an empty
            // collection (and risks the argument-arity RangeError on very large arrays). Mirror the
            // value-object branch above: map once, throw DomainInvariantViolationError when empty,
            // else fold with a seedless `.reduce` over Math.min/max — matching C#/Python semantics.
            var op = isMin ? "min" : "max";
            var fn = isMin ? "Math.min" : "Math.max";
            var rule = $"cannot take {op} of an empty collection (no value)";
            var ownerName = selectorType?.Name ?? "number";
            var elem = selectorType is null ? "number" : _typeMapper.Map(selectorType, _resolver.Context);
            var bind = "__mm" + _sumCounter++;
            sb.Append('(').Append(target).Append(".map(").Append(RenderLambda(call))
              .Append(") as readonly ").Append(elem).Append("[]).length === 0\n")
              .Append("        ? (() => { throw new DomainInvariantViolationError('")
              .Append(ownerName).Append("', '").Append(rule.Replace("'", "\\'")).Append("'); })()\n")
              .Append("        : ").Append(target).Append(".map(").Append(RenderLambda(call))
              .Append(").reduce((").Append(bind).Append("a, ").Append(bind).Append("b) => ")
              .Append(fn).Append('(').Append(bind).Append("a, ").Append(bind).Append("b))");
        }
    }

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

    private string RenderLambda(CallExpr call)
    {
        if (call.Args is not [LambdaExpr lambda])
        {
            return "/* expected lambda */ () => undefined";
        }

        // Unconditional push/pop: the shadow stack restores whatever the parameter shadowed — an outer
        // `let`/parameter of the same name keeps BOTH its presence and its own type once the lambda
        // closes. The old name-only `wasPresent` guard preserved the name but left the parameter's
        // element type overwriting the outer binding's (#1497).
        TypeRef? element = TypeResolver.ElementOf(_resolver.Infer(call.Target, EffectiveScope()));
        PushLocal(lambda.Parameter, element);
        var body = new StringBuilder();
        Write(lambda.Body, body);
        PopLocal(lambda.Parameter);

        return $"({TypeScriptNaming.ToCamelCase(lambda.Parameter)}) => {body}";
    }

    private static void WriteLiteral(LiteralExpr lit, StringBuilder sb)
    {
        switch (lit.Kind)
        {
            case LiteralKind.Int:
            case LiteralKind.Bool:
                sb.Append(lit.Text);
                break;
            case LiteralKind.Decimal:
                // A Decimal literal is constructed from its exact textual form.
                sb.Append("new Decimal('").Append(lit.Text).Append("')");
                break;
            case LiteralKind.String:
                sb.Append('\'').Append(EscapeString(lit.Text)).Append('\'');
                break;
        }
    }

    private static string EscapeString(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        foreach (var c in s)
        {
            switch (c)
            {
                case '\\':
                    sb.Append("\\\\");
                    break;
                case '\'':
                    sb.Append("\\'");
                    break;
                case '\n':
                    sb.Append("\\n");
                    break;
                case '\r':
                    sb.Append("\\r");
                    break;
                case '\t':
                    sb.Append("\\t");
                    break;
                default:
                    sb.Append(c);
                    break;
            }
        }
        return sb.ToString();
    }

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
