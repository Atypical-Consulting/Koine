using System.Text;
using Koine.Compiler.Ast;

namespace Koine.Compiler;

/// <summary>
/// The value-object slice of <see cref="RustEmitter"/>. A Koine <c>value</c> emits as a struct with
/// private fields and a smart constructor <c>new(...) -&gt; Result&lt;Self, DomainError&gt;</c> that
/// runs the invariants before constructing; stored fields are exposed through accessors (by value for
/// <c>Copy</c> types, by <c>&amp;str</c>/<c>&amp;T</c> otherwise), constant-default members are set
/// inside <c>new</c>, and derived (computed) members become get-only methods. Demand-driven operators
/// (scalar <c>Mul</c>/<c>Div</c>, additive <c>Add</c>/subtractive <c>Sub</c>) are emitted only where the
/// model actually uses them (mirroring the C#/Python emitters) and build their result through that same
/// smart constructor, so a declared <c>invariant</c> holds for an operator's result too (#1270).
/// A <c>quantity</c> additionally gets unit-checked
/// <c>add</c>/<c>sub</c> (returning <c>Result</c>) and a scalar <c>scale</c>.
/// </summary>
public sealed partial class RustEmitter
{
    private void EmitValueObject(StringBuilder sb, RustEmitContext emit, ValueObjectDecl vo, string context, bool isAdoptedIdentity = false)
    {
        var name = RustNaming.ToPascalCase(vo.Name);
        var memberNames = new HashSet<string>(vo.Members.Select(m => m.Name), StringComparer.Ordinal);

        var stored = vo.Members.Where(m => !MemberAnalysis.IsDerived(m, memberNames)).ToList();
        var derived = vo.Members.Where(m => MemberAnalysis.IsDerived(m, memberNames)).ToList();
        var required = stored.Where(m => !HasConstantDefault(m)).ToList();

        // Every constant-defaulted member becomes a trailing `Option<T>` constructor parameter, unwrapped
        // to its default — matching the entity emitter's "optional trailing parameter" shape for the same
        // construct (#1380 for non-optional-declared members, #1463 for already-`T?`-declared ones). An
        // already-optional-declared member is additionally re-wrapped in `Some(...)` after unwrapping.
        var defaultedParams = stored.Where(HasConstantDefault).ToList();

        var typeMapper = new RustTypeMapper(emit.Index, context, _options);
        var translator = new RustExpressionTranslator(emit.Index, vo.Members, emit.EnumMemberToType, emit.EnumVariants, typeMapper, context)
        {
            SpecBodies = SpecBodiesFor(vo.Name, emit.Index),
        };

        // The struct. An identity type — synthesized OR, per #1848, a declared `value` ADOPTED as
        // one via `identified by` — additionally derives `Hash`: an entity's id is used as a
        // map/set key (repositories, etc.) exactly like a synthesized identity newtype already is.
        WriteDoc(sb, vo.Doc, string.Empty);
        WriteDeprecated(sb, vo.Deprecated, string.Empty);
        sb.Append(isAdoptedIdentity
            ? "#[derive(Debug, Clone, PartialEq, Eq, Hash)]\n"
            : "#[derive(Debug, Clone, PartialEq, Eq)]\n");
        sb.Append("pub struct ").Append(name).Append(" {\n");
        foreach (Member m in stored)
        {
            WriteDoc(sb, m.Doc, Indent);
            sb.Append(Indent).Append(RustNaming.Field(m.Name)).Append(": ").Append(typeMapper.Map(m.Type)).Append(",\n");
        }
        sb.Append("}\n\n");

        // impl: smart constructor + accessors + derived methods.
        sb.Append("impl ").Append(name).Append(" {\n");
        WriteSmartConstructor(sb, emit, name, vo, required, defaultedParams, stored, translator, typeMapper);

        foreach (Member m in stored)
        {
            sb.Append('\n');
            WriteAccessor(sb, m, typeMapper);
        }

        foreach (Member m in derived)
        {
            sb.Append('\n');
            WriteDerived(sb, m, translator, typeMapper);
        }

        sb.Append("}\n");

        // Demand-driven / quantity operators. This value object's full operator demand, resolved once
        // from the analyzer's single-pass model (#1126): scalar multiply/divide factors, the `sum`-fold
        // `IsSummable` flag, the plain binary `+`/`-` ops, and the precomputed `NeedsAdd` union. `null` =
        // this VO needs no generated arithmetic (absent from the unified map, exactly as it was absent
        // from all four separate maps before). Read null-safely below, mirroring CSharpEmitter/PhpEmitter.
        var needs = emit.OperatorNeeds.GetValueOrDefault(vo.Name);

        if (vo.IsQuantity)
        {
            WriteQuantityOps(sb, name, required, defaultedParams, stored, typeMapper);
        }

        // A quantity's scalar Mul/Div (`base * 2`, `fee / 2`) has no unit to check — unlike its Add/Sub,
        // which route through the unit-checked inherent methods `WriteQuantityOps` emits above — so a
        // quantity shares the exact same demand-driven `impl std::ops::Mul`/`Div` a plain VO gets below
        // (#1084, sibling of #1068's Add/Sub fix). Before #1084, `RustExpressionTranslator.WriteBinary`
        // still lowered a quantity's `* scalar`/`/ scalar` to the native operator with no backing impl —
        // a real `cargo check` E0369.
        IReadOnlySet<string>? scalars = needs?.MultiplyFactors;
        if (scalars is { Count: > 0 } && stored.Any(IsNumericField))
        {
            WriteScalarOp(sb, name, required, defaultedParams, scalars, "*");
        }
        // `Div` is the division dual of `Mul` (#879, follow-up to the C# emitter's #832):
        // demand-generated only where the model actually divides this value object by a scalar
        // (fee / 2), never emitted unconditionally.
        IReadOnlySet<string>? divScalars = needs?.DivideFactors;
        if (divScalars is { Count: > 0 } && stored.Any(IsNumericField))
        {
            WriteScalarOp(sb, name, required, defaultedParams, divScalars, "/");
        }

        if (!vo.IsQuantity)
        {
            // `Add` is demand-generated when the VO is folded with `sum` OR appears in a plain
            // `base + base` (#887) — the analyzer precombines both into `NeedsAdd`; `Sub` is
            // demand-generated for a plain `base - base` (#887 — never generated for plain VOs before).
            // The call-site lowering in RustExpressionTranslator already emits the native `+`/`-`, i.e.
            // `std::ops::Add`/`std::ops::Sub`; this writes the impls. A quantity never reaches here — its
            // Add/Sub are the unit-checked inherent methods `WriteQuantityOps` already emitted above.
            bool needsAdd = needs?.NeedsAdd ?? false;
            bool needsSub = needs?.BinaryOps.Contains(BinaryOp.Sub) ?? false;
            if (needsAdd)
            {
                WriteAdditiveOp(sb, name, required, defaultedParams, "+");
            }
            if (needsSub)
            {
                WriteAdditiveOp(sb, name, required, defaultedParams, "-");
            }
        }
    }

