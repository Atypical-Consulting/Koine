using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The behavioral slice of <see cref="PythonEmitter"/>: an entity's <c>command</c>s (mutating
/// instance methods), <c>create</c> factories (<c>@classmethod</c>s), and the domain/integration
/// <c>event</c>s those commands/factories emit (frozen-dataclass DTOs). Mirrors the C#/TS emitters'
/// command/factory/event contract — <c>requires</c> guards raise
/// <see cref="PyRuntime"/>'s <c>DomainInvariantViolationError</c>, <c>f -&gt; v</c> transitions
/// reassign fields, <c>emit Ev(...)</c> records onto a per-aggregate event buffer, and a
/// <c>result</c>/return value (or the constructed instance, for a factory) is returned — rendered as
/// idiomatic, <c>mypy --strict</c>-clean Python.
/// <para>
/// <b>Domain-event recording.</b> Koine events emit as plain <c>@dataclass(frozen=True)</c> DTOs with
/// no shared base class (per the Python design: structural eq/hash come free, no behavior), so the
/// recording buffer is typed <c>list[object]</c> — every frozen-dataclass event is an <c>object</c>.
/// An entity that emits any event gains a non-constructor <c>_domain_events</c> field
/// (<c>field(default_factory=list, init=False)</c>), a read-only <c>domain_events</c> property
/// returning a <c>tuple[object, ...]</c> snapshot, and a <c>clear_domain_events()</c> drain — the
/// Python analogue of the C# aggregate's <c>DomainEvents</c>/<c>ClearDomainEvents</c> and the TS
/// <c>domainEvents</c> getter.
/// </para>
/// <para>
/// <b>Parameter-vs-self scoping.</b> Inside a command/factory body the construct's PARAMETERS are
/// locals (rendered bare, snake_case); the entity's own members render as <c>self.&lt;snake&gt;</c>
/// (Property mode). Parameters are pushed via <see cref="PythonExpressionTranslator.PushLocal"/> while
/// guards/transitions/emit payloads are translated and popped before the post-mutation invariant
/// re-check, so an entity invariant reads persisted state, not a same-named parameter — exactly the
/// C#/TS ordering.
/// </para>
/// </summary>
public sealed partial class PythonEmitter
{
    // ----------------------------------------------------------------------
    // Domain-event recording buffer (emitted into the entity body)
    // ----------------------------------------------------------------------

    /// <summary>True when any command or factory of the entity records a domain event (mirrors C#/TS).</summary>
    private static bool EmitsEvents(EntityDecl entity) =>
        entity.Commands.SelectMany(c => c.Body).OfType<EmitClause>().Any()
        || entity.Factories.SelectMany(f => f.Body).OfType<EmitClause>().Any();

    /// <summary>
    /// Emits the domain-event buffer onto an entity that records events: a non-constructor
    /// <c>_domain_events: list[object]</c> field, a read-only <c>domain_events</c> property, and a
    /// <c>clear_domain_events()</c> drain. Events share no base class (each is a frozen dataclass), so
    /// the buffer is <c>list[object]</c>; the property returns an immutable <c>tuple[object, ...]</c>
    /// snapshot. The field is <c>init=False</c> with a fresh-list default factory, so it never appears
    /// in the dataclass constructor and never shares a mutable default.
    /// </summary>
    private static void WriteDomainEventsBuffer(StringBuilder sb)
    {
        sb.Append('\n');
        sb.Append(Indent).Append("_domain_events: list[object] = field(default_factory=list, init=False)\n");
        sb.Append('\n');
        sb.Append(Indent).Append("@property\n");
        sb.Append(Indent).Append("def domain_events(self) -> tuple[object, ...]:\n");
        sb.Append(Indent).Append(Indent).Append("\"\"\"The domain events recorded so far, in order (a read-only snapshot).\"\"\"\n");
        sb.Append(Indent).Append(Indent).Append("return tuple(self._domain_events)\n");
        sb.Append('\n');
        sb.Append(Indent).Append("def clear_domain_events(self) -> None:\n");
        sb.Append(Indent).Append(Indent).Append("\"\"\"Drains the recorded domain events after they have been dispatched.\"\"\"\n");
        sb.Append(Indent).Append(Indent).Append("self._domain_events.clear()\n");
    }

    /// <summary>
    /// True when any command of the entity <c>publish</c>es an integration event (R19). No factory
    /// counterpart: the grammar admits <c>publish</c> in command bodies only.
    /// </summary>
    private static bool PublishesEvents(EntityDecl entity) =>
        entity.Commands.SelectMany(c => c.Body).OfType<PublishClause>().Any();

