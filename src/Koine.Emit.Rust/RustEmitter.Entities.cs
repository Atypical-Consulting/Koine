using System.Text;
using Koine.Compiler.Ast;

namespace Koine.Compiler;

/// <summary>
/// The entity slice of <see cref="RustEmitter"/>. A Koine <c>entity</c> emits as a struct with an
/// <c>id</c> field plus its members, identity-based equality (<c>PartialEq</c>/<c>Eq</c>/<c>Hash</c>
/// over the id only), a smart constructor running invariants, accessors, derived (computed) methods,
/// and one <c>&amp;mut self</c> method per command — each checking its preconditions, applying its
/// state transitions, re-checking the entity invariants, and returning <c>Result</c>. The branded ID
/// value object is emitted as a newtype next to the entity.
/// </summary>
public sealed partial class RustEmitter
{
    private void EmitEntity(StringBuilder body, RustEmitContext emit, EntityDecl entity, string context, bool versioned = false)
    {
        var typeMapper = new RustTypeMapper(emit.Index, context, _options);

        // The branded identity newtype — with a UUID `generate()` when a factory needs to mint ids.
        // #1848: an identity type the model ALSO declares explicitly (`value OrderId { … }`) is
        // already emitted via the ValueObjectDecl case elsewhere in this module — synthesizing a
        // second one here would redefine the same struct in the same file and fail to compile.
        if (!DeclaredIdentityValueObject.IsDeclaredIn(emit.Index, context, entity.IdentityName))
        {
            EmitIdType(body, entity.IdentityName, IdBacking(entity), withGenerator: MintsUuidIdentity(entity));
        }

        var name = RustNaming.ToPascalCase(entity.Name);
        var idType = RustNaming.ToPascalCase(entity.IdentityName);
        var memberNames = new HashSet<string>(entity.Members.Select(m => m.Name), StringComparer.Ordinal);
        var stored = entity.Members.Where(m => !MemberAnalysis.IsDerived(m, memberNames)).ToList();
        var derived = entity.Members.Where(m => MemberAnalysis.IsDerived(m, memberNames)).ToList();
        var required = stored.Where(m => m.Initializer is null).ToList();

        // Every defaulted member becomes a trailing `Option<T>` constructor parameter, unwrapped to its
        // default — matching the C#/TypeScript/PHP emitters' "optional trailing parameter" shape for the
        // same construct (#1380 for non-optional-declared members, #1437 for already-`T?`-declared ones).
        // An already-optional-declared member is additionally re-wrapped in `Some(...)` after unwrapping.
        var defaultedParams = stored.Where(m => m.Initializer is not null).ToList();
        var hasEmits = EmitsEvents(entity);

        // The synthetic domain-event collector's field name, chosen to dodge a user member literally
        // named `events` (or a same-named command/factory) — a collision that would otherwise emit two
        // `events` fields and fail to compile (issue #314). Every reference below routes through it.
        var eventsField = SyntheticEventsFieldName(entity);

        // The same treatment for the R19 published-language collector, seeded with `eventsField` so the
        // two synthetic fields can never collide with each other either.
        var hasPublishes = PublishesEvents(entity);
        var integrationEventsField = SyntheticIntegrationEventsFieldName(entity, eventsField);

        // A synthetic `id` member (of the identity type) so an `id` reference in a command body —
        // `result id`, or an `emit` argument — resolves to the entity's identity field (`self.id`),
        // mirroring how the C#/TypeScript emitters surface the id to behavior bodies.
        var bodyMembers = entity.Members
            .Append(new Member("id", new TypeRef(entity.IdentityName), null))
            .ToList();
        var translator = new RustExpressionTranslator(emit.Index, bodyMembers, emit.EnumMemberToType, emit.EnumVariants, typeMapper, context)
        {
            SpecBodies = SpecBodiesFor(entity.Name, emit.Index),
        };

        // The struct (identity equality, so only Debug/Clone are derived).
        body.Append('\n');
        WriteDoc(body, entity.Doc, string.Empty);
        WriteDeprecated(body, entity.Deprecated, string.Empty);
        body.Append("#[derive(Debug, Clone)]\n");
        body.Append("pub struct ").Append(name).Append(" {\n");
        body.Append(Indent).Append("id: ").Append(idType).Append(",\n");
        if (versioned)
        {
            body.Append(Indent).Append("version: u64,\n");
        }

        foreach (Member m in stored)
        {
            WriteDoc(body, m.Doc, Indent);
            body.Append(Indent).Append(RustNaming.Field(m.Name)).Append(": ").Append(typeMapper.Map(m.Type)).Append(",\n");
        }

        // Domain events recorded by this aggregate's commands/factories. Excluded from identity
        // equality (which is hand-written over the id) and drained by the application layer.
        if (hasEmits)
        {
            body.Append(Indent).Append(eventsField).Append(": Vec<DomainEvent>,\n");
        }

        // Integration events published by this aggregate's commands (R19), on their own collector.
        if (hasPublishes)
        {
            body.Append(Indent).Append(integrationEventsField).Append(": Vec<DomainEvent>,\n");
        }

        body.Append("}\n\n");

        // Identity-based equality and hashing (an entity is its identity).
        body.Append("impl PartialEq for ").Append(name).Append(" {\n");
        body.Append(Indent).Append("fn eq(&self, other: &Self) -> bool { self.id == other.id }\n");
        body.Append("}\n");
        body.Append("impl Eq for ").Append(name).Append(" {}\n");
        body.Append("impl std::hash::Hash for ").Append(name).Append(" {\n");
        body.Append(Indent).Append("fn hash<H: std::hash::Hasher>(&self, state: &mut H) { self.id.hash(state); }\n");
        body.Append("}\n\n");

        // impl: smart constructor + accessors + derived + commands.
        body.Append("impl ").Append(name).Append(" {\n");

        var ctorParams = new List<string> { "id: " + idType };
        ctorParams.AddRange(required.Select(m => RustNaming.Field(m.Name) + ": " + typeMapper.Map(m.Type)));
        ctorParams.AddRange(defaultedParams.Select(m => RustNaming.Field(m.Name) + ": " + typeMapper.Map(m.Type with { IsOptional = true })));
        body.Append(Indent).Append("/// Creates a validated `").Append(name).Append("`, running its invariants.\n");
        // With a `create` factory the all-fields constructor is reconstitution-only (C#: a private ctor), so
        // it narrows to the crate; the factory is the public way to build one.
        var ctorVisibility = entity.Factories.Count > 0 ? "pub(crate)" : "pub";
        body.Append(Indent).Append(ctorVisibility).Append(" fn new(").Append(string.Join(", ", ctorParams)).Append(") -> Result<Self, DomainError> {\n");

        // A defaulted member unwraps its `Option<T>` parameter to the declared default (so invariants
        // can see the resolved, bare value before the checks — and so does `isPresent`/`isNone`, see
        // RustExpressionTranslator's constant-defaulted short-circuit, #1472). The default's inferred
        // type is reconciled against the field's declared (underlying, if optional) type — the entity
        // dual of the value-object smart constructor's coercion (#1319/#1325). An already-optional-
        // declared member is re-wrapped in `Some(...)` only AFTER the invariant guards run (#1472) —
        // wrapping it first would make any invariant comparing it against a same-typed non-optional
        // operand mismatch `Option<T>` against `T` (a real `cargo check` E0308).
        foreach (Member m in defaultedParams)
        {
            var defaultValue = CoercedDefaultValue(m, UnderlyingType(m.Type), translator, typeMapper);

            // `unwrap_or_else` (not `unwrap_or`): the latter always evaluates its argument eagerly,
            // so an overriding caller would still pay for constructing the discarded default.
            var field = RustNaming.Field(m.Name);
            body.Append(Indent).Append(Indent).Append("let ").Append(field).Append(" = ")
                .Append(field).Append(".unwrap_or_else(|| ").Append(defaultValue).Append(");\n");
        }

        foreach (Invariant inv in entity.Invariants)
        {
            WriteInvariantGuard(body, name, inv, translator, Indent + Indent, typeMapper: typeMapper);
        }

        foreach (Member m in defaultedParams.Where(m => m.Type.IsOptional))
        {
            var field = RustNaming.Field(m.Name);
            body.Append(Indent).Append(Indent).Append("let ").Append(field).Append(" = Some(")
                .Append(field).Append(");\n");
        }

        body.Append(Indent).Append(Indent).Append("Ok(Self {\n");
        body.Append(Indent).Append(Indent).Append(Indent).Append("id,\n");
        if (versioned)
        {
            body.Append(Indent).Append(Indent).Append(Indent).Append("version: 0,\n");
        }

        foreach (Member m in stored)
        {
            body.Append(Indent).Append(Indent).Append(Indent).Append(RustNaming.Field(m.Name)).Append(",\n");
        }

        if (hasEmits)
        {
            body.Append(Indent).Append(Indent).Append(Indent).Append(eventsField).Append(": Vec::new(),\n");
        }

        if (hasPublishes)
        {
            body.Append(Indent).Append(Indent).Append(Indent).Append(integrationEventsField).Append(": Vec::new(),\n");
        }

        body.Append(Indent).Append(Indent).Append("})\n");
        body.Append(Indent).Append("}\n");

        // The id accessor, then member accessors and derived methods.
        body.Append('\n');
        body.Append(Indent).Append("pub fn id(&self) -> &").Append(idType).Append(" { &self.id }\n");

        // Optimistic-concurrency token (#2151, C# `Version { get; init; }`): assigned by the persistence
        // layer via `with_version`, never by a command, and excluded from identity equality.
        if (versioned)
        {
            body.Append('\n');
            body.Append(Indent).Append("/// The optimistic-concurrency version, assigned by the persistence layer.\n");
            body.Append(Indent).Append("pub fn version(&self) -> u64 { self.version }\n");
            body.Append('\n');
            body.Append(Indent).Append("/// Returns this aggregate carrying `version` (used when reconstituting from storage).\n");
            body.Append(Indent).Append("pub fn with_version(mut self, version: u64) -> Self {\n");
            body.Append(Indent).Append(Indent).Append("self.version = version;\n");
            body.Append(Indent).Append(Indent).Append("self\n");
            body.Append(Indent).Append("}\n");
            body.Append('\n');
            body.Append(Indent).Append("/// Optimistic-concurrency check for a repository's `update`/`remove`: `Err(ConcurrencyConflict)`\n");
            body.Append(Indent).Append("/// unless this (stored) aggregate is still at the `expected` version the caller loaded.\n");
            body.Append(Indent).Append("pub fn check_version(&self, expected: u64) -> Result<(), DomainError> {\n");
            body.Append(Indent).Append(Indent).Append("if self.version != expected {\n");
            body.Append(Indent).Append(Indent).Append(Indent).Append("return Err(DomainError::ConcurrencyConflict { type_name: \"")
                .Append(name).Append("\", expected, actual: self.version });\n");
            body.Append(Indent).Append(Indent).Append("}\n");
            body.Append(Indent).Append(Indent).Append("Ok(())\n");
            body.Append(Indent).Append("}\n");
        }

        foreach (Member m in stored)
        {
            body.Append('\n');
            WriteAccessor(body, m, typeMapper);
        }
        foreach (Member m in derived)
        {
            body.Append('\n');
            WriteDerived(body, m, translator, typeMapper);
        }

        // Domain-event accessor + drain (when the entity records events).
        if (hasEmits)
        {
            body.Append('\n');
            body.Append(Indent).Append("/// The domain events recorded since the last drain.\n");
            body.Append(Indent).Append("pub fn ").Append(eventsField).Append("(&self) -> &[DomainEvent] { &self.")
                .Append(eventsField).Append(" }\n");
            body.Append('\n');
            body.Append(Indent).Append("/// Drains the recorded domain events, leaving the collection empty.\n");
            body.Append(Indent).Append("pub fn drain_").Append(eventsField).Append("(&mut self) -> Vec<DomainEvent> { std::mem::take(&mut self.")
                .Append(eventsField).Append(") }\n");
        }

        // Integration-event accessor + drain (R19), parallel to the domain-event pair above.
        if (hasPublishes)
        {
            body.Append('\n');
            body.Append(Indent).Append("/// The integration events published since the last drain.\n");
            body.Append(Indent).Append("pub fn ").Append(integrationEventsField).Append("(&self) -> &[DomainEvent] { &self.")
                .Append(integrationEventsField).Append(" }\n");
            body.Append('\n');
            body.Append(Indent).Append("/// Drains the published integration events, leaving the collection empty.\n");
            body.Append(Indent).Append("pub fn drain_").Append(integrationEventsField).Append("(&mut self) -> Vec<DomainEvent> { std::mem::take(&mut self.")
                .Append(integrationEventsField).Append(") }\n");
        }

        // Commands: mutating behaviors.
        foreach (CommandDecl cmd in entity.Commands)
        {
            body.Append('\n');
            WriteCommand(body, emit, name, entity, cmd, translator, typeMapper, eventsField, integrationEventsField);
        }

        // Factories: associated constructors that mint identity, check preconditions, build, and emit.
        foreach (FactoryDecl factory in entity.Factories)
        {
            body.Append('\n');
            WriteFactory(body, emit, name, entity, factory, translator, typeMapper, required, defaultedParams, eventsField);
        }

        body.Append("}\n");
    }

