using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler.Services;

/// <summary>
/// The target-agnostic <b>model→<c>.koi</c> round-trip seam</b> (#91): the single, validated
/// foundation every Koine Studio visual editor (interactive context map, state-machine editor,
/// guided domain builder, drag-to-edit diagrams) builds on, surfaced identically over the desktop
/// LSP and the browser WASM host. It generalises the narrow <c>koine/glossaryModel</c> precedent —
/// which only round-trips glossary descriptions — to the whole model graph, with four capabilities:
///
/// <list type="number">
///   <item><description><see cref="ModelToJson"/> — serialise the compiled <see cref="KoineModel"/>
///   (or a scoped subtree by qualified name) to the stable <see cref="ModelNode"/> contract an editor
///   drives forms/canvases from.</description></item>
///   <item><description><see cref="MembersOf"/> — enumerate a node's editable children (a value/
///   entity's fields, an enum's members, a state machine's transitions) with kinds + current values,
///   so an editor builds a form without re-parsing.</description></item>
///   <item><description><see cref="EmitKoine"/> — apply a structured edit, <b>validate</b> the
///   resulting model (reuse <see cref="Semantics.SemanticValidator"/>), and on success re-emit the canonical
///   <c>.koi</c> for just the affected declaration via <see cref="Formatting.AstPrinter"/>. An illegal
///   edit returns the <c>KOIxxxx</c> diagnostics instead of broken <c>.koi</c>.</description></item>
///   <item><description><see cref="ApplyEdit"/> — return a span-minimal
///   <see cref="TextEditModel"/> over just the touched declaration (reusing the
///   <see cref="RefactorService"/> edit model) so the client patches the buffer without reflowing the
///   file, preserving surrounding formatting and comments.</description></item>
/// </list>
///
/// <para>Purely target-agnostic: it composes <see cref="Formatting.AstPrinter"/>,
/// <see cref="Semantics.SemanticValidator"/>, and the parser, leaks no C# concept into <c>Ast/</c>, and lives in
/// <c>Services/</c> beside the other editor backends.</para>
/// </summary>
public static partial class ModelRoundTripService
{
    /// <summary>The stable qualified name of the synthetic context-map node under the model root.</summary>
    public const string ContextMapQualifiedName = "$contextMap";

    // ---- Read paths -------------------------------------------------------

    /// <summary>
    /// Projects <paramref name="model"/> into the stable <see cref="ModelNode"/> tree (#91). With no
    /// <paramref name="qualifiedName"/> the synthetic <c>model</c> root is returned, its
    /// <see cref="ModelNode.Children"/> the bounded contexts (then the strategic context map, when
    /// present) in declaration order. With a qualified name only the matching subtree is returned —
    /// the scoped read an editor uses to drive a single form/canvas — or an empty <c>unknown</c> node
    /// when nothing resolves.
    ///
    /// <para><b>Order is stable per list, not per source line.</b> The Ast stores a declaration's kinds in
    /// separate lists (a context's types / policies / services / specs; an entity's state machines /
    /// commands / factories; a service's operations / use cases), so the projection concatenates those
    /// lists in a fixed order and each keeps its own declaration order within the group. Source
    /// interleaving across two groups is therefore not preserved — a policy written above a service still
    /// projects after it. What the contract guarantees is that the sequence is deterministic and that new
    /// groups are <em>appended</em>, never spliced in, so an editor re-reading the tree never sees existing
    /// children reshuffle.</para>
    /// </summary>
    public static ModelNode ModelToJson(KoineModel model, string? qualifiedName = null)
    {
        ModelNode root = BuildRoot(model);
        if (string.IsNullOrEmpty(qualifiedName))
        {
            return root;
        }

        return Find(root, qualifiedName) ?? new ModelNode("unknown", qualifiedName, qualifiedName, [], [], []);
    }