    private void WriteSmartConstructor(
        StringBuilder sb, RustEmitContext emit, string name, ValueObjectDecl vo,
        IReadOnlyList<Member> required, IReadOnlyList<Member> defaultedParams, IReadOnlyList<Member> stored,
        RustExpressionTranslator translator, RustTypeMapper typeMapper)
    {
        var ctorParams = required.Select(m => RustNaming.Field(m.Name) + ": " + typeMapper.Map(m.Type)).ToList();
        ctorParams.AddRange(defaultedParams.Select(m => RustNaming.Field(m.Name) + ": " + typeMapper.Map(m.Type with { IsOptional = true })));
        sb.Append(Indent).Append("/// Creates a validated `").Append(name).Append("`, running its invariants.\n");
        sb.Append(Indent).Append("pub fn new(").Append(string.Join(", ", ctorParams)).Append(") -> Result<Self, DomainError> {\n");

        // A defaulted member unwraps its `Option<T>` parameter to the declared default (so invariants can
        // see the resolved, bare value before the checks — and so does `isPresent`/`isNone`, see
        // RustExpressionTranslator's constant-defaulted short-circuit, #1472). The default's inferred
        // type is reconciled against the field's declared (underlying, if optional) type — the
        // value-object dual of EmitEntity's identical handling (#1380/#1436/#1437). `unwrap_or_else`
        // (not `unwrap_or`): the latter always evaluates its argument eagerly, so an overriding caller
        // would still pay for constructing the discarded default. An already-optional-declared member
        // is re-wrapped in `Some(...)` only AFTER the invariant guards run (#1472) — wrapping it first
        // would make any invariant comparing it against a same-typed non-optional operand mismatch
        // `Option<T>` against `T` (a real `cargo check` E0308).
        foreach (Member m in defaultedParams)
        {
            var defaultValue = CoercedDefaultValue(m, UnderlyingType(m.Type), translator, typeMapper);
            var field = RustNaming.Field(m.Name);
            sb.Append(Indent).Append(Indent).Append("let ").Append(field).Append(" = ")
              .Append(field).Append(".unwrap_or_else(|| ").Append(defaultValue).Append(");\n");
        }

        foreach (Invariant inv in vo.Invariants)
        {
            WriteInvariantGuard(sb, name, inv, translator, Indent + Indent, typeMapper: typeMapper);
        }

        foreach (Member m in defaultedParams.Where(m => m.Type.IsOptional))
        {
            var field = RustNaming.Field(m.Name);
            sb.Append(Indent).Append(Indent).Append("let ").Append(field).Append(" = Some(")
              .Append(field).Append(");\n");
        }

        // Construct: every stored field (required and now-unwrapped defaulted-param alike) binds its
        // same-named local.
        sb.Append(Indent).Append(Indent).Append("Ok(Self {\n");
        foreach (Member m in stored)
        {
            sb.Append(Indent).Append(Indent).Append(Indent).Append(RustNaming.Field(m.Name)).Append(",\n");
        }
        sb.Append(Indent).Append(Indent).Append("})\n");
        sb.Append(Indent).Append("}\n");
    }

    /// <summary>Emits one invariant guard: <c>if !(cond) { return Err(...) }</c> in the given name mode.</summary>
    internal void WriteInvariantGuard(
        StringBuilder sb, string typeName, Invariant inv, RustExpressionTranslator translator, string indent,
        RustExpressionTranslator.NameMode mode = RustExpressionTranslator.NameMode.Parameter,
        RustTypeMapper? typeMapper = null) =>
        WriteGuardedClause(
            sb, typeName, inv.Condition, inv.Message ?? "invariant failed", translator, indent, mode, typeMapper,
            // An invariant is declared at ENTITY scope, so its identifiers bind to MEMBERS. When it is
            // re-checked inside a command body, a parameter that happens to share the guarded member's
            // name is coincidental and must NOT capture it (#1489) — the narrowing's own push/pop shadows
            // that parameter for the body translation.
            localsCanShadow: false);