    /// <summary>
    /// Emits the integration-event buffer onto an entity that publishes (R19): the published-language
    /// counterpart of <see cref="WriteDomainEventsBuffer"/>, deliberately a SEPARATE collection —
    /// the two have distinct delivery (in-process dispatch vs. the transactional outbox), so they are
    /// never merged. Same <c>list[object]</c>/<c>tuple[object, ...]</c> shape, matching this emitter's
    /// own published-language convention at the outbox seam (<c>enqueue(integration_event: object)</c>).
    /// </summary>
    private static void WriteIntegrationEventsBuffer(StringBuilder sb)
    {
        sb.Append('\n');
        sb.Append(Indent).Append("_integration_events: list[object] = field(default_factory=list, init=False)\n");
        sb.Append('\n');
        sb.Append(Indent).Append("@property\n");
        sb.Append(Indent).Append("def integration_events(self) -> tuple[object, ...]:\n");
        sb.Append(Indent).Append(Indent).Append("\"\"\"The integration events published so far, in order (a read-only snapshot).\"\"\"\n");
        sb.Append(Indent).Append(Indent).Append("return tuple(self._integration_events)\n");
        sb.Append('\n');
        sb.Append(Indent).Append("def clear_integration_events(self) -> None:\n");
        sb.Append(Indent).Append(Indent).Append("\"\"\"Drains the published integration events after they have been enqueued.\"\"\"\n");
        sb.Append(Indent).Append(Indent).Append("self._integration_events.clear()\n");
    }

    // ----------------------------------------------------------------------
    // Command — mutating instance method
    // ----------------------------------------------------------------------

