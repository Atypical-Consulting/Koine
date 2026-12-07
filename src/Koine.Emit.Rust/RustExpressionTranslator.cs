using System.Text;
using Koine.Compiler.Ast;

namespace Koine.Compiler;

/// <summary>
/// Translates the target-agnostic <see cref="Expr"/> sublanguage into Rust expression source — the
/// Rust counterpart of <see cref="CSharp.CSharpExpressionTranslator"/> and the Python/TS translators.
/// <para>
/// Member identifiers render as <c>self.&lt;snake&gt;</c> in <see cref="NameMode.Property"/> (instance
/// bodies: derived getters, commands) or as the bare <c>&lt;snake&gt;</c> parameter in
/// <see cref="NameMode.Parameter"/> (smart-constructor / invariant context, where the member is still
/// the incoming parameter). A member access <c>x.field</c> on another value lowers to the accessor call
/// <c>x.field()</c>. Enum members render as <c>EnumName::Variant</c>. Decimal literals route through the
/// runtime <c>dec("…")</c> helper (money-safe), and an <c>Int</c> literal/expression compared with or
/// added to a <c>Decimal</c> is coerced via <c>Decimal::from(…)</c>. Regex <c>matches</c> lowers to the
/// runtime <c>regex_is_match</c>; decimal-safe folds (<c>sum</c>/<c>min</c>/<c>max</c>) route through the
/// runtime helpers; <c>let…in</c> lowers to a Rust block expression.
/// </para>
/// </summary>
internal sealed class RustExpressionTranslator
{
    /// <summary>How a member identifier should be rendered.</summary>
    public enum NameMode
    {
        /// <summary>Smart-constructor / invariant context: a member renders as its bare parameter.</summary>
        Parameter,
        /// <summary>Instance-body context (getters, commands): a member renders as <c>self.&lt;snake&gt;</c>.</summary>
        Property
    }

    private NameMode _mode = NameMode.Property;

    private readonly ModelIndex _index;
    private readonly TypeResolver _resolver;
    private readonly RustTypeMapper _typeMapper;
    private readonly TypeScope _scope;
    private readonly ISet<string> _memberNames;
    private readonly IReadOnlyDictionary<string, string> _enumMemberToType;
    private readonly IReadOnlyDictionary<(string Context, string Enum), IReadOnlyDictionary<string, string>> _enumVariants;

    // Per-name shadow stack: pushing a name that's already bound stacks the new binding on top rather
    // than evicting the outer one, so popping it back off restores whatever was there before (#1370).
    private readonly LocalScopeStack _locals = new();
    private readonly ISet<string> _derivedMembers;
    private readonly ISet<string> _constantDefaultedMembers;
    private readonly bool _membersAsAccessors;

    /// <summary>A derived member's defining expression, plus the enum type it is expected to produce when
    /// the member is enum-typed (<c>null</c> otherwise) — the same hint <c>WriteDerived</c> passes its own
    /// accessor-body translation.</summary>
    private readonly record struct DerivedMember(Expr Body, string? ExpectedEnum);

    // Derived members of the current type, keyed by name (`name: T = <expr over siblings>`). A derived
    // member has NO constructor parameter — it is emitted as an accessor computed from the stored ones —
    // so in NameMode.Parameter a reference to one is substituted by its defining expression instead of
    // rendered as a bare snake_case name that binds to nothing (issue #1764, the Rust sibling of #1756).
    // Empty for a type with no derived members.
    private readonly IReadOnlyDictionary<string, DerivedMember> _derivedBodies;
    private readonly HashSet<string> _inliningDerived = new(StringComparer.Ordinal);

    // Issue #1774: while a guard clause is being written (BeginHoist..FlushHoist), a derived member is
    // bound ONCE as a `let` ahead of the clause and referenced by name, instead of re-inlining its whole
    // body at every reference (O(2^N) for a chain of clamps). Null outside a guard: inline as before.
    private List<(string Name, string Value)>? _hoisted;

    private static readonly IReadOnlyDictionary<string, DerivedMember> EmptyDerived =
        new Dictionary<string, DerivedMember>();

    private string? _expectedEnum;

    public RustExpressionTranslator(
        ModelIndex index,
        IReadOnlyList<Member> members,
        IReadOnlyDictionary<string, string> enumMemberToType,
        IReadOnlyDictionary<(string Context, string Enum), IReadOnlyDictionary<string, string>> enumVariants,
        RustTypeMapper typeMapper,
        string? context = null,
        string memberReceiver = "self",
        bool membersAsAccessors = false)
    {
        _index = index;
        _resolver = new TypeResolver(index, context);
        _typeMapper = typeMapper;
        MemberReceiver = memberReceiver;
        // Read-model projection bodies read from a borrowed source (`src`), whose fields are private —
        // so every member must go through its accessor, even the stored ones.
        _membersAsAccessors = membersAsAccessors;
        _scope = TypeScope.FromMembers(members, index);
        _memberNames = new HashSet<string>(members.Select(m => m.Name), StringComparer.Ordinal);
        _enumMemberToType = enumMemberToType;
        _enumVariants = enumVariants;
        // Derived (computed) members emit as accessor methods, not struct fields, so a reference to one
        // in an instance body must render as a call `self.x()`, never a field read `self.x`.
        _derivedMembers = new HashSet<string>(
            members.Where(m => MemberAnalysis.IsDerived(m, _memberNames)).Select(m => m.Name),
            StringComparer.Ordinal);
        // Same classification, keyed by name -> (body, enum hint), so a NameMode.Parameter reference to a
        // derived member (issue #1764) can substitute its defining expression instead of a dangling name.
        Dictionary<string, DerivedMember>? derived = null;
        foreach (Member m in members)
        {
            if (_derivedMembers.Contains(m.Name))
            {
                (derived ??= new Dictionary<string, DerivedMember>(StringComparer.Ordinal))[m.Name] =
                    new DerivedMember(m.Initializer!, typeMapper.IsEnum(m.Type) ? m.Type.Name : null);
            }
        }

        _derivedBodies = derived ?? EmptyDerived;
        // A constant-defaulted member (has an initializer that is NOT derived from siblings, e.g.
        // `taxRate: Decimal? = 2`) is unconditionally resolved to a bare value by the smart
        // constructor's `unwrap_or_else` before its invariant guards run (the `Some(...)` re-wrap, for
        // an optional-declared one, happens only after — #1472). So within that invariant-evaluation
        // window an `isPresent`/`isNone`/`isAbsent` check on it is statically known, not a real
        // `Option` query — see WriteMemberAccess's short-circuit.
        _constantDefaultedMembers = new HashSet<string>(
            members.Where(m => m.Initializer is not null && !_derivedMembers.Contains(m.Name)).Select(m => m.Name),
            StringComparer.Ordinal);
    }

    // Specification bodies by name for the type being translated (#2154): a bare spec reference inside an
    // invariant/requires/spec renders as its parenthesised body (the spec's single source of truth), the
    // Rust analogue of the C# SpecBodiesFor inlining. Re-entry is guarded so a (validator-rejected)
    // cycle cannot recurse forever.
    private readonly HashSet<string> _inliningSpecs = new(StringComparer.Ordinal);

    /// <summary>The specs declared over the translated type, by name; empty by default.</summary>
    public IReadOnlyDictionary<string, Expr> SpecBodies { get; set; } = new Dictionary<string, Expr>();

    public void PushLocal(string name, TypeRef? type = null) => _locals.PushLocal(name, type);

    public void PopLocal(string name) => _locals.PopLocal(name);

    /// <summary>
    /// True when <paramref name="name"/> is a constant-defaulted member (see the constructor doc) — i.e.
    /// its <see cref="NameMode.Parameter"/> smart-constructor window already resolves it to a bare,
    /// unwrapped local before any invariant guard runs (#1472), so a presence-guarded invariant
    /// referencing it there needs no further narrowing. Exposed so <c>WriteInvariantGuard</c>
    /// (<c>RustEmitter.ValueObjects.cs</c>) can gate its own <see cref="NameMode.Parameter"/>-side
    /// narrowing (#1489) off the same source of truth rather than re-deriving it.
    /// </summary>
    public bool IsConstantDefaultedMember(string name) => _constantDefaultedMembers.Contains(name);

    /// <summary>
    /// True when <paramref name="name"/> is a derived (computed) member — exposed via a get-only
    /// accessor method (<c>self.field()</c>), never a stored field/ctor parameter. A presence-guarded
    /// invariant narrowing (#1489's <c>WriteInvariantGuard</c>) must not destructure such a member as if
    /// it were an addressable local/field.
    /// </summary>
    public bool IsDerivedMember(string name) => _derivedMembers.Contains(name);

    /// <summary>
    /// True when <paramref name="name"/> is currently bound as a LOCAL (a command/factory parameter, a
    /// <c>let</c> binding, a lambda parameter) and therefore SHADOWS any same-named member — so a
    /// reference to it resolves to the local, not the member (see <see cref="WriteIdentifier"/>'s
    /// locals-first order).
    /// <para>
    /// Exposed so the presence-guard narrowing (<c>WriteGuardedClause</c>) can decline to narrow such a
    /// name: a <c>requires amount &gt; 0 when taxRate.isPresent</c> inside
    /// <c>command shadow(taxRate: Decimal?)</c> asks about the PARAMETER, so destructuring the member
    /// (<c>if let Some(tax_rate) = self.tax_rate</c>) would silently check the wrong value. Such a name
    /// falls through to the plain <c>cond &amp;&amp; !body</c> test, where it correctly reads the local's
    /// own <c>is_some()</c>.
    /// </para>
    /// </summary>
    public bool IsShadowedByLocal(string name) => _locals.IsLocal(name);

    /// <summary>
    /// The receiver an instance-body (<see cref="NameMode.Property"/>) member read is qualified with
    /// (<c>self</c> for ordinary entity/VO bodies; a borrowed source name for a read-model projection —
    /// see the constructor's <c>memberReceiver</c> parameter). Exposed so a caller building its own
    /// receiver-qualified access (<c>WriteInvariantGuard</c>'s presence-guard narrowing, #1489) stays in
    /// sync with this translator's own choice rather than hardcoding <c>"self"</c>.
    /// </summary>
    public string MemberReceiver { get; }

    /// <summary>
    /// Infers <paramref name="expr"/>'s DECLARED type against this type's own member table, ignoring any
    /// local currently shadowing that name (unlike <see cref="InferType"/>, which honors
    /// <see cref="EffectiveScope"/>'s local overlay). <c>WriteInvariantGuard</c>'s presence-guard
    /// narrowing (#1489) needs the invariant's own member's real declared type — a same-named command
    /// parameter (or other local) shadowing an unrelated member must not corrupt the narrowing's
    /// Copy-gate or the type it pushes for the narrowed local.
    /// </summary>
    public TypeRef? DeclaredMemberType(Expr expr) => _resolver.Infer(expr, _scope);