    /// <summary>
    /// Enumerates the editable children (<see cref="ModelNode.Members"/>) of the node addressed by
    /// <paramref name="qualifiedName"/> — a value/entity's fields, an enum's members, a state machine's
    /// transitions, the context map's relations — with their kinds and current values. Empty when the
    /// name does not resolve. Order is stable per list, in the sense <see cref="ModelToJson"/> documents.
    /// </summary>
    public static IReadOnlyList<ModelMember> MembersOf(KoineModel model, string qualifiedName) =>
        Find(BuildRoot(model), qualifiedName)?.Members ?? [];

    /// <summary>Builds the synthetic <c>model</c> root: one child per context, then the context map.</summary>
    private static ModelNode BuildRoot(KoineModel model)
    {
        var children = new List<ModelNode>();
        foreach (ContextNode ctx in model.Contexts)
        {
            children.Add(BuildContext(ctx));
        }

        if (model.ContextMap is { } map && map.Relations.Count > 0)
        {
            children.Add(BuildContextMap(map));
        }

        return new ModelNode("model", "", "", [], children, []);
    }

    private static ModelNode BuildContext(ContextNode ctx)
    {
        var children = new List<ModelNode>();
        foreach (TypeDecl type in ctx.Types)
        {
            children.Add(BuildType(type, ctx.Name));
        }

        // The context's behavioural vocabulary (#483) — policies, services, then specifications —
        // appended after the types so the existing children keep their positions. The read side
        // (read models, queries) rides `ctx.Types`, so it keeps its own declaration position there.
        // Policies and specs get their own `.policies.` / `.specs.` name segment because, unlike a
        // service, their names are not reserved against the type namespace: see BuildPolicy/BuildSpec.
        foreach (PolicyDecl policy in ctx.Policies)
        {
            children.Add(BuildPolicy(policy, ctx.Name));
        }

        foreach (ServiceDecl service in ctx.Services)
        {
            children.Add(BuildService(service, ctx.Name));
        }

        foreach (SpecDecl spec in ctx.Specs)
        {
            children.Add(BuildSpec(spec, ctx.Name));
        }

        return new ModelNode("context", ctx.Name, ctx.Name, [], children, []);
    }

    private static ModelNode BuildType(TypeDecl type, string prefix)
    {
        var qualified = prefix + "." + type.Name;
        return type switch
        {
            AggregateDecl agg => BuildAggregate(agg, qualified),

            EntityDecl entity => BuildEntity(entity, qualified),

            ValueObjectDecl vo => new ModelNode(
                vo.IsQuantity ? "quantity" : "value", qualified, vo.Name,
                vo.Members.Select(FieldMember).ToList(), [], []),

            EnumDecl en => new ModelNode(
                "enum", qualified, en.Name,
                en.Members.Select(EnumMemberOf).ToList(), [], []),

            EventDecl ev => new ModelNode(
                "event", qualified, ev.Name,
                ev.Members.Select(FieldMember).ToList(), [], []),

            IntegrationEventDecl ie => new ModelNode(
                "integration event", qualified, ie.Name,
                ie.Members.Select(FieldMember).ToList(), [], []),

            // The read side (R12.3/R12.4, #483): a read model's projected fields, and a query's
            // criteria followed by the read model it returns.
            ReadModelDecl rm => new ModelNode(
                "read-model", qualified, rm.Name,
                rm.Fields.Select(ReadModelFieldMember).ToList(), [], []),

            QueryDecl q => new ModelNode(
                "query", qualified, q.Name,
                [.. q.Criteria.Select(CriterionMember), new ModelMember("result", "result", FormatType(q.ResultType), null)],
                [], []),

            _ => new ModelNode("type", qualified, type.Name, [], [], []),
        };
    }

