using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The opt-in Application layer of <see cref="TypeScriptEmitter"/> (<c>--layers application</c>, #2107),
/// the TS port of <c>CSharpEmitter.Application.cs</c>. Per bounded context, under <c>application/</c>:
/// <list type="bullet">
/// <item>one module per command / factory: its request shape, a validator whose rules come from the
/// model's invariants, and a handler that loads (or creates) the aggregate, invokes the behavior, commits
/// the unit of work, then dispatches the recorded domain events;</item>
/// <item>one concrete handler per query (a by-identity load projected through the read-model mapper;
/// any other shape throws until implemented against a read store);</item>
/// <item>an <c>I&lt;Service&gt;</c> implementation that throws until bound;</item>
/// <item>a <c>register&lt;Context&gt;Application()</c> wiring function, the analogue of C#'s
/// <c>Add&lt;Context&gt;Application</c>.</item>
/// </list>
/// No framework: plain classes over the domain's <c>IUnitOfWork</c> and the runtime's
/// <c>DomainEventDispatcher</c> seam. Off by default, so the domain output is byte-identical.
/// </summary>
public sealed partial class TypeScriptEmitter
{
    /// <summary>One entry of the wiring function: the property name, the handler class, and its validator (if any).</summary>
    private readonly record struct TsAppRegistration(string Prop, string Type, string Construct, string? Validator);

    /// <summary>Emits the Application layer for one context; a no-op for a context with nothing to wire.</summary>
    private void EmitApplicationLayer(TsEmitContext emit, List<EmittedFile> files, ContextNode ctx, TypeScriptTypeMapper typeMapper)
    {
        var registrations = new List<TsAppRegistration>();
        var aggregates = ctx.Types.OfType<AggregateDecl>().Where(a => a.RootEntity() is not null).ToList();
        var dispatches = false;

        foreach (AggregateDecl agg in aggregates)
        {
            EntityDecl root = agg.RootEntity()!;
            IReadOnlyList<string> ops = agg.Repository?.Operations ?? DefaultRepositoryOps;
            var rootDispatches = EmitsEvents(root);

            // A command needs a load (getById), a factory an add: a behavior whose repository operation is
            // not exposed cannot be wired, mirroring the C# gate.
            if (ops.Contains("getById"))
            {
                foreach (CommandDecl cmd in root.Commands)
                {
                    registrations.Add(EmitAppCommandHandler(emit, files, ctx, root, ops, cmd, rootDispatches, typeMapper));
                    dispatches |= rootDispatches;
                }
            }

            if (ops.Contains("add"))
            {
                foreach (FactoryDecl factory in root.Factories)
                {
                    registrations.Add(EmitAppFactoryHandler(emit, files, ctx, root, factory, rootDispatches, typeMapper));
                    dispatches |= rootDispatches;
                }
            }
        }

        foreach (QueryDecl query in ctx.Types.OfType<QueryDecl>())
        {
            registrations.Add(EmitAppQueryHandler(emit, files, ctx, query, typeMapper));
        }

        foreach (ServiceDecl svc in ctx.Services.Where(s => s.UseCases.Count > 0))
        {
            registrations.Add(EmitAppServiceImpl(emit, files, ctx, svc, typeMapper));
        }

        if (registrations.Count > 0)
        {
            files.Add(EmitApplicationWiring(emit, ctx, registrations, aggregates.Count > 0, dispatches));
        }
    }

    // ----------------------------------------------------------------------
    // Command / factory handlers
    // ----------------------------------------------------------------------

    private TsAppRegistration EmitAppCommandHandler(
        TsEmitContext emit, List<EmittedFile> files, ContextNode ctx, EntityDecl root, IReadOnlyList<string> ops,
        CommandDecl cmd, bool dispatches, TypeScriptTypeMapper typeMapper)
    {
        var rootName = TypeScriptNaming.ToPascalCase(root.Name);
        var behavior = rootName + TypeScriptNaming.ToPascalCase(cmd.Name);
        var requestType = behavior + "Request";
        var handlerType = behavior + "Handler";
        var repo = "this.unitOfWork." + TypeScriptNaming.ToCamelCase(Pluralize(rootName));
        var idProp = CommandIdProperty(cmd);
        var result = cmd.ReturnType is { } rt ? typeMapper.Map(rt, ctx.Name) : null;

        var fields = new List<(string Prop, string Type)> { (idProp, TypeScriptNaming.ToPascalCase(root.IdentityName)) };
        fields.AddRange(cmd.Parameters.Select(p => (TypeScriptNaming.ToCamelCase(p.Name), typeMapper.Map(p.Type, ctx.Name))));
        var args = string.Join(", ", cmd.Parameters.Select(p => "request." + TypeScriptNaming.ToCamelCase(p.Name)));

        var sb = new StringBuilder();
        WriteRequestAndValidator(emit, sb, ctx.Name, requestType, $"Request for {rootName}.{TypeScriptNaming.ToCamelCase(cmd.Name)}: the {rootName} to load, then the command's parameters.",
            fields, cmd.Parameters, cmd.Body, typeMapper);
        WriteHandlerOpen(sb, handlerType, cmd.Doc ?? $"Handles {requestType} by invoking {rootName}.{TypeScriptNaming.ToCamelCase(cmd.Name)} and committing the unit of work.", dispatches);
        sb.Append(Indent).Append("async handle(request: ").Append(requestType).Append("): Promise<").Append(result ?? "void").Append("> {\n");
        sb.Append(Indent).Append(Indent).Append("const aggregate = await ").Append(repo).Append(".getById(request.").Append(idProp).Append(");\n");
        sb.Append(Indent).Append(Indent).Append("if (aggregate === undefined) {\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("throw new AggregateNotFoundError('").Append(rootName).Append("', request.").Append(idProp).Append(");\n");
        sb.Append(Indent).Append(Indent).Append("}\n");
        sb.Append(Indent).Append(Indent).Append(result is null ? "" : "const result = ").Append("aggregate.")
          .Append(TypeScriptNaming.ToCamelCase(cmd.Name)).Append('(').Append(args).Append(");\n");

        // EF tracks the loaded entity; the TS repository is explicit, so the handler saves it back (which
        // is also where a versioned root's optimistic-concurrency check runs).
        if (ops.Contains("update"))
        {
            sb.Append(Indent).Append(Indent).Append("await ").Append(repo).Append(".update(aggregate);\n");
        }

        WriteCommitAndDispatch(sb, dispatches);
        if (result is not null)
        {
            sb.Append(Indent).Append(Indent).Append("return result;\n");
        }

        sb.Append(Indent).Append("}\n}\n");
        files.Add(AppFile(emit, ctx, handlerType, sb.ToString()));
        return new TsAppRegistration(TypeScriptNaming.ToCamelCase(behavior), handlerType, HandlerConstruct(handlerType, dispatches), requestType + "Validator");
    }

    private TsAppRegistration EmitAppFactoryHandler(
        TsEmitContext emit, List<EmittedFile> files, ContextNode ctx, EntityDecl root, FactoryDecl factory, bool dispatches, TypeScriptTypeMapper typeMapper)
    {
        var rootName = TypeScriptNaming.ToPascalCase(root.Name);
        var method = TypeScriptNaming.ToCamelCase(factory.Name);
        var behavior = rootName + TypeScriptNaming.ToPascalCase(factory.Name);
        var requestType = behavior + "Request";
        var handlerType = behavior + "Handler";
        var fields = factory.Parameters.Select(p => (TypeScriptNaming.ToCamelCase(p.Name), typeMapper.Map(p.Type, ctx.Name))).ToList();
        var args = string.Join(", ", factory.Parameters.Select(p => "request." + TypeScriptNaming.ToCamelCase(p.Name)));

        var sb = new StringBuilder();
        WriteRequestAndValidator(emit, sb, ctx.Name, requestType, $"Request for {rootName}.{method}: the factory's parameters.",
            fields, factory.Parameters, factory.Body, typeMapper);
        WriteHandlerOpen(sb, handlerType, factory.Doc ?? $"Handles {requestType} by creating a {rootName} via {rootName}.{method} and committing the unit of work.", dispatches);
        sb.Append(Indent).Append("async handle(request: ").Append(requestType).Append("): Promise<").Append(rootName).Append("> {\n");
        sb.Append(Indent).Append(Indent).Append("const aggregate = ").Append(rootName).Append('.').Append(method).Append('(').Append(args).Append(");\n");
        sb.Append(Indent).Append(Indent).Append("await this.unitOfWork.").Append(TypeScriptNaming.ToCamelCase(Pluralize(rootName))).Append(".add(aggregate);\n");
        WriteCommitAndDispatch(sb, dispatches);
        sb.Append(Indent).Append(Indent).Append("return aggregate;\n");
        sb.Append(Indent).Append("}\n}\n");
        files.Add(AppFile(emit, ctx, handlerType, sb.ToString()));
        return new TsAppRegistration(TypeScriptNaming.ToCamelCase(behavior), handlerType, HandlerConstruct(handlerType, dispatches), requestType + "Validator");
    }

    /// <summary>
    /// The request's identity property: <c>id</c>, or a non-colliding name when a command parameter is itself
    /// named <c>id</c> (the TS mirror of C#'s <c>CSharpNaming.CommandIdProperty</c>, #1748).
    /// </summary>
    private static string CommandIdProperty(CommandDecl cmd)
    {
        var taken = cmd.Parameters.Select(p => TypeScriptNaming.ToCamelCase(p.Name)).ToHashSet(StringComparer.Ordinal);
        var prop = "id";
        while (taken.Contains(prop))
        {
            prop = "aggregate" + char.ToUpperInvariant(prop[0]) + prop[1..];
        }

        return prop;
    }

    /// <summary>
    /// Writes the request interface and its validator: (a) each value-object parameter's invariants and
    /// (b) the behavior's <c>requires</c> clauses that reference only its parameters, as a
    /// <c>validate(request)</c> returning the failed rules' messages — structurally the infrastructure
    /// layer's <c>Validator&lt;TRequest&gt;</c>, so it plugs straight into <c>validationBehavior</c>. A rule the
    /// translator cannot render is skipped; the aggregate's own guards remain the backstop.
    /// </summary>
    private void WriteRequestAndValidator(
        TsEmitContext emit, StringBuilder sb, string context, string requestType, string requestDoc,
        IReadOnlyList<(string Prop, string Type)> fields, IReadOnlyList<Param> parameters, IReadOnlyList<CommandStmt> body,
        TypeScriptTypeMapper typeMapper)
    {
        WriteDoc(sb, requestDoc, "");
        sb.Append("export interface ").Append(requestType).Append(" {\n");
        foreach (var (prop, type) in fields)
        {
            sb.Append(Indent).Append("readonly ").Append(prop).Append(": ").Append(type).Append(";\n");
        }

        sb.Append("}\n\n");

        var rules = new List<(string Test, string Message)>();
        foreach (Param p in parameters)
        {
            if (p.Type.IsOptional || !emit.Index.TryGetDeclIn(context, p.Type.Name, out TypeDecl decl) || decl is not ValueObjectDecl vo)
            {
                continue;
            }

            var translator = new TypeScriptExpressionTranslator(emit.Index, vo.Members, emit.EnumMemberToType, typeMapper, context,
                memberReceiver: "request." + TypeScriptNaming.ToCamelCase(p.Name), regexMatchTimeoutMs: _options.RegexMatchTimeoutMs);
            foreach (Invariant inv in vo.Invariants)
            {
                if (TryGuardTest(inv.Condition, translator) is { } test)
                {
                    rules.Add((test, inv.Message ?? SynthesizeMessage()));
                }
            }
        }

        var paramNames = parameters.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var reqTranslator = new TypeScriptExpressionTranslator(emit.Index, parameters.Select(p => new Member(p.Name, p.Type, null)).ToList(),
            emit.EnumMemberToType, typeMapper, context, memberReceiver: "request", regexMatchTimeoutMs: _options.RegexMatchTimeoutMs);
        foreach (RequiresClause req in body.OfType<RequiresClause>())
        {
            var free = MemberAnalysis.ReferencedIdentifiers(req.Condition).ToHashSet(StringComparer.Ordinal);
            if (free.Count > 0 && free.All(paramNames.Contains) && TryGuardTest(req.Condition, reqTranslator) is { } test)
            {
                rules.Add((test, req.Message ?? SynthesizeMessage()));
            }
        }

        WriteDoc(sb, $"Validates {requestType}, with rules derived from the model's invariants.", "");
        sb.Append("export class ").Append(requestType).Append("Validator {\n");
        if (rules.Count == 0)
        {
            sb.Append(Indent).Append("validate(_request: ").Append(requestType).Append("): readonly string[] {\n");
            sb.Append(Indent).Append(Indent).Append("return [];\n");
        }
        else
        {
            sb.Append(Indent).Append("validate(request: ").Append(requestType).Append("): readonly string[] {\n");
            sb.Append(Indent).Append(Indent).Append("const errors: string[] = [];\n");
            foreach (var (test, message) in rules)
            {
                sb.Append(Indent).Append(Indent).Append("if (").Append(test).Append(") {\n");
                sb.Append(Indent).Append(Indent).Append(Indent).Append("errors.push(").Append(RuleLiteral(message)).Append(");\n");
                sb.Append(Indent).Append(Indent).Append("}\n");
            }

            sb.Append(Indent).Append(Indent).Append("return errors;\n");
        }

        sb.Append(Indent).Append("}\n}\n\n");
    }

    /// <summary>The violation test for a rule, or <c>null</c> when the translator cannot render it statically.</summary>
    private static string? TryGuardTest(Expr condition, TypeScriptExpressionTranslator translator)
    {
        try
        {
            return GuardTest(condition, translator, TypeScriptExpressionTranslator.NameMode.Property);
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    private static void WriteHandlerOpen(StringBuilder sb, string handlerType, string doc, bool dispatches)
    {
        WriteDoc(sb, doc, "");
        sb.Append("export class ").Append(handlerType).Append(" {\n");
        if (dispatches)
        {
            sb.Append(Indent).Append("constructor(\n");
            sb.Append(Indent).Append(Indent).Append("private readonly unitOfWork: IUnitOfWork,\n");
            sb.Append(Indent).Append(Indent).Append("private readonly dispatcher: DomainEventDispatcher,\n");
            sb.Append(Indent).Append(") {}\n\n");
        }
        else
        {
            sb.Append(Indent).Append("constructor(private readonly unitOfWork: IUnitOfWork) {}\n\n");
        }
    }

    /// <summary>
    /// Commits, then hands each recorded domain event to the dispatcher in recording order. The list is
    /// cleared only after the loop completes, so a mid-dispatch throw leaves the events for a retry.
    /// </summary>
    private static void WriteCommitAndDispatch(StringBuilder sb, bool dispatches)
    {
        sb.Append(Indent).Append(Indent).Append("await this.unitOfWork.saveChangesAsync();\n");
        if (!dispatches)
        {
            return;
        }

        sb.Append(Indent).Append(Indent).Append("for (const domainEvent of aggregate.domainEvents) {\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("await this.dispatcher.dispatch(domainEvent);\n");
        sb.Append(Indent).Append(Indent).Append("}\n");
        sb.Append(Indent).Append(Indent).Append("aggregate.clearDomainEvents();\n");
    }

    private static string HandlerConstruct(string type, bool dispatches) =>
        $"new {type}(unitOfWork{(dispatches ? ", dispatcher" : "")})";

    // ----------------------------------------------------------------------
    // Query handlers + service implementations
    // ----------------------------------------------------------------------

    /// <summary>
    /// A concrete handler for the query's <c>&lt;Query&gt;Handler</c> contract. A single-result query keyed
    /// by its read model's source-root identity loads through the repository and projects with the emitted
    /// <c>&lt;ReadModel&gt;Projection</c>; any other shape is a store-specific query the model does not
    /// express, so the handler rejects until implemented (the C# emitter's convention).
    /// </summary>
    private TsAppRegistration EmitAppQueryHandler(TsEmitContext emit, List<EmittedFile> files, ContextNode ctx, QueryDecl query, TypeScriptTypeMapper typeMapper)
    {
        var name = TypeScriptNaming.ToPascalCase(query.Name);
        var handlerType = name + "QueryHandler";
        var resultType = typeMapper.Map(query.ResultType, ctx.Name);
        var byId = ResolveByIdentityQuery(query, ctx);

        var sb = new StringBuilder();
        WriteDoc(sb, query.Doc ?? $"Handles the {name} query.", "");
        sb.Append("export class ").Append(handlerType).Append(" implements ").Append(name).Append("Handler {\n");
        if (byId is { } b)
        {
            sb.Append(Indent).Append("constructor(private readonly unitOfWork: IUnitOfWork) {}\n\n");
            sb.Append(Indent).Append("async handle(query: ").Append(name).Append("): Promise<").Append(resultType).Append("> {\n");
            sb.Append(Indent).Append(Indent).Append("const aggregate = await this.unitOfWork.").Append(b.Plural).Append(".getById(query.").Append(b.Criterion).Append(");\n");
            sb.Append(Indent).Append(Indent).Append("if (aggregate === undefined) {\n");
            // An optional result reports the miss as `undefined` (C#'s nullable policy); otherwise it throws.
            sb.Append(Indent).Append(Indent).Append(Indent).Append(query.ResultType.IsOptional
                ? "return undefined;\n"
                : $"throw new AggregateNotFoundError('{b.Root}', query.{b.Criterion});\n");
            sb.Append(Indent).Append(Indent).Append("}\n");
            sb.Append(Indent).Append(Indent).Append("return ").Append(b.ReadModel).Append("Projection(aggregate);\n");
        }
        else
        {
            sb.Append(Indent).Append("handle(_query: ").Append(name).Append("): Promise<").Append(resultType).Append("> {\n");
            sb.Append(Indent).Append(Indent).Append("return Promise.reject(new Error(").Append(RuleLiteral(
                $"{name} requires a read-store query the Koine model does not express; implement it against your projection store.")).Append("));\n");
        }

        sb.Append(Indent).Append("}\n}\n");
        files.Add(AppFile(emit, ctx, handlerType, sb.ToString()));
        return new TsAppRegistration(TypeScriptNaming.ToCamelCase(name), handlerType, byId is null ? $"new {handlerType}()" : $"new {handlerType}(unitOfWork)", null);
    }

    /// <summary>
    /// The by-identity load of a query, or <c>null</c>: a single result over a read model whose source is an
    /// aggregate root (exposing getById), with a criterion typed as that root's identity. Returns the
    /// unit-of-work property, the criterion property and the root name. Shared with the api layer.
    /// </summary>
    private static (string Plural, string Criterion, string Root, string ReadModel)? ResolveByIdentityQuery(QueryDecl query, ContextNode ctx)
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
        var rootName = TypeScriptNaming.ToPascalCase(root.Name);
        return id is null
            ? null
            : (TypeScriptNaming.ToCamelCase(Pluralize(rootName)), TypeScriptNaming.ToCamelCase(id.Name), rootName, TypeScriptNaming.ToPascalCase(readModel.Name));
    }

    /// <summary>The <c>I&lt;Service&gt;</c> implementation: Koine binds no use case to a behavior, so each method rejects until wired.</summary>
    private TsAppRegistration EmitAppServiceImpl(TsEmitContext emit, List<EmittedFile> files, ContextNode ctx, ServiceDecl svc, TypeScriptTypeMapper typeMapper)
    {
        var context = ctx.Name;
        var name = TypeScriptNaming.ToPascalCase(svc.Name);
        // `<Service>Application`, unless that is the context's own wiring module (a service named after its context).
        var implType = name == TypeScriptNaming.ToPascalCase(ctx.Name) ? name + "ApplicationService" : name + "Application";
        var sb = new StringBuilder();
        WriteDoc(sb, $"Application-service implementation of I{name}. Koine does not bind use cases to aggregate behaviors, "
            + "so each method rejects until wired; the generated command/factory handlers are the real entry points.", "");
        sb.Append("export class ").Append(implType).Append(" implements I").Append(name).Append(" {\n");
        var first = true;
        foreach (UseCaseDecl uc in svc.UseCases)
        {
            if (!first)
            {
                sb.Append('\n');
            }

            first = false;
            var method = TypeScriptNaming.ToCamelCase(uc.Name);
            var ret = uc.ReturnType is null ? "Promise<void>" : $"Promise<{typeMapper.Map(uc.ReturnType, context)}>";
            var paramList = string.Join(", ", uc.Parameters.Select(p => $"_{TypeScriptNaming.ToCamelCase(p.Name)}: {typeMapper.Map(p.Type, context)}"));
            sb.Append(Indent).Append(method).Append('(').Append(paramList).Append("): ").Append(ret).Append(" {\n");
            sb.Append(Indent).Append(Indent).Append("return Promise.reject(new Error(").Append(RuleLiteral(
                $"{name}.{method} is not bound to an aggregate behavior; call the generated handler or implement this method.")).Append("));\n");
            sb.Append(Indent).Append("}\n");
        }

        sb.Append("}\n");
        files.Add(AppFile(emit, ctx, implType, sb.ToString()));
        return new TsAppRegistration(TypeScriptNaming.ToCamelCase(name), implType, $"new {implType}()", null);
    }

    // ----------------------------------------------------------------------
    // Wiring + file assembly
    // ----------------------------------------------------------------------

    /// <summary>
    /// The context's <c>&lt;Context&gt;Application</c> shape and <c>register&lt;Context&gt;Application</c>
    /// factory — the idiomatic analogue of C#'s <c>Add&lt;Context&gt;Application</c> DI extension.
    /// </summary>
    private EmittedFile EmitApplicationWiring(TsEmitContext emit, ContextNode ctx, IReadOnlyList<TsAppRegistration> registrations, bool hasUnitOfWork, bool dispatches)
    {
        var context = ctx.Name;
        var ctxPascal = TypeScriptNaming.ToPascalCase(context);
        var shape = ctxPascal + "Application";
        var validated = registrations.Where(r => r.Validator is not null).ToList();

        var sb = new StringBuilder();
        WriteDoc(sb, $"The assembled {context} application layer: one handler per command, factory and query, the "
            + "application services, and the request validators (plug them into the infrastructure validationBehavior).", "");
        sb.Append("export interface ").Append(shape).Append(" {\n");
        foreach (TsAppRegistration r in registrations)
        {
            sb.Append(Indent).Append("readonly ").Append(r.Prop).Append(": ").Append(r.Type).Append(";\n");
        }

        if (validated.Count > 0)
        {
            sb.Append(Indent).Append("readonly validators: {\n");
            foreach (TsAppRegistration r in validated)
            {
                sb.Append(Indent).Append(Indent).Append("readonly ").Append(r.Prop).Append(": ").Append(r.Validator).Append(";\n");
            }

            sb.Append(Indent).Append("};\n");
        }

        sb.Append("}\n\n");

        var doc = $"Wires the {context} application layer (the analogue of C#'s Add{ctxPascal}Application).";
        if (dispatches)
        {
            doc += " Supply your own DomainEventDispatcher — Koine emits that contract but no implementation.";
        }

        WriteDoc(sb, doc, "");
        var parameters = new List<string>();
        if (hasUnitOfWork)
        {
            parameters.Add("unitOfWork: IUnitOfWork");
        }

        if (dispatches)
        {
            parameters.Add("dispatcher: DomainEventDispatcher");
        }

        sb.Append("export function register").Append(shape).Append('(').Append(string.Join(", ", parameters)).Append("): ").Append(shape).Append(" {\n");
        sb.Append(Indent).Append("return {\n");
        foreach (TsAppRegistration r in registrations)
        {
            sb.Append(Indent).Append(Indent).Append(r.Prop).Append(": ").Append(r.Construct).Append(",\n");
        }

        if (validated.Count > 0)
        {
            sb.Append(Indent).Append(Indent).Append("validators: {\n");
            foreach (TsAppRegistration r in validated)
            {
                sb.Append(Indent).Append(Indent).Append(Indent).Append(r.Prop).Append(": new ").Append(r.Validator).Append("(),\n");
            }

            sb.Append(Indent).Append(Indent).Append("},\n");
        }

        sb.Append(Indent).Append("};\n");
        sb.Append("}\n");

        var extra = registrations.Select(r => (r.Type, ModulePathFor(context, KindFolder.Application, r.Type)))
            .Concat(validated.Select(r => (r.Validator!, ModulePathFor(context, KindFolder.Application, r.Type))))
            .ToList();
        return AppFile(emit, ctx, shape, sb.ToString(), extra);
    }

    /// <summary>
    /// Assembles an application-layer module: user types resolve through the shared type table; the
    /// layer's own references (the unit of work, query/service contracts, read-model projections and the
    /// runtime seams) are imported explicitly.
    /// </summary>
    private EmittedFile AppFile(TsEmitContext emit, ContextNode ctx, string name, string body, IReadOnlyList<(string, string)>? more = null)
    {
        var context = ctx.Name;
        var extra = new List<(string Symbol, string Module)>
        {
            ("IUnitOfWork", ModulePathFor(context, KindFolder.Abstractions, "IUnitOfWork")),
            ("DomainEventDispatcher", TsRuntime.ModuleName),
            ("AggregateNotFoundError", TsRuntime.ModuleName),
        };
        {
            foreach (QueryDecl q in ctx.Types.OfType<QueryDecl>())
            {
                var qName = TypeScriptNaming.ToPascalCase(q.Name);
                var qModule = ModulePathFor(ModelIndex.NamespaceOf(context, q.ModulePath), KindFolder.Queries, qName);
                extra.Add((qName, qModule));
                extra.Add((qName + "Handler", qModule));
            }

            foreach (ReadModelDecl rm in ctx.Types.OfType<ReadModelDecl>())
            {
                var rmName = TypeScriptNaming.ToPascalCase(rm.Name);
                extra.Add((rmName + "Projection", ModulePathFor(ModelIndex.NamespaceOf(context, rm.ModulePath), KindFolder.ReadModels, rmName)));
            }

            foreach (ServiceDecl svc in ctx.Services.Where(s => s.UseCases.Count > 0))
            {
                var iface = "I" + TypeScriptNaming.ToPascalCase(svc.Name);
                extra.Add((iface, ModulePathFor(context, KindFolder.Services, iface)));
            }
        }

        extra.AddRange(more ?? []);
        return new EmittedFile(PathFor(context, KindFolder.Application, name),
            Assemble(emit, context, KindFolder.Application, body, name: null, SourceSpan.None, extra));
    }
}
