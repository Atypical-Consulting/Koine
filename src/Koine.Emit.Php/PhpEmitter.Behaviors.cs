using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The behavioral slice of <see cref="PhpEmitter"/>: an entity's <c>command</c>s (mutating
/// instance methods), <c>create</c> factories (static methods returning a new instance), and the
/// domain/integration <c>event</c>s those commands/factories emit (<c>final class</c> DTOs with
/// <c>public readonly</c> promoted properties — PHP 8.1-valid, since readonly classes are 8.2).
/// Mirrors the C#/Python/TS emitters' command/factory/event contract — <c>requires</c> guards throw
/// <c>\Koine\Runtime\DomainInvariantViolationException</c>, <c>f -&gt; v</c> transitions reassign
/// properties, <c>emit Ev(...)</c> records onto a per-aggregate event buffer, and a
/// <c>result</c>/return value (or the constructed instance, for a factory) is returned — rendered as
/// idiomatic PHP 8.1.
/// <para>
/// <b>Domain-event recording.</b> Koine events emit as <c>final class</c> DTOs (readonly props) with no
/// shared base class (each is a plain value-object). An entity that emits any event gains a private
/// <c>$domainEvents = []</c> property (not a constructor parameter), a <c>domainEvents(): array</c>
/// snapshot accessor, a <c>releaseDomainEvents(): array</c> drain, and a
/// <c>clearDomainEvents(): void</c> — the PHP analogue of the C# aggregate's
/// <c>DomainEvents</c>/<c>ClearDomainEvents</c>.
/// </para>
/// <para>
/// <b>Parameter-vs-this scoping.</b> Inside a command/factory body the construct's parameters are
/// locals (rendered as <c>$camelParam</c>); the entity's own members render as
/// <c>$this-&gt;camelProp</c> (Property mode). Parameters are pushed via
/// <see cref="PhpExpressionTranslator.PushLocal"/> while guards/transitions/emit payloads are
/// translated and popped before the post-mutation invariant re-check, so an entity invariant reads
/// persisted state, not a same-named parameter — exactly the C#/Python/TS ordering.
/// </para>
/// </summary>
public sealed partial class PhpEmitter
{
    // -----------------------------------------------------------------------
    // Domain-event recording buffer
    // -----------------------------------------------------------------------

    /// <summary>True when any command or factory of the entity records a domain event.</summary>
    private static bool EmitsEvents(EntityDecl entity) =>
        entity.Commands.SelectMany(c => c.Body).OfType<EmitClause>().Any()
        || entity.Factories.SelectMany(f => f.Body).OfType<EmitClause>().Any();