    /// <summary>
    /// An aggregate: its nested types, then its behavioural vocabulary (#483) — the repository contract
    /// (at most one) and the aggregate-scoped specifications — appended after them so the existing
    /// children keep their declaration positions. The state machine lives on the ENTITY, not the
    /// aggregate: an aggregate node has no <c>States</c> of its own, so its transitions are <c>[]</c>;
    /// they surface on its root entity child.
    /// </summary>
    private static ModelNode BuildAggregate(AggregateDecl agg, string qualified)
    {
        var children = new List<ModelNode>();
        foreach (TypeDecl type in agg.Types)
        {
            children.Add(BuildType(type, qualified));
        }

        if (agg.Repository is { } repository)
        {
            children.Add(BuildRepository(repository, qualified));
        }

        foreach (SpecDecl spec in agg.Specs)
        {
            children.Add(BuildSpec(spec, qualified));
        }

        return new ModelNode("aggregate", qualified, agg.Name, [], children, []);
    }

    /// <summary>
    /// An entity: its fields as members, then its state machines followed by its behavioural vocabulary
    /// (#483) — the commands and the factories — appended after them so the existing <c>states</c>
    /// children keep their positions.
    /// </summary>
    private static ModelNode BuildEntity(EntityDecl entity, string qualified)
    {
        var children = new List<ModelNode>();
        var stateMembers = new List<List<ModelMember>>();
        foreach (StatesDecl states in entity.States)
        {
            var transitions = TransitionMembers(entity, states);
            stateMembers.Add(transitions);
            children.Add(BuildStates(states, transitions, qualified));
        }

        foreach (CommandDecl command in entity.Commands)
        {
            children.Add(BuildCommand(command, qualified));
        }

        foreach (FactoryDecl factory in entity.Factories)
        {
            children.Add(BuildFactory(factory, qualified));
        }

        return new ModelNode(
            "entity", qualified, entity.Name,
            entity.Members.Select(FieldMember).ToList(),
            children,
            // The flattened per-edge transitions across all the entity's state machines, surfaced
            // on the owner so a consumer needn't parse the nested `.states.<field>` qualifiedName.
            stateMembers.SelectMany(m => m).ToList());
    }

    private static ModelNode BuildStates(StatesDecl states, List<ModelMember> transitions, string entityQualified)
    {
        var qualified = entityQualified + ".states." + states.Field;
        return new ModelNode("states", qualified, states.Field, transitions, [], []);
    }

    /// <summary>
    /// The flattened per-edge transition members for one state machine: one <c>transition</c>
    /// <see cref="ModelMember"/> per declared <c>From → single To</c> pair (a rule with N targets fans
    /// out to N members; a terminal rule with an empty <c>To</c>, e.g. a bare <c>Paid</c>, contributes
    /// none), each carrying the described guard and the correlated triggering command. Shared by the
    /// nested <c>states</c> node and the owner entity node so the fan-out logic lives in one place.
    /// </summary>
    private static List<ModelMember> TransitionMembers(EntityDecl owner, StatesDecl states)
    {
        var members = new List<ModelMember>();
        foreach (StateRule r in states.Rules)
        {
            var guard = r.Guard is null ? null : ExprDescriber.Describe(r.Guard);
            foreach (var to in r.To)
            {
                members.Add(new ModelMember(
                    "transition", r.From, guard, to, TriggeringCommands(owner, states.Field, to)));
            }
        }

        return members;
    }

    /// <summary>
    /// Best-effort correlation of a declared state edge with the commands that drive it: the names (comma-joined, declaration order) of <b>every</b> command on <paramref name="owner"/> whose body assigns <paramref name="toState"/> to
    /// <paramref name="field"/> (a <see cref="Transition"/> <c>field -&gt; toState</c>). Mirrors the
    /// reachability check in <see cref="Semantics.EntityBehaviorValidator"/>. Only literal-state targets
    /// (<see cref="IdentifierExpr"/>) correlate; returns <c>null</c> when no declared command matches.
    /// </summary>
    private static string? TriggeringCommands(EntityDecl owner, string field, string toState)
    {
        var names = owner.Commands
            .Where(c => c.Body.OfType<Transition>().Any(
                tr => tr.Field == field && tr.Value is IdentifierExpr id && id.Name == toState))
            .Select(c => c.Name)
            .ToList();
        return names.Count == 0 ? null : string.Join(", ", names);
    }

