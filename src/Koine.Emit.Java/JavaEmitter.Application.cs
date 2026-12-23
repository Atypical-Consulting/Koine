using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The opt-in Application layer of the Java backend (issue #2188, <c>--layers application</c>) — the Java
/// analogue of the C# <c>CSharpEmitter.Application.cs</c> and the TypeScript/Python application layers. Per
/// bounded context, into its own <c>&lt;context&gt;.application</c> package (<c>&lt;base&gt;.application.&lt;context&gt;</c>
/// under the layer-first layout):
/// <list type="bullet">
/// <item>per aggregate command and factory, a <c>&lt;Root&gt;&lt;Behavior&gt;Request</c> record, its
/// <c>&lt;Request&gt;Validator</c> (a <c>koine.runtime.Validator</c> whose rules are derived from the model's
/// invariants) and a <c>&lt;Root&gt;&lt;Behavior&gt;Handler</c> that loads (or creates) the aggregate, runs the
/// behavior, relays integration events to the outbox, commits the unit of work, and only then hands the
/// recorded domain events to a <c>koine.runtime.DomainEventDispatcher</c>;</item>
/// <item>a concrete <c>&lt;Query&gt;QueryHandler</c> per query (a by-identity load is projected; any other shape
/// throws until implemented against a read store);</item>
/// <item>a <c>&lt;Service&gt;Application</c> implementation of each service interface that throws until bound;</item>
/// <item>a <c>&lt;Context&gt;Application</c> record whose static <c>create</c> wires it all — the analogue of C#'s
/// <c>Add&lt;Context&gt;Application</c>.</item>
/// </list>
/// No framework: plain classes over the domain's <c>&lt;Context&gt;UnitOfWork</c> contract.
/// </summary>
public sealed partial class JavaEmitter
{
    private const string Future = "java.util.concurrent.CompletableFuture";
    private const string Dispatcher = JavaRuntime.Package + ".DomainEventDispatcher<? super DomainEvent>";
    private const string NotFound = JavaRuntime.Package + ".AggregateNotFoundException";

    /// <summary>One component of the wiring record: its name, its type, and how <c>create</c> builds it.</summary>
    private readonly record struct JavaAppRegistration(string Component, string Type, string Construct);

    private void EmitApplication(JavaEmitContext emit, KoineModel model, List<EmittedFile> files)
    {
        var start = files.Count;
        foreach (ContextNode ctx in model.Contexts)
        {
            EmitApplicationLayer(emit, files, ctx);
        }

        if (files.Count == start)
        {
            return;
        }

        foreach (var (path, source) in new[]
        {
            (JavaRuntime.DomainEventDispatcherFileName, JavaRuntime.DomainEventDispatcherSource),
            (JavaRuntime.AggregateNotFoundExceptionFileName, JavaRuntime.AggregateNotFoundExceptionSource),
            (JavaRuntime.ValidatorFileName, JavaRuntime.ValidatorSource),
        })
        {
            // The infrastructure layer already ships the Validator seam when both layers are selected.
            if (!files.Any(f => f.RelativePath == path))
            {
                files.Add(new EmittedFile(path, source + "\n"));
            }
        }
    }

    /// <summary>Emits the Application layer for one context; a no-op for a context with nothing to wire.</summary>
    private void EmitApplicationLayer(JavaEmitContext emit, List<EmittedFile> files, ContextNode ctx)
    {
        var typeMapper = new JavaTypeMapper(emit.Index, ctx.Name, PackageFor);
        var registrations = new List<JavaAppRegistration>();
        var aggregates = ctx.Types.OfType<AggregateDecl>().Where(a => a.RootEntity() is not null).ToList();
        var behaviors = AppBehaviorNames(ctx);
        var dispatches = false;

        foreach (AggregateDecl agg in aggregates)
        {
            EntityDecl root = agg.RootEntity()!;
            IReadOnlyList<string> ops = agg.Repository?.Operations ?? DefaultRepositoryOps;
            var rootDispatches = EmitsEvents(root);

            // A command needs a load (getById), a factory an add: a behavior whose repository operation is not
            // exposed cannot be wired, mirroring the C# gate.
            if (ops.Contains("getById"))
            {
                foreach (CommandDecl cmd in root.Commands)
                {
                    registrations.AddRange(EmitAppCommandHandler(emit, files, ctx, agg, root, ops, cmd, behaviors[cmd], rootDispatches, typeMapper));
                    dispatches |= rootDispatches;
                }
            }

            if (ops.Contains("add"))
            {
                foreach (FactoryDecl factory in root.Factories)
                {
                    registrations.AddRange(EmitAppFactoryHandler(emit, files, ctx, root, factory, behaviors[factory], rootDispatches, typeMapper));
                    dispatches |= rootDispatches;
                }
            }
        }

        foreach (QueryDecl query in ctx.Types.OfType<QueryDecl>())
        {
            registrations.Add(EmitAppQueryHandler(files, ctx, query, typeMapper));
        }

        foreach (ServiceDecl svc in ctx.Services.Where(s => s.UseCases.Count > 0))
        {
            registrations.Add(EmitAppServiceImpl(files, ctx, svc, typeMapper));
        }

        if (registrations.Count > 0)
        {
            files.Add(EmitApplicationWiring(emit, ctx, registrations, aggregates.Count > 0, dispatches));
        }
    }

    // ----------------------------------------------------------------------
    // Command / factory handlers
    // ----------------------------------------------------------------------

    private IEnumerable<JavaAppRegistration> EmitAppCommandHandler(
        JavaEmitContext emit, List<EmittedFile> files, ContextNode ctx, AggregateDecl agg, EntityDecl root, IReadOnlyList<string> ops,
        CommandDecl cmd, string behavior, bool dispatches, JavaTypeMapper typeMapper)
    {
        var rootName = JavaNaming.Type(root.Name);
        var method = JavaNaming.Member(cmd.Name);
        var requestType = behavior + "Request";
        var handlerType = behavior + "Handler";
        var repo = "this.unitOfWork." + UnitOfWorkAccessor(rootName) + "()";
        var idProp = CommandIdProperty(cmd);
        var result = cmd.ReturnType is { } rt ? typeMapper.MapBoxed(rt) : null;

        var fields = new List<(string Component, string Type)> { (idProp, JavaNaming.Type(root.IdentityName)) };
        fields.AddRange(cmd.Parameters.Select(p => (JavaNaming.Member(p.Name), typeMapper.Map(p.Type))));
        var args = string.Join(", ", cmd.Parameters.Select(p => "request." + JavaNaming.Member(p.Name) + "()"));

        files.Add(EmitRequest(ctx.Name, requestType, $"Request for {rootName}.{method}: the {rootName} to load, then the command's parameters.", fields));
        files.Add(EmitRequestValidator(emit, ctx.Name, requestType, cmd.Parameters, cmd.Body, typeMapper));

        var sb = new StringBuilder();
        WriteHandlerOpen(sb, ctx.Name, handlerType, cmd.Doc ?? $"Handles {requestType} by invoking {rootName}.{method} and committing the unit of work.", dispatches);
        sb.Append(Indent).Append("public ").Append(Future).Append('<').Append(result ?? "Void").Append("> handle(")
          .Append(requestType).Append(" request) {\n");
        var body = new StringBuilder();
        body.Append(Indent).Append(Indent).Append(rootName).Append(" aggregate = ").Append(repo).Append(".getById(request.")
          .Append(idProp).Append("())\n");
        body.Append(Indent).Append(Indent).Append(Indent).Append(".orElseThrow(() -> new ").Append(NotFound).Append("(")
          .Append(JavaStringLiteral(rootName)).Append(", request.").Append(idProp).Append("()));\n");

        // A versioned root's repository checks the version the aggregate was loaded at (optimistic concurrency).
        var versioned = agg.IsVersioned && ops.Contains("update");
        if (versioned)
        {
            body.Append(Indent).Append(Indent).Append("long expectedVersion = aggregate.version();\n");
        }

        body.Append(Indent).Append(Indent).Append(result is null ? "" : "var result = ").Append("aggregate.").Append(method)
          .Append('(').Append(args).Append(");\n");

        // The Java repository is explicit (no change tracking), so the handler saves the aggregate back.
        if (ops.Contains("update"))
        {
            body.Append(Indent).Append(Indent).Append(repo).Append(versioned ? ".update(aggregate, expectedVersion);\n" : ".update(aggregate);\n");
        }

        WriteCommitAndDispatch(body, ctx, root, dispatches, result is null ? null : "result");
        WriteFailuresThroughTheFuture(sb, body);
        files.Add(TypeFile(ctx.Name, handlerType, sb.ToString(), JavaLayer.Application));
        return Registrations(behavior, handlerType, requestType, dispatches);
    }

    private IEnumerable<JavaAppRegistration> EmitAppFactoryHandler(
        JavaEmitContext emit, List<EmittedFile> files, ContextNode ctx, EntityDecl root, FactoryDecl factory, string behavior,
        bool dispatches, JavaTypeMapper typeMapper)
    {
        var rootName = JavaNaming.Type(root.Name);
        var method = JavaNaming.Member(factory.Name);
        var requestType = behavior + "Request";
        var handlerType = behavior + "Handler";
        var fields = factory.Parameters.Select(p => (JavaNaming.Member(p.Name), typeMapper.Map(p.Type))).ToList();
        var args = string.Join(", ", factory.Parameters.Select(p => "request." + JavaNaming.Member(p.Name) + "()"));

        files.Add(EmitRequest(ctx.Name, requestType, $"Request for {rootName}.{method}: the factory's parameters.", fields));
        files.Add(EmitRequestValidator(emit, ctx.Name, requestType, factory.Parameters, factory.Body, typeMapper));

        var sb = new StringBuilder();
        WriteHandlerOpen(sb, ctx.Name, handlerType, factory.Doc ?? $"Handles {requestType} by creating a {rootName} via {rootName}.{method} and committing the unit of work.", dispatches);
        sb.Append(Indent).Append("public ").Append(Future).Append('<').Append(rootName).Append("> handle(")
          .Append(requestType).Append(" request) {\n");
        var body = new StringBuilder();
        body.Append(Indent).Append(Indent).Append(rootName).Append(" aggregate = ").Append(rootName).Append('.').Append(method)
          .Append('(').Append(args).Append(");\n");
        body.Append(Indent).Append(Indent).Append("this.unitOfWork.").Append(UnitOfWorkAccessor(rootName)).Append("().add(aggregate);\n");
        WriteCommitAndDispatch(body, ctx, root, dispatches, "aggregate");
        WriteFailuresThroughTheFuture(sb, body);
        files.Add(TypeFile(ctx.Name, handlerType, sb.ToString(), JavaLayer.Application));
        return Registrations(behavior, handlerType, requestType, dispatches);
    }

    private static string UnitOfWorkAccessor(string rootName) => JavaNaming.Member(Pluralize(rootName));

    /// <summary>
    /// The <c>&lt;Root&gt;&lt;Behavior&gt;</c> stem of every command/factory handler the application layer wires, keyed by
    /// its declaration — shared with the API layer, which calls those handlers. Two behaviors whose stems
    /// PascalCase to the same name (<c>Order.placeLine</c> vs <c>OrderPlace.line</c>) would emit duplicate types, so
    /// the later one takes a numeric suffix, as the Python emitter does. The context's own type names and a query's
    /// names claim first, so a generated request or handler never shadows a domain type its package star-imports.
    /// </summary>
    private static Dictionary<object, string> AppBehaviorNames(ContextNode ctx)
    {
        var taken = ctx.AllTypeDecls().Select(t => JavaNaming.Type(t.Name)).ToHashSet(StringComparer.Ordinal);
        foreach (QueryDecl query in ctx.Types.OfType<QueryDecl>())
        {
            var name = JavaNaming.Type(query.Name);
            taken.UnionWith([name, name + "Handler", name + "QueryHandler"]);
        }

        var names = new Dictionary<object, string>(ReferenceEqualityComparer.Instance);
        foreach (AggregateDecl agg in ctx.Types.OfType<AggregateDecl>().Where(a => a.RootEntity() is not null))
        {
            EntityDecl root = agg.RootEntity()!;
            IReadOnlyList<string> ops = agg.Repository?.Operations ?? DefaultRepositoryOps;
            var rootName = JavaNaming.Type(root.Name);
            if (ops.Contains("getById"))
            {
                foreach (CommandDecl cmd in root.Commands)
                {
                    names[cmd] = ClaimBehaviorName(taken, rootName + JavaNaming.Type(cmd.Name));
                }
            }

            if (ops.Contains("add"))
            {
                foreach (FactoryDecl factory in root.Factories)
                {
                    names[factory] = ClaimBehaviorName(taken, rootName + JavaNaming.Type(factory.Name));
                }
            }
        }

        return names;
    }

    /// <summary>
    /// Claims every name derived from <paramref name="stem"/> (its request, validator and handler types, and its
    /// validator's wiring component), appending <c>2</c>, <c>3</c>… while any of them is already taken. A query
    /// reserves its own <c>&lt;Query&gt;Handler</c>, so a behavior stem equal to a query name moves aside too.
    /// </summary>
    private static string ClaimBehaviorName(HashSet<string> taken, string stem)
    {
        string[] suffixes = ["Request", "RequestValidator", "Validator", "Handler"];
        var candidate = stem;
        for (var n = 2; suffixes.Any(x => taken.Contains(candidate + x)); n++)
        {
            candidate = stem + n;
        }

        foreach (var x in suffixes)
        {
            taken.Add(candidate + x);
        }

        return candidate;
    }

    private static IEnumerable<JavaAppRegistration> Registrations(string behavior, string handlerType, string requestType, bool dispatches)
    {
        var component = JavaNaming.Member(behavior);
        yield return new JavaAppRegistration(component, handlerType, $"new {handlerType}(unitOfWork{(dispatches ? ", dispatcher" : "")})");
        yield return new JavaAppRegistration(component + "Validator", requestType + "Validator", $"new {requestType}Validator()");
    }

    /// <summary>
    /// The request's identity component: <c>id</c>, or a non-colliding name when a command parameter is itself
    /// named <c>id</c> (the Java mirror of C#'s <c>CSharpNaming.CommandIdProperty</c>, #1748).
    /// </summary>
    private static string CommandIdProperty(CommandDecl cmd)
    {
        var taken = cmd.Parameters.Select(p => JavaNaming.Member(p.Name)).ToHashSet(StringComparer.Ordinal);
        var prop = "id";
        while (taken.Contains(prop))
        {
            prop = "aggregate" + char.ToUpperInvariant(prop[0]) + prop[1..];
        }

        return prop;
    }

    private EmittedFile EmitRequest(string context, string requestType, string doc, IReadOnlyList<(string Component, string Type)> fields)
    {
        var sb = new StringBuilder();
        WriteJavadoc(sb, doc, string.Empty);
        sb.Append("public record ").Append(requestType).Append('(')
          .Append(string.Join(", ", fields.Select(f => f.Type + " " + f.Component))).Append(") {}\n");
        return TypeFile(context, requestType, sb.ToString(), JavaLayer.Application);
    }

    /// <summary>
    /// The request's validator: (a) each value-object parameter's invariants and (b) the behavior's <c>requires</c>
    /// clauses that reference only its parameters, as a <c>validate(request)</c> returning the failed rules'
    /// messages — a <c>koine.runtime.Validator</c>, so it plugs straight into the infrastructure layer's
    /// <c>validationBehavior</c>. A rule the translator cannot render is skipped; the aggregate's own guards
    /// remain the backstop.
    /// </summary>
    private EmittedFile EmitRequestValidator(
        JavaEmitContext emit, string context, string requestType, IReadOnlyList<Param> parameters, IReadOnlyList<CommandStmt> body,
        JavaTypeMapper typeMapper)
    {
        var rules = new List<(string Failure, string Message)>();
        foreach (Param p in parameters)
        {
            if (p.Type.IsOptional || !emit.Index.TryGetDeclIn(context, p.Type.Name, out TypeDecl decl) || decl is not ValueObjectDecl vo)
            {
                continue;
            }

            var translator = new JavaExpressionTranslator(
                emit.Index, vo.Members, typeMapper, context: context,
                memberReceiver: "request." + JavaNaming.Member(p.Name) + "()", membersAsAccessors: true);
            foreach (Invariant inv in vo.Invariants)
            {
                if (TryFailure(inv.Condition, translator) is { } failure)
                {
                    rules.Add((failure, inv.Message ?? "invariant violated"));
                }
            }
        }

        var paramNames = parameters.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var reqTranslator = new JavaExpressionTranslator(
            emit.Index, parameters.Select(p => new Member(p.Name, p.Type, null)).ToList(), typeMapper, context: context,
            memberReceiver: "request", membersAsAccessors: true);
        foreach (RequiresClause req in body.OfType<RequiresClause>())
        {
            var free = MemberAnalysis.ReferencedIdentifiers(req.Condition).ToHashSet(StringComparer.Ordinal);
            if (free.Count > 0 && free.All(paramNames.Contains) && TryFailure(req.Condition, reqTranslator) is { } failure)
            {
                rules.Add((failure, req.Message ?? "precondition failed"));
            }
        }

        var sb = new StringBuilder();
        WriteJavadoc(sb, $"Validates {requestType}, with rules derived from the model's invariants.", string.Empty);
        sb.Append("public final class ").Append(requestType).Append("Validator implements ")
          .Append(JavaRuntime.Package).Append(".Validator<").Append(requestType).Append("> {\n");
        sb.Append(Indent).Append("@Override\n");
        sb.Append(Indent).Append("public java.util.List<String> validate(").Append(requestType).Append(" request) {\n");
        if (rules.Count == 0)
        {
            sb.Append(Indent).Append(Indent).Append("return java.util.List.of();\n");
        }
        else
        {
            sb.Append(Indent).Append(Indent).Append("java.util.List<String> errors = new java.util.ArrayList<>();\n");
            foreach (var (failure, message) in rules)
            {
                sb.Append(Indent).Append(Indent).Append("if (").Append(failure).Append(") {\n");
                sb.Append(Indent).Append(Indent).Append(Indent).Append("errors.add(").Append(JavaStringLiteral(message)).Append(");\n");
                sb.Append(Indent).Append(Indent).Append("}\n");
            }

            sb.Append(Indent).Append(Indent).Append("return errors;\n");
        }

        sb.Append(Indent).Append("}\n}\n");
        return TypeFile(context, requestType + "Validator", sb.ToString(), JavaLayer.Application);
    }

    /// <summary>
    /// The violation test of a rule (the negation <see cref="WriteInvariantGuard"/> throws on, read through the
    /// request's accessors), or <c>null</c> when the translator cannot render it.
    /// </summary>
    private static string? TryFailure(Expr condition, JavaExpressionTranslator translator)
    {
        try
        {
            return condition is GuardExpr guard
                ? "(" + translator.Translate(guard.Condition, JavaExpressionTranslator.NameMode.Property) + ") && !("
                    + translator.Translate(guard.Body, JavaExpressionTranslator.NameMode.Property) + ")"
                : "!(" + translator.Translate(condition, JavaExpressionTranslator.NameMode.Property) + ")";
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static void WriteHandlerOpen(StringBuilder sb, string context, string handlerType, string doc, bool dispatches)
    {
        var uow = UnitOfWorkContractName(context);
        WriteJavadoc(sb, doc, string.Empty);
        sb.Append("public final class ").Append(handlerType).Append(" {\n");
        sb.Append(Indent).Append("private final ").Append(uow).Append(" unitOfWork;\n");
        if (dispatches)
        {
            sb.Append(Indent).Append("private final ").Append(Dispatcher).Append(" dispatcher;\n");
        }

        sb.Append('\n');
        sb.Append(Indent).Append("public ").Append(handlerType).Append('(').Append(uow).Append(" unitOfWork")
          .Append(dispatches ? ", " + Dispatcher + " dispatcher" : "").Append(") {\n");
        sb.Append(Indent).Append(Indent).Append("this.unitOfWork = java.util.Objects.requireNonNull(unitOfWork);\n");
        if (dispatches)
        {
            sb.Append(Indent).Append(Indent).Append("this.dispatcher = java.util.Objects.requireNonNull(dispatcher);\n");
        }

        sb.Append(Indent).Append("}\n\n");
    }

    /// <summary>
    /// Relays the aggregate's integration events to the outbox (a publishing context), commits, then — once the
    /// commit completes — hands each recorded domain event to the dispatcher in recording order. The list is
    /// cleared only after the loop completes, so a mid-dispatch throw leaves the events for a retry.
    /// </summary>
    private static void WriteCommitAndDispatch(StringBuilder sb, ContextNode ctx, EntityDecl root, bool dispatches, string? returned)
    {
        var i2 = Indent + Indent;
        var eventsField = SyntheticEventsField(root);
        if (PublishesEvents(root) && ctx.Publishes.Count > 0)
        {
            sb.Append(i2).Append("for (").Append(JavaRuntime.Package).Append(".IntegrationEvent integrationEvent : aggregate.")
              .Append(SyntheticIntegrationEventsField(root, eventsField)).Append("()) {\n");
            sb.Append(i2).Append(Indent).Append("this.unitOfWork.enqueue(integrationEvent);\n");
            sb.Append(i2).Append("}\n");
            sb.Append(i2).Append("aggregate.clearIntegrationEvents();\n");
        }

        if (!dispatches)
        {
            sb.Append(i2).Append("return this.unitOfWork.saveChanges()")
              .Append(returned is null ? "" : ".thenApply(ignored -> " + returned + ")").Append(";\n");
        }
        else
        {
            sb.Append(i2).Append("return this.unitOfWork.saveChanges().")
              .Append(returned is null ? "thenRun(() -> {\n" : "thenApply(ignored -> {\n");
            sb.Append(i2).Append(Indent).Append("for (DomainEvent domainEvent : aggregate.").Append(eventsField).Append("()) {\n");
            sb.Append(i2).Append(Indent).Append(Indent).Append("this.dispatcher.dispatch(domainEvent);\n");
            sb.Append(i2).Append(Indent).Append("}\n");
            sb.Append(i2).Append(Indent).Append("aggregate.clearDomainEvents();\n");
            if (returned is not null)
            {
                sb.Append(i2).Append(Indent).Append("return ").Append(returned).Append(";\n");
            }

            sb.Append(i2).Append("});\n");
        }
    }

    /// <summary>
    /// Wraps a handler body (written at method-body depth) in <c>try … catch (RuntimeException)</c> so a missing
    /// aggregate or a violated guard fails the returned future, like a commit failure does, rather than throwing
    /// from <c>handle</c>. Closes the method and the class.
    /// </summary>
    private static void WriteFailuresThroughTheFuture(StringBuilder sb, StringBuilder body)
    {
        var i2 = Indent + Indent;
        sb.Append(i2).Append("try {\n");
        foreach (var line in body.ToString().TrimEnd('\n').Split('\n'))
        {
            sb.Append(Indent).Append(line).Append('\n');
        }

        sb.Append(i2).Append("} catch (RuntimeException e) {\n");
        sb.Append(i2).Append(Indent).Append("return ").Append(Future).Append(".failedFuture(e);\n");
        sb.Append(i2).Append("}\n");
        sb.Append(Indent).Append("}\n}\n");
    }

    // ----------------------------------------------------------------------
    // Query handlers + service implementations
    // ----------------------------------------------------------------------

    /// <summary>
    /// A concrete handler for the query's <c>&lt;Query&gt;Handler</c> contract. A single-result query keyed by its
    /// read model's source-root identity loads through the repository and projects with the read model's
    /// <c>from</c>; any other shape is a store-specific query the model does not express, so the handler throws
    /// until implemented (the C# emitter's convention).
    /// </summary>
    private JavaAppRegistration EmitAppQueryHandler(List<EmittedFile> files, ContextNode ctx, QueryDecl query, JavaTypeMapper typeMapper)
    {
        var name = JavaNaming.Type(query.Name);
        var handlerType = name + "QueryHandler";
        var resultType = typeMapper.MapBoxed(query.ResultType);
        var byId = ResolveByIdentityQuery(query, ctx);
        var uow = UnitOfWorkContractName(ctx.Name);

        var sb = new StringBuilder();
        WriteJavadoc(sb, query.Doc ?? $"Handles the {name} query.", string.Empty);
        sb.Append("public final class ").Append(handlerType).Append(" implements ").Append(name).Append("Handler {\n");
        if (byId is { } b)
        {
            sb.Append(Indent).Append("private final ").Append(uow).Append(" unitOfWork;\n\n");
            sb.Append(Indent).Append("public ").Append(handlerType).Append('(').Append(uow).Append(" unitOfWork) {\n");
            sb.Append(Indent).Append(Indent).Append("this.unitOfWork = java.util.Objects.requireNonNull(unitOfWork);\n");
            sb.Append(Indent).Append("}\n\n");
        }

        sb.Append(Indent).Append("@Override\n");
        sb.Append(Indent).Append("public ").Append(resultType).Append(" handle(").Append(name).Append(" query) {\n");
        if (byId is { } q)
        {
            sb.Append(Indent).Append(Indent).Append("return this.unitOfWork.").Append(q.Accessor).Append("().getById(query.")
              .Append(q.Criterion).Append("()).map(").Append(q.ReadModel).Append("::from)");
            // An optional result reports the miss as an empty Optional; otherwise it throws.
            if (!query.ResultType.IsOptional)
            {
                sb.Append("\n").Append(Indent).Append(Indent).Append(Indent).Append(".orElseThrow(() -> new ").Append(NotFound)
                  .Append('(').Append(JavaStringLiteral(q.Root)).Append(", query.").Append(q.Criterion).Append("()))");
            }

            sb.Append(";\n");
        }
        else
        {
            sb.Append(Indent).Append(Indent).Append("throw new UnsupportedOperationException(").Append(JavaStringLiteral(
                $"{name} requires a read-store query the Koine model does not express; implement it against your projection store.")).Append(");\n");
        }

        sb.Append(Indent).Append("}\n}\n");
        files.Add(TypeFile(ctx.Name, handlerType, sb.ToString(), JavaLayer.Application));
        return new JavaAppRegistration(JavaNaming.Member(name), handlerType, byId is null ? $"new {handlerType}()" : $"new {handlerType}(unitOfWork)");
    }

    /// <summary>
    /// The by-identity load of a query, or <c>null</c>: a single result over a read model whose source is an
    /// aggregate root (exposing getById), with a criterion typed as that root's identity.
    /// </summary>
    private static (string Accessor, string Criterion, string Root, string ReadModel)? ResolveByIdentityQuery(QueryDecl query, ContextNode ctx)
    {
        if (query.ResultType.Name == ModelIndex.ListTypeName
            || ctx.Types.OfType<ReadModelDecl>().FirstOrDefault(r => r.Name == query.ResultType.Name) is not { } readModel)
        {
            return null;
        }

        AggregateDecl? agg = ctx.Types.OfType<AggregateDecl>().FirstOrDefault(a => a.RootEntity()?.Name == readModel.SourceType);
        if (agg is null || !(agg.Repository?.Operations ?? DefaultRepositoryOps).Contains("getById"))
        {
            return null;
        }

        EntityDecl root = agg.RootEntity()!;
        Param? id = query.Criteria.FirstOrDefault(c => c.Type.Name == root.IdentityName && !c.Type.IsOptional);
        var rootName = JavaNaming.Type(root.Name);
        return id is null
            ? null
            : (UnitOfWorkAccessor(rootName), JavaNaming.Member(id.Name), rootName, JavaNaming.Type(readModel.Name));
    }

    /// <summary>
    /// The service interface's implementation: Koine binds no use case to a behavior, so each use case completes
    /// exceptionally (and each bodiless operation throws) until wired.
    /// </summary>
    private JavaAppRegistration EmitAppServiceImpl(List<EmittedFile> files, ContextNode ctx, ServiceDecl svc, JavaTypeMapper typeMapper)
    {
        var name = JavaNaming.Type(svc.Name);
        // `<Service>Application`, unless that is the context's own wiring record (a service named after its context).
        var implType = name == JavaNaming.Type(ctx.Name) ? name + "ApplicationService" : name + "Application";
        var sb = new StringBuilder();
        WriteJavadoc(sb, $"Application-service implementation of {name}. Koine does not bind use cases to aggregate behaviors, "
            + "so each method fails until wired; the generated command/factory handlers are the real entry points.", string.Empty);
        sb.Append("public final class ").Append(implType).Append(" implements ").Append(name).Append(" {\n");
        var first = true;
        foreach (OperationDecl op in svc.Operations.Where(o => o.Body is null))
        {
            first = WriteUnbound(sb, first, typeMapper.Map(op.ReturnType), op.Name, op.Parameters, typeMapper,
                m => $"throw new UnsupportedOperationException({m});", name);
        }

        foreach (UseCaseDecl uc in svc.UseCases)
        {
            var payload = uc.ReturnType is null ? "Void" : typeMapper.MapBoxed(uc.ReturnType);
            first = WriteUnbound(sb, first, $"{Future}<{payload}>", uc.Name, uc.Parameters, typeMapper,
                m => $"return {Future}.failedFuture(new UnsupportedOperationException({m}));", name);
        }

        sb.Append("}\n");
        files.Add(TypeFile(ctx.Name, implType, sb.ToString(), JavaLayer.Application));
        return new JavaAppRegistration(JavaNaming.Member(name), implType, $"new {implType}()");
    }

    private static bool WriteUnbound(
        StringBuilder sb, bool first, string returnType, string rawName, IReadOnlyList<Param> parameters, JavaTypeMapper typeMapper,
        Func<string, string> body, string service)
    {
        if (!first)
        {
            sb.Append('\n');
        }

        var method = JavaNaming.Member(rawName);
        var paramList = string.Join(", ", parameters.Select(p => typeMapper.Map(p.Type) + " " + JavaNaming.Member(p.Name)));
        var message = JavaStringLiteral($"{service}.{method} is not bound to an aggregate behavior; call the generated handler or implement this method.");
        sb.Append(Indent).Append("@Override\n");
        sb.Append(Indent).Append("public ").Append(returnType).Append(' ').Append(method).Append('(').Append(paramList).Append(") {\n");
        sb.Append(Indent).Append(Indent).Append(body(message)).Append('\n');
        sb.Append(Indent).Append("}\n");
        return false;
    }

    // ----------------------------------------------------------------------
    // Wiring
    // ----------------------------------------------------------------------

    /// <summary>
    /// The wiring record's name: <c>&lt;Context&gt;Application</c>, or <c>&lt;Context&gt;ApplicationWiring</c> when a
    /// domain type of the context already owns that name (the record would otherwise shadow it, #2280).
    /// </summary>
    private static string ApplicationShape(ContextNode ctx, ModelIndex index)
    {
        var shape = JavaNaming.Type(ctx.Name) + "Application";
        var taken = ctx.AllTypeDecls().Select(t => JavaNaming.Type(t.Name)).ToHashSet(StringComparer.Ordinal);
        while (taken.Contains(shape))
        {
            shape += "Wiring";
        }

        return shape;
    }

    /// <summary>
    /// The context's <c>&lt;Context&gt;Application</c> record and its static <c>create</c> factory — the idiomatic
    /// analogue of C#'s <c>Add&lt;Context&gt;Application</c> DI extension.
    /// </summary>
    private EmittedFile EmitApplicationWiring(JavaEmitContext emit, ContextNode ctx, IReadOnlyList<JavaAppRegistration> registrations, bool hasUnitOfWork, bool dispatches)
    {
        var shape = ApplicationShape(ctx, emit.Index);
        var i2 = Indent + Indent;

        var sb = new StringBuilder();
        WriteJavadoc(sb, $"The assembled {ctx.Name} application layer: one handler per command, factory and query, the "
            + "application services, and the request validators (plug them into the infrastructure validationBehavior).", string.Empty);
        sb.Append("public record ").Append(shape).Append("(\n");
        sb.Append(string.Join(",\n", registrations.Select(r => i2 + r.Type + " " + r.Component))).Append(") {\n\n");

        var doc = $"Wires the {ctx.Name} application layer (the analogue of C#'s Add{JavaNaming.Type(ctx.Name)}Application).";
        if (dispatches)
        {
            doc += " Supply your own DomainEventDispatcher — Koine emits that contract but no implementation.";
        }

        var parameters = new List<string>();
        if (hasUnitOfWork)
        {
            parameters.Add(UnitOfWorkContractName(ctx.Name) + " unitOfWork");
        }

        if (dispatches)
        {
            parameters.Add(Dispatcher + " dispatcher");
        }

        WriteJavadoc(sb, doc, Indent);
        sb.Append(Indent).Append("public static ").Append(shape).Append(" create(").Append(string.Join(", ", parameters)).Append(") {\n");
        sb.Append(i2).Append("return new ").Append(shape).Append("(\n");
        sb.Append(string.Join(",\n", registrations.Select(r => i2 + Indent + r.Construct))).Append(");\n");
        sb.Append(Indent).Append("}\n}\n");
        return TypeFile(ctx.Name, shape, sb.ToString(), JavaLayer.Application);
    }
}