    /// <summary>
    /// Translates a defaulted member's initializer and coerces/owns it to <paramref name="targetType"/> —
    /// Rust has no implicit numeric widening or <c>&amp;str</c>-&gt;<c>String</c> coercion, so a
    /// <c>Decimal</c> field defaulted to an <c>Int</c> literal, or a <c>String</c> field defaulted to a
    /// string literal, must be widened/owned here or the consuming site (an <c>unwrap_or_else</c> closure)
    /// is rejected as E0308 (#1319/#1324). Used by <see cref="EmitEntity"/>'s single trailing-<c>Option&lt;T&gt;</c>
    /// ctor-parameter unwrap loop, which every defaulted member goes through regardless of whether its
    /// declared type is itself optional (#1380/#1437).
    /// </summary>
    private static string CoercedDefaultValue(Member m, TypeRef targetType, RustExpressionTranslator translator, RustTypeMapper typeMapper)
    {
        var defaultValue = translator.Translate(m.Initializer!, RustExpressionTranslator.NameMode.Parameter, EnumExpectedRef(m, typeMapper));

        if (NumericCoercionWrap(targetType, translator.InferType(m.Initializer!)) is { } wrap)
        {
            defaultValue = $"{wrap}({defaultValue})";
        }
        else if (targetType is { Name: "String" } && m.Initializer is LiteralExpr { Kind: LiteralKind.String })
        {
            defaultValue += ".to_string()";
        }

        return defaultValue;
    }