    /// <summary>
    /// The base member scope with the local-shadow stack folded over it — what an identifier actually
    /// means at this point in the translation.
    /// <para>
    /// A local whose current top-of-stack type is UNRESOLVED still SHADOWS a same-named member, so it is
    /// bound to <see cref="ErrorType"/> rather than left unfolded (#1498). Skipping it instead let the
    /// name fall through to <see cref="_scope"/>, where a member that merely happens to share the name
    /// answered in its place — and the caller could not tell the difference between "this name is a
    /// member of type T" and "this name is a local I know nothing about". <c>WriteBinary</c> then
    /// manufactured a <c>Decimal::from(...)</c> coercion around a local, driven entirely by an unrelated
    /// member's <c>Int</c>. Binding the name to <see cref="ErrorType"/> makes <see cref="TypeResolver.Infer"/>
    /// answer <see langword="null"/> (unresolved) for it, so no coercion is invented from a coincidence.
    /// </para>
    /// <para>
    /// This is NOT the same question as #1374's, which <see cref="WriteIdentifier"/> still answers with
    /// the shadowed member's declared type: given that a <c>Decimal</c> widen is ALREADY owed (a caller
    /// established it from a declared type), is the value <c>Option</c>-shaped, so the widen must map
    /// inside it? There the member's optionality is the best evidence available and guessing
    /// "non-optional" emits uncompilable Rust. Here the question is whether to widen AT ALL, and the
    /// member's type is no evidence whatsoever. The two rules must stay separate — collapsing them
    /// reintroduces one bug or the other.
    /// </para>
    /// </summary>
    private TypeScope EffectiveScope() => _locals.Overlay(_scope, _index, ErrorType.Instance);

    /// <summary>The bounded context this translator resolves identifiers within (null = global/legacy mode).</summary>
    internal string? Context => _resolver.Context;

    /// <summary>Translates an expression to a Rust expression string (members render as <c>self.x</c>).</summary>
    public string Translate(Expr expr, string? expectedEnum = null) => Translate(expr, NameMode.Property, expectedEnum);

    /// <summary>Translates an expression with an explicit member-rendering mode.</summary>
    public string Translate(Expr expr, NameMode mode, string? expectedEnum = null)
    {
        var prevMode = _mode;
        _mode = mode;
        _expectedEnum = expectedEnum;
        var sb = new StringBuilder();
        Write(expr, sb, null);
        _expectedEnum = null;
        _mode = prevMode;
        return sb.ToString();
    }

    private void Write(Expr expr, StringBuilder sb, TypeRef? coerceTo)
    {
        switch (expr)
        {
            case IdentifierExpr id:
                WriteIdentifier(id.Name, sb, null, coerceTo);
                break;
            case LiteralExpr lit:
                WriteLiteral(lit, sb, coerceTo);
                break;
            case BinaryExpr bin:
                WriteBinary(bin, sb, parenthesize: true);
                break;
            case UnaryExpr un:
                WriteUnary(un, sb);
                break;
            case ConditionalExpr cond:
                // `if <cond> { <then> } else { <else> }` — a Rust block-form conditional expression.
                // The condition needs no outer parentheses (rustc warns on them).
                var condBuf = new StringBuilder();
                Write(cond.Condition, condBuf, null);
                sb.Append("if ").Append(StripOuterParens(condBuf.ToString()));
                sb.Append(" { ");
                Write(cond.Then, sb, coerceTo);
                sb.Append(" } else { ");
                Write(cond.Else, sb, coerceTo);
                sb.Append(" }");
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
                // `raw matches /pat/` -> `crate::koine_runtime::regex_is_match(r"pat", &raw)`.
                sb.Append("crate::koine_runtime::regex_is_match(").Append(RawRegexLiteral(m.Pattern)).Append(", ");
                WriteStrRef(m.Target, sb);
                sb.Append(')');
                break;
            case GuardExpr g:
                Write(g.Body, sb, coerceTo);
                break;
            case LetExpr let:
                WriteLet(let, sb, coerceTo);
                break;
            default:
                sb.Append("/* unsupported expression */ false");
                break;
        }
    }

    /// <summary>
    /// Renders <c>l ?? r</c>. Issue #1946: <c>l</c> is NOT always <c>Option</c>-shaped — Koine legally
    /// allows a non-optional-declared left operand coalesced against an optional fallback — so this
    /// first checks <c>leftType?.IsOptional == false</c> and, if so, collapses to just the (reconciled)
    /// left operand instead of calling <c>.or_else</c>/<c>.unwrap_or_else</c> on a value that doesn't
    /// have them (see the collapse branch below for the rationale).
    /// <para>
    /// Issue #1829: everything below the collapse branch is the pre-existing path, for when <c>l</c> IS
    /// <c>Option</c>-shaped (the only case <c>??</c> historically had to handle). It renders each operand
    /// numerically reconciled against the OTHER'S type, mirroring Kotlin's <c>WriteCoalesce</c> (#1615),
    /// Java's <c>Optional.or</c>/<c>.orElse</c> widening (#1548), and TypeScript's/Python's/PHP's #1762.
    /// Because <c>l</c> is optional on this path, its widen composes as an <c>Option::map</c> ahead of
    /// the combinator call (<c>NeedsWiden</c> structurally never applies to the left operand here — only
    /// <see cref="BranchReconciliation.NeedsOptionalWiden"/> can, since <c>l</c>'s own inferred type is
    /// optional). The combinator choice itself is unchanged from #1333:
    /// <c>.unwrap_or_else(...)</c> (closure returns a bare value) when the right operand is non-optional,
    /// <c>.or_else(...)</c> (closure returns <c>Option&lt;T&gt;</c>) when it is itself optional — the
    /// right operand's OWN widen composes inside whichever closure shape that picks: a bare
    /// <c>Decimal::from(...)</c> wrap for <c>NeedsWiden</c>, or a <c>.map(Decimal::from)</c> for
    /// <c>NeedsOptionalWiden</c> (so a still-<c>None</c> optional fallback stays <c>None</c> rather than
    /// widening a value that isn't there).
    /// </para>
    /// </summary>
    private void WriteCoalesce(CoalesceExpr co, StringBuilder sb)
    {
        TypeRef? leftType = InferRenderedType(co.Left);
        TypeRef? rightType = InferRenderedType(co.Right);

        // Issue #1946: a non-optional left operand can never trigger `??`'s fallback — `.or_else`/
        // `.unwrap_or_else` don't even exist on a bare (non-Option) value, so calling them unconditionally
        // is a real rustc E0599. The right operand is provably dead (mirrors PHP's #1935 fix for the
        // identical defect family): collapse to just the left, reconciled against the right's type via the
        // same BranchReconciliation.Classify decision WriteReconciledBranch's ternary path uses — widen
        // inside (Decimal::from(...)), Some-wrap outside (Some(...)). NeedsOptionalWiden structurally never
        // applies here: it requires the branch itself to be optional, and this arm only runs when leftType
        // is non-optional.
        if (leftType?.IsOptional == false)
        {
            BranchReconciliation collapseNeeds = BranchReconciliation.Classify(leftType, rightType);
            if (collapseNeeds.NeedsSomeWrap)
            {
                sb.Append("Some(");
            }
            if (collapseNeeds.NeedsWiden)
            {
                sb.Append("Decimal::from(");
            }
            WriteOperandValue(co.Left, sb);
            if (collapseNeeds.NeedsWiden)
            {
                sb.Append(')');
            }
            if (collapseNeeds.NeedsSomeWrap)
            {
                sb.Append(')');
            }
            return;
        }

        BranchReconciliation leftNeeds = BranchReconciliation.Classify(leftType, rightType);
        BranchReconciliation rightNeeds = BranchReconciliation.Classify(rightType, leftType);

        WriteOperandValue(co.Left, sb);
        if (leftNeeds.NeedsOptionalWiden)
        {
            sb.Append(".map(Decimal::from)");
        }

        sb.Append(rightType?.IsOptional == true ? ".or_else(|| " : ".unwrap_or_else(|| ");
        if (rightNeeds.NeedsWiden)
        {
            sb.Append("Decimal::from(");
            WriteOperandValue(co.Right, sb, rightType);
            sb.Append(')');
        }
        else
        {
            WriteOperandValue(co.Right, sb, rightType);
            if (rightNeeds.NeedsOptionalWiden)
            {
                sb.Append(".map(Decimal::from)");
            }
        }

        sb.Append(')');
    }

    /// <summary>
    /// An expression's type AS THIS TRANSLATOR RENDERS IT — the type <see cref="WriteCoalesce"/>'s
    /// per-operand widen must classify against. For most expressions this is just
    /// <see cref="InferType"/> — but a <see cref="CoalesceExpr"/> is special: <c>TypeResolver.VisitCoalesce</c>
    /// (target-agnostic, shared across every emitter) reports the coalesce's LEFT operand's own numeric
    /// type, unreconciled against the right, whereas <see cref="WriteCoalesce"/> widens the narrower
    /// operand's RENDERED text to match the wider one (mirrors PHP's/TypeScript's own #1762 guard).
    /// Classifying against the raw resolver type would therefore be wrong for a NESTED coalesce operand:
    /// it would under-widen (an <c>Int?</c>-reported nested coalesce that in fact renders as
    /// <c>Decimal?</c> once its own operands are reconciled). Recursive for exactly that reason — a
    /// nested coalesce's own effective type is the join of ITS operands, not its leftmost leaf's.
    /// </summary>
    internal TypeRef? InferRenderedType(Expr value)
    {
        if (value is not CoalesceExpr co)
        {
            return InferType(value);
        }

        TypeRef? leftType = InferRenderedType(co.Left);
        TypeRef? rightType = InferRenderedType(co.Right);

        // Matches this translator's own combinator choice: the coalesce stays optional only when the
        // right (fallback) operand is itself optional (#1333).
        var isOptional = rightType?.IsOptional == true;
        var name = leftType?.Name == "Decimal" || rightType?.Name == "Decimal" ? "Decimal" : leftType?.Name;
        return name is null ? null : new TypeRef(name, IsOptional: isOptional);
    }