    /// <summary>
    /// Emits one guarded clause — an <c>invariant</c> or a command/factory <c>requires</c> precondition,
    /// which the AST models identically (an <c>Expr</c> condition that is a <see cref="GuardExpr"/> when a
    /// <c>when</c> clause is present) and which therefore share one lowering here (#1504). Both fail iff
    /// <c>cond &amp;&amp; !body</c>.
    /// <para>
    /// The <c>when</c> guard MUST be lowered here rather than left to the generic
    /// <see cref="RustExpressionTranslator.Translate"/> path, whose <c>GuardExpr</c> case renders the BODY
    /// ALONE (<c>when</c> is a semantic-only disambiguation with no runtime Rust form). Routing a guarded
    /// condition through it therefore SILENTLY DROPS the guard — which is exactly what <c>WriteRequires</c>
    /// used to do (#1504): <c>requires amount &gt; 0 when isPromotional</c> enforced the precondition
    /// unconditionally, wrong at runtime with no compile error to catch it.
    /// </para>
    /// <para>
    /// <b>Presence narrowing.</b> A guard whose condition asserts an <c>Option&lt;T&gt;</c> member is
    /// present (<c>when taxRate.isPresent</c>) still leaves the body comparing the raw <c>Option&lt;T&gt;</c>
    /// against a same-typed non-optional operand — a real E0308, even though the <c>is_some()</c> check
    /// dominates it. So a dominating presence check is lowered to Rust's
    /// <c>if let Some(field) = &lt;recv&gt; { .. }</c> instead, letting the body compare the bound, bare
    /// <c>T</c> (#1489). This generalizes to any <c>T?</c>-vs-<c>T</c> body rather than re-deriving
    /// optionality per operand.
    /// </para>
    /// </summary>
    /// <param name="localsCanShadow">
    /// Whether a same-named LOCAL captures this clause's identifiers — the one place the two clause kinds
    /// genuinely differ. <c>true</c> for a <c>requires</c> precondition: it is written INSIDE the
    /// command/factory, so its names bind to the parameters first (the semantic validator resolves them
    /// that way — a <c>requires … when taxRate.isPresent</c> under
    /// <c>command c(taxRate: Decimal)</c> is rejected as "isPresent on a non-optional", proving the
    /// parameter wins). <c>false</c> for an <c>invariant</c>: it is declared at ENTITY scope, so its names
    /// bind to members regardless of what a command it is re-checked in happens to call its parameters
    /// (#1489). Narrowing the member for a <c>requires</c> whose name really means the parameter would
    /// silently check the wrong value.
    /// </param>
    private void WriteGuardedClause(
        StringBuilder sb, string typeName, Expr condition, string rule, RustExpressionTranslator translator,
        string indent, RustExpressionTranslator.NameMode mode, RustTypeMapper? typeMapper, bool localsCanShadow)
    {
        if (mode != RustExpressionTranslator.NameMode.Parameter)
        {
            WriteGuardedClauseCore(sb, typeName, condition, rule, translator, indent, mode, typeMapper, localsCanShadow);
            return;
        }

        // Derived members the clause references are `let`-bound ahead of it, once each (#1774).
        var clause = new StringBuilder();
        translator.BeginHoist();
        try
        {
            WriteGuardedClauseCore(clause, typeName, condition, rule, translator, indent, mode, typeMapper, localsCanShadow);
        }
        finally
        {
            translator.FlushHoist(sb, indent);
        }

        sb.Append(clause);
    }

    private void WriteGuardedClauseCore(
        StringBuilder sb, string typeName, Expr condition, string rule, RustExpressionTranslator translator,
        string indent, RustExpressionTranslator.NameMode mode, RustTypeMapper? typeMapper, bool localsCanShadow)
    {
        if (condition is GuardExpr guard && typeMapper is not null
            && TryFindPresenceNarrowing(guard.Condition, translator, mode, localsCanShadow) is { } narrowing)
        {
            (var memberName, TypeRef memberType, IReadOnlyList<Expr> residual) = narrowing;
            var field = RustNaming.Field(memberName);
            var receiver = mode == RustExpressionTranslator.NameMode.Property
                ? translator.MemberReceiver + "." + field
                : field;
            TypeRef underlying = UnderlyingType(memberType);

            // Destructuring `Option<T>` by value requires `T: Copy` — in Property mode it would otherwise
            // move a field out of `&self`. A non-Copy `T` (e.g. `String?`) borrows through the Option
            // instead, binding `field` as `&T`, which every comparison the body can express accepts
            // (`&String == &str` resolves via the `impl PartialEq<&B> for &A` blanket impl). Previously
            // the whole narrowing was gated on Copy and a non-Copy member fell through to the raw,
            // uncompilable comparison (#1503).
            var borrow = !typeMapper.IsCopy(underlying);

            // The residual conjuncts (`when taxRate.isPresent && amount > 0` → `amount > 0`) move INSIDE
            // the `if let`, where they read the narrowed binding like the body does. `&&` is what makes
            // this sound: every conjunct must hold for the clause to fire, so relocating the non-presence
            // ones under the presence check preserves the semantics exactly. A `||`-joined condition does
            // NOT dominate and never matches here (TryFindPresenceNarrowing only splits `&&`), falling
            // through to the plain test below (#1503).
            translator.PushLocal(memberName, underlying);
            var test = string.Concat(residual.Select(c => translator.Translate(c, mode) + " && "))
                + Negate(translator.Translate(guard.Body, mode));
            translator.PopLocal(memberName);

            sb.Append(indent).Append("if let Some(").Append(field).Append(") = ").Append(receiver)
              .Append(borrow ? ".as_ref()" : string.Empty).Append(" {\n");
            sb.Append(indent).Append(Indent).Append("if ").Append(test).Append(" {\n");
            WriteViolationReturn(sb, typeName, rule, indent + Indent + Indent);
            sb.Append(indent).Append(Indent).Append("}\n");
            sb.Append(indent).Append("}\n");
            return;
        }

        var plainTest = condition is GuardExpr g
            ? translator.Translate(g.Condition, mode) + " && " + Negate(translator.Translate(g.Body, mode))
            : Negate(translator.Translate(condition, mode));

        sb.Append(indent).Append("if ").Append(plainTest).Append(" {\n");
        WriteViolationReturn(sb, typeName, rule, indent + Indent);
        sb.Append(indent).Append("}\n");
    }