    /// <summary>Emits one command as a <c>&amp;mut self</c> method returning <c>Result</c>.</summary>
    private void WriteCommand(
        StringBuilder body, RustEmitContext emit, string typeName, EntityDecl entity, CommandDecl cmd,
        RustExpressionTranslator translator, RustTypeMapper typeMapper, string eventsField,
        string integrationEventsField)
    {
        var method = RustNaming.Field(cmd.Name);
        var paramList = string.Join(", ", cmd.Parameters.Select(p => RustNaming.Field(p.Name) + ": " + typeMapper.Map(p.Type)));
        var sep = paramList.Length > 0 ? ", " : string.Empty;
        var returnType = cmd.ReturnType is { } rt ? typeMapper.Map(rt) : "()";

        // Command parameters are locals while the body is translated (members stay self.<field>).
        foreach (Param p in cmd.Parameters)
        {
            translator.PushLocal(p.Name, p.Type);
        }

        WriteDoc(body, null, Indent);
        body.Append(Indent).Append("pub fn ").Append(method).Append("(&mut self").Append(sep).Append(paramList)
            .Append(") -> Result<").Append(returnType).Append(", DomainError> {\n");

        // 1. Preconditions.
        foreach (RequiresClause stmt in cmd.Body.OfType<RequiresClause>())
        {
            WriteRequires(body, typeName, stmt, translator, typeMapper);
        }

        // 2. State transitions.
        foreach (Transition t in cmd.Body.OfType<Transition>())
        {
            Member? field = entity.Members.FirstOrDefault(m => m.Name == t.Field);

            // A state machine on this field guards the (literal) target's reachability (#2152).
            if (TransitionEnum(field, emit.Index, translator.Context) is { } stateEnum)
            {
                WriteStateMachineGuard(
                    body, typeName, entity, t, stateEnum, translator, emit.Index, cmd.Parameters,
                    cmd.Body.OfType<RequiresClause>());
            }

            // Own the RHS so a non-Copy place (another field) or a String accessor/literal is moved
            // by value into the field rather than borrowed from `&mut self`.
            var value = RustExpressionTranslator.StripOuterParens(
                translator.TranslateOwned(t.Value, TransitionEnum(field, emit.Index, translator.Context)));

            // Widen an Int-inferred RHS toward a Decimal-declared field, mirroring the smart
            // constructor's default path (CoercedDefaultValue) and BuildFactoryCtorArgs (#1511) — Rust
            // has no implicit numeric widening, so `amount -> 5` on a `Decimal` field would otherwise
            // emit an uncoerced `5` (E0308). Post-wraps the already-rendered, opaque `value` string
            // rather than threading a directive through the translator, so it applies uniformly
            // regardless of the RHS's shape (literal, place, or a compound arithmetic expression).
            if (field is not null)
            {
                value = CoerceNumericBody(UnderlyingType(field.Type), translator.InferType(t.Value), value);
            }

            // Assigning a non-optional value into an `Option<T>` field (e.g. `started_at <- now`) wraps
            // it in `Some(...)`; an already-optional RHS flows through unchanged. Composes with the
            // widening above as `Some(Decimal::from(...))` — widen inside, wrap outside.
            if (field is { Type.IsOptional: true } && !translator.IsOptional(t.Value))
            {
                value = $"Some({value})";
            }

            body.Append(Indent).Append(Indent).Append("self.").Append(RustNaming.Field(t.Field)).Append(" = ")
                .Append(value).Append(";\n");
        }

        // 3. Re-check the entity invariants over the post-transition state.
        foreach (Invariant inv in entity.Invariants)
        {
            WriteInvariantGuard(body, typeName, inv, translator, Indent + Indent, RustExpressionTranslator.NameMode.Property, typeMapper);
        }

        // 3b. Translate the `result` expression FIRST, in the SAME scope as the event payloads
        //     (parameters still pushed as locals), so the payload builders below can recognise it.
        //     When the same value is ALSO a whole payload argument it is hoisted into one `__result`
        //     binding evaluated once (#1838) — a correctness rule, not a style one: Koine's `now`
        //     reads the clock, so a second rendering is a second reading, and the instant the event
        //     RECORDS would drift from the one the command RETURNS.
        // A parameter the model spells `__result` (or a synthetic events field) must not collide with it (#1857).
        var hoistLocal = ResultHoist.LocalName(cmd.Parameters.SelectMany(p => new[] { p.Name, RustNaming.Field(p.Name) })
            .Append(eventsField).Append(integrationEventsField));
        HoistedResult? candidate = ResultCandidate(cmd, translator, typeMapper, hoistLocal);

        //     Rust streams its statements straight into `body`, so the event statements are BUILT
        //     here and WRITTEN below: the binding has to precede the first `push`, yet whether it is
        //     needed at all is only known once every payload has been rendered and compared.
        var eventStatements = new List<(string Text, bool Hoisted)>();
        foreach (EmitClause emitClause in cmd.Body.OfType<EmitClause>())
        {
            if (BuildEmitStatement(emit, emitClause, translator, typeMapper, eventsField, candidate) is { } stmt)
            {
                eventStatements.Add(stmt);
            }
        }

        //     The integration events a command publishes (R19) join the SAME hoist: `emit` and
        //     `publish` of one expression must record one instant, or the published contract stops
        //     mirroring the domain event it accompanies.
        foreach (PublishClause publish in cmd.Body.OfType<PublishClause>())
        {
            if (BuildPublishStatement(emit, publish, translator, typeMapper, integrationEventsField, candidate) is { } stmt)
            {
                eventStatements.Add(stmt);
            }
        }

        var hoistResult = eventStatements.Any(s => s.Hoisted);

        // 3c. Bind the hoisted local AFTER the invariant re-check above and BEFORE the first recorded
        //     event, so an invalid post-state still throws before anything is computed or recorded.
        //     What is BOUND is the bare inner value — before either site's numeric widening or
        //     `Some(...)` wrap — because those two coercions are per-site: the payload's are toward its
        //     FIELD's type and the return's toward the DECLARED return type, and they routinely differ.
        if (hoistResult)
        {
            body.Append(Indent).Append(Indent).Append("let ").Append(candidate!.Value.Local).Append(" = ")
                .Append(candidate!.Value.Inner).Append(";\n");
        }

        // 3d. Record the domain events the command raises (over the valid post-transition state),
        //     then the integration events it publishes (R19) — inside-out recording order.
        foreach ((string text, _) in eventStatements)
        {
            body.Append(text);
        }

        // 4. Result (or unit). Widened toward the command's declared return type by `ResultCandidate`
        // the same way a transition widens toward its field's declared type (#1511) — around the inline
        // rendering when nothing was hoisted, and around the LOCAL when something was, which is why the
        // candidate carries both strings. `Ok(...)` is the LAST read of the hoisted local, so it takes
        // the value by move — the reason only the payload substitutions above have to clone a non-Copy
        // one.
        if (candidate is { } result)
        {
            body.Append(Indent).Append(Indent).Append("Ok(")
                .Append(hoistResult ? result.HoistedReturn : result.Rendered).Append(")\n");
        }
        else
        {
            body.Append(Indent).Append(Indent).Append("Ok(())\n");
        }

        body.Append(Indent).Append("}\n");

        foreach (Param p in cmd.Parameters)
        {
            translator.PopLocal(p.Name);
        }
    }

