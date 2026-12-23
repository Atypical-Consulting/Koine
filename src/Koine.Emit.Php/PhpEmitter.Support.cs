using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler;

/// <summary>
/// Orchestration support for <see cref="PhpEmitter"/>: per-run state, the PHP PSR-4 file layout
/// (context namespace → DDD kind subfolder → PascalCase class file), the file-header writer
/// (<c>&lt;?php</c> + <c>declare(strict_types=1);</c> + namespace + use lines), and small shared
/// formatting helpers (docblocks, indentation).
/// </summary>
public sealed partial class PhpEmitter
{
    /// <summary>Four-space indent — the PHP conventional indent width.</summary>
    private const string Indent = "    ";

    /// <summary>The immutable per-emit state threaded through every emit method.</summary>
    internal sealed record PhpEmitContext(
        ModelIndex Index,
        IReadOnlyDictionary<string, string> EnumMemberToType,
        IReadOnlyDictionary<string, OperatorNeedsAnalyzer.ValueObjectOperatorNeeds> OperatorNeeds,
        IReadOnlySet<(string Context, string Name)> RootEntities,
        IReadOnlySet<(string Context, string Name)> VersionedRoots)
    {
        /// <summary>Pending source-map entries (index into the file list, declaration span, context), #2145.</summary>
        public List<(int Index, SourceSpan Span, string Context)> SourceMaps { get; } = new();
    }

    /// <summary>
    /// Short class name → every <c>(FQN, declaring context)</c> that name resolves to — e.g.
    /// <c>Money → [(Koine\Menu\ValueObjects\Money, Menu), (Koine\Payment\ValueObjects\Money, Payment)]</c>.
    /// A short name shared across bounded contexts keeps an entry per context (mirroring the Python
    /// emitter's <c>PyTypeLocation</c> list) so a reference resolves against the context it was
    /// <em>declared</em> in, not whichever copy a flat last-writer-wins map happened to keep. Built once
    /// per <see cref="Emit(KoineModel, SemanticModel?)"/> and consulted by <see cref="CollectUses"/> so
    /// each file imports the cross-namespace types it references.
    /// </summary>
    private IReadOnlyDictionary<string, IReadOnlyList<(string Fqn, string Context)>> _typeCatalog =
        new Dictionary<string, IReadOnlyList<(string Fqn, string Context)>>(StringComparer.Ordinal);

    /// <summary>The synthetic "context" stamped on runtime types (<c>Range</c>, <c>QueryHandler</c>) in
    /// the catalog — they are globally unique, so resolution always falls through to the lone entry; the
    /// value only needs to never collide with a real declared context name.</summary>
    private const string RuntimeContext = "@runtime";

    // -------------------------------------------------------------------------
    // File / PSR-4 layout
    // -------------------------------------------------------------------------

    /// <summary>DDD kind subfolders (mirrors the Python emitter's KindFolder).</summary>
    private static class KindFolder
    {
        public const string ValueObjects = "ValueObjects";
        public const string Entities = "Entities";
        public const string Enums = "Enums";
        public const string Events = "Events";
        public const string Repositories = "Repositories";
        public const string ReadModels = "ReadModels";
        public const string Queries = "Queries";
        public const string Services = "Services";
        public const string Specifications = "Specifications";
        public const string Policies = "Policies";
        public const string Abstractions = "Abstractions";
        public const string Infrastructure = "Infrastructure";
        public const string Application = "Application";
    }

    /// <summary>
    /// The DDD-stereotype slug (<see cref="DddKind"/>) stamped on a per-type file's
    /// <see cref="EmittedFile.Kind"/>, so a UI (Koine Studio's Output rail) can tint generated files
    /// by building block. Mirrors the C# emitter over this backend's own folder names; pure
    /// abstractions map to <c>null</c>. The aggregate-root and integration-event stereotypes are
    /// stamped at their call sites (PHP keeps the root in <see cref="KindFolder.Entities"/> and
    /// co-locates integration events under <see cref="KindFolder.Events"/>), not routed through here.
    /// </summary>
    private static string? KindForFolder(string kindFolder) => kindFolder switch
    {
        KindFolder.Entities => DddKind.Entity,
        KindFolder.ValueObjects => DddKind.Value,
        KindFolder.Enums => DddKind.Enum,
        KindFolder.Events => DddKind.Event,
        KindFolder.ReadModels => DddKind.ReadModel,
        KindFolder.Queries => DddKind.Query,
        KindFolder.Services => DddKind.Service,
        KindFolder.Specifications => DddKind.Spec,
        KindFolder.Policies => DddKind.Policy,
        KindFolder.Repositories => DddKind.Repository,
        _ => null,
    };