    /// <summary>
    /// Finds a presence check on a narrowable <c>Option&lt;T&gt;</c> member that DOMINATES
    /// <paramref name="condition"/> — i.e. sits somewhere in its top-level <c>&amp;&amp;</c> chain, so the
    /// clause can only fire when that member is present. Returns the member, its declared type, and the
    /// chain's remaining conjuncts (empty for a bare <c>when x.isPresent</c>), or <c>null</c> when no such
    /// check dominates.
    /// <para>
    /// Only <c>&amp;&amp;</c> is flattened, so a <c>||</c>-joined presence check stays a single non-matching
    /// conjunct and correctly declines to narrow — it does not dominate the body.
    /// </para>
    /// <para>
    /// A candidate is rejected when:
    /// <list type="bullet">
    /// <item>the member is DERIVED (computed: it has no backing field or ctor parameter to destructure —
    /// it must be read through its <c>self.field()</c> accessor, which this narrowing doesn't do);</item>
    /// <item><paramref name="localsCanShadow"/> is set (a <c>requires</c> clause) and the name is SHADOWED
    /// by a local (see <see cref="RustExpressionTranslator.IsShadowedByLocal"/>): the presence check then
    /// asks about the command/factory PARAMETER, not the member, so destructuring the member would check
    /// the wrong value — the plain test reads the local's own <c>is_some()</c> correctly;</item>
    /// <item>it is constant-defaulted and we are in the
    /// <see cref="RustExpressionTranslator.NameMode.Parameter"/> window (the smart constructor has already
    /// resolved it to a bare, unwrapped local and short-circuited <c>isPresent</c> to <c>true</c>, so
    /// narrowing it again would re-wrap already-correct output — #1472).</item>
    /// </list>
    /// The member's DECLARED type is read via <see cref="RustExpressionTranslator.DeclaredMemberType"/>,
    /// which resolves against the type's own member table rather than the shadow-aware scope.
    /// </para>
    /// </summary>
    private static (string MemberName, TypeRef MemberType, IReadOnlyList<Expr> Residual)? TryFindPresenceNarrowing(
        Expr condition, RustExpressionTranslator translator, RustExpressionTranslator.NameMode mode, bool localsCanShadow)
    {
        var conjuncts = new List<Expr>();
        FlattenConjunction(condition, conjuncts);

        for (var i = 0; i < conjuncts.Count; i++)
        {
            if (conjuncts[i] is not MemberAccessExpr { MemberName: "isPresent", Target: IdentifierExpr { Name: var memberName } } presence
                || translator.IsDerivedMember(memberName)
                || (localsCanShadow && translator.IsShadowedByLocal(memberName))
                || (mode == RustExpressionTranslator.NameMode.Parameter && translator.IsConstantDefaultedMember(memberName))
                || translator.DeclaredMemberType(presence.Target) is not { IsOptional: true } memberType)
            {
                continue;
            }

            return (memberName, memberType, conjuncts.Where((_, j) => j != i).ToList());
        }

        return null;
    }

    /// <summary>Flattens an expression's top-level <c>&amp;&amp;</c> chain into its conjuncts (itself, when it is not one).</summary>
    private static void FlattenConjunction(Expr expr, List<Expr> into)
    {
        if (expr is BinaryExpr { Op: BinaryOp.And } and)
        {
            FlattenConjunction(and.Left, into);
            FlattenConjunction(and.Right, into);
            return;
        }

        into.Add(expr);
    }

    /// <summary>Shared <c>return Err(DomainError::InvariantViolation { .. })</c> line, used by every one of
    /// <see cref="WriteGuardedClause"/>'s branches (invariants and preconditions alike).</summary>
    private static void WriteViolationReturn(StringBuilder sb, string typeName, string rule, string indent) =>
        sb.Append(indent).Append("return Err(DomainError::InvariantViolation { type_name: \"")
          .Append(typeName).Append("\", rule: ").Append(RuleLiteral(rule)).Append(" });\n");

    /// <summary>Logically negates a translated condition, reusing its outer parens when fully wrapped.</summary>
    internal static string Negate(string condition) =>
        IsFullyParenthesized(condition) ? "!" + condition : "!(" + condition + ")";