    /// <summary>
    /// Writes a <c>UnaryExpr</c> (<c>Neg</c>/<c>Not</c>). Unlike every other optionality-sensitive call
    /// site in this file (<c>EmitCoerced</c>, <see cref="WriteArithmeticOperand"/>,
    /// <see cref="WriteReconciledBranch"/>), this used to prepend the bare `-`/`!` operator with zero
    /// consultation of the operand's own inferred type. That is correct when the operand is non-optional
    /// (#1316/#1321), but <c>Option&lt;T&gt;</c> implements neither <c>Neg</c> nor <c>Not</c>, so negating
    /// an optional operand emitted invalid Rust (E0600) regardless of any surrounding coercion (#1372).
    /// The fix maps inside the <c>Option</c> instead. No explicit clone is needed for either a bare field
    /// read or an accessor call: <c>Neg</c>/<c>Not</c> only ever apply to Copy scalars (<c>Int</c>/
    /// <c>Bool</c>/<c>Decimal</c>), so the <c>Option</c> auto-copies through <c>&amp;self</c> the same way
    /// <see cref="WriteArithmeticOperand"/>'s <c>MemberAccessExpr</c>/<c>CallExpr</c>/<c>UnaryExpr</c>
    /// branch already relies on.
    /// </summary>
    private void WriteUnary(UnaryExpr un, StringBuilder sb)
    {
        var op = un.Op.Symbol();

        if (IsOptional(un.Operand))
        {
            WriteUnaryOperand(un.Operand, sb);
            sb.Append(".map(|v| ").Append(op).Append("v)");
            return;
        }

        sb.Append(op);
        WriteUnaryOperand(un.Operand, sb);
    }

    /// <summary>
    /// Writes a unary operator's operand. A block-producing compound operand (a conditional, and the
    /// <c>let</c>/<c>when</c> forms that wrap one) routes through <see cref="WriteOwnedOperand"/> — the
    /// same machinery <see cref="WriteArithmeticOperand"/>'s compound branch uses — so a conditional's
    /// two arms are reconciled against EACH OTHER (<see cref="WriteReconciledBranch"/> →
    /// <see cref="BranchReconciliation.Classify"/>) before the operator applies. <see cref="WriteAtom"/>'s
    /// plain recursive <c>Write</c> renders the arms independently, so a pair disagreeing in optionality
    /// or numeric width emitted two different Rust types in one <c>if</c>/<c>else</c> — a real
    /// <c>cargo check</c> E0308 (#1500), the last operand position still missing the reconciliation
    /// #1335/#1343/#1354 gave the binary operators. Arms that already agree reconcile to a no-op, so this
    /// leaves every previously-compiling shape byte-identical. Every other operand shape keeps
    /// <see cref="WriteAtom"/>'s tight-binding rendering: routing a bare place through
    /// <see cref="WriteOwnedOperand"/> would clone it (needless for the Copy scalars <c>Neg</c>/<c>Not</c>
    /// apply to) and, for a <c>BinaryExpr</c>, there are no sibling arms to reconcile in the first place.
    /// </summary>
    private void WriteUnaryOperand(Expr expr, StringBuilder sb)
    {
        if (expr is ConditionalExpr or LetExpr or GuardExpr)
        {
            sb.Append('(');
            WriteOwnedOperand(expr, sb);
            sb.Append(')');
            return;
        }

        WriteAtom(expr, sb);
    }

    /// <summary>Writes an operand, parenthesizing a compound expression for safe precedence.</summary>
    private void WriteAtom(Expr expr, StringBuilder sb)
    {
        if (expr is IdentifierExpr or LiteralExpr or MemberAccessExpr or CallExpr)
        {
            Write(expr, sb, null);
        }
        else
        {
            sb.Append('(');
            Write(expr, sb, null);
            sb.Append(')');
        }
    }

    private void WriteBinary(BinaryExpr bin, StringBuilder sb, bool parenthesize)
    {
        if (parenthesize)
        {
            sb.Append('(');
        }

        TypeScope scope = EffectiveScope();
        TypeRef? leftType = _resolver.Infer(bin.Left, scope);
        TypeRef? rightType = _resolver.Infer(bin.Right, scope);

        // A `quantity`'s plain +/- has no native operator to lower to — WriteQuantityOps only ever
        // emits the inherent, unit-checked `add`/`sub` methods (never `impl std::ops::Add`/`Sub`), so
        // the call site must route through them instead (#1068).
        if (bin.Op is BinaryOp.Add or BinaryOp.Sub && IsQuantityType(leftType))
        {
            WriteQuantityOperand(bin.Left, sb);
            sb.Append('.').Append(bin.Op == BinaryOp.Add ? "add" : "sub").Append("(&");
            WriteQuantityOperand(bin.Right, sb);
            sb.Append(").expect(\"").Append(leftType!.Name).Append(": unit mismatch\")");
            if (parenthesize)
            {
                sb.Append(')');
            }

            return;
        }

        // String concatenation lowers to `String + &str` — Rust's `+` on strings consumes an owned
        // left and borrows the right. Cloning both sides (the default for non-Copy arithmetic operands)
        // would emit the invalid `String + String`, so route string `+` through a dedicated writer.
        if (bin.Op == BinaryOp.Add && (leftType?.Name == "String" || rightType?.Name == "String"))
        {
            WriteStringOwned(bin.Left, sb);
            sb.Append(" + ");
            WriteStrRef(bin.Right, sb);
            if (parenthesize)
            {
                sb.Append(')');
            }

            return;
        }

        var isArithmetic = bin.Op is BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div;

        // Decimal coercion: an Int operand on the side opposite a Decimal becomes a Decimal.
        TypeRef? coerceLeft = rightType?.Name == "Decimal" && leftType?.Name == "Int" ? Decimal() : null;
        TypeRef? coerceRight = leftType?.Name == "Decimal" && rightType?.Name == "Int" ? Decimal() : null;

        // An optional Int coerced toward Decimal maps inside its Option (EmitCoerced/
        // WriteArithmeticOperand's compound wrap) rather than widening in place, so it stays
        // Option-shaped; symmetrically, an already-optional Decimal side stays Option-shaped regardless
        // of coercion. Either way, whichever side ends up non-optional after coercion must itself become
        // `Some(...)`-wrapped when its sibling is optional, or the two sides of the operator render as
        // mismatched `Option<Decimal>` / `Decimal` types (#1343). An operand pair and a conditional's
        // branch pair are the same `(mine, sibling)` question, so this asks the same shared
        // BranchReconciliation.Classify WriteReconciledBranch does (#1356) — once per side, with the
        // sides swapped — rather than re-deriving the predicate inline (#1335's rule and #1343's copy of
        // it drifted apart for three PRs precisely because they were two implementations).
        //
        // Gated on `coerceLeft`/`coerceRight` involvement: Classify's NeedsSomeWrap keys on optionality
        // ALONE, so ungated it would also fire on an unrelated optionality mismatch (two Strings, say)
        // and emit a spurious `Some(...)`. The gate keeps it scoped to the Int-vs-Decimal coercion —
        // widening that scope is an explicit non-goal of #1356.
        var involvesDecimalCoercion = coerceLeft is not null || coerceRight is not null;
        var someWrapLeft = involvesDecimalCoercion && BranchReconciliation.Classify(leftType, rightType).NeedsSomeWrap;
        var someWrapRight = involvesDecimalCoercion && BranchReconciliation.Classify(rightType, leftType).NeedsSomeWrap;

        // Value-object arithmetic (e.g. Money * quantity) consumes `self` via std::ops, so a non-Copy
        // operand must evaluate to an owned value; comparisons borrow and need no clone.
        if (someWrapLeft)
        {
            sb.Append("Some(");
        }

        WriteArithmeticOperand(bin.Left, sb, EnumTypeName(bin.Right), coerceLeft, isArithmetic, leftType);
        if (someWrapLeft)
        {
            sb.Append(')');
        }

        sb.Append(' ').Append(OperatorOf(bin.Op)).Append(' ');
        if (someWrapRight)
        {
            sb.Append("Some(");
        }

        WriteArithmeticOperand(bin.Right, sb, EnumTypeName(bin.Left), coerceRight, isArithmetic, rightType);
        if (someWrapRight)
        {
            sb.Append(')');
        }

        if (parenthesize)
        {
            sb.Append(')');
        }
    }

    private void WriteOperand(Expr expr, StringBuilder sb, string? enumHint, TypeRef? coerceTo, bool clone)
    {
        switch (expr)
        {
            case BinaryExpr bin:
                WriteBinary(bin, sb, parenthesize: true);
                break;
            case IdentifierExpr id:
                WriteIdentifier(id.Name, sb, enumHint, coerceTo);
                if (clone)
                {
                    sb.Append(".clone()");
                }
                break;
            default:
                Write(expr, sb, coerceTo);
                if (clone)
                {
                    sb.Append(".clone()");
                }
                break;
        }
    }

    /// <summary>
    /// Writes an operand of the quantity <c>+</c>/<c>-</c> guard (#1068). A simple place
    /// (identifier/member access) is written bare — the receiver and the <c>&amp;</c>-borrowed argument
    /// of a method call auto-ref a place without moving it. A compound expression (e.g. a conditional)
    /// must itself evaluate to an owned value before the call site can consume it, so it is parenthesized
    /// and its leaf places are cloned via <see cref="WriteOwnedOperand"/> (#1268).
    /// </summary>
    private void WriteQuantityOperand(Expr expr, StringBuilder sb)
    {
        if (expr is IdentifierExpr or MemberAccessExpr)
        {
            WriteOperand(expr, sb, null, null, clone: false);
            return;
        }

        sb.Append('(');
        WriteOwnedOperand(expr, sb);
        sb.Append(')');
    }