    /// <summary>
    /// Guards a state-machine-governed transition with a literal target (#2152, C#
    /// <c>BuildStateMachineConditions</c>/<c>WriteStateMachineGuard</c>): the current state must be a source
    /// that can reach the target (and satisfy that rule's guard), else the command returns
    /// <c>Err(InvariantViolation)</c> — no panic — before the field is touched.
    /// </summary>
    private static void WriteStateMachineGuard(
        StringBuilder body, string typeName, EntityDecl entity, Transition tr, string enumType,
        RustExpressionTranslator translator, ModelIndex index, IReadOnlyList<Param> commandParams,
        IEnumerable<RequiresClause> requires)
    {
        StatesDecl? states = entity.States.FirstOrDefault(s => s.Field == tr.Field);
        if (states is null || tr.Value is not IdentifierExpr stateRef
            || !index.EnumsDeclaring(translator.Context, stateRef.Name).Contains(enumType))
        {
            return; // no state machine, or a dynamic (non-literal) target
        }

        var sources = states.Rules.Where(r => r.To.Contains(stateRef.Name)).ToList();
        if (sources.Count == 0)
        {
            return; // unreachable target: already a semantic error (KOI0703)
        }

        // A state-rule guard is validated against entity members only, so it renders with the command
        // parameters out of scope (a same-named parameter must not shadow the persisted member).
        foreach (Param p in commandParams)
        {
            translator.PopLocal(p.Name);
        }

        var field = "self." + RustNaming.Field(tr.Field);
        var optionalState = entity.Members.FirstOrDefault(m => m.Name == tr.Field)?.Type.IsOptional == true;
        List<(string Text, bool Guarded)> positives = sources.Select(r =>
        {
            var from = translator.Translate(new IdentifierExpr(r.From), RustExpressionTranslator.NameMode.Property, enumType);
            var isFrom = $"matches!({field}, {(optionalState ? $"Some({from})" : from)})";
            return r.Guard is null
                ? (isFrom, false)
                : ($"{isFrom} && {translator.Translate(r.Guard, RustExpressionTranslator.NameMode.Property)}", true);
        }).ToList();

        foreach (Param p in commandParams)
        {
            translator.PushLocal(p.Name, p.Type);
        }

        // A single unguarded source check that a `requires` already states verbatim would be a
        // duplicate (C# suppresses it the same way).
        if (positives is [{ Guarded: false }] && sources[0].Guard is null)
        {
            var restated = translator.Translate(
                new BinaryExpr(BinaryOp.Eq, new IdentifierExpr(tr.Field), new IdentifierExpr(sources[0].From)),
                RustExpressionTranslator.NameMode.Property, enumType);
            if (requires.Any(r => translator.Translate(r.Condition, RustExpressionTranslator.NameMode.Property, enumType) == restated))
            {
                return;
            }
        }

        var test = positives is [{ Guarded: false } only]
            ? "!" + only.Text
            : "!(" + string.Join(" || ", positives.Select(p => positives.Count > 1 && p.Guarded ? "(" + p.Text + ")" : p.Text)) + ")";
        body.Append(Indent).Append(Indent).Append("if ").Append(test).Append(" {\n");
        WriteViolationReturn(body, typeName, $"illegal transition of {tr.Field} to {stateRef.Name}", Indent + Indent + Indent);
        body.Append(Indent).Append(Indent).Append("}\n");
    }

    /// <summary>
    /// A command's <c>result</c> expression in the three renderings the hoist needs, plus the one extra
    /// fact Rust's ownership model needs to reuse it (#1838).
    /// </summary>
    /// <param name="Inner">
    /// The bare owned rendering, parenthesis-stripped and BEFORE any numeric widening or
    /// <c>Some(...)</c> wrap — the string bound to <see cref="ResultHoist.LocalName"/>, and the string a
    /// payload argument's own bare rendering must equal WHOLE to take part in the hoist.
    /// <para>Matching here rather than on the coerced form is what makes the two common shapes hoist at
    /// all: an <c>Instant?</c> payload field wraps its argument in <c>Some(...)</c> while a non-optional
    /// declared return does not, and a compound expression such as <c>tax + taxRate</c> renders
    /// parenthesised as an argument and stripped as a result — in both cases the coerced strings differ
    /// even though the VALUE is the same one, and comparing them re-rendered the expression twice
    /// (#1838 review). The coercions are per-site by nature — the payload's is toward its FIELD's type,
    /// the return's toward the DECLARED return type — so each is re-applied around this local
    /// afterwards instead of being required to agree.</para>
    /// </param>
    /// <param name="Rendered">
    /// The full inline rendering — <paramref name="Inner"/> widened toward the declared return type and
    /// <c>Some(...)</c>-wrapped toward an optional one. What <c>Ok(...)</c> returns when NOTHING was
    /// hoisted.
    /// </param>
    /// <param name="HoistedReturn">
    /// The same two return-site coercions applied around a bare read of the local instead. What
    /// <c>Ok(...)</c> returns when something WAS hoisted — a bare <c>__result</c> in the common case,
    /// <c>Some(__result)</c> for an optional return, <c>Decimal::from(__result)</c> for a widened one.
    /// </param>
    /// <param name="IsCopy">Whether the bound value's type is <c>Copy</c> — see <see cref="Read"/>.</param>
    private readonly record struct HoistedResult(string Inner, string Rendered, string HoistedReturn, bool IsCopy, string Local)
    {
        /// <summary>
        /// How a substituted payload argument READS the local. The local is read two or three times (an
        /// <c>emit</c> payload, a <c>publish</c> payload, the <c>Ok(...)</c>), and a non-<c>Copy</c> value
        /// is MOVED by its first read — so every payload read clones and only the terminal
        /// <c>Ok(__result)</c>, which is textually last, takes it by value. A <c>Copy</c> value needs
        /// neither, and cloning one would be a gratuitous <c>clippy::clone_on_copy</c> in emitted code.
        /// </summary>
        public string Read => IsCopy ? Local : Local + ".clone()";
    }

    /// <summary>
    /// Renders a command's <c>result</c> expression as the value <c>Ok(...)</c> returns, or null for an
    /// effect-only command (which therefore never grows a hoisted local). Widened toward the declared
    /// return type (#1511) and <c>Some(...)</c>-wrapped toward an optional one (#1523) — widen inside,
    /// wrap outside — exactly as the transition loop does for a field. Both the inline form and the
    /// hoisted form get those coercions, over the same bare <see cref="HoistedResult.Inner"/> value.
    /// </summary>
    private static HoistedResult? ResultCandidate(
        CommandDecl cmd, RustExpressionTranslator translator, RustTypeMapper typeMapper, string hoistLocal)
    {
        if (cmd.Body.OfType<ResultClause>().FirstOrDefault() is not { } result)
        {
            return null;
        }

        var inner = RustExpressionTranslator.StripOuterParens(translator.TranslateOwned(result.Value, cmd.ReturnType?.Name));
        TypeRef? valueType = translator.InferType(result.Value);

        // The return site's own two coercions, applied identically to the inline rendering and to a bare
        // read of the local — so which of the two `Ok(...)` takes never changes the TYPE it returns.
        string CoerceToReturn(string value)
        {
            if (cmd.ReturnType is { } returnDecl)
            {
                value = CoerceNumericBody(UnderlyingType(returnDecl), valueType, value);
            }

            return cmd.ReturnType is { IsOptional: true } && !translator.IsOptional(result.Value)
                ? $"Some({value})"
                : value;
        }

        // Classify with the emitter's own `IsCopy` (which already treats `Option<T>` as `Copy` exactly
        // when `T` is). The value's OWN inferred type wins because that — not the declared return type —
        // is what the local is bound to now that the coercions live outside the binding; an
        // uninferrable expression falls back to the declared return type, and an unknown type to "not
        // Copy", a conservative answer that only clones a value it need not have and always compiles.
        TypeRef? bound = valueType ?? cmd.ReturnType;
        return new HoistedResult(
            inner,
            CoerceToReturn(inner),
            CoerceToReturn(hoistLocal),
            bound is not null && typeMapper.IsCopy(bound, translator.Context),
            hoistLocal);
    }

    /// <summary>
    /// Emits a precondition guard: <c>if !(cond) { return Err(...) }</c> (Property mode). Shares
    /// <see cref="WriteGuardedClause"/> with <see cref="WriteInvariantGuard"/> so a <c>when</c> guard gets
    /// the same lowering an invariant's already had — this path used to translate the condition through
    /// the generic <c>Write</c> path, which renders a <c>GuardExpr</c> as its body alone and so dropped the
    /// guard entirely (#1504).
    /// </summary>
    private void WriteRequires(
        StringBuilder body, string typeName, RequiresClause req, RustExpressionTranslator translator,
        RustTypeMapper typeMapper) =>
        WriteGuardedClause(
            body, typeName, req.Condition, req.Message ?? "precondition failed", translator,
            Indent + Indent, RustExpressionTranslator.NameMode.Property, typeMapper,
            // A `requires` clause is written INSIDE the command/factory, so its identifiers bind to the
            // parameters first — unlike an entity-scoped `invariant`.
            localsCanShadow: true);