    /// <summary>
    /// Emits a Koine <c>command</c> as a mutating instance method on the entity:
    /// <c>def &lt;snake&gt;(self, &lt;params&gt;) -&gt; &lt;ret&gt;:</c>. The body mirrors the
    /// C#/TS order exactly:
    /// <list type="number">
    ///   <item>each <c>requires</c> precondition raises <c>DomainInvariantViolationError</c> when it
    ///   does not hold (checked before any mutation);</item>
    ///   <item>each <c>f -&gt; v</c> transition reassigns <c>self.&lt;field&gt; = &lt;value&gt;</c>
    ///   (the entity is a mutable <c>@dataclass(eq=False)</c>, so a direct assignment is correct —
    ///   no <c>object.__setattr__</c>);</item>
    ///   <item>after a transition, the entity invariants are re-checked (<c>self.__post_init__()</c>,
    ///   the Python analogue of the C# <c>CheckInvariants()</c>) so an invalid post-state throws before
    ///   any event is recorded;</item>
    ///   <item>each <c>emit Ev(...)</c> records the constructed event DTO onto the buffer;</item>
    ///   <item>a <c>result</c> value is returned (a command with neither a result nor a declared
    ///   return type returns <c>None</c>).</item>
    /// </list>
    /// Command parameters are locals while the guards/transitions/emit payloads are translated (so a
    /// payload referencing a parameter renders bare); they are popped before the re-check so an
    /// invariant reads persisted <c>self.*</c> state.
    /// </summary>
    private void WriteCommand(StringBuilder sb, EntityDecl entity, CommandDecl cmd, PythonExpressionTranslator translator, PythonTypeMapper typeMapper, ModelIndex index)
    {
        var name = PythonNaming.EscapeIdentifier(PythonNaming.ToSnakeCase(cmd.Name));
        var entityName = PythonNaming.ToPascalCase(entity.Name);
        var memberTypes = entity.Members.ToDictionary(m => m.Name, m => m.Type, StringComparer.Ordinal);

        // A declared return type renders `-> <T>`; a `result` value with no declared type infers from
        // its own expression's annotation; an effect-only command returns `None`.
        var returnType = cmd.ReturnType is { } rt ? typeMapper.Map(rt, translator.Context) : "None";

        sb.Append('\n');
        sb.Append(Indent).Append("def ").Append(name).Append("(self");
        foreach (Param p in cmd.Parameters)
        {
            sb.Append(", ").Append(PythonNaming.EscapeIdentifier(PythonNaming.ToSnakeCase(p.Name)))
              .Append(": ").Append(typeMapper.Map(p.Type, translator.Context));
        }
        sb.Append(") -> ").Append(returnType).Append(":\n");
        var afterSignature = sb.Length;

        WriteDoc(sb, cmd.Doc, Indent + Indent);

        // Command parameters are locals inside the body (members render as `self.<snake>`).
        foreach (Param p in cmd.Parameters)
        {
            translator.PushLocal(p.Name, p.Type);
        }

        var requires = cmd.Body.OfType<RequiresClause>().ToList();
        var transitions = cmd.Body.OfType<Transition>().ToList();
        var emits = cmd.Body.OfType<EmitClause>().ToList();
        var publishes = cmd.Body.OfType<PublishClause>().ToList();
        ResultClause? result = cmd.Body.OfType<ResultClause>().FirstOrDefault();

        // 1. Preconditions — checked before any mutation.
        foreach (RequiresClause req in requires)
        {
            WriteRequiresGuard(sb, entityName, req, translator, Indent + Indent);
        }

        // Positive renderings of the preconditions, used to suppress a state-machine reachability
        // guard that would merely restate one of them (the C# `requiresConds` suppression). The
        // top-level translator wraps a comparison in parens; strip a balanced outer pair so the
        // comparison is against the same bare form the source conditions are built in — robust to
        // whether or how the translator parenthesizes.
        var requiresConds = new HashSet<string>(
            requires.Select(r => StripOuterParens(
                translator.Translate(r.Condition, PythonExpressionTranslator.NameMode.Property))),
            StringComparer.Ordinal);

        // 2. State transitions: direct field reassignment (the entity is NOT frozen). When a state
        //    machine governs the field, a reachability guard precedes the assignment (mirroring the
        //    C# `WriteStateMachineGuard`) — unless it would just restate a precondition.
        foreach (Transition tr in transitions)
        {
            var expectedEnum = memberTypes.TryGetValue(tr.Field, out TypeRef? ft) && index.Classify(ft.Qualifier ?? translator.Context, ft.Name) == TypeKind.Enum
                ? ft.Name : null;

            // A single-source guard that merely restates a precondition is suppressed; both sides are
            // compared in the same bare (paren-stripped) form (see `requiresConds` above).
            if (expectedEnum is not null
                && BuildStateMachineConditions(entity, tr, expectedEnum, translator, index, cmd.Parameters) is { } conds
                && !(conds.Count == 1 && requiresConds.Contains(conds[0].Positive)))
            {
                WriteStateMachineGuard(sb, entityName, conds, tr.Field, ((IdentifierExpr)tr.Value).Name);
            }

            // A transition assigns STRAIGHT INTO the target member's declared slot, so its value is
            // reconciled against that member's declared type (#1887) through the same
            // TranslateReconciled every sibling call site in this family already uses — the factory's
            // explicit `field -> expr` initialization (#1732), the `result` expression and the
            // emit/publish payload (#1875), the member default initializer (#1880) and the
            // derived-member body (#1888). An `Int`-typed value on a `Decimal`-declared member
            // previously emitted a bare `self.amount = 5` into a `Decimal`-annotated field: a real
            // `mypy --strict` assignment error. Rust closed this same site at #1511.
            var value = ft is not null
                ? translator.TranslateReconciled(tr.Value, PythonExpressionTranslator.NameMode.Property, expectedEnum, ft)
                : translator.Translate(tr.Value, PythonExpressionTranslator.NameMode.Property, expectedEnum);
            sb.Append(Indent).Append(Indent).Append("self.")
              .Append(PythonNaming.EscapeIdentifier(PythonNaming.ToSnakeCase(tr.Field)))
              .Append(" = ").Append(value).Append('\n');
        }

        // Translate the result FIRST, in the same scope as the emit payloads (parameters as locals,
        // members as `self.*`), so the statement builders can substitute it. If the same value is
        // also a WHOLE payload argument it is hoisted into a single `__result` computed once —
        // mirroring the C#/TS emitters. The whole-argument rule is
        // <see cref="ResultHoist.ShouldSubstitute"/>'s — exact, never a substring — so a sibling
        // argument that merely shares a prefix (`self.tax_rate` vs a `self.tax` result) is intact.
        //
        // Widen the result expression toward the command's declared return type (#1511) — an
        // Int-inferred `result` against a `: Decimal` return would otherwise emit an uncoerced
        // `return self.tax` that mypy --strict rejects. Reuses the same TranslateReconciled decision
        // the factory-ctor-arg (#1732) and event-payload (below, #1875) call sites already apply.
        string? resultExpr = result is not null
            ? cmd.ReturnType is { } returnDecl
                ? translator.TranslateReconciled(result.Value, PythonExpressionTranslator.NameMode.Property, cmd.ReturnType?.Name, returnDecl)
                : translator.Translate(result.Value, PythonExpressionTranslator.NameMode.Property, cmd.ReturnType?.Name)
            : null;

        // A parameter the model spells `__result` must not collide with the hoisted local (#1857).
        var hoistLocal = ResultHoist.LocalName(cmd.Parameters.SelectMany(p =>
            new[] { p.Name, PythonNaming.EscapeIdentifier(PythonNaming.ToSnakeCase(p.Name)) }));

        // The emit payloads translate while parameters are still in scope (they may reference
        // parameters); they are written AFTER the re-check.
        var emitStatements = emits.Select(e => BuildEmitStatement(e, translator, index, "self.", resultExpr, hoistLocal)).ToList();
        // Publish payloads translate in the SAME scope, for the same reason (R19), and join the SAME
        // `__result` hoist: a non-deterministic expression such as `now` must be evaluated ONCE per
        // command, so an `emit` and a `publish` of it record the identical instant.
        var publishStatements = publishes.Select(p => BuildPublishStatement(p, translator, index, resultExpr, hoistLocal)).ToList();
        var hoistResult = emitStatements.Any(s => s.Hoisted) || publishStatements.Any(s => s.Hoisted);

        // Parameters leave scope BEFORE the re-check: entity invariants reference only persisted
        // state, which must render as `self.*`, not a parameter that shares a field's name.
        foreach (Param p in cmd.Parameters)
        {
            translator.PopLocal(p.Name);
        }

        // 3. Re-check entity invariants after the state change (re-run __post_init__, the shared guard
        //    method) so an invalid post-state throws before any event is recorded.
        if (transitions.Count > 0 && entity.Invariants.Count > 0)
        {
            sb.Append(Indent).Append(Indent).Append("self.__post_init__()\n");
        }

        // 4. Compute the hoisted result (once) BEFORE the events so a payload can carry the same
        //    value without recomputing it — but AFTER the re-check, so an invalid post-state still
        //    throws before anything is computed or recorded.
        if (hoistResult)
        {
            sb.Append(Indent).Append(Indent).Append(hoistLocal).Append(" = ").Append(resultExpr).Append('\n');
        }

        // 5. Record events (only reached once preconditions + re-check pass): the intra-aggregate
        //    domain events first, then the integration events leaving the context (R19), so the
        //    recording order reads inside-out.
        foreach (var stmt in emitStatements)
        {
            sb.Append(Indent).Append(Indent).Append(stmt.Text).Append('\n');
        }

        foreach (var stmt in publishStatements)
        {
            sb.Append(Indent).Append(Indent).Append(stmt.Text).Append('\n');
        }

        // 6. Return the result value (the terminal statement). An effect-only command has no return.
        if (resultExpr is not null)
        {
            sb.Append(Indent).Append(Indent).Append("return ")
              .Append(hoistResult ? hoistLocal : resultExpr).Append('\n');
        }

        // An empty command (`command submit {}`) with no docstring has no statement at all: a syntax error.
        if (sb.Length == afterSignature)
        {
            sb.Append(Indent).Append(Indent).Append("pass\n");
        }
    }