    /// <summary>The <c>(context, root name)</c> of every <c>versioned</c> aggregate (optimistic concurrency).</summary>
    private static IReadOnlySet<(string Context, string Name)> BuildVersionedRootNames(KoineModel model) =>
        model.Contexts
            .SelectMany(ctx => ctx.AllTypeDecls().OfType<AggregateDecl>().Where(a => a.IsVersioned).Select(a => (ctx.Name, a.RootName)))
            .ToHashSet();

    /// <summary>
    /// The <c>(context, entity-name)</c> pairs that are aggregate roots. PHP emits the root entity
    /// under <see cref="KindFolder.Entities"/> like any other entity, so root-ness is looked up here
    /// (rather than read off the folder) to stamp it with the <see cref="DddKind.Aggregate"/> kind.
    /// </summary>
    private static IReadOnlySet<(string Context, string Name)> BuildRootEntityNames(KoineModel model)
    {
        var roots = new HashSet<(string, string)>();
        foreach (ContextNode ctx in model.Contexts)
        {
            foreach (AggregateDecl agg in ctx.AllTypeDecls().OfType<AggregateDecl>())
            {
                roots.Add((ctx.Name, agg.RootName));
            }
        }

        return roots;
    }

    /// <summary>
    /// The PSR-4 output path for a type: <c>src/&lt;Context&gt;/&lt;Kind&gt;/&lt;ClassName&gt;.php</c>.
    /// Example: <c>Sales/Money</c> in <c>ValueObjects</c> → <c>src/Sales/ValueObjects/Money.php</c>.
    /// When <paramref name="kindFolder"/> is empty the type lands directly under the context folder.
    /// </summary>
    private string PathFor(string contextName, string kindFolder, string typeName)
    {
        var cls = PhpNaming.ClassName(typeName);
        var root = _kernelByType.TryGetValue((contextName, kindFolder, cls), out var kernelNs)
            ? kernelNs.Replace('.', '/')
            : PhpNaming.ToPascalCase(contextName)
              + string.Concat(ModuleSegments(contextName, kindFolder, cls).Select(m => "/" + m));

        // Layer-first layout (#2144): the layer is the root folder. Application/Infrastructure drop their kind
        // folder (src/Application/<Ctx>/X.php); everything else is Domain (src/Domain/<Ctx>/<Kind>/X.php).
        if (_options.LayerFirst)
        {
            return IsLayerKind(kindFolder)
                ? $"src/{kindFolder}/{root}/{cls}.php"
                : kindFolder.Length == 0 ? $"src/Domain/{root}/{cls}.php" : $"src/Domain/{root}/{kindFolder}/{cls}.php";
        }

        return kindFolder.Length == 0
            ? $"src/{root}/{cls}.php"
            : $"src/{root}/{kindFolder}/{cls}.php";
    }

    /// <summary>A kind folder that is a layer of its own (<c>Application</c>/<c>Infrastructure</c>) rather than a Domain subfolder.</summary>
    private static bool IsLayerKind(string kindFolder) =>
        kindFolder is KindFolder.Application or KindFolder.Infrastructure;

    /// <summary>The layer namespace segment (<c>Domain</c>/<c>Application</c>/<c>Infrastructure</c>) under the layer-first layout, else empty.</summary>
    private string LayerSegment(string kindFolder) =>
        !_options.LayerFirst ? "" : (IsLayerKind(kindFolder) ? kindFolder : "Domain") + "\\";

    /// <summary>
    /// True when the context's namespace is rooted by layer (<c>Koine\&lt;Layer&gt;\&lt;Ctx&gt;</c>): the layer-first layout
    /// for a context the namespace map does not remap. A remapped context keeps its remapped namespaces (#2270).
    /// </summary>
    private bool IsLayerRooted(string contextName) =>
        _options.LayerFirst && !_options.NamespaceMap.ContainsKey(PhpNaming.ToPascalCase(contextName));

    /// <summary>The full namespace of a type's file: <see cref="NamespaceBase"/> plus its kind folder (none for a layer-rooted layer kind).</summary>
    private string FileNamespace(string contextName, string kindFolder, string className)
    {
        var ns = NamespaceBase(contextName, kindFolder, className);
        if (kindFolder.Length > 0 && !(IsLayerRooted(contextName) && IsLayerKind(kindFolder)))
        {
            ns += "\\" + kindFolder;
        }

        return ns;
    }

    /// <summary>
    /// <c>(context, kind folder, class name)</c> → the PascalCased <c>module</c> path the type was declared
    /// under (R13.3, #2137). Types outside any module are absent, so a model without modules is unchanged.
    /// </summary>
    private Dictionary<(string Context, string Kind, string Class), string[]> _moduleByType = new();

    /// <summary>
    /// <c>(owning context, kind folder, class name)</c> → the dedicated kernel namespace
    /// (<c>A__B.Kernel</c>) a shared-kernel type emits into (R14.2, #2138).
    /// </summary>
    private Dictionary<(string Context, string Kind, string Class), string> _kernelByType = new();