    /// <summary>
    /// Writes an operand of the general (non-quantity) arithmetic path — the sibling of
    /// <see cref="WriteQuantityOperand"/> for <c>+</c>/<c>-</c>/<c>*</c>/<c>/</c> on plain value objects
    /// (and a quantity's <c>*</c>/<c>/</c>, which never goes through the quantity guard), and of every
    /// comparison operator (<c>&lt;</c>/<c>&lt;=</c>/<c>&gt;</c>/<c>&gt;=</c>/<c>==</c>/<c>!=</c>) too,
    /// since <see cref="WriteBinary"/> computes <paramref name="coerceTo"/> unconditionally for every
    /// binary operator, not just arithmetic ones (#1311, extending #1293).
    /// <para>
    /// A simple place is written bare-or-cloned exactly as before (clone only for a non-Copy arithmetic
    /// operand — comparisons always borrow, per #1282: the operator itself auto-refs a bare place, so no
    /// move occurs). A compound expression (conditional/let/guard) OR a bare non-leaf expression (a
    /// nested <c>BinaryExpr</c> used directly, not nested inside a conditional — #1311, Task 3:
    /// <see cref="WriteOperand"/>'s own <c>BinaryExpr</c> case ignores <paramref name="coerceTo"/>
    /// entirely) renders via <see cref="WriteOwnedOperand"/>, which ALWAYS clones a non-Copy leaf place
    /// regardless of <paramref name="isArithmetic"/> — unlike the bare-place case, a conditional/let
    /// block's tail position is a move-out-of-<c>&amp;self</c> position no matter what consumes the
    /// block's result afterward, so skipping the clone for a comparison operand would leave the BLOCK
    /// itself failing to borrow-check (E0507), not just the outer operator. Then — mirroring
    /// <c>RustEmitter.ValueObjects.WriteDerived</c>'s <c>NumericCoercionWrap</c> precedent — wraps the
    /// WHOLE rendered expression once in <c>Decimal::from(...)</c> when its own inferred
    /// <paramref name="type"/> differs from <paramref name="coerceTo"/>.
    /// </para>
    /// <para>
    /// This deliberately does NOT call <c>NumericCoercionWrap</c> itself (#1293, Task 2): that helper is
    /// <c>private</c> on the sibling <c>RustEmitter</c> class, which already depends on this translator
    /// (<c>RustEmitter.ValueObjects.WriteDerived</c> calls <c>Translate</c>/<c>TranslateOwned</c>) — a
    /// call the other way would invert that dependency. It also solves a different, narrower problem: a
    /// declared-member-type-vs-body mismatch that can go either widening (<c>Int</c>→<c>Decimal</c>) or
    /// narrowing (<c>Decimal</c>→<c>Int</c>, defensive/normally validator-rejected), whereas
    /// <paramref name="coerceTo"/> here is always <c>Decimal</c> (set only by <see cref="WriteBinary"/>'s
    /// Int-opposite-a-Decimal check) — so a second, narrower <c>Decimal::from</c> literal is clearer than
    /// routing through a helper built for a different, wider contract.
    /// </para>
    /// <para>
    /// Scope (#1293 fixed the compound-arithmetic slice; #1311 extended it to comparisons, a conditional's
    /// own disagreeing branches — see <see cref="WriteReconciledBranch"/> — and a bare <c>BinaryExpr</c>
    /// operand): #1316 closed a bare <c>MemberAccessExpr</c>/<c>CallExpr</c> operand used directly (not
    /// nested in a conditional). Unlike the compound shapes above, a member access or call is already a
    /// tight-binding primary with no delimiting needed for precedence, so it is wrapped in
    /// <c>Decimal::from(...)</c> ONLY when coercion is actually needed — reusing
    /// <see cref="WriteOwnedOperand"/>'s "compound" treatment unconditionally would wrap even the
    /// no-coercion case in bare <c>(...)</c> (a plain accessor call has no self-enclosing parens for
    /// <see cref="StripOuterParens"/> to remove), regressing every currently-passing shape. A bare
    /// <c>UnaryExpr</c> operand (e.g. <c>-baseAmount</c>) had the identical defect — <c>WriteUnary</c>
    /// never consults <paramref name="coerceTo"/> — closed by #1321 the same way, since a negation is
    /// likewise a tight-binding primary with no self-enclosing parens.
    /// </para>
    /// <para>
    /// The widen/map-widen DECISION is no longer re-derived here (#1356): it is the shared, cross-target
    /// <see cref="BranchReconciliation.Classify"/> — the same one <see cref="WriteReconciledBranch"/> asks
    /// of a conditional's two branches, and the same one <see cref="WriteBinary"/> asks for its operands'
    /// <c>Some(...)</c>-wrapping. Only the Rust RENDERING (which prefix, which suffix, where) stays local.
    /// </para>
    /// </summary>
    private void WriteArithmeticOperand(Expr expr, StringBuilder sb, string? enumHint, TypeRef? coerceTo, bool isArithmetic, TypeRef? type)
    {
        // The same shared decision WriteReconciledBranch asks (#1356), with `coerceTo` standing in for the
        // sibling's type: WriteBinary sets `coerceTo` non-null EXACTLY when it saw this side as an `Int`
        // opposite a `Decimal` sibling (and it is this method's only caller), so Classify's
        // `sibling?.Name == "Decimal"` test reads back the very fact that produced `coerceTo`. Depends only
        // on the two types (known up front), not on the rendered text, so it's classified once and shared
        // by both branches below. NeedsWiden = widen bare; NeedsOptionalWiden = widen inside the Option.
        BranchReconciliation needs = BranchReconciliation.Classify(type, coerceTo);
        var needsWrap = needs.NeedsWiden || needs.NeedsOptionalWiden;

        if (expr is ConditionalExpr or LetExpr or GuardExpr or BinaryExpr)
        {
            // An optional operand's owned rendering is already `Option<...>` — a bare `Decimal::from(...)`
            // prefix around it doesn't compile (E0277), so map inside the Option instead (NeedsOptionalWiden:
            // #1343, the same dimension #1335 gave conditional branches).
            //
            // The prefix is picked before rendering and `WriteOwnedOperand` writes straight into `sb` —
            // no intermediate buffer needed.
            sb.Append(needs.NeedsWiden ? "Decimal::from(" : "(");
            WriteOwnedOperand(expr, sb);
            sb.Append(')');
            if (needs.NeedsOptionalWiden)
            {
                sb.Append(".map(Decimal::from)");
            }

            return;
        }

        var clone = isArithmetic && IsNonCopyPlace(expr, type);

        if (expr is MemberAccessExpr or CallExpr or UnaryExpr && needsWrap)
        {
            // Mirrors the compound-operand branch above: an optional operand's rendering is already
            // `Option<...>` (or a reference to one, for an accessor call), so a bare `Decimal::from(...)`
            // prefix around it doesn't compile (E0277) — map inside the Option instead (#1354, closing the
            // same #1343/#1347 defect class for this remaining call site).
            if (needs.NeedsOptionalWiden)
            {
                WriteOperand(expr, sb, enumHint, coerceTo: null, clone);
                sb.Append(".map(Decimal::from)");
            }
            else
            {
                sb.Append("Decimal::from(");
                WriteOperand(expr, sb, enumHint, coerceTo: null, clone);
                sb.Append(')');
            }

            return;
        }

        WriteOperand(expr, sb, enumHint, coerceTo, clone);
    }

    /// <summary>
    /// Writes an expression so it evaluates to an owned value, recursing into a conditional's branches
    /// (including nested conditionals) so a leaf place a branch would otherwise move out of
    /// <c>&amp;self</c> is cloned instead — the block-expression dual of <see cref="WriteOperandValue"/>
    /// (#1268). Shared by the quantity <c>+</c>/<c>-</c> guard, the general arithmetic/comparison path
    /// (#1282, #1311), a bare conditional/let derived-member body
    /// (<see cref="RustExpressionTranslator.TranslateOwned"/>, #1282), and a <c>CoalesceExpr</c> arm
    /// (<see cref="WriteOperandValue"/>, #1282). Always clones/normalizes a non-Copy leaf place — this is
    /// unconditional (not gated by whether the caller is arithmetic or a comparison), because a
    /// conditional/let block's own tail position requires an owned value to type/borrow-check regardless
    /// of what the surrounding operator does with the block's result (#1311).
    /// </summary>
    private void WriteOwnedOperand(Expr expr, StringBuilder sb)
    {
        if (expr is ConditionalExpr cond)
        {
            var condBuf = new StringBuilder();
            Write(cond.Condition, condBuf, null);
            TypeScope scope = EffectiveScope();
            TypeRef? thenType = _resolver.Infer(cond.Then, scope);
            TypeRef? elseType = _resolver.Infer(cond.Else, scope);
            sb.Append("if ").Append(StripOuterParens(condBuf.ToString())).Append(" { ");
            WriteReconciledBranch(cond.Then, thenType, elseType, sb);
            sb.Append(" } else { ");
            WriteReconciledBranch(cond.Else, elseType, thenType, sb);
            sb.Append(" }");
            return;
        }

        if (expr is LetExpr let)
        {
            List<string> pushed = WriteLetBindings(let.Bindings, sb, cloneNonCopyPlaces: true);
            var bodyBuf = new StringBuilder();
            WriteOwnedOperand(let.Body, bodyBuf);
            sb.Append(StripOuterParens(bodyBuf.ToString()));
            sb.Append(" }");
            PopLocals(pushed);
            return;
        }

        if (expr is GuardExpr g)
        {
            // `when` is a semantic-only disambiguation with no runtime Rust representation (mirrors
            // Write's GuardExpr case) — the owned-value treatment belongs to the guarded body.
            WriteOwnedOperand(g.Body, sb);
            return;
        }

        WriteOwnedLeaf(expr, sb);
    }

    /// <summary>
    /// Writes one conditional branch, individually widened to <c>Decimal</c> when its own inferred type
    /// is a non-optional <c>Int</c> while the SIBLING branch is <c>Decimal</c>, map-widened
    /// (<c>.map(Decimal::from)</c>) when its own inferred type is an OPTIONAL <c>Int</c> while the
    /// SIBLING branch is <c>Decimal</c> (#1335 — the branch's owned rendering is already
    /// <c>Option&lt;i64&gt;</c>, so a bare <c>Decimal::from(...)</c> prefix does not compile; mapping
    /// inside the <c>Option</c> is required instead), and/or <c>Some(...)</c>-wrapped when its own
    /// inferred type is non-optional while the SIBLING branch is optional. <see cref="TypeResolver"/>
    /// already widens the conditional's own aggregate type to the wider/optional-joined type of the two
    /// branches (#975), so the outer <c>coerceTo</c> comparison in <see cref="WriteArithmeticOperand"/>
    /// (and <c>WriteDerived</c>'s own whole-body <c>Some(...)</c>-wrap decision, #1329) never sees a
    /// mismatch here — each branch still renders in its own native Rust type/optionality, so an
    /// unreconciled pair emits two different types in the same <c>if</c>/<c>else</c> (a real
    /// <c>cargo check</c> E0308: numeric — #1311; optionality — #1331; optional numeric — #1335).
    /// Reconciling per-branch (rather than a single wrap around the whole conditional) is required
    /// because the branches disagree with EACH OTHER, not with an externally supplied
    /// <c>coerceTo</c>. Fixed here in the emitter (not the semantic validator): a widened or
    /// optional-joined conditional is a legitimate, cross-target-sanctioned pattern (#975) — this is a
    /// Rust-only rendering gap, not a modeling error. The <c>NeedsWiden</c>/<c>NeedsOptionalWiden</c>
    /// widen cases are mutually exclusive (they key off the same branch's own optionality: the former
    /// requires it non-optional, the latter requires it optional). <c>NeedsWiden</c> composes with
    /// <c>NeedsSomeWrap</c> as <c>Some(Decimal::from(...))</c> (wrap outside, widen inside) — the value
    /// must be a <c>Decimal</c> before it becomes an <c>Option&lt;Decimal&gt;</c>. <c>NeedsOptionalWiden</c>
    /// never composes with <c>NeedsSomeWrap</c>: <c>NeedsSomeWrap</c> also requires the branch itself to
    /// be non-optional, so a branch that is already <c>Option</c>-shaped (<c>NeedsOptionalWiden</c>)
    /// never needs the extra <c>Some(...)</c> wrap. <paramref name="branchType"/>/<paramref name="siblingType"/>
    /// are inferred once by the caller (<see cref="WriteOwnedOperand"/>) and passed in rather than
    /// re-inferred here — <c>Then</c>/<c>Else</c> would otherwise each be walked twice per conditional
    /// (#1345). The DECISION — which of the three dimensions apply — is the shared, cross-target
    /// <see cref="BranchReconciliation.Classify"/> (#1368); only the Rust RENDERING below is local.
    /// </summary>
    private void WriteReconciledBranch(Expr branch, TypeRef? branchType, TypeRef? siblingType, StringBuilder sb)
    {
        BranchReconciliation needs = BranchReconciliation.Classify(branchType, siblingType);

        if (needs.NeedsSomeWrap)
        {
            sb.Append("Some(");
        }

        if (needs.NeedsWiden)
        {
            sb.Append("Decimal::from(");
        }

        WriteOwnedOperand(branch, sb);
        if (needs.NeedsWiden)
        {
            sb.Append(')');
        }

        if (needs.NeedsOptionalWiden)
        {
            sb.Append(".map(Decimal::from)");
        }

        if (needs.NeedsSomeWrap)
        {
            sb.Append(')');
        }
    }