    /// <summary>
    /// An aggregate's repository contract (R11.3): one <c>operation</c> member per explicitly declared
    /// mutating operation — none when the aggregate takes the default set — then one <c>finder</c> per
    /// declarative finder, carrying its result type and its rendered parameter list. An aggregate holds
    /// at most one repository, so the node's name is the fixed <c>.repository</c> segment.
    /// </summary>
    private static ModelNode BuildRepository(RepositoryDecl repository, string aggregateQualified) => new(
        "repository", aggregateQualified + ".repository", "repository",
        [
            .. (repository.Operations ?? []).Select(op => new ModelMember("operation", op, null, null)),
            .. repository.Finders.Select(f => new ModelMember(
                "finder", f.Name, FormatType(f.ResultType), DescribeParams(f.Parameters))),
        ],
        [], []);

    /// <summary>
    /// An entity command (R5/R6): its typed <c>param</c>s, then its body's <c>requires</c> preconditions
    /// and the events it <c>emit</c>s in declaration order, then — for a value-returning command — its
    /// <c>result</c> (the terminal statement, so projected last). The state edges the command drives are
    /// not repeated here: they already surface on the owning entity, correlated back to this command by
    /// <see cref="ModelMember.Via"/>.
    /// </summary>
    private static ModelNode BuildCommand(CommandDecl command, string entityQualified)
    {
        var members = new List<ModelMember>(command.Parameters.Select(ParamMember));
        members.AddRange(command.Body.Select(BehaviourStmtMember).OfType<ModelMember>());

        ResultClause? result = command.Body.OfType<ResultClause>().FirstOrDefault();
        if (command.ReturnType is not null || result is not null)
        {
            members.Add(new ModelMember(
                "result", "result",
                command.ReturnType is null ? null : FormatType(command.ReturnType),
                result is null ? null : ExprDescriber.Describe(result.Value)));
        }

        return new ModelNode(
            "command", entityQualified + ".commands." + command.Name, command.Name, members, [], []);
    }

    /// <summary>
    /// A factory (R8): the intention-revealing creation operation's typed <c>param</c>s, then its body's
    /// <c>requires</c> preconditions and creation <c>emit</c>s in declaration order. Identity is
    /// generated, and the field initializations are the emitters' concern, so neither is projected.
    /// </summary>
    private static ModelNode BuildFactory(FactoryDecl factory, string entityQualified) => new(
        "factory", entityQualified + ".factories." + factory.Name, factory.Name,
        [
            .. factory.Parameters.Select(ParamMember),
            .. factory.Body.Select(BehaviourStmtMember).OfType<ModelMember>(),
        ],
        [], []);

    /// <summary>
    /// The member for one command/factory body statement, or <c>null</c> for a statement this projection
    /// does not surface as its own row — a <see cref="Transition"/> (already surfaced, correlated, on the
    /// owning entity), an <see cref="Initialization"/>, or a <see cref="ResultClause"/> (folded into the
    /// command's single <c>result</c> member, which also carries the declared return type).
    /// </summary>
    private static ModelMember? BehaviourStmtMember(CommandStmt stmt) => stmt switch
    {
        // A precondition is named by its described condition, with the author's message as its value.
        RequiresClause requires => new ModelMember(
            "requires", ExprDescriber.Describe(requires.Condition), null, requires.Message),

        EmitClause emit => new ModelMember("emit", emit.EventName, null, DescribeEmitArgs(emit.Args)),

        // R19 — a published integration event gets its OWN kind rather than folding into "emit": the
        // two clauses mean different things (intra-aggregate domain event vs. a published-language
        // contract leaving the context), and an editor must be able to tell them apart. Without this
        // arm the `_ => null` fallthrough silently dropped every `publish` from the projection.
        PublishClause publish => new ModelMember("publish", publish.EventName, null, DescribeEmitArgs(publish.Args)),

        _ => null,
    };

