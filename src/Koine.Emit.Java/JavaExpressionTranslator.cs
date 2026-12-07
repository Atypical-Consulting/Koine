using System.Text;
using Koine.Compiler.Ast;

namespace Koine.Compiler;

/// <summary>
/// Translates the target-agnostic <see cref="Expr"/> sublanguage into Java 17 expression source — the Java
/// counterpart of <see cref="CSharp.CSharpExpressionTranslator"/> and the Rust/Python/TS translators. Used
/// for invariants, <c>when</c> guards, and derived-member bodies.
/// <para>
/// The Java-specific crux is that <b>reference types carry no operators</b>. C# <c>decimal</c> and Rust
/// <c>Decimal</c> overload <c>+ - * / &lt; &gt; == …</c> directly, but Java's <c>java.math.BigDecimal</c>
/// does not — so this translator is <b>type-aware</b> (it infers each operand's <see cref="TypeRef"/> via a
/// <see cref="TypeResolver"/>) and lowers operators to method calls when an operand is a reference type:
/// </para>
/// <list type="bullet">
///   <item><c>Decimal</c> comparison → <c>a.compareTo(b) &lt;op&gt; 0</c> (equality is <c>== 0</c>/<c>!= 0</c> —
///   value equality, not scale-sensitive <c>BigDecimal.equals</c>). A <c>Decimal</c> against the int literal
///   <c>0</c> compares to <c>BigDecimal.ZERO</c>, other int literals to <c>BigDecimal.valueOf(n)</c>.</item>
///   <item><c>Decimal</c> arithmetic → <c>.add</c>/<c>.subtract</c>/<c>.multiply</c>/<c>.divide</c>; an int
///   operand opposite a Decimal is widened via <c>BigDecimal.valueOf(…)</c>.</item>
///   <item><c>Instant</c> ordering → <c>a.compareTo(b) &lt;op&gt; 0</c>; equality via <c>Objects.equals</c>.</item>
///   <item>Object equality (<c>String</c>, value objects, enums, …) → <c>Objects.equals(a, b)</c> /
///   <c>!Objects.equals(a, b)</c>; a comparison against the <c>null</c> literal stays reference
///   <c>==</c>/<c>!=</c> (correct in Java).</item>
///   <item><c>long</c>/<c>boolean</c> (Koine <c>Int</c>/<c>Bool</c>) → plain Java operators
///   <c>+ - * / &lt; &gt; &lt;= &gt;= == != &amp;&amp; || !</c>; <c>String</c> <c>+</c> stays Java concatenation.</item>
///   <item><c>matches /pat/</c> → a timeout-bounded unanchored find through the runtime helper:
///   <c>koine.runtime.KoineRegex.matches("pat", input)</c>.</item>
/// </list>
/// <para>
/// Member identifiers render per <see cref="NameMode"/>: a bare <c>camelCase</c> name in
/// <see cref="NameMode.Parameter"/> (a record's compact constructor / smart-constructor / invariant context,
/// where the member is still the incoming component parameter), or <c>&lt;receiver&gt;.name</c> in
/// <see cref="NameMode.Property"/> (an entity method / record accessor body). In property mode a component
/// read through its accessor appends <c>()</c> — controlled by <c>membersAsAccessors</c> (records, whose
/// components are private, read via accessors) or, for a stored-field receiver, only for a
/// <em>derived</em> (computed) member. Stdlib types are emitted fully qualified so the emitter needs no
/// import bookkeeping.
/// </para>
/// </summary>
internal sealed class JavaExpressionTranslator
{
    /// <summary>How a member identifier should be rendered.</summary>
    public enum NameMode
    {
        /// <summary>Compact-constructor / invariant context: a member renders as its bare camelCase parameter.</summary>
        Parameter,

        /// <summary>Instance-body context (accessors, entity methods): a member renders as <c>&lt;receiver&gt;.name</c>.</summary>
        Property
    }

    private readonly ModelIndex _index;
    private readonly TypeResolver _resolver;
    private readonly JavaTypeMapper _typeMapper;
    private readonly TypeScope _scope;
    private readonly ISet<string> _memberNames;
    private readonly IReadOnlyDictionary<string, string> _enumMemberToType;
    private readonly ISet<string> _derivedMembers;
    private readonly string _memberReceiver;
    private readonly bool _membersAsAccessors;

    /// <summary>
    /// A derived member's defining expression, plus the enum type it is expected to produce when the
    /// member is enum-typed (<c>null</c> otherwise) — the same hint its accessor's own Property-mode
    /// translation receives (via the emitter's <c>EnumExpected</c>).
    /// </summary>
    private readonly record struct DerivedMember(Expr Body, string? ExpectedEnum);

    // Derived members of the current type (`name: T = <expr over siblings>`), keyed to their defining
    // expression. A derived member has no compact-/defaulting-constructor parameter — only an accessor
    // method, callable only once the record's components are assigned — so a NameMode.Parameter
    // reference to one is inlined here rather than rendered as a bare name that binds to nothing
    // (issue #1763). Empty for a type with no derived members.
    private readonly IReadOnlyDictionary<string, DerivedMember> _derivedBodies;
    private readonly HashSet<string> _inliningDerived = new(StringComparer.Ordinal);

    // Names currently bound by a lambda parameter or a `let` binding — as opposed to a stored member
    // registered as a compact-/defaulting-constructor parameter (`PushLocal`, called externally by
    // JavaEmitter.ValueObjects.cs before translating any invariant/initializer). `_locals` below (and
    // its `IsLocal`) is, by design (#1536), true for BOTH, so it cannot alone tell "a lambda/let
    // genuinely shadows this name" apart from "this is just the record's own compact-constructor
    // parameter" — the distinction the derived-body substitution's capture check needs (issue #1763;
    // mirrors CSharpExpressionTranslator's own `_locals`, which has no member-registration use at all).
    private readonly HashSet<string> _lambdaOrLetLocals = new(StringComparer.Ordinal);

    // Per-name shadow stack: pushing a name that's already bound stacks the new binding on top rather
    // than evicting the outer one, so popping it back off restores whatever was there before (#1497).
    private readonly LocalScopeStack _locals = new();

    // Every Java identifier CURRENTLY declared by an open local — a let binding, a lambda / command /
    // factory parameter — regardless of which Koine name it renders. Distinct from `_locals`, which is
    // keyed by KOINE name and drives identifier RESOLUTION: a local's Java scope begins at its own
    // initializer (JLS §6.4/§6.3), so `let n = (let n = 10 in n) in n + 1` collides even though the
    // inner `n` never shadows the outer one in Koine's own scoping, and a lambda parameter collides with
    // an outer local exactly like a nested `let` does. Reserved the moment an identifier is CHOSEN (before
    // its value/body is translated) and released only once its own scope fully closes (#1536).
    private readonly HashSet<string> _reservedJavaIdentifiers = new(StringComparer.Ordinal);

    private NameMode _mode = NameMode.Parameter;
    private string? _expectedEnum;