    /// <summary>
    /// Writes a leaf (non-conditional/let/guard) expression as an owned value — the base case
    /// <see cref="WriteOwnedOperand"/> recurses down to. A <c>String</c>-typed <b>place</b>
    /// (identifier/member access) is normalized via <c>.to_string()</c> (correct whether it renders as
    /// an owned <c>String</c> field or a borrowed <c>&amp;str</c> accessor result — <c>.clone()</c> on
    /// the latter would stay a <c>&amp;str</c> and mistype the position); any other non-<c>Copy</c>
    /// place is cloned. A <b>non-place</b> String leaf (a concatenation) is left as-is: it already
    /// renders as an owned <c>String</c> via <see cref="WriteStringOwned"/>, and appending a suffix
    /// after <see cref="StripOuterParens"/> has removed its enclosing parens would bind to the
    /// concatenation's last operand instead of the whole expression.
    /// </summary>
    private void WriteOwnedLeaf(Expr expr, StringBuilder sb)
    {
        TypeRef? type = _resolver.Infer(expr, EffectiveScope());
        var bodyBuf = new StringBuilder();
        Write(expr, bodyBuf, null);
        sb.Append(StripOuterParens(bodyBuf.ToString()));

        var isPlace = expr is IdentifierExpr or MemberAccessExpr;
        if (type is { Name: "String", IsOptional: false } && isPlace)
        {
            sb.Append(".to_string()");
        }
        else if (IsNonCopyPlace(expr, type))
        {
            sb.Append(".clone()");
        }
    }

    /// <summary>
    /// Writes an expression as an owned value (used for coalesce arms): cloned when it is a place. A
    /// compound (conditional/let/guard) arm routes through <see cref="WriteOwnedOperand"/> instead, so a
    /// leaf place a branch would otherwise move out of <c>&amp;self</c> is cloned too (#1282) — the
    /// non-compound case below is unchanged. <paramref name="knownType"/> lets a caller that already
    /// inferred <paramref name="expr"/>'s type (e.g. to pick a coalesce combinator, #1333) pass it
    /// through instead of paying a second <see cref="TypeResolver.Infer"/> walk for the same node.
    /// </summary>
    private void WriteOperandValue(Expr expr, StringBuilder sb, TypeRef? knownType = null)
    {
        if (expr is ConditionalExpr or LetExpr or GuardExpr)
        {
            WriteOwnedOperand(expr, sb);
            return;
        }

        TypeRef? type = knownType ?? _resolver.Infer(expr, EffectiveScope());
        var clone = IsNonCopyPlace(expr, type);
        Write(expr, sb, null);
        if (clone)
        {
            sb.Append(".clone()");
        }
    }

    private void WriteLet(LetExpr let, StringBuilder sb, TypeRef? coerceTo)
    {
        // `let x = e1, y = e2 in body` -> `{ let x = e1; let y = e2; body }` (a Rust block expression).
        // A binding's value is written as-is here: it need not be an owned value (e.g. an accessor call
        // like `title.trim()` legitimately binds a borrow), so it is not cloned.
        List<string> pushed = WriteLetBindings(let.Bindings, sb, cloneNonCopyPlaces: false);

        // The block's return value needs no outer parentheses (rustc warns on them), so render the
        // body to a buffer and drop one fully-enclosing pair.
        var bodyBuf = new StringBuilder();
        Write(let.Body, bodyBuf, coerceTo);
        sb.Append(StripOuterParens(bodyBuf.ToString()));
        sb.Append(" }");

        PopLocals(pushed);
    }

    /// <summary>
    /// Writes a <c>let</c> block's opening brace and bindings; caller writes the body and closing
    /// brace, then calls <see cref="PopLocals"/>. When <paramref name="cloneNonCopyPlaces"/> is set (the
    /// <see cref="WriteOwnedOperand"/> context, #1268), a binding's value is itself written as an owned
    /// value via <see cref="WriteOwnedOperand"/> — not just cloned when it's a bare place, but recursing
    /// into a compound (conditional/let/guard) value too (#1282) — otherwise binding it would move a
    /// non-Copy leaf out of <c>&amp;self</c>, and the block must still yield an owned value once its
    /// body is later cloned/consumed.
    /// </summary>
    private List<string> WriteLetBindings(IReadOnlyList<LetBinding> bindings, StringBuilder sb, bool cloneNonCopyPlaces)
    {
        var pushed = new List<string>();
        sb.Append("{ ");
        foreach (LetBinding b in bindings)
        {
            sb.Append("let ").Append(RustNaming.Field(b.Name)).Append(" = ");
            TypeRef? bindingType = _resolver.Infer(b.Value, EffectiveScope());
            if (cloneNonCopyPlaces)
            {
                WriteOwnedOperand(b.Value, sb);
            }
            else
            {
                Write(b.Value, sb, null);
            }

            sb.Append("; ");
            PushLocal(b.Name, bindingType);
            pushed.Add(b.Name);
        }

        return pushed;
    }

    private void PopLocals(List<string> pushed)
    {
        for (var i = pushed.Count - 1; i >= 0; i--)
        {
            PopLocal(pushed[i]);
        }
    }