    /// <summary>One typed parameter of a command/factory — the same shape as a query's <c>criterion</c>.</summary>
    private static ModelMember ParamMember(Param p) => new("param", p.Name, FormatType(p.Type), null);

    /// <summary>Renders a parameter list in canonical <c>.koi</c> syntax (<c>name: Type, ...</c>); null when empty.</summary>
    private static string? DescribeParams(IReadOnlyList<Param> parameters) =>
        parameters.Count == 0
            ? null
            : string.Join(", ", parameters.Select(p => $"{p.Name}: {FormatType(p.Type)}"));

    /// <summary>
    /// Renders an emitted or published event's payload in canonical <c>.koi</c> syntax
    /// (<c>field: value, ...</c>); null when empty. Shared by <c>emit</c> and <c>publish</c>, whose
    /// payloads are the same <see cref="EmitArg"/> list.
    /// </summary>
    private static string? DescribeEmitArgs(IReadOnlyList<EmitArg> args) =>
        args.Count == 0
            ? null
            : string.Join(", ", args.Select(a => $"{a.Field}: {ExprDescriber.Describe(a.Value)}"));

    /// <summary>
    /// A policy (R10.3): one <c>reaction</c> member correlating the triggering event with the command
    /// the policy reacts with — the <c>command → event → policy</c> chain a navigator walks.
    ///
    /// <para>Addressed under a <c>.policies.</c> segment rather than <c><paramref name="prefix"/>.Name</c>:
    /// nothing in the language reserves a policy's name against the type namespace (only a
    /// <em>service</em> shares it — see <see cref="Semantics.SemanticValidator.ValidateUniqueTypeNames"/>),
    /// so a legal model may declare a policy and a type of the same name, and a flat qualified name would
    /// make the two children collide and shadow one another in <see cref="Find"/>.</para>
    /// </summary>
    private static ModelNode BuildPolicy(PolicyDecl policy, string prefix) => new(
        "policy", prefix + ".policies." + policy.Name, policy.Name,
        [new ModelMember("reaction", policy.EventName, null, DescribeReaction(policy.Reaction))], [], []);

    /// <summary>Renders a policy's reaction in canonical <c>.koi</c> syntax: <c>Target.command(arg: value, ...)</c>.</summary>
    private static string DescribeReaction(PolicyReaction reaction) =>
        $"{reaction.TargetType}.{reaction.CommandName}(" +
        string.Join(", ", reaction.Args.Select(a => $"{a.Parameter}: {ExprDescriber.Describe(a.Value)}")) + ")";

    /// <summary>
    /// A service (R10.2/R12.2): one member per pure domain <c>operation</c> — carrying its result
    /// expression, or none when the operation is a seam — then one per application <c>usecase</c>.
    /// </summary>
    private static ModelNode BuildService(ServiceDecl service, string prefix) => new(
        "service", prefix + "." + service.Name, service.Name,
        [
            .. service.Operations.Select(o => new ModelMember(
                "operation", o.Name, FormatType(o.ReturnType),
                o.Body is null ? null : ExprDescriber.Describe(o.Body))),
            .. service.UseCases.Select(u => new ModelMember(
                "usecase", u.Name, u.ReturnType is null ? null : FormatType(u.ReturnType), null)),
        ],
        [], []);

    /// <summary>
    /// A specification (R10.1): one <c>condition</c> member naming the value/entity the rule is declared
    /// on, with the boolean condition described target-agnostically. Addressed under a <c>.specs.</c>
    /// segment — at context scope under the context, at aggregate scope under the aggregate — for the
    /// same reason as <see cref="BuildPolicy"/>: a spec's name is not reserved against the type
    /// namespace, so a flat qualified name would collide with a same-named type's node.
    /// </summary>
    private static ModelNode BuildSpec(SpecDecl spec, string prefix) => new(
        "spec", prefix + ".specs." + spec.Name, spec.Name,
        [new ModelMember("condition", spec.TargetType, null, ExprDescriber.Describe(spec.Condition))], [], []);