    // ----------------------------------------------------------------------
    // State-machine reachability guards (R7), ported from the C# emitter
    // ----------------------------------------------------------------------

    /// <summary>One legal source of a transition: its positive reachability check and the negation.</summary>
    private readonly record struct PyStateSource(string Positive, string Negated);

    /// <summary>
    /// Removes one balanced outer parenthesis pair if the whole string is wrapped in it
    /// (<c>(a == b)</c> → <c>a == b</c>), leaving a string with unbalanced or no outer parens
    /// untouched (<c>(a) and (b)</c> stays as-is). Used to compare a translator-rendered, top-level-
    /// parenthesized precondition against a bare-built source condition.
    /// </summary>
    private static string StripOuterParens(string s)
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
                // The opening paren closes before the end → the outer pair isn't a single wrapper.
                if (depth == 0 && i != s.Length - 1)
                {
                    return s;
                }
            }
        }

        return s[1..^1];
    }

    /// <summary>
    /// Builds the reachability conditions for a state-machine-governed transition with a literal
    /// target: the set of legal source states (each optionally guarded) the current state must be one
    /// of. Returns <c>null</c> when the field has no state machine or the target is dynamic
    /// (non-literal) — the Python analogue of the C# <c>BuildStateMachineConditions</c>. Command
    /// parameters are popped while a per-rule guard is translated so a same-named parameter cannot
    /// shadow the persisted member it must read.
    /// </summary>
    private static List<PyStateSource>? BuildStateMachineConditions(
        EntityDecl entity, Transition tr, string enumType,
        PythonExpressionTranslator translator, ModelIndex index, IReadOnlyList<Param> commandParams)
    {
        StatesDecl? states = entity.States.FirstOrDefault(s => s.Field == tr.Field);
        if (states is null || tr.Value is not IdentifierExpr stateRef
            || !index.EnumsDeclaring(stateRef.Name).Contains(enumType))
        {
            return null; // no state machine, or a dynamic (non-literal) target
        }

        var sources = states.Rules.Where(r => r.To.Contains(stateRef.Name)).ToList();
        if (sources.Count == 0)
        {
            return null; // unreachable target — already a semantic error (KOI0703)
        }

        var prop = "self." + PythonNaming.EscapeIdentifier(PythonNaming.ToSnakeCase(tr.Field));
        var enumName = PythonNaming.ToPascalCase(enumType);

        foreach (Param p in commandParams)
        {
            translator.PopLocal(p.Name);
        }

        var conditions = sources.Select(r =>
        {
            var fromMember = PythonNaming.ToUpperSnake(r.From);
            var srcEq = $"{prop} == {enumName}.{fromMember}";
            if (r.Guard is null)
            {
                // A bare source: its negation is the simple `!=` (no wrapping needed).
                return new PyStateSource(srcEq, $"{prop} != {enumName}.{fromMember}");
            }

            // A guarded source: keep the guard parenthesized so an `or` guard binds below the `and`
            // joining the source check.
            var guard = translator.Translate(r.Guard, PythonExpressionTranslator.NameMode.Property);
            var positive = $"{srcEq} and ({guard})";
            return new PyStateSource(positive, $"not ({positive})");
        }).ToList();

        foreach (Param p in commandParams)
        {
            translator.PushLocal(p.Name, p.Type);
        }

        return conditions;
    }

    /// <summary>
    /// Emits a reachability guard from prebuilt source conditions: the transition is illegal unless
    /// the current state is one of the legal sources. The test is the De Morgan negation
    /// (<c>not a and not b</c>) so it reads as a plain "is none of these", raising
    /// <c>DomainInvariantViolationError</c> — the Python analogue of the C# <c>WriteStateMachineGuard</c>.
    /// </summary>
    private static void WriteStateMachineGuard(
        StringBuilder sb, string entityName, IReadOnlyList<PyStateSource> conditions, string field, string targetState)
    {
        var test = string.Join(" and ", conditions.Select(c => c.Negated));

        // Several bare sources collapse to one `not in (...)`: a chain of `!=` after a preceding
        // `requires status == X` narrowing trips mypy --strict's comparison-overlap (#2126).
        var bare = conditions.Select(c => c.Negated.Split(" != ")).ToList();
        if (conditions.Count > 1 && bare.All(p => p.Length == 2 && p[0] == bare[0][0] && !p[1].Contains(' ')))
        {
            test = $"{bare[0][0]} not in ({string.Join(", ", bare.Select(p => p[1]))})";
        }

        sb.Append(Indent).Append(Indent).Append("if ").Append(test).Append(":\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("raise DomainInvariantViolationError(\"")
          .Append(entityName).Append("\", \"illegal transition of ").Append(field).Append(" to ").Append(targetState).Append("\")\n");
    }

    // ----------------------------------------------------------------------
    // Factory — @classmethod creation
    // ----------------------------------------------------------------------

    /// <summary>
    /// Emits a Koine <c>create</c> factory as a <c>@classmethod</c>:
    /// <c>def &lt;snake&gt;(cls, &lt;params&gt;) -&gt; &lt;Entity&gt;:</c>. The body mirrors the
    /// C#/TS factory contract:
    /// <list type="number">
    ///   <item>obtain the identity first, so it is in scope for the preconditions and payloads — mint
    ///   it (<c>id = &lt;IdName&gt;.new()</c>) by default, or bind it to an explicit identity-typed
    ///   parameter (#324) instead of generating;</item>
    ///   <item>each <c>requires</c> precondition raises before any state is constructed;</item>
    ///   <item>construct the instance (<c>instance = cls(...)</c>), each constructor field drawn — in
    ///   priority order — from an explicit <c>field &lt;- value</c> initialization, a same-named
    ///   factory parameter (auto-bind), the member's own default, or <c>None</c> for an optional field
    ///   (a required field with no source was already flagged upstream and is omitted, so the
    ///   constructor raises a clear missing-argument error);</item>
    ///   <item>record any creation events onto the freshly-built instance;</item>
    ///   <item>return the instance.</item>
    /// </list>
    /// The synthetic <c>id</c> and the factory's parameters are locals; entity members are NOT in
    /// scope (the aggregate does not exist yet), so a guard/payload references only parameters and
    /// <c>id</c>.
    /// </summary>
    private void WriteFactory(StringBuilder sb, EntityDecl entity, string name, string idName, FactoryDecl factory,
        IReadOnlyList<Member> ctorMembers, PythonExpressionTranslator translator, PythonTypeMapper typeMapper, ModelIndex index)
    {
        var methodName = PythonNaming.EscapeIdentifier(PythonNaming.ToSnakeCase(factory.Name));

        sb.Append('\n');
        sb.Append(Indent).Append("@classmethod\n");
        sb.Append(Indent).Append("def ").Append(methodName).Append("(cls");
        foreach (Param p in factory.Parameters)
        {
            sb.Append(", ").Append(PythonNaming.EscapeIdentifier(PythonNaming.ToSnakeCase(p.Name)))
              .Append(": ").Append(typeMapper.Map(p.Type, translator.Context));
        }
        sb.Append(") -> ").Append(name).Append(":\n");

        WriteDoc(sb, factory.Doc, Indent + Indent);

        // Factory scope: the synthetic `id` and the factory's parameters are locals (entity members
        // are not in scope — the aggregate does not exist yet).
        translator.PushLocal("id", new TypeRef(entity.IdentityName));
        foreach (Param p in factory.Parameters)
        {
            translator.PushLocal(p.Name, p.Type);
        }

        var requires = factory.Body.OfType<RequiresClause>().ToList();
        var inits = factory.Body.OfType<Initialization>().ToList();
        var emits = factory.Body.OfType<EmitClause>().ToList();

        // 1. Identity (no side effects), in scope for preconditions + payloads. By default mint it
        //    (`<IdName>.new()`); when the factory supplies it as an explicit identity-typed parameter
        //    (#324), bind `id` to that parameter instead — omit when the parameter is already named
        //    `id`, else alias it (`id = book_id`).
        FactoryIdBinding idBinding = FactoryIdBinding.ResolveFactoryId(
            entity, factory, name => PythonNaming.EscapeIdentifier(PythonNaming.ToSnakeCase(name)));
        switch (idBinding.Source)
        {
            case FactoryIdSource.Generate:
                sb.Append(Indent).Append(Indent).Append("id = ").Append(idName).Append(".new()\n");
                break;
            case FactoryIdSource.Alias:
                sb.Append(Indent).Append(Indent).Append("id = ").Append(idBinding.AliasFrom).Append('\n');
                break;
            case FactoryIdSource.ParamProvidesIdDirectly:
                // The `id` parameter already provides the local — emit nothing.
                break;
        }

        // 2. Preconditions — checked before any state is constructed.
        foreach (RequiresClause req in requires)
        {
            WriteRequiresGuard(sb, name, req, translator, Indent + Indent);
        }

        // 3. Construct. Each ctor member draws its value, in priority order, from: an explicit
        //    `field <- value` init; a same-named factory parameter (auto-bind, MemberAnalysis.AutoBinds
        //    — matching type shape and never binding an optional parameter into a non-optional
        //    member); the member's own default; `None` for an optional field; else omit
        //    (required+unset, already flagged upstream — the constructor then raises a clear
        //    missing-argument error).
        var initByField = new Dictionary<string, Expr>(StringComparer.Ordinal);
        foreach (Initialization i in inits)
        {
            initByField.TryAdd(i.Field, i.Value);
        }

        var args = new List<string> { "id=id" };
        foreach (Member m in ctorMembers)
        {
            var field = PythonNaming.EscapeIdentifier(PythonNaming.ToSnakeCase(m.Name));
            if (initByField.TryGetValue(m.Name, out Expr? value))
            {
                var expectedEnum = index.Classify(m.Type.Qualifier ?? translator.Context, m.Type.Name) == TypeKind.Enum ? m.Type.Name : null;
                args.Add($"{field}={translator.TranslateReconciled(value, PythonExpressionTranslator.NameMode.Property, expectedEnum, m.Type)}");
            }
            else if (factory.Parameters.Any(p => MemberAnalysis.AutoBinds(p, m)))
            {
                args.Add($"{field}={field}");
            }
            else if (m.Initializer is not null)
            {
                // Reconciled against the member's declared type exactly like the explicit-init branch
                // above (#1880) — the fallback fed a bare `int` into a `Decimal` constructor argument.
                args.Add($"{field}={translator.TranslateReconciled(m.Initializer, NameModeForDefault(), m.Type.Name, m.Type)}");
            }
            else if (m.Type.IsOptional)
            {
                args.Add($"{field}=None");
            }
            // else: required + unset — omit (validated upstream; constructor surfaces the gap).
        }
        sb.Append(Indent).Append(Indent).Append("instance = cls(").Append(string.Join(", ", args)).Append(")\n");

        // 4. Record creation events (payloads may reference `id` and parameters) onto the instance.
        // A factory has no `result` clause, so no hoist ever applies here — take the text only.
        var emitStatements = emits.Select(e => BuildEmitStatement(e, translator, index, "instance.").Text).ToList();

        foreach (Param p in factory.Parameters)
        {
            translator.PopLocal(p.Name);
        }
        translator.PopLocal("id");

        foreach (var stmt in emitStatements)
        {
            sb.Append(Indent).Append(Indent).Append(stmt).Append('\n');
        }

        sb.Append(Indent).Append(Indent).Append("return instance\n");
    }

    // ----------------------------------------------------------------------
    // requires guard + emit statement (shared by command/factory)
    // ----------------------------------------------------------------------

    /// <summary>
    /// Emits one <c>requires</c> precondition as a throwing guard:
    /// <c>if not (&lt;condition&gt;): raise DomainInvariantViolationError("&lt;Entity&gt;", "&lt;message&gt;")</c>.
    /// A <c>when</c>-guarded condition (<see cref="GuardExpr"/>) only asserts the body where the guard
    /// holds. Mirrors the value-object invariant guard's negation handling.
    /// </summary>
    private void WriteRequiresGuard(StringBuilder sb, string typeName, RequiresClause req, PythonExpressionTranslator translator, string indent)
    {
        const PythonExpressionTranslator.NameMode mode = PythonExpressionTranslator.NameMode.Property;

        string test;
        if (req.Condition is GuardExpr guard)
        {
            test = translator.Translate(guard.Condition, mode) + " and " + Negate(translator.Translate(guard.Body, mode));
        }
        else
        {
            test = Negate(translator.Translate(req.Condition, mode));
        }

        sb.Append(indent).Append("if ").Append(test).Append(":\n");
        sb.Append(indent).Append(Indent).Append("raise DomainInvariantViolationError(\"").Append(typeName).Append("\", ")
          .Append(RuleLiteral(req.Message ?? "requirement not met")).Append(")\n");
    }

    /// <summary>
    /// Builds the <c>&lt;prefix&gt;_domain_events.append(Ev(&lt;field&gt;=&lt;value&gt;, …))</c>
    /// statement for an <c>emit</c> clause. Arguments are keyword-named per the event's emitted field
    /// names (so positional ordering is irrelevant) and translated in the surrounding scope (params as
    /// locals, members as <c>self.*</c>). The Python analogue of the C#/TS <c>BuildEmitStatement</c>.
    /// <para>When <paramref name="hoistedResultExpr"/> is supplied, an argument whose WHOLE rendered
    /// form equals it becomes the <see cref="ResultHoist.LocalName"/> local and <c>Hoisted</c> is
    /// returned true, so the caller knows to bind it (#1838). Because Python emits KEYWORD arguments,
    /// the match runs against the VALUE half alone — comparing the <c>field=value</c> composite would
    /// never match and would silently disable the hoist — and the substitution keeps the keyword:
    /// <c>at=__result</c>.</para>
    /// </summary>
    private (string Text, bool Hoisted) BuildEmitStatement(
        EmitClause emit, PythonExpressionTranslator translator, ModelIndex index, string targetPrefix,
        string? hoistedResultExpr = null, string hoistLocal = ResultHoist.DefaultLocalName)
    {
        // Context-aware, in lockstep with `ValidateEmit` (#1834) — see BuildPublishStatement below:
        // the flat ModelIndex view is last-write-wins across same-named events in sibling contexts.
        if (!index.TryGetDecl(translator.Context, emit.EventName, out TypeDecl decl) || decl is not EventDecl ev)
        {
            return ($"# unknown event '{emit.EventName}'", false);
        }

        var eventMemberNames = new HashSet<string>(ev.Members.Select(m => m.Name), StringComparer.Ordinal);
        var ctorFields = ev.Members.Where(m => !MemberAnalysis.IsDerived(m, eventMemberNames)).ToList();
        var argByField = emit.Args.ToDictionary(a => a.Field, a => a.Value, StringComparer.Ordinal);

        var hoist = new ResultHoist.HoistTracker(hoistedResultExpr);
        var args = ctorFields
            .Where(f => argByField.ContainsKey(f.Name))
            .Select(f =>
            {
                var field = PythonNaming.EscapeIdentifier(PythonNaming.ToSnakeCase(f.Name));
                var expectedEnum = index.Classify(f.Type.Qualifier ?? translator.Context, f.Type.Name) == TypeKind.Enum ? f.Type.Name : null;
                // Widen a payload argument toward its event member's declared type (#1511) — an
                // Int-inferred argument against a Decimal-declared field would otherwise emit an
                // uncoerced value that mypy --strict rejects (#1875).
                var rendered = translator.TranslateReconciled(argByField[f.Name], PythonExpressionTranslator.NameMode.Property, expectedEnum, f.Type);
                // Substitute the hoisted local only when the WHOLE value is the result expression; a
                // substring match (a sibling argument sharing a prefix) must NOT be rewritten. The
                // comparison is on the VALUE half alone — the emitted `field=value` pair never matches.
                return hoist.Substitute(rendered, $"{field}={rendered}", $"{field}={hoistLocal}");
            })
            .ToList(); // Materialise: the tracker only latches while the sequence is enumerated.

        var eventName = PythonNaming.ToPascalCase(ev.Name);
        return ($"{targetPrefix}_domain_events.append({eventName}({string.Join(", ", args)}))", hoist.Hoisted);
    }

    /// <summary>
    /// Builds the <c>self._integration_events.append(Ev(&lt;field&gt;=&lt;value&gt;, …))</c> statement for
    /// a <c>publish</c> clause (R19) — the published-language counterpart of
    /// <see cref="BuildEmitStatement"/>. The name resolves to an <see cref="IntegrationEventDecl"/>
    /// (KOI1420 guarantees it by emit time). No target prefix: the grammar admits <c>publish</c> in a
    /// command body only, so the target is always <c>self</c>.
    /// <para>Resolution is CONTEXT-AWARE, exactly as <c>EntityBehaviorValidator.ValidatePublish</c>
    /// resolves it: two contexts may each legally publish a same-named integration event with DIFFERENT
    /// payloads (R14), and the flat <see cref="ModelIndex"/> view is last-write-wins (#1796 review).</para>
    /// <para>A publish argument takes part in the SAME hoist as an emit one (#1838): a
    /// non-deterministic expression rendered inline here would be a SECOND evaluation, so the
    /// published contract would stop mirroring the domain event it accompanies. Keyword-argument
    /// caveat as in <see cref="BuildEmitStatement"/>: the match is against the VALUE half only.</para>
    /// </summary>
    private (string Text, bool Hoisted) BuildPublishStatement(
        PublishClause publish, PythonExpressionTranslator translator, ModelIndex index,
        string? hoistedResultExpr = null, string hoistLocal = ResultHoist.DefaultLocalName)
    {
        if (!index.TryGetDecl(translator.Context, publish.EventName, out TypeDecl decl) || decl is not IntegrationEventDecl ev)
        {
            return ($"# unknown integration event '{publish.EventName}'", false);
        }

        var eventMemberNames = new HashSet<string>(ev.Members.Select(m => m.Name), StringComparer.Ordinal);
        var ctorFields = ev.Members.Where(m => !MemberAnalysis.IsDerived(m, eventMemberNames)).ToList();
        var argByField = publish.Args.ToDictionary(a => a.Field, a => a.Value, StringComparer.Ordinal);

        var hoist = new ResultHoist.HoistTracker(hoistedResultExpr);
        var args = ctorFields
            .Where(f => argByField.ContainsKey(f.Name))
            .Select(f =>
            {
                var field = PythonNaming.EscapeIdentifier(PythonNaming.ToSnakeCase(f.Name));
                var expectedEnum = index.Classify(f.Type.Qualifier ?? translator.Context, f.Type.Name) == TypeKind.Enum ? f.Type.Name : null;
                // Widen a payload argument toward its event member's declared type (#1511) — an
                // Int-inferred argument against a Decimal-declared field would otherwise emit an
                // uncoerced value that mypy --strict rejects (#1875).
                var rendered = translator.TranslateReconciled(argByField[f.Name], PythonExpressionTranslator.NameMode.Property, expectedEnum, f.Type);
                // Substitute the hoisted local only when the WHOLE value is the result expression; a
                // substring match (a sibling argument sharing a prefix) must NOT be rewritten. The
                // comparison is on the VALUE half alone — the emitted `field=value` pair never matches.
                return hoist.Substitute(rendered, $"{field}={rendered}", $"{field}={hoistLocal}");
            })
            .ToList(); // Materialise: the tracker only latches while the sequence is enumerated.

        var eventName = PythonNaming.ToPascalCase(ev.Name);
        return ($"self._integration_events.append({eventName}({string.Join(", ", args)}))", hoist.Hoisted);
    }

    // ----------------------------------------------------------------------
    // Domain / integration events — frozen-dataclass DTOs
    // ----------------------------------------------------------------------

    /// <summary>
    /// Emits a domain <c>event</c> or <c>integration event</c> as a pure <c>@dataclass(frozen=True)</c>
    /// DTO: each declared member becomes a typed, snake_case field; frozen gives structural equality
    /// and hashing for free. An event carries no behavior and no shared base class. Constant-default
    /// members carry a dataclass default and are ordered after non-defaulted fields (the dataclass
    /// rule), exactly as a value object's fields are. Integration-event field types are already
    /// validated to be primitives/enums/ids/other integration events; the emitter just renders them.
    /// </summary>
    private EmittedFile EmitEvent(PyEmitContext emit, string rawName, string? doc, IReadOnlyList<Member> members, string ns, PythonTypeMapper typeMapper, string kind)
    {
        var name = PythonNaming.ToPascalCase(rawName);
        var memberNames = new HashSet<string>(members.Select(m => m.Name), StringComparer.Ordinal);

        var fields = members.Where(m => !MemberAnalysis.IsDerived(m, memberNames)).ToList();
        var derived = members.Where(m => MemberAnalysis.IsDerived(m, memberNames)).ToList();
        var ordered = fields.OrderBy(m => HasDefault(m) ? 1 : 0).ToList();

        // Per-member import hint for Assemble (issue #1742, the fifth call site of the
        // #1701/#1712/#1716/#1718 gap): a member's own import must resolve against ITS declared
        // type's context — the member's explicit `Context.Type` qualifier when present, else this
        // event's own context — not unconditionally this event's own context. Like a repository or
        // service (#1718), an event isn't tied to one entity's own field set, so it gets its own
        // dictionary built from scratch.
        var eventContext = ContextOf(ns);
        var symbolContext = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Member m in members)
        {
            CollectImportHints(m.Type, eventContext, symbolContext);
        }

        var translator = new PythonExpressionTranslator(emit.Index, members, emit.EnumMemberToType, typeMapper, ContextOf(ns), regexMatchTimeoutMs: _options.RegexMatchTimeoutMs);

        var sb = new StringBuilder();
        sb.Append("@dataclass(frozen=True)\n");
        var isIntegration = kind == DddKind.IntegrationEvent;
        sb.Append("class ").Append(name).Append(isIntegration ? "(IntegrationEvent):\n" : ":\n");

        if (!string.IsNullOrEmpty(doc))
        {
            WriteDoc(sb, doc, Indent);
        }

        if (ordered.Count == 0 && string.IsNullOrEmpty(doc) && derived.Count == 0 && !isIntegration)
        {
            sb.Append(Indent).Append("pass\n");
        }

        foreach (Member m in ordered)
        {
            WriteDoc(sb, MemberDoc(m), Indent);
            var field = PythonNaming.EscapeIdentifier(PythonNaming.ToSnakeCase(m.Name));
            sb.Append(Indent).Append(field).Append(": ").Append(typeMapper.Map(m.Type, translator.Context));
            if (DefaultExpr(m, translator, emit.Index) is { } def)
            {
                sb.Append(" = ").Append(def);
            }
            sb.Append('\n');
        }

        // The marker's occurrence metadata (#2117), defaulted at construction; last so it follows any
        // required field (mirrors the C# `OccurredOn { get; init; } = UtcNow`).
        if (isIntegration && !ordered.Any(m => PythonNaming.ToSnakeCase(m.Name) == "occurred_on"))
        {
            sb.Append(Indent).Append("occurred_on: datetime = field(default_factory=Instant.now)\n");
        }

        // Computed (derived) event members as read-only @property getters (rare, but supported for
        // parity with the value-object emitter). Reconciled against the member's OWN declared type
        // (#1888) — the third rendering of this call site, the one only Python has (the other targets do
        // not emit a derived getter on an event at all).
        foreach (Member m in derived)
        {
            sb.Append('\n');
            sb.Append(Indent).Append("@property\n");
            sb.Append(Indent).Append("def ").Append(PythonNaming.EscapeIdentifier(PythonNaming.ToSnakeCase(m.Name)))
              .Append("(self) -> ").Append(typeMapper.Map(m.Type, translator.Context)).Append(":\n");
            WriteDoc(sb, m.Doc, Indent + Indent);
            sb.Append(Indent).Append(Indent).Append("return ")
              .Append(translator.TranslateReconciled(m.Initializer!, PythonExpressionTranslator.NameMode.Property, EnumExpected(m, emit.Index, translator.Context), m.Type)).Append('\n');
        }

        return new EmittedFile(
            PathFor(ns, KindFolder.Events, rawName),
            Assemble(emit, ns, sb.ToString(), name, symbolContext),
            Kind: kind);
    }
}