    /// <summary>
    /// Emits the domain-event buffer members into the entity class body: a private
    /// <c>$domainEvents = []</c> property, a <c>domainEvents(): array</c> snapshot accessor,
    /// a <c>releaseDomainEvents(): array</c> drain that returns and clears, and a
    /// <c>clearDomainEvents(): void</c>.
    /// </summary>
    private static void WriteDomainEventsBuffer(StringBuilder sb)
    {
        sb.Append('\n');
        sb.Append(Indent).Append("/** @var list<object> */\n");
        sb.Append(Indent).Append("private array $domainEvents = [];\n");

        sb.Append('\n');
        sb.Append(Indent).Append("/**\n");
        sb.Append(Indent).Append(" * Returns a snapshot of recorded domain events (read-only).\n");
        sb.Append(Indent).Append(" *\n");
        sb.Append(Indent).Append(" * @return list<object>\n");
        sb.Append(Indent).Append(" */\n");
        sb.Append(Indent).Append("public function domainEvents(): array\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("return $this->domainEvents;\n");
        sb.Append(Indent).Append("}\n");

        sb.Append('\n');
        sb.Append(Indent).Append("/**\n");
        sb.Append(Indent).Append(" * Returns all recorded domain events and clears the buffer.\n");
        sb.Append(Indent).Append(" *\n");
        sb.Append(Indent).Append(" * @return list<object>\n");
        sb.Append(Indent).Append(" */\n");
        sb.Append(Indent).Append("public function releaseDomainEvents(): array\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("$events = $this->domainEvents;\n");
        sb.Append(Indent).Append(Indent).Append("$this->domainEvents = [];\n");
        sb.Append(Indent).Append(Indent).Append("return $events;\n");
        sb.Append(Indent).Append("}\n");

        sb.Append('\n');
        sb.Append(Indent).Append("/** Clears the domain event buffer without returning the events. */\n");
        sb.Append(Indent).Append("public function clearDomainEvents(): void\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("$this->domainEvents = [];\n");
        sb.Append(Indent).Append("}\n");
    }

    /// <summary>
    /// True when any command of the entity <c>publish</c>es an integration event (R19). No factory
    /// counterpart: the grammar admits <c>publish</c> in command bodies only.
    /// </summary>
    private static bool PublishesEvents(EntityDecl entity) =>
        entity.Commands.SelectMany(c => c.Body).OfType<PublishClause>().Any();

    /// <summary>
    /// Emits the integration-event buffer members into the entity class body (R19): the
    /// published-language counterpart of <see cref="WriteDomainEventsBuffer"/>, a deliberately
    /// SEPARATE buffer — the two have distinct delivery (in-process dispatch vs. the transactional
    /// outbox), so they are never merged. Same member set: a private
    /// <c>$integrationEvents = []</c> property, an <c>integrationEvents(): array</c> snapshot, a
    /// <c>releaseIntegrationEvents(): array</c> drain, and a <c>clearIntegrationEvents(): void</c>.
    /// </summary>
    private static void WriteIntegrationEventsBuffer(StringBuilder sb)
    {
        sb.Append('\n');
        sb.Append(Indent).Append("/** @var list<object> */\n");
        sb.Append(Indent).Append("private array $integrationEvents = [];\n");

        sb.Append('\n');
        sb.Append(Indent).Append("/**\n");
        sb.Append(Indent).Append(" * Returns a snapshot of published integration events (read-only).\n");
        sb.Append(Indent).Append(" *\n");
        sb.Append(Indent).Append(" * @return list<object>\n");
        sb.Append(Indent).Append(" */\n");
        sb.Append(Indent).Append("public function integrationEvents(): array\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("return $this->integrationEvents;\n");
        sb.Append(Indent).Append("}\n");

        sb.Append('\n');
        sb.Append(Indent).Append("/**\n");
        sb.Append(Indent).Append(" * Returns all published integration events and clears the buffer.\n");
        sb.Append(Indent).Append(" *\n");
        sb.Append(Indent).Append(" * @return list<object>\n");
        sb.Append(Indent).Append(" */\n");
        sb.Append(Indent).Append("public function releaseIntegrationEvents(): array\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("$events = $this->integrationEvents;\n");
        sb.Append(Indent).Append(Indent).Append("$this->integrationEvents = [];\n");
        sb.Append(Indent).Append(Indent).Append("return $events;\n");
        sb.Append(Indent).Append("}\n");

        sb.Append('\n');
        sb.Append(Indent).Append("/** Clears the integration event buffer without returning the events. */\n");
        sb.Append(Indent).Append("public function clearIntegrationEvents(): void\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("$this->integrationEvents = [];\n");
        sb.Append(Indent).Append("}\n");
    }

    // -----------------------------------------------------------------------
    // Command — mutating instance method
    // -----------------------------------------------------------------------

    /// <summary>
    /// Emits a Koine <c>command</c> as a mutating instance method on the entity:
    /// <c>public function &lt;camel&gt;(&lt;params&gt;): &lt;ret&gt;</c>. The body mirrors the
    /// C#/Python/TS order exactly:
    /// <list type="number">
    ///   <item>each <c>requires</c> precondition throws before any mutation;</item>
    ///   <item>each <c>f -&gt; v</c> transition reassigns <c>$this-&gt;&lt;field&gt;</c>;</item>
    ///   <item>after a transition the entity invariants are re-checked so an invalid post-state
    ///   throws before any event is recorded;</item>
    ///   <item>each <c>emit Ev(...)</c> records the constructed event DTO;</item>
    ///   <item>a <c>result</c> value is returned (no result → <c>void</c>).</item>
    /// </list>
    /// </summary>
    private void WriteCommand(
        StringBuilder sb,
        EntityDecl entity,
        CommandDecl cmd,
        PhpExpressionTranslator translator,
        PhpTypeMapper typeMapper,
        ModelIndex index)
    {
        var methodName = PhpNaming.EscapeIdentifier(PhpNaming.MethodName(cmd.Name));
        var className = PhpNaming.ClassName(entity.Name);
        var memberTypes = entity.Members.ToDictionary(m => m.Name, m => m.Type, StringComparer.Ordinal);
        var returnType = cmd.ReturnType is { } rt ? typeMapper.Map(rt, translator.Context) : "void";

        sb.Append('\n');
        var cmdDocParams = cmd.Parameters
            .Select(p => (PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(p.Name)), p.Type))
            .ToList();
        WriteMethodDoc(sb, Indent, typeMapper, cmdDocParams, cmd.ReturnType, cmd.Doc, translator.Context);
        sb.Append(Indent).Append("public function ").Append(methodName).Append('(');

        var first = true;
        foreach (Param p in cmd.Parameters)
        {
            if (!first)
            {
                sb.Append(", ");
            }

            first = false;
            sb.Append(typeMapper.Map(p.Type, translator.Context)).Append(" $")
              .Append(PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(p.Name)));
        }

        sb.Append("): ").Append(returnType).Append('\n');
        sb.Append(Indent).Append("{\n");

        // Command parameters are locals inside the body.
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
            WriteRequiresGuard(sb, className, req, translator, Indent + Indent);
        }

        // 2. State transitions.
        foreach (Transition tr in transitions)
        {
            var expectedEnum = memberTypes.TryGetValue(tr.Field, out TypeRef? ft)
                && index.Classify(ft.Qualifier ?? translator.Context, ft.Name) == TypeKind.Enum ? ft.Name : null;

            // A state machine on this field guards the (literal) target's reachability, unless that
            // guard is a single source check a precondition already enforces (a verbatim duplicate).
            if (expectedEnum is not null
                && BuildStateMachineConditions(entity, tr, expectedEnum, translator, index, cmd.Parameters) is { } conds
                && !(conds.Count == 1 && requires.Any(r => r.Condition is not GuardExpr
                    && translator.TranslateNegated(r.Condition) == conds[0].Negated)))
            {
                WriteStateMachineGuard(sb, className, conds, tr.Field, ((IdentifierExpr)tr.Value).Name);
            }

            // A transition assigns STRAIGHT INTO the target member's declared slot, so its value is
            // reconciled against that member's declared type (#1887) through the same
            // TranslateReconciled every sibling call site in this family already uses — the factory's
            // explicit `field -> expr` initialization (#1732), the `result` expression and the
            // emit/publish payload (#1875), the member default initializer (#1880) and the
            // derived-member body (#1888). An `Int`-typed value on a `Decimal`-declared member
            // previously emitted a bare `$this->amount = 5;` into a `\Koine\Runtime\Decimal` property:
            // a real `phpstan analyse --level max` assign.propertyType error. Rust closed this same
            // site at #1511.
            var value = ft is not null
                ? translator.TranslateReconciled(tr.Value, PhpExpressionTranslator.NameMode.Property, expectedEnum, ft)
                : translator.Translate(tr.Value, PhpExpressionTranslator.NameMode.Property, expectedEnum);
            var prop = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(tr.Field));
            sb.Append(Indent).Append(Indent).Append("$this->").Append(prop).Append(" = ").Append(value).Append(";\n");
        }

        // Translate the result FIRST, in the same scope as the emit payloads, so the statement
        // builders can substitute it. A command is an instance method, so member references render as
        // `$this->member` (Property mode). If the same value is also a WHOLE payload argument it is
        // hoisted into a single `$__result` computed once — mirroring the C#/TS emitters. The
        // whole-argument rule is <see cref="ResultHoist.ShouldSubstitute"/>'s — exact, never a
        // substring — so a sibling argument sharing a prefix (`$this->taxRate` vs a `$this->tax`
        // result) is left intact.
        //
        // Widen the result expression toward the command's declared return type (#1511) — an
        // Int-inferred `result` against a `: Decimal` return would otherwise emit an uncoerced
        // `return $this->tax;` that phpstan analyse --level max rejects. Reuses the same
        // TranslateReconciled decision the factory-ctor-arg (#1732) and event-payload (below, #1875)
        // call sites already apply.
        string? resultExpr = result is not null
            ? cmd.ReturnType is { } returnDecl
                ? translator.TranslateReconciled(result.Value, PhpExpressionTranslator.NameMode.Property, cmd.ReturnType?.Name, returnDecl)
                : translator.Translate(result.Value, PhpExpressionTranslator.NameMode.Property, cmd.ReturnType?.Name)
            : null;

        // A parameter the model spells `__result` must not collide with the hoisted local (#1857).
        var hoistLocal = ResultHoist.LocalName(cmd.Parameters.SelectMany(p =>
            new[] { p.Name, PhpNaming.EscapeIdentifier(p.Name) }));

        var emitStatements = emits.Select(e =>
            BuildEmitStatement(e, translator, index, "$this->", PhpExpressionTranslator.NameMode.Property, resultExpr, hoistLocal)).ToList();
        // Publish payloads translate in the SAME scope, for the same reason (R19), and join the SAME
        // `$__result` hoist: a non-deterministic expression such as `now` must be evaluated ONCE per
        // command, so an `emit` and a `publish` of it record the identical instant.
        var publishStatements = publishes.Select(p =>
            BuildPublishStatement(p, translator, index, PhpExpressionTranslator.NameMode.Property, resultExpr, hoistLocal)).ToList();
        var hoistResult = emitStatements.Any(s => s.Hoisted) || publishStatements.Any(s => s.Hoisted);

        // Parameters leave scope BEFORE the re-check.
        foreach (Param p in cmd.Parameters)
        {
            translator.PopLocal(p.Name);
        }

        // 3. Re-check entity invariants after the state change.
        if (transitions.Count > 0 && entity.Invariants.Count > 0)
        {
            sb.Append(Indent).Append(Indent).Append("$this->checkInvariants();\n");

            // phpstan forgets a property's narrowing across the (possibly impure) re-check call, so a
            // member this command just set to a present value would read as optional again in the event
            // payloads below. Re-assert it; the assignment above makes it true by construction.
            foreach (Transition tr in transitions)
            {
                if (memberTypes.TryGetValue(tr.Field, out TypeRef? mt) && mt.IsOptional && translator.IsPresentValue(tr.Value))
                {
                    sb.Append(Indent).Append(Indent).Append("\\assert($this->")
                      .Append(PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(tr.Field))).Append(" !== null);\n");
                }
            }
        }

        // 4. Compute the hoisted result (once) BEFORE the events so a payload can carry the same
        //    value without recomputing it — but AFTER the re-check, so an invalid post-state still
        //    throws before anything is computed or recorded.
        if (hoistResult)
        {
            sb.Append(Indent).Append(Indent).Append('$').Append(hoistLocal)
              .Append(" = ").Append(resultExpr).Append(";\n");
        }

        // 5. Record events: the intra-aggregate domain events first, then the integration events
        //    leaving the context (R19), so the recording order reads inside-out.
        foreach (var stmt in emitStatements)
        {
            sb.Append(Indent).Append(Indent).Append(stmt.Text).Append(";\n");
        }

        foreach (var stmt in publishStatements)
        {
            sb.Append(Indent).Append(Indent).Append(stmt.Text).Append(";\n");
        }

        // 6. Return the result value.
        if (resultExpr is not null)
        {
            sb.Append(Indent).Append(Indent).Append("return ")
              .Append(hoistResult ? "$" + hoistLocal : resultExpr).Append(";\n");
        }

        sb.Append(Indent).Append("}\n");
    }

    // -----------------------------------------------------------------------
    // Factory — static creation method
    // -----------------------------------------------------------------------

    /// <summary>
    /// Emits a Koine <c>create</c> factory as a <c>public static function</c> returning the entity.
    /// The body mirrors the C#/Python/TS factory contract:
    /// <list type="number">
    ///   <item>obtain the identity — mint it (<c>$id = &lt;IdName&gt;::generate()</c>) by default, or bind
    ///   it to an explicit identity-typed parameter (#324) instead of generating;</item>
    ///   <item>check preconditions;</item>
    ///   <item>construct the instance;</item>
    ///   <item>record creation events;</item>
    ///   <item>return the instance.</item>
    /// </list>
    /// </summary>
    private void WriteFactory(
        StringBuilder sb,
        EntityDecl entity,
        string name,
        string idName,
        FactoryDecl factory,
        IReadOnlyList<Member> ctorMembers,
        PhpExpressionTranslator translator,
        PhpTypeMapper typeMapper,
        ModelIndex index)
    {
        var methodName = PhpNaming.EscapeIdentifier(PhpNaming.MethodName(factory.Name));

        sb.Append('\n');
        var factoryDocParams = factory.Parameters
            .Select(p => (PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(p.Name)), p.Type))
            .ToList();
        WriteMethodDoc(sb, Indent, typeMapper, factoryDocParams, null, factory.Doc, translator.Context);
        sb.Append(Indent).Append("public static function ").Append(methodName).Append('(');

        var first = true;
        foreach (Param p in factory.Parameters)
        {
            if (!first)
            {
                sb.Append(", ");
            }

            first = false;
            sb.Append(typeMapper.Map(p.Type, translator.Context)).Append(" $")
              .Append(PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(p.Name)));
        }