    private static ModelNode BuildContextMap(ContextMapNode map)
    {
        var relations = map.Relations
            .Select(r => new ModelMember(
                "relation",
                $"{r.Upstream} {(r.IsBidirectional ? "<->" : "->")} {r.Downstream}",
                RelationRole(r.Kind),
                RelationDetail(r)))
            .ToList();
        return new ModelNode("contextMap", ContextMapQualifiedName, "Context Map", relations, [], []);
    }

    private static ModelMember FieldMember(Member m) => new(
        "field", m.Name, FormatType(m.Type),
        m.Initializer is null ? null : ExprDescriber.Describe(m.Initializer));

    private static ModelMember EnumMemberOf(EnumMember em) => new(
        "enumMember", em.Name, null,
        em.Args.Count == 0 ? null : string.Join(", ", em.Args.Select(ExprDescriber.Describe)));

    /// <summary>
    /// One read-model field (R12.3). A <em>direct</em> field carries neither type nor value — it maps to
    /// the source member of the same name; a <em>derived</em> one carries its declared type and the
    /// described projection, the same way <see cref="FieldMember"/> surfaces a member's derivation.
    /// </summary>
    private static ModelMember ReadModelFieldMember(ReadModelField f) => new(
        "field", f.Name,
        f.Type is null ? null : FormatType(f.Type),
        f.Projection is null ? null : ExprDescriber.Describe(f.Projection));

    /// <summary>One query criterion (R12.4): a typed parameter of the emitted query DTO.</summary>
    private static ModelMember CriterionMember(Param p) => new("criterion", p.Name, FormatType(p.Type), null);

    private static string? RelationDetail(ContextRelation r)
    {
        if (r.SharedTypes.Count > 0)
        {
            return string.Join(", ", r.SharedTypes);
        }

        if (r.AclMappings.Count > 0)
        {
            return string.Join(", ", r.AclMappings.Select(a =>
                $"{a.UpstreamContext}.{a.UpstreamType} -> {a.LocalContext}.{a.LocalType}"));
        }

        return null;
    }

    private static string RelationRole(ContextRelationKind kind) => kind switch
    {
        ContextRelationKind.Partnership => "partnership",
        ContextRelationKind.SharedKernel => "shared kernel",
        ContextRelationKind.CustomerSupplier => "customer/supplier",
        ContextRelationKind.Conformist => "conformist",
        ContextRelationKind.AntiCorruptionLayer => "anti-corruption layer",
        ContextRelationKind.OpenHost => "open host service",
        ContextRelationKind.PublishedLanguage => "published language",
        _ => kind.ToString(),
    };

    /// <summary>Renders a <see cref="TypeRef"/> in canonical <c>.koi</c> syntax (generics, optionality, qualifier).</summary>
    private static string FormatType(TypeRef t)
    {
        var sb = new StringBuilder();
        if (t.Qualifier is not null)
        {
            sb.Append(t.Qualifier).Append('.');
        }

        sb.Append(t.Name);
        if (t.Element is not null)
        {
            sb.Append('<').Append(FormatType(t.Element));
            if (t.Value is not null)
            {
                sb.Append(", ").Append(FormatType(t.Value));
            }

            sb.Append('>');
        }

        if (t.IsOptional)
        {
            sb.Append('?');
        }

        return sb.ToString();
    }

    /// <summary>Depth-first search for the node whose <see cref="ModelNode.QualifiedName"/> matches.</summary>
    private static ModelNode? Find(ModelNode node, string qualifiedName)
    {
        if (string.Equals(node.QualifiedName, qualifiedName, StringComparison.Ordinal))
        {
            return node;
        }

        foreach (ModelNode child in node.Children)
        {
            if (Find(child, qualifiedName) is { } hit)
            {
                return hit;
            }
        }

        return null;
    }
}