    /// <summary>
    /// The collision-free name for the entity's synthetic <c>Vec&lt;DomainEvent&gt;</c> collector. Built from
    /// every emitted member/command/factory field-or-method name (plus the fixed <c>id</c>), so the
    /// collector never duplicates a user member literally named <c>events</c> (issue #314).
    /// </summary>
    private static string SyntheticEventsFieldName(EntityDecl entity) =>
        RustNaming.SyntheticEventsField(ReservedFieldNames(entity));

    /// <summary>
    /// The collision-free name for the entity's synthetic integration-event <c>Vec&lt;DomainEvent&gt;</c>
    /// collector (R19). Seeded with the same user names as
    /// <see cref="SyntheticEventsFieldName"/> <em>plus</em> the domain-event collector's chosen name, so
    /// the two synthetic fields can never collide with each other.
    /// </summary>
    private static string SyntheticIntegrationEventsFieldName(EntityDecl entity, string eventsField)
    {
        var used = ReservedFieldNames(entity);
        used.Add(eventsField);
        return RustNaming.SyntheticIntegrationEventsField(used);
    }

    /// <summary>Every user-visible field/accessor/command/factory name a synthetic field must dodge.</summary>
    private static HashSet<string> ReservedFieldNames(EntityDecl entity)
    {
        var used = new HashSet<string>(StringComparer.Ordinal) { "id" };
        foreach (Member m in entity.Members)
        {
            used.Add(RustNaming.Field(m.Name));
        }

        foreach (CommandDecl c in entity.Commands)
        {
            used.Add(RustNaming.Field(c.Name));
        }

        foreach (FactoryDecl f in entity.Factories)
        {
            used.Add(RustNaming.Field(f.Name));
        }

        return used;
    }

    /// <summary>True when any command or factory of the entity raises a domain event (so it records events).</summary>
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
    /// Lowers a <c>publish</c> clause in a command to
    /// <c>self.&lt;integration_events&gt;.push(&lt;event&gt;);</c> (R19) — the published-language
    /// counterpart of <see cref="BuildEmitStatement"/>, pushing onto a SEPARATE collector because the
    /// two have distinct delivery (in-process dispatch vs. the transactional outbox). The variant type
    /// is still the context-wide <c>DomainEvent</c> enum, which already carries a variant per
    /// integration event (see <c>EmitDomainEventEnum</c>) — this emitter's own convention, so no second
    /// enum is invented.
    /// <para>Returns the rendered statement paired with whether it substituted the hoisted result local,
    /// so the caller can decide to bind it (#1838); null for an unknown event.</para>
    /// </summary>
    private static (string Text, bool Hoisted)? BuildPublishStatement(
        RustEmitContext emit, PublishClause publish,
        RustExpressionTranslator translator, RustTypeMapper typeMapper, string integrationEventsField,
        HoistedResult? hoistedResult = null)
    {
        // Resolved CONTEXT-AWARE (unlike `emit`, whose validator is itself flat): two contexts may each
        // legally publish a same-named integration event with DIFFERENT payloads (R14), and the flat
        // ModelIndex view is last-write-wins — see BuildEventExpression's `context` parameter (#1796 review).
        (var expr, var hoisted) = BuildEventExpression(
            emit, publish.EventName, publish.Args, translator, typeMapper, translator.Context, hoistedResult);

        return expr is null
            ? null
            : ($"{Indent}{Indent}self.{integrationEventsField}.push({expr});\n", hoisted);
    }

    /// <summary>
    /// Lowers an <c>emit</c> clause in a command to <c>self.&lt;events&gt;.push(&lt;event&gt;);</c>, reporting
    /// whether it substituted the hoisted result local (#1838); null for an unknown event.
    /// </summary>
    private static (string Text, bool Hoisted)? BuildEmitStatement(
        RustEmitContext emit, EmitClause emitClause,
        RustExpressionTranslator translator, RustTypeMapper typeMapper, string eventsField,
        HoistedResult? hoistedResult = null)
    {
        // Passes the context for the same reason `publish` does (#1834): `ValidateEmit` resolves the
        // event name context-aware, so this must too or it builds the payload from another context's
        // same-named declaration. The two halves are one contract.
        (var expr, var hoisted) = BuildEventExpression(
            emit, emitClause.EventName, emitClause.Args, translator, typeMapper, translator.Context, hoistedResult);

        return expr is null
            ? null
            : ($"{Indent}{Indent}self.{eventsField}.push({expr});\n", hoisted);
    }

    /// <summary>
    /// Builds the <c>DomainEvent::Ev(Ev::new(args…))</c> expression for an <c>emit Ev(field: value, …)</c>
    /// clause (null for an unknown event — the validator guarantees presence). Arguments bind by field
    /// name in the event constructor's declaration order; each is rendered as an owned value (the
    /// <c>id</c>/params and any non-Copy place cloned), with a bare enum member qualified.
    /// <para>The FACTORY path only: a factory has no <c>result</c> clause, so no hoist can ever apply
    /// there and the flag is dropped. A command goes through <see cref="BuildEmitStatement"/>.</para>
    /// </summary>
    private static string? BuildEmitExpression(
        RustEmitContext emit, EmitClause emitClause,
        RustExpressionTranslator translator, RustTypeMapper typeMapper) =>
        // Passes the context for the same reason `publish` does (#1834): `ValidateEmit` resolves the
        // event name context-aware, so this must too or it builds the payload from another context's
        // same-named declaration. The two halves are one contract.
        BuildEventExpression(emit, emitClause.EventName, emitClause.Args, translator, typeMapper, translator.Context).Expr;