        sb.Append("): self\n");
        sb.Append(Indent).Append("{\n");

        // Factory scope: synthetic `id` and factory parameters are locals.
        translator.PushLocal("id", new TypeRef(entity.IdentityName));
        foreach (Param p in factory.Parameters)
        {
            translator.PushLocal(p.Name, p.Type);
        }

        var requires = factory.Body.OfType<RequiresClause>().ToList();
        var inits = factory.Body.OfType<Initialization>().ToList();
        var emits = factory.Body.OfType<EmitClause>().ToList();

        // 1. Identity. By default mint it (`<IdName>::generate()`); when the factory supplies it as an
        //    explicit identity-typed parameter (#324), bind `$id` to that parameter instead — omit when
        //    the parameter is already named `id`, else alias it (`$id = $bookId;`).
        FactoryIdBinding idBinding = FactoryIdBinding.ResolveFactoryId(
            entity, factory, name => PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(name)));
        switch (idBinding.Source)
        {
            case FactoryIdSource.Generate:
                sb.Append(Indent).Append(Indent).Append("$id = ").Append(idName).Append("::generate();\n");
                break;
            case FactoryIdSource.Alias:
                sb.Append(Indent).Append(Indent).Append("$id = $").Append(idBinding.AliasFrom).Append(";\n");
                break;
            case FactoryIdSource.ParamProvidesIdDirectly:
                // The `id` parameter already provides the local — emit nothing.
                break;
        }

        // 2. Preconditions.
        foreach (RequiresClause req in requires)
        {
            WriteRequiresGuard(sb, name, req, translator, Indent + Indent);
        }

        // 3. Construct the instance.
        var initByField = new Dictionary<string, Expr>(StringComparer.Ordinal);
        foreach (Initialization i in inits)
        {
            initByField.TryAdd(i.Field, i.Value);
        }

        // Walk the ctor members in the SAME order the constructor signature uses (defaulted/optional
        // last), so a positional `new self($id, …)` call's args line up with the reordered
        // parameters. A required member with no value source (the model only WARNS — KOI0806) has
        // nothing to put in its slot; leaving it out of a POSITIONAL call would shift every
        // following argument a slot left and land the NEXT member's value in THIS member's
        // parameter — silent field corruption whenever the arity happens to line up (#1733). So
        // when any member hits that branch, the WHOLE call switches to PHP 8 named arguments and
        // simply omits that one slot — omission is positionally inert for a named call, and phpstan
        // then reports the honest `missing parameter` instead of either a silent shift or a
        // `never`-typed placeholder (which phpstan flags as unreachable code below it).
        var positionalArgs = new List<string> { "$id" };
        var namedArgs = new List<string> { "id: $id" };
        bool hasUnsourcedRequired = false;
        foreach (Member m in OrderCtorParams(ctorMembers))
        {
            var param = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(m.Name));
            string? value;
            if (initByField.TryGetValue(m.Name, out Expr? initValue))
            {
                var expectedEnum = index.Classify(m.Type.Qualifier ?? translator.Context, m.Type.Name) == TypeKind.Enum ? m.Type.Name : null;
                // A factory is a STATIC method — Property mode would render an entity-member
                // reference as `$this->member` ("Cannot use $this in a static method"). Use
                // Parameter mode so a bare member renders as `$member` (the factory's params and
                // synthetic `id` are pushed as locals and take precedence anyway).
                value = translator.TranslateReconciled(initValue, PhpExpressionTranslator.NameMode.Parameter, expectedEnum, m.Type);
            }
            else if (factory.Parameters.Any(p => MemberAnalysis.AutoBinds(p, m)))
            {
                value = "$" + param;
            }
            else if (m.Initializer is not null
                && !MemberAnalysis.IsDerived(m, ctorMembers.Select(f => f.Name).ToHashSet()))
            {
                // Reconciled against the member's declared type exactly like the explicit-init branch
                // above (#1880). The constructor PARAMETER's own default is already correct — the two
                // ctor-writing sites pre-fold an Int-kind literal on a Decimal member into a Decimal
                // literal (FoldDecimalConstantDefault, #1030) — but this factory fallback never did, so
                // `new self($id, 5)` fed a bare `int` into a `\Koine\Runtime\Decimal` parameter: a real
                // `phpstan analyse --level max` argument.type error.
                value = translator.TranslateReconciled(m.Initializer, PhpExpressionTranslator.NameMode.Parameter, m.Type.Name, m.Type);
            }
            else if (m.Type.IsOptional)
            {
                value = "null";
            }
            else
            {
                // Required + unset — no slot to fill; the named-argument call below drops it.
                hasUnsourcedRequired = true;
                continue;
            }

            positionalArgs.Add(value);
            namedArgs.Add($"{param}: {value}");
        }

        var callArgs = hasUnsourcedRequired ? namedArgs : positionalArgs;
        sb.Append(Indent).Append(Indent).Append("$instance = new self(")
          .Append(string.Join(", ", callArgs)).Append(");\n");

        // 4. Record creation events (payloads may reference `id` and parameters). A factory is a
        // static method, so use Parameter mode (no `$this->`); `id`/params are locals anyway. A
        // factory has no `result` clause, so no hoist ever applies here — take the text only.
        var emitStatements = emits.Select(e =>
            BuildEmitStatement(e, translator, index, "$instance->", PhpExpressionTranslator.NameMode.Parameter).Text).ToList();

        foreach (Param p in factory.Parameters)
        {
            translator.PopLocal(p.Name);
        }
        translator.PopLocal("id");

        foreach (var stmt in emitStatements)
        {
            sb.Append(Indent).Append(Indent).Append(stmt).Append(";\n");
        }

        sb.Append(Indent).Append(Indent).Append("return $instance;\n");
        sb.Append(Indent).Append("}\n");
    }

    // -----------------------------------------------------------------------
    // Invariant re-check helper method (checkInvariants)
    // -----------------------------------------------------------------------

    /// <summary>
    /// Emits a private <c>checkInvariants(): void</c> method used by commands to re-check
    /// entity invariants after a state transition. This mirrors the Python emitter's re-calling
    /// <c>__post_init__()</c> and the C# emitter's <c>CheckInvariants()</c>.
    /// Members are rendered as <c>$this-&gt;prop</c> (Property mode — this is an instance method,
    /// not a constructor).
    /// </summary>
    private void WriteCheckInvariants(
        StringBuilder sb,
        string className,
        IReadOnlyList<Invariant> invariants,
        PhpExpressionTranslator translator)
    {
        sb.Append('\n');
        sb.Append(Indent).Append("private function checkInvariants(): void\n");
        sb.Append(Indent).Append("{\n");
        foreach (Invariant inv in invariants)
        {
            WriteInvariantPropertyGuard(sb, className, inv, translator);
        }
        sb.Append(Indent).Append("}\n");
    }

    /// <summary>
    /// Like <see cref="WriteInvariantGuard"/> but uses <see cref="PhpExpressionTranslator.NameMode.Property"/>
    /// so member references render as <c>$this-&gt;prop</c> — used inside instance methods
    /// (commands, <c>checkInvariants</c>) where the properties are already assigned.
    /// </summary>
    private static void WriteInvariantPropertyGuard(
        StringBuilder sb,
        string typeName,
        Invariant inv,
        PhpExpressionTranslator translator)
    {
        const PhpExpressionTranslator.NameMode mode = PhpExpressionTranslator.NameMode.Property;

        string test;
        if (inv.Condition is GuardExpr guard)
        {
            var guardStr = translator.Translate(guard.Condition, mode);
            var bodyNeg = translator.TranslateNegated(guard.Body);
            test = guardStr + " && " + bodyNeg;
        }
        else
        {
            test = translator.TranslateNegated(inv.Condition);
        }

        sb.Append(Indent).Append(Indent).Append("if (").Append(test).Append(") {\n");
        sb.Append(Indent).Append(Indent).Append(Indent)
          .Append("throw new \\Koine\\Runtime\\DomainInvariantViolationException(")
          .Append('"').Append(typeName).Append('"')
          .Append(", ")
          .Append(RuleLiteral(inv.Message ?? "invariant failed"))
          .Append(");\n");
        sb.Append(Indent).Append(Indent).Append("}\n");
    }

    // -----------------------------------------------------------------------
    // requires guard + emit statement (shared by command/factory)
    // -----------------------------------------------------------------------

    /// <summary>One legal source state of a state-machine transition: its test and the negation of it.</summary>
    private readonly record struct StateSource(string Positive, string Negated, string? Prop = null, string? Case = null);

    /// <summary>
    /// The reachability conditions for a state-machine-governed transition with a literal target: one
    /// per legal source state (a guarded rule keeps its guard). <c>null</c> when the field has no state
    /// machine or the target is dynamic. Mirrors the C# <c>BuildStateMachineConditions</c>; command
    /// parameters leave scope meanwhile so a same-named one cannot shadow the persisted member.
    /// </summary>
    private static List<StateSource>? BuildStateMachineConditions(
        EntityDecl entity, Transition tr, string enumType,
        PhpExpressionTranslator translator, ModelIndex index, IReadOnlyList<Param> commandParams)
    {
        StatesDecl? states = entity.States.FirstOrDefault(s => s.Field == tr.Field);
        if (states is null || tr.Value is not IdentifierExpr stateRef
            || !index.EnumsDeclaring(stateRef.Name).Contains(enumType))
        {
            return null;
        }

        var sources = states.Rules.Where(r => r.To.Contains(stateRef.Name)).ToList();
        if (sources.Count == 0)
        {
            return null; // unreachable target: already a semantic error (KOI0703)
        }

        foreach (Param p in commandParams)
        {
            translator.PopLocal(p.Name);
        }

        const PhpExpressionTranslator.NameMode mode = PhpExpressionTranslator.NameMode.Property;
        var conditions = sources.Select(r =>
        {
            var srcEq = new BinaryExpr(BinaryOp.Eq, new IdentifierExpr(tr.Field), new IdentifierExpr(r.From));
            if (r.Guard is null)
            {
                return new StateSource(
                    translator.Translate(srcEq, mode, enumType), translator.TranslateNegated(srcEq, mode, enumType),
                    translator.Translate(new IdentifierExpr(tr.Field), mode),
                    translator.Translate(new IdentifierExpr(r.From), mode, enumType));
            }

            var positive = translator.Translate(new BinaryExpr(BinaryOp.And, srcEq, r.Guard), mode, enumType);
            return new StateSource(positive, $"!({positive})");
        }).ToList();

        foreach (Param p in commandParams)
        {
            translator.PushLocal(p.Name, p.Type);
        }

        return conditions;
    }

    /// <summary>
    /// A reachability guard: the transition is illegal unless the current state is one of the legal
    /// sources, written as the De Morgan negation (<c>!a &amp;&amp; !b</c>) so it reads as "is none of these".
    /// </summary>
    private static void WriteStateMachineGuard(
        StringBuilder sb, string className, IReadOnlyList<StateSource> conditions, string field, string targetState)
    {
        var test = string.Join(" && ", conditions.Select(c => c.Negated));

        // Several bare sources collapse to one `!in_array(...)`: a chain of `!==` after the command's
        // own `requires` narrowing reads to phpstan as an always-false `&&` (the Python #2126 twin).
        if (conditions.Count > 1 && conditions.All(c => c.Prop is not null && c.Prop == conditions[0].Prop))
        {
            test = $"!\\in_array({conditions[0].Prop}, [{string.Join(", ", conditions.Select(c => c.Case))}], true)";
        }

        sb.Append(Indent).Append(Indent).Append("if (").Append(test).Append(") {\n");
        sb.Append(Indent).Append(Indent).Append(Indent)
          .Append("throw new \\Koine\\Runtime\\DomainInvariantViolationException(\"").Append(className).Append("\", ")
          .Append(RuleLiteral($"illegal transition of {field} to {targetState}")).Append(");\n");
        sb.Append(Indent).Append(Indent).Append("}\n");
    }

    /// <summary>
    /// Emits one <c>requires</c> precondition as a throwing guard:
    /// <c>if (&lt;negated condition&gt;) { throw new ...; }</c>.
    /// </summary>
    private void WriteRequiresGuard(
        StringBuilder sb,
        string typeName,
        RequiresClause req,
        PhpExpressionTranslator translator,
        string indent)
    {
        string test;
        if (req.Condition is GuardExpr guard)
        {
            var guardStr = translator.Translate(guard.Condition, PhpExpressionTranslator.NameMode.Property);
            var bodyNeg = translator.TranslateNegated(guard.Body);
            test = guardStr + " && " + bodyNeg;
        }
        else
        {
            test = translator.TranslateNegated(req.Condition);
        }

        sb.Append(indent).Append("if (").Append(test).Append(") {\n");
        sb.Append(indent).Append(Indent)
          .Append("throw new \\Koine\\Runtime\\DomainInvariantViolationException(")
          .Append('"').Append(typeName).Append('"')
          .Append(", ")
          .Append(RuleLiteral(req.Message ?? "requirement not met"))
          .Append(");\n");
        sb.Append(indent).Append("}\n");
    }

    /// <summary>
    /// Builds the <c>&lt;prefix&gt;domainEvents[] = new Ev(&lt;field&gt;: &lt;value&gt;, …)</c>
    /// statement for an <c>emit</c> clause. Arguments are positional-ordered per the event's
    /// declared fields and translated in the surrounding scope.
    /// <para>When <paramref name="hoistedResultExpr"/> is supplied, an argument whose WHOLE rendered
    /// form equals it becomes the <c>$__result</c> local and <c>Hoisted</c> is returned true, so the
    /// caller knows to bind it (#1838) — a non-deterministic expression such as <c>now</c> must be
    /// evaluated once, or the recorded payload and the returned value disagree.</para>
    /// </summary>
    private (string Text, bool Hoisted) BuildEmitStatement(
        EmitClause emit,
        PhpExpressionTranslator translator,
        ModelIndex index,
        string targetPrefix,
        PhpExpressionTranslator.NameMode mode,
        string? hoistedResultExpr = null,
        string hoistLocal = ResultHoist.DefaultLocalName)
    {
        // Context-aware, in lockstep with `ValidateEmit` (#1834) — see BuildPublishStatement below:
        // the flat ModelIndex view is last-write-wins across same-named events in sibling contexts.
        if (!index.TryGetDecl(translator.Context, emit.EventName, out TypeDecl decl) || decl is not EventDecl ev)
        {
            return ($"/* unknown event '{emit.EventName}' */", false);
        }

        var memberNames = new HashSet<string>(ev.Members.Select(m => m.Name), StringComparer.Ordinal);
        // Match the event constructor's parameter order (OrderCtorParams moves defaulted/optional
        // fields last), not declaration order, so these positional args bind to the right properties.
        var ctorFields = OrderCtorParams(ev.Members.Where(m => !MemberAnalysis.IsDerived(m, memberNames))).ToList();
        var argByField = emit.Args.ToDictionary(a => a.Field, a => a.Value, StringComparer.Ordinal);

        var hoist = new ResultHoist.HoistTracker(hoistedResultExpr);
        var args = ctorFields
            .Where(f => argByField.ContainsKey(f.Name))
            .Select(f =>
            {
                var expectedEnum = index.Classify(f.Type.Qualifier ?? translator.Context, f.Type.Name) == TypeKind.Enum ? f.Type.Name : null;
                // Widen a payload argument toward its event member's declared type (#1511) — an
                // Int-inferred argument against a Decimal-declared field would otherwise emit an
                // uncoerced value that phpstan analyse --level max rejects (#1875).
                var rendered = translator.TranslateReconciled(argByField[f.Name], mode, expectedEnum, f.Type);
                // Substitute the hoisted local only when the WHOLE argument is the result expression;
                // a substring match (a sibling argument sharing a prefix) must NOT be rewritten.
                return hoist.Substitute(rendered, "$" + hoistLocal);
            })
            .ToList(); // Materialise: the tracker only latches while the sequence is enumerated.

        var eventName = PhpNaming.ClassName(ev.Name);
        return ($"{targetPrefix}domainEvents[] = new {eventName}({string.Join(", ", args)})", hoist.Hoisted);
    }

    /// <summary>
    /// Builds the <c>$this-&gt;integrationEvents[] = new Ev(…)</c> statement for a <c>publish</c>
    /// clause (R19) — the published-language counterpart of <see cref="BuildEmitStatement"/>. The name
    /// resolves to an <see cref="IntegrationEventDecl"/> (KOI1420 guarantees it by emit time). No target
    /// prefix parameter: the grammar admits <c>publish</c> in a command body only, so the target is
    /// always <c>$this</c>.
    /// <para>Resolution is CONTEXT-AWARE, exactly as <c>EntityBehaviorValidator.ValidatePublish</c>
    /// resolves it: two contexts may each legally publish a same-named integration event with DIFFERENT
    /// payloads (R14), and the flat <see cref="ModelIndex"/> view is last-write-wins (#1796 review).</para>
    /// <para>A publish argument takes part in the SAME <c>$__result</c> hoist as an emit one (#1838):
    /// rendering a non-deterministic expression inline here would be a SECOND evaluation, so the
    /// published contract would stop mirroring the domain event it accompanies.</para>
    /// </summary>
    private (string Text, bool Hoisted) BuildPublishStatement(
        PublishClause publish,
        PhpExpressionTranslator translator,
        ModelIndex index,
        PhpExpressionTranslator.NameMode mode,
        string? hoistedResultExpr = null,
        string hoistLocal = ResultHoist.DefaultLocalName)
    {
        if (!index.TryGetDecl(translator.Context, publish.EventName, out TypeDecl decl) || decl is not IntegrationEventDecl ev)
        {
            return ($"/* unknown integration event '{publish.EventName}' */", false);
        }

        var memberNames = new HashSet<string>(ev.Members.Select(m => m.Name), StringComparer.Ordinal);
        var ctorFields = OrderCtorParams(ev.Members.Where(m => !MemberAnalysis.IsDerived(m, memberNames))).ToList();
        var argByField = publish.Args.ToDictionary(a => a.Field, a => a.Value, StringComparer.Ordinal);

        var hoist = new ResultHoist.HoistTracker(hoistedResultExpr);
        var args = ctorFields
            .Where(f => argByField.ContainsKey(f.Name))
            .Select(f =>
            {
                var expectedEnum = index.Classify(f.Type.Qualifier ?? translator.Context, f.Type.Name) == TypeKind.Enum ? f.Type.Name : null;
                // Widen a payload argument toward its event member's declared type (#1511) — an
                // Int-inferred argument against a Decimal-declared field would otherwise emit an
                // uncoerced value that phpstan analyse --level max rejects (#1875).
                var rendered = translator.TranslateReconciled(argByField[f.Name], mode, expectedEnum, f.Type);
                // Substitute the hoisted local only when the WHOLE argument is the result expression;
                // a substring match (a sibling argument sharing a prefix) must NOT be rewritten.
                return hoist.Substitute(rendered, "$" + hoistLocal);
            })
            .ToList(); // Materialise: the tracker only latches while the sequence is enumerated.

        var eventName = PhpNaming.ClassName(ev.Name);
        return ($"$this->integrationEvents[] = new {eventName}({string.Join(", ", args)})", hoist.Hoisted);
    }

    // -----------------------------------------------------------------------
    // Domain / integration events — final class DTOs (readonly promoted props)
    // -----------------------------------------------------------------------

    /// <summary>
    /// Emits a domain <c>event</c> or <c>integration event</c> as a <c>final class</c>
    /// DTO with <c>public readonly</c> promoted properties (PHP 8.1-valid; readonly *classes* are
    /// 8.2): each declared member becomes a typed, camelCase constructor-promoted property. An event
    /// carries no behavior and no shared base class. Constant-default members use constructor
    /// defaults. Integration-event field types are already validated to be safe; the emitter just
    /// renders them.
    /// </summary>
    private EmittedFile EmitEvent(
        PhpEmitContext emit,
        string rawName,
        string? doc,
        IReadOnlyList<Member> members,
        string contextName,
        PhpTypeMapper typeMapper,
        string kind)
    {
        var name = PhpNaming.ClassName(rawName);
        var memberNames = new HashSet<string>(members.Select(m => m.Name), StringComparer.Ordinal);
        var fields = members.Where(m => !MemberAnalysis.IsDerived(m, memberNames)).ToList();

        // Per-member import hint for Assemble/CollectUses (issue #1742, the fifth call site of the
        // #1701/#1712/#1716/#1718 gap): a member's own `use` import must resolve against ITS declared
        // type's context — the member's explicit `Context.Type` qualifier when present, else this
        // event's own context — not unconditionally this event's own context. Like a repository or
        // service (#1718), an event isn't tied to one entity's own field set, so it gets its own
        // dictionary built from scratch.
        var symbolContext = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Member m in members)
        {
            CollectImportHints(m.Type, contextName, symbolContext);
        }

        var translator = new PhpExpressionTranslator(emit.Index, members, emit.EnumMemberToType, context: contextName, regexMatchTimeoutMs: _options.RegexMatchTimeoutMs);

        var sb = new StringBuilder();
        WriteDoc(sb, doc, "");

        // PHP 8.1 floor: readonly *properties* are 8.1, readonly *classes* are 8.2 — so the class
        // is a plain `final class` and immutability comes from the `public readonly` promoted props.
        sb.Append("final class ").Append(name);
        if (kind == DddKind.IntegrationEvent)
        {
            sb.Append(" implements \\Koine\\Runtime\\IntegrationEvent");
        }

        sb.Append('\n');
        sb.Append("{\n");

        // Defaulted/optional members move last so PHP never sees a required parameter after an
        // optional one (phpstan `parameter.requiredAfterOptional`); declaration order is preserved
        // within each group (stable sort). The `emit` statements that construct this event
        // positionally reorder their args to match (BuildEmitStatement).
        var ordered = OrderCtorParams(fields).ToList();

        // PHPDoc refines a promoted property whose native hint loses type info: a bare collection
        // `array` (List/Set/Map) or a generic `Range<T>`. On a promoted constructor parameter the
        // `@param` types both the parameter and the property for phpstan --level max.
        var docParams = ordered
            .Select(m => (PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(m.Name)), m.Type))
            .ToList();
        WriteMethodDoc(sb, Indent, typeMapper, docParams, null, null, contextName);

        // Constructor-promoted readonly properties for all stored fields.
        sb.Append(Indent).Append("public function __construct(\n");

        for (int i = 0; i < ordered.Count; i++)
        {
            Member m = ordered[i];
            var propName = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(m.Name));
            var typeName = typeMapper.Map(m.Type, contextName);
            WriteDeprecatedParamDoc(sb, m);
            sb.Append(Indent).Append(Indent).Append("public readonly ").Append(typeName).Append(" $").Append(propName);

            // Default value for constant-initializer fields. A Decimal default is folded first
            // (FoldDecimalConstantDefault, issue #971) so a computed value never reaches this PHP
            // constant-required position as a method-call chain; every other type's arithmetic
            // already renders as native PHP operators, which are valid constant expressions as-is.
            if (m.Initializer is not null
                && !MemberAnalysis.IsDerived(m, fields.Select(f => f.Name).ToHashSet()))
            {
                var initializer = m.Type.Name == "Decimal" ? FoldDecimalConstantDefault(m.Initializer) : m.Initializer;
                var defaultVal = translator.Translate(initializer, PhpExpressionTranslator.NameMode.Parameter);
                sb.Append(" = ").Append(defaultVal);
            }
            else if (m.Type.IsOptional)
            {
                sb.Append(" = null");
            }

            var sep = i < ordered.Count - 1 ? "," : "";
            sb.Append(sep).Append('\n');
        }

        sb.Append(Indent).Append(") {}\n");

        // Derived members are computed getter methods, as on the C# reference emitter (#1899) --
        // previously dropped silently. Same reconciled-getter shape as a value object's derived member.
        foreach (Member m in members.Where(m => MemberAnalysis.IsDerived(m, memberNames)))
        {
            sb.Append('\n');
            WriteMethodDoc(sb, Indent, typeMapper, NoDocParams, m.Type, DocWithDeprecated(m.Doc, m.Deprecated), contextName);
            sb.Append(Indent).Append("public function ").Append(PhpNaming.MethodName(m.Name)).Append("(): ")
              .Append(typeMapper.Map(m.Type, contextName)).Append('\n');
            sb.Append(Indent).Append("{\n");
            sb.Append(Indent).Append(Indent).Append("return ")
              .Append(translator.TranslateReconciled(m.Initializer!, PhpExpressionTranslator.NameMode.Property, expectedEnum: null, m.Type)).Append(";\n");
            sb.Append(Indent).Append("}\n");
        }

        sb.Append("}\n");

        return new EmittedFile(
            PathFor(contextName, KindFolder.Events, rawName),
            Assemble(contextName, KindFolder.Events, sb.ToString(), name, symbolContext),
            Kind: kind);
    }
}
