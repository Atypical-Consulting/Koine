using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The Kotlin backend (issue #1066). Turns a validated <see cref="KoineModel"/> into an idiomatic,
/// dependency-free Kotlin 2.x/JVM source tree that preserves Koine's domain semantics: value objects as
/// <c>data class</c>es with <c>init</c>-block invariants, generated IDs as <c>@JvmInline value class</c>es,
/// smart enums as Kotlin <c>enum class</c>es, entities/aggregates as classes with identity equality and
/// invariant-guarded behaviors, events/commands as <c>data class</c>es under a per-context
/// <c>sealed interface DomainEvent</c>, repositories as <c>interface</c>s, and a shared
/// <c>koine.runtime</c> package carrying <see cref="KotlinRuntime"/>'s <c>DomainException</c>.
/// <para>
/// Modeled on the Rust/Java backends — split-by-concern partial classes — and laid out the JVM way like
/// its sibling <see cref="JavaEmitter"/>: one package per bounded context
/// (<c>&lt;base&gt;.&lt;context&gt;</c>) and one top-level type per <c>.kt</c> file (not a language rule
/// as in Java, but it keeps snapshots granular and diffs reviewable; a <c>sealed</c> hierarchy stays
/// within one package as Kotlin requires). Every Kotlin-specific decision lives in this folder; the
/// <see cref="Ast"/> model stays target-agnostic.
/// </para>
/// </summary>
public sealed partial class KotlinEmitter : IEmitter
{
    private readonly KotlinEmitterOptions _options;

    /// <summary>Creates a <see cref="KotlinEmitter"/> with default options (<see cref="KotlinEmitterOptions.Empty"/>).</summary>
    public KotlinEmitter() : this(KotlinEmitterOptions.Empty) { }

    /// <summary>Creates a <see cref="KotlinEmitter"/> with the supplied options.</summary>
    internal KotlinEmitter(KotlinEmitterOptions options)
    {
        // A non-positive match budget would bound nothing (issue #641): fail fast like the C# emitter.
        if (options.RegexMatchTimeoutMs <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), options.RegexMatchTimeoutMs, "RegexMatchTimeoutMs must be a positive integer (milliseconds).");
        }

        _options = options;
    }

    public string TargetName => "kotlin";

    /// <summary>
    /// Encodes the Kotlin options that change emitted bytes (the base package and the sorted package remap
    /// pairs) so toggling either busts <see cref="Services.KoineCompiler"/>'s emit cache. Without this
    /// override the default (type-name-only) discriminator would let two emits of the same source under
    /// different <see cref="KotlinEmitterOptions"/> collide.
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
            return string.Join("|", GetType().FullName, "base=" + _options.BasePackage, "packages=" + map, "regexTimeout=" + _options.RegexMatchTimeoutMs,
                "layerFirst=" + _options.LayerFirst, "archTest=" + _options.EmitArchTest,
                "refOnly=" + _options.ReferenceOnly, "sourceMaps=" + _options.EmitSourceMaps, "app=" + _options.Application, "infra=" + _options.Infrastructure);
        }
    }

    public IReadOnlyList<EmittedFile> Emit(KoineModel model) => Emit(model, null);

    public IReadOnlyList<EmittedFile> Emit(KoineModel model, SemanticModel? semantic)
    {
        ModelIndex index = (semantic ?? new SemanticModel(model)).Index;
        var emit = new KotlinEmitContext(
            index,
            // Demand-driven operator emission (R9), shared with the C#/Java/Rust/Python/TS emitters so the
            // targets stay semantically aligned: a value object only gets a `plus`/`minus` where the model
            // sums or adds/subtracts it, or a `times`/`div` where it is scaled by a scalar. One unified pass
            // (#1126) exposes every per-VO signal off a single analyzer entry.
            OperatorNeedsAnalyzer.BuildValueObjectOperatorNeeds(model, index),
            BuildEnumMemberMap(model),
            VersionedRootsOf(model),
            ContextPackagesOf(model, index));

        var files = new List<EmittedFile>
        {
            // The shared koine.runtime package (DomainException + the Range<T> interval type), always
            // emitted like the JVM sibling's DomainException/Range so a `Range<T>`-typed member and every
            // invariant guard always resolve.
            new(KotlinRuntime.FileName, KotlinRuntime.Source + "\n"),
        };

        // The ConcurrencyConflictException a versioned aggregate's repository contract throws on a stale write,
        // gated on the model declaring a `versioned` aggregate so any other model's output is unchanged.
        if (emit.VersionedRoots is { Count: > 0 })
        {
            files.Add(new EmittedFile(KotlinRuntime.ConcurrencyConflictFileName, KotlinRuntime.ConcurrencyConflictSource + "\n"));
        }

        // The generic QueryHandler<Q, R> seam each emitted `<Query>Handler` specializes — gated on the model
        // actually declaring a query, so a query-free model's output stays byte-identical to Phase 1's.
        if (HasQueries(model))
        {
            files.Add(new EmittedFile(KotlinRuntime.QueryHandlerFileName, KotlinRuntime.QueryHandlerSource + "\n"));
        }

        // Runtime markers, each emitted only when the model uses the construct (byte-identical otherwise).
        if (model.Contexts.SelectMany(c => c.AllTypeDecls()).OfType<AggregateDecl>().Any(a => a.RootEntity() is not null))
        {
            files.Add(new EmittedFile(KotlinRuntime.AggregateRootFileName, KotlinRuntime.AggregateRootSource + "\n"));
        }

        if (model.Contexts.SelectMany(c => c.AllTypeDecls()).OfType<IntegrationEventDecl>().Any())
        {
            files.Add(new EmittedFile(KotlinRuntime.IntegrationEventFileName, KotlinRuntime.IntegrationEventSource + "\n"));
        }

        // The tactical core and the read side (read models, queries) are emitted one top-level type per file
        // by the split partials, dispatched from EmitType. The strategic constructs that live outside `Types`
        // (services, policies, subscriptions) follow per context, mirroring JavaEmitter.Emit's order.
        var sourceMaps = new List<(int Index, SourceSpan Span, string Context)>();
        foreach (ContextNode ctx in model.Contexts)
        {
            foreach (TypeDecl type in ctx.Types)
            {
                // A shared-kernel type (R14.2) is emitted once, by its owning context, into the kernel package.
                if (index.IsSharedKernelType(type.Name) && index.KernelOwnerOfType(type.Name) != ctx.Name)
                {
                    continue;
                }

                var firstNew = files.Count;
                EmitType(emit, files, ctx.Name, type);
                if (_options.EmitSourceMaps && files.Count > firstNew && !type.Span.IsNone && type is not AggregateDecl)
                {
                    // An entity emits its generated `<Name>Id` first: map the file that declares the type itself.
                    var own = "/" + KotlinNaming.ToTypeName(type.Name) + ".kt";
                    var at = files.FindIndex(firstNew, f => f.RelativePath.EndsWith(own, StringComparison.Ordinal));
                    sourceMaps.Add((at < 0 ? firstNew : at, type.Span, ctx.Name));
                }
            }

            // A `service` lives on ContextNode.Services: one interface carrying its operations and use cases.
            foreach (ServiceDecl svc in ctx.Services)
            {
                if (EmitService(emit, ctx.Name, svc) is { } service)
                {
                    files.Add(service);
                }
            }

            // Policies (R10.3) live on ContextNode.Policies: each emits a reactor `fun interface` seam.
            foreach (PolicyDecl policy in ctx.Policies)
            {
                files.Add(EmitPolicy(emit, ctx.Name, policy));
            }

            // Integration-event subscriptions (R14.3) emit a `Handle<Event>` seam into the SUBSCRIBING context.
            foreach (SubscribeDecl sub in ctx.Subscribes)
            {
                files.Add(EmitIntegrationEventHandler(emit, ctx.Name, sub));
            }

            // Reusable specifications (R10.1), including those declared inside an aggregate, as one file of
            // boolean extension functions per context.
            var specs = ctx.Specs.Concat(ctx.AllTypeDecls().OfType<AggregateDecl>().SelectMany(a => a.Specs)).ToList();
            if (specs.Count > 0)
            {
                files.Add(EmitSpecifications(emit, ctx.Name, specs));
            }

            EmitContextExtras(emit, files, ctx);
        }

        // Anti-corruption-layer translator seams (R14.2): one interface per ACL relation carrying a mapping
        // block, in the DOWNSTREAM context. Model-wide, since the relations live on the context map.
        EmitAclTranslators(emit, model, files);

        // The opt-in application layer (#2207, `--layers application`): handlers over the domain just emitted.
        if (_options.Application)
        {
            EmitApplicationLayer(emit, model, files);
        }

        // The opt-in infrastructure layer (#2211–#2213, `--layers infrastructure`): in-memory repositories, the unit
        // of work, the transactional outbox, pipeline behaviors and a composition root per context.
        if (_options.Infrastructure)
        {
            EmitInfrastructure(emit, model, files);
        }

        // The timeout-bounded KoineRegex helper every `matches` guard calls (issue #2196), emitted only when
        // some file uses it so a regex-free model's output stays byte-identical.
        if (files.Any(f => f.Contents.Contains(KotlinRuntime.RegexCallPrefix, StringComparison.Ordinal)))
        {
            files.Add(new EmittedFile(KotlinRuntime.RegexFileName, KotlinRuntime.RegexSource(_options.RegexMatchTimeoutMs) + "\n"));
        }

        // Reference-only (#2217) stubs every function body FIRST, then source maps are computed over the final
        // text; the opt-in layer-boundary test (#2216) goes last so it never scans itself.
        if (_options.ReferenceOnly)
        {
            StubAllBodies(files);
        }

        if (_options.EmitSourceMaps && sourceMaps.Count > 0)
        {
            AttachSourceMaps(files, sourceMaps);
        }

        if (EmitArchTest(files, model) is { } archTest)
        {
            files.Add(archTest);
        }

        return files;
    }

    /// <summary>
    /// Dispatches one top-level declaration to its construct emitter, appending one <see cref="EmittedFile"/>
    /// per top-level Kotlin type. Mirrors the Java backend's <c>EmitType</c> switch. An aggregate recurses into
    /// its nested types; each entity contributes its generated identity <c>value class</c>. The Phase-2
    /// read side (<c>KotlinEmitter.Cqrs.cs</c>): a read model emits its data class + companion projection; a
    /// query emits its criteria type AND its named <c>&lt;Q&gt;Handler</c> seam.
    /// </summary>
    private void EmitType(KotlinEmitContext emit, List<EmittedFile> files, string context, TypeDecl type)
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
                files.Add(EmitEvent(emit, context, ev.Name, ev.Members, deprecated: ev.Deprecated));
                break;
            case IntegrationEventDecl iev:
                files.Add(EmitEvent(emit, context, iev.Name, iev.Members, "koine.runtime.IntegrationEvent", iev.Deprecated));
                break;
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
