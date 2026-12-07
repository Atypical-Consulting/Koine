using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The user-type slice of <see cref="TypeScriptEmitter"/>: value objects, entities (with their
/// branded ID type), and domain events. Mirrors the C# emitter's shape — immutable readonly
/// fields, a validating constructor whose invariants throw <c>DomainInvariantViolationError</c>,
/// derived (getter) members, structural <c>equals</c> for value objects, and identity <c>equals</c>
/// for entities — but renders idiomatic TypeScript.
/// </summary>
public sealed partial class TypeScriptEmitter
{
    // ----------------------------------------------------------------------
    // Value objects
    // ----------------------------------------------------------------------

    private EmittedFile EmitValueObject(TsEmitContext emit, ValueObjectDecl vo, string ns, TypeScriptTypeMapper typeMapper)
    {
        var name = TypeScriptNaming.ToPascalCase(vo.Name);
        var context = ContextOf(ns);
        var memberNames = new HashSet<string>(vo.Members.Select(m => m.Name), StringComparer.Ordinal);
        var ctorMembers = vo.Members.Where(m => !MemberAnalysis.IsDerived(m, memberNames)).ToList();
        var derived = vo.Members.Where(m => MemberAnalysis.IsDerived(m, memberNames)).ToList();
        var translator = new TypeScriptExpressionTranslator(emit.Index, vo.Members, emit.EnumMemberToType, typeMapper, context, regexMatchTimeoutMs: _options.RegexMatchTimeoutMs, specBodies: SpecBodiesFor(vo.Name, emit.Index));

        var sb = new StringBuilder();
        WriteDoc(sb, vo.Doc, "", vo.Deprecated);
        sb.Append("export class ").Append(name).Append(" extends ValueObject {\n");

        // Readonly fields (the constructor parameters ARE the immutable fields).
        foreach (Member m in ctorMembers)
        {
            WriteDoc(sb, m.Doc, Indent, m.Deprecated);
            sb.Append(Indent).Append("readonly ").Append(TypeScriptNaming.ToCamelCase(m.Name)).Append(FieldBang).Append(": ")
              .Append(typeMapper.Map(m.Type, context)).Append(";\n");
        }
        sb.Append('\n');

        WriteConstructor(sb, name, ctorMembers, vo.Invariants, translator, typeMapper, context);

        // Derived members as getters. The body is reconciled against the member's OWN declared type
        // (#1888) via the same TranslateReconciled the sibling call sites in this family already use —
        // including the DEFAULT-initializer half of the very `MemberAnalysis.IsDerived` split that routes
        // a member here (#1880). The getter's return type IS the declared type, so an `Int`-typed body on
        // a `Decimal` member emitted a bare `number` under a `Decimal` return type: a `tsc --strict`
        // TS2322. Rust closed this site at #961 (and #1329 for the optional-declared variant).
        foreach (Member m in derived)
        {
            sb.Append('\n');
            WriteDoc(sb, m.Doc, Indent, m.Deprecated);
            sb.Append(Indent).Append("get ").Append(TypeScriptNaming.ToCamelCase(m.Name)).Append("(): ")
              .Append(typeMapper.Map(m.Type, context)).Append(" {\n");
            if (RefOnly)
            {
                sb.Append(Indent).Append(Indent).Append(RefStubStatement).Append('\n');
            }
            else
            {
                sb.Append(Indent).Append(Indent).Append("return ")
                  .Append(translator.TranslateReconciled(m.Initializer!, EnumExpected(m, emit.Index, context), m.Type)).Append(";\n");
            }

            sb.Append(Indent).Append("}\n");
        }

        // A quantity gets unit-checked add/subtract + scalar multiply; a plain value object gets a
        // scalar `multiply` and/or additive `add` ONLY where the model actually uses them (R9),
        // mirroring the C# emitter's demand-driven operator generation.
        if (vo.IsQuantity)
        {
            WriteQuantityOps(sb, name, ctorMembers, emit.Index, context);
        }
        else
        {
            // This value object's full operator demand, resolved once from the analyzer's single-pass
            // model (#836): scalar multiply/divide factors, the `sum`-fold `IsSummable` flag, the plain
            // binary `+`/`-` ops, and the precomputed `add`-need union. `null` = this VO needs no
            // generated arithmetic, read null-safely below (matching PhpEmitter.EmitValueObject).
            var needs = emit.OperatorNeeds.GetValueOrDefault(vo.Name);

            if (needs is { MultiplyFactors.Count: > 0 } && ctorMembers.Any(m => m.Type.Name is "Int" or "Decimal"))
            {
                WriteScalarOp(sb, name, ctorMembers, "*");
            }

            // `divide` is the division dual of `multiply` (#879, follow-up to the C# emitter's #832):
            // demand-generated only where the model actually divides this value object by a scalar
            // (fee / 2), never emitted unconditionally.
            if (needs is { DivideFactors.Count: > 0 } && ctorMembers.Any(m => m.Type.Name is "Int" or "Decimal"))
            {
                WriteScalarOp(sb, name, ctorMembers, "/");
            }

            // `add` is demand-generated when the VO is folded with `sum` OR appears in a plain binary
            // `value + value` (#834) — the analyzer pre-computes that union as `needs.NeedsAdd` so the
            // emitter no longer recombines the additive-fold and binary-arithmetic maps itself (#836).
            // `subtract` is demand-generated purely from the plain binary `-` demand (`value - value`,
            // #834 — never generated for plain VOs before). The translator already lowers both call
            // sites to `.add(...)` / `.subtract(...)`; this emits the definitions.
            bool needsAdd = needs?.NeedsAdd ?? false;
            bool needsSub = needs is not null && needs.BinaryOps.Contains(BinaryOp.Sub);
            if (needsAdd)
            {
                WriteValueObjectAdditiveMethod(sb, name, ctorMembers, "add", "+");
            }
            if (needsSub)
            {
                WriteValueObjectAdditiveMethod(sb, name, ctorMembers, "subtract", "-");
            }
        }

        WriteEqualityComponents(sb, ctorMembers);
        sb.Append("}\n");

        return new EmittedFile(PathFor(ns, KindFolder.ValueObjects, name), Assemble(emit, ns, KindFolder.ValueObjects, sb.ToString(), name, vo.Span), Kind: KindForFolder(KindFolder.ValueObjects));
    }

    private void WriteConstructor(
        StringBuilder sb, string typeName, IReadOnlyList<Member> ctorMembers,
        IReadOnlyList<Invariant> invariants, TypeScriptExpressionTranslator translator, TypeScriptTypeMapper typeMapper,
        string? context)
    {
        var ordered = OrderCtorParams(ctorMembers).ToList();
        sb.Append(Indent).Append("constructor(");
        sb.Append(string.Join(", ", ordered.Select(m => FormatParam(m, typeMapper, translator, context))));
        sb.Append(") {\n");
        sb.Append(Indent).Append(Indent).Append("super();\n");

        if (RefOnly)
        {
            sb.Append(Indent).Append(Indent).Append(RefStubStatement).Append('\n');
            sb.Append(Indent).Append("}\n");
            return;
        }

        // A value object's invariants run in the constructor, where members are still the bare
        // parameters (not yet `this.` fields) — Parameter mode.
        WriteInvariantGuards(sb, typeName, invariants, translator, TypeScriptExpressionTranslator.NameMode.Parameter);
        foreach (Member m in ctorMembers)
        {
            WriteAssignment(sb, m);
        }

        sb.Append(Indent).Append("}\n");
    }

    private void WriteInvariantGuards(StringBuilder sb, string typeName, IReadOnlyList<Invariant> invariants,
        TypeScriptExpressionTranslator translator, TypeScriptExpressionTranslator.NameMode mode)
    {
        foreach (Invariant inv in invariants)
        {
            WriteGuard(sb, typeName, inv.Condition, inv.Message ?? SynthesizeMessage(), translator, mode);
        }
    }

    /// <summary>Emits a throwing guard: <c>if (!(cond)) throw new DomainInvariantViolationError(...)</c>.</summary>
    private void WriteGuard(StringBuilder sb, string typeName, Expr condition, string rule,
        TypeScriptExpressionTranslator translator, TypeScriptExpressionTranslator.NameMode mode)
    {
        var test = GuardTest(condition, translator, mode);
        sb.Append(Indent).Append(Indent).Append("if (").Append(test).Append(") {\n");
        sb.Append(Indent).Append(Indent).Append(Indent)
          .Append("throw new DomainInvariantViolationError('").Append(typeName).Append("', ")
          .Append(RuleLiteral(rule)).Append(");\n");
        sb.Append(Indent).Append(Indent).Append("}\n");
    }

    /// <summary>The TS test that is true when <paramref name="condition"/> is violated (shared by guards and validators).</summary>
    private static string GuardTest(Expr condition, TypeScriptExpressionTranslator translator, TypeScriptExpressionTranslator.NameMode mode) =>
        condition switch
        {
            GuardExpr guard => translator.Translate(guard.Condition, mode) + " && !(" + translator.Translate(guard.Body, mode) + ")",
            MatchExpr => "!(" + translator.Translate(condition, mode) + ")",
            _ => translator.TranslateNegated(condition, mode),
        };

    private void WriteAssignment(StringBuilder sb, Member m)
    {
        var field = TypeScriptNaming.ToCamelCase(m.Name);
        // Defensive copy of a collection argument (#2100), mirroring C#'s AppendCopyExpression: the
        // caller keeps no alias to the instance's backing collection. An optional one stays undefined.
        var copy = m.Type switch
        {
            { Name: ModelIndex.ListTypeName } => $"[...{field}]",
            { Name: ModelIndex.SetTypeName } => $"new Set({field})",
            { Name: ModelIndex.MapTypeName } => $"new Map({field})",
            _ => field,
        };
        if (copy != field && m.Type.IsOptional)
        {
            copy = $"{field} === undefined ? undefined : {copy}";
        }
        sb.Append(Indent).Append(Indent).Append("this.").Append(field).Append(" = ").Append(copy).Append(";\n");
    }

    private string FormatParam(Member m, TypeScriptTypeMapper typeMapper, TypeScriptExpressionTranslator translator, string? context)
    {
        var param = TypeScriptNaming.ToCamelCase(m.Name);
        var type = typeMapper.Map(m.Type, context);

        // A defaulted member keeps its default; an enum default is a member-object value. The default is
        // reconciled against the member's OWN declared type (#1880) — an `Int` literal on a `Decimal`
        // member is a real `tsc --strict` TS2322 without the widen — via the same TranslateReconciled
        // the sibling call sites in this family already route through (#1732/#1762/#1875).
        if (m.Initializer is not null)
        {
            return $"{param}: {type} = {translator.TranslateReconciled(m.Initializer, m.Type.Name, m.Type)}";
        }
        if (m.Type.IsOptional)
        {
            return $"{param}: {type} = undefined";
        }
        return $"{param}: {type}";
    }

    private void WriteEqualityComponents(StringBuilder sb, IReadOnlyList<Member> members)
    {
        if (RefOnly)
        {
            WriteRefStubMethod(sb, "protected equalityComponents(): readonly unknown[]");
            return;
        }

        sb.Append('\n');
        sb.Append(Indent).Append("protected equalityComponents(): readonly unknown[] {\n");
        sb.Append(Indent).Append(Indent).Append("return [");
        sb.Append(string.Join(", ", members.Select(m => "this." + TypeScriptNaming.ToCamelCase(m.Name))));
        sb.Append("];\n");
        sb.Append(Indent).Append("}\n");
    }

    /// <summary>
    /// A value object's scalar <c>multiply(factor)</c> / <c>divide(divisor)</c> method (e.g.
    /// <c>Money * quantity</c> or <c>fee / 2</c>): applies <paramref name="op"/> to every numeric field
    /// (a <c>Decimal</c> via the runtime op, a plain <c>Int</c> via JS <c>*</c>/<c>/</c> truncated toward
    /// zero to stay an integer — matching C#'s <c>(int)</c> cast and Python's/Rust's native truncation,
    /// see issue #938) and carries the rest unchanged. Both <c>Int</c> and <c>Decimal</c> scalars are a TS
    /// <c>number</c>. <paramref name="op"/> is the operator token (<c>"*"</c> or <c>"/"</c>); division adds a
    /// zero-divisor guard because JS <c>/</c> silently yields Infinity/NaN rather than throwing.
    /// </summary>
    private void WriteScalarOp(StringBuilder sb, string name, IReadOnlyList<Member> ctorMembers, string op)
    {
        bool isDiv = op == "/";
        var method = isDiv ? "divide" : "multiply";
        var param = isDiv ? "divisor" : "factor";

        if (RefOnly)
        {
            WriteRefStubMethod(sb, $"{method}({param}: number): {name}");
            return;
        }

        var numeric = new HashSet<string>(ctorMembers.Where(m => m.Type.Name is "Int" or "Decimal").Select(m => m.Name), StringComparer.Ordinal);
        var ordered = OrderCtorParams(ctorMembers).ToList();

        string Arg(Member m)
        {
            var field = "this." + TypeScriptNaming.ToCamelCase(m.Name);
            if (!numeric.Contains(m.Name))
            {
                return field;
            }
            // A Decimal scales/divides exactly via the runtime op; an Int field uses JS `*`/`/`,
            // truncated toward zero (matches C#/Python/Rust — issue #938).
            return m.Type.Name == "Decimal"
                ? $"{field}.{method}(new Decimal({param}.toString()))"
                : $"Math.trunc({field} {op} {param})";
        }

        sb.Append('\n');
        sb.Append(Indent).Append(method).Append('(').Append(param).Append(": number): ").Append(name).Append(" {\n");
        if (isDiv)
        {
            // JS `/` yields Infinity/NaN rather than throwing; an Int-only VO never hits the Decimal runtime's
            // own zero-guard, so guard once up front for both field shapes (matches the #933 divide output).
            sb.Append(Indent).Append(Indent).Append("if (").Append(param).Append(" === 0) {\n");
            sb.Append(Indent).Append(Indent).Append(Indent)
              .Append("throw new DomainInvariantViolationError('").Append(name).Append("', 'division by zero');\n");
            sb.Append(Indent).Append(Indent).Append("}\n");
        }
        sb.Append(Indent).Append(Indent).Append("return new ").Append(name).Append('(')
          .Append(string.Join(", ", ordered.Select(Arg))).Append(");\n");
        sb.Append(Indent).Append("}\n");
    }

    /// <summary>
    /// A value object's additive <c>add</c> / subtractive <c>subtract</c> method: combines numeric
    /// fields pairwise (a <c>Decimal</c> via its runtime <c>.add</c>/<c>.subtract</c>, an <c>Int</c> via
    /// the native <c>+</c>/<c>-</c>) and carries the rest from <c>this</c>. Shared by the <c>sum</c>-fold
    /// path (<c>add</c>) and the plain binary <c>value + value</c> / <c>value - value</c> path (#834).
    /// <paramref name="method"/> is both the emitted TS method name and the runtime <c>Decimal</c>
    /// method; <paramref name="op"/> is the native <c>Int</c> operator.
    /// </summary>
    private void WriteValueObjectAdditiveMethod(StringBuilder sb, string name, IReadOnlyList<Member> ctorMembers, string method, string op)
    {
        if (RefOnly)
        {
            WriteRefStubMethod(sb, $"{method}(other: {name}): {name}");
            return;
        }

        var numeric = new HashSet<string>(ctorMembers.Where(m => m.Type.Name is "Int" or "Decimal").Select(m => m.Name), StringComparer.Ordinal);
        var ordered = OrderCtorParams(ctorMembers).ToList();

        string Arg(Member m)
        {
            var field = "this." + TypeScriptNaming.ToCamelCase(m.Name);
            var rightField = "other." + TypeScriptNaming.ToCamelCase(m.Name);
            if (!numeric.Contains(m.Name))
            {
                return field;
            }
            return m.Type.Name == "Decimal" ? $"{field}.{method}({rightField})" : $"{field} {op} {rightField}";
        }

        sb.Append('\n');
        sb.Append(Indent).Append(method).Append("(other: ").Append(name).Append("): ").Append(name).Append(" {\n");
        sb.Append(Indent).Append(Indent).Append("return new ").Append(name).Append('(')
          .Append(string.Join(", ", ordered.Select(Arg))).Append(");\n");
        sb.Append(Indent).Append("}\n");
    }

    /// <summary>A quantity's unit-checked <c>add</c>/<c>subtract</c> and scalar <c>multiply</c>/<c>divide</c>.</summary>
    private void WriteQuantityOps(StringBuilder sb, string name, IReadOnlyList<Member> ctorMembers, ModelIndex index, string? context)
    {
        Member? amount = ctorMembers.FirstOrDefault(m => m.Type.Name == "Decimal" && !m.Type.IsOptional);
        Member? unit = ctorMembers.FirstOrDefault(m => index.Classify(m.Type.Qualifier ?? context, m.Type.Name) == TypeKind.Enum && !m.Type.IsOptional);
        if (amount is null || unit is null)
        {
            return;
        }

        if (RefOnly)
        {
            WriteRefStubMethod(sb, $"add(other: {name}): {name}");
            WriteRefStubMethod(sb, $"subtract(other: {name}): {name}");
            WriteRefStubMethod(sb, $"multiply(factor: number): {name}");
            WriteRefStubMethod(sb, $"divide(divisor: number): {name}");
            return;
        }

        var amt = TypeScriptNaming.ToCamelCase(amount.Name);
        var u = TypeScriptNaming.ToCamelCase(unit.Name);
        var ordered = OrderCtorParams(ctorMembers).ToList();

        string Construct(string amtExpr, string unitExpr) =>
            $"new {name}(" + string.Join(", ", ordered.Select(m =>
                ReferenceEquals(m, amount) ? amtExpr : ReferenceEquals(m, unit) ? unitExpr : "undefined as never")) + ")";

        foreach (var (method, verb, op) in new[] { ("add", "add", "add"), ("subtract", "subtract", "subtract") })
        {
            sb.Append('\n');
            sb.Append(Indent).Append(method).Append("(other: ").Append(name).Append("): ").Append(name).Append(" {\n");
            sb.Append(Indent).Append(Indent).Append("if (this.").Append(u).Append(" !== other.").Append(u).Append(") {\n");
            sb.Append(Indent).Append(Indent).Append(Indent).Append("throw new DomainInvariantViolationError('").Append(name)
              .Append("', 'cannot ").Append(verb).Append(" quantities of different units');\n");
            sb.Append(Indent).Append(Indent).Append("}\n");
            sb.Append(Indent).Append(Indent).Append("return ")
              .Append(Construct($"this.{amt}.{op}(other.{amt})", $"this.{u}")).Append(";\n");
            sb.Append(Indent).Append("}\n");
        }

        sb.Append('\n');
        sb.Append(Indent).Append("multiply(factor: number): ").Append(name).Append(" {\n");
        sb.Append(Indent).Append(Indent).Append("return ")
          .Append(Construct($"this.{amt}.multiply(new Decimal(factor.toString()))", $"this.{u}")).Append(";\n");
        sb.Append(Indent).Append("}\n");

        sb.Append('\n');
        sb.Append(Indent).Append("divide(divisor: number): ").Append(name).Append(" {\n");
        // Guard up front, mirroring WriteScalarOp's isDiv guard: without it, the thrown
        // DomainInvariantViolationError carries the generic 'Decimal' runtime type name instead of
        // this quantity's own, diverging from the plain-VO divide's error identity.
        sb.Append(Indent).Append(Indent).Append("if (divisor === 0) {\n");
        sb.Append(Indent).Append(Indent).Append(Indent)
          .Append("throw new DomainInvariantViolationError('").Append(name).Append("', 'division by zero');\n");
        sb.Append(Indent).Append(Indent).Append("}\n");
        sb.Append(Indent).Append(Indent).Append("return ")
          .Append(Construct($"this.{amt}.divide(new Decimal(divisor.toString()))", $"this.{u}")).Append(";\n");
        sb.Append(Indent).Append("}\n");
    }

    // ----------------------------------------------------------------------
    // Entities (+ branded ID)
    // ----------------------------------------------------------------------

    private EmittedFile EmitEntity(TsEmitContext emit, EntityDecl entity, string ns, bool isRoot, TypeScriptTypeMapper typeMapper, bool isVersioned = false)
    {
        var name = TypeScriptNaming.ToPascalCase(entity.Name);
        var idName = TypeScriptNaming.ToPascalCase(entity.IdentityName);
        var context = ContextOf(ns);
        var memberNames = new HashSet<string>(entity.Members.Select(m => m.Name), StringComparer.Ordinal);
        var scopeMembers = entity.Members.Append(new Member("id", new TypeRef(entity.IdentityName), null)).ToList();
        var translator = new TypeScriptExpressionTranslator(emit.Index, scopeMembers, emit.EnumMemberToType, typeMapper, context, regexMatchTimeoutMs: _options.RegexMatchTimeoutMs, specBodies: SpecBodiesFor(entity.Name, emit.Index));

        var ctorMembers = entity.Members.Where(m => !MemberAnalysis.IsDerived(m, memberNames)).ToList();
        var derived = entity.Members.Where(m => MemberAnalysis.IsDerived(m, memberNames)).ToList();
        var mutated = MutatedFields(entity);

        var sb = new StringBuilder();
        WriteDoc(sb, entity.Doc, "", entity.Deprecated);
        sb.Append("export class ").Append(name);
        if (isRoot)
        {
            sb.Append(" implements AggregateRoot<").Append(idName).Append('>');   // #2101
        }
        sb.Append(" {\n");

        // Identity, then member fields. A mutated field is not `readonly`.
        sb.Append(Indent).Append("readonly id").Append(FieldBang).Append(": ").Append(idName).Append(";\n");
        foreach (Member m in ctorMembers)
        {
            WriteDoc(sb, m.Doc, Indent, m.Deprecated);
            sb.Append(Indent).Append(mutated.Contains(m.Name) ? "" : "readonly ")
              .Append(TypeScriptNaming.ToCamelCase(m.Name)).Append(FieldBang).Append(": ").Append(typeMapper.Map(m.Type, context)).Append(";\n");
        }
        if (isVersioned)
        {
            // Optimistic concurrency (#2102): the repository compares `version` on a state-changing save
            // and advances it; callers never set it directly.
            sb.Append(Indent).Append("private _version = 0;\n");
        }
        sb.Append('\n');

        // Constructor: id first, then ordered members. Private when a factory funnels creation.
        var ordered = OrderCtorParams(ctorMembers).ToList();
        var access = entity.Factories.Count > 0 ? "private " : "";
        sb.Append(Indent).Append(access).Append("constructor(id: ").Append(idName);
        foreach (Member m in ordered)
        {
            sb.Append(", ").Append(FormatParam(m, typeMapper, translator, context));
        }
        sb.Append(") {\n");
        if (RefOnly)
        {
            sb.Append(Indent).Append(Indent).Append(RefStubStatement).Append('\n');
            sb.Append(Indent).Append("}\n");
        }
        else
        {
            sb.Append(Indent).Append(Indent).Append("this.id = id;\n");
            foreach (Member m in ctorMembers)
            {
                WriteAssignment(sb, m);
            }
            if (entity.Invariants.Count > 0)
            {
                sb.Append(Indent).Append(Indent).Append("this.checkInvariants();\n");
            }
            sb.Append(Indent).Append("}\n");
        }

        if (isVersioned)
        {
            sb.Append('\n');
            sb.Append(Indent).Append("/** The optimistic-concurrency version; a repository rejects a stale write. */\n");
            sb.Append(Indent).Append("get version(): number {\n");
            sb.Append(Indent).Append(Indent).Append("return this._version;\n");
            sb.Append(Indent).Append("}\n\n");
            sb.Append(Indent).Append("/** Advances the version after a successful save; called by the repository. */\n");
            sb.Append(Indent).Append("advanceVersion(): void {\n");
            sb.Append(Indent).Append(Indent).Append("this._version += 1;\n");
            sb.Append(Indent).Append("}\n");
        }

        // Shared invariant check.
        if (entity.Invariants.Count > 0)
        {
            if (RefOnly)
            {
                WriteRefStubMethod(sb, "private checkInvariants(): void");
            }
            else
            {
                sb.Append('\n');
                sb.Append(Indent).Append("private checkInvariants(): void {\n");
                WriteInvariantGuards(sb, name, entity.Invariants, translator, TypeScriptExpressionTranslator.NameMode.Property);
                sb.Append(Indent).Append("}\n");
            }
        }

        // Derived members. Reconciled against the member's OWN declared type (#1888) — the entity half of
        // the same fix applied to a value object's derived getter above, and the sibling half of the
        // `MemberAnalysis.IsDerived` split whose stored-default arm #1880 closed.
        foreach (Member m in derived)
        {
            sb.Append('\n');
            WriteDoc(sb, m.Doc, Indent, m.Deprecated);
            sb.Append(Indent).Append("get ").Append(TypeScriptNaming.ToCamelCase(m.Name)).Append("(): ")
              .Append(typeMapper.Map(m.Type, context)).Append(" {\n");
            if (RefOnly)
            {
                sb.Append(Indent).Append(Indent).Append(RefStubStatement).Append('\n');
            }
            else
            {
                sb.Append(Indent).Append(Indent).Append("return ").Append(translator.TranslateReconciled(m.Initializer!, EnumExpected(m, emit.Index, context), m.Type)).Append(";\n");
            }

            sb.Append(Indent).Append("}\n");
        }

        // Domain-event recording (when any command or factory emits events). The collection
        // is exposed read-only via the `domainEvents` getter; `clearDomainEvents()` drains it
        // after dispatch — the idiomatic-TS analogue of the C# aggregate's `DomainEvents`.
        if (EmitsEvents(entity))
        {
            sb.Append('\n');
            sb.Append(Indent).Append("private readonly _domainEvents: DomainEvent[] = [];\n");
            if (RefOnly)
            {
                WriteRefStubMethod(sb, "get domainEvents(): readonly DomainEvent[]");
                WriteRefStubMethod(sb, "clearDomainEvents(): void");
            }
            else
            {
                sb.Append(Indent).Append("get domainEvents(): readonly DomainEvent[] {\n");
                sb.Append(Indent).Append(Indent).Append("return this._domainEvents;\n");
                sb.Append(Indent).Append("}\n");
                sb.Append(Indent).Append("clearDomainEvents(): void {\n");
                sb.Append(Indent).Append(Indent).Append("this._domainEvents.length = 0;\n");
                sb.Append(Indent).Append("}\n");
            }
        }

        // Integration-event recording (R19): a command's `publish` records a published-language
        // contract on a SEPARATE collection from the domain events above — the two have distinct
        // delivery (in-process dispatch vs. the transactional outbox), so they are never merged.
        // Element type is `object`, matching this emitter's own published-language convention at the
        // outbox seam (`enqueue(integrationEvent: object)`): TS emits no nominal integration-event
        // marker for the event classes to declare, so a narrower annotation would be fiction.
        if (PublishesEvents(entity))
        {
            sb.Append('\n');
            sb.Append(Indent).Append("private readonly _integrationEvents: object[] = [];\n");
            if (RefOnly)
            {
                WriteRefStubMethod(sb, "get integrationEvents(): readonly object[]");
                WriteRefStubMethod(sb, "clearIntegrationEvents(): void");
            }
            else
            {
                sb.Append(Indent).Append("get integrationEvents(): readonly object[] {\n");
                sb.Append(Indent).Append(Indent).Append("return this._integrationEvents;\n");
                sb.Append(Indent).Append("}\n");
                sb.Append(Indent).Append("clearIntegrationEvents(): void {\n");
                sb.Append(Indent).Append(Indent).Append("this._integrationEvents.length = 0;\n");
                sb.Append(Indent).Append("}\n");
            }
        }

        // Commands.
        foreach (CommandDecl cmd in entity.Commands)
        {
            WriteCommand(sb, entity, cmd, translator, typeMapper, emit.Index, context);
        }

        // Factories.
        foreach (FactoryDecl factory in entity.Factories)
        {
            WriteFactory(sb, entity, name, idName, factory, ctorMembers, translator, typeMapper, emit.Index, context);
        }

        // Identity equality.
        if (RefOnly)
        {
            WriteRefStubMethod(sb, $"equals(other: {name} | undefined): boolean");
        }
        else
        {
            sb.Append('\n');
            sb.Append(Indent).Append("equals(other: ").Append(name).Append(" | undefined): boolean {\n");
            sb.Append(Indent).Append(Indent).Append("return other !== undefined && this.id.equals(other.id);\n");
            sb.Append(Indent).Append("}\n");
        }

        sb.Append("}\n");

        return new EmittedFile(PathFor(ns, isRoot ? KindFolder.Root : KindFolder.Entities, name),
            Assemble(emit, ns, isRoot ? KindFolder.Root : KindFolder.Entities, sb.ToString(), name, entity.Span),
            Kind: KindForFolder(isRoot ? KindFolder.Root : KindFolder.Entities));
    }

    private void WriteCommand(StringBuilder sb, EntityDecl entity, CommandDecl cmd, TypeScriptExpressionTranslator translator, TypeScriptTypeMapper typeMapper, ModelIndex index, string? context)
    {
        var name = TypeScriptNaming.ToCamelCase(cmd.Name);
        var entityName = TypeScriptNaming.ToPascalCase(entity.Name);
        var paramList = string.Join(", ", cmd.Parameters.Select(p =>
            $"{TypeScriptNaming.ToCamelCase(p.Name)}: {typeMapper.Map(p.Type, context)}"));
        var returnType = cmd.ReturnType is { } rt ? typeMapper.Map(rt, context) : "void";

        sb.Append('\n');
        WriteDoc(sb, cmd.Doc, Indent);
        sb.Append(Indent).Append(name).Append('(').Append(paramList).Append("): ").Append(returnType).Append(" {\n");

        if (RefOnly)
        {
            sb.Append(Indent).Append(Indent).Append(RefStubStatement).Append('\n');
            sb.Append(Indent).Append("}\n");
            return;
        }

        foreach (Param p in cmd.Parameters)
        {
            translator.PushLocal(p.Name, p.Type);
        }

        var requires = cmd.Body.OfType<RequiresClause>().ToList();
        var transitions = cmd.Body.OfType<Transition>().ToList();
        var emits = cmd.Body.OfType<EmitClause>().ToList();
        var publishes = cmd.Body.OfType<PublishClause>().ToList();
        ResultClause? result = cmd.Body.OfType<ResultClause>().FirstOrDefault();

        foreach (RequiresClause req in requires)
        {
            WriteGuard(sb, entityName, req.Condition, req.Message ?? SynthesizeMessage(), translator, TypeScriptExpressionTranslator.NameMode.Property);
        }

        // A transition assigns STRAIGHT INTO the target member's declared slot, so its value is
        // reconciled against that member's declared type (#1887) through the same TranslateReconciled
        // every sibling call site in this family already uses — the factory's explicit `field -> expr`
        // initialization (#1732), the `result` expression and the emit/publish payload (#1875), the
        // member default initializer (#1880) and the derived-member body (#1888). An `Int`-typed value
        // on a `Decimal`-declared member previously emitted a bare `this.amount = 5;` into an
        // `amount: Decimal` field: a `tsc --strict` TS2322. Rust closed this same site at #1511.
        var requiresConds = new HashSet<string>(
            requires.Select(r => translator.TranslateNegated(r.Condition)), StringComparer.Ordinal);
        foreach (Transition tr in transitions)
        {
            Member? fm = entity.Members.FirstOrDefault(m => m.Name == tr.Field);
            var expectedEnum = fm is not null && index.Classify(fm.Type.Qualifier ?? context, fm.Type.Name) == TypeKind.Enum
                ? fm.Type.Name : null;
            // #2103: a state machine on this field guards the (literal) target's reachability, unless the
            // guard is a single source check an explicit `requires` already states.
            if (expectedEnum is not null
                && BuildStateMachineConditions(entity, tr, expectedEnum, translator, index, cmd.Parameters, context) is { } conds
                && !(conds.Count == 1 && requiresConds.Contains(conds[0].Negated)))
            {
                var field = TypeScriptNaming.ToCamelCase(tr.Field);
                var target = ((IdentifierExpr)tr.Value).Name;
                sb.Append(Indent).Append(Indent).Append("if (").Append(string.Join(" && ", conds.Select(c => c.Negated))).Append(") {\n");
                sb.Append(Indent).Append(Indent).Append(Indent).Append("throw new DomainInvariantViolationError('").Append(entityName)
                  .Append("', 'illegal transition of ").Append(field).Append(" to ").Append(target).Append("');\n");
                sb.Append(Indent).Append(Indent).Append("}\n");
            }

            var value = fm is not null
                ? translator.TranslateReconciled(tr.Value, expectedEnum, fm.Type)
                : translator.Translate(tr.Value, expectedEnum);
            sb.Append(Indent).Append(Indent).Append("this.").Append(TypeScriptNaming.ToCamelCase(tr.Field))
              .Append(" = ").Append(value).Append(";\n");
        }

        // Translate the result FIRST, in the same scope as the emit payloads, so the emit builder
        // can substitute it. If the same value also appears as a WHOLE emit argument it is hoisted
        // into a single `const __result` computed once — mirroring the C# emitter. The whole-argument
        // rule is <see cref="ResultHoist.ShouldSubstitute"/>'s — exact, not a substring of the
        // rendered statement — so a sibling argument that merely shares a prefix (e.g. `this.taxRate`
        // vs a `this.tax` result) is left intact.
        //
        // Widen the result expression toward the command's declared return type (#1511) — an
        // Int-inferred `result` against a `: Decimal` return would otherwise emit an uncoerced
        // `return this.tax;` that tsc --strict rejects. Reuses the same TranslateReconciled decision
        // the factory-ctor-arg (#1732) and event-payload (below, #1875) call sites already apply.
        string? resultExpr = result is not null
            ? cmd.ReturnType is { } returnDecl
                ? translator.TranslateReconciled(result.Value, cmd.ReturnType?.Name, returnDecl)
                : translator.Translate(result.Value, cmd.ReturnType?.Name)
            : null;

        // Members are `this.`-qualified, so only a parameter can collide with the hoisted local (#1857).
        var hoistLocal = ResultHoist.LocalName(cmd.Parameters.SelectMany(p => new[] { p.Name, TypeScriptNaming.ToCamelCase(p.Name) }));

        // Domain events are recorded while parameters are still in scope (their payloads may
        // reference parameters), but rendered AFTER the post-mutation invariant re-check so an
        // invalid state throws before any event is recorded — mirroring the C# emitter's order.
        var emitStatements = emits.Select(e => BuildEmitStatement(e, translator, index, "this.", context, resultExpr, hoistLocal)).ToList();

        // Publish payloads translate in the SAME scope, for the same reason (they may reference the
        // command's parameters), and render right after the emits (R19). They join the SAME `__result`
        // hoist: a non-deterministic expression such as `now` must be evaluated ONCE per command, so an
        // `emit` and a `publish` of the same expression record the identical instant — mirroring C#.
        var publishStatements = publishes.Select(p => BuildPublishStatement(p, translator, index, context, resultExpr, hoistLocal)).ToList();
        bool hoistResult = emitStatements.Any(s => s.Hoisted) || publishStatements.Any(s => s.Hoisted);

        foreach (Param p in cmd.Parameters)
        {
            translator.PopLocal(p.Name);
        }

        if (transitions.Count > 0 && entity.Invariants.Count > 0)
        {
            sb.Append(Indent).Append(Indent).Append("this.checkInvariants();\n");
        }

        // Compute the hoisted result (once) BEFORE the events so an emit payload can carry the
        // same value without recomputing it.
        if (hoistResult)
        {
            sb.Append(Indent).Append(Indent).Append("const ").Append(hoistLocal)
              .Append(" = ").Append(resultExpr).Append(";\n");
        }

        foreach (var stmt in emitStatements)
        {
            sb.Append(Indent).Append(Indent).Append(stmt.Text).Append('\n');
        }

        // …then the integration events leaving the context, so the recording order reads inside-out.
        foreach (var stmt in publishStatements)
        {
            sb.Append(Indent).Append(Indent).Append(stmt.Text).Append('\n');
        }

        if (resultExpr is not null)
        {
            sb.Append(Indent).Append(Indent).Append("return ")
              .Append(hoistResult ? hoistLocal : resultExpr).Append(";\n");
        }

        sb.Append(Indent).Append("}\n");
    }

    /// <summary>One legal source of a transition: the positive reachability check and its negation.</summary>
    private readonly record struct StateSource(string Positive, string Negated);

    /// <summary>
    /// The legal-source checks for a literal transition target, from the entity's <c>states</c> rules
    /// (mirrors the C# emitter's <c>BuildStateMachineConditions</c>); <c>null</c> when the field has no
    /// state machine or the target is dynamic.
    /// </summary>
    private static List<StateSource>? BuildStateMachineConditions(
        EntityDecl entity, Transition tr, string enumType, TypeScriptExpressionTranslator translator,
        ModelIndex index, IReadOnlyList<Param> commandParams, string? context)
    {
        StatesDecl? states = entity.States.FirstOrDefault(s => s.Field == tr.Field);
        if (states is null || tr.Value is not IdentifierExpr stateRef
            || !index.EnumsDeclaring(context, stateRef.Name).Contains(enumType))
        {
            return null;
        }

        var sources = states.Rules.Where(r => r.To.Contains(stateRef.Name)).ToList();
        if (sources.Count == 0)
        {
            return null;
        }

        var prop = "this." + TypeScriptNaming.ToCamelCase(tr.Field);
        var enumName = TypeScriptNaming.ToPascalCase(enumType);

        // A rule guard is validated against entity members only: render it with the command's
        // parameters out of scope so a same-named parameter cannot shadow the member.
        foreach (Param p in commandParams)
        {
            translator.PopLocal(p.Name);
        }

        var conditions = sources.Select(r =>
        {
            var from = $"{enumName}.{TypeScriptNaming.ToPascalCase(r.From)}";
            var src = $"{prop} === {from}";
            if (r.Guard is null)
            {
                return new StateSource(src, $"{prop} !== {from}");
            }

            var positive = $"{src} && {translator.Translate(r.Guard)}";
            return new StateSource(positive, $"!({positive})");
        }).ToList();

        foreach (Param p in commandParams)
        {
            translator.PushLocal(p.Name, p.Type);
        }

        return conditions;
    }

    private void WriteFactory(StringBuilder sb, EntityDecl entity, string name, string idName, FactoryDecl factory,
        IReadOnlyList<Member> ctorMembers, TypeScriptExpressionTranslator translator, TypeScriptTypeMapper typeMapper, ModelIndex index,
        string? context)
    {
        var methodName = TypeScriptNaming.ToCamelCase(factory.Name);
        var paramList = string.Join(", ", factory.Parameters.Select(p =>
            $"{TypeScriptNaming.ToCamelCase(p.Name)}: {typeMapper.Map(p.Type, context)}"));

        sb.Append('\n');
        WriteDoc(sb, factory.Doc, Indent);
        sb.Append(Indent).Append("static ").Append(methodName).Append('(').Append(paramList).Append("): ").Append(name).Append(" {\n");

        if (RefOnly)
        {
            sb.Append(Indent).Append(Indent).Append(RefStubStatement).Append('\n');
            sb.Append(Indent).Append("}\n");
            return;
        }

        translator.PushLocal("id", new TypeRef(entity.IdentityName));
        foreach (Param p in factory.Parameters)
        {
            translator.PushLocal(p.Name, p.Type);
        }

        // Identity. By default generate client-side (`<Id>New()`). When the factory supplies it as an
        // explicit identity-typed parameter (#324), bind `id` to that parameter instead of generating:
        // omit when the parameter is already named `id`; otherwise alias it (`const id = bookId;`).
        FactoryIdBinding idBinding = FactoryIdBinding.ResolveFactoryId(entity, factory, TypeScriptNaming.ToCamelCase);
        switch (idBinding.Source)
        {
            case FactoryIdSource.Generate:
                sb.Append(Indent).Append(Indent).Append("const id = ").Append(idName).Append("New();\n");
                break;
            case FactoryIdSource.Alias:
                sb.Append(Indent).Append(Indent).Append("const id = ").Append(idBinding.AliasFrom).Append(";\n");
                break;
            case FactoryIdSource.ParamProvidesIdDirectly:
                // The `id` parameter already provides the local — emit nothing.
                break;
        }

        foreach (RequiresClause req in factory.Body.OfType<RequiresClause>())
        {
            // Inside a static factory the guard refers to parameters/`id` (no `this`); reuse the
            // guard renderer but it will reference `this.*` only for members, which a factory's
            // requires must not do — Koine validates that, so parameters/id render verbatim.
            WriteGuard(sb, name, req.Condition, req.Message ?? SynthesizeMessage(), translator, TypeScriptExpressionTranslator.NameMode.Property);
        }

        // Build the all-args constructor call: an explicit `field <- value` init wins; otherwise a
        // same-named factory parameter auto-binds (R8.2) — matching type shape and never binding an
        // optional parameter into a non-optional member (MemberAnalysis.AutoBinds) — then a member's
        // own default, then undefined for an optional field, and finally `undefined as never` for a
        // required field with no source (already flagged upstream).
        var inits = factory.Body.OfType<Initialization>().ToDictionary(i => i.Field, i => i.Value);
        var ordered = OrderCtorParams(ctorMembers).ToList();
        var args = new List<string> { "id" };
        foreach (Member m in ordered)
        {
            if (inits.TryGetValue(m.Name, out Expr? value))
            {
                args.Add(translator.TranslateReconciled(value, EnumExpected(m, index, context), m.Type));
            }
            else if (factory.Parameters.Any(p => MemberAnalysis.AutoBinds(p, m)))
            {
                args.Add(TypeScriptNaming.ToCamelCase(m.Name));
            }
            else if (m.Initializer is not null)
            {
                // Reconciled against the member's declared type exactly like the explicit-init branch
                // above (#1880) — the fallback fed a bare `number` into a `Decimal` parameter (TS2345).
                args.Add(translator.TranslateReconciled(m.Initializer, m.Type.Name, m.Type));
            }
            else if (m.Type.IsOptional)
            {
                args.Add("undefined");
            }
            else
            {
                args.Add("undefined as never");
            }
        }

        // Creation events (payloads may reference `id` and parameters, so build them before
        // those locals leave scope) record onto the freshly-constructed instance.
        var emits = factory.Body.OfType<EmitClause>().ToList();
        // Factories have no `result` clause, so there is nothing to hoist — take the text only.
        var emitStatements = emits.Select(e => BuildEmitStatement(e, translator, index, "instance.", context).Text).ToList();

        translator.PopLocal("id");
        foreach (Param p in factory.Parameters)
        {
            translator.PopLocal(p.Name);
        }

        if (emitStatements.Count > 0)
        {
            sb.Append(Indent).Append(Indent).Append("const instance = new ").Append(name).Append('(').Append(string.Join(", ", args)).Append(");\n");
            foreach (var stmt in emitStatements)
            {
                sb.Append(Indent).Append(Indent).Append(stmt).Append('\n');
            }
            sb.Append(Indent).Append(Indent).Append("return instance;\n");
        }
        else
        {
            sb.Append(Indent).Append(Indent).Append("return new ").Append(name).Append('(').Append(string.Join(", ", args)).Append(");\n");
        }
        sb.Append(Indent).Append("}\n");
    }

    // ----------------------------------------------------------------------
    // Branded ID types
    // ----------------------------------------------------------------------

    private EmittedFile EmitIdType(TsEmitContext emit, string idRaw, string ns, IdentityStrategy strategy, string? backing)
    {
        var idName = TypeScriptNaming.ToPascalCase(idRaw);
        var backingType = strategy switch
        {
            IdentityStrategy.Sequence => "number",
            IdentityStrategy.Natural => backing == "Int" ? "number" : "string",
            _ => "string"
        };
        var validates = strategy == IdentityStrategy.Natural && backingType == "string";

        var sb = new StringBuilder();
        WriteDoc(sb, "A strongly-typed, branded identity value object.", "");

        // The branded primitive: cannot be confused with a plain primitive.
        sb.Append("export class ").Append(idName).Append(" extends ValueObject {\n");
        sb.Append(Indent).Append("readonly value").Append(FieldBang).Append(": ").Append(backingType).Append(";\n\n");

        if (RefOnly)
        {
            sb.Append(Indent).Append("constructor(value: ").Append(backingType).Append(") {\n");
            sb.Append(Indent).Append(Indent).Append("super();\n");
            sb.Append(Indent).Append(Indent).Append(RefStubStatement).Append('\n');
            sb.Append(Indent).Append("}\n\n");
            sb.Append(Indent).Append("protected equalityComponents(): readonly unknown[] {\n");
            sb.Append(Indent).Append(Indent).Append(RefStubStatement).Append('\n');
            sb.Append(Indent).Append("}\n");
            sb.Append("}\n\n");

            if (strategy == IdentityStrategy.Guid)
            {
                sb.Append("/** Generates a fresh ").Append(idName).Append(" (a random UUID). */\n");
                sb.Append("export function ").Append(idName).Append("New(): ").Append(idName).Append(" {\n");
                sb.Append(Indent).Append(RefStubStatement).Append('\n');
                sb.Append("}\n");
            }

            return new EmittedFile(PathFor(ns, KindFolder.ValueObjects, idName), Assemble(emit, ns, KindFolder.ValueObjects, sb.ToString()), Kind: KindForFolder(KindFolder.ValueObjects));
        }

        sb.Append(Indent).Append("constructor(value: ").Append(backingType).Append(") {\n");
        sb.Append(Indent).Append(Indent).Append("super();\n");
        if (validates)
        {
            sb.Append(Indent).Append(Indent).Append("if (value.trim().length === 0) {\n");
            sb.Append(Indent).Append(Indent).Append(Indent)
              .Append("throw new DomainInvariantViolationError('").Append(idName).Append("', 'identity value cannot be blank');\n");
            sb.Append(Indent).Append(Indent).Append("}\n");
        }
        sb.Append(Indent).Append(Indent).Append("this.value = value;\n");
        sb.Append(Indent).Append("}\n\n");

        sb.Append(Indent).Append("protected equalityComponents(): readonly unknown[] {\n");
        sb.Append(Indent).Append(Indent).Append("return [this.value];\n");
        sb.Append(Indent).Append("}\n");
        sb.Append("}\n\n");

        // A Guid identity is generated client-side; sequence/natural keys are supplied externally.
        if (strategy == IdentityStrategy.Guid)
        {
            sb.Append("/** Generates a fresh ").Append(idName).Append(" (a random UUID). */\n");
            sb.Append("export function ").Append(idName).Append("New(): ").Append(idName).Append(" {\n");
            sb.Append(Indent).Append("return new ").Append(idName).Append("(crypto.randomUUID());\n");
            sb.Append("}\n");
        }

        return new EmittedFile(PathFor(ns, KindFolder.ValueObjects, idName), Assemble(emit, ns, KindFolder.ValueObjects, sb.ToString()), Kind: KindForFolder(KindFolder.ValueObjects));
    }

    // ----------------------------------------------------------------------
    // Domain events (immutable readonly records with an occurredOn timestamp)
    // ----------------------------------------------------------------------

    private EmittedFile EmitEvent(TsEmitContext emit, EventDecl ev, string ns, TypeScriptTypeMapper typeMapper)
    {
        var name = TypeScriptNaming.ToPascalCase(ev.Name);
        var context = ContextOf(ns);
        var memberNames = new HashSet<string>(ev.Members.Select(m => m.Name), StringComparer.Ordinal);
        var ctorMembers = ev.Members.Where(m => !MemberAnalysis.IsDerived(m, memberNames)).ToList();
        var derived = ev.Members.Where(m => MemberAnalysis.IsDerived(m, memberNames)).ToList();
        var translator = new TypeScriptExpressionTranslator(emit.Index, ev.Members, emit.EnumMemberToType, typeMapper, context, regexMatchTimeoutMs: _options.RegexMatchTimeoutMs);

        var sb = new StringBuilder();
        WriteDoc(sb, ev.Doc, "", ev.Deprecated);
        sb.Append("export class ").Append(name).Append(" {\n");

        foreach (Member m in ctorMembers)
        {
            WriteDoc(sb, m.Doc, Indent, m.Deprecated);
            sb.Append(Indent).Append("readonly ").Append(TypeScriptNaming.ToCamelCase(m.Name)).Append(FieldBang).Append(": ")
              .Append(typeMapper.Map(m.Type, context)).Append(";\n");
        }
        sb.Append(Indent).Append("readonly occurredOn").Append(FieldBang).Append(": Instant;\n\n");

        var ordered = OrderCtorParams(ctorMembers).ToList();
        sb.Append(Indent).Append("constructor(");
        sb.Append(string.Join(", ", ordered.Select(m => $"{TypeScriptNaming.ToCamelCase(m.Name)}: {typeMapper.Map(m.Type, context)}")));
        sb.Append(ordered.Count > 0 ? ", " : "").Append("occurredOn: Instant = Instant.now()) {\n");
        if (RefOnly)
        {
            sb.Append(Indent).Append(Indent).Append(RefStubStatement).Append('\n');
        }
        else
        {
            foreach (Member m in ctorMembers)
            {
                WriteAssignment(sb, m);
            }
            sb.Append(Indent).Append(Indent).Append("this.occurredOn = occurredOn;\n");
        }

        sb.Append(Indent).Append("}\n");

        // Derived members are computed getters, as on the C# reference emitter (#1899) -- previously
        // dropped silently. Same reconciled-getter shape as a value object's derived member.
        foreach (Member m in derived)
        {
            sb.Append('\n');
            WriteDoc(sb, m.Doc, Indent, m.Deprecated);
            sb.Append(Indent).Append("get ").Append(TypeScriptNaming.ToCamelCase(m.Name)).Append("(): ")
              .Append(typeMapper.Map(m.Type, context)).Append(" {\n");
            if (RefOnly)
            {
                sb.Append(Indent).Append(Indent).Append(RefStubStatement).Append('\n');
            }
            else
            {
                sb.Append(Indent).Append(Indent).Append("return ")
                  .Append(translator.TranslateReconciled(m.Initializer!, EnumExpected(m, emit.Index, context), m.Type)).Append(";\n");
            }

            sb.Append(Indent).Append("}\n");
        }

        sb.Append("}\n");

        return new EmittedFile(PathFor(ns, KindFolder.Events, name), Assemble(emit, ns, KindFolder.Events, sb.ToString(), name, ev.Span), Kind: KindForFolder(KindFolder.Events));
    }

    // ----------------------------------------------------------------------
    // Shared helpers
    // ----------------------------------------------------------------------

    private static IEnumerable<Member> OrderCtorParams(IEnumerable<Member> members) =>
        members.OrderBy(m => m.Initializer is not null || m.Type.IsOptional ? 1 : 0);

    private static ISet<string> MutatedFields(EntityDecl entity) =>
        new HashSet<string>(
            entity.Commands.SelectMany(c => c.Body).OfType<Transition>().Select(t => t.Field),
            StringComparer.Ordinal);

    private static string? EnumExpected(Member m, ModelIndex index, string? context) =>
        index.Classify(m.Type.Qualifier ?? context, m.Type.Name) == TypeKind.Enum ? m.Type.Name : null;

    /// <summary>True when any command or factory of the entity records a domain event.</summary>
    private static bool EmitsEvents(EntityDecl entity) =>
        entity.Commands.SelectMany(c => c.Body).OfType<EmitClause>().Any()
        || entity.Factories.SelectMany(f => f.Body).OfType<EmitClause>().Any();

    /// <summary>
    /// True when any command of the entity <c>publish</c>es an integration event (R19). No factory
    /// counterpart: the grammar admits <c>publish</c> in command bodies only.
    /// </summary>
    private static bool PublishesEvents(EntityDecl entity) =>
        entity.Commands.SelectMany(c => c.Body).OfType<PublishClause>().Any();

    /// <summary>
    /// Builds the <c>this._integrationEvents.push(new EventName(...));</c> statement for a
    /// <c>publish</c> clause (R19) — the published-language counterpart of
    /// <see cref="BuildEmitStatement"/>. The name resolves to an <see cref="IntegrationEventDecl"/>
    /// (KOI1420 guarantees it by emit time) and the payload binds positionally through
    /// <see cref="OrderCtorParams"/>, exactly as an emit does — including the <c>__result</c> hoist:
    /// when <paramref name="hoistedResultExpr"/> is supplied, an argument whose WHOLE rendered form
    /// equals it becomes the <c>__result</c> local and <c>Hoisted</c> is returned true, so a
    /// non-deterministic expression (<c>now</c>) is evaluated once and an <c>emit</c> and a
    /// <c>publish</c> of it cannot disagree. No target prefix: <c>publish</c> is legal in command
    /// bodies only, so the target is always <c>this</c>.
    /// <para>The name is resolved CONTEXT-AWARE, exactly as <c>EntityBehaviorValidator.ValidatePublish</c>
    /// resolves it: two contexts may each legally publish a same-named integration event with DIFFERENT
    /// payloads (R14), and the flat <see cref="ModelIndex"/> view is last-write-wins (#1796 review).</para>
    /// </summary>
    private (string Text, bool Hoisted) BuildPublishStatement(
        PublishClause publish, TypeScriptExpressionTranslator translator, ModelIndex index, string? context,
        string? hoistedResultExpr = null, string hoistLocal = ResultHoist.DefaultLocalName)
    {
        if (!index.TryGetDecl(context, publish.EventName, out TypeDecl decl) || decl is not IntegrationEventDecl ev)
        {
            return ($"/* unknown integration event '{publish.EventName}' */", false);
        }

        var eventMemberNames = new HashSet<string>(ev.Members.Select(m => m.Name), StringComparer.Ordinal);
        var ctorFields = OrderCtorParams(ev.Members.Where(m => !MemberAnalysis.IsDerived(m, eventMemberNames))).ToList();
        var argByField = publish.Args.ToDictionary(a => a.Field, a => a.Value, StringComparer.Ordinal);

        var hoist = new ResultHoist.HoistTracker(hoistedResultExpr);
        var args = ctorFields.Select(f =>
        {
            if (!argByField.TryGetValue(f.Name, out Expr? value))
            {
                return "undefined as never"; // validator guarantees presence; defensive
            }

            // Widen a payload argument toward its event member's declared type (#1511) — an
            // Int-inferred argument against a Decimal-declared field would otherwise emit an
            // uncoerced value that tsc --strict rejects (#1875).
            var rendered = translator.TranslateReconciled(value, EnumExpected(f, index, context), f.Type);
            // Substitute the hoisted local only on a WHOLE-argument match; a sibling argument that
            // merely shares a prefix must NOT be rewritten.
            return hoist.Substitute(rendered, hoistLocal);
        }).ToList(); // Materialise: the tracker only latches while the sequence is enumerated.

        var eventName = TypeScriptNaming.ToPascalCase(ev.Name);
        return ($"this._integrationEvents.push(new {eventName}({string.Join(", ", args)}));", hoist.Hoisted);
    }

    /// <summary>
    /// Builds the <c>&lt;prefix&gt;_domainEvents.push(new EventName(...));</c> statement for an
    /// <c>emit</c> clause. Positional arguments follow the event's emitted constructor order
    /// (<see cref="OrderCtorParams"/> moves defaulted/optional fields last); <c>occurredOn</c>
    /// is supplied by the event constructor's own default. When <paramref name="hoistedResultExpr"/>
    /// is supplied, any argument whose WHOLE rendered form equals it is replaced with the
    /// <c>__result</c> local and <c>Hoisted</c> is returned true, so the caller knows to emit the
    /// <c>const __result = …;</c> binding. The TS analogue of the C# emitter's <c>BuildEmitStatement</c>.
    /// </summary>
    private (string Text, bool Hoisted) BuildEmitStatement(
        EmitClause emit, TypeScriptExpressionTranslator translator, ModelIndex index,
        string targetPrefix, string? context, string? hoistedResultExpr = null,
        string hoistLocal = ResultHoist.DefaultLocalName)
    {
        // Context-aware, in lockstep with `ValidateEmit` (#1834) — see BuildPublishStatement above:
        // the flat ModelIndex view is last-write-wins across same-named events in sibling contexts.
        if (!index.TryGetDecl(context, emit.EventName, out TypeDecl decl) || decl is not EventDecl ev)
        {
            return ($"/* unknown event '{emit.EventName}' */", false);
        }

        var eventMemberNames = new HashSet<string>(ev.Members.Select(m => m.Name), StringComparer.Ordinal);
        var ctorFields = OrderCtorParams(ev.Members.Where(m => !MemberAnalysis.IsDerived(m, eventMemberNames))).ToList();
        var argByField = emit.Args.ToDictionary(a => a.Field, a => a.Value, StringComparer.Ordinal);

        var hoist = new ResultHoist.HoistTracker(hoistedResultExpr);
        var args = ctorFields.Select(f =>
        {
            if (!argByField.TryGetValue(f.Name, out Expr? value))
            {
                return "undefined as never"; // validator guarantees presence; defensive
            }

            // Widen a payload argument toward its event member's declared type (#1511) — an
            // Int-inferred argument against a Decimal-declared field would otherwise emit an
            // uncoerced value that tsc --strict rejects (#1875).
            var rendered = translator.TranslateReconciled(value, EnumExpected(f, index, context), f.Type);
            // Substitute the hoisted local only when the WHOLE argument is the result expression; a
            // substring match (a sibling argument sharing a prefix) must NOT be rewritten.
            return hoist.Substitute(rendered, hoistLocal);
        }).ToList(); // Materialise: the tracker only latches while the sequence is enumerated.

        var eventName = TypeScriptNaming.ToPascalCase(ev.Name);
        return ($"{targetPrefix}_domainEvents.push(new {eventName}({string.Join(", ", args)}));", hoist.Hoisted);
    }

    /// <summary>A readable fallback rule message synthesized from a condition (mirrors the C# emitter's intent).</summary>
    private static string SynthesizeMessage() => "invariant failed";
}