    /// <summary>
    /// The name/payload-only core of <see cref="BuildEmitExpression"/>, shared verbatim with a
    /// <c>publish</c> clause (R19) — the two clauses carry the same <see cref="EmitArg"/> payload shape
    /// and both lower to a <c>DomainEvent</c> variant, so the argument binding, numeric widening, and
    /// optional-wrapping rules must stay identical rather than be re-derived per clause.
    /// <para><paramref name="context"/> is the bounded context the NAME resolves within, and BOTH
    /// clauses pass it: <c>ValidatePublish</c> has always resolved context-aware, and <c>ValidateEmit</c>
    /// does since #1834, so the emitter must too or it builds the payload from another context's
    /// same-named declaration. Null falls back to the flat, last-write-wins lookup — no caller relies on
    /// that any more.</para>
    /// <para><paramref name="hoistedResult"/> is the command's <c>result</c> value, when it has one
    /// (#1838). An argument whose WHOLE BARE rendering equals <see cref="HoistedResult.Inner"/> — before
    /// this site's numeric widening and <c>Some(...)</c> wrap, and parenthesis-stripped on both sides —
    /// is replaced by a read of the hoisted local, which then takes those coercions itself; <c>Hoisted</c>
    /// comes back true, so the caller knows to bind it. The rule is
    /// <see cref="ResultHoist.ShouldSubstitute"/>'s — exact, never a substring — because the comparison
    /// runs on rendered source: a <c>self.tax_rate</c> sibling next to a <c>self.tax</c> result contains
    /// the result's rendering, and a substring splice would produce <c>__result_rate</c>, which does not
    /// compile.</para>
    /// </summary>
    private static (string? Expr, bool Hoisted) BuildEventExpression(
        RustEmitContext emit, string eventName, IReadOnlyList<EmitArg> clauseArgs,
        RustExpressionTranslator translator, RustTypeMapper typeMapper, string? context = null,
        HoistedResult? hoistedResult = null)
    {
        if (!emit.Index.TryGetDecl(context, eventName, out TypeDecl decl))
        {
            return (null, false);
        }

        IReadOnlyList<Member> members = decl switch
        {
            EventDecl e => e.Members,
            IntegrationEventDecl ie => ie.Members,
            _ => Array.Empty<Member>(),
        };

        var argByField = clauseArgs.ToDictionary(a => a.Field, a => a.Value, StringComparer.Ordinal);
        var hoist = new ResultHoist.HoistTracker(hoistedResult?.Inner);
        // Only stored members are struct fields; a derived member is a computed method (#1899).
        var memberNames = new HashSet<string>(members.Select(m => m.Name), StringComparer.Ordinal);
        var args = members.Where(m => !MemberAnalysis.IsDerived(m, memberNames)).Select(m =>
        {
            if (!argByField.TryGetValue(m.Name, out Expr? value))
            {
                return "Default::default()"; // validator guarantees presence; defensive
            }

            // Context-aware, like the name lookup above (#1834): an explicit `Context.Type` qualifier
            // wins, else the enclosing context — otherwise a same-named enum in a sibling context
            // decides whether this payload argument is rendered as an enum member.
            var expectedEnum = emit.Index.Classify(m.Type.Qualifier ?? translator.Context, m.Type.Name) == TypeKind.Enum
                ? m.Type.Name
                : null;
            var owned = translator.TranslateOwned(value, expectedEnum);

            // A bare read of an optional member into a NON-optional payload field is only legal after a
            // transition in the same command body narrowed it (#1840): unwrap the `Option`.
            if (value is IdentifierExpr && !m.Type.IsOptional && translator.IsOptional(value))
            {
                owned += ".expect(\"narrowed by transition\")";
            }

            // Matched BEFORE this site's own coercions, on the parenthesis-stripped bare rendering —
            // against `HoistedResult.Inner`, which is stripped the same way. Comparing the COERCED
            // forms instead made two everyday shapes silently miss the hoist and read the expression
            // twice (#1838 review): an optional payload field wraps its argument in `Some(...)` where a
            // non-optional return does not, and a compound expression is parenthesised as an argument
            // but stripped as a result. The value is the same value in both; only the wrapping differs,
            // and the wrapping is re-applied below — around the local rather than around the expression.
            // A non-Copy local is MOVED by its first read, and this is not the last one — the terminal
            // `Ok(...)` is — so a payload read clones. Parens are moot on a bare place, which is why the
            // substitution drops them while the non-matching path keeps the rendering verbatim.
            owned = hoist.Substitute(
                RustExpressionTranslator.StripOuterParens(owned), owned, hoistedResult?.Read ?? owned);

            // Widen an Int-inferred argument toward a Decimal-declared payload field (#1511) — the
            // event-payload dual of the transition/result fixes above; an unwidened arg emits an
            // uncoerced literal/place against `Ev::new`'s `Decimal` parameter (E0308). Post-wraps the
            // already-rendered, opaque `owned` string (mirroring the transition/result fixes and
            // BuildFactoryCtorArgs below) so it applies uniformly regardless of the argument's shape —
            // including when that string is now a read of the hoisted local, whose type is the
            // expression's own and so needs exactly the same widening the expression would have.
            owned = CoerceNumericBody(UnderlyingType(m.Type), translator.InferType(value), owned);

            // Some(...)-wrap a non-optional argument toward an optional-declared payload field (#1523),
            // mirroring the transition/result fixes above — composes with the widening just above as
            // Some(Decimal::from(...)), widen inside, wrap outside. This is the wrap that must sit
            // OUTSIDE the substitution, not be required to match it: `Some(__result)` here alongside a
            // bare `Ok(__result)` there is one evaluation serving two differently-typed sites.
            if (m.Type.IsOptional && !translator.IsOptional(value))
            {
                owned = $"Some({owned})";
            }

            return owned;
        }).ToList(); // Materialise: the tracker only latches while the sequence is enumerated.

        var expr = $"DomainEvent::{RustNaming.ToPascalCase(eventName)}"
            + $"({typeMapper.QualifyTypeName(eventName)}::new({string.Join(", ", args)}))";

        return (expr, hoist.Hoisted);
    }

    /// <summary>
    /// Emits a factory as an associated <c>fn name(params…) -&gt; Result&lt;Self, DomainError&gt;</c> that
    /// obtains the new aggregate's identity, checks the factory preconditions, constructs via the smart
    /// constructor (which runs the entity invariants), and records creation events. The identity is
    /// minted (a fresh v4 UUID) by default; when the factory supplies it as an explicit identity-typed
    /// parameter (#324, <see cref="MemberAnalysis.ExplicitIdParameter"/>) the synthetic <c>id</c> binds
    /// to that parameter instead of calling <c>::generate()</c>. Because Rust <em>moves</em> the
    /// parameters into the constructor, any <c>emit</c> payloads — which reference the same id/params —
    /// are built first (cloning the non-Copy ones) and assigned after construction.
    /// </summary>
    private void WriteFactory(
        StringBuilder body, RustEmitContext emit, string typeName, EntityDecl entity, FactoryDecl factory,
        RustExpressionTranslator translator, RustTypeMapper typeMapper, IReadOnlyList<Member> required,
        IReadOnlyList<Member> defaultedParams, string eventsField)
    {
        var method = RustNaming.Field(factory.Name);
        var idType = RustNaming.ToPascalCase(entity.IdentityName);
        var paramList = string.Join(", ", factory.Parameters.Select(p => RustNaming.Field(p.Name) + ": " + typeMapper.Map(p.Type)));

        // Factory scope: the generated `id` and the factory parameters are locals (they shadow any
        // same-named entity members); the aggregate itself does not exist until construction.
        translator.PushLocal("id", new TypeRef(entity.IdentityName));
        foreach (Param p in factory.Parameters)
        {
            translator.PushLocal(p.Name, p.Type);
        }

        WriteDoc(body, factory.Doc, Indent);
        body.Append(Indent).Append("pub fn ").Append(method).Append('(').Append(paramList)
            .Append(") -> Result<Self, DomainError> {\n");

        // 1. Identity, in scope for the preconditions and event payloads. By default mint a fresh v4
        //    UUID. When the factory supplies it as an explicit identity-typed parameter (#324), bind
        //    `id` to that parameter instead: if the parameter's field name is already `id` it provides
        //    the local directly (emit nothing); otherwise alias it with `.clone()` (the id newtype
        //    derives Clone) so the parameter stays usable for any later reference.
        FactoryIdBinding idBinding = FactoryIdBinding.ResolveFactoryId(entity, factory, RustNaming.Field);
        switch (idBinding.Source)
        {
            case FactoryIdSource.Generate:
                body.Append(Indent).Append(Indent).Append("let id = ").Append(idType).Append("::generate();\n");
                break;
            case FactoryIdSource.Alias:
                body.Append(Indent).Append(Indent).Append("let id = ").Append(idBinding.AliasFrom).Append(".clone();\n");
                break;
            case FactoryIdSource.ParamProvidesIdDirectly:
                // The `id` parameter already provides the local — emit nothing.
                break;
        }

        // 2. Preconditions — checked before any state is constructed.
        foreach (RequiresClause req in factory.Body.OfType<RequiresClause>())
        {
            WriteRequires(body, typeName, req, translator, typeMapper);
        }

        // 3. Creation events, built from the id + params *before* they are moved into the constructor.
        // The collector *local* must not be named after a factory parameter (the entity-wide
        // `eventsField` dodges member/command/factory names but not parameter names): a `let
        // <eventsField>` that shadows a same-named parameter would make the subsequent `Self::new(…)`
        // and `instance.<eventsField> = …` read the Vec local instead of the parameter (issue #325).
        var emits = factory.Body.OfType<EmitClause>().ToList();
        var eventsLocal = emits.Count > 0
            ? RustNaming.FactoryEventsLocal(eventsField, factory.Parameters.Select(p => RustNaming.Field(p.Name)))
            : eventsField;
        if (emits.Count > 0)
        {
            body.Append(Indent).Append(Indent).Append("let ").Append(eventsLocal).Append(": Vec<DomainEvent> = vec![\n");
            foreach (EmitClause emitClause in emits)
            {
                if (BuildEmitExpression(emit, emitClause, translator, typeMapper) is { } expr)
                {
                    body.Append(Indent).Append(Indent).Append(Indent).Append(expr).Append(",\n");
                }
            }

            body.Append(Indent).Append(Indent).Append("];\n");
        }

        // 4. Construct through the smart constructor and attach the recorded events.
        var ctorArgs = string.Join(", ", BuildFactoryCtorArgs(factory, required, defaultedParams, translator, emit.Index));
        if (emits.Count > 0)
        {
            body.Append(Indent).Append(Indent).Append("let mut instance = Self::new(").Append(ctorArgs).Append(")?;\n");
            body.Append(Indent).Append(Indent).Append("instance.").Append(eventsField).Append(" = ").Append(eventsLocal).Append(";\n");
            body.Append(Indent).Append(Indent).Append("Ok(instance)\n");
        }
        else
        {
            body.Append(Indent).Append(Indent).Append("Self::new(").Append(ctorArgs).Append(")\n");
        }

        body.Append(Indent).Append("}\n");

        foreach (Param p in factory.Parameters)
        {
            translator.PopLocal(p.Name);
        }

        translator.PopLocal("id");
    }