    /// <summary>The namespace (sans kind folder) a type lives in: its kernel, else its context + module path.</summary>
    private string NamespaceBase(string contextName, string kindFolder, string className)
    {
        var cls = PhpNaming.ClassName(className);
        return _kernelByType.TryGetValue((contextName, kindFolder, cls), out var kernelNs)
            ? @"Koine\" + LayerSegment(kindFolder) + kernelNs.Replace('.', '\\')
            : NamespaceFor(contextName, kindFolder) + ModuleNamespaceSuffix(contextName, kindFolder, cls);
    }

    private IReadOnlyList<string> ModuleSegments(string contextName, string kindFolder, string className) =>
        _moduleByType.TryGetValue((contextName, kindFolder, className), out var m) ? m : Array.Empty<string>();

    private void RegisterModules(KoineModel model, ModelIndex index)
    {
        _moduleByType = new();
        _kernelByType = new();
        foreach (ContextNode ctx in model.Contexts)
        {
            void Reg(string kind, string raw, TypeDecl decl)
            {
                if (decl.ModulePath.Count > 0)
                {
                    _moduleByType[(ctx.Name, kind, PhpNaming.ClassName(raw))] =
                        decl.ModulePath.Select(PhpNaming.ToPascalCase).ToArray();
                }
            }

            foreach (TypeDecl t in ctx.AllTypeDecls())
            {
                if (IsForeignKernelType(index, t, ctx.Name))
                {
                    continue;
                }

                if (index.KernelNamespaceOfType(t.Name) is { } kernelNs)
                {
                    var kind = t switch
                    {
                        ValueObjectDecl => KindFolder.ValueObjects,
                        EnumDecl => KindFolder.Enums,
                        EntityDecl => KindFolder.Entities,
                        EventDecl or IntegrationEventDecl => KindFolder.Events,
                        _ => null,
                    };
                    if (kind is not null)
                    {
                        _kernelByType[(ctx.Name, kind, PhpNaming.ClassName(t.Name))] = kernelNs;
                    }

                    continue;
                }

                switch (t)
                {
                    case ValueObjectDecl vo: Reg(KindFolder.ValueObjects, vo.Name, t); break;
                    case EnumDecl en: Reg(KindFolder.Enums, en.Name, t); break;
                    case EntityDecl e:
                        Reg(KindFolder.Entities, e.Name, t);
                        Reg(KindFolder.ValueObjects, e.IdentityName, t);
                        break;
                    case EventDecl ev: Reg(KindFolder.Events, ev.Name, t); break;
                    case IntegrationEventDecl iev: Reg(KindFolder.Events, iev.Name, t); break;
                    case ReadModelDecl rm: Reg(KindFolder.ReadModels, rm.Name, t); break;
                    case QueryDecl q: Reg(KindFolder.Queries, q.Name, t); break;
                    case AggregateDecl agg when agg.RootEntity() is { } root:
                        Reg(KindFolder.Repositories, root.Name + "Repository", agg);
                        break;
                }
            }
        }
    }

    /// <summary>True for a shared-kernel type declared in a partner that does NOT own it (emitted once, by the owner).</summary>
    private static bool IsForeignKernelType(ModelIndex index, TypeDecl type, string contextName) =>
        index.IsSharedKernelType(type.Name) && index.KernelOwnerOfType(type.Name) != contextName;

    private string ModuleNamespaceSuffix(string contextName, string kindFolder, string className) =>
        string.Concat(ModuleSegments(contextName, kindFolder, PhpNaming.ClassName(className)).Select(m => "\\" + m));

    // -------------------------------------------------------------------------
    // File-header writer
    // -------------------------------------------------------------------------