    /// <param name="index">The model index, used to classify/resolve type references.</param>
    /// <param name="members">The members of the type being emitted (the identifier scope).</param>
    /// <param name="typeMapper">The Java type mapper (shared with the caller, over the same index).</param>
    /// <param name="context">The bounded context the expression is resolved within (null = global).</param>
    /// <param name="memberReceiver">The receiver members hang off in <see cref="NameMode.Property"/> (default <c>this</c>).</param>
    /// <param name="membersAsAccessors">
    /// When <c>true</c>, every member read in property mode goes through its accessor method
    /// (<c>this.name()</c>) — the record case, where components are private. When <c>false</c>, a stored field
    /// reads directly (<c>this.name</c>) and only a derived (computed) member reads via its accessor — the
    /// entity case.
    /// </param>
    /// <param name="enumMemberToType">
    /// Optional map from an enum member name to its owning enum type, disambiguating a bare reference to a
    /// member shared across enums (defaults to empty).
    /// </param>
    public JavaExpressionTranslator(
        ModelIndex index,
        IReadOnlyList<Member> members,
        JavaTypeMapper typeMapper,
        string? context = null,
        string memberReceiver = "this",
        bool membersAsAccessors = false,
        IReadOnlyDictionary<string, string>? enumMemberToType = null,
        IReadOnlyDictionary<string, Expr>? specBodies = null)
    {
        _specBodies = specBodies ?? EmptySpecs;
        _index = index;
        _resolver = new TypeResolver(index, context);
        _typeMapper = typeMapper;
        _memberReceiver = memberReceiver;
        _membersAsAccessors = membersAsAccessors;
        _scope = TypeScope.FromMembers(members, index);
        _memberNames = new HashSet<string>(members.Select(m => m.Name), StringComparer.Ordinal);
        _enumMemberToType = enumMemberToType ?? EmptyEnumMap;
        // A derived (computed) member emits as an accessor method, not a stored field, so a reference to one
        // in an instance body must render as a call `this.x()`, never a field read `this.x`.
        _derivedMembers = new HashSet<string>(
            members.Where(m => MemberAnalysis.IsDerived(m, _memberNames)).Select(m => m.Name),
            StringComparer.Ordinal);

        // Classified with the SAME MemberAnalysis.IsDerived just used to build `_derivedMembers`, so the
        // translator and the emitted accessor set never disagree about which members are computed
        // (issue #1763).
        Dictionary<string, DerivedMember>? derived = null;
        foreach (Member m in members)
        {
            if (m.Initializer is not null && MemberAnalysis.IsDerived(m, _memberNames))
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

    // Spec bodies referenceable by bare name from inside a spec (R10.1): inlined, parenthesized.
    private readonly IReadOnlyDictionary<string, Expr> _specBodies;
    private readonly HashSet<string> _inliningSpecs = new(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, Expr> EmptySpecs =
        new Dictionary<string, Expr>(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, string> EmptyEnumMap =
        new Dictionary<string, string>(StringComparer.Ordinal);

    private static readonly IReadOnlyDictionary<string, DerivedMember> EmptyDerived =
        new Dictionary<string, DerivedMember>(StringComparer.Ordinal);

    /// <summary>
    /// Registers a local (a lambda / command / factory parameter, or a <c>let</c> binding) for the body
    /// about to be translated, rendering as its Java-cased/escaped identifier (<see cref="JavaNaming.Member"/>)
    /// unless that identifier is already RESERVED by another currently-open local, in which case it
    /// alpha-renames to a fresh <c>&lt;name&gt;$&lt;k&gt;</c> — Java forbids two same-named local
    /// declarations sharing a scope (JLS §6.4), a redeclaration a lambda/command/factory parameter can
    /// trigger exactly as a <c>let</c> binding can (#1536).
    /// </summary>
    public void PushLocal(string name, TypeRef? type = null)
    {
        var rendered = RenderIdentifier(name);
        _reservedJavaIdentifiers.Add(rendered);
        _locals.PushLocal(name, type, rendered);
    }

    /// <summary>Removes a previously-registered local, restoring whatever binding it shadowed and releasing its reserved identifier.</summary>
    public void PopLocal(string name)
    {
        _reservedJavaIdentifiers.Remove(_locals.RenderedNameOf(name));
        _locals.PopLocal(name);
    }

    /// <summary>
    /// The Java identifier a fresh local named <paramref name="name"/> should render as: its plain
    /// Java-cased/escaped spelling (<see cref="JavaNaming.Member"/>), or — when that identifier is already
    /// RESERVED by another currently-open local — the smallest unused <c>&lt;name&gt;$&lt;k&gt;</c> (k ≥ 1).
    /// Checked against every declared MEMBER name too (so a model that happens to declare one literally
    /// named <c>n$1</c> cannot collide with the freshly allocated name either), but never against member
    /// names for the base (unsuffixed) spelling — a local legitimately SHADOWS a same-named member in Java
    /// with no rename needed (#1497); only a live LOCAL forces the rename (#1536).
    /// </summary>
    private string RenderIdentifier(string name)
    {
        var baseName = JavaNaming.Member(name);
        if (!_reservedJavaIdentifiers.Contains(baseName))
        {
            return baseName;
        }

        for (var k = 1; ; k++)
        {
            var candidate = baseName + "$" + k;
            if (!_memberNames.Contains(candidate) && !_reservedJavaIdentifiers.Contains(candidate))
            {
                return candidate;
            }
        }
    }

    /// <summary>The member scope extended with any known local (parameter/binding) types.</summary>
    private TypeScope EffectiveScope()
        => _locals.Overlay(_scope, _index);

    /// <summary>The semantic type an expression infers to in this type's scope (locals included).</summary>
    public TypeRef? InferType(Expr expr) => _resolver.Infer(expr, EffectiveScope());

    /// <summary>The bounded context this translator resolves identifiers within (null = global/legacy mode).</summary>
    public string? Context => _resolver.Context;

    /// <summary>Translates an expression to a Java expression string (no redundant outer parentheses).</summary>
    public string Translate(Expr expr, NameMode mode = NameMode.Parameter, string? expectedEnum = null)
    {
        NameMode prevMode = _mode;
        _mode = mode;
        _expectedEnum = expectedEnum;
        var sb = new StringBuilder();
        WriteTopLevel(expr, sb);
        _expectedEnum = null;
        _mode = prevMode;
        return sb.ToString();
    }

    // ------------------------------------------------------------------------
    // Dispatch
    // ------------------------------------------------------------------------

    /// <summary>Renders an expression in a position that supplies its own delimiters — so a top-level binary omits its outer parentheses.</summary>
    private void WriteTopLevel(Expr expr, StringBuilder sb)
    {
        if (expr is BinaryExpr bin)
        {
            WriteBinaryInner(bin, sb);
            return;
        }

        Write(expr, sb);
    }

    /// <summary>Renders an expression that may be embedded in a larger one — a binary is wrapped in parentheses for safe precedence.</summary>
    private void Write(Expr expr, StringBuilder sb)
    {
        switch (expr)
        {
            case IdentifierExpr id:
                WriteIdentifier(id.Name, sb, null);
                break;
            case LiteralExpr lit:
                WriteLiteral(lit, sb);
                break;
            case BinaryExpr bin:
                sb.Append('(');
                WriteBinaryInner(bin, sb);
                sb.Append(')');
                break;
            case UnaryExpr un:
                WriteUnary(un, sb);
                break;
            case ConditionalExpr cond:
                TypeScope condScope = EffectiveScope();
                TypeRef? thenType = _resolver.Infer(cond.Then, condScope);
                TypeRef? elseType = _resolver.Infer(cond.Else, condScope);
                sb.Append('(');
                WriteTopLevel(cond.Condition, sb);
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
                WriteMatch(m, sb);
                break;
            case GuardExpr g:
                // A bare guard translates to its body; the guard condition is emitted by the invariant emitter.
                Write(g.Body, sb);
                break;
            case LetExpr let:
                WriteLet(let, sb);
                break;
            default:
                sb.Append("/* unsupported expression */ false");
                break;
        }
    }

    /// <summary>
    /// Writes one ternary branch, reconciling it against its SIBLING branch's type so both arms of a Java
    /// <c>?:</c> agree in type — Koine's semantic validator (and <see cref="TypeResolver"/>, #975)
    /// legitimately lets a conditional's two branches differ in numeric type (<c>Int</c>/<c>Decimal</c>)
    /// and/or optionality, widening the conditional's own joined type accordingly, but Java's ternary
    /// operator (unlike Rust's <c>if</c>/<c>else</c>, which this method mirrors) requires both arms to
    /// share a type: an unreconciled pair emits a bare <c>cond ? intBranch : decimalBranch</c> that
    /// <c>javac</c> rejects with "incompatible types" (#1344). A branch is <c>BigDecimal.valueOf(...)</c>
    /// widened when its own inferred type is a non-optional <c>Int</c> (<c>long</c>) while the SIBLING
    /// branch is <c>Decimal</c>, map-widened (<c>.map(java.math.BigDecimal::valueOf)</c>) when its own
    /// inferred type is an OPTIONAL <c>Int</c> while the SIBLING branch is <c>Decimal</c> (the branch's own
    /// rendering is already <c>Optional&lt;Long&gt;</c>-shaped, so a bare <c>BigDecimal.valueOf(...)</c>
    /// wrap around it does not compile; mapping inside the <c>Optional</c> is required instead), and/or
    /// <c>Optional.of(...)</c>-wrapped when its own inferred type is non-optional while the SIBLING branch
    /// is optional. Reconciling per-branch (rather than a single wrap around the whole conditional) is
    /// required because the branches disagree with EACH OTHER, not with an externally supplied target
    /// type — each branch still renders in its own native Java type/optionality unless reconciled here.
    /// Fixed in the emitter (not the semantic validator): a widened or optional-joined conditional is a
    /// legitimate, cross-target-sanctioned pattern (#975) — this is a Java-only rendering gap, not a
    /// modeling error. The <c>NeedsWiden</c>/<c>NeedsOptionalWiden</c> cases are mutually exclusive (they
    /// key off the same branch's own optionality: the former requires it non-optional, the latter requires
    /// it optional). <c>NeedsWiden</c> composes with <c>NeedsSomeWrap</c> as
    /// <c>Optional.of(BigDecimal.valueOf(...))</c> (widen inside, wrap outside) — the value must be a
    /// <c>BigDecimal</c> before it becomes an <c>Optional&lt;BigDecimal&gt;</c>. <c>NeedsOptionalWiden</c>
    /// never composes with <c>NeedsSomeWrap</c>: <c>NeedsSomeWrap</c> also requires the branch itself to be
    /// non-optional, so a branch that is already <c>Optional</c>-shaped (<c>NeedsOptionalWiden</c>) never
    /// needs the extra <c>Optional.of(...)</c> wrap. The DECISION — which of the three dimensions apply —
    /// is the shared, cross-target <see cref="BranchReconciliation.Classify"/> (#1368); only the Java
    /// RENDERING below is local. <paramref name="branchType"/>/<paramref name="siblingType"/> are inferred
    /// once by the caller and passed in rather than re-inferred here — <c>Then</c>/<c>Else</c> would
    /// otherwise each be walked twice per conditional (#1369).
    /// </summary>
    private void WriteReconciledBranch(Expr branch, TypeRef? branchType, TypeRef? siblingType, StringBuilder sb)
    {
        BranchReconciliation needs = BranchReconciliation.Classify(branchType, siblingType);

        if (needs.NeedsSomeWrap)
        {
            sb.Append("java.util.Optional.of(");
        }

        if (needs.NeedsWiden)
        {
            // Reuses the same BigDecimal-position widening WriteBinary already applies to a plain
            // arithmetic/comparison operand, so a literal `0` branch gets its BigDecimal.ZERO shortcut here
            // too, instead of a hand-rolled BigDecimal.valueOf(...) wrap drifting from that convention.
            WriteBigDecimalOperand(branch, branchType, sb);
        }
        else
        {
            Write(branch, sb);
        }

        if (needs.NeedsOptionalWiden)
        {
            sb.Append(".map(java.math.BigDecimal::valueOf)");
        }

        if (needs.NeedsSomeWrap)
        {
            sb.Append(')');
        }
    }

    /// <summary>
    /// Writes a coalesce <c>l ?? r</c>, reconciling a numeric-type mismatch between the two operands
    /// (<c>Int?</c> vs <c>Decimal?</c>) before choosing <c>.or(() -&gt; r)</c> (<c>r</c> itself
    /// <c>Optional</c>-typed, #1520) vs <c>.orElse(r)</c> (bare <c>r</c>). <c>TypeResolver</c> legitimately
    /// widens a coalesce between mismatched numeric operands the same way it does for a conditional's two
    /// branches (#975) — but <c>Optional&lt;T&gt;.or</c>/<c>.orElse</c> is a T-fixed INSTANCE method: the
    /// receiver's own static type (here, <c>co.Left</c>'s) fixes what the argument must be, so unlike
    /// <see cref="WriteReconciledBranch"/>'s two independent branches, only ONE side's widen dimension can
    /// ever legitimately fire per position — unused here on purpose: <see cref="BranchReconciliation.NeedsSomeWrap"/>
    /// never applies to either operand. <c>co.Right</c>'s own optionality is what already picks <c>.or</c>
    /// vs <c>.orElse</c> below, so wrapping it in an extra <c>Optional.of(...)</c> would corrupt the
    /// bare-value <c>.orElse</c> argument.
    /// </summary>
    /// <remarks>
    /// #1944: <c>co.Left</c> is NOT always <c>Optional</c>-typed — Koine's <c>??</c> is legal over any left
    /// operand, and a non-optional left (e.g. a plain <c>Int</c> parameter, rendered as the unboxed
    /// primitive <c>long</c>) has no <c>.or</c>/<c>.orElse</c> method at all. When <c>leftType</c> is
    /// KNOWN non-optional, the <c>?? co.Right</c> fallback is provably dead, so this collapses to the bare
    /// (optionally <c>BigDecimal</c>-widened) left operand instead of calling either method.
    /// <c>InferReconcilableValueType</c> (<c>JavaEmitter.Entities.cs</c>) handles wrapping the result in
    /// <c>Optional.of(...)</c> when the declared target member is itself optional. An unresolved
    /// (<c>null</c>) <c>leftType</c> falls through unchanged to the existing <c>.or</c>/<c>.orElse</c>
    /// logic, the same conservative "treat unknown as possibly optional" default #1935's PHP sibling fix
    /// uses.
    /// </remarks>
    private void WriteCoalesce(CoalesceExpr co, StringBuilder sb)
    {
        TypeRef? leftType = InferType(co.Left);
        TypeRef? rightType = InferType(co.Right);

        if (leftType?.IsOptional == false)
        {
            BranchReconciliation needs = BranchReconciliation.Classify(leftType, rightType);
            if (needs.NeedsWiden)
            {
                WriteBigDecimalOperand(co.Left, leftType, sb);
            }
            else
            {
                Write(co.Left, sb);
            }

            return;
        }

        bool rightIsOptional = rightType?.IsOptional == true;

        WriteAtom(co.Left, sb);
        if (BranchReconciliation.Classify(leftType, rightType).NeedsOptionalWiden)
        {
            sb.Append(".map(java.math.BigDecimal::valueOf)");
        }

        sb.Append(rightIsOptional ? ".or(() -> " : ".orElse(");

        BranchReconciliation rightNeeds = BranchReconciliation.Classify(rightType, leftType);
        if (rightIsOptional)
        {
            WriteTopLevel(co.Right, sb);
            if (rightNeeds.NeedsOptionalWiden)
            {
                sb.Append(".map(java.math.BigDecimal::valueOf)");
            }
        }
        else if (rightNeeds.NeedsWiden)
        {
            WriteBigDecimalOperand(co.Right, rightType, sb);
        }
        else
        {
            WriteTopLevel(co.Right, sb);
        }

        sb.Append(')');
    }

    private void WriteUnary(UnaryExpr un, StringBuilder sb)
    {
        // A Decimal literal lowers to `new java.math.BigDecimal("…")`, a reference type Java has no unary
        // `-` for. Fold the sign into the literal string so `-273.15` emits
        // `new java.math.BigDecimal("-273.15")` rather than the ill-typed `-new java.math.BigDecimal(...)`.
        if (un.Op == UnaryOp.Negate && un.Operand is LiteralExpr { Kind: LiteralKind.Decimal } dlit)
        {
            sb.Append("new java.math.BigDecimal(\"-").Append(EscapeJavaString(dlit.Text)).Append("\")");
            return;
        }

        sb.Append(un.Op.Symbol());
        WriteAtom(un.Operand, sb);
    }

    /// <summary>Writes an operand as an atom: a compound (binary/conditional/coalesce) is parenthesized so it composes safely as a receiver or a unary/argument operand.</summary>
    private void WriteAtom(Expr expr, StringBuilder sb)
    {
        if (expr is IdentifierExpr or LiteralExpr or MemberAccessExpr or CallExpr or MatchExpr)
        {
            Write(expr, sb);
        }
        else
        {
            sb.Append('(');
            WriteTopLevel(expr, sb);
            sb.Append(')');
        }
    }

    // ------------------------------------------------------------------------
    // Binary operators — the type-aware operator-vs-method core
    // ------------------------------------------------------------------------

    /// <summary>Renders a binary expression without its own outer parentheses, choosing operator or method form from the operand types.</summary>
    private void WriteBinaryInner(BinaryExpr bin, StringBuilder sb)
    {
        TypeScope scope = EffectiveScope();
        TypeRef? leftType = _resolver.Infer(bin.Left, scope);
        TypeRef? rightType = _resolver.Infer(bin.Right, scope);

        var isDecimal = leftType?.Name == "Decimal" || rightType?.Name == "Decimal";
        var isInstant = leftType?.Name == "Instant" || rightType?.Name == "Instant";

        // (0) Value-object arithmetic — Java reference types carry no operators, so a `+`/`-`/`*`/`/`
        // involving a value object lowers to its demand-driven method (plus/minus/times/dividedBy), emitted
        // on the value-object record by the value-object slice. Checked first: a `value-object * decimal`
        // (e.g. `lineTotal * 0.9`) must NOT be mistaken for Decimal arithmetic below. Comparisons on a value
        // object still fall through to Objects.equals (case 3).
        if (IsArithmetic(bin.Op) && TryWriteValueObjectArithmetic(bin, leftType, rightType, sb))
        {
            return;
        }

        // (1) Decimal comparison (incl. equality) -> compareTo. Value equality via `compareTo == 0`, not the
        // scale-sensitive BigDecimal.equals.
        if (isDecimal && IsComparison(bin.Op))
        {
            WriteBigDecimalOperand(bin.Left, leftType, sb);
            sb.Append(".compareTo(");
            WriteBigDecimalOperand(bin.Right, rightType, sb);
            sb.Append(") ").Append(ComparisonSymbol(bin.Op)).Append(" 0");
            return;
        }

        // (2) Instant ordering -> compareTo (equality falls through to Objects.equals below).
        if (isInstant && IsOrdering(bin.Op))
        {
            WriteAtom(bin.Left, sb);
            sb.Append(".compareTo(");
            WriteTopLevel(bin.Right, sb);
            sb.Append(") ").Append(ComparisonSymbol(bin.Op)).Append(" 0");
            return;
        }

        // (3) Object equality (String / Instant / value objects / enums …) -> null-safe Objects.equals.
        // A comparison against the `null` literal stays reference ==/!= (case 6), and primitive Int/Bool
        // equality stays a plain operator. Each side's bare-identifier operand is hinted with the OTHER
        // side's own inferred enum type (#1771): `status == Active` — `status` concretely typed
        // `TenantStatus` — must qualify `Active` against `TenantStatus`, never an arbitrary other enum in
        // the model that happens to also declare an `Active` member (R13.2 permits that legally).
        if (IsEquality(bin.Op) && NeedsObjectsEquals(bin, leftType, rightType))
        {
            if (bin.Op == BinaryOp.Neq)
            {
                sb.Append('!');
            }

            sb.Append("java.util.Objects.equals(");
            WriteOperand(bin.Left, EnumTypeName(bin.Right), sb);
            sb.Append(", ");
            WriteOperand(bin.Right, EnumTypeName(bin.Left), sb);
            sb.Append(')');
            return;
        }

        // (4) Decimal arithmetic -> add/subtract/multiply/divide. A bare `BigDecimal.divide(x)` throws
        // ArithmeticException on a non-terminating quotient (e.g. 10/3), so a Decimal `/` passes
        // MathContext.DECIMAL128 — matching the value-object slice's `dividedBy` lowering.
        if (isDecimal && IsArithmetic(bin.Op))
        {
            WriteBigDecimalOperand(bin.Left, leftType, sb);
            sb.Append('.').Append(DecimalMethod(bin.Op)).Append('(');
            WriteBigDecimalOperand(bin.Right, rightType, sb);
            if (bin.Op == BinaryOp.Div)
            {
                sb.Append(", java.math.MathContext.DECIMAL128");
            }

            sb.Append(')');
            return;
        }

        // (5)/(6) Plain Java infix: long/boolean arithmetic & comparison, logical &&/||, String concatenation
        // (Java `+`), and reference ==/!= against the null literal. Redundant inner parens are elided by
        // precedence.
        WriteBinaryChild(bin.Left, bin.Op, rightOperand: false, sb);
        sb.Append(' ').Append(PlainSymbol(bin.Op)).Append(' ');
        WriteBinaryChild(bin.Right, bin.Op, rightOperand: true, sb);
    }

    /// <summary>
    /// Lowers value-object arithmetic to the demand-driven method the value-object slice emits, returning
    /// <c>true</c> when it handled the operator: <c>value-object + value-object</c> → <c>a.plus(b)</c>,
    /// <c>value-object - value-object</c> → <c>a.minus(b)</c>, <c>value-object * scalar</c> /
    /// <c>scalar * value-object</c> → <c>vo.times(scalar)</c>, and <c>value-object / scalar</c> →
    /// <c>vo.dividedBy(scalar)</c>. Returns <c>false</c> (leaving the caller to its primitive/Decimal
    /// lowering) when no operand is a value object, so plain numeric arithmetic is untouched.
    /// </summary>
    private bool TryWriteValueObjectArithmetic(BinaryExpr bin, TypeRef? leftType, TypeRef? rightType, StringBuilder sb)
    {
        var leftVo = IsValueObject(leftType);
        var rightVo = IsValueObject(rightType);
        if (!leftVo && !rightVo)
        {
            return false;
        }

        // Additive `+`/`-`: both operands are the same value object; the method is called on the left.
        if (bin.Op is BinaryOp.Add or BinaryOp.Sub && leftVo)
        {
            WriteAtom(bin.Left, sb);
            sb.Append('.').Append(bin.Op == BinaryOp.Add ? "plus" : "minus").Append('(');
            WriteTopLevel(bin.Right, sb);
            sb.Append(')');
            return true;
        }

        // Scalar `*` (commutative): the value object is the receiver, the scalar the argument.
        if (bin.Op == BinaryOp.Mul && leftVo != rightVo)
        {
            var (voExpr, scalarExpr) = leftVo ? (bin.Left, bin.Right) : (bin.Right, bin.Left);
            WriteAtom(voExpr, sb);
            sb.Append(".times(");
            WriteTopLevel(scalarExpr, sb);
            sb.Append(')');
            return true;
        }

        // Scalar `/`: only `value-object / scalar` (the value object on the left) is a meaningful scale-down.
        if (bin.Op == BinaryOp.Div && leftVo && !rightVo)
        {
            WriteAtom(bin.Left, sb);
            sb.Append(".dividedBy(");
            WriteTopLevel(bin.Right, sb);
            sb.Append(')');
            return true;
        }

        return false;
    }

    /// <summary>True when a type classifies as a Koine value object (so its arithmetic lowers to a method call).</summary>
    private bool IsValueObject(TypeRef? type) =>
        type is not null && _index.Classify(type.Qualifier ?? _resolver.Context, type.Name) == TypeKind.Value;

    /// <summary>
    /// The enum type name an expression resolves to, else <c>null</c> — the sibling-operand hint a bare
    /// enum-member identifier on the OTHER side of a comparison resolves against (mirrors
    /// <c>CSharpExpressionTranslator.EnumTypeName</c>, #1771).
    /// </summary>
    private string? EnumTypeName(Expr expr)
    {
        TypeRef? type = InferType(expr);
        return type is not null && _index.Classify(type.Qualifier ?? _resolver.Context, type.Name) == TypeKind.Enum
            ? type.Name
            : null;
    }

    /// <summary>Writes a binary operand, passing an enum-type hint through to a bare-identifier operand (#1771).</summary>
    private void WriteOperand(Expr expr, string? enumHint, StringBuilder sb)
    {
        if (expr is IdentifierExpr id)
        {
            WriteIdentifier(id.Name, sb, enumHint);
            return;
        }

        WriteTopLevel(expr, sb);
    }

    /// <summary>Renders one operand of a plain-infix binary, dropping the redundant parentheses precedence/associativity does not require.</summary>
    private void WriteBinaryChild(Expr expr, BinaryOp parentOp, bool rightOperand, StringBuilder sb)
    {
        if (expr is BinaryExpr child && !NeedsParens(child.Op, parentOp, rightOperand))
        {
            WriteBinaryInner(child, sb);
            return;
        }

        Write(expr, sb);
    }

    /// <summary>
    /// Writes an operand in a <c>BigDecimal</c> position (a <c>compareTo</c>/arithmetic receiver or argument):
    /// an int literal becomes <c>BigDecimal.ZERO</c> (for <c>0</c>) or <c>BigDecimal.valueOf(n)</c>; a
    /// non-Decimal numeric expression is widened via <c>BigDecimal.valueOf(expr)</c>; an already-Decimal
    /// operand renders as an atom.
    /// </summary>
    private void WriteBigDecimalOperand(Expr expr, TypeRef? type, StringBuilder sb)
    {
        if (expr is LiteralExpr { Kind: LiteralKind.Int } lit)
        {
            // The `L` suffix makes it a Java `long` literal (as WriteLiteral does): without it a literal
            // above Integer.MAX_VALUE (e.g. 5000000000) is parsed as an int -> "integer number too large".
            sb.Append(lit.Text == "0"
                ? "java.math.BigDecimal.ZERO"
                : "java.math.BigDecimal.valueOf(" + lit.Text + "L)");
            return;
        }

        if (type?.Name == "Decimal")
        {
            WriteAtom(expr, sb);
            return;
        }

        // A non-Decimal numeric operand (a Koine `Int` -> long): widen it to BigDecimal.
        sb.Append("java.math.BigDecimal.valueOf(");
        WriteTopLevel(expr, sb);
        sb.Append(')');
    }

    /// <summary>True when an equality (<c>==</c>/<c>!=</c>) must lower to <c>Objects.equals</c>: a reference-typed operand and neither side the <c>null</c> literal.</summary>
    private bool NeedsObjectsEquals(BinaryExpr bin, TypeRef? leftType, TypeRef? rightType)
    {
        if (IsNullLiteral(bin.Left) || IsNullLiteral(bin.Right))
        {
            return false;
        }

        return IsReferenceType(leftType) || IsReferenceType(rightType);
    }

    // ------------------------------------------------------------------------
    // Identifiers, members, calls, literals, matches, let
    // ------------------------------------------------------------------------

    private void WriteIdentifier(string name, StringBuilder sb, string? enumHint)
    {
        // (1) A local (lambda / command / factory parameter, or a `let` binding): its RENDERED identifier
        // — ordinarily the plain camelCase name, but a `let` binding that collided with an already-live
        // local alpha-renames to a fresh one (#1536), and every reference inside its scope must spell
        // that same renamed identifier.
        if (_locals.IsLocal(name))
        {
            sb.Append(_locals.RenderedNameOf(name));
            return;
        }

        // (2) A nullary value builtin such as `now` (unless shadowed by a real member).
        if (name == "now" && BuiltinOps.IsNullaryValueOp(name) && !_memberNames.Contains(name))
        {
            sb.Append("java.time.Instant.now()");
            return;
        }

        // (3) An enum member reference -> EnumType.MEMBER. Owners are scoped to what's visible from
        // this translator's own context (#1739, ported here by #1793) so an enum only reachable
        // through an unrelated context can't win the last-write-wins fallback. This narrows the
        // FALLBACK only: #1771's sibling-operand `enumHint` is still consulted first and still wins
        // whenever it resolves.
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
                // Package-qualified through the type mapper when the owner is a FOREIGN context (#1799):
                // the flat per-context package layout gives `koine.generated.<owner>.Enum`, and a bare
                // `Enum` in another package resolves to nothing. Same policy — and therefore the same
                // spelling — as the declared type of the member being compared.
                sb.Append(_typeMapper.QualifyTypeName(enumType)).Append('.').Append(JavaNaming.EscapeIdentifier(name));
                return;
            }
        }

        // (4) A member of the enclosing type: `<receiver>.name` in a body (a stored field reads directly, a
        // derived member — or any member when `membersAsAccessors` — reads via its accessor), bare `name` in
        // a compact constructor / invariant.
        if (_memberNames.Contains(name))
        {
            if (_mode == NameMode.Property)
            {
                sb.Append(_memberReceiver).Append('.').Append(JavaNaming.Member(name));
                if (_membersAsAccessors || _derivedMembers.Contains(name))
                {
                    sb.Append("()");
                }
            }
            else if (!TryWriteDerivedBody(name, sb))
            {
                // A stored field IS the compact-/defaulting-constructor parameter of the same name; a
                // derived member is not a parameter at all, so its derivation is substituted instead
                // (issue #1763) — this branch is only reached when that substitution declines.
                sb.Append(JavaNaming.Member(name));
            }

            return;
        }

        // (5) A bare enum *type* reference (the qualifier of `OrderStatus.Draft`). Context-first (R13.2):
        // a same-named enum in another context must not shadow this one's own declaration (#1621).
        if (_index.Classify(_resolver.Context, name) == TypeKind.Enum)
        {
            sb.Append(_typeMapper.QualifyTypeName(name));
            return;
        }

        // (5b) A spec reference (R10.1): inline its body, recursively. Cycle detection at validation time
        // guarantees this terminates.
        if (_specBodies.TryGetValue(name, out Expr? specBody) && _inliningSpecs.Add(name))
        {
            sb.Append('(');
            Write(specBody, sb);
            sb.Append(')');
            _inliningSpecs.Remove(name);
            return;
        }

        // (6) Unknown identifier (includes the `null` literal): emit as written.
        sb.Append(name);
    }

    /// <summary>
    /// Substitutes a <b>derived</b> member's defining expression at its reference site, parenthesized
    /// and translated in the current (parameter) scope, returning <c>false</c> when <paramref name="name"/>
    /// is not derived.
    /// <para>
    /// Issue #1763 (the Java counterpart of #1756/PR #1760). A value object's <c>invariant</c> guards are
    /// emitted at the TOP of the record's compact constructor, before the (implicit) component
    /// assignments — deliberately, so an invalid instance is never even partially constructed — and
    /// every member reference in them renders as the bare compact-constructor parameter of the same
    /// name. That is exact for a <em>stored</em> component, which IS a parameter, but a derived member
    /// has neither a parameter nor an assigned accessor to call at that point: the guard used to emit a
    /// bare name that bound to nothing (<c>cannot find symbol</c>). Inlining the derivation over the
    /// parameters keeps the validate-before-assign ordering and evaluates exactly what the accessor will
    /// later return.
    /// </para>
    /// <para>
    /// Substitution recurses (a derived member may be defined over another one) and is bounded by a
    /// visited set. The set is scoped to the path currently being expanded — released in the
    /// <c>finally</c> — so a diamond (one guard reaching a derivation along two paths) substitutes on
    /// both, and only genuine re-entry, i.e. a <em>cyclic</em> derivation, hits the bail-out. A cycle is
    /// not rejected upstream today (the only cycle validator is <c>KOI1003</c>, for specs), so that
    /// bail-out degrades to the pre-#1763 bare name and its loud compile error rather than recursing
    /// forever — a failure on a model that is already broken (it also emits mutually-recursive accessor
    /// methods). Tracked separately; this method's job here is only to not hang.
    /// </para>
    /// <para>
    /// Substitution is also refused where the reference site would <b>capture</b> the derivation's free
    /// names. A lambda/<c>let</c> binding and a member render into one Java identifier space —
    /// <c>lines.all(rate -&gt; rate &lt; total)</c> emits a lambda parameter literally named <c>rate</c>,
    /// which shadows the constructor parameter of the same name — so splicing <c>total = rate * 2</c> in
    /// there would read the ELEMENT and silently admit an instance violating the very invariant that let
    /// it through. Bailing out leaves the pre-#1763 bare name and its loud compile error instead of
    /// trading a build break for an unsound aggregate. Only an ACTUAL collision refuses; a binding that
    /// shadows nothing the body needs (<c>lines.all(x -&gt; x &lt; total)</c>) still substitutes.
    /// </para>
    /// </summary>
    private bool TryWriteDerivedBody(string name, StringBuilder sb)
    {
        if (!_derivedBodies.TryGetValue(name, out DerivedMember member) || !_inliningDerived.Add(name))
        {
            return false;
        }

        if (_lambdaOrLetLocals.Count > 0 && WouldBeCaptured(member.Body, new HashSet<string>(StringComparer.Ordinal)))
        {
            _inliningDerived.Remove(name);
            return false;
        }

        // A derived member of enum type expects its own enum, exactly as its accessor body does, so a
        // bare shared enum member qualifies correctly once substituted.
        var outerExpectedEnum = _expectedEnum;
        _expectedEnum = member.ExpectedEnum;

        try
        {
            sb.Append('(');
            Write(member.Body, sb);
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
    /// Whether any name reachable from <paramref name="body"/> — following references to further derived
    /// members — is currently bound by a lambda/<c>let</c> local, i.e. whether splicing the body here
    /// would rebind it. Deliberately conservative: a name bound by the body's OWN lambda/<c>let</c> also
    /// counts, which can only refuse a substitution that would have been safe, never allow one that isn't.
    /// </summary>
    private bool WouldBeCaptured(Expr body, HashSet<string> visited)
    {
        foreach (var referenced in MemberAnalysis.ReferencedIdentifiers(body))
        {
            if (_lambdaOrLetLocals.Contains(referenced))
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
        // Qualified enum-member access: `OrderStatus.Cancelled` -> `OrderStatus.CANCELLED`. Context-first
        // (R13.2): a same-named enum in another context must not shadow this one's own declaration (#1621).
        if (ma.Target is IdentifierExpr qualifier && !_memberNames.Contains(qualifier.Name)
            && !_locals.IsLocal(qualifier.Name) && _index.Classify(_resolver.Context, qualifier.Name) == TypeKind.Enum)
        {
            // Package-qualified through the type mapper when the owner is a FOREIGN context (#1799/#1802):
            // the flat per-context package layout gives `koine.generated.<owner>.Enum`, and a bare
            // `Enum` in another package resolves to nothing. Same policy — and therefore the same
            // spelling — as the bare-member branch's qualification of the same enum.
            sb.Append(_typeMapper.QualifyTypeName(qualifier.Name)).Append('.').Append(JavaNaming.EscapeIdentifier(ma.MemberName));
            return;
        }

        TypeRef? targetType = _resolver.Infer(ma.Target, EffectiveScope());
        var target = new StringBuilder();
        WriteAtom(ma.Target, target);
        var t = target.ToString();

        // A user type that declares a member named after a built-in member-op (count/length/trim/…) shadows
        // the op shortcut — read it through its accessor instead of dispatching by name only. Without this a
        // domain field named e.g. `count` would emit `.size()`, a method the emitted record/class lacks
        // (mirrors the C# #605/#672 guard).
        if (targetType is not null
            && _index.TryGetMemberType(targetType.Qualifier ?? _resolver.Context, targetType.Name, ma.MemberName, out _))
        {
            sb.Append(t).Append('.').Append(JavaNaming.Member(ma.MemberName)).Append("()");
            return;
        }

        switch (ma.MemberName)
        {
            case "isEmpty":
                sb.Append(t).Append(".isEmpty()");
                return;
            case "isNotEmpty":
                sb.Append('!').Append(t).Append(".isEmpty()");
                return;
            case "count":
                // Collection size; cast to long so it composes with Koine `Int` arithmetic.
                sb.Append("(long) ").Append(t).Append(".size()");
                return;
            case "length":
                // String length; cast to long for the same reason.
                sb.Append("(long) ").Append(t).Append(".length()");
                return;
            case "trim":
                sb.Append(t).Append(".strip()");
                return;
            case "lower":
                sb.Append(t).Append(".toLowerCase(java.util.Locale.ROOT)");
                return;
            case "upper":
                sb.Append(t).Append(".toUpperCase(java.util.Locale.ROOT)");
                return;
            case "isBlank":
                sb.Append(t).Append(".isBlank()");
                return;
            case "isPresent":
                sb.Append(t).Append(".isPresent()");
                return;
            case "isNone":
            case "isAbsent":
                sb.Append(t).Append(".isEmpty()");
                return;
            default:
                // A field/derived-member access on another value: call its accessor.
                if (targetType is not null
                    && _index.Classify(targetType.Qualifier ?? _resolver.Context, targetType.Name) is TypeKind.Value or TypeKind.Entity)
                {
                    sb.Append(t).Append('.').Append(JavaNaming.Member(ma.MemberName)).Append("()");
                    return;
                }

                sb.Append(t).Append('.').Append(JavaNaming.Member(ma.MemberName)).Append("()");
                return;
        }
    }

    private void WriteCall(CallExpr call, StringBuilder sb)
    {
        var target = new StringBuilder();
        WriteAtom(call.Target, target);
        var t = target.ToString();

        switch (call.Method)
        {
            case "startsWith":
                sb.Append(t).Append(".startsWith(");
                WriteTopLevel(call.Args[0], sb);
                sb.Append(')');
                return;
            case "endsWith":
                sb.Append(t).Append(".endsWith(");
                WriteTopLevel(call.Args[0], sb);
                sb.Append(')');
                return;
            case "contains":
                sb.Append(t).Append(".contains(");
                WriteTopLevel(call.Args[0], sb);
                sb.Append(')');
                return;
            case "all":
                sb.Append(t).Append(".stream().allMatch(");
                WriteLambdaHeaderAndBody(call, sb);
                sb.Append(')');
                return;
            case "any":
                sb.Append(t).Append(".stream().anyMatch(");
                WriteLambdaHeaderAndBody(call, sb);
                sb.Append(')');
                return;
            case "none":
                sb.Append(t).Append(".stream().noneMatch(");
                WriteLambdaHeaderAndBody(call, sb);
                sb.Append(')');
                return;
            case "sum":
                WriteSum(call, t, sb);
                return;
            case "min":
                WriteMinMax(call, t, sb, isMin: true);
                return;
            case "max":
                WriteMinMax(call, t, sb, isMin: false);
                return;
            case "distinctBy":
                // True when every projected key is distinct. Parenthesized: the bare `==` must not
                // mis-group under an enclosing `!` or other operator.
                sb.Append('(').Append(t).Append(".stream().map(");
                WriteLambdaHeaderAndBody(call, sb);
                sb.Append(").distinct().count() == ").Append(t).Append(".size())");
                return;
            default:
                // A spec call (#2183): `o.isLarge()` invokes a declared spec on a subject of the spec's
                // target type, which emits as `<Ctx>Specifications.isLarge(subject)`.
                if (call.Args.Count == 0
                    && _resolver.Infer(call.Target, EffectiveScope()) is { } receiverType
                    && _index.TryGetSpec(receiverType.Name, call.Method, out SpecDecl spec))
                {
                    var qualified = _typeMapper.QualifyTypeName(receiverType);
                    var dot = qualified.LastIndexOf('.');
                    var specCtx = _resolver.Context ?? "";
                    if (_resolver.Context is not null
                        && _index.ResolveOwner(receiverType.Name, receiverType.Qualifier, _resolver.Context).Owner is { Length: > 0 } owner)
                    {
                        specCtx = owner;
                    }

                    sb.Append(dot < 0 ? "" : qualified[..(dot + 1)])
                      .Append(JavaNaming.Type(specCtx)).Append("Specifications.")
                      .Append(JavaEmitter.SpecPredicateName(spec.Name))
                      .Append('(').Append(t).Append(')');
                    return;
                }

                // Every call op BuiltinOps admits is handled above; fail loudly rather than emit a
                // silently-wrong `false` for a gap (#2184).
                throw new NotSupportedException($"Java emitter has no lowering for call '{call.Method}'.");
        }
    }

    /// <summary>
    /// Renders a <c>sum</c> fold as a stream reduction — a value-object selector reduces with the value
    /// object's <c>plus</c> method (throwing on an empty collection, the seedless-fold contract), a Decimal
    /// selector reduces with <c>BigDecimal::add</c>, and a numeric selector maps to <c>long</c> and sums.
    /// </summary>
    private void WriteSum(CallExpr call, string target, StringBuilder sb)
    {
        TypeRef? selector = InferSelectorType(call);
        if (selector is not null && _index.Classify(selector.Qualifier ?? _resolver.Context, selector.Name) == TypeKind.Value)
        {
            // Value objects have no additive operator in Java; fold with the demand-generated `plus` method
            // (emitted on the record by the value-object slice). A seedless reduce yields Optional, so an
            // empty collection throws — matching the C#/Rust/TS `sum` semantics.
            var voType = _typeMapper.Map(new TypeRef(selector.Name, Qualifier: selector.Qualifier));
            sb.Append(target).Append(".stream().map(");
            WriteLambdaHeaderAndBody(call, sb);
            sb.Append(").reduce(").Append(voType).Append("::plus).orElseThrow(() -> ")
              .Append("new koine.runtime.DomainException(\"cannot sum an empty collection\"))");
            return;
        }

        if (selector?.Name == "Decimal")
        {
            sb.Append(target).Append(".stream().map(");
            WriteLambdaHeaderAndBody(call, sb);
            sb.Append(").reduce(java.math.BigDecimal.ZERO, java.math.BigDecimal::add)");
            return;
        }

        sb.Append(target).Append(".stream().mapToLong(");
        WriteLambdaHeaderAndBody(call, sb);
        sb.Append(").sum()");
    }

    /// <summary>Renders a <c>min</c>/<c>max</c> fold as a stream reduction over the projected comparable values, throwing a domain error on an empty collection.</summary>
    private void WriteMinMax(CallExpr call, string target, StringBuilder sb, bool isMin)
    {
        var op = isMin ? "min" : "max";
        sb.Append(target).Append(".stream().map(");
        WriteLambdaHeaderAndBody(call, sb);
        sb.Append(").").Append(op).Append("(java.util.Comparator.naturalOrder())")
          .Append(".orElseThrow(() -> new koine.runtime.DomainException(\"cannot take ")
          .Append(op).Append(" of an empty collection\"))");
    }

    /// <summary>
    /// Writes a full collection-op lambda <c>&lt;param&gt; -&gt; &lt;body&gt;</c>, pushing the parameter as
    /// a local (the receiver's element type) FIRST so the header spelling and every body reference agree —
    /// the parameter is a local exactly like a <c>let</c> binding, and can just as easily collide with an
    /// already-open outer local, forcing the very same alpha-rename (#1536). Writing the header from
    /// <c>PushLocal</c>'s OWN rendered spelling (rather than a separately-computed one) is what keeps the
    /// two in lock-step.
    /// </summary>
    private void WriteLambdaHeaderAndBody(CallExpr call, StringBuilder sb)
    {
        if (call.Args is not [LambdaExpr lambda])
        {
            sb.Append("x -> false");
            return;
        }

        // Unconditional push/pop: the shadow stack restores whatever the parameter shadowed — presence
        // AND type — so the old manual `wasPresent`/`hadType` save-and-restore is unnecessary. (It also
        // had a hole: a name bound with NO known type hit neither restore branch, so the parameter's
        // element type leaked into the outer binding — #1497.)
        TypeRef? element = TypeResolver.ElementOf(_resolver.Infer(call.Target, EffectiveScope()));
        PushLocal(lambda.Parameter, element);
        _lambdaOrLetLocals.Add(lambda.Parameter);

        sb.Append(_locals.RenderedNameOf(lambda.Parameter)).Append(" -> ");
        WriteTopLevel(lambda.Body, sb);

        PopLocal(lambda.Parameter);
        _lambdaOrLetLocals.Remove(lambda.Parameter);
    }

    /// <summary>The inferred type a collection call's lambda selector produces (for choosing the sum fold shape).</summary>
    private TypeRef? InferSelectorType(CallExpr call)
    {
        TypeScope scope = EffectiveScope();
        TypeRef? element = TypeResolver.ElementOf(_resolver.Infer(call.Target, scope));
        if (element is not null && call.Args is [LambdaExpr lambda])
        {
            return _resolver.Infer(lambda.Body, scope.WithRef(lambda.Parameter, element, _index));
        }

        return null;
    }

    private void WriteMatch(MatchExpr m, StringBuilder sb)
    {
        // Unanchored find, matching the Rust `regex_is_match` / C# `Regex.IsMatch` semantics, through the
        // runtime's timeout-bounded, pattern-caching `KoineRegex.matches` (ReDoS bound, #2177).
        sb.Append(JavaRuntime.RegexReference).Append("(\"").Append(EscapeJavaString(m.Pattern)).Append("\", ");
        WriteTopLevel(m.Target, sb);
        sb.Append(')');
    }

    /// <summary>
    /// Lowers <c>let x = e (, y = e)* in body</c> to an immediately-invoked <c>Supplier</c> with <c>var</c>
    /// locals — Java has no expression-<c>let</c>, so a private-local block behind a supplier preserves
    /// evaluation order and scoping.
    /// </summary>
    private void WriteLet(LetExpr let, StringBuilder sb)
    {
        TypeScope scope = EffectiveScope();
        foreach (LetBinding b in let.Bindings)
        {
            scope = scope.WithRef(b.Name, _resolver.Infer(b.Value, scope) ?? new TypeRef("String"), _index);
        }

        TypeRef? bodyType = _resolver.Infer(let.Body, scope);
        var ret = BoxedTypeName(bodyType);

        sb.Append("((java.util.function.Supplier<").Append(ret).Append(">)(() -> { ");

        var pushed = new List<string>();
        foreach (LetBinding b in let.Bindings)
        {
            // Reserve the binding's identifier BEFORE translating its own value: a local's Java scope
            // begins at its own initializer (JLS §6.3), so `let n = (let n = 10 in n) in ...` collides
            // even though the inner `n` never shadows the outer one in Koine's own scoping (#1536). Only
            // pushed to `_locals` (name RESOLUTION) AFTER the value is translated, so `let n = n + 1 in
            // …` still resolves the value's `n` to whatever this binding itself shadows, not to itself.
            var rendered = RenderIdentifier(b.Name);
            _reservedJavaIdentifiers.Add(rendered);
            sb.Append("var ").Append(rendered).Append(" = ");
            WriteTopLevel(b.Value, sb);
            sb.Append("; ");
            _locals.PushLocal(b.Name, _resolver.Infer(b.Value, EffectiveScope()), rendered);
            _lambdaOrLetLocals.Add(b.Name);
            pushed.Add(b.Name);
        }

        sb.Append("return ");
        WriteTopLevel(let.Body, sb);
        sb.Append("; })).get()");

        for (var i = pushed.Count - 1; i >= 0; i--)
        {
            PopLocal(pushed[i]);
            _lambdaOrLetLocals.Remove(pushed[i]);
        }
    }

    /// <summary>The boxed Java type name for a generic (<c>Supplier&lt;T&gt;</c>) position — a primitive is boxed to its reference form.</summary>
    private string BoxedTypeName(TypeRef? type) => type?.Name switch
    {
        null => "Object",
        "Int" => "Long",
        "Bool" => "Boolean",
        _ => _typeMapper.Map(type),
    };

    private static void WriteLiteral(LiteralExpr lit, StringBuilder sb)
    {
        switch (lit.Kind)
        {
            case LiteralKind.Int:
                // A Java `long` literal so it composes with the `long` Koine `Int` maps to.
                sb.Append(lit.Text).Append('L');
                break;
            case LiteralKind.Bool:
                sb.Append(lit.Text == "true" ? "true" : "false");
                break;
            case LiteralKind.Decimal:
                sb.Append("new java.math.BigDecimal(\"").Append(lit.Text).Append("\")");
                break;
            case LiteralKind.String:
                sb.Append('"').Append(EscapeJavaString(lit.Text)).Append('"');
                break;
        }
    }

    // ------------------------------------------------------------------------
    // Operator classification & symbols
    // ------------------------------------------------------------------------

    private static bool IsEquality(BinaryOp op) => op is BinaryOp.Eq or BinaryOp.Neq;

    private static bool IsOrdering(BinaryOp op) => op is BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge;

    private static bool IsComparison(BinaryOp op) => IsEquality(op) || IsOrdering(op);

    private static bool IsArithmetic(BinaryOp op) => op is BinaryOp.Add or BinaryOp.Sub or BinaryOp.Mul or BinaryOp.Div;

    private static bool IsNullLiteral(Expr expr) => expr is IdentifierExpr { Name: "null" };

    /// <summary>
    /// True when a type is a Java reference type for equality purposes — anything but the unboxed
    /// <c>long</c>/<c>boolean</c> primitives. An optional (<c>Int?</c>/<c>Bool?</c>) maps to
    /// <c>Optional&lt;Long&gt;</c>/<c>Optional&lt;Boolean&gt;</c>, a reference type, so it must route
    /// <c>==</c>/<c>!=</c> through <c>Objects.equals</c> rather than a raw primitive <c>==</c>.
    /// </summary>
    private static bool IsReferenceType(TypeRef? type) =>
        type is not null && (type.IsOptional || type.Name is not ("Int" or "Bool"));

    /// <summary>The Java infix symbol closing a <c>compareTo</c> comparison (<c>… &lt;sym&gt; 0</c>) or a plain primitive comparison.</summary>
    private static string ComparisonSymbol(BinaryOp op) => op switch
    {
        BinaryOp.Eq => "==",
        BinaryOp.Neq => "!=",
        BinaryOp.Lt => "<",
        BinaryOp.Le => "<=",
        BinaryOp.Gt => ">",
        BinaryOp.Ge => ">=",
        _ => "?"
    };

    /// <summary>The <c>BigDecimal</c> method for a Decimal arithmetic operator.</summary>
    private static string DecimalMethod(BinaryOp op) => op switch
    {
        BinaryOp.Add => "add",
        BinaryOp.Sub => "subtract",
        BinaryOp.Mul => "multiply",
        BinaryOp.Div => "divide",
        _ => "add"
    };

    /// <summary>The plain Java infix symbol for an operator emitted directly (primitives, logical, String concat, null equality).</summary>
    private static string PlainSymbol(BinaryOp op) => op switch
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

    /// <summary>True when a nested plain-infix binary <paramref name="childOp"/> must be parenthesized inside a parent <paramref name="parentOp"/> (Java precedence/associativity).</summary>
    private static bool NeedsParens(BinaryOp childOp, BinaryOp parentOp, bool rightOperand)
    {
        var childPrec = Precedence(childOp);
        var parentPrec = Precedence(parentOp);
        if (childPrec < parentPrec)
        {
            return true;
        }

        // Equal precedence: these operators are left-associative, so only the right operand keeps its parens.
        return childPrec == parentPrec && rightOperand;
    }

    /// <summary>Java binary-operator precedence tiers (higher binds tighter), for redundant-paren elision.</summary>
    private static int Precedence(BinaryOp op) => op switch
    {
        BinaryOp.Or => 1,
        BinaryOp.And => 2,
        BinaryOp.Eq or BinaryOp.Neq => 3,
        BinaryOp.Lt or BinaryOp.Le or BinaryOp.Gt or BinaryOp.Ge => 4,
        BinaryOp.Add or BinaryOp.Sub => 5,
        BinaryOp.Mul or BinaryOp.Div => 6,
        _ => 0
    };

    /// <summary>Escapes a raw string (a literal body or a regex pattern) for a Java double-quoted string literal.</summary>
    private static string EscapeJavaString(string s)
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
}
