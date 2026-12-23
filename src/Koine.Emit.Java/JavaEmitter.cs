using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The Java backend (issue #858). Turns a validated <see cref="KoineModel"/> into an idiomatic,
/// dependency-free Java 17 source tree that preserves Koine's domain semantics: value objects and
/// events as <c>record</c>s with validating compact constructors, smart enums as Java <c>enum</c>s,
/// entities/aggregates as classes with identity equality and invariant-guarded behaviors, repositories
/// as <c>interface</c>s, and a shared <c>koine.runtime</c> package carrying <see cref="JavaRuntime"/>'s
/// <c>DomainException</c>.
/// <para>
/// Modeled on the Rust/Python backends — split-by-concern partial classes — but laid out the Java way:
/// one package per bounded context (<c>&lt;base&gt;.&lt;context&gt;</c>) and, the one genuinely
/// Java-specific structural rule, <b>one public top-level type per <c>.java</c> file</b>. Every
/// Java-specific decision lives in this folder; the <see cref="Ast"/> model stays target-agnostic.
/// </para>
/// </summary>
public sealed partial class JavaEmitter : IEmitter
{
    private readonly JavaEmitterOptions _options;

    /// <summary>
    /// Per emit: each context's top-level <c>module</c> package segments, so a layer sub-package never lands on
    /// a module's (<see cref="PackageForLayer"/>). Reset at the start of every <see cref="Emit(KoineModel, SemanticModel)"/>.
    /// </summary>
    /// <remarks>
    /// Thread-static, not an instance field: <see cref="Emit(KoineModel, SemanticModel)"/> is synchronous, so the state
    /// is per call per thread and a shared emitter instance stays safe under concurrent emits (#2280).
    /// </remarks>
    [ThreadStatic]
    private static Dictionary<string, HashSet<string>>? _moduleHeads;

    /// <summary>Creates a <see cref="JavaEmitter"/> with default options (<see cref="JavaEmitterOptions.Empty"/>).</summary>
    public JavaEmitter() : this(JavaEmitterOptions.Empty) { }

    /// <summary>Creates a <see cref="JavaEmitter"/> with the supplied options.</summary>
    internal JavaEmitter(JavaEmitterOptions options)
    {
        _options = options;
    }

    public string TargetName => "java";

    /// <summary>
    /// Encodes every Java option that changes emitted bytes (the base package, the sorted package remap
    /// pairs, and the selected layers) so toggling any of them busts
    /// <see cref="Services.KoineCompiler"/>'s emit cache. Without this override the default
    /// (type-name-only) discriminator would let two emits of the same source under different
    /// <see cref="JavaEmitterOptions"/> collide — including a domain-only emit shadowing an
    /// <c>--layers infrastructure</c> one.
    /// </summary>
    public string CacheDiscriminator
    {
        get
        {
            var map = string.Join(
                ",",
                _options.PackageMap
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => kv.Key + "=" + kv.Value));
            var layers = _options.Layers is null
                ? ""
                : string.Join(",", _options.Layers.Select(l => l.ToString()).OrderBy(s => s, StringComparer.Ordinal));
            return string.Join(
                "|",
                GetType().FullName,
                "base=" + _options.BasePackage,
                "layers=" + layers,
                "layerFirst=" + _options.LayerFirst,
                "archTest=" + _options.EmitArchTest,
                "refOnly=" + _options.ReferenceOnly,
                "sourceMaps=" + _options.EmitSourceMaps,
                "regexMs=" + _options.RegexMatchTimeoutMs,
                "packages=" + map);
        }
    }

    public IReadOnlyList<EmittedFile> Emit(KoineModel model) => Emit(model, null);

    public IReadOnlyList<EmittedFile> Emit(KoineModel model, SemanticModel? semantic)
    {
        ModelIndex index = (semantic ?? new SemanticModel(model)).Index;
        _moduleHeads = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (ContextNode ctx in model.Contexts)
        {
            if (!_moduleHeads.TryGetValue(ctx.Name, out var heads))
            {
                _moduleHeads[ctx.Name] = heads = new HashSet<string>(StringComparer.Ordinal);
            }

            // Only modules that own a sub-package (ModuleSuffix: not events or shared-kernel types) can collide.
            heads.UnionWith(ctx.Types
                .Select(t => JavaTypeMapper.ModuleSuffix(index, ctx.Name, t.Name))
                .Where(suffix => suffix.Length > 0)
                .Select(suffix => suffix[1..].Split('.')[0]));
        }

        var emit = new JavaEmitContext(
            index,
            // Demand-driven operator emission (R9), shared with the C#/Rust/Python/TS emitters so the
            // targets stay semantically aligned: a value object only gets a `plus`/`minus` where the model
            // sums or adds/subtracts it, or a `times`/`dividedBy` where it is scaled by a scalar. Java
            // reference types carry no operators, so these lower to method calls (JavaExpressionTranslator).
            // One unified pass (#1126) exposes every per-VO signal off a single analyzer entry.
            OperatorNeedsAnalyzer.BuildValueObjectOperatorNeeds(model, index));

        var files = new List<EmittedFile>
        {
            new(JavaRuntime.DomainExceptionFileName, JavaRuntime.DomainExceptionSource + "\n"),
            // The shared Range<T> interval type — always emitted (like DomainException), so a
            // `Range<T>`-typed component always resolves.
            new(JavaRuntime.RangeFileName, JavaRuntime.RangeSource + "\n"),
        };

        // The generic QueryHandler<Q, R> seam each emitted `<Query>Handler` specializes — gated on the
        // model actually declaring a query, so a query-free model's output stays byte-identical to
        // Phase 1's (unlike DomainException/Range, which any field type can demand).
        if (HasQueries(model))
        {
            files.Add(new EmittedFile(JavaRuntime.QueryHandlerFileName, JavaRuntime.QueryHandlerSource + "\n"));
        }

        // The AggregateRoot<ID> marker each aggregate's root entity implements — gated on the model
        // declaring an aggregate, so an aggregate-free model's output stays byte-identical.
        if (model.Contexts.SelectMany(c => c.AllTypeDecls()).OfType<AggregateDecl>().Any())
        {
            files.Add(new EmittedFile(JavaRuntime.AggregateRootFileName, JavaRuntime.AggregateRootSource + "\n"));
        }

        // The optimistic-concurrency exception a versioned aggregate's repository throws on a stale
        // write — gated on the model declaring a `versioned` aggregate.
        if (model.Contexts.SelectMany(c => c.AllTypeDecls()).OfType<AggregateDecl>().Any(a => a.IsVersioned))
        {
            files.Add(new EmittedFile(
                JavaRuntime.ConcurrencyConflictExceptionFileName, JavaRuntime.ConcurrencyConflictExceptionSource + "\n"));
        }

        // The IntegrationEvent marker every `integration event` record implements, gated on the model
        // declaring one.
        if (model.Contexts.SelectMany(c => c.AllTypeDecls()).OfType<IntegrationEventDecl>().Any())
        {
            files.Add(new EmittedFile(JavaRuntime.IntegrationEventFileName, JavaRuntime.IntegrationEventSource + "\n"));
        }

        // Phase 1 tactical core — value objects, generated IDs, smart enums, entities, aggregates,
        // events, and repositories — is emitted one public type per file by the split partials
        // (JavaEmitter.ValueObjects.cs, .Enums.cs, .Entities.cs, .Aggregates.cs, .Events.cs),
        // dispatched from EmitType. After a context's declarations, EmitContextExtras adds the pieces
        // that are context-wide rather than a single declaration: the DomainEvent sealed interface over
        // its events, and a branded record for every identity it references but does not locally own.
        foreach (ContextNode ctx in model.Contexts)
        {
            foreach (TypeDecl type in ctx.Types)
            {
                // A shared-kernel value object / enum (R14.2) is emitted once, by its owning context, into
                // the dedicated `<base>.<a>__<b>.kernel` package; the other partner's declaration is skipped
                // (its references qualify to the kernel package through JavaTypeMapper).
                if (emit.Index.IsSharedKernelType(type.Name) && type is ValueObjectDecl or EnumDecl)
                {
                    if (emit.Index.KernelOwnerOfType(type.Name) == ctx.Name)
                    {
                        var start = files.Count;
                        EmitType(emit, files, ctx.Name, type);
                        RelocateToKernel(files, start, ctx.Name, emit.Index.KernelNamespaceOfType(type.Name)!);
                    }

                    continue;
                }

                // A `module` declaration (#2189) lands in its `<context>.<module>` sub-package.
                var moduleStart = files.Count;
                EmitType(emit, files, ctx.Name, type);
                if (JavaTypeMapper.ModuleSuffix(emit.Index, ctx.Name, type.Name) is { Length: > 0 } suffix)
                {
                    RelocateToModule(files, moduleStart, ctx.Name, suffix, emit.EventFiles);
                }
            }

            // A `service` lives on ContextNode.Services (not in Types), so iterate it separately: each
            // emits ONE interface carrying its pure domain operations and its application use cases
            // (Phase 2, JavaEmitter.Cqrs.cs).
            foreach (ServiceDecl svc in ctx.Services)
            {
                if (EmitService(emit, ctx.Name, svc) is { } service)
                {
                    files.Add(service);
                }
            }

            // Policies (R10.3) also live outside `Types`, on ContextNode.Policies: each emits a reactor
            // interface seam (JavaEmitter.Policies.cs) the consumer wires.
            foreach (PolicyDecl policy in ctx.Policies)
            {
                files.Add(EmitPolicy(emit, ctx.Name, policy));
            }

            // Integration-event subscriptions (R14.3) live on ContextNode.Subscribes: each emits a
            // `Handle<Event>` delivery seam into THIS (the subscribing) context — JavaEmitter.Integration.cs.
            foreach (SubscribeDecl sub in ctx.Subscribes)
            {
                files.Add(EmitIntegrationEventHandler(emit, ctx.Name, sub));
            }

            // Specifications (R10.1): a context's `spec` declarations (plus specs nested inside aggregates)
            // gather into one `<Context>Specifications` final class of static predicates.
            var contextSpecs = ctx.Specs.Concat(ctx.Types.OfType<AggregateDecl>().SelectMany(a => a.Specs)).ToList();
            if (contextSpecs.Count > 0)
            {
                files.Add(EmitSpecifications(emit, ctx.Name, contextSpecs));
            }

            EmitContextExtras(emit, files, ctx);

            // The domain-level unit-of-work contract (A01): one interface per context that declares an
            // aggregate root, which the opt-in Infrastructure layer's concrete `UnitOfWork` implements.
            var rootAggregates = ctx.Types.OfType<AggregateDecl>().Where(a => a.RootEntity() is not null).ToList();
            if (rootAggregates.Count > 0)
            {
                files.Add(EmitUnitOfWorkContract(ctx.Name, rootAggregates, ctx.Publishes.Count > 0));
            }
        }

        // Anti-corruption-layer translator seams (R14.2): one interface per ACL relation carrying a
        // mapping block, emitted into the DOWNSTREAM context (JavaEmitter.Acl.cs). Model-wide rather
        // than per-context, since the relations live on the context map.
        EmitAclTranslators(emit, model, files);

        // The opt-in Infrastructure layer (issue #241): concrete in-memory repositories and the
        // transactional outbox. Off by default, so the domain output above is byte-identical without it.
        if (_options.EmitsInfrastructure)
        {
            EmitInfrastructure(emit, model, files);
        }

        // The opt-in Application layer (issue #2188): handlers, validators and per-context wiring over the
        // domain's unit-of-work contract. Off by default, so the domain output above is byte-identical.
        if (_options.EmitsApplication)
        {
            EmitApplication(emit, model, files);
        }

        // The opt-in API (#2191) and realtime (#2192) layers, over the application layer they imply.
        if (_options.EmitsApi)
        {
            EmitApi(emit, model, files);
        }

        if (_options.EmitsRealtime)
        {
            EmitRealtime(emit, model, files);
        }

        // The regex helper every `matches` guard calls — gated on an emitted file actually using it, so a
        // model with no `matches` stays byte-identical.
        if (files.Any(f => f.Contents.Contains(JavaRuntime.RegexReference, StringComparison.Ordinal)))
        {
            files.Add(new EmittedFile(
                JavaRuntime.KoineRegexFileName,
                JavaRuntime.KoineRegexSource.Replace(
                    "@TIMEOUT_MS@", _options.RegexMatchTimeoutMs.ToString(System.Globalization.CultureInfo.InvariantCulture)) + "\n"));
        }

        ImportModulePackages(model, emit.Index, files);
        ImportClashingDomainTypes(files);

        // Reference-only (#2194): stub every body FIRST, since the stub changes line numbers, then map them.
        if (_options.ReferenceOnly)
        {
            StubAllBodies(files);
        }

        if (_options.EmitSourceMaps && emit.SourceMaps.Count > 0)
        {
            AttachSourceMaps(files, emit.SourceMaps);
        }

        // The opt-in layer-boundary test (#2193): layer-first layout + arch test only.
        if (_options.LayerFirst && _options.EmitArchTest && EmitArchTest(model, files) is { } archTest)
        {
            files.Add(archTest);
        }

        return files;
    }

    /// <summary>
    /// Dispatches one top-level declaration to its construct emitter, appending one <see cref="EmittedFile"/>
    /// per public Java type (the one-public-type-per-file rule). Mirrors the Rust backend's
    /// <c>EmitType</c> switch, but each case adds a whole file rather than appending to a shared module
    /// buffer. Value objects, enums, entities (with aggregate recursion + generated IDs), aggregates,
    /// and events/integration events are wired; the Phase-2 application/CQRS kinds (read models, queries)
    /// fall through the <c>default</c>. A repository lives on its aggregate, so it is emitted by
    /// <c>EmitAggregate</c>, not dispatched here.
    /// </summary>
    private void EmitType(JavaEmitContext emit, List<EmittedFile> files, string context, TypeDecl type)
    {
        var firstNew = files.Count;
        EmitTypeCore(emit, files, context, type);
        if (_options.EmitSourceMaps && !type.Span.IsNone)
        {
            for (var i = firstNew; i < files.Count; i++)
            {
                // An aggregate recurses into EmitType for its members: the innermost span wins.
                if (!emit.SourceMaps.Any(m => m.Index == i))
                {
                    emit.SourceMaps.Add((i, type.Span, context));
                }
            }
        }
    }

    private void EmitTypeCore(JavaEmitContext emit, List<EmittedFile> files, string context, TypeDecl type)
    {
        switch (type)
        {
            case ValueObjectDecl vo:
                files.Add(EmitValueObject(emit, context, vo));
                break;
            case EnumDecl e:
                files.Add(EmitEnum(emit, context, e));
                break;
            case EntityDecl entity:
                EmitEntity(emit, files, context, entity);
                break;
            case AggregateDecl agg:
                EmitAggregate(emit, files, context, agg);
                break;
            case EventDecl ev:
                emit.EventFiles.Add(files.Count);
                files.Add(EmitEvent(emit, context, ev.Name, ev.Doc, ev.Deprecated, ev.Members, "DomainEvent"));
                break;
            case IntegrationEventDecl iev:
                emit.EventFiles.Add(files.Count);
                files.Add(EmitEvent(emit, context, iev.Name, iev.Doc, iev.Deprecated, iev.Members, JavaRuntime.Package + ".IntegrationEvent"));
                break;
            // The Phase-2 application/CQRS layer (JavaEmitter.Cqrs.cs): a read model emits a record + its
            // static projection; a query emits its criteria record AND a named `<Q>Handler` seam (two
            // public types, so two files under Java's one-public-type-per-file rule).
            case ReadModelDecl rm:
                files.Add(EmitReadModel(emit, context, rm));
                break;
            case QueryDecl q:
                files.Add(EmitQuery(emit, context, q));
                files.Add(EmitQueryHandler(emit, context, q));
                break;
            default:
                break;
        }
    }
}