    /// <summary>True when <paramref name="s"/> is wrapped in one matched outer parenthesis pair.</summary>
    private static bool IsFullyParenthesized(string s)
    {
        if (s.Length < 2 || s[0] != '(' || s[^1] != ')')
        {
            return false;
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
                    return false;
                }
            }
        }

        return depth == 0;
    }

    /// <summary>Emits a get-only accessor for a stored field (by value for Copy, by reference otherwise).</summary>
    private static void WriteAccessor(StringBuilder sb, Member m, RustTypeMapper typeMapper)
    {
        var field = RustNaming.Field(m.Name);
        WriteDoc(sb, m.Doc, Indent);
        WriteDeprecated(sb, m.Deprecated, Indent);
        if (typeMapper.IsCopy(m.Type))
        {
            sb.Append(Indent).Append("pub fn ").Append(field).Append("(&self) -> ").Append(typeMapper.Map(m.Type))
              .Append(" { self.").Append(field).Append(" }\n");
        }
        else if (m.Type is { Name: "String", IsOptional: false })
        {
            sb.Append(Indent).Append("pub fn ").Append(field).Append("(&self) -> &str { &self.").Append(field).Append(" }\n");
        }
        else
        {
            sb.Append(Indent).Append("pub fn ").Append(field).Append("(&self) -> &").Append(typeMapper.Map(m.Type))
              .Append(" { &self.").Append(field).Append(" }\n");
        }
    }

    /// <summary>Emits a derived (computed) member as a get-only method returning an owned value.</summary>
    private void WriteDerived(StringBuilder sb, Member m, RustExpressionTranslator translator, RustTypeMapper typeMapper)
    {
        var field = RustNaming.Field(m.Name);
        string body;

        // The underlying (non-optional) view of the declared type — mirrors the constant-default sites'
        // pattern (#1319/#1325). An optional-declared member's bare or conditional body may itself be a
        // bare, always-present value of a narrower/different (or even same) numeric type, which needs
        // coercing against this underlying type and Some(...)-wrapping below — but only when the body's
        // OWN inferred type isn't itself optional (#1329): a body that can itself yield an optional value
        // (e.g. a conditional whose branches reference other optional fields) is already Option-shaped
        // and must render exactly as today, or wrapping it here would double-wrap it.
        var underlyingType = UnderlyingType(m.Type);

        // A bare conditional/let/guard body (no arithmetic operator at all) has its own recursive
        // owned-value dispatch — a leaf place a branch would otherwise move out of `&self` must be
        // cloned, which neither the clone/`to_string` handling below (it only recognizes a bare
        // `IdentifierExpr`/`MemberAccessExpr` initializer) nor a plain `Translate` provide (#1282,
        // generalizing #1268's quantity-guard fix).
        if (m.Initializer is ConditionalExpr or LetExpr or GuardExpr)
        {
            body = translator.TranslateOwned(m.Initializer!, EnumExpectedRef(m, typeMapper));
            TypeRef? ownedBodyType = translator.InferType(m.Initializer!);
            body = CoerceNumericBody(underlyingType, ownedBodyType, body);
            body = SomeWrapIfNeeded(body, m.Type, ownedBodyType);
        }
        else
        {
            body = RustExpressionTranslator.StripOuterParens(
                translator.Translate(m.Initializer!, RustExpressionTranslator.NameMode.Property, EnumExpectedRef(m, typeMapper)));
            TypeRef? bodyType = translator.InferType(m.Initializer!);

            // Reconcile the body's inferred numeric type with the declared (underlying) type. Rust has no
            // implicit numeric widening, so an `Int`-inferred body in a `-> Decimal` getter (a widening C#
            // does for free) must be wrapped in `Decimal::from(...)` or rustc rejects it as E0308 (#961) —
            // the derived-member dual of the scalar-operator coercion #937 fixed. Takes precedence over
            // the clone/`to_string` cases below (the wrapped value is always a `Copy` primitive, so no
            // clone is owed). Coercing against `underlyingType` (rather than `m.Type`) extends this to an
            // optional-declared member's bare, always-present numeric body (#1329).
            if (NumericCoercionWrap(underlyingType, bodyType) is { } wrap)
            {
                body = $"{wrap}({body})";
            }
            // A String-typed derived member whose body yields a borrowed &str (e.g. `name.trim`, or a
            // smart enum's String-typed associated-data accessor, #1533) must be owned; a bare non-Copy
            // field read must be cloned out of `&self`. Gated on `underlyingType` (not `m.Type`) so an
            // optional-declared `String?` member's borrowed body is owned too, before `SomeWrapIfNeeded`
            // below wraps it (#1332, mirrors #1325's constant-default fix). Decided from the resolved
            // AST/type via `ProducesBorrowedStr` rather than a syntactic `body.EndsWith(".trim()")` test
            // — the latter missed the enum-accessor shape entirely (#1533).
            else if (underlyingType is { Name: "String" } && translator.ProducesBorrowedStr(m.Initializer!))
            {
                body += ".to_string()";
            }
            else if (m.Initializer is IdentifierExpr or MemberAccessExpr && !typeMapper.IsCopy(m.Type))
            {
                body += ".clone()";
            }
            // The body-side dual (#1487, mirrors #1468's BuildFactoryCtorArgs fix): an Option-typed,
            // numerically mismatched body needs `.map(...)`, not the bare call-wrap NumericCoercionWrap
            // above returns (it bails whenever bodyType.IsOptional). Applied after the clone/`to_string`
            // branch above (not as another arm of that chain) since the two independently compose — the
            // owned/cloned-out Option value still needs `.map(...)`-coercing on top. Kept as two separate
            // calls rather than routed through CoerceNumericBody (#1491): that dispatcher assumes the wrap
            // and map checks are adjacent, but here the wrap check must gate clone/`to_string` (or an
            // optional-declared member's numerically-mismatched body picks up a spurious `.clone()`) while
            // the map check must run after them — a composition CoerceNumericBody can't express.
            if (OptionBodyNumericCoercionMap(underlyingType, bodyType) is { } mapWrap)
            {
                body += $".map({mapWrap})";
            }

            body = SomeWrapIfNeeded(body, m.Type, bodyType);
        }

        WriteDoc(sb, m.Doc, Indent);
        WriteDeprecated(sb, m.Deprecated, Indent);
        sb.Append(Indent).Append("pub fn ").Append(field).Append("(&self) -> ").Append(typeMapper.Map(m.Type))
          .Append(" {\n");
        sb.Append(Indent).Append(Indent).Append(body).Append('\n');
        sb.Append(Indent).Append("}\n");
    }

    /// <summary>
    /// Wraps <paramref name="body"/> in <c>Some(...)</c> when <paramref name="declared"/> is optional and
    /// <paramref name="bodyType"/> is itself definitely non-optional — an always-present value rendered
    /// against an <c>Option&lt;...&gt;</c>-returning accessor. Left unchanged when <paramref name="bodyType"/>
    /// is optional (or unknown), since such a body may already render as <c>Option</c>-shaped and a second
    /// wrap here would double-wrap it (#1329). Shared by <see cref="WriteDerived"/>'s two coercion call
    /// sites (the bare-body branch and the <c>ConditionalExpr</c>/<c>LetExpr</c>/<c>GuardExpr</c>
    /// owned-value branch).
    /// </summary>
    private static string SomeWrapIfNeeded(string body, TypeRef declared, TypeRef? bodyType) =>
        declared.IsOptional && bodyType is { IsOptional: false } ? $"Some({body})" : body;

    /// <summary>
    /// Applies whichever of <see cref="NumericCoercionWrap"/> / <see cref="OptionBodyNumericCoercionMap"/>
    /// applies to <paramref name="body"/>, or returns it unchanged when neither does — the shared dispatch
    /// glue that was hand-copied at each of their call sites (#1468, #1487) before this helper existed
    /// (#1491). Used wherever the two checks are genuinely adjacent: <see cref="WriteDerived"/>'s
    /// owned-value (<c>ConditionalExpr</c>/<c>LetExpr</c>/<c>GuardExpr</c>) branch, and
    /// <see cref="BuildFactoryCtorArgs"/>'s two loops in <c>RustEmitter.Entities.cs</c>. <see cref="WriteDerived"/>'s
    /// bare-body branch keeps its own two separate calls instead — see the comment at its
    /// <see cref="OptionBodyNumericCoercionMap"/> call site for why that composition can't route through
    /// here.
    /// </summary>
    private static string CoerceNumericBody(TypeRef declared, TypeRef? bodyType, string body) =>
        NumericCoercionWrap(declared, bodyType) is { } wrap ? $"{wrap}({body})"
        : OptionBodyNumericCoercionMap(declared, bodyType) is { } mapWrap ? $"{body}.map({mapWrap})"
        : body;

    /// <summary>
    /// The Rust conversion function to wrap a derived member's body in when its inferred numeric type
    /// differs from its <paramref name="declared"/> type, or <c>null</c> when none is needed. Widening
    /// (<c>Int</c> body → <c>Decimal</c> declared) uses <c>Decimal::from</c> (#961); the narrowing dual
    /// (<c>Decimal</c> body → <c>Int</c> declared) uses <c>dec_to_i64</c>, mirroring <see cref="ScaleField"/>
    /// — that case is normally rejected upstream by the semantic validator (<c>KOI0217</c>), so the branch
    /// is defensive for direct emitter use. Same-type, non-numeric, and optional numeric bodies (which
    /// interact with <c>Option</c> wrapping and are out of scope) are left unchanged.
    /// </summary>
    private static string? NumericCoercionWrap(TypeRef declared, TypeRef? bodyType)
    {
        if (bodyType is null || declared.IsOptional || bodyType.IsOptional
            || !TypeResolver.IsNumeric(declared) || !TypeResolver.IsNumeric(bodyType)
            || declared.Name == bodyType.Name)
        {
            return null;
        }
        return declared.Name == "Decimal" ? "Decimal::from" : "crate::koine_runtime::dec_to_i64";
    }

    /// <summary>
    /// The <c>.map(...)</c>-suffix dual of <see cref="NumericCoercionWrap"/>, or <c>null</c> when none
    /// is needed: when the initializing expression's own inferred type (<paramref name="bodyType"/>) is
    /// itself <c>Option</c>-typed and its underlying numeric type differs from <paramref name="declared"/>
    /// (a non-optional, e.g. already-<see cref="UnderlyingType"/>'d type), the bare call-wrap form
    /// <c>NumericCoercionWrap</c> returns doesn't compose — <c>Decimal::from(some_option)</c> doesn't
    /// compile — so the value needs <c>some_option.map(Decimal::from)</c> instead (#1468). Same-numeric,
    /// non-numeric, and non-optional bodies are left to <see cref="NumericCoercionWrap"/> (or no coercion
    /// at all) unchanged — the two helpers are mutually exclusive by construction.
    /// </summary>
    private static string? OptionBodyNumericCoercionMap(TypeRef declared, TypeRef? bodyType)
    {
        if (bodyType is not { IsOptional: true } || declared.IsOptional || !TypeResolver.IsNumeric(declared))
        {
            return null;
        }
        var bodyUnderlying = UnderlyingType(bodyType);
        if (!TypeResolver.IsNumeric(bodyUnderlying) || declared.Name == bodyUnderlying.Name)
        {
            return null;
        }
        return declared.Name == "Decimal" ? "Decimal::from" : "crate::koine_runtime::dec_to_i64";
    }

    /// <summary>
    /// The non-optional view of a possibly-optional-declared type — gate ownership/coercion checks on
    /// this, never on <paramref name="declared"/> directly, or an optional-declared member's own bare
    /// or defaulted value falls through to the wrong branch (#1319/#1324, #1325, #1332: the same
    /// missing-underlying-type-check shape, independently discovered three times before this helper
    /// existed).
    /// </summary>
    private static TypeRef UnderlyingType(TypeRef declared) =>
        declared.IsOptional ? declared with { IsOptional = false } : declared;

    // ----------------------------------------------------------------------
    // Demand-driven operators
    // ----------------------------------------------------------------------

    /// <summary>
    /// The trailing-parameter carry-forward expression for a <c>defaultedParams</c> member (#1436): a
    /// plain-typed field's owned expression is <c>Some(...)</c>-wrapped to match its <c>Option&lt;T&gt;</c>
    /// constructor parameter. An already-optional-declared field (#1463) is already <c>Option</c>-shaped —
    /// wrapping it again would double-wrap into <c>Option&lt;Option&lt;T&gt;&gt;</c>, a real <c>cargo
    /// check</c> <c>E0308</c> against the constructor parameter — so it's passed through unwrapped.
    /// Reuses <see cref="SomeWrapIfNeeded"/> (the same "wrap unless already Option-shaped" rule
    /// <see cref="WriteDerived"/> applies): the target is always the ctor's <c>Option&lt;T&gt;</c>
    /// parameter shape, and the expression's current type is always <paramref name="m"/>'s own declared
    /// type, since <paramref name="ownedFieldExpr"/> reads straight off the struct field.
    /// </summary>
    private static string CarriedDefaultedArg(Member m, string ownedFieldExpr) =>
        SomeWrapIfNeeded(ownedFieldExpr, m.Type with { IsOptional = true }, m.Type);

    /// <summary>A scalar <c>Mul</c>/<c>Div</c> (e.g. <c>Money * quantity</c> or <c>fee / 2</c>): applies
    /// <paramref name="op"/> to each numeric field, carries the rest, and rebuilds through the validating
    /// constructor (#1270). <paramref name="op"/> is <c>"*"</c> or <c>"/"</c>. Each trailing
    /// <paramref name="defaultedParams"/> member (#1436/#1463) is carried from <c>self</c> via
    /// <see cref="CarriedDefaultedArg"/>, not reset to its default — the operator's <c>self</c> is owned,
    /// so no clone is needed, mirroring how a non-numeric <paramref name="required"/> field is already
    /// carried below.</summary>
    private void WriteScalarOp(
        StringBuilder sb, string name, IReadOnlyList<Member> required, IReadOnlyList<Member> defaultedParams,
        IReadOnlySet<string> scalars, string op)
    {
        bool isDiv = op == "/";
        var trait = isDiv ? "Div" : "Mul";
        var fn = isDiv ? "div" : "mul";
        var param = OperandName(required, isDiv ? "divisor" : "factor");

        foreach (var (rustFactor, isDecimal) in ScalarFactors(scalars))
        {
            var args = required.Select(m => ScaleField(m, "self." + RustNaming.Field(m.Name), param, isDecimal, op))
                .Concat(defaultedParams.Select(m => CarriedDefaultedArg(m, "self." + RustNaming.Field(m.Name))));

            sb.Append('\n');
            sb.Append("impl std::ops::").Append(trait).Append('<').Append(rustFactor).Append("> for ").Append(name).Append(" {\n");
            sb.Append(Indent).Append("type Output = ").Append(name).Append(";\n");
            sb.Append(Indent).Append("fn ").Append(fn).Append("(self, ").Append(param).Append(": ").Append(rustFactor).Append(") -> ").Append(name).Append(" {\n");
            WriteValidatingConstruction(sb, name, args, op);
            sb.Append(Indent).Append("}\n");
            sb.Append("}\n");
        }
    }

    /// <summary>An additive <c>Add</c>/<c>Sub</c> (for <c>sum</c> folds and plain value-object arithmetic,
    /// #887): applies <paramref name="op"/> to each numeric field pairwise, carries the rest from self, and
    /// rebuilds through the validating constructor (#1270). <paramref name="op"/> is <c>"+"</c> or <c>"-"</c>.
    /// Each trailing <paramref name="defaultedParams"/> member (#1436/#1463) is likewise carried from
    /// <c>self</c> via <see cref="CarriedDefaultedArg"/>, not reset to its default — e.g. combining two
    /// <c>Money</c> whose overridden <c>currency</c> is <c>Usd</c> must not silently coerce the result back
    /// to the declared default (the <c>EUR + USD -&gt; EUR</c> failure mode the C# emitter's own
    /// carried-member handling guards against). <c>self</c> is owned here, so no clone is needed.</summary>
    private void WriteAdditiveOp(
        StringBuilder sb, string name, IReadOnlyList<Member> required, IReadOnlyList<Member> defaultedParams, string op)
    {
        bool isSub = op == "-";
        var trait = isSub ? "Sub" : "Add";
        var fn = isSub ? "sub" : "add";
        var other = OperandName(required, "other");

        var args = required.Select(m =>
        {
            var f = RustNaming.Field(m.Name);
            return IsNumericField(m)
                ? m.Type.IsOptional
                    ? $"self.{f}.zip({other}.{f}).map(|(a, b)| a {op} b)"
                    : $"self.{f} {op} {other}.{f}"
                : "self." + f;
        }).Concat(defaultedParams.Select(m => CarriedDefaultedArg(m, "self." + RustNaming.Field(m.Name))));

        sb.Append('\n');
        sb.Append("impl std::ops::").Append(trait).Append(" for ").Append(name).Append(" {\n");
        sb.Append(Indent).Append("type Output = ").Append(name).Append(";\n");
        sb.Append(Indent).Append("fn ").Append(fn).Append("(self, ").Append(other).Append(": ").Append(name).Append(") -> ").Append(name).Append(" {\n");
        WriteValidatingConstruction(sb, name, args, op);
        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");
    }

    /// <summary>
    /// The shared body of a demand-driven operator: rebuild the result through the value object's own
    /// validating constructor so every declared <c>invariant</c> runs on it, exactly as it would on a
    /// hand-written <c>Name::new(...)</c> (#1270). Before this, both writers emitted a raw
    /// <c>Name { field: ... }</c> struct literal, which skips <c>new</c> entirely — so
    /// <c>Money::new(dec(10)).unwrap() * -20</c> silently produced a negative <c>Money</c>.
    /// <para>
    /// The <c>std::ops</c> traits are infallible by contract — <c>Mul::Output</c> cannot be a
    /// <c>Result</c> without breaking operator chaining (<c>fee * 2 / 3</c>) and the <c>koine_sum</c>
    /// fold, whose <c>T: std::ops::Add&lt;Output = T&gt;</c> bound a <c>Result</c>-returning <c>Add</c>
    /// would no longer satisfy — so a violated invariant surfaces as a panic carrying the
    /// <c>DomainError</c>. That is the exact Rust analogue of the C# emitter's <c>=&gt; new Money(args)</c>,
    /// whose constructor <em>throws</em> on the same violation, and it mirrors how the emitted runtime
    /// already panics on an unrepresentable narrowing (<c>dec_to_i64</c>). Callers wanting a
    /// <c>Result</c> keep the ordinary route: <c>Name::new(...)</c> itself.
    /// </para>
    /// </summary>
    private static void WriteValidatingConstruction(StringBuilder sb, string name, IEnumerable<string> args, string op)
    {
        sb.Append(Indent).Append(Indent).Append(name).Append("::new(").Append(string.Join(", ", args)).Append(")\n");
        sb.Append(Indent).Append(Indent).Append(Indent)
          .Append(".expect(\"").Append(name).Append(": `").Append(op).Append("` violated an invariant\")\n");
    }

    /// <summary>
    /// The operator's operand parameter name, underscore-prefixed when no constructor parameter is
    /// numeric — every numeric field then carries a constant default, so the validating constructor
    /// re-derives it and the operand is genuinely unread. Keeps the emitted crate warning-free.
    /// </summary>
    private static string OperandName(IReadOnlyList<Member> required, string name) =>
        required.Any(IsNumericField) ? name : "_" + name;

    /// <summary>
    /// True when a member is one of the two numeric field types an arithmetic operator scales or
    /// combines (optional or not — <c>Int?</c> still names <c>Int</c>); every other field is carried
    /// through unchanged.
    /// </summary>
    private static bool IsNumericField(Member m) => m.Type.Name is "Int" or "Decimal";

    /// <summary>
    /// A quantity's unit-checked <c>add</c>/<c>sub</c> (returning <c>Result</c>) and scalar <c>scale</c>.
    /// All three rebuild their result through the validating constructor <c>Name::new(...)</c> rather
    /// than a raw struct literal, so every declared <c>invariant</c> runs on the result too — the
    /// quantity-inherent-method sibling of the demand-driven operator fix in
    /// <see cref="WriteValidatingConstruction"/> (#1270, #1318). <c>add</c>/<c>sub</c> return
    /// <c>Result</c> already, so the unit-mismatch guard and the invariant check compose: <c>new</c>'s
    /// own <c>Result</c> becomes the method's return value directly. <c>scale</c> is infallible by
    /// signature, so it <c>.expect(...)</c>s the constructor, mirroring #1270's infallible operator
    /// bodies (and reusing <see cref="WriteValidatingConstruction"/> for the same message shape).
    /// </summary>
    private void WriteQuantityOps(
        StringBuilder sb, string name, IReadOnlyList<Member> required, IReadOnlyList<Member> defaultedParams,
        IReadOnlyList<Member> stored, RustTypeMapper typeMapper)
    {
        Member? amount = stored.FirstOrDefault(m => m.Type.Name == "Decimal" && !m.Type.IsOptional);
        Member? unit = stored.FirstOrDefault(m => !ReferenceEquals(m, amount) && !m.Type.IsOptional);
        if (amount is null || unit is null)
        {
            return;
        }

        var amt = RustNaming.Field(amount.Name);
        var u = RustNaming.Field(unit.Name);

        // A constant-default `amount`/`unit` is absent from `required`, so `new(...)` can't be handed
        // the combined/scaled value for it — that field is domain-nonsensical for a quantity anyway
        // (its whole point is a per-instance amount and a checked-but-real unit), but semantics doesn't
        // reject it (#1318's stated scope is emitter-local, not `Semantics/`). `RustExpressionTranslator`
        // unconditionally lowers a quantity's `+`/`-` to `.add`/`.sub`, so silently emitting NEITHER
        // method here — as an earlier version of this fix did — leaves the call site calling a method
        // that no longer exists (a real `cargo` E0599), which is worse than the invariant gap #1318 is
        // fixing. So fall back to the pre-#1318 raw-literal construction for just this edge case,
        // preserving the shape (and thus the compilability) call sites already depend on; the common —
        // and only sensible — case still gets the validating-constructor fix below.
        bool canRouteThroughNew = !HasConstantDefault(amount) && !HasConstantDefault(unit);

        string RawLiteral(string amtExpr) =>
            name + " {\n" + string.Concat(stored.Select(m =>
            {
                var f = RustNaming.Field(m.Name);
                var v = ReferenceEquals(m, amount) ? amtExpr : "self." + f;
                return Indent + Indent + Indent + f + ": " + v + ",\n";
            })) + Indent + Indent + "}";

        // Builds the `Name::new(...)` argument list over `required`, in declared order, substituting
        // `amtExpr` for the amount field, then a trailing carried-forward arg per `defaultedParams` member
        // (#1436/#1463, via `CarriedDefaultedArg`) — carried from `self`, not reset to its default, for the
        // same reason `WriteAdditiveOp`/`WriteScalarOp` carry theirs. The `&self` receiver means any
        // non-`Copy` carried field (required or defaulted) must be cloned out of `self` (units are `Copy`
        // enums, so the common case clones nothing).
        IEnumerable<string> NewArgs(string amtExpr) =>
            required.Select(m =>
            {
                if (ReferenceEquals(m, amount))
                {
                    return amtExpr;
                }
                var f = "self." + RustNaming.Field(m.Name);
                return typeMapper.IsCopy(m.Type) ? f : f + ".clone()";
            }).Concat(defaultedParams.Select(m =>
            {
                var f = "self." + RustNaming.Field(m.Name);
                var owned = typeMapper.IsCopy(m.Type) ? f : f + ".clone()";
                return CarriedDefaultedArg(m, owned);
            }));

        sb.Append('\n');
        sb.Append("impl ").Append(name).Append(" {\n");
        foreach (var (method, op) in new[] { ("add", "+"), ("sub", "-") })
        {
            sb.Append(Indent).Append("/// Combines two quantities, requiring matching units.\n");
            sb.Append(Indent).Append("pub fn ").Append(method).Append("(&self, other: &").Append(name)
              .Append(") -> Result<").Append(name).Append(", DomainError> {\n");
            sb.Append(Indent).Append(Indent).Append("if self.").Append(u).Append(" != other.").Append(u).Append(" {\n");
            sb.Append(Indent).Append(Indent).Append(Indent)
              .Append("return Err(DomainError::UnitMismatch { type_name: \"").Append(name).Append("\" });\n");
            sb.Append(Indent).Append(Indent).Append("}\n");
            var amtExpr = $"self.{amt} {op} other.{amt}";
            if (canRouteThroughNew)
            {
                sb.Append(Indent).Append(Indent).Append(name).Append("::new(")
                  .Append(string.Join(", ", NewArgs(amtExpr))).Append(")\n");
            }
            else
            {
                sb.Append(Indent).Append(Indent).Append("Ok(").Append(RawLiteral(amtExpr)).Append(")\n");
            }
            sb.Append(Indent).Append("}\n\n");
        }

        sb.Append(Indent).Append("/// Scales the amount by a factor, carrying the unit.\n");
        sb.Append(Indent).Append("pub fn scale(&self, factor: Decimal) -> ").Append(name).Append(" {\n");
        var scaleExpr = $"self.{amt} * factor";
        if (canRouteThroughNew)
        {
            WriteValidatingConstruction(sb, name, NewArgs(scaleExpr), "scale");
        }
        else
        {
            sb.Append(Indent).Append(Indent).Append(RawLiteral(scaleExpr)).Append('\n');
        }
        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");
    }

    /// <summary>The Rust factor types for a set of scalar needs, each with whether it is Decimal-typed.</summary>
    private static IEnumerable<(string RustType, bool IsDecimal)> ScalarFactors(IReadOnlySet<string> scalars)
    {
        if (scalars.Contains("int"))
        {
            yield return ("i64", false);
        }
        if (scalars.Contains("decimal"))
        {
            yield return ("Decimal", true);
        }
        if (!scalars.Contains("int") && !scalars.Contains("decimal"))
        {
            yield return ("i64", false);
        }
    }

    /// <summary>Applies <paramref name="op"/> (<c>"*"</c>/<c>"/"</c>) to one field expression against an
    /// operand (factor or divisor), coercing across Int/Decimal as needed.</summary>
    private static string ScaleField(Member m, string fieldExpr, string operand, bool operandIsDecimal, string op)
    {
        // An optional numeric field is Option<T>; the operator (and Decimal::from) can't apply to it
        // directly, so map over it and run the exact non-optional coercion on the unwrapped value `v`.
        var lhs = m.Type.IsOptional ? "v" : fieldExpr;
        var coercion = m.Type.Name switch
        {
            "Decimal" => operandIsDecimal ? $"{lhs} {op} {operand}" : $"{lhs} {op} Decimal::from({operand})",
            "Int" => operandIsDecimal
                ? $"crate::koine_runtime::dec_to_i64(Decimal::from({lhs}) {op} {operand})"
                : $"{lhs} {op} {operand}",
            _ => null,
        };
        return WrapOptional(m, fieldExpr, coercion);
    }

    /// <summary>
    /// Renders a per-field coercion: a non-numeric field (<paramref name="coercion"/> is null) passes
    /// through unchanged; an optional numeric field maps the coercion (written against a bound <c>v</c>)
    /// over its <c>Option</c>; a non-optional numeric field returns the coercion directly (byte-identical
    /// to the pre-optional behaviour).
    /// </summary>
    private static string WrapOptional(Member m, string fieldExpr, string? coercion)
    {
        if (coercion is null)
        {
            return fieldExpr;
        }

        return m.Type.IsOptional ? $"{fieldExpr}.map(|v| {coercion})" : coercion;
    }

    /// <summary>True when a stored member carries a constant default (an initializer that is not derived).</summary>
    private static bool HasConstantDefault(Member m) => m.Initializer is not null;

    private static string? EnumExpectedRef(Member m, RustTypeMapper typeMapper) =>
        typeMapper.IsEnum(m.Type) ? m.Type.Name : null;
}
