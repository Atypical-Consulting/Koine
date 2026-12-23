using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The Rust backend (issue #24). Turns a validated <see cref="KoineModel"/> into an idiomatic,
/// self-contained Rust crate that preserves Koine's domain semantics: value objects as structs with
/// private fields and smart constructors returning <c>Result&lt;Self, DomainError&gt;</c>, smart enums
/// as Rust <c>enum</c>s matched exhaustively, entities/aggregates as structs whose mutating behaviors
/// re-check invariants, domain/integration events as a <c>Vec</c>-friendly enum, and repositories as
/// <c>trait</c>s.
/// <para>
/// Modeled on the C#/Python backends — split-by-concern partial classes — but laid out the Rust way:
/// one module per bounded context (<c>src/&lt;context&gt;.rs</c>), a shared dependency-light
/// <c>koine_runtime</c> module, and a <c>lib.rs</c> that wires them together. Every Rust-specific
/// decision lives in this folder; the <see cref="Ast"/> model stays target-agnostic.
/// </para>
/// </summary>
public sealed partial class RustEmitter : IEmitter
{
    private readonly RustEmitterOptions _options;

    /// <summary>Creates a <see cref="RustEmitter"/> with default options (<see cref="RustEmitterOptions.Empty"/>).</summary>
    public RustEmitter() : this(RustEmitterOptions.Empty) { }

    /// <summary>Creates a <see cref="RustEmitter"/> with the supplied options.</summary>
    internal RustEmitter(RustEmitterOptions options)
    {
        _options = options;
    }

    public string TargetName => "rust";

    /// <summary>
    /// Encodes the Rust option that changes emitted bytes (the sorted module remap pairs) so toggling
    /// it busts <see cref="Services.KoineCompiler"/>'s emit cache. Without this override the default
    /// (type-name-only) discriminator would let two emits of the same source under different
    /// <see cref="RustEmitterOptions.ModuleMap"/>s collide.
    /// </summary>
    public string CacheDiscriminator
    {
        get
        {
            var map = string.Join(
                ",",
                _options.ModuleMap
                    .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                    .Select(kv => kv.Key + "=" + kv.Value));
            return string.Join("|", GetType().FullName, "modules=" + map,
                "layerFirst=" + _options.LayerFirst, "archTest=" + _options.EmitArchTest,
                "refOnly=" + _options.ReferenceOnly, "sourceMaps=" + _options.EmitSourceMaps,
                "application=" + _options.EmitApplication, "infrastructure=" + _options.EmitInfrastructure);
        }
    }

    public IReadOnlyList<EmittedFile> Emit(KoineModel model) => Emit(model, null);

    public IReadOnlyList<EmittedFile> Emit(KoineModel model, SemanticModel? semantic)
    {
        ModelIndex index = (semantic ?? new SemanticModel(model)).Index;
        var emit = new RustEmitContext(
            index,
            BuildEnumMemberMap(model),
            BuildEnumVariantMap(model),
            // Demand-driven operator emission (R9), shared with the C#/Python emitters so the targets
            // stay semantically aligned: a value object only gets an additive `Add` where the model
            // `sum`s it, or a scalar `Mul` where the model multiplies it by a scalar. One unified pass
            // (#1126) exposes every per-VO signal — scalar factors, `sum`-fold, plain binary `+`/`-`,
            // and the precomputed `NeedsAdd` union — off a single analyzer entry.
            OperatorNeedsAnalyzer.BuildValueObjectOperatorNeeds(model, index));

        var kernels = KernelModules(model, index);
        var files = new List<EmittedFile>
        {
            new("Cargo.toml", RustRuntime.CargoToml(ModelUsesGuidFactories(model)) + "\n"),
            new(RustRuntime.FileName, RustRuntime.Source + "\n" + (ModelHasIntegrationEvents(model) ? RustRuntime.IntegrationEventMarker + "\n" : string.Empty)),
            new("src/lib.rs", EmitLibRs(model, kernels)),
        };

        if (_options.LayerFirst)
        {
            files.Add(EmitDomainLayerModule(model, kernels));
        }

        foreach (ContextNode ctx in model.Contexts)
        {
            files.Add(EmitContextModule(emit, ctx, model.ContextMap));
        }

        foreach (var kernel in kernels)
        {
            files.Add(EmitKernelModule(kernel));
        }

        // The opt-in application layer (issue #2164): handlers, validators and per-context wiring over the
        // domain's UnitOfWork. Off by default, so the domain output above is byte-identical.
        // The opt-in infrastructure layer (issues #2169–#2171) builds on it: in-memory repositories, a unit of work
        // with a transactional outbox, the pipeline behaviors and a composition root per context.
        if (_options.EmitApplication)
        {
            var wiring = EmitApplication(emit, model, files);
            if (_options.EmitInfrastructure)
            {
                EmitInfrastructure(emit, model, files, wiring);
            }
        }

        // Source maps are computed over the final (possibly reference-only stubbed) text.
        if (_options.EmitSourceMaps)
        {
            AttachSourceMaps(files, model);
        }

        // The opt-in layer-boundary test goes last so it never scans itself.
        if (EmitArchTest(model) is { } archTest)
        {
            files.Add(archTest);
        }

        return files;
    }

    /// <summary>Emits one bounded context as a single Rust module file (all its types, flat).</summary>
    private EmittedFile EmitContextModule(RustEmitContext emit, ContextNode ctx, ContextMapNode? map)
    {
        var body = new StringBuilder();
        WriteDomainError(body, ctx.AllTypeDecls().OfType<AggregateDecl>().Any(a => a.IsVersioned), _options.EmitApplication, _options.EmitInfrastructure);

        // #1848: identity names this context's entities ADOPT from an explicitly declared `value`
        // (rather than a synthesized wrapper) — the declared value object must then derive `Hash`
        // too, since an entity's identity is used as a map/set key just like a synthesized one is.
        // #1873 extends the gate transitively: a plain nested value object referenced from one of
        // these ALSO needs the derive, or the outer identity's own `#[derive(Hash)]` fails to compile
        // on that field's type.
        var adoptedIdentityNames = HashDerivingValueObjectNames(ctx, emit.Index);

        // A `module` nests its types in a `pub mod` (R13.3, #2165, C# namespace segment): each module
        // glob-imports its parent and the parent re-exports it, so every type stays reachable by its
        // bare name across the whole context and cross-context `crate::<ctx>::Type` paths still resolve.
        var modules = new Dictionary<string, StringBuilder>(StringComparer.Ordinal);
        foreach (TypeDecl type in ctx.Types)
        {
            // A shared-kernel type is emitted once, by its owning context; partners reach it through the
            // kernel module (#2167), so a partner's duplicate declaration is dropped.
            if (emit.Index.IsSharedKernelType(type.Name) && emit.Index.KernelOwnerOfType(type.Name) != ctx.Name)
            {
                continue;
            }

            if (type.ModulePath.Count == 0)
            {
                EmitType(emit, body, type, ctx.Name, adoptedIdentityNames);
                continue;
            }

            var key = string.Join("::", type.ModulePath.Select(RustNaming.ToSnakeCase));
            if (!modules.TryGetValue(key, out StringBuilder? moduleBody))
            {
                modules[key] = moduleBody = new StringBuilder();
            }

            EmitType(emit, moduleBody, type, ctx.Name, adoptedIdentityNames);
        }

        WriteModules(body, modules, string.Empty);

        EmitUnitOfWork(body, ctx);
        EmitSpecifications(body, emit, ctx);
        EmitServices(body, emit, ctx);

        // The context-wide DomainEvent enum (empty when the context declares no events).
        EmitDomainEventEnum(body, ctx);

        // Policy reactor seams (R10.3), integration-event subscriber seams (R14.3) and the
        // anti-corruption translators (R14.2) this context is the downstream of.
        EmitPolicies(body, emit, ctx);
        EmitSubscribers(body, emit, ctx);
        EmitAclTranslators(body, emit, ctx, map);

        // Foreign *Id types referenced but not owned by a local entity: materialize a branded newtype
        // so the references resolve (e.g. billing's `ProductId`, used but with no `Product` entity).
        foreach (var idName in OrderedUnownedIds(ctx, emit.Index))
        {
            EmitUnownedIdType(body, idName);
        }

        // Unlike the other code emitters, Rust emits ONE module file per bounded context (value
        // objects, entities, enums, events, … all flat in `src/<context>.rs`), not one file per type.
        // A context module is therefore a mix of DDD building blocks with no single stereotype, so
        // EmittedFile.Kind stays null here — there is nothing additive to populate for the #1170 rail.
        var moduleDoc = $"//! The `{ctx.Name}` bounded context.";
        var source = _options.ReferenceOnly ? StubBodies(body.ToString(), ReferenceEnumNames(ctx)) : body.ToString();
        return new EmittedFile(ModuleFilePath(ModuleNameFor(ctx.Name)), Assemble(source, moduleDoc, _options.ReferenceOnly));
    }

    /// <summary>
    /// Writes the <c>pub mod</c> blocks whose path is a direct child of <paramref name="parent"/>
    /// (<c>"a::b"</c> style; empty for the context root), recursing for deeper modules in first-seen order.
    /// </summary>
    private static void WriteModules(StringBuilder body, Dictionary<string, StringBuilder> modules, string parent)
    {
        var prefix = parent.Length == 0 ? string.Empty : parent + "::";
        var children = modules.Keys
            .Where(k => k.StartsWith(prefix, StringComparison.Ordinal))
            .Select(k => k[prefix.Length..].Split("::")[0])
            .Distinct(StringComparer.Ordinal)
            .ToList();
        foreach (var child in children)
        {
            var path = prefix + child;
            var inner = new StringBuilder();
            inner.Append("use super::*;\n");
            if (modules.TryGetValue(path, out StringBuilder? own))
            {
                inner.Append(own);
            }

            WriteModules(inner, modules, path);

            body.Append('\n').Append("pub mod ").Append(child).Append(" {\n");
            foreach (var line in inner.ToString().TrimEnd('\n').Split('\n'))
            {
                body.Append(line.Length == 0 ? string.Empty : Indent + line).Append('\n');
            }

            body.Append("}\n");
            body.Append("pub use ").Append(child).Append("::*;\n");
        }
    }

    /// <summary>
    /// The value objects that must derive <c>Hash</c> in <paramref name="ctx"/>: every entity's
    /// adopted declared identity (#1848), plus — extending that gate (#1873) — every value object
    /// transitively reachable from one via a non-collection stored member. Rust's derive macro
    /// requires every field's type to itself implement <c>Hash</c>, so a plain nested value object
    /// referenced from an identity must derive it too, or the identity's own derive fails to compile
    /// on that field. A <c>List</c>/<c>Set</c>/<c>Map</c> member breaks the chain (Rust's
    /// <c>Vec</c>/<c>HashSet</c>/<c>HashMap</c> never implement <c>Hash</c>) — but
    /// <c>EntityBehaviorValidator.ValidateIdentityHashCompatibility</c> (KOI1108, Semantics/) rejects
    /// any model whose identity graph reaches one before emission ever runs, so this closure only ever
    /// walks a graph already proven to bottom out cleanly; it does not need to re-check for one.
    /// </summary>
    private static HashSet<string> HashDerivingValueObjectNames(ContextNode ctx, ModelIndex index)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        var pending = new Queue<string>();

        foreach (var idName in ctx.AllEntities().Select(e => e.IdentityName))
        {
            if (DeclaredIdentityValueObject.IsDeclaredIn(index, ctx.Name, idName) && result.Add(idName))
            {
                pending.Enqueue(idName);
            }
        }

        while (pending.TryDequeue(out var name))
        {
            if (!index.TryGetDecl(ctx.Name, name, out TypeDecl decl) || decl is not ValueObjectDecl vo)
            {
                continue;
            }

            var memberNames = new HashSet<string>(vo.Members.Select(m => m.Name), StringComparer.Ordinal);
            foreach (Member m in vo.Members)
            {
                if (MemberAnalysis.IsDerived(m, memberNames))
                {
                    continue;
                }

                var typeName = m.Type.Name;
                if (typeName is ModelIndex.ListTypeName or ModelIndex.SetTypeName or ModelIndex.MapTypeName)
                {
                    continue;
                }

                if (index.TryGetDecl(ctx.Name, typeName, out TypeDecl nested) && nested is ValueObjectDecl && result.Add(typeName))
                {
                    pending.Enqueue(typeName);
                }
            }
        }

        return result;
    }

    /// <summary>
    /// True when any entity in the model has a factory on a String-backed (Guid) identity — the case
    /// that calls <c>&lt;Id&gt;::generate()</c> and so pulls in the <c>uuid</c> crate. A factory-free
    /// model (or one whose factory ids are numeric) keeps the dependency-light manifest.
    /// </summary>
    private static bool ModelUsesGuidFactories(KoineModel model) =>
        model.Contexts.SelectMany(c => c.AllEntities()).Any(MintsUuidIdentity);

    /// <summary>True when any context declares an integration event (so the runtime needs its marker trait).</summary>
    private static bool ModelHasIntegrationEvents(KoineModel model) =>
        model.Contexts.Any(c => c.AllTypeDecls().Any(t => t is IntegrationEventDecl));

    /// <summary>Dispatches a single declaration to its construct emitter.</summary>
    private void EmitType(RustEmitContext emit, StringBuilder body, TypeDecl type, string context, IReadOnlySet<string> adoptedIdentityNames)
    {
        switch (type)
        {
            case EnumDecl @enum:
                body.Append('\n');
                EmitEnum(body, @enum);
                break;
            case ValueObjectDecl vo:
                body.Append('\n');
                EmitValueObject(body, emit, vo, context, adoptedIdentityNames.Contains(vo.Name));
                break;
            case AggregateDecl agg:
                foreach (TypeDecl nested in agg.Types)
                {
                    if (agg.IsVersioned && nested is EntityDecl root && root.Name == agg.RootName)
                    {
                        // The versioned root carries the optimistic-concurrency token (#2151).
                        body.Append('\n');
                        EmitEntity(body, emit, root, context, versioned: true);
                        continue;
                    }

                    EmitType(emit, body, nested, context, adoptedIdentityNames);
                }
                EmitAggregateExtras(emit, body, agg, context);
                break;
            case EntityDecl entity:
                body.Append('\n');
                EmitEntity(body, emit, entity, context);
                break;
            case EventDecl ev:
                body.Append('\n');
                EmitEvent(body, emit, context, ev.Name, ev.Doc, ev.Members, ev.Deprecated);
                break;
            case IntegrationEventDecl iev:
                body.Append('\n');
                EmitEvent(body, emit, context, iev.Name, iev.Doc, iev.Members, iev.Deprecated);
                body.Append("\nimpl crate::koine_runtime::IntegrationEvent for ")
                    .Append(RustNaming.ToPascalCase(iev.Name)).Append(" {}\n");
                break;
            case ReadModelDecl rm:
                body.Append('\n');
                EmitReadModel(body, emit, rm, context);
                break;
            case QueryDecl q:
                body.Append('\n');
                EmitQuery(body, emit, q, context);
                break;
        }
    }
}