    /// <summary>
    /// Internal (not private) so <c>Koine.Compiler.Tests</c> can call it directly with the exact
    /// argument shape <see cref="Write"/>'s own <c>IdentifierExpr</c> case uses — that call site is
    /// unreachable from any real <c>.koi</c> model today (#1355), so this is the only way to pin its
    /// behavior independent of <see cref="WriteOperand"/>'s already-covered path.
    /// <para>
    /// Resolves the identifier's own optionality internally (locals via <c>_locals</c>, members via
    /// <see cref="TypeResolver.Infer"/>) rather than depending on a caller-supplied <c>ownType</c> — the
    /// two call sites (this one and <see cref="WriteOperand"/>'s) can no longer silently diverge, since
    /// neither threads its own type through anymore (#1355, closes the gap #1347 patched at only one of
    /// the two sites).
    /// </para>
    /// </summary>
    internal void WriteIdentifier(string name, StringBuilder sb, string? enumHint, TypeRef? coerceTo)
    {
        // (1) Local (lambda/command/factory parameter, let binding): verbatim snake_case.
        if (_locals.IsLocal(name))
        {
            // A local pushed with NO type (a let binding whose value the resolver couldn't infer, or a
            // collection-lambda parameter whose element type didn't resolve) has an unknown optionality.
            // Defaulting that to `null` makes EmitCoerced read it as non-optional and wrap it in a bare
            // `Decimal::from(...)` — invalid Rust (E0277) if it is really an `Option`. When such a local
            // SHADOWS a member, fall back to the shadowed member's DECLARED type — the best available
            // evidence for the one question EmitCoerced is asking here (a Decimal widen is already owed:
            // is the value Option-shaped, so it must map inside the Option?), and exactly what this
            // branch resolved before #1367 replaced a caller-threaded `ownType` with the precise
            // `_locals` lookup (#1374).
            //
            // Asked of DeclaredMemberType (the base member scope) rather than InferType (EffectiveScope),
            // because EffectiveScope now MASKS an unresolved shadow instead of letting it fall through to
            // the member — it must, or a same-named member's type silently decides whether an unrelated
            // local gets coerced at all (#1498). That masking is right for "should this widen?" and wrong
            // for "how should an already-owed widen be shaped?", so this call site names the scope it
            // actually wants instead of depending on the other's fold. Gated on the Decimal coercion
            // EmitCoerced actually consults, mirroring the member branch below, so the common case pays
            // no resolver walk.
            TypeRef? ownType = _locals.TypeOf(name)
                ?? (coerceTo?.Name == "Decimal" ? DeclaredMemberType(new IdentifierExpr(name)) : null);
            EmitCoerced(sb, coerceTo, ownType, () => sb.Append(RustNaming.Field(name)));
            return;
        }

        // (2) Nullary value builtin such as `now` (unless shadowed by a real member).
        if (BuiltinOps.IsNullaryValueOp(name) && !_memberNames.Contains(name) && name == "now")
        {
            sb.Append("crate::koine_runtime::now()");
            return;
        }

        // (3) Enum member reference -> EnumName::Variant. Owners are scoped to what's visible from
        // this translator's own context (#1739, ported here by #1793) so an enum only reachable
        // through an unrelated context can't win the last-write-wins fallback — on this target that
        // was not merely a wrong qualifier but a hard `rustc` E0308, since the emitted path names a
        // variant of the wrong enum type.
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
                sb.Append(_typeMapper.QualifyTypeName(enumType)).Append("::").Append(VariantOf(enumType, name));
                return;
            }
        }

        // (4) Member of the enclosing type: `self.<snake>` in a body (a stored field reads directly;
        // a derived member reads via its accessor), bare `<snake>` in a constructor/invariant.
        if (_memberNames.Contains(name))
        {
            // Only worth resolving when EmitCoerced can actually use it (its own Decimal-coerceTo
            // gate) — every OTHER member-identifier write (the overwhelming majority) would otherwise
            // pay a TypeResolver walk whose result is immediately discarded.
            TypeRef? ownType = coerceTo?.Name == "Decimal" ? InferType(new IdentifierExpr(name)) : null;
            EmitCoerced(sb, coerceTo, ownType, () =>
            {
                if (_mode == NameMode.Property)
                {
                    // A stored field reads directly; a derived member (or any member in projection
                    // mode, reading from a borrowed source) reads through its accessor method.
                    sb.Append(MemberReceiver).Append('.').Append(RustNaming.Field(name));
                    if (_membersAsAccessors || _derivedMembers.Contains(name))
                    {
                        sb.Append("()");
                    }
                }
                else
                {
                    // A stored field IS the constructor parameter of the same name; a derived member is
                    // not a parameter at all, so its derivation is substituted instead (issue #1764).
                    if (!TryWriteDerivedBody(name, sb))
                    {
                        sb.Append(RustNaming.Field(name));
                    }
                }
            });
            return;
        }

        // (4b) A bare specification reference: inline its body in the current scope (#2154).
        if (SpecBodies.TryGetValue(name, out Expr? specBody) && _inliningSpecs.Add(name))
        {
            try
            {
                sb.Append('(');
                Write(specBody, sb, null);
                sb.Append(')');
            }
            finally
            {
                _inliningSpecs.Remove(name);
            }

            return;
        }

        // (5) An enum *type* reference (qualifier of `OrderStatus.Draft`): the PascalCase type,
        // module-qualified when the enum is owned by another bounded context.
        if (_index.Classify(_resolver.Context, name) == TypeKind.Enum)
        {
            sb.Append(_typeMapper.QualifyTypeName(name));
            return;
        }

        // (6) Unknown identifier: best-effort snake.
        sb.Append(RustNaming.Field(name));
    }

    /// <summary>
    /// Substitutes a <b>derived</b> member's defining expression at its reference site, parenthesized and
    /// translated in the current (parameter) scope, returning <c>false</c> when <paramref name="name"/> is
    /// not derived.
    /// <para>
    /// Issue #1764, the Rust sibling of #1756/#1760 (C#). A value object's/entity's <c>invariant</c>
    /// guards are emitted at the TOP of the smart constructor, before <c>Ok(Self { .. })</c> — so an
    /// invalid instance is never even partially constructed — and every member reference there renders as
    /// the constructor parameter of the same name (<see cref="NameMode.Parameter"/>). That is exact for a
    /// <em>stored</em> field, which IS a parameter, but a derived member has neither a parameter nor a
    /// constructed <c>self</c> to read at that point: the guard used to emit a bare name that bound to
    /// nothing (<c>rustc</c> E0425). Inlining the derivation over the parameters keeps the
    /// validate-before-construct ordering and evaluates exactly what the accessor will later compute.
    /// </para>
    /// <para>
    /// Substitution recurses (a derived member may be defined over another one) and is bounded by
    /// <see cref="_inliningDerived"/>, a visited set scoped to the path currently being expanded and
    /// released in the <c>finally</c> — so a diamond (one guard reaching a derivation along two paths)
    /// substitutes on both, and only genuine re-entry, i.e. a <em>cyclic</em> derivation, hits the
    /// bail-out. A cycle is not rejected upstream today (the only cycle validator is <c>KOI1003</c>, for
    /// specs), so that bail-out degrades to the pre-fix bare name and its E0425 rather than recursing
    /// forever — a loud failure on a model that is already broken.
    /// </para>
    /// <para>
    /// Substitution is also refused where the reference site would <b>capture</b> the derivation's free
    /// names (<see cref="WouldBeCaptured"/>): a lambda/<c>let</c> binding and a member render into one
    /// Rust identifier space, so splicing a derivation whose body reads a name currently shadowed by such a
    /// binding would silently read the WRONG value. Bailing out leaves the pre-fix bare name and its loud
    /// E0425 instead of trading a build break for an unsound guard.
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

        // A derived member of enum type expects its own enum, exactly as its accessor body does
        // (WriteDerived's EnumExpectedRef), so a bare shared variant reference qualifies correctly.
        var outerExpectedEnum = _expectedEnum;
        _expectedEnum = member.ExpectedEnum;

        try
        {
            if (_hoisted is { } hoisted && CanHoist(member))
            {
                // Dependencies hoist while rendering the body, so they land in the list first (topo order).
                if (!hoisted.Exists(h => h.Name == name))
                {
                    var inner = new StringBuilder();
                    Write(member.Body, inner, null);
                    hoisted.Add((name, inner.ToString()));
                }

                sb.Append(RustNaming.Field(name));
                return true;
            }

            sb.Append('(');
            Write(member.Body, sb, null);
            sb.Append(')');
        }
        finally
        {
            _expectedEnum = outerExpectedEnum;
            _inliningDerived.Remove(name);
        }

        return true;
    }

    // Hoist only a derived member that is cheap to evaluate eagerly: it cannot fault (so evaluation order
    // vs the guard's short-circuit is unobservable) and is a Copy scalar (no move/`var` inference issues).
    private bool CanHoist(DerivedMember member) =>
        InferType(member.Body) is { IsOptional: false, Name: "Int" or "Decimal" or "Bool" }
        && MemberAnalysis.IsFaultFree(member.Body, n => _derivedBodies.TryGetValue(n, out DerivedMember d) ? d.Body : null);

    /// <summary>Starts collecting hoisted derived-member bindings for one guard clause (#1774).</summary>
    internal void BeginHoist() => _hoisted = new();

    /// <summary>Ends the clause: writes one <c>let</c> per distinct derived member it referenced.</summary>
    internal void FlushHoist(StringBuilder sb, string indent)
    {
        foreach (var (name, value) in _hoisted ?? [])
        {
            sb.Append(indent).Append("let ").Append(RustNaming.Field(name)).Append(" = ").Append(value).Append(";\n");
        }

        _hoisted = null;
    }

    /// <summary>
    /// Whether any FREE name reachable from <paramref name="body"/> — following references to further
    /// derived members — is currently bound as a local in the ENCLOSING scope where substitution would
    /// happen, i.e. whether splicing the body here would silently rebind such a name to a lambda/<c>let</c>
    /// parameter instead of the constructor parameter it means. <see cref="MemberAnalysis.ReferencedIdentifiers"/>
    /// already excludes names <paramref name="body"/> binds itself (its own lambda parameters/let names),
    /// so this can only refuse a substitution that would have been safe, never allow one that isn't.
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

    /// <summary>
    /// Wraps an emitted Int identifier in <c>Decimal::from(…)</c> when a Decimal is expected — or, when
    /// the identifier's own <paramref name="ownType"/> is itself optional, maps inside the Option instead
    /// (<c>.map(Decimal::from)</c>): a bare <c>Decimal::from(...)</c> around an <c>Option&lt;i64&gt;</c>
    /// operand does not compile (#1343, mirrors WriteReconciledBranch's NeedsOptionalWiden, #1335).
    /// <para>
    /// <b>Deliberately NOT routed through <see cref="BranchReconciliation.Classify"/></b> (#1356), unlike
    /// its three sibling call sites (<see cref="WriteBinary"/>, and both of
    /// <see cref="WriteArithmeticOperand"/>'s branches). Those reconcile a value against a SIBLING whose
    /// type is known; this one coerces a value toward a <paramref name="coerceTo"/> DIRECTIVE the caller
    /// has already established — and the two disagree on exactly the case that matters here, an
    /// <paramref name="ownType"/> that does not resolve. <see cref="BranchReconciliation"/> degrades a
    /// <see langword="null"/> type to "reconcile nothing" (right for a branch pair: render it as-is), but a
    /// <see langword="null"/> <paramref name="ownType"/> is reachable and must still widen — a local is
    /// registered in <c>_locals</c> with a <see langword="null"/> top-of-stack type when one isn't known
    /// (<see cref="PushLocal"/>'s type is optional; a lambda parameter whose element type does not resolve
    /// passes none), while <c>coerceTo</c> comes from <see cref="TypeResolver"/> via
    /// <see cref="WriteBinary"/>. So an unknown-typed local opposite a <c>Decimal</c> still needs its
    /// <c>Decimal::from(...)</c>; classifying it would silently drop the widen and emit an
    /// <c>i64</c> against a <c>Decimal</c> (a real <c>cargo check</c> E0308). Pinned by
    /// <c>RustExpressionTranslatorTests.Write_identifier_case_widens_an_untyped_local_coerced_toward_decimal</c>.
    /// </para>
    /// </summary>
    private static void EmitCoerced(StringBuilder sb, TypeRef? coerceTo, TypeRef? ownType, Action emit)
    {
        if (coerceTo?.Name != "Decimal")
        {
            emit();
            return;
        }

        if (ownType is { IsOptional: true })
        {
            emit();
            sb.Append(".map(Decimal::from)");
            return;
        }

        sb.Append("Decimal::from(");
        emit();
        sb.Append(')');
    }

    private void WriteMemberAccess(MemberAccessExpr ma, StringBuilder sb)
    {
        // Qualified enum-member access: `OrderStatus.Cancelled` -> `OrderStatus::Cancelled`.
        if (ma.Target is IdentifierExpr qualifier && !_memberNames.Contains(qualifier.Name)
            && !_locals.IsLocal(qualifier.Name) && _index.Classify(_resolver.Context, qualifier.Name) == TypeKind.Enum)
        {
            sb.Append(_typeMapper.QualifyTypeName(qualifier.Name)).Append("::").Append(VariantOf(qualifier.Name, ma.MemberName));
            return;
        }

        var target = new StringBuilder();
        Write(ma.Target, target, null);
        var t = target.ToString();
        switch (ma.MemberName)
        {
            case "isEmpty":
                sb.Append(t).Append(".is_empty()");
                return;
            case "isNotEmpty":
                sb.Append('!').Append(t).Append(".is_empty()");
                return;
            case "count":
            case "length":
                // String/collection length; cast to i64 so it composes with Koine `Int` arithmetic.
                sb.Append('(').Append(t).Append(".len() as i64)");
                return;
            case "trim":
                sb.Append(t).Append(".trim()");
                return;
            case "lower":
                sb.Append(t).Append(".to_lowercase()");
                return;
            case "upper":
                sb.Append(t).Append(".to_uppercase()");
                return;
            case "isBlank":
                sb.Append(t).Append(".trim().is_empty()");
                return;
            case "isPresent":
                sb.Append(IsKnownPresentTarget(ma.Target) ? "true" : t + ".is_some()");
                return;
            case "isNone":
            case "isAbsent":
                sb.Append(IsKnownPresentTarget(ma.Target) ? "false" : t + ".is_none()");
                return;
            default:
                // A field/derived-member access on another value: call its accessor.
                sb.Append(t).Append('.').Append(RustNaming.Field(ma.MemberName)).Append("()");
                return;
        }
    }

    /// <summary>
    /// True when a presence check (<c>isPresent</c>/<c>isNone</c>/<c>isAbsent</c>) on
    /// <paramref name="target"/> is statically resolved rather than a real <c>Option</c> query. Two
    /// independent cases:
    /// <list type="bullet">
    /// <item>A constant-defaulted member read in the smart-constructor window — a bare
    /// <c>fieldName</c> identifier in <see cref="NameMode.Parameter"/> that is not shadowed by a local.
    /// Only there has <c>unwrap_or_else</c> already resolved the member to a bare <c>T</c> local (the
    /// <c>Some(...)</c> re-wrap runs after the guards, #1472).</item>
    /// <item>ANY identifier currently shadowed by a local (<see cref="PushLocal"/>) whose pushed type is
    /// itself non-optional. <c>WriteInvariantGuard</c>'s presence-guard narrowing (#1489) pushes exactly
    /// such a local — the underlying, non-optional type of a member it has already proven present (it's
    /// translating the body of the <c>if let Some(field) = ..</c> that established that) — so a body that
    /// itself re-queries presence on that same member (e.g. a redundant
    /// <c>taxRate.isPresent when taxRate.isPresent</c>) must fold to the same known answer instead of
    /// calling <c>.is_some()</c> on what is now a bare, non-<c>Option</c> local (a real <c>cargo check</c>
    /// <c>E0599</c> otherwise). Since <c>isPresent</c>/<c>isNone</c> is only ever legal (per semantic
    /// validation) on an originally-optional identifier, any local hit here is necessarily one of these
    /// narrowed shadows — a genuinely non-optional local (a command parameter, a <c>let</c> binding of a
    /// non-optional value) could never legally be the target of a presence check in the first place.</item>
    /// </list>
    /// <para>
    /// The <see cref="NameMode.Property"/> instance-body context is otherwise left alone: a derived
    /// getter, or a command's post-transition invariant re-check outside the narrowed scope above, reads
    /// the stored <c>self.&lt;field&gt;</c>, which really is an <c>Option&lt;T&gt;</c> and must keep
    /// querying it for real.
    /// </para>
    /// </summary>
    private bool IsKnownPresentTarget(Expr target)
    {
        if (target is not IdentifierExpr id)
        {
            return false;
        }

        if (_locals.IsLocal(id.Name))
        {
            return _locals.TypeOf(id.Name) is { IsOptional: false };
        }

        return _mode == NameMode.Parameter && _constantDefaultedMembers.Contains(id.Name);
    }

    private void WriteCall(CallExpr call, StringBuilder sb)
    {
        var target = new StringBuilder();
        Write(call.Target, target, null);
        var t = target.ToString();

        switch (call.Method)
        {
            case "startsWith":
                sb.Append(t).Append(".starts_with(");
                WriteStrRef(call.Args[0], sb);
                sb.Append(')');
                return;
            case "endsWith":
                sb.Append(t).Append(".ends_with(");
                WriteStrRef(call.Args[0], sb);
                sb.Append(')');
                return;
            case "contains":
                sb.Append(t).Append(".contains(");
                WriteStrRef(call.Args[0], sb);
                sb.Append(')');
                return;
            case "all":
                sb.Append(t).Append(".iter().all(|").Append(LambdaParam(call)).Append("| ");
                WriteLambdaBody(call, sb);
                sb.Append(')');
                return;
            case "any":
                sb.Append(t).Append(".iter().any(|").Append(LambdaParam(call)).Append("| ");
                WriteLambdaBody(call, sb);
                sb.Append(')');
                return;
            case "none":
                sb.Append('!').Append(t).Append(".iter().any(|").Append(LambdaParam(call)).Append("| ");
                WriteLambdaBody(call, sb);
                sb.Append(')');
                return;
            case "sum":
                sb.Append("crate::koine_runtime::koine_sum(").Append(MapProjection(call, t)).Append(')');
                return;
            case "min":
                sb.Append("crate::koine_runtime::koine_min(").Append(MapProjection(call, t)).Append(')');
                return;
            case "max":
                sb.Append("crate::koine_runtime::koine_max(").Append(MapProjection(call, t)).Append(')');
                return;
            case "distinctBy":
                // True when every projected key is distinct: `HashSet::insert` returns false on a repeat.
                // The block keeps the `seen` set local, so it composes as a sub-expression.
                sb.Append("{ let mut seen = std::collections::HashSet::new(); ")
                  .Append(MapProjection(call, t)).Append(".all(|k| seen.insert(k)) }");
                return;
            default:
                // A spec call `o.IsLarge()` invokes the module's free `is_large(&o)` predicate (#2154).
                if (call.Args.Count == 0
                    && _resolver.Infer(call.Target, EffectiveScope()) is { } receiverType
                    && _index.TryGetSpec(receiverType.Name, call.Method, out SpecDecl spec))
                {
                    sb.Append(RustNaming.SpecFunction(spec)).Append("(&").Append(t).Append(')');
                    return;
                }

                // Every call op BuiltinOps admits is handled above; fail loudly rather than emit a
                // silently-wrong `false` for a gap (#2156).
                throw new NotSupportedException($"Rust emitter has no lowering for call '{call.Method}'.");
        }
    }

    /// <summary>
    /// The Rust closure parameter PATTERN for a collection-predicate call (<c>all</c>/<c>any</c>/
    /// <c>none</c>) or a fold projection (<c>sum</c>/<c>min</c>/<c>max</c>'s <see cref="MapProjection"/>,
    /// #1931): a bare escaped name when the element type is not <c>Copy</c> (left bound to the
    /// <c>&amp;T</c> reference <c>.iter()</c> yields — member/accessor calls in the body already resolve
    /// through Rust's auto-ref/deref regardless), or a <c>&amp;name</c> deref pattern when it IS
    /// <c>Copy</c> (#1801) — binding the parameter BY VALUE so a body comparison against a bare value
    /// (e.g. an enum member, <c>k != Kind::Idle</c>) type-checks the same way it does on every other
    /// by-value-binding target, without threading a "by-ref binder" bit through
    /// <see cref="WriteLambdaBody"/> or every comparison call site. A non-<c>Copy</c> element (a value
    /// object) must NOT take this pattern — deref-binding it would try to move it out of the reference
    /// <c>.iter()</c> yields (E0507).
    /// </summary>
    private string LambdaParam(CallExpr call)
    {
        if (call.Args is not [LambdaExpr lambda])
        {
            return "_x";
        }

        var name = RustNaming.Field(lambda.Parameter);
        TypeRef? element = TypeResolver.ElementOf(_resolver.Infer(call.Target, EffectiveScope()));
        return element is { } el && _typeMapper.IsCopy(el) ? "&" + name : name;
    }

    /// <summary>Writes a predicate lambda body with its parameter pushed as a local (element type).</summary>
    private void WriteLambdaBody(CallExpr call, StringBuilder sb)
    {
        if (call.Args is not [LambdaExpr lambda])
        {
            sb.Append("false");
            return;
        }

        TypeRef? element = TypeResolver.ElementOf(_resolver.Infer(call.Target, EffectiveScope()));
        PushLocal(lambda.Parameter, element);
        var bodyBuf = new StringBuilder();
        Write(lambda.Body, bodyBuf, null);
        sb.Append(StripOuterParens(bodyBuf.ToString()));
        PopLocal(lambda.Parameter);
    }

    /// <summary>
    /// Renders the <c>iter().map(...)</c> projection feeding a sum/min/max fold: each element is mapped
    /// through the lambda body and cloned to an owned value (so a stored value-object field projects to
    /// an owned operand the fold can consume). The closure parameter itself reuses <see cref="LambdaParam"/>
    /// — the same by-reference/deref-bind decision a quantifier's lambda parameter already makes (#1801)
    /// — so a bare-identifier body (<c>x =&gt; x</c>) over a <c>Copy</c> scalar element sees an owned
    /// <c>T</c>, not the <c>&amp;T</c> <c>.iter()</c> yields (#1931); a value-object element still binds
    /// by reference and the <c>.clone()</c> below makes its projected accessor result owned.
    /// </summary>
    private string MapProjection(CallExpr call, string target)
    {
        if (call.Args is not [LambdaExpr lambda])
        {
            return target + ".iter().cloned()";
        }

        TypeRef? element = TypeResolver.ElementOf(_resolver.Infer(call.Target, EffectiveScope()));
        PushLocal(lambda.Parameter, element);
        TypeRef? bodyType = _resolver.Infer(lambda.Body, EffectiveScope());
        var body = new StringBuilder();
        Write(lambda.Body, body, null);
        PopLocal(lambda.Parameter);

        // A non-Copy projection (a value object) must be owned for the fold; `.clone()` makes a
        // stored-field reference owned (and is a harmless no-op shape on an already-owned temporary).
        var owned = bodyType is { } bt && !_typeMapper.IsCopy(bt) ? ".clone()" : string.Empty;
        return $"{target}.iter().map(|{LambdaParam(call)}| {body}{owned})";
    }

    /// <summary>
    /// Writes a String-typed expression as an owned <c>String</c> — the left side of a <c>+</c> concat.
    /// A nested concatenation already evaluates to an owned String; everything else is owned with
    /// <c>.to_string()</c>, which yields a <c>String</c> whether the operand is a <c>String</c> place
    /// (a field/local) or a <c>&amp;str</c> (a <c>.trim</c> accessor, a nested value's String field, a
    /// literal) — <c>.clone()</c> would leave a <c>&amp;str</c> a <c>&amp;str</c> and break <c>+</c>.
    /// </summary>
    private void WriteStringOwned(Expr expr, StringBuilder sb)
    {
        if (expr is BinaryExpr { Op: BinaryOp.Add } nested)
        {
            WriteBinary(nested, sb, parenthesize: true);
            return;
        }

        Write(expr, sb, null);
        sb.Append(".to_string()");
    }

    /// <summary>
    /// True when <paramref name="expr"/>'s emitted Rust evaluates to a BORROWED <c>&amp;str</c> rather
    /// than an owned <c>String</c> — decided from the resolved AST/type, not by inspecting the rendered
    /// text (#1533; replaces a <c>body.EndsWith(".trim()")</c> heuristic that only recognized one of the
    /// borrowed shapes below). Three independent sources render borrowed:
    /// <list type="bullet">
    /// <item>a <c>.trim()</c> string member op (<c>str::trim</c> borrows its receiver);</item>
    /// <item>a smart enum's <c>String</c>-typed associated-data accessor (<c>fn symbol(&amp;self) -&gt;
    /// &amp;'static str</c>, deliberately <c>const</c>-shaped) — a <see cref="MemberAccessExpr"/> whose
    /// receiver resolves to a <see cref="TypeKind.Enum"/> and whose member resolves through
    /// <see cref="ModelIndex.TryGetMemberType(string?,string,string,out TypeRef)"/> to a non-optional
    /// <c>String</c>;</item>
    /// <item>a STORED (non-derived) <c>String</c> field on another value/entity/event — its accessor
    /// (<c>RustEmitter.ValueObjects.WriteAccessor</c>) deliberately returns <c>&amp;str</c> too, to avoid
    /// cloning on every field read. A DERIVED member's own accessor always returns an owned
    /// <c>String</c> instead (<c>WriteDerived</c>'s return type), so it is excluded via
    /// <see cref="MemberAnalysis.IsDerived"/>.</item>
    /// </list>
    /// A caller that needs an owned value from such a body must append <c>.to_string()</c>, not
    /// <c>.clone()</c> — cloning a <c>&amp;str</c> is still a <c>&amp;str</c>.
    /// </summary>
    internal bool ProducesBorrowedStr(Expr expr)
    {
        if (expr is not MemberAccessExpr ma)
        {
            return false;
        }

        if (ma.MemberName == "trim")
        {
            return true;
        }

        TypeRef? receiverType = _resolver.Infer(ma.Target, EffectiveScope());
        if (receiverType is null)
        {
            return false;
        }

        // Context-aware (R13.2): a bare `Currency` may resolve differently per bounded context, so the
        // lookups below must resolve against the SAME context TypeResolver.Infer just used — mirroring
        // TypeResolver.VisitMemberAccess and every sibling emitter's identical MemberAccessExpr check
        // (CSharp/Java/Kotlin/Php/Python/TypeScript), rather than a context-blind global overload.
        string? context = receiverType.Qualifier ?? _resolver.Context;

        if (_index.Classify(context, receiverType.Name) == TypeKind.Enum)
        {
            return _index.TryGetMemberType(context, receiverType.Name, ma.MemberName, out TypeRef enumMemberType)
                && enumMemberType is { Name: "String", IsOptional: false };
        }

        if (ResolveDecl(context, receiverType.Name) is not { } decl)
        {
            return false;
        }

        IReadOnlyList<Member>? members = decl switch
        {
            ValueObjectDecl v => v.Members,
            EntityDecl e => e.Members,
            EventDecl ev => ev.Members,
            IntegrationEventDecl ie => ie.Members,
            _ => null
        };

        Member? member = members?.FirstOrDefault(m => string.Equals(m.Name, ma.MemberName, StringComparison.Ordinal));
        return member is { Type: { Name: "String", IsOptional: false } }
            && !MemberAnalysis.IsDerived(member, members!.Select(m => m.Name));
    }

    /// <summary>Resolves a type declaration context-first (R13.2), falling back to the global view.</summary>
    private TypeDecl? ResolveDecl(string? context, string typeName)
    {
        if (context is not null && _index.TryGetDeclIn(context, typeName, out TypeDecl inContext))
        {
            return inContext;
        }

        return _index.TryGetDecl(typeName, out TypeDecl global) ? global : null;
    }

    /// <summary>True when an expression's inferred type is optional — used to decide <c>Some(...)</c> wrapping.</summary>
    public bool IsOptional(Expr expr) => _resolver.Infer(expr, EffectiveScope())?.IsOptional == true;

    /// <summary>The semantic type an expression infers to in this value object's scope (locals included) —
    /// used to reconcile a derived member's body type with its declared type (numeric widening, #961).</summary>
    public TypeRef? InferType(Expr expr) => _resolver.Infer(expr, EffectiveScope());

    /// <summary>
    /// Translates an expression to an owned value for a <c>return</c>/<c>Ok(...)</c> position, or a
    /// command transition's assignment RHS: a non-Copy place (a field/local such as the entity
    /// <c>id</c>, or a <c>.field()</c> accessor result) is cloned so the value is moved out by value
    /// rather than borrowed from <c>&amp;self</c>. A bare conditional/let/guard (no arithmetic operator
    /// at all) routes through <see cref="WriteOwnedOperand"/> instead, so a leaf place a branch would
    /// otherwise move out of <c>&amp;self</c> is cloned too (#1282) — the non-compound cases below are
    /// unchanged. Numeric widening toward a target's declared type (#1511) is deliberately NOT threaded
    /// through here — a directive parameter only ever reaches <see cref="Write"/>'s
    /// <c>IdentifierExpr</c>/<c>LiteralExpr</c> leaf cases (and, recursively, its
    /// <c>ConditionalExpr</c>/<c>GuardExpr</c>/<c>LetExpr</c> cases), silently dropping it for a
    /// <c>BinaryExpr</c>/<c>UnaryExpr</c>/<c>MemberAccessExpr</c>/<c>CallExpr</c>/<c>CoalesceExpr</c> RHS.
    /// Callers instead post-wrap this method's already-rendered, opaque string result with
    /// <c>RustEmitter.CoerceNumericBody</c> (mirroring <c>BuildFactoryCtorArgs</c>/<c>WriteDerived</c>),
    /// which works uniformly regardless of the expression's shape.
    /// </summary>
    public string TranslateOwned(Expr expr, string? expectedEnum = null)
    {
        if (expr is ConditionalExpr or LetExpr or GuardExpr)
        {
            var prevMode = _mode;
            _mode = NameMode.Property;
            _expectedEnum = expectedEnum;
            var ownedSb = new StringBuilder();
            WriteOwnedOperand(expr, ownedSb);
            _expectedEnum = null;
            _mode = prevMode;
            return ownedSb.ToString();
        }

        var rendered = Translate(expr, expectedEnum);
        TypeRef? type = _resolver.Infer(expr, EffectiveScope());

        // A String result may be `&str` (a `.trim` accessor, a nested value's String field, a literal)
        // or an owned `String`; `to_string()` owns either into the `String` the position expects, where
        // `.clone()` would leave a `&str` a `&str`.
        if (type is { Name: "String", IsOptional: false })
        {
            return rendered + ".to_string()";
        }

        var clone = IsNonCopyPlace(expr, type)
            || (expr is MemberAccessExpr && type is { } t && !_typeMapper.IsCopy(t));
        return clone ? rendered + ".clone()" : rendered;
    }

    /// <summary>
    /// Writes a string-typed argument as a <c>&amp;str</c> reference for the right side of Rust's
    /// string-concat <c>+</c> operator (<c>String + &amp;str</c>).
    /// <list type="bullet">
    ///   <item>A <c>String</c> literal is written as a <c>&amp;str</c> literal (<c>"…"</c>) — already
    ///   a <c>&amp;str</c>, no borrow needed.</item>
    ///   <item>An operand whose inferred type is <c>String</c> is written as <c>&amp;&lt;expr&gt;</c> —
    ///   <c>&amp;String</c> coerces to <c>&amp;str</c>.</item>
    ///   <item>Any other operand (e.g. <c>Int</c>, <c>Decimal</c>, <c>Bool</c>, an enum) is stringified
    ///   first: <c>&amp;&lt;expr&gt;.to_string()</c>.  Emitting a bare <c>&amp;&lt;expr&gt;</c> for a
    ///   non-<c>String</c> operand would produce e.g. <c>&amp;i64</c>, for which Rust has no
    ///   <c>Add&lt;String&gt;</c> impl — <c>cargo check</c> error E0369 (issue #837).</item>
    /// </list>
    /// Symmetric with <see cref="WriteStringOwned"/> (the left side), which already calls
    /// <c>.to_string()</c> on every non-<c>BinaryExpr</c> left operand.
    /// </summary>
    private void WriteStrRef(Expr expr, StringBuilder sb)
    {
        if (expr is LiteralExpr { Kind: LiteralKind.String } lit)
        {
            WriteLiteral(lit, sb, null);
            return;
        }

        TypeRef? type = _resolver.Infer(expr, EffectiveScope());
        if (type?.Name != "String")
        {
            // Non-String operand (e.g. Int, Decimal, Bool, enum): stringify it first.
            // &<expr>.to_string() gives a &String that coerces to &str, satisfying String + &str.
            sb.Append('&');
            Write(expr, sb, null);
            sb.Append(".to_string()");
            return;
        }

        sb.Append('&');
        Write(expr, sb, null);
    }

    private void WriteLiteral(LiteralExpr lit, StringBuilder sb, TypeRef? coerceTo)
    {
        switch (lit.Kind)
        {
            case LiteralKind.Int:
                if (coerceTo?.Name == "Decimal")
                {
                    sb.Append("Decimal::from(").Append(lit.Text).Append("i64)");
                }
                else
                {
                    sb.Append(lit.Text);
                }
                break;
            case LiteralKind.Bool:
                sb.Append(lit.Text == "true" ? "true" : "false");
                break;
            case LiteralKind.Decimal:
                sb.Append("crate::koine_runtime::dec(\"").Append(lit.Text).Append("\")");
                break;
            case LiteralKind.String:
                sb.Append('"').Append(EscapeString(lit.Text)).Append('"');
                break;
        }
    }

    /// <summary>Drops one fully-enclosing parenthesis pair from <paramref name="s"/>, if present.</summary>
    internal static string StripOuterParens(string s)
    {
        if (s.Length < 2 || s[0] != '(' || s[^1] != ')')
        {
            return s;
        }

        var depth = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '(')
            {
                depth++;
            }
            else if (s[i] == ')')
            {
                depth--;
                if (depth == 0 && i != s.Length - 1)
                {
                    return s;
                }
            }
        }

        return s[1..^1];
    }

    private TypeRef Decimal() => new("Decimal");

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

    /// <summary>
    /// Resolves a referenced enum member to its emitted Rust variant via the shared per-enum
    /// member→variant map (#323), so a reference renders the SAME disambiguated variant the enum
    /// declaration emits (e.g. the second of <c>EUR</c>/<c>Eur</c> resolves to <c>Eur2</c>, not a second
    /// <c>Eur</c>). The map is keyed by <c>(context, enum name)</c>, so the owning context is resolved
    /// the same way the type name qualifies (<see cref="RustTypeMapper.ResolveOwnerContext"/>) — a bare
    /// reference binds to the current context's sibling, a qualified one to its owner's. This keeps two
    /// same-named enums in different contexts from aliasing onto one variant table (#437). Falls back to
    /// <see cref="RustNaming.Variant"/> for an enum/member the map does not carry, matching the
    /// pre-de-dup behavior.
    /// </summary>
    private string VariantOf(string enumName, string memberName) =>
        _typeMapper.ResolveOwnerContext(enumName) is { } owner
            && _enumVariants.TryGetValue((owner, enumName), out IReadOnlyDictionary<string, string>? byMember)
            && byMember.TryGetValue(memberName, out var variant)
                ? variant
                : RustNaming.Variant(memberName);

    /// <summary>True when an expression is a place (member/local) of a non-Copy type — so a by-value op must clone it.</summary>
    private bool IsNonCopyPlace(Expr expr, TypeRef? type)
    {
        if (type is null || _typeMapper.IsCopy(type))
        {
            return false;
        }

        return expr is IdentifierExpr || expr is MemberAccessExpr;
    }

    /// <summary>True when a type resolves to a <c>quantity</c> value object (mirrors the emitter-side <c>vo.IsQuantity</c> branch).</summary>
    private bool IsQuantityType(TypeRef? type) =>
        type is not null && _index.TryGetDecl(type.Qualifier ?? Context, type.Name, out TypeDecl decl) && decl is ValueObjectDecl { IsQuantity: true };

    private static string RawRegexLiteral(string pattern)
    {
        // A Rust raw string `r"..."` can't contain a `"`; fall back to an escaped regular string.
        if (!pattern.Contains('"'))
        {
            return "r\"" + pattern + "\"";
        }

        return "\"" + pattern.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    private static string EscapeString(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        foreach (var c in s)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    private static string OperatorOf(BinaryOp op) => op switch
    {
        BinaryOp.Or => "||",
        BinaryOp.And => "&&",
        BinaryOp.Eq => "==",
        BinaryOp.Neq => "!=",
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
