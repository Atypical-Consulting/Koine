using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The opt-in Application layer of <see cref="PhpEmitter"/> (issue #2136, <c>--layers application</c>), the PHP port
/// of <c>CSharpEmitter.Application.cs</c> by way of the Python one. Per context with something to handle, under
/// <c>&lt;Ctx&gt;/Application/</c>: a <c>final readonly</c> request DTO and an invokable handler per aggregate command
/// (load by id → run → commit → dispatch domain events) and per factory (create → save → commit → dispatch), a
/// <c>Validator</c> per request with parameter-only preconditions, a query handler per query, a stub implementation
/// per use-case service, and a <c>&lt;Ctx&gt;Handlers</c> bundle whose <c>create()</c> wires them all — dependency-free,
/// the PHP analogue of the C# DI extension. The <c>DomainEventDispatcher</c>/<c>NotFoundException</c> seams live in the
/// runtime (<see cref="PhpRuntime"/>). Integration events stay buffered on the aggregate for the outbox (#2140).
/// </summary>
public sealed partial class PhpEmitter
{
    /// <summary>One emitted handler: its bundle property, class, and whether it takes the unit of work/dispatcher.</summary>
    private sealed record PhpHandler(string Prop, string ClassName, bool TakesUow, bool TakesDispatcher);

    /// <summary>
    /// Emits the application layer for every context, with the C# gates: entity-rooted aggregates, command handlers
    /// only with <c>getById</c>, factory handlers only with <c>add</c>, and every query.
    /// </summary>
    private void EmitApplicationLayer(PhpEmitContext emit, KoineModel model, List<EmittedFile> files, PhpTypeMapper typeMapper)
    {
        foreach (ContextNode ctx in model.Contexts)
        {
            var handlers = new List<PhpHandler>();

            // Class names already in use: every catalogued type (so an application class never shadows a domain import).
            // The fixed-name classes (query handlers, use-case implementations, the bundle) claim theirs first; then a
            // `<Root><Op>` stem that lands on a taken name (`Order.placeLine` vs `OrderPlace.line`) gets a numeric suffix
            // rather than silently colliding.
            var taken = new HashSet<string>(_typeCatalog.Keys, StringComparer.Ordinal);
            var queryHandlerNames = ctx.Types.OfType<QueryDecl>()
                .ToDictionary(q => q, q => ClaimName(taken, PhpNaming.ClassName(q.Name) + "Handler"));
            var useCaseServices = ctx.Services.Where(sv => sv.UseCases.Count > 0).ToList();
            var serviceImplNames = useCaseServices
                .ToDictionary(sv => sv, sv => ClaimName(taken, PhpNaming.ClassName(sv.Name) + "Application"));
            var bundleName = ClaimName(taken, PhpNaming.ToPascalCase(ctx.Name) + "Handlers");

            foreach (AggregateDecl agg in ctx.Types.OfType<AggregateDecl>().Where(a => a.RootEntity() is not null))
            {
                EntityDecl root = agg.RootEntity()!;
                var ops = agg.Repository?.Operations ?? DefaultRepositoryOps;
                var dispatches = EmitsEvents(root);
                if (ops.Contains("getById"))
                {
                    foreach (CommandDecl cmd in root.Commands)
                    {
                        handlers.Add(EmitCommandHandler(emit, files, ctx.Name, root, cmd, dispatches,
                            ops.Contains("update"), typeMapper, taken));
                    }
                }

                if (ops.Contains("add"))
                {
                    foreach (FactoryDecl factory in root.Factories)
                    {
                        handlers.Add(EmitFactoryHandler(emit, files, ctx.Name, root, factory, dispatches, typeMapper, taken));
                    }
                }
            }

            foreach (QueryDecl query in ctx.Types.OfType<QueryDecl>())
            {
                handlers.Add(EmitQueryHandler(files, ctx, query, typeMapper, queryHandlerNames[query]));
            }

            foreach (ServiceDecl svc in useCaseServices)
            {
                files.Add(EmitApplicationServiceImpl(svc, ctx.Name, typeMapper, serviceImplNames[svc]));
            }

            if (handlers.Count > 0)
            {
                files.Add(EmitHandlersBundle(ctx.Name, handlers, bundleName));
            }
        }
    }

    private EmittedFile AppFile(string context, string className, string body, IReadOnlyDictionary<string, string>? symbolContext = null,
        IReadOnlyDictionary<string, string>? aliasImports = null) =>
        new(PathFor(context, KindFolder.Application, className),
            Assemble(context, KindFolder.Application, body, className, symbolContext is { Count: > 0 } ? symbolContext : null,
                aliasImports is { Count: > 0 } ? aliasImports : null));

    /// <summary>
    /// Retypes a reference to another context's class whose short name this file already binds elsewhere (the handler's
    /// own root or id, or another parameter, per <paramref name="hints"/>): it becomes the alias <c>&lt;Ctx&gt;&lt;Name&gt;</c>,
    /// recorded in <paramref name="aliases"/> for a <c>use … as</c> import, since PHP cannot import both under one name.
    /// Collection elements are retyped the same way; anything else is returned unchanged.
    /// </summary>
    private TypeRef AliasForeign(TypeRef type, string context, IReadOnlyDictionary<string, string> hints, Dictionary<string, string> aliases)
    {
        if (type.Element is not null || type.Value is not null)
        {
            return type with
            {
                Element = type.Element is null ? null : AliasForeign(type.Element, context, hints, aliases),
                Value = type.Value is null ? null : AliasForeign(type.Value, context, hints, aliases),
            };
        }

        var cls = PhpNaming.ClassName(type.Name);
        var owner = type.Qualifier ?? context;
        if (!hints.TryGetValue(cls, out var bound) || bound == owner || FqnIn(cls, owner) is not { } fqn)
        {
            return type;
        }

        // ponytail: `<Ctx><Name>` could itself shadow a catalogued type of that name; none is known to.
        var alias = PhpNaming.ToPascalCase(owner) + cls;
        aliases[alias] = fqn;
        return type with { Name = alias, Qualifier = null };
    }

    /// <summary>
    /// The <c>use</c>-import hints for a set of parameters (and an optional result), as every other emit site builds them.
    /// A handler's own root and identity are pinned to <paramref name="context"/> last, so a same-named parameter type from
    /// another context never redirects the aggregate the handler loads.
    /// </summary>
    private static Dictionary<string, string> ImportHints(
        string context, IEnumerable<Param> parameters, TypeRef? result = null, EntityDecl? root = null)
    {
        var hints = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Param p in parameters)
        {
            CollectImportHints(p.Type, context, hints);
        }

        if (result is not null)
        {
            CollectImportHints(result, context, hints);
        }

        if (root is not null)
        {
            hints[PhpNaming.ClassName(root.Name)] = context;
            hints[PhpNaming.ClassName(root.IdentityName)] = context;
        }

        return hints;
    }

    /// <summary>Claims the <c>&lt;stem&gt;Request/Validator/Handler</c> names, appending 2, 3… while any is taken.</summary>
    private static string ClaimBehaviorName(ISet<string> taken, string stem)
    {
        string[] suffixes = ["Request", "Validator", "Handler"];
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

    /// <summary>Claims <paramref name="name"/>, or <c>name2</c>, <c>name3</c>… while it is taken.</summary>
    private static string ClaimName(ISet<string> taken, string name)
    {
        var candidate = name;
        for (var n = 2; !taken.Add(candidate); n++)
        {
            candidate = name + n;
        }

        return candidate;
    }

    private static string Prop(string name) => PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(name));

    /// <summary>The request's id property: <c>id</c>, prefixed with <c>aggregate</c> while a parameter already takes the name.</summary>
    private static string RequestIdProp(IReadOnlyList<Param> parameters)
    {
        var names = parameters.Select(p => Prop(p.Name)).ToHashSet(StringComparer.Ordinal);
        var id = "id";
        while (names.Contains(id))
        {
            id = "aggregate" + char.ToUpperInvariant(id[0]) + id[1..];
        }

        return id;
    }

    /// <summary>Writes the request DTO: a <c>final readonly class</c> of the optional id, then the operation's parameters.</summary>
    private EmittedFile EmitRequest(string context, string requestName, string summary, (string Prop, string Type)? id,
        IReadOnlyList<Param> declared, PhpTypeMapper typeMapper, EntityDecl root)
    {
        var hints = ImportHints(context, declared, root: root);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        var parameters = declared.Select(p => p with { Type = AliasForeign(p.Type, context, hints, aliases) }).ToList();
        var sb = new StringBuilder();
        WriteDoc(sb, summary, "");
        sb.Append("final readonly class ").Append(requestName).Append("\n{\n");
        var fields = new List<string>();
        if (id is { } i)
        {
            fields.Add($"public {i.Type} ${i.Prop}");
        }

        fields.AddRange(parameters.Select(p => $"public {typeMapper.Map(p.Type, context)} ${Prop(p.Name)}"));
        if (fields.Count > 0)
        {
            WriteMethodDoc(sb, Indent, typeMapper, parameters.Select(p => (Prop(p.Name), p.Type)).ToList(), null, null, context);
            sb.Append(Indent).Append("public function __construct(\n");
            sb.Append(string.Join(",\n", fields.Select(f => Indent + Indent + f))).Append('\n');
            sb.Append(Indent).Append(") {\n").Append(Indent).Append("}\n");
        }

        sb.Append("}\n");
        return AppFile(context, requestName, sb.ToString(), hints, aliases);
    }

    /// <summary>
    /// Writes a validator for <paramref name="requestName"/> when the operation has preconditions that read only its
    /// parameters (the C# FluentValidation rules); it implements the runtime <c>Validator</c>, so the infrastructure
    /// <c>ValidationBehavior</c> can run it too. A value-object parameter needs no rule: it rejects a broken invariant at
    /// construction. Returns <c>false</c> (and writes nothing) without a rule.
    /// </summary>
    private bool EmitValidator(PhpEmitContext emit, List<EmittedFile> files, string context, string requestName, string validatorName,
        IReadOnlyList<Param> parameters, IReadOnlyList<CommandStmt> body)
    {
        var paramNames = parameters.Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var translator = new PhpExpressionTranslator(
            emit.Index, parameters.Select(p => new Member(p.Name, p.Type, null)).ToList(), emit.EnumMemberToType,
            context: context, memberReceiver: "request", regexMatchTimeoutMs: _options.RegexMatchTimeoutMs);
        var rules = new List<(string Failing, string Message)>();
        foreach (RequiresClause clause in body.OfType<RequiresClause>())
        {
            var refs = MemberAnalysis.ReferencedIdentifiers(clause.Condition).ToList();
            if (refs.Count == 0 || !refs.All(paramNames.Contains))
            {
                continue;
            }

            try
            {
                var failing = clause.Condition is GuardExpr guard
                    ? translator.Translate(guard.Condition, PhpExpressionTranslator.NameMode.Property) + " && "
                      + translator.TranslateNegated(guard.Body)
                    : translator.TranslateNegated(clause.Condition);
                rules.Add((failing, clause.Message ?? "requires " + ExprDescriber.Describe(clause.Condition)));
            }
            catch (Exception)
            {
                // ponytail: an untranslatable precondition is skipped, as in C#; the aggregate still enforces it.
            }
        }

        if (rules.Count == 0)
        {
            return false;
        }

        var i2 = Indent + Indent;
        var sb = new StringBuilder();
        WriteDoc(sb, $"Pre-flight checks for {requestName}: the preconditions that read only its fields.", "");
        sb.Append("final class ").Append(validatorName).Append(" implements \\Koine\\Runtime\\Validator\n{\n");
        sb.Append(Indent).Append("/** @return list<string> */\n");
        sb.Append(Indent).Append("public function validate(object $request): array\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(i2).Append("if (!$request instanceof ").Append(requestName).Append(") {\n");
        sb.Append(i2).Append(Indent).Append("return [];\n");
        sb.Append(i2).Append("}\n\n");
        sb.Append(i2).Append("$errors = [];\n");
        foreach (var (failing, message) in rules)
        {
            sb.Append(i2).Append("if (").Append(failing).Append(") {\n");
            sb.Append(i2).Append(Indent).Append("$errors[] = ").Append(RuleLiteral(message)).Append(";\n");
            sb.Append(i2).Append("}\n");
        }

        sb.Append('\n').Append(i2).Append("return $errors;\n");
        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");
        files.Add(AppFile(context, validatorName, sb.ToString(), ImportHints(context, parameters)));
        return true;
    }

    /// <summary>Writes a handler's class header and promoted-property constructor (the validator defaults to a fresh one).</summary>
    private static void WriteHandlerHeader(StringBuilder sb, string className, string doc, string? uowName, bool dispatcher,
        string? validatorName = null)
    {
        WriteDoc(sb, doc, "");
        sb.Append("final readonly class ").Append(className).Append("\n{\n");
        var ps = new List<string>();
        if (uowName is not null)
        {
            ps.Add($"public {uowName} $unitOfWork");
        }

        if (dispatcher)
        {
            ps.Add("public \\Koine\\Runtime\\DomainEventDispatcher $dispatcher");
        }

        if (validatorName is not null)
        {
            ps.Add($"public {validatorName} $validator = new {validatorName}()");
        }

        if (ps.Count == 0)
        {
            return;
        }

        sb.Append(Indent).Append("public function __construct(\n");
        sb.Append(string.Join(",\n", ps.Select(p => Indent + Indent + p))).Append('\n');
        sb.Append(Indent).Append(") {\n").Append(Indent).Append("}\n\n");
    }

    /// <summary>Rejects a request that fails its validator before anything is loaded or changed.</summary>
    private static void WriteValidation(StringBuilder sb)
    {
        var i2 = Indent + Indent;
        sb.Append(i2).Append("$errors = $this->validator->validate($request);\n");
        sb.Append(i2).Append("if ($errors !== []) {\n");
        sb.Append(i2).Append(Indent).Append("throw new \\Koine\\Runtime\\ValidationException($errors);\n");
        sb.Append(i2).Append("}\n\n");
    }

    /// <summary>Commit, then dispatch and clear the domain events (cleared after the loop, so a failure keeps them for a retry).</summary>
    private static void WriteCommitAndDispatch(StringBuilder sb, bool dispatches)
    {
        var i2 = Indent + Indent;
        sb.Append(i2).Append("$this->unitOfWork->commit();\n");
        if (dispatches)
        {
            sb.Append(i2).Append("foreach ($aggregate->domainEvents() as $event) {\n");
            sb.Append(i2).Append(Indent).Append("$this->dispatcher->dispatch($event);\n");
            sb.Append(i2).Append("}\n");
            sb.Append(i2).Append("$aggregate->clearDomainEvents();\n");
        }
    }

    private static string UnitOfWorkName(string context) => PhpNaming.ToPascalCase(context) + "UnitOfWork";

    private static string RepositoryAccessor(EntityDecl root) => PhpNaming.MethodName(PluralizeName(root.Name)) + "()";

    private PhpHandler EmitCommandHandler(PhpEmitContext emit, List<EmittedFile> files, string context, EntityDecl root,
        CommandDecl cmd, bool dispatches, bool persistsThroughUpdate, PhpTypeMapper typeMapper, ISet<string> taken)
    {
        var rootName = PhpNaming.ClassName(root.Name);
        var behavior = ClaimBehaviorName(taken, rootName + PhpNaming.ToPascalCase(cmd.Name));
        var request = behavior + "Request";
        var handler = behavior + "Handler";
        var idProp = RequestIdProp(cmd.Parameters);
        var hints = ImportHints(context, cmd.Parameters, cmd.ReturnType, root);
        var aliases = new Dictionary<string, string>(StringComparer.Ordinal);
        TypeRef? result = cmd.ReturnType is { } declared ? AliasForeign(declared, context, hints, aliases) : null;
        var returnType = result is { } rt ? typeMapper.Map(rt, context) : "void";

        files.Add(EmitRequest(context, request, $"Runs `{cmd.Name}` on the {rootName} identified by `{idProp}`.",
            (idProp, PhpNaming.ClassName(root.IdentityName)), cmd.Parameters, typeMapper, root));
        var validated = EmitValidator(emit, files, context, request, behavior + "Validator", cmd.Parameters, cmd.Body);

        var i2 = Indent + Indent;
        var sb = new StringBuilder();
        WriteHandlerHeader(sb, handler, $"Loads the {rootName}, runs `{cmd.Name}`, commits, then dispatches its domain events.",
            UnitOfWorkName(context), dispatches, validated ? behavior + "Validator" : null);
        if (result is { } ret && typeMapper.DocType(ret, context) is { } retDoc)
        {
            sb.Append(Indent).Append("/** @return ").Append(retDoc).Append(" */\n");
        }

        sb.Append(Indent).Append("public function __invoke(").Append(request).Append(" $request): ").Append(returnType).Append('\n');
        sb.Append(Indent).Append("{\n");
        if (validated)
        {
            WriteValidation(sb);
        }

        var repo = "$this->unitOfWork->" + RepositoryAccessor(root);
        sb.Append(i2).Append("$aggregate = ").Append(repo).Append("->get($request->").Append(idProp).Append(");\n");
        sb.Append(i2).Append("if ($aggregate === null) {\n");
        sb.Append(i2).Append(Indent).Append("throw new \\Koine\\Runtime\\NotFoundException('").Append(rootName)
          .Append("', $request->").Append(idProp).Append(");\n");
        sb.Append(i2).Append("}\n\n");
        sb.Append(i2).Append(cmd.ReturnType is null ? "" : "$result = ").Append("$aggregate->")
          .Append(PhpNaming.EscapeIdentifier(PhpNaming.MethodName(cmd.Name))).Append('(')
          .Append(string.Join(", ", cmd.Parameters.Select(p => "$request->" + Prop(p.Name)))).Append(");\n");
        if (persistsThroughUpdate)
        {
            // Nothing tracks a loaded aggregate, so the change is written back through `update` (as in TypeScript); a
            // versioned repository rejects a stale writer there with ConcurrencyConflictException.
            sb.Append(i2).Append(repo).Append("->update($aggregate);\n");
        }

        WriteCommitAndDispatch(sb, dispatches);
        if (cmd.ReturnType is not null)
        {
            sb.Append('\n').Append(i2).Append("return $result;\n");
        }

        sb.Append(Indent).Append("}\n}\n");
        files.Add(AppFile(context, handler, sb.ToString(), hints, aliases));
        return new PhpHandler(PhpNaming.MethodName(behavior), handler, true, dispatches);
    }

    private PhpHandler EmitFactoryHandler(PhpEmitContext emit, List<EmittedFile> files, string context, EntityDecl root,
        FactoryDecl factory, bool dispatches, PhpTypeMapper typeMapper, ISet<string> taken)
    {
        var rootName = PhpNaming.ClassName(root.Name);
        var behavior = ClaimBehaviorName(taken, rootName + PhpNaming.ToPascalCase(factory.Name));
        var request = behavior + "Request";
        var handler = behavior + "Handler";

        files.Add(EmitRequest(context, request, $"Creates a new {rootName} through `{factory.Name}`.", null, factory.Parameters, typeMapper, root));
        var validated = EmitValidator(emit, files, context, request, behavior + "Validator", factory.Parameters, factory.Body);

        var i2 = Indent + Indent;
        var sb = new StringBuilder();
        WriteHandlerHeader(sb, handler, $"Creates a new {rootName} through `{factory.Name}`, saves it, commits, then dispatches its domain events.",
            UnitOfWorkName(context), dispatches, validated ? behavior + "Validator" : null);
        sb.Append(Indent).Append("public function __invoke(").Append(request).Append(" $request): ").Append(rootName).Append('\n');
        sb.Append(Indent).Append("{\n");
        if (validated)
        {
            WriteValidation(sb);
        }

        sb.Append(i2).Append("$aggregate = ").Append(rootName).Append("::").Append(PhpNaming.EscapeIdentifier(PhpNaming.MethodName(factory.Name)))
          .Append('(').Append(string.Join(", ", factory.Parameters.Select(p => "$request->" + Prop(p.Name)))).Append(");\n");
        sb.Append(i2).Append("$this->unitOfWork->").Append(RepositoryAccessor(root)).Append("->save($aggregate);\n");
        WriteCommitAndDispatch(sb, dispatches);
        sb.Append('\n').Append(i2).Append("return $aggregate;\n");
        sb.Append(Indent).Append("}\n}\n");
        files.Add(AppFile(context, handler, sb.ToString(), ImportHints(context, factory.Parameters, root: root)));
        return new PhpHandler(PhpNaming.MethodName(behavior), handler, true, dispatches);
    }

    /// <summary>
    /// Writes a query handler implementing the runtime <c>QueryHandler</c> (the per-query interface shares the query's
    /// file, which PSR-4 cannot autoload by its name). A by-identity query over an aggregate's read model loads the
    /// aggregate and projects it; anything else needs a read store the model does not express, so the handler throws
    /// <c>LogicException</c> for the consumer to replace (as in C#).
    /// </summary>
    private PhpHandler EmitQueryHandler(List<EmittedFile> files, ContextNode ctx, QueryDecl query, PhpTypeMapper typeMapper,
        string className)
    {
        var queryName = PhpNaming.ClassName(query.Name);
        var resultDoc = typeMapper.DocType(query.ResultType, ctx.Name) ?? typeMapper.Map(query.ResultType, ctx.Name);
        var i2 = Indent + Indent;

        ReadModelDecl? readModel = query.ResultType.Name == ModelIndex.ListTypeName
            ? null
            : ctx.Types.OfType<ReadModelDecl>().FirstOrDefault(r => r.Name == query.ResultType.Name);
        // Loading by id needs the repository's `get` (only emitted with `getById`) and a non-optional id criterion.
        AggregateDecl? owner = readModel is null
            ? null
            : ctx.Types.OfType<AggregateDecl>().FirstOrDefault(a => a.RootEntity()?.Name == readModel.SourceType
                && (a.Repository?.Operations ?? DefaultRepositoryOps).Contains("getById"));
        EntityDecl? root = owner?.RootEntity();
        Param? criterion = root is null ? null : query.Criteria.FirstOrDefault(c => c.Type.Name == root.IdentityName && !c.Type.IsOptional);

        var sb = new StringBuilder();
        var doc = criterion is null
            ? $"Answers {queryName} from a read store the model does not express: implement it."
            : $"Answers {queryName} by loading the {PhpNaming.ClassName(root!.Name)} and projecting it.";
        sb.Append("/**\n * ").Append(EscapeDoc(doc)).Append("\n *\n * @implements QueryHandler<").Append(queryName).Append(", ")
          .Append(resultDoc).Append(">\n */\n");
        var header = new StringBuilder();
        WriteHandlerHeader(header, className, "", criterion is null ? null : UnitOfWorkName(ctx.Name), false);
        sb.Append(header.ToString().Replace("final readonly class " + className + "\n",
            "final readonly class " + className + " implements QueryHandler\n", StringComparison.Ordinal));
        sb.Append(Indent).Append("/**\n");
        sb.Append(Indent).Append(" * @param ").Append(queryName).Append(" $query\n");
        sb.Append(Indent).Append(" *\n");
        sb.Append(Indent).Append(" * @return ").Append(resultDoc).Append('\n');
        sb.Append(Indent).Append(" */\n");
        sb.Append(Indent).Append("public function handle(mixed $query): mixed\n");
        sb.Append(Indent).Append("{\n");
        if (criterion is null)
        {
            sb.Append(i2).Append("throw new \\LogicException(")
              .Append(RuleLiteral($"{queryName} requires a read-store query the Koine model does not express; implement it against your projection store."))
              .Append(");\n");
        }
        else
        {
            var rootName = PhpNaming.ClassName(root!.Name);
            var rmName = PhpNaming.ClassName(readModel!.Name);
            var arg = "$query->" + PhpNaming.PropertyName(criterion.Name);
            var project = "\\" + FileNamespace(ctx.Name, KindFolder.ReadModels, rmName) + "\\to" + rmName;
            sb.Append(i2).Append("$aggregate = $this->unitOfWork->").Append(RepositoryAccessor(root)).Append("->get(").Append(arg).Append(");\n");
            sb.Append(i2).Append("if ($aggregate === null) {\n");
            sb.Append(i2).Append(Indent).Append("throw new \\Koine\\Runtime\\NotFoundException('").Append(rootName).Append("', ").Append(arg).Append(");\n");
            sb.Append(i2).Append("}\n\n");
            // The projection is a function in the read model's file, which PSR-4 does not autoload: load the class first.
            sb.Append(i2).Append("class_exists(").Append(rmName).Append("::class);\n\n");
            sb.Append(i2).Append("return ").Append(project).Append("($aggregate);\n");
        }

        sb.Append(Indent).Append("}\n}\n");
        files.Add(AppFile(ctx.Name, className, sb.ToString(), ImportHints(ctx.Name, query.Criteria, query.ResultType, root)));
        return new PhpHandler(PhpNaming.MethodName(queryName), className, criterion is not null, false);
    }

    /// <summary>
    /// Emits the <c>&lt;Service&gt;Application</c> implementation of a service's use-case interface: Koine does not bind a
    /// use case to an aggregate behavior, so each method throws until the consumer wires it (the generated handlers are the
    /// real entry points) - the C# <c>EmitApplicationServiceImpl</c>.
    /// </summary>
    private EmittedFile EmitApplicationServiceImpl(ServiceDecl svc, string context, PhpTypeMapper typeMapper, string implType)
    {
        var iface = UseCaseInterfaceName(svc);
        var sb = new StringBuilder();
        WriteDoc(sb, $"Application-service implementation of {iface}. Koine does not bind use cases to aggregate behaviors, "
            + "so each method throws until wired; the generated command/factory handlers are the real entry points.", "");
        sb.Append("final class ").Append(implType).Append(" implements \\").Append(FileNamespace(context, KindFolder.Services, iface))
          .Append('\\').Append(iface).Append("\n{\n");
        var first = true;
        foreach (UseCaseDecl uc in svc.UseCases)
        {
            if (!first)
            {
                sb.Append('\n');
            }

            first = false;
            var ps = uc.Parameters.Select(p => (PhpNaming.EscapeIdentifier(PhpNaming.MethodName(p.Name)), p.Type)).ToList();
            WriteMethodDoc(sb, Indent, typeMapper, ps, uc.ReturnType, null, context);
            var ret = uc.ReturnType is null ? "void" : typeMapper.Map(uc.ReturnType, context);
            sb.Append(Indent).Append("public function ").Append(PhpNaming.MethodName(uc.Name)).Append('(')
              .Append(string.Join(", ", ps.Select((p, i) => typeMapper.Map(uc.Parameters[i].Type, context) + " $" + p.Item1)))
              .Append("): ").Append(ret).Append('\n');
            sb.Append(Indent).Append("{\n");
            sb.Append(Indent).Append(Indent).Append("throw new \\LogicException(")
              .Append(RuleLiteral($"{svc.Name}.{PhpNaming.ToPascalCase(uc.Name)} is not bound to an aggregate behavior; call the generated handler or implement this method."))
              .Append(");\n");
            sb.Append(Indent).Append("}\n");
        }

        sb.Append("}\n");
        var hints = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (UseCaseDecl uc in svc.UseCases)
        {
            foreach (var (k, v) in ImportHints(context, uc.Parameters, uc.ReturnType))
            {
                hints[k] = v;
            }
        }

        return AppFile(context, implType, sb.ToString(), hints);
    }

    /// <summary>
    /// Writes <c>&lt;Ctx&gt;Handlers</c>: a readonly bundle of every handler of the context plus a <c>create()</c> named
    /// constructor wiring them to the unit of work (and dispatcher) — the dependency-free analogue of the C# DI extension.
    /// </summary>
    private EmittedFile EmitHandlersBundle(string context, IReadOnlyList<PhpHandler> handlers, string bundle)
    {
        var uow = UnitOfWorkName(context);
        var takesUow = handlers.Any(h => h.TakesUow);
        var takesDispatcher = handlers.Any(h => h.TakesDispatcher);
        var i2 = Indent + Indent;

        var sb = new StringBuilder();
        WriteDoc(sb, $"Every application handler of the {context} context.", "");
        sb.Append("final readonly class ").Append(bundle).Append("\n{\n");
        sb.Append(Indent).Append("public function __construct(\n");
        sb.Append(string.Join(",\n", handlers.Select(h => i2 + "public " + h.ClassName + " $" + h.Prop))).Append('\n');
        sb.Append(Indent).Append(") {\n").Append(Indent).Append("}\n\n");

        var ps = new List<string>();
        if (takesUow)
        {
            ps.Add(uow + " $unitOfWork");
        }

        if (takesDispatcher)
        {
            ps.Add("\\Koine\\Runtime\\DomainEventDispatcher $dispatcher");
        }

        sb.Append(Indent).Append("/** Wires every handler to the given unit of work (and domain-event dispatcher). */\n");
        sb.Append(Indent).Append("public static function create(").Append(string.Join(", ", ps)).Append("): self\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(i2).Append("return new self(\n");
        sb.Append(string.Join(",\n", handlers.Select(h =>
        {
            var args = new List<string>();
            if (h.TakesUow)
            {
                args.Add("$unitOfWork");
            }

            if (h.TakesDispatcher)
            {
                args.Add("$dispatcher");
            }

            return i2 + Indent + "new " + h.ClassName + "(" + string.Join(", ", args) + ")";
        }))).Append('\n');
        sb.Append(i2).Append(");\n");
        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");
        return AppFile(context, bundle, sb.ToString());
    }
}