    /// <summary>
    /// The positional arguments for a factory's <c>Self::new(id, …)</c> call. Each required ctor member
    /// draws its value, in priority order, from an explicit <c>field &lt;- expr</c> initialization, a
    /// same-named auto-bound parameter, <c>None</c> for an unset optional, or a defensive
    /// <c>Default::default()</c> (a required+unset member is a validator-rejected case). Each trailing
    /// <paramref name="defaultedParams"/> member (#1380) draws from the same sources but, since its ctor
    /// parameter is <c>Option&lt;T&gt;</c> while an explicit init/auto-bound value is the plain member
    /// type, wraps that value in <c>Some(...)</c>; an unset one passes <c>None</c>, letting the
    /// constructor apply its declared default.
    /// </summary>
    private static List<string> BuildFactoryCtorArgs(
        FactoryDecl factory, IReadOnlyList<Member> required, IReadOnlyList<Member> defaultedParams,
        RustExpressionTranslator translator, ModelIndex index)
    {
        var initByField = new Dictionary<string, Expr>(StringComparer.Ordinal);
        foreach (Initialization init in factory.Body.OfType<Initialization>())
        {
            initByField.TryAdd(init.Field, init.Value);
        }

        var args = new List<string> { "id" };
        foreach (Member m in required)
        {
            if (initByField.TryGetValue(m.Name, out Expr? value))
            {
                var expectedEnum = ExpectedEnum(m.Type, index, translator.Context);
                var owned = translator.TranslateOwned(value, expectedEnum);
                TypeRef? valueType = translator.InferRenderedType(value);
                args.Add(ReconcileFactoryCtorArg(valueType, m.Type, owned));
            }
            else if (factory.Parameters.FirstOrDefault(p => MemberAnalysis.AutoBinds(p, m)) is { } boundParam)
            {
                // AutoBinds never permits an optional param to bind to a non-optional member, so this
                // only ever needs a wrap in one direction — an optional-declared member bound to a
                // non-optional param — the same "wrap unless already Option-shaped" rule SomeWrapIfNeeded
                // already applies elsewhere (WriteDerived, CarriedDefaultedArg).
                var field = RustNaming.Field(m.Name); // auto-bound same-named parameter
                args.Add(SomeWrapIfNeeded(field, m.Type, boundParam.Type));
            }
            else if (m.Type.IsOptional)
            {
                args.Add("None"); // an unset optional member defaults to None
            }
            else
            {
                // Required + unset (the model only warns, KOI0806). There is no universal Rust default
                // (a value object has no `Default`), so emit a `todo!()` that compiles and panics if the
                // under-specified factory is ever called — the Rust analogue of C#'s `default!`.
                args.Add($"todo!(\"factory must supply the required field `{RustNaming.Field(m.Name)}`\")");
            }
        }

        foreach (Member m in defaultedParams)
        {
            if (initByField.TryGetValue(m.Name, out Expr? value))
            {
                var expectedEnum = ExpectedEnum(m.Type, index, translator.Context);
                var owned = translator.TranslateOwned(value, expectedEnum);
                TypeRef? valueType = translator.InferRenderedType(value);

                // The ctor parameter is unconditionally Option<T> regardless of the member's own
                // declared optionality (see the `m.Type with { IsOptional = true }` precedent below at
                // `ctorParams.AddRange`), so reconcile against a forced-optional view of the declared
                // type — otherwise NeedsSomeWrap would wrongly come back false for a plain
                // (non-optional-declared) defaulted member.
                args.Add(ReconcileFactoryCtorArg(valueType, m.Type with { IsOptional = true }, owned));
            }
            else if (factory.Parameters.FirstOrDefault(p => MemberAnalysis.AutoBinds(p, m)) is { } boundParam)
            {
                // Same guard for an auto-bound same-named parameter: AutoBinds permits a `T?`-typed
                // parameter to bind to an optional-declared member, so the parameter itself may already
                // be Option-typed.
                var field = RustNaming.Field(m.Name);
                args.Add(boundParam.Type.IsOptional ? field : $"Some({field})");
            }
            else
            {
                args.Add("None"); // unset — the constructor applies the declared default
            }
        }

        return args;
    }

    /// <summary>
    /// Reconciles an explicit-init factory ctor argument's already-translated owned Rust expression
    /// against the member's <paramref name="declared"/> type, reusing the same shared
    /// <see cref="BranchReconciliation"/> decision (#1368) every code emitter's ternary-branch
    /// reconciliation already applies (#1344, and Java's own #1519/PR #1540 <c>ReconcileFactoryCtorArg</c>)
    /// rather than a hand-rolled, per-target duplicate (#1543). Composed exactly as
    /// <c>WriteReconciledBranch</c>/Java's version do: widen inside, wrap outside.
    /// <see cref="BranchReconciliation.NeedsWiden"/> widens a non-optional <c>Int</c> value to
    /// <c>Decimal</c>; <see cref="BranchReconciliation.NeedsOptionalWiden"/> does the same when the value
    /// is itself <c>Option</c>-typed, via <c>.map(Decimal::from)</c> instead (an already-<c>Option</c>-shaped
    /// value can't be widened with a bare call); <see cref="BranchReconciliation.NeedsSomeWrap"/> lifts a
    /// non-optional value into <c>Some(...)</c> against an optional-declared member.
    ///
    /// <para><b>One dimension <see cref="BranchReconciliation"/> deliberately doesn't model</b> (mirrors
    /// #975's widen-only conditional-join rule): the <c>Decimal</c> → <c>Int</c> NARROWING direction, which
    /// Rust's ctor-arg coercion also defensively supports — real, validator-unreachable-but-tested behavior
    /// (see <c>RustConformanceTests.Factory_explicit_init_of_an_optional_declared_required_member_from_an_option_typed_narrowing_numeric_body_is_map_coerced</c>).
    /// When neither widen dimension fires, fall back to the pre-existing, unchanged
    /// <see cref="NumericCoercionWrap"/>/<see cref="OptionBodyNumericCoercionMap"/> pickers (via
    /// <see cref="CoerceNumericBody"/>), against the member's underlying (non-optional) type exactly as
    /// before this migration — preserving today's byte-identical narrowing output.</para>
    /// </summary>
    private static string ReconcileFactoryCtorArg(TypeRef? valueType, TypeRef declared, string body)
    {
        BranchReconciliation needs = BranchReconciliation.Classify(valueType, declared);
        var coerced = needs.NeedsWiden ? $"Decimal::from({body})"
            : needs.NeedsOptionalWiden ? $"{body}.map(Decimal::from)"
            : CoerceNumericBody(UnderlyingType(declared), valueType, body);
        return needs.NeedsSomeWrap ? $"Some({coerced})" : coerced;
    }

