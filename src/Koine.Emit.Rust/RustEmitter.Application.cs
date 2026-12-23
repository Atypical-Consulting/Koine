using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The opt-in application layer of the Rust backend (issue #2164, <c>--layers application</c>), the Rust
/// analogue of the C# <c>CSharpEmitter.Application.cs</c> and the Java/TypeScript/Python application layers.
/// Per bounded context, a <c>crate::application::&lt;context&gt;</c> module (<c>src/application/&lt;context&gt;.rs</c>)
/// with:
/// <list type="bullet">
/// <item>per aggregate command and factory, a <c>&lt;Root&gt;&lt;Behavior&gt;Request</c> struct, its
/// <c>&lt;Request&gt;Validator</c> (the <c>requires</c> rules that read only the request) and a
/// <c>&lt;Root&gt;&lt;Behavior&gt;Handler</c> that loads (or creates) the aggregate, runs the behavior, saves it,
/// commits the unit of work, and only then hands the recorded domain events to a
/// <c>DomainEventDispatcher</c>;</item>
/// <item>a <c>&lt;Query&gt;QueryHandler</c> per query (a by-identity load is projected; any other shape fails with
/// <c>DomainError::Unimplemented</c> until implemented against a read store);</item>
/// <item>a <c>&lt;Service&gt;Application</c> implementation of each use-case trait, failing until bound;</item>
/// <item>a <c>&lt;Context&gt;Application</c> struct that owns the unit of work and the dispatcher and lends them
/// to each handler, the analogue of C#'s <c>Add&lt;Context&gt;Application</c>.</item>
/// </list>
/// The shared seams (<c>Handler</c> with a native <c>async fn</c>, <c>Validator</c>, <c>DomainEventDispatcher</c>)
/// live once in <c>src/application/mod.rs</c>. No runtime or framework dependency: the caller picks the executor.
/// </summary>
public sealed partial class RustEmitter
{
    private const string ApplicationLayerModule = "application";
    private const string EventDispatcher = "DomainEventDispatcher<DomainEvent>";

    /// <summary>One accessor of the wiring struct: its method, what it returns, how it builds it, and whether it borrows mutably.</summary>
    private readonly record struct RustAppAccessor(string Method, string Type, string Construct, bool Mutable, string Doc);

    /// <summary>Which of the unit of work (<c>U</c>) and the dispatcher (<c>D</c>) a handler borrows.</summary>
    private readonly record struct RustAppBorrows(bool UnitOfWork, bool Dispatcher)
    {
        public bool Any => UnitOfWork || Dispatcher;

        private IEnumerable<string> Names(bool bounded)
        {
            if (UnitOfWork)
            {
                yield return bounded ? "U: UnitOfWork" : "U";
            }

            if (Dispatcher)
            {
                yield return bounded ? "D: " + EventDispatcher : "D";
            }
        }

        /// <summary>The type parameters, bounded (<c>U: UnitOfWork, …</c>) or not, joined.</summary>
        public string Params(bool bounded) => string.Join(", ", Names(bounded));
    }

    /// <summary>
    /// What the application layer emitted, for the infrastructure layer's composition roots: the layer's module
    /// name and, per context name, its application module and what its <c>&lt;Context&gt;Application</c> owns.
    /// </summary>
    private sealed record RustAppWiring(string Layer, IReadOnlyDictionary<string, (string Module, RustAppBorrows Borrows)> Contexts);

    /// <summary>
    /// The crate-root module of an outer layer (<c>application</c>, <c>infrastructure</c>): its plain name, unless a
    /// flat-layout context module already takes it (a context named <c>Application</c> emits <c>src/application.rs</c>),
    /// in which case <c>&lt;layer&gt;_layer</c>. Under the layer-first layout every context lives under <c>domain::</c>,
    /// so nothing collides.
    /// </summary>
    private string LayerModule(KoineModel model, string layer) =>
        !_options.LayerFirst && model.Contexts.Any(c => _options.RemapModule(RustNaming.ToSnakeCase(c.Name)) == layer)
            ? layer + "_layer"
            : layer;

    /// <summary>Appends <c>pub mod &lt;module&gt;;</c> to the crate root.</summary>
    private static void DeclareLayer(List<EmittedFile> files, string module)
    {
        var lib = files.FindIndex(f => f.RelativePath == "src/lib.rs");
        files[lib] = files[lib] with { Contents = files[lib].Contents + "pub mod " + module + ";\n" };
    }

    private RustAppWiring EmitApplication(RustEmitContext emit, KoineModel model, List<EmittedFile> files)
    {
        var layer = LayerModule(model, ApplicationLayerModule);
        var contexts = new Dictionary<string, (string Module, RustAppBorrows Borrows)>(StringComparer.Ordinal);
        foreach (ContextNode ctx in model.Contexts)
        {
            var module = _options.RemapModule(RustNaming.ToSnakeCase(ctx.Name));
            if (EmitApplicationModule(emit, ctx, module, layer) is { } emitted)
            {
                files.Add(emitted.File);
                contexts[ctx.Name] = (module, emitted.Borrows);
            }
        }

        // The infrastructure layer's behaviors import the seams even when no context has a request to handle.
        if (contexts.Count > 0
            || (_options.EmitInfrastructure && model.Contexts.Any(c => c.Types.OfType<AggregateDecl>().Any(a => a.RootEntity() is not null))))
        {
            files.Add(new EmittedFile("src/" + layer + "/mod.rs", ApplicationSeams(contexts.Values.Select(c => c.Module), _options.EmitInfrastructure)));
            DeclareLayer(files, layer);
        }

        return new RustAppWiring(layer, contexts);
    }

    /// <summary>The application layer's root module: the per-context modules and the seams every handler shares.</summary>
    private static string ApplicationSeams(IEnumerable<string> modules, bool rollback)
    {
        var sb = new StringBuilder();
        sb.Append("// <auto-generated/>\n");
        sb.Append("//! The application layer: one module per bounded context, plus the seams its handlers share.\n\n");
        foreach (var module in modules.Order(StringComparer.Ordinal))
        {
            sb.Append("pub mod ").Append(module).Append(";\n");
        }

        sb.Append("""

            /// Handles one request type: the entry point of a command, factory or query. Native `async fn`, so the
            /// caller picks the executor.
            #[allow(async_fn_in_trait)]
            pub trait Handler<R> {
                /// What a handled request yields.
                type Output;
                /// What a failed request yields.
                type Error;

                /// Handles `request`.
                async fn handle(&mut self, request: R) -> Result<Self::Output, Self::Error>;
            }

            /// Checks a request before it reaches its handler, returning the messages of the rules it breaks.
            pub trait Validator<R> {
                fn validate(&self, request: &R) -> Vec<String>;
            }

            /// Receives each domain event an aggregate recorded, once its unit of work has committed. Koine emits
            /// this contract but no implementation; any `FnMut(&E)` closure is one.
            pub trait DomainEventDispatcher<E> {
                fn dispatch(&mut self, event: &E);
            }

            impl<E, F: FnMut(&E)> DomainEventDispatcher<E> for F {
                fn dispatch(&mut self, event: &E) {
                    self(event)
                }
            }

            """);
        if (rollback)
        {
            sb.Append("""
                /// A unit of work (or a handler borrowing one) that can discard every write since its last commit: what the
                /// infrastructure layer's `TransactionBehavior` calls when a request fails.
                pub trait Rollback {
                    fn rollback(&mut self);
                }

                """);
        }

        return sb.ToString();
    }

    /// <summary>Emits one context's application module, or <c>null</c> when it has nothing to wire.</summary>
    private (EmittedFile File, RustAppBorrows Borrows)? EmitApplicationModule(RustEmitContext emit, ContextNode ctx, string module, string layer)
    {
        var typeMapper = new RustTypeMapper(emit.Index, ctx.Name, _options);
        var body = new StringBuilder();
        var accessors = new List<RustAppAccessor>();
        var aggregates = ctx.Types.OfType<AggregateDecl>().Where(a => a.RootEntity() is not null).ToList();
        var names = AppBehaviorNames(ctx);
        var dispatches = false;
        var handles = false;
        var validates = false;
        var rollsBack = false;

        foreach (AggregateDecl agg in aggregates)
        {
            EntityDecl root = agg.RootEntity()!;
            IReadOnlyList<string> ops = agg.Repository?.Operations ?? DefaultRepositoryOps;
            var rootDispatches = EmitsEvents(root);

            // A command needs a load (getById) and a save-back (update), a factory an add (save): a behavior whose
            // repository operations are not exposed cannot be wired. Stricter than the C# gate (getById only):
            // a Rust `get` returns an owned copy and nothing tracks changes, so without `update` a command's
            // effect would be committed nowhere.
            if (ops.Contains("getById") && ops.Contains("update"))
            {
                foreach (CommandDecl cmd in root.Commands)
                {
                    accessors.AddRange(WriteAppCommand(body, emit, ctx, agg, root, cmd, names[cmd], rootDispatches, typeMapper));
                    dispatches |= rootDispatches;
                    handles = true;
                    validates = true;
                    rollsBack = _options.EmitInfrastructure;
                }
            }

            if (ops.Contains("add"))
            {
                foreach (FactoryDecl factory in root.Factories)
                {
                    accessors.AddRange(WriteAppFactory(body, emit, ctx, root, factory, names[factory], rootDispatches, typeMapper));
                    dispatches |= rootDispatches;
                    handles = true;
                    validates = true;
                    rollsBack = _options.EmitInfrastructure;
                }
            }
        }

        foreach (QueryDecl query in ctx.Types.OfType<QueryDecl>())
        {
            var accessor = WriteAppQuery(body, ctx, query, typeMapper, _options.EmitInfrastructure);
            accessors.Add(accessor);
            handles = true;
            rollsBack |= _options.EmitInfrastructure && accessor.Mutable;
        }

        foreach (ServiceDecl svc in ctx.Services.Where(s => s.UseCases.Count > 0))
        {
            accessors.Add(WriteAppService(body, ctx, svc, typeMapper));
        }

        if (accessors.Count == 0)
        {
            return null;
        }

        // The wiring owns a unit of work only when a handler borrows one (dispatching handlers always do).
        var borrows = new RustAppBorrows(accessors.Any(a => a.Mutable), dispatches);
        WriteAppWiring(body, ctx, accessors, borrows);

        var seams = new List<string>();
        if (dispatches)
        {
            seams.Add("DomainEventDispatcher");
        }

        if (handles)
        {
            seams.Add("Handler");
        }

        if (rollsBack)
        {
            seams.Add("Rollback");
        }

        if (validates)
        {
            seams.Add("Validator");
        }

        var header = new StringBuilder();
        header.Append("use crate::").Append(ModuleNameFor(ctx.Name)).Append("::*;\n");
        if (seams.Count > 0)
        {
            header.Append("use crate::").Append(layer).Append("::")
                  .Append(seams.Count == 1 ? seams[0] : "{" + string.Join(", ", seams) + "}").Append(";\n");
        }

        header.Append('\n');
        var doc = $"//! The `{ctx.Name}` application layer: request handlers, validators and their wiring.";
        var file = new EmittedFile(
            ModuleFilePath(layer + "::" + module),
            Assemble(header.ToString() + body.ToString().TrimEnd('\n') + "\n", doc));
        return (file, borrows);
    }

    /// <summary>
    /// The <c>&lt;Root&gt;&lt;Behavior&gt;</c> stem of every command/factory handler, keyed by its declaration. Two behaviors
    /// whose stems PascalCase to the same name (<c>Order.lineAdd</c> vs <c>OrderLine.add</c>) would emit duplicate
    /// structs, so the later one takes a numeric suffix, as the Python and Java emitters do. The context's own type
    /// names, the queries' handlers and the wiring struct claim first, so a request or handler never shadows them.
    /// </summary>
    private static Dictionary<object, string> AppBehaviorNames(ContextNode ctx)
    {
        var taken = ctx.AllTypeDecls().Select(t => RustNaming.ToPascalCase(t.Name)).ToHashSet(StringComparer.Ordinal);
        taken.UnionWith(ctx.Types.OfType<QueryDecl>().Select(q => RustNaming.ToPascalCase(q.Name) + "QueryHandler"));
        taken.Add(RustNaming.ToPascalCase(ctx.Name) + "Application");
        var names = new Dictionary<object, string>(ReferenceEqualityComparer.Instance);
        foreach (AggregateDecl agg in ctx.Types.OfType<AggregateDecl>().Where(a => a.RootEntity() is not null))
        {
            EntityDecl root = agg.RootEntity()!;
            IReadOnlyList<string> ops = agg.Repository?.Operations ?? DefaultRepositoryOps;
            var rootName = RustNaming.ToPascalCase(root.Name);
            if (ops.Contains("getById") && ops.Contains("update"))
            {
                foreach (CommandDecl cmd in root.Commands)
                {
                    names[cmd] = ClaimBehaviorName(taken, rootName + RustNaming.ToPascalCase(cmd.Name));
                }
            }

            if (ops.Contains("add"))
            {
                foreach (FactoryDecl factory in root.Factories)
                {
                    names[factory] = ClaimBehaviorName(taken, rootName + RustNaming.ToPascalCase(factory.Name));
                }
            }
        }

        return names;
    }

    /// <summary>Claims <paramref name="stem"/> (or <c>stem2</c>, <c>stem3</c>, …) for every struct a behavior emits.</summary>
    private static string ClaimBehaviorName(HashSet<string> taken, string stem)
    {
        string[] suffixes = ["Request", "RequestValidator", "Handler"];
        var candidate = stem;
        for (var n = 2; suffixes.Any(x => taken.Contains(candidate + x)); n++)
        {
            candidate = stem + n;
        }

        taken.UnionWith(suffixes.Select(x => candidate + x));
        return candidate;
    }

    /// <summary>
    /// Lets the infrastructure layer's <c>TransactionBehavior</c> roll back the unit of work a handler borrows
    /// (emitted only with the infrastructure layer, issue #2171).
    /// </summary>
    private static void WriteAppRollback(StringBuilder body, string handler, RustAppBorrows borrows)
    {
        var bounded = borrows.Params(true).Replace("U: UnitOfWork", "U: UnitOfWork + Rollback", StringComparison.Ordinal);
        body.Append("impl<").Append(bounded).Append("> Rollback for ").Append(handler).Append("<'_, ").Append(borrows.Params(false)).Append("> {\n");
        body.Append(Indent).Append("fn rollback(&mut self) {\n");
        body.Append(Indent).Append(Indent).Append("self.unit_of_work.rollback();\n");
        body.Append(Indent).Append("}\n}\n\n");
    }

    // ----------------------------------------------------------------------
    // Command / factory handlers
    // ----------------------------------------------------------------------

    private IEnumerable<RustAppAccessor> WriteAppCommand(
        StringBuilder body, RustEmitContext emit, ContextNode ctx, AggregateDecl agg, EntityDecl root, CommandDecl cmd, string behavior, bool dispatches,
        RustTypeMapper typeMapper)
    {
        var rootName = RustNaming.ToPascalCase(root.Name);
        var method = RustNaming.Field(cmd.Name);
        var request = behavior + "Request";
        var handler = behavior + "Handler";
        var idField = CommandIdField(cmd);
        var output = cmd.ReturnType is { } rt ? typeMapper.Map(rt) : "()";
        var repo = "self.unit_of_work." + RepositoryAccessor(rootName) + "()";

        var fields = new List<(string Field, string Type)> { (idField, RustNaming.ToPascalCase(root.IdentityName)) };
        fields.AddRange(cmd.Parameters.Select(p => (RustNaming.Field(p.Name), typeMapper.Map(p.Type))));
        WriteAppRequest(body, request, $"Request for `{rootName}::{method}`: the `{rootName}` to load, then the command's parameters.", fields);
        WriteAppValidator(body, emit, ctx.Name, request, cmd.Parameters, cmd.Body, typeMapper);

        var borrows = new RustAppBorrows(true, dispatches);
        WriteAppHandlerOpen(body, handler, request, output, "request",
            cmd.Doc ?? $"Handles `{request}` by invoking `{rootName}::{method}` and committing the unit of work.", borrows);
        var i2 = Indent + Indent;
        body.Append(i2).Append("let mut aggregate = ").Append(repo).Append(".get(&request.").Append(idField).Append(")\n");
        body.Append(i2).Append(Indent).Append(".ok_or_else(|| ").Append(NotFound(rootName, "request." + idField)).Append(")?;\n");
        var args = string.Join(", ", cmd.Parameters.Select(p => "request." + RustNaming.Field(p.Name)));
        body.Append(i2).Append(cmd.ReturnType is null ? "" : "let result = ").Append("aggregate.").Append(method)
            .Append('(').Append(args).Append(")?;\n");
        WriteDrainEvents(body, root, dispatches);

        // The Rust repository is explicit (no change tracking), so the handler saves the aggregate back; a
        // versioned root's update checks the version it was loaded at.
        body.Append(i2).Append(repo).Append(".update(aggregate)").Append(agg.IsVersioned ? "?" : "").Append(";\n");

        WriteCommitAndDispatch(body, dispatches, cmd.ReturnType is null ? "()" : "result");
        if (_options.EmitInfrastructure)
        {
            WriteAppRollback(body, handler, borrows);
        }

        return Accessors(behavior, handler, request, borrows);
    }

    private IEnumerable<RustAppAccessor> WriteAppFactory(
        StringBuilder body, RustEmitContext emit, ContextNode ctx, EntityDecl root, FactoryDecl factory, string behavior, bool dispatches,
        RustTypeMapper typeMapper)
    {
        var rootName = RustNaming.ToPascalCase(root.Name);
        var method = RustNaming.Field(factory.Name);
        var request = behavior + "Request";
        var handler = behavior + "Handler";
        var fields = factory.Parameters.Select(p => (RustNaming.Field(p.Name), typeMapper.Map(p.Type))).ToList();
        WriteAppRequest(body, request, $"Request for `{rootName}::{method}`: the factory's parameters.", fields);
        WriteAppValidator(body, emit, ctx.Name, request, factory.Parameters, factory.Body, typeMapper);

        var borrows = new RustAppBorrows(true, dispatches);
        WriteAppHandlerOpen(body, handler, request, RustNaming.ToPascalCase(root.IdentityName), fields.Count > 0 ? "request" : "_request",
            factory.Doc ?? $"Handles `{request}` by creating a `{rootName}` through `{rootName}::{method}` and committing the unit of work; yields its identity.",
            borrows);
        var i2 = Indent + Indent;
        var args = string.Join(", ", factory.Parameters.Select(p => "request." + RustNaming.Field(p.Name)));
        body.Append(i2).Append(dispatches ? "let mut aggregate = " : "let aggregate = ").Append(rootName).Append("::").Append(method)
            .Append('(').Append(args).Append(")?;\n");
        body.Append(i2).Append("let id = aggregate.id().clone();\n");
        WriteDrainEvents(body, root, dispatches);
        body.Append(i2).Append("self.unit_of_work.").Append(RepositoryAccessor(rootName)).Append("().save(aggregate);\n");
        WriteCommitAndDispatch(body, dispatches, "id");
        if (_options.EmitInfrastructure)
        {
            WriteAppRollback(body, handler, borrows);
        }

        return Accessors(behavior, handler, request, borrows);
    }

    /// <summary>The <c>UnitOfWork</c> accessor of a root's repository (see <see cref="EmitUnitOfWork"/>).</summary>
    private static string RepositoryAccessor(string rootName) => RustNaming.ToSnakeCase(rootName) + "_repository";

    private static string NotFound(string rootName, string id) =>
        $"DomainError::NotFound {{ type_name: \"{rootName}\", id: format!(\"{{:?}}\", {id}) }}";

    private static IEnumerable<RustAppAccessor> Accessors(string behavior, string handler, string request, RustAppBorrows borrows)
    {
        var method = RustNaming.Field(behavior);
        yield return HandlerAccessor(method, handler, borrows, $"The handler for `{request}`.");
        yield return new RustAppAccessor(method + "_validator", request + "Validator", request + "Validator", false,
            $"The validator for `{request}`.");
    }

    private static RustAppAccessor HandlerAccessor(string method, string handler, RustAppBorrows borrows, string doc)
    {
        if (!borrows.Any)
        {
            return new RustAppAccessor(method, handler, handler, false, doc);
        }

        var args = new List<string>();
        if (borrows.UnitOfWork)
        {
            args.Add("&mut self.unit_of_work");
        }

        if (borrows.Dispatcher)
        {
            args.Add("&mut self.dispatcher");
        }

        return new RustAppAccessor(method, $"{handler}<'_, {borrows.Params(false)}>", $"{handler}::new({string.Join(", ", args)})", true, doc);
    }

    /// <summary>
    /// The request's identity field: <c>id</c>, or a non-colliding name when a command parameter is itself named
    /// <c>id</c> (the Rust mirror of C#'s <c>CSharpNaming.CommandIdProperty</c>, #1748).
    /// </summary>
    private static string CommandIdField(CommandDecl cmd)
    {
        var taken = cmd.Parameters.Select(p => RustNaming.Field(p.Name)).ToHashSet(StringComparer.Ordinal);
        var field = "id";
        while (taken.Contains(field))
        {
            field = "aggregate_" + field;
        }

        return field;
    }

    private static void WriteAppRequest(StringBuilder body, string request, string doc, IReadOnlyList<(string Field, string Type)> fields)
    {
        WriteDoc(body, doc, string.Empty);
        body.Append("#[derive(Debug, Clone, PartialEq)]\n");
        body.Append("pub struct ").Append(request).Append(" {\n");
        foreach (var (field, type) in fields)
        {
            body.Append(Indent).Append("pub ").Append(field).Append(": ").Append(type).Append(",\n");
        }

        body.Append("}\n\n");
    }

    /// <summary>
    /// The request's validator: the behavior's <c>requires</c> clauses that read only its (non-optional)
    /// parameters, as a <c>Validator</c> returning the broken rules' messages. A value-object parameter's own
    /// invariants are not repeated — its smart constructor already enforced them, so a request cannot carry a
    /// broken one. A rule the translator cannot render is skipped; the aggregate's own guards remain the backstop.
    /// </summary>
    private void WriteAppValidator(
        StringBuilder body, RustEmitContext emit, string context, string request, IReadOnlyList<Param> parameters,
        IReadOnlyList<CommandStmt> stmts, RustTypeMapper typeMapper)
    {
        var paramNames = parameters.Where(p => !p.Type.IsOptional).Select(p => p.Name).ToHashSet(StringComparer.Ordinal);
        var translator = new RustExpressionTranslator(
            emit.Index, parameters.Select(p => new Member(p.Name, p.Type, null)).ToList(), emit.EnumMemberToType, emit.EnumVariants,
            typeMapper, context, memberReceiver: "request");
        var rules = new List<(string Failure, string Message)>();
        foreach (RequiresClause req in stmts.OfType<RequiresClause>())
        {
            var free = MemberAnalysis.ReferencedIdentifiers(req.Condition).ToHashSet(StringComparer.Ordinal);
            if (free.Count > 0 && free.All(paramNames.Contains) && TryFailure(req.Condition, translator) is { } failure)
            {
                rules.Add((failure, req.Message ?? "precondition failed"));
            }
        }

        var validator = request + "Validator";
        WriteDoc(body, $"Validates `{request}` with the `requires` rules that read only the request.", string.Empty);
        body.Append("#[derive(Debug, Clone, Copy, Default)]\n");
        body.Append("pub struct ").Append(validator).Append(";\n\n");
        body.Append("impl Validator<").Append(request).Append("> for ").Append(validator).Append(" {\n");
        body.Append(Indent).Append("fn validate(&self, ").Append(rules.Count == 0 ? "_request" : "request").Append(": &")
            .Append(request).Append(") -> Vec<String> {\n");
        var i2 = Indent + Indent;
        if (rules.Count == 0)
        {
            body.Append(i2).Append("Vec::new()\n");
        }
        else
        {
            body.Append(i2).Append("let mut errors = Vec::new();\n");
            foreach (var (failure, message) in rules)
            {
                body.Append(i2).Append("if ").Append(failure).Append(" {\n");
                body.Append(i2).Append(Indent).Append("errors.push(String::from(").Append(RuleLiteral(message)).Append("));\n");
                body.Append(i2).Append("}\n");
            }

            body.Append(i2).Append("errors\n");
        }

        body.Append(Indent).Append("}\n}\n\n");
    }

    /// <summary>The violation test of a rule read through the request's fields, or <c>null</c> when it cannot be rendered.</summary>
    private static string? TryFailure(Expr condition, RustExpressionTranslator translator)
    {
        const RustExpressionTranslator.NameMode mode = RustExpressionTranslator.NameMode.Property;
        try
        {
            return condition is GuardExpr guard
                ? translator.Translate(guard.Condition, mode) + " && " + Negate(translator.Translate(guard.Body, mode))
                : Negate(translator.Translate(condition, mode));
        }
        catch (NotSupportedException)
        {
            return null;
        }
    }

    /// <summary>
    /// Opens a handler: its struct (borrowing the unit of work and/or the dispatcher for one request), its
    /// <c>new</c>, and the <c>Handler</c> impl up to the start of <c>handle</c>'s body. A handler that borrows
    /// nothing is a unit struct.
    /// </summary>
    private static void WriteAppHandlerOpen(
        StringBuilder body, string handler, string request, string output, string requestParam, string doc, RustAppBorrows borrows)
    {
        WriteDoc(body, doc, string.Empty);
        if (!borrows.Any)
        {
            body.Append("#[derive(Debug, Clone, Copy, Default)]\n");
            body.Append("pub struct ").Append(handler).Append(";\n\n");
            body.Append("impl Handler<").Append(request).Append("> for ").Append(handler).Append(" {\n");
        }
        else
        {
            body.Append("pub struct ").Append(handler).Append("<'a, ").Append(borrows.Params(false)).Append("> {\n");
            if (borrows.UnitOfWork)
            {
                body.Append(Indent).Append("unit_of_work: &'a mut U,\n");
            }

            if (borrows.Dispatcher)
            {
                body.Append(Indent).Append("dispatcher: &'a mut D,\n");
            }

            body.Append("}\n\n");
            body.Append("impl<'a, ").Append(borrows.Params(true)).Append("> ").Append(handler).Append("<'a, ")
                .Append(borrows.Params(false)).Append("> {\n");
            body.Append(Indent).Append("/// Lends the handler what it needs for one request.\n");
            var parameters = new List<string>();
            var fields = new List<string>();
            if (borrows.UnitOfWork)
            {
                parameters.Add("unit_of_work: &'a mut U");
                fields.Add("unit_of_work");
            }

            if (borrows.Dispatcher)
            {
                parameters.Add("dispatcher: &'a mut D");
                fields.Add("dispatcher");
            }

            body.Append(Indent).Append("pub fn new(").Append(string.Join(", ", parameters)).Append(") -> Self {\n");
            body.Append(Indent).Append(Indent).Append("Self { ").Append(string.Join(", ", fields)).Append(" }\n");
            body.Append(Indent).Append("}\n}\n\n");
            body.Append("impl<").Append(borrows.Params(true)).Append("> Handler<").Append(request).Append("> for ").Append(handler)
                .Append("<'_, ").Append(borrows.Params(false)).Append("> {\n");
        }

        body.Append(Indent).Append("type Output = ").Append(output).Append(";\n");
        body.Append(Indent).Append("type Error = DomainError;\n\n");
        body.Append(Indent).Append("async fn handle(&mut self, ").Append(requestParam).Append(": ").Append(request)
            .Append(") -> Result<").Append(output).Append(", DomainError> {\n");
    }

    /// <summary>Takes the aggregate's recorded domain events before it is moved into its repository.</summary>
    private static void WriteDrainEvents(StringBuilder body, EntityDecl root, bool dispatches)
    {
        if (dispatches)
        {
            body.Append(Indent).Append(Indent).Append("let events = aggregate.drain_").Append(SyntheticEventsFieldName(root)).Append("();\n");
        }
    }

    /// <summary>
    /// Commits, then (once the commit succeeded) hands each recorded domain event to the dispatcher in recording
    /// order, and closes the handler. A failed commit returns before any event is dispatched. Integration events
    /// stay on the aggregate the repository saved: relaying them is the outbox's job.
    /// </summary>
    private static void WriteCommitAndDispatch(StringBuilder body, bool dispatches, string returned)
    {
        var i2 = Indent + Indent;
        body.Append(i2).Append("self.unit_of_work.commit()?;\n");
        if (dispatches)
        {
            body.Append(i2).Append("for event in &events {\n");
            body.Append(i2).Append(Indent).Append("self.dispatcher.dispatch(event);\n");
            body.Append(i2).Append("}\n");
        }

        body.Append(i2).Append("Ok(").Append(returned).Append(")\n");
        body.Append(Indent).Append("}\n}\n\n");
    }

    // ----------------------------------------------------------------------
    // Query handlers + service implementations
    // ----------------------------------------------------------------------

    /// <summary>
    /// A concrete handler for a query. A single-result query keyed by its read model's source-root identity loads
    /// through the repository and projects with the read model's <c>from_&lt;root&gt;</c>; any other shape is a
    /// store-specific query the model does not express, so the handler fails with <c>DomainError::Unimplemented</c>
    /// until implemented (the C# emitter's convention).
    /// </summary>
    private static RustAppAccessor WriteAppQuery(StringBuilder body, ContextNode ctx, QueryDecl query, RustTypeMapper typeMapper, bool rollback)
    {
        var name = RustNaming.ToPascalCase(query.Name);
        var handler = name + "QueryHandler";
        var output = typeMapper.Map(query.ResultType);
        var byId = ResolveByIdentityQuery(query, ctx);
        var borrows = new RustAppBorrows(byId is not null, false);
        WriteAppHandlerOpen(body, handler, name, output, byId is null ? "_query" : "query", query.Doc ?? $"Handles the `{name}` query.", borrows);
        var i2 = Indent + Indent;
        if (byId is { } q)
        {
            body.Append(i2).Append("let found = self.unit_of_work.").Append(RepositoryAccessor(q.Root)).Append("().get(&query.")
                .Append(q.Criterion).Append(").map(|aggregate| ").Append(q.ReadModel).Append("::from_")
                .Append(RustNaming.ToSnakeCase(q.Source)).Append("(&aggregate));\n");

            // An optional result reports the miss as `None`; otherwise it is `DomainError::NotFound`.
            body.Append(i2).Append(query.ResultType.IsOptional
                ? "Ok(found)\n"
                : "found.ok_or_else(|| " + NotFound(q.Root, "query." + q.Criterion) + ")\n");
        }
        else
        {
            body.Append(i2).Append("Err(DomainError::Unimplemented { operation: \"").Append(name).Append("\" })\n");
        }

        body.Append(Indent).Append("}\n}\n\n");
        if (rollback && borrows.UnitOfWork)
        {
            WriteAppRollback(body, handler, borrows);
        }

        return HandlerAccessor(RustNaming.Field(query.Name), handler, borrows, $"The handler for the `{name}` query.");
    }

    /// <summary>
    /// The by-identity load of a query, or <c>null</c>: a single result over a read model whose source is an
    /// aggregate root (exposing getById), with a non-optional criterion typed as that root's identity.
    /// </summary>
    private static (string Root, string Source, string Criterion, string ReadModel)? ResolveByIdentityQuery(QueryDecl query, ContextNode ctx)
    {
        if (query.ResultType.Name == ModelIndex.ListTypeName
            || ctx.AllTypeDecls().OfType<ReadModelDecl>().FirstOrDefault(r => r.Name == query.ResultType.Name) is not { } readModel)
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
        return id is null
            ? null
            : (RustNaming.ToPascalCase(root.Name), readModel.SourceType, RustNaming.Field(id.Name), RustNaming.ToPascalCase(readModel.Name));
    }

    /// <summary>
    /// The use-case trait's implementation: Koine binds no use case to a behavior, so each one fails with
    /// <c>DomainError::Unimplemented</c> until wired; the generated handlers are the real entry points.
    /// </summary>
    private static RustAppAccessor WriteAppService(StringBuilder body, ContextNode ctx, ServiceDecl svc, RustTypeMapper typeMapper)
    {
        var name = RustNaming.ToPascalCase(svc.Name);
        // The use-case trait's name, as EmitServices declares it.
        var useCaseTrait = name + (svc.Operations.Count > 0 ? "UseCases" : string.Empty);
        // `<Service>Application`, unless that is the context's own wiring struct (a service named after its context).
        var impl = name == RustNaming.ToPascalCase(ctx.Name) ? name + "ApplicationService" : name + "Application";

        WriteDoc(body, $"Application-service implementation of `{useCaseTrait}`. Koine does not bind use cases to aggregate behaviors, "
            + "so each one fails until wired; the generated command and factory handlers are the real entry points.", string.Empty);
        body.Append("#[derive(Debug, Clone, Copy, Default)]\n");
        body.Append("pub struct ").Append(impl).Append(";\n\n");
        body.Append("impl ").Append(useCaseTrait).Append(" for ").Append(impl).Append(" {\n");
        var first = true;
        foreach (UseCaseDecl uc in svc.UseCases)
        {
            if (!first)
            {
                body.Append('\n');
            }

            first = false;
            var method = RustNaming.Field(uc.Name);
            var parameters = string.Concat(uc.Parameters.Select(p => ", _: " + typeMapper.Map(p.Type)));
            var ok = uc.ReturnType is null ? "()" : typeMapper.Map(uc.ReturnType);
            body.Append(Indent).Append("async fn ").Append(method).Append("(&self").Append(parameters).Append(") -> Result<")
                .Append(ok).Append(", DomainError> {\n");
            body.Append(Indent).Append(Indent).Append("Err(DomainError::Unimplemented { operation: \"").Append(useCaseTrait).Append("::")
                .Append(method).Append("\" })\n");
            body.Append(Indent).Append("}\n");
        }

        body.Append("}\n\n");
        return new RustAppAccessor(RustNaming.Field(svc.Name), impl, impl, false, $"The `{useCaseTrait}` implementation.");
    }

    // ----------------------------------------------------------------------
    // Wiring
    // ----------------------------------------------------------------------

    /// <summary>
    /// The context's <c>&lt;Context&gt;Application</c> struct, the idiomatic analogue of C#'s
    /// <c>Add&lt;Context&gt;Application</c>: it owns the unit of work and the dispatcher, and each accessor lends
    /// them to a fresh handler (so one request at a time holds them, as the borrow checker wants).
    /// </summary>
    private static void WriteAppWiring(StringBuilder body, ContextNode ctx, IReadOnlyList<RustAppAccessor> accessors, RustAppBorrows borrows)
    {
        var shape = RustNaming.ToPascalCase(ctx.Name) + "Application";
        var doc = $"The assembled `{ctx.Name}` application layer (the analogue of C#'s `Add{shape}`): one handler per command, "
            + "factory and query, the request validators, and the application services.";
        if (borrows.Dispatcher)
        {
            doc += " Supply your own dispatcher (any `FnMut(&DomainEvent)` closure): Koine emits the contract but no implementation.";
        }

        WriteDoc(body, doc, string.Empty);
        if (!borrows.Any)
        {
            body.Append("#[derive(Debug, Clone, Copy, Default)]\n");
            body.Append("pub struct ").Append(shape).Append(";\n\n");
            body.Append("impl ").Append(shape).Append(" {\n");
            body.Append(Indent).Append("/// Wires the `").Append(ctx.Name).Append("` application layer.\n");
            body.Append(Indent).Append("pub fn new() -> Self {\n");
            body.Append(Indent).Append(Indent).Append("Self\n");
            body.Append(Indent).Append("}\n");
        }
        else
        {
            body.Append("pub struct ").Append(shape).Append('<').Append(borrows.Params(false)).Append("> {\n");
            var parameters = new List<string>();
            var fields = new List<string>();
            if (borrows.UnitOfWork)
            {
                body.Append(Indent).Append("/// The unit of work every handler commits through.\n");
                body.Append(Indent).Append("pub unit_of_work: U,\n");
                parameters.Add("unit_of_work: U");
                fields.Add("unit_of_work");
            }

            if (borrows.Dispatcher)
            {
                body.Append(Indent).Append("/// Receives each domain event once its unit of work has committed.\n");
                body.Append(Indent).Append("pub dispatcher: D,\n");
                parameters.Add("dispatcher: D");
                fields.Add("dispatcher");
            }

            body.Append("}\n\n");
            body.Append("impl<").Append(borrows.Params(true)).Append("> ").Append(shape).Append('<').Append(borrows.Params(false)).Append("> {\n");
            body.Append(Indent).Append("/// Wires the `").Append(ctx.Name).Append("` application layer.\n");
            body.Append(Indent).Append("pub fn new(").Append(string.Join(", ", parameters)).Append(") -> Self {\n");
            body.Append(Indent).Append(Indent).Append("Self { ").Append(string.Join(", ", fields)).Append(" }\n");
            body.Append(Indent).Append("}\n");
        }

        // Commands, factories, queries and services share the accessor namespace (`Order.placeLine` vs a query
        // `orderPlaceLine`): a later accessor that lands on a taken name takes a numeric suffix.
        var methods = new HashSet<string>(StringComparer.Ordinal) { "new" };
        foreach (var accessor in accessors)
        {
            var method = accessor.Method;
            for (var n = 2; !methods.Add(method); n++)
            {
                method = accessor.Method + n;
            }

            body.Append('\n');
            body.Append(Indent).Append("/// ").Append(accessor.Doc).Append('\n');
            body.Append(Indent).Append("pub fn ").Append(method).Append(accessor.Mutable ? "(&mut self)" : "(&self)")
                .Append(" -> ").Append(accessor.Type).Append(" {\n");
            body.Append(Indent).Append(Indent).Append(accessor.Construct).Append('\n');
            body.Append(Indent).Append("}\n");
        }

        body.Append("}\n");
    }
}