    /// <summary>
    /// Writes a PHP file header: <c>&lt;?php\ndeclare(strict_types=1);\n\nnamespace Koine\…;\n</c>
    /// followed by any <c>use</c> declarations derived from the body, then the body itself.
    /// </summary>
    /// <param name="contextName">The bounded context this file is declared in — the default context a
    /// referenced short name resolves against when no per-symbol override applies.</param>
    /// <param name="symbolContext">
    /// Optional per-symbol context override for cross-namespace import resolution. By default a short
    /// name shared across contexts resolves to THIS file's context; an emitter that references a type
    /// from another bounded context (an ACL translator, a cross-context read-model field, a subscriber's
    /// publisher event) maps that symbol to the context it was DECLARED in so a same-named local type
    /// never silently shadows it. Maps a short class name to its declaring context.
    /// </param>
    /// <param name="aliasImports">
    /// Optional <c>alias → FQN</c> bindings emitted as <c>use FQN as alias;</c>. PHP cannot import two
    /// same-named classes under one bare name, so when a file genuinely references two distinct classes
    /// that share a short name the emit site rewrites the non-primary reference sites to a distinct
    /// alias token and registers it here. The body is expected to already use the alias token; the bare
    /// name is left to <see cref="CollectUses"/>'s normal resolution.
    /// </param>
    private string Assemble(
        string contextName, string kindFolder, string body, string className,
        IReadOnlyDictionary<string, string>? symbolContext = null,
        IReadOnlyDictionary<string, string>? aliasImports = null)
    {
        var fileNs = FileNamespace(contextName, kindFolder, className);

        var sb = new StringBuilder();
        sb.Append("<?php\n");
        sb.Append("// <auto-generated/>\n");
        sb.Append("declare(strict_types=1);\n");
        sb.Append('\n');
        sb.Append("namespace ").Append(fileNs).Append(";\n");

        // Collect the use lines the body references, then fold in any emit-site alias imports
        // (`FQN as alias`). One ordinally-sorted block keeps emission deterministic.
        var uses = new SortedSet<string>(
            CollectUses(body, fileNs, contextName, className, symbolContext), StringComparer.Ordinal);
        if (aliasImports is not null)
        {
            foreach (var (alias, fqn) in aliasImports)
            {
                uses.Add(fqn + " as " + alias);
            }
        }

        if (uses.Count > 0)
        {
            sb.Append('\n');
            foreach (var use in uses)
            {
                sb.Append("use ").Append(use).Append(";\n");
            }
        }

        sb.Append('\n');
        sb.Append(body);
        if (!body.EndsWith('\n'))
        {
            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>The emitted PHP namespace for a bounded context, applying the configured remap
    /// (<c>targets.php.namespaces.&lt;Context&gt;</c>); unmapped contexts keep the <c>Koine\</c> root.</summary>
    private string NamespaceFor(string contextName, string kindFolder = "")
    {
        var ctx = PhpNaming.ToPascalCase(contextName);
        if (_options.NamespaceMap.TryGetValue(ctx, out var mapped))
        {
            return mapped; // a remap wins in either layout; layer-first only moves the files (#2270)
        }

        return _options.LayerFirst ? @"Koine\" + LayerSegment(kindFolder) + ctx : $@"Koine\{ctx}";
    }

    /// <summary>
    /// The extra PSR-4 <c>(prefix, folder)</c> pairs a remapped context needs, since its namespace is outside <c>Koine\</c>:
    /// <c>Acme\Sales\ → src/Sales/</c> context-first; under layer-first one per emitted layer (the Application and
    /// Infrastructure prefixes are longer, so Composer tries them before the Domain one).
    /// </summary>
    private List<(string Prefix, string Folder)> RemappedAutoloadEntries(KoineModel model)
    {
        var entries = new List<(string Prefix, string Folder)>();
        foreach (ContextNode c in model.Contexts)
        {
            var ctx = PhpNaming.ToPascalCase(c.Name);
            if (!_options.NamespaceMap.TryGetValue(ctx, out var mapped))
            {
                continue;
            }

            if (!_options.LayerFirst)
            {
                entries.Add((mapped, $"src/{ctx}/"));
                continue;
            }

            entries.Add((mapped, $"src/Domain/{ctx}/"));
            if (_options.EmitsApplication)
            {
                entries.Add((mapped + @"\" + KindFolder.Application, $"src/{KindFolder.Application}/{ctx}/"));
            }

            if (_options.EmitsInfrastructure)
            {
                entries.Add((mapped + @"\" + KindFolder.Infrastructure, $"src/{KindFolder.Infrastructure}/{ctx}/"));
            }
        }

        return entries;
    }

    /// <summary>
    /// Collects the <c>use</c> import lines a PHP file needs for the cross-namespace types it
    /// references by short name. PHP resolves a bare short name against the file's own namespace, so
    /// every sibling-namespace type (branded id, enum, event, sibling value object, entity) and the
    /// runtime <c>Range</c> referenced in the body must be imported or it fatals as "class not found".
    /// <para>
    /// The body uses PascalCase class names at type-hint / <c>new X</c> / <c>X::</c> / <c>instanceof</c>
    /// positions; property and method names are camelCase (lowercase first letter), so a whole-word
    /// PascalCase scan never collides with them. Imports whose FQN equals the file's own namespace
    /// (same-namespace siblings) and the file's own class are skipped. Output is sorted ordinally for
    /// deterministic emission.
    /// </para>
    /// </summary>
    private List<string> CollectUses(
        string body, string fileNamespace, string fileContext, string className,
        IReadOnlyDictionary<string, string>? symbolContext = null)
    {
        var uses = new SortedSet<string>(StringComparer.Ordinal);

        foreach (var (shortName, locations) in _typeCatalog)
        {
            if (shortName == className)
            {
                continue; // never import the file's own class
            }

            if (!ReferencesType(body, shortName))
            {
                continue;
            }

            // A short name shared across contexts has several candidates; resolve to the one the
            // reference means — the per-symbol declaring-context hint, else this file's own context,
            // else the first declaration (catalog order is deterministic).
            var fqn = ResolveReference(shortName, locations, fileContext, symbolContext);

            // The type's namespace is everything before the final `\` in its FQN.
            var lastSep = fqn.LastIndexOf('\\');
            var typeNs = lastSep < 0 ? string.Empty : fqn[..lastSep];
            if (typeNs == fileNamespace)
            {
                continue; // same namespace — no import needed
            }

            uses.Add(fqn);
        }

        return uses.ToList();
    }

    /// <summary>
    /// Resolves a referenced short name to a single FQN among its catalog <paramref name="locations"/>:
    /// the per-symbol declaring-context hint wins, else the referencing file's own
    /// <paramref name="fileContext"/>, else the first declaration. The fallback chain matches the Python
    /// emitter's <c>Assemble</c> resolution so the two backends agree on which context a shared name
    /// belongs to.
    /// </summary>
    private static string ResolveReference(
        string shortName,
        IReadOnlyList<(string Fqn, string Context)> locations,
        string fileContext,
        IReadOnlyDictionary<string, string>? symbolContext)
    {
        var preferred = symbolContext is not null && symbolContext.TryGetValue(shortName, out var hinted)
            ? hinted
            : fileContext;

        foreach (var loc in locations)
        {
            if (loc.Context == preferred)
            {
                return loc.Fqn;
            }
        }

        return locations[0].Fqn;
    }

    /// <summary>
    /// The fully-qualified name a short class name resolves to <em>in a specific declaring context</em>,
    /// or <c>null</c> when the catalog has no entry for that name in that context. Used by emit sites
    /// that must alias a same-named cross-context class (e.g. the ACL translator) to obtain the exact
    /// FQN to bind the alias to.
    /// </summary>
    private string? FqnIn(string shortName, string context)
    {
        if (_typeCatalog.TryGetValue(shortName, out IReadOnlyList<(string Fqn, string Context)>? locations))
        {
            foreach (var loc in locations)
            {
                if (loc.Context == context)
                {
                    return loc.Fqn;
                }
            }
        }

        return null;
    }

    /// <summary>
    /// True when <paramref name="body"/> references the PascalCase class <paramref name="shortName"/>
    /// as a whole word (so <c>OrderId</c> does not match inside <c>OrderIdList</c> or a camelCase
    /// property). The leading boundary must not be a PHP namespace separator or identifier char, and
    /// must not be a <c>$</c> (a variable) or <c>></c> (the tail of <c>-&gt;</c>, i.e. a property access).
    /// </summary>
    private static bool ReferencesType(string body, string shortName)
    {
        int from = 0;
        while (true)
        {
            int idx = body.IndexOf(shortName, from, StringComparison.Ordinal);
            if (idx < 0)
            {
                return false;
            }

            bool leftOk = idx == 0 || !IsBoundaryBlocking(body[idx - 1]);
            int end = idx + shortName.Length;
            bool rightOk = end >= body.Length || !SourceTextGeometry.IsIdentifierChar(body[end]);
            if (leftOk && rightOk)
            {
                return true;
            }

            from = idx + 1;
        }
    }

    /// <summary>A char that, immediately before a name, means it is NOT a bare type reference:
    /// an identifier char (part of a longer name), a <c>\</c> (already-qualified), a <c>$</c>
    /// (a variable), or a <c>></c> (the <c>-&gt;</c> of a property/method access).</summary>
    private static bool IsBoundaryBlocking(char c) =>
        SourceTextGeometry.IsIdentifierChar(c) || c is '\\' or '$' or '>';

    // -------------------------------------------------------------------------
    // Type catalog (short name → FQN) for cross-namespace `use` imports
    // -------------------------------------------------------------------------

    /// <summary>
    /// Builds the short-name → fully-qualified-name catalog over every type the model emits: each
    /// declared value object, entity (+ its branded id), enum, event, integration event, aggregate
    /// repository interface, and service — plus referenced-but-unowned branded ids and the runtime
    /// <c>Range</c> (the only runtime type referenced by short name; <c>Decimal</c> and the
    /// exceptions are emitted fully-qualified, so they need no import).
    /// </summary>
    private Dictionary<string, IReadOnlyList<(string Fqn, string Context)>> BuildTypeCatalog(KoineModel model, ModelIndex index)
    {
        var catalog = new Dictionary<string, List<(string Fqn, string Context)>>(StringComparer.Ordinal);

        void Add(string ctx, string kindFolder, string rawName)
        {
            var cls = PhpNaming.ClassName(rawName);
            var fqn = FileNamespace(ctx, kindFolder, cls) + "\\" + cls;

            if (!catalog.TryGetValue(cls, out List<(string Fqn, string Context)>? locations))
            {
                catalog[cls] = locations = new List<(string Fqn, string Context)>();
            }

            // De-dup on FQN — the same type can be reached from several catalog passes (e.g. an
            // entity's branded id and an unowned-id sweep) within one context.
            if (!locations.Any(l => l.Fqn == fqn))
            {
                locations.Add((fqn, ctx));
            }
        }

        foreach (ContextNode ctx in model.Contexts)
        {
            foreach (TypeDecl t in ctx.AllTypeDecls())
            {
                if (IsForeignKernelType(index, t, ctx.Name))
                {
                    continue;
                }

                switch (t)
                {
                    case ValueObjectDecl vo:
                        Add(ctx.Name, KindFolder.ValueObjects, vo.Name);
                        break;
                    case EnumDecl en:
                        Add(ctx.Name, KindFolder.Enums, en.Name);
                        break;
                    case EntityDecl e:
                        Add(ctx.Name, KindFolder.Entities, e.Name);
                        Add(ctx.Name, KindFolder.ValueObjects, e.IdentityName); // branded id VO
                        break;
                    case EventDecl ev:
                        Add(ctx.Name, KindFolder.Events, ev.Name);
                        break;
                    case IntegrationEventDecl iev:
                        Add(ctx.Name, KindFolder.Events, iev.Name);
                        break;
                    case ReadModelDecl rm:
                        Add(ctx.Name, KindFolder.ReadModels, rm.Name);
                        break;
                    case QueryDecl q:
                        Add(ctx.Name, KindFolder.Queries, q.Name);
                        break;
                }
            }

            // The per-context `<Ctx>Specifications` class (#2132), referenced by spec calls in expressions.
            if (ctx.Specs.Count > 0 || ctx.Types.OfType<AggregateDecl>().Any(a => a.Specs.Count > 0))
            {
                Add(ctx.Name, KindFolder.Specifications, PhpNaming.ToPascalCase(ctx.Name) + "Specifications");
            }

            // Aggregate repository interfaces (named <Root>Repository).
            foreach (AggregateDecl agg in ctx.Types.OfType<AggregateDecl>())
            {
                var root = agg.Types.OfType<EntityDecl>().FirstOrDefault(en => en.Name == agg.RootName);
                if (root is not null)
                {
                    Add(ctx.Name, KindFolder.Repositories, root.Name + "Repository");
                }
            }

            // The per-context unit-of-work interface (R12.1), referenced by the infrastructure behaviors and application handlers.
            if ((_options.EmitsInfrastructure || _options.EmitsApplication) && ctx.Types.OfType<AggregateDecl>().Any(a => a.RootEntity() is not null))
            {
                Add(ctx.Name, KindFolder.Abstractions, PhpNaming.ToPascalCase(ctx.Name) + "UnitOfWork");
            }

            // Referenced-but-unowned branded ids are emitted into this context's ValueObjects.
            foreach (var idName in UnownedIdNamesIn(ctx, index))
            {
                Add(ctx.Name, KindFolder.ValueObjects, idName);
            }
        }

        // The runtime Range is referenced by its short name (`public readonly Range $window`).
        catalog["Range"] = new List<(string, string)> { (@"Koine\Runtime\Range", RuntimeContext) };

        // The runtime QueryHandler interface is referenced by handler seams.
        catalog["QueryHandler"] = new List<(string, string)> { (@"Koine\Runtime\QueryHandler", RuntimeContext) };

        return catalog.ToDictionary(
            kv => kv.Key,
            kv => (IReadOnlyList<(string Fqn, string Context)>)kv.Value,
            StringComparer.Ordinal);
    }

    /// <summary>
    /// Branded id names referenced in a context (e.g. <c>CustomerId</c>) that no declared entity in
    /// the model owns — these must be emitted as a minimal id value object so the output is
    /// self-contained. Deterministically ordered.
    /// </summary>
    private static IEnumerable<string> UnownedIdNamesIn(ContextNode ctx, ModelIndex index)
    {
        var owned = new HashSet<string>(
            ctx.AllTypeDecls().OfType<EntityDecl>().Select(e => e.IdentityName), StringComparer.Ordinal);

        var seen = new SortedSet<string>(StringComparer.Ordinal);
        foreach (TypeRef tr in ModelIndex.AllTypeRefsIn(ctx))
        {
            CollectIdNames(tr, seen);
        }

        foreach (var name in seen)
        {
            if (!owned.Contains(name)
                && !index.TryGetDecl(name, out _)
                && index.Classify(ctx.Name, name) == TypeKind.IdValueObject)
            {
                yield return name;
            }
        }
    }

    /// <summary>Recursively collects id-convention type names from a (possibly generic) type ref.</summary>
    private static void CollectIdNames(TypeRef tr, ISet<string> acc)
    {
        if (ModelIndex.IsIdConvention(tr.Name))
        {
            acc.Add(tr.Name);
        }
        if (tr.Element is not null)
        {
            CollectIdNames(tr.Element, acc);
        }
        if (tr.Value is not null)
        {
            CollectIdNames(tr.Value, acc);
        }
    }

    /// <summary>
    /// Emits a minimal branded id value object for every referenced-but-unowned id (finding D), so
    /// every <c>use Koine\…\&lt;Id&gt;</c> the emitter wrote actually resolves to a class.
    /// </summary>
    private void EmitUnownedIds(PhpEmitContext emit, KoineModel model, List<EmittedFile> files)
    {
        foreach (ContextNode ctx in model.Contexts)
        {
            foreach (var idName in UnownedIdNamesIn(ctx, emit.Index))
            {
                files.Add(EmitMinimalId(idName, ctx.Name));
            }
        }
    }

    /// <summary>
    /// Emits a minimal, self-contained branded id value object for a foreign id (no <c>generate()</c>
    /// — this context does not own the entity). Backing defaults to a UUID <c>string</c>, mirroring
    /// the shape of <see cref="EmitIdType"/>.
    /// </summary>
    private EmittedFile EmitMinimalId(string idRaw, string contextName)
    {
        var idName = PhpNaming.ClassName(idRaw);

        var sb = new StringBuilder();
        sb.Append("/** A strongly-typed, branded identity value object for a foreign aggregate. */\n");
        sb.Append("final class ").Append(idName).Append('\n');
        sb.Append("{\n");
        sb.Append(Indent).Append("public function __construct(\n");
        sb.Append(Indent).Append(Indent).Append("public readonly string $value\n");
        sb.Append(Indent).Append(") {}\n");
        sb.Append('\n');
        sb.Append(Indent).Append("public function equals(self $other): bool\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("return $this->value === $other->value;\n");
        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");

        return new EmittedFile(
            PathFor(contextName, KindFolder.ValueObjects, idRaw),
            Assemble(contextName, KindFolder.ValueObjects, sb.ToString(), idName),
            Kind: KindForFolder(KindFolder.ValueObjects));
    }

    // -------------------------------------------------------------------------
    // Doc-comment helpers
    // -------------------------------------------------------------------------

    /// <summary>Writes a PHPDoc block for a class or member at <paramref name="indent"/>.</summary>
    private static void WriteDoc(StringBuilder sb, string? doc, string indent)
    {
        if (string.IsNullOrEmpty(doc))
        {
            return;
        }

        var lines = doc.Split('\n');
        if (lines.Length == 1)
        {
            sb.Append(indent).Append("/** ").Append(EscapeDoc(lines[0])).Append(" */\n");
            return;
        }

        sb.Append(indent).Append("/**\n");
        foreach (var line in lines)
        {
            sb.Append(indent).Append(" * ").Append(EscapeDoc(line)).Append('\n');
        }
        sb.Append(indent).Append(" */\n");
    }

    /// <summary>
    /// Folds a <c>@deprecated("reason")</c> annotation (R15.1, #2133) into a doc string as a trailing
    /// PHPDoc <c>@deprecated</c> tag, so it rides through <c>WriteDoc</c>/<c>WritePropertyDoc</c>/<c>WriteMethodDoc</c>.
    /// </summary>
    internal static string? DocWithDeprecated(string? doc, string? deprecated)
    {
        if (deprecated is null)
        {
            return doc;
        }

        var tag = deprecated.Length > 0 ? "@deprecated " + deprecated : "@deprecated";
        return string.IsNullOrEmpty(doc) ? tag : doc + "\n" + tag;
    }

    /// <summary>Writes the inline docblock a promoted constructor parameter needs for <c>@deprecated</c> (no-op otherwise).</summary>
    private static void WriteDeprecatedParamDoc(StringBuilder sb, Member m)
    {
        if (m.Deprecated is not null)
        {
            WriteDoc(sb, DocWithDeprecated(null, m.Deprecated), Indent + Indent);
        }
    }

    private static string EscapeDoc(string line) =>
        line.Replace("*/", "* /");

    /// <summary>
    /// Writes a property's PHPDoc. When <paramref name="varType"/> is a phpstan value-type refinement
    /// (a collection/generic <c>list&lt;T&gt;</c> / <c>array&lt;K,V&gt;</c> / <c>Range&lt;T&gt;</c> from
    /// <see cref="PhpTypeMapper.DocType"/>), it is emitted as a <c>@var</c> tag — folded together with
    /// the member's own <paramref name="doc"/> into a single block, since only the docblock immediately
    /// preceding the property binds under phpstan. With no refinement this is exactly
    /// <see cref="WriteDoc"/>, so a scalar/class property's output is unchanged.
    /// </summary>
    private static void WritePropertyDoc(StringBuilder sb, string? doc, string? varType, string indent)
    {
        if (varType is null)
        {
            WriteDoc(sb, doc, indent);
            return;
        }

        if (string.IsNullOrEmpty(doc))
        {
            sb.Append(indent).Append("/** @var ").Append(varType).Append(" */\n");
            return;
        }

        sb.Append(indent).Append("/**\n");
        foreach (var line in doc.Split('\n'))
        {
            sb.Append(indent).Append(" * ").Append(EscapeDoc(line)).Append('\n');
        }

        sb.Append(indent).Append(" * @var ").Append(varType).Append('\n');
        sb.Append(indent).Append(" */\n");
    }

    /// <summary>The empty parameter list passed to <see cref="WriteMethodDoc"/> for a member that only
    /// needs its return type refined (a derived getter, a list-returning finder).</summary>
    private static readonly IReadOnlyList<(string VarName, TypeRef Type)> NoDocParams =
        Array.Empty<(string, TypeRef)>();

    /// <summary>
    /// Writes a method/constructor PHPDoc that refines collection/generic parameters and/or the return
    /// type with phpstan value-types (<c>@param list&lt;T&gt; $x</c> / <c>@return list&lt;T&gt;</c>),
    /// folding the method's own <paramref name="doc"/> in. Each parameter is passed as its
    /// already-rendered variable name (no leading <c>$</c>) paired with its declared type, so the tag's
    /// variable matches the emitted signature exactly. When nothing needs refining this falls back to
    /// <see cref="WriteDoc"/> — leaving a scalar/class-only signature's output unchanged.
    /// <paramref name="context"/> is the bounded context the parameters/return type are declared in,
    /// forwarded to <see cref="PhpTypeMapper.DocType"/> (issue #1638; see <see cref="PhpTypeMapper.Map"/>).
    /// </summary>
    private static void WriteMethodDoc(
        StringBuilder sb,
        string indent,
        PhpTypeMapper typeMapper,
        IReadOnlyList<(string VarName, TypeRef Type)> parameters,
        TypeRef? returnType,
        string? doc,
        string? context)
    {
        WriteMethodDoc(
            sb, indent, typeMapper,
            parameters.Select(p => (p.VarName, p.Type, (string?)null)).ToList(),
            returnType, doc, context);
    }

    /// <summary>
    /// Per-parameter-context overload of the single-context <c>WriteMethodDoc</c> above: a read
    /// model's direct field mirrors its SOURCE's own declaration, which may live in a different
    /// context than the read model itself (R12.3) or than a sibling PROJECTED field's literal type —
    /// so one parameter's collection/generic element can need a different resolution context than
    /// another's in the SAME doc block. A <c>null</c> per-parameter context falls back to
    /// <paramref name="context"/>, matching the single-context overload's behavior (issue #1701).
    /// </summary>
    private static void WriteMethodDoc(
        StringBuilder sb,
        string indent,
        PhpTypeMapper typeMapper,
        IReadOnlyList<(string VarName, TypeRef Type, string? Context)> parameters,
        TypeRef? returnType,
        string? doc,
        string? context)
    {
        var tags = new List<string>();
        foreach (var (varName, type, paramContext) in parameters)
        {
            if (typeMapper.DocType(type, paramContext ?? context) is { } d)
            {
                tags.Add("@param " + d + " $" + varName);
            }
        }

        if (returnType is not null && typeMapper.DocType(returnType, context) is { } rd)
        {
            tags.Add("@return " + rd);
        }

        if (tags.Count == 0)
        {
            WriteDoc(sb, doc, indent);
            return;
        }

        // A lone tag with no human doc fits the project's single-line `/** … */` docblock style.
        if (string.IsNullOrEmpty(doc) && tags.Count == 1)
        {
            sb.Append(indent).Append("/** ").Append(tags[0]).Append(" */\n");
            return;
        }

        sb.Append(indent).Append("/**\n");
        if (!string.IsNullOrEmpty(doc))
        {
            foreach (var line in doc.Split('\n'))
            {
                sb.Append(indent).Append(" * ").Append(EscapeDoc(line)).Append('\n');
            }

            sb.Append(indent).Append(" *\n");
        }

        foreach (var tag in tags)
        {
            sb.Append(indent).Append(" * ").Append(tag).Append('\n');
        }

        sb.Append(indent).Append(" */\n");
    }

    /// <summary>A PHP single-quoted string literal for an invariant rule message.
    /// Single quotes (unlike double quotes) never interpolate <c>$var</c>, so a message
    /// containing a literal <c>$</c> is reproduced verbatim and stays phpstan-clean.
    /// Escape order matters: backslash first, then the single quote.</summary>
    private static string RuleLiteral(string rule) =>
        "'" + rule.Replace("\\", "\\\\").Replace("'", "\\'") + "'";

    // -------------------------------------------------------------------------
    // Enum member map, for translator qualification
    // -------------------------------------------------------------------------

    private static Dictionary<string, string> BuildEnumMemberMap(KoineModel model)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (ContextNode ctx in model.Contexts)
        {
            foreach (EnumDecl @enum in ctx.AllTypeDecls().OfType<EnumDecl>())
            {
                foreach (var member in @enum.MemberNames)
                {
                    map.TryAdd(member, @enum.Name);
                }
            }
        }
        return map;
    }
}