    /// <summary>
    /// The enum type name a declared position expects, or <c>null</c> when it is not enum-typed — the
    /// hint <see cref="RustExpressionTranslator"/> uses to bind a bare variant reference shared by two
    /// enums to the right one.
    /// <para>Resolved context-aware (#1870), exactly like the event-payload site above (#1834) and
    /// <see cref="RustTypeMapper.IsEnum"/>: an explicit <c>Context.Type</c> qualifier wins, else the
    /// enclosing bounded context. The flat lookup this replaces was decided by whichever context
    /// declared a type of that simple name LAST in source order (R13.2 lets two contexts legally share
    /// one), so an unrelated <c>value Kind</c> in a sibling context suppressed the hint and the bare
    /// variant bound to the wrong enum — on this target a hard <c>rustc</c> E0308, since the emitted
    /// path names a variant of the wrong enum type.</para>
    /// <para>This is NOT "strictly additive", and must not be justified that way:
    /// <see cref="ModelIndex.Classify(string?, string)"/> consults the CONTEXT-LOCAL declaration BEFORE
    /// <c>ClassifyBuiltIn</c>, so on a model declaring <c>value List</c> a context-aware call answers
    /// <c>Value</c> where the flat one answered <c>List</c>. That inversion is precisely why
    /// <c>ExpressionChecker</c>'s built-in-only queries must NOT be threaded with a context (see the
    /// allowlist note in <c>FlatModelIndexLookupGuardTests</c>, and the #1715 regression it cites).</para>
    /// <para>What is true for THESE sites is narrower: the result is only ever compared against
    /// <see cref="TypeKind.Enum"/> — a kind <c>ClassifyBuiltIn</c> can never return — so the answer is
    /// never consumed as "is this a built-in?", and resolving the context-local declaration first can only
    /// move the hint towards the declaration the reference site actually sees. Safe here; do not copy this
    /// justification to a site that asks a built-in-only question.</para>
    /// </summary>
    private static string? ExpectedEnum(TypeRef type, ModelIndex index, string? context) =>
        index.Classify(type.Qualifier ?? context, type.Name) == TypeKind.Enum ? type.Name : null;

    /// <summary>The enum type expected on the RHS of a transition (so a bare enum member qualifies).</summary>
    private static string? TransitionEnum(Member? field, ModelIndex index, string? context) =>
        field is not null ? ExpectedEnum(field.Type, index, context) : null;

    // ----------------------------------------------------------------------
    // Identity newtype
    // ----------------------------------------------------------------------

    /// <summary>
    /// Emits a branded identity newtype (e.g. <c>OrderId(String)</c>) with a constructor and accessor.
    /// When <paramref name="withGenerator"/> (a String-backed id whose entity has a factory) it also
    /// gains a <c>generate()</c> associated fn that mints a fresh v4 UUID — the factory's identity source.
    /// </summary>
    private void EmitIdType(StringBuilder body, string idName, (string RustType, bool IsString) backing, bool withGenerator = false)
    {
        var name = RustNaming.ToPascalCase(idName);
        body.Append('\n');
        body.Append("/// A branded identity value.\n");
        body.Append("#[derive(Debug, Clone, PartialEq, Eq, Hash)]\n");
        body.Append("pub struct ").Append(name).Append('(').Append(backing.RustType).Append(");\n\n");
        body.Append("impl ").Append(name).Append(" {\n");
        if (backing.IsString)
        {
            body.Append(Indent).Append("pub fn new(value: impl Into<String>) -> Self { ").Append(name).Append("(value.into()) }\n");
            body.Append(Indent).Append("pub fn value(&self) -> &str { &self.0 }\n");
        }
        else
        {
            body.Append(Indent).Append("pub fn new(value: ").Append(backing.RustType).Append(") -> Self { ").Append(name).Append("(value) }\n");
            body.Append(Indent).Append("pub fn value(&self) -> ").Append(backing.RustType).Append(" { self.0 }\n");
        }

        if (withGenerator && backing.IsString)
        {
            body.Append(Indent).Append("/// Mints a fresh, random identity (a v4 UUID) — the source of factory-created ids.\n");
            body.Append(Indent).Append("pub fn generate() -> Self { ").Append(name).Append("(uuid::Uuid::new_v4().to_string()) }\n");
        }

        body.Append("}\n");
    }

    /// <summary>
    /// True when an entity has a <em>minting</em> factory and a String-backed (Guid) identity — the case
    /// where the factory mints ids via <c>&lt;Id&gt;::generate()</c> (a v4 UUID), which both the
    /// <c>generate()</c> emission and the <c>uuid</c> Cargo dependency gate on. A factory that supplies
    /// its identity as an explicit parameter (#324) does NOT mint, so it is excluded — otherwise an
    /// explicit-id-only entity would dangle an unused <c>generate()</c> and pull in the <c>uuid</c> crate
    /// for nothing. Keeping the two sites on one predicate stops them drifting (a generator without its
    /// dependency would not compile).
    /// </summary>
    private static bool MintsUuidIdentity(EntityDecl entity) =>
        entity.Factories.Any(f => !MemberAnalysis.FactoryProvidesExplicitId(entity, f)) && IdBacking(entity).IsString;

    /// <summary>The Rust backing type of an entity's identity, plus whether it is String-backed.</summary>
    private static (string RustType, bool IsString) IdBacking(EntityDecl entity) => entity.IdStrategy switch
    {
        IdentityStrategy.Sequence => ("i64", false),
        IdentityStrategy.Natural => entity.IdBackingType == "Int" ? ("i64", false) : ("String", true),
        _ => ("String", true), // Guid: a String-backed brand (dependency-light; no uuid crate).
    };

    /// <summary>Emits a standalone identity newtype for an id referenced in a context but not owned by a local entity.</summary>
    private void EmitUnownedIdType(StringBuilder body, string idName)
    {
        EmitIdType(body, idName, ("String", true));
    }

    /// <summary>
    /// The id types referenced in a context but not owned by any of its entities (e.g. a foreign
    /// <c>ProductId</c> used as a field type), in deterministic order — materialized as standalone
    /// branded newtypes so the references resolve.
    /// </summary>
    private static IEnumerable<string> OrderedUnownedIds(ContextNode ctx, ModelIndex index)
    {
        var owned = new HashSet<string>(ctx.AllEntities().Select(e => e.IdentityName), StringComparer.Ordinal);
        var seen = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var idName in index.IdTypeNames)
        {
            if (!owned.Contains(idName) && IsReferencedInContext(ctx, idName))
            {
                seen.Add(idName);
            }
        }
        return seen;
    }

    private static bool IsReferencedInContext(ContextNode ctx, string idName)
    {
        foreach (TypeDecl t in ctx.AllTypeDecls())
        {
            IEnumerable<TypeRef> types = t switch
            {
                ValueObjectDecl v => v.Members.Select(m => m.Type),
                EntityDecl e => e.Members.Select(m => m.Type)
                    .Concat(e.Commands.SelectMany(c => c.Parameters.Select(p => p.Type)))
                    .Concat(e.Factories.SelectMany(f => f.Parameters.Select(p => p.Type))),
                EventDecl ev => ev.Members.Select(m => m.Type),
                IntegrationEventDecl iev => iev.Members.Select(m => m.Type),
                _ => Array.Empty<TypeRef>()
            };
            if (types.Any(tr => TypeRefMentions(tr, idName)))
            {
                return true;
            }
        }
        return false;
    }

    private static bool TypeRefMentions(TypeRef type, string name) =>
        type.Name == name
        || (type.Element is not null && TypeRefMentions(type.Element, name))
        || (type.Value is not null && TypeRefMentions(type.Value, name));
}
