using System.Text;
using System.Text.RegularExpressions;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// Orchestration support for <see cref="PythonEmitter"/>: per-run state, the Python package/file
/// layout (namespace → snake_case package, DDD kind subfolders), the deterministic import-header
/// assembler (each module imports the stdlib names, runtime symbols, and sibling user types it
/// actually references), <c>__init__.py</c> emission, and small shared formatting helpers.
/// </summary>
public sealed partial class PythonEmitter
{
    /// <summary>The immutable per-emit state threaded through every emit method (the emitter stays reentrant).</summary>
    internal sealed record PyEmitContext(
        ModelIndex Index,
        IReadOnlyDictionary<string, string> EnumMemberToType,
        IReadOnlyList<PyTypeLocation> TypeLocations,
        IReadOnlyList<string> ContextNames,
        IReadOnlyDictionary<string, OperatorNeedsAnalyzer.ValueObjectOperatorNeeds> OperatorNeeds)
    {
        /// <summary>Per-type-module declaration spans awaiting source-map materialization (#2125).</summary>
        public List<(int Index, SourceSpan Span, string Context)> SourceMaps { get; } = new();
    }

    /// <summary>
    /// Where an emitted user type lives: its bounded context, the dotted import module
    /// (e.g. <c>sales.value_objects.money</c>), and the Python class name it exports.
    /// </summary>
    internal readonly record struct PyTypeLocation(string Context, string ModuleDotted, string ExportName);

    // ----------------------------------------------------------------------
    // File / package layout
    // ----------------------------------------------------------------------

    /// <summary>The DDD kind subfolders. The aggregate root lives at the context package root.</summary>
    private static class KindFolder
    {
        public const string Root = "";
        public const string ValueObjects = "value_objects";
        public const string Entities = "entities";
        public const string Enums = "enums";
        public const string Events = "events";
        public const string Repositories = "repositories";
        public const string Infrastructure = "infrastructure";
        public const string ReadModels = "read_models";
        public const string Queries = "queries";
        public const string Policies = "policies";
        public const string Abstractions = "abstractions";
        public const string Application = "application";
        public const string Api = "api";
        public const string Realtime = "realtime";
    }

    /// <summary>
    /// The DDD-stereotype slug (<see cref="DddKind"/>) stamped on a per-type module's
    /// <see cref="EmittedFile.Kind"/>, so a UI (Koine Studio's Output rail) can tint generated files
    /// by building block. Mirrors the C# emitter over this backend's own folder names. Pure
    /// abstractions and the infrastructure layer map to <c>null</c>. Note that <see cref="KindFolder.Root"/>
    /// is overloaded — aggregate roots AND application/domain services land at the package root — so the
    /// service call sites pass <see cref="DddKind.Service"/> explicitly rather than routing through here.
    /// </summary>
    private static string? KindForFolder(string kindFolder) => kindFolder switch
    {
        KindFolder.Root => DddKind.Aggregate,
        KindFolder.Entities => DddKind.Entity,
        KindFolder.ValueObjects => DddKind.Value,
        KindFolder.Enums => DddKind.Enum,
        KindFolder.Events => DddKind.Event,
        KindFolder.ReadModels => DddKind.ReadModel,
        KindFolder.Queries => DddKind.Query,
        KindFolder.Policies => DddKind.Policy,
        KindFolder.Repositories => DddKind.Repository,
        _ => null,
    };

    /// <summary>
    /// The snake_case package path for a namespace (its dot-separated segments lowered to
    /// <c>snake_case</c>, each remapped via <see cref="PythonEmitterOptions.RemapPackage"/>), as
    /// <c>/</c>-joined folder segments. <c>Sales</c> → <c>sales</c>; <c>Catalog.Pricing</c> →
    /// <c>catalog/pricing</c> (or its configured remap).
    /// </summary>
    private string PackageFolderFor(string ns) => PackagePath(ns).Replace('.', '/');

    /// <summary>The dotted package path for a namespace (remapped, snake_cased), e.g. <c>sales</c>.</summary>
    private string PackagePath(string ns)
    {
        var snake = string.Join('.', ns.Split('.').Select(PythonNaming.ToSnakeCase));
        return _options.RemapPackage(snake);
    }

    /// <summary>The output file path for a type's module: package folder, optional kind subfolder, <c>snake.py</c>.</summary>
    private string PathFor(string ns, string kindFolder, string typeName) =>
        ModuleDottedFor(ns, kindFolder, typeName).Replace('.', '/') + ".py";

    /// <summary>The layer root a layer-first tree (#2124, ADR 0029) prefixes (<c>domain/</c>); empty otherwise.</summary>
    private string LayerRoot => _options.LayerFirst ? "domain/" : "";

    /// <summary>The dotted import module a type is reachable at, e.g. <c>sales.value_objects.money</c>.</summary>
    private string ModuleDottedFor(string ns, string kindFolder, string typeName)
    {
        var pkg = PackagePath(ns);
        var module = PythonNaming.ToSnakeCase(typeName);
        if (_options.LayerFirst)
        {
            // Layer-first (#2124): the layer is the root, so the infrastructure kind folder is dropped
            // (`infrastructure/<ctx>/...`); every other file lives under `domain/<ctx>/<kind>/...`.
            return kindFolder switch
            {
                KindFolder.Infrastructure => $"infrastructure.{pkg}.{module}",
                KindFolder.Application or KindFolder.Api or KindFolder.Realtime => $"{kindFolder}.{pkg}.{module}",
                "" => $"domain.{pkg}.{module}",
                _ => $"domain.{pkg}.{kindFolder}.{module}",
            };
        }

        return kindFolder.Length == 0 ? $"{pkg}.{module}" : $"{pkg}.{kindFolder}.{module}";
    }

    private static string ContextOf(string ns)
    {
        var dot = ns.IndexOf('.');
        return dot < 0 ? ns : ns[..dot];
    }

    // ----------------------------------------------------------------------
    // Import-header assembly
    // ----------------------------------------------------------------------

    /// <summary>
    /// The runtime symbols a module may reference, in their deterministic import order. Only the
    /// names that actually appear in the body are imported.
    /// </summary>
    private static readonly IReadOnlyList<string> RuntimeSymbols = new[]
    {
        "AggregateRoot",
        "ConcurrencyConflictError",
        "DomainInvariantViolationError",
        "Instant",
        "IntegrationEvent",
        "QueryHandler",
        "Range",
        "koine_max",
        "koine_min",
        "koine_sum",
    };

    private static readonly Regex IdentifierRegex = new(@"\b[A-Za-z_][A-Za-z0-9_]*\b", RegexOptions.Compiled);

    /// <summary>
    /// A code-only view of a module body: docstrings, string-literal text and <c>#</c> comments removed, so an
    /// identifier that appears only in prose or inside a string (<c>"Order not found"</c>, the text of an f-string)
    /// never drives an import (#2256). The expression parts of an f-string (<c>{...}</c>) are real code and stay.
    /// A single left-to-right scan, so a <c>#</c> or quote inside a string is never mistaken for a comment or a literal.
    /// </summary>
    private static string StripDocsAndComments(string body)
    {
        var sb = new StringBuilder(body.Length);
        var i = 0;
        while (i < body.Length)
        {
            var c = body[i];
            if (c == '#')
            {
                while (i < body.Length && body[i] != '\n')
                {
                    i++;
                }

                continue;
            }

            if (c is not ('"' or '\''))
            {
                sb.Append(c);
                i++;
                continue;
            }

            // A literal: a string prefix (`f`, `rf`, …) was already copied as an identifier, so look back for `f`.
            var triple = i + 2 < body.Length && body[i + 1] == c && body[i + 2] == c;
            var isF = i > 0 && (body[i - 1] is 'f' or 'F' || (i > 1 && body[i - 1] is 'r' or 'R' && body[i - 2] is 'f' or 'F'));
            var quote = triple ? new string(c, 3) : c.ToString();
            i += quote.Length;
            sb.Append(' ');
            while (i < body.Length && string.CompareOrdinal(body, i, quote, 0, quote.Length) != 0)
            {
                if (body[i] == '\\')
                {
                    i += 2;
                }
                else if (isF && body[i] == '{' && i + 1 < body.Length && body[i + 1] == '{')
                {
                    i += 2;
                }
                else if (isF && body[i] == '{')
                {
                    // Keep the replacement-field expression (nested braces balanced).
                    var depth = 0;
                    sb.Append(' ');
                    for (; i < body.Length; i++)
                    {
                        if (body[i] == '{')
                        {
                            depth++;
                            if (depth == 1)
                            {
                                continue;
                            }
                        }
                        else if (body[i] == '}' && --depth == 0)
                        {
                            i++;
                            break;
                        }

                        sb.Append(body[i]);
                    }
                }
                else
                {
                    i++;
                }
            }

            i += quote.Length;
        }

        return sb.ToString();
    }

    /// <summary>
    /// Wraps a rendered module body with its imports and a <c># &lt;auto-generated/&gt;</c> banner.
    /// The import set is derived from the identifiers (and a few token markers like <c>re.</c>,
    /// <c>field(</c>) that actually appear in the module's CODE — docstrings and <c>#</c> comments are
    /// stripped first so a type mentioned only in prose (e.g. <c>Range&lt;Instant&gt;</c> in a doc)
    /// never pulls in a spurious import. The same data-driven approach as the C# <c>UsingCollector</c>
    /// and the TS <c>Assemble</c>. Three deterministically-sorted blocks are emitted: stdlib, then the
    /// once-emitted <c>koine_runtime</c>, then local cross-type modules (absolute imports rooted at the
    /// output dir, never relative, never the module's own symbols).
    /// </summary>
    /// <param name="emit">The per-emit context carrying the type-location map used to resolve cross-type imports.</param>
    /// <param name="ns">The declaring namespace, used to determine THIS module's context for import resolution.</param>
    /// <param name="body">The rendered module body the imports are derived from and prepended to.</param>
    /// <param name="declaredName">The symbol this module declares, excluded from its own cross-type imports.</param>
    /// <param name="symbolContext">
    /// Optional per-symbol context override for cross-type import resolution. By default a symbol that
    /// exists in several contexts resolves to THIS module's context; an ACL translator instead needs
    /// each mapped type resolved against the context it was DECLARED in (a downstream type whose name
    /// collides with an upstream type must not silently shadow the upstream one). Maps the exported
    /// symbol name to the context whose copy should be imported.
    /// </param>
    private string Assemble(
        PyEmitContext emit, string ns, string body, string declaredName,
        IReadOnlyDictionary<string, string>? symbolContext = null)
    {
        // Scan a CODE-ONLY view: strip docstrings, then `#` comments, so prose never drives imports.
        var codeView = StripDocsAndComments(body);
        var present = new HashSet<string>(StringComparer.Ordinal);
        foreach (Match m in IdentifierRegex.Matches(codeView))
        {
            present.Add(m.Value);
        }

        var sb = new StringBuilder();
        sb.Append("# <auto-generated/>\n");
        sb.Append("from __future__ import annotations\n");

        var stdlib = new List<string>();

        // dataclasses: `from dataclasses import dataclass, field` when `field(` is used, else just
        // `dataclass`. Both come in one statement so emission stays a single deterministic line.
        var usesDataclass = present.Contains("dataclass");
        var usesField = codeView.Contains("field(");
        if (usesDataclass || usesField)
        {
            var names = new List<string>();
            if (usesDataclass)
            {
                names.Add("dataclass");
            }
            if (usesField)
            {
                names.Add("field");
            }
            stdlib.Add("from dataclasses import " + string.Join(", ", names));
        }

        if (present.Contains("datetime") || present.Contains("timezone"))
        {
            // `Instant` (datetime) and `now`-defaults need timezone-aware datetimes.
            var names = new List<string> { "datetime" };
            if (present.Contains("timezone"))
            {
                names.Add("timezone");
            }
            stdlib.Add("from datetime import " + string.Join(", ", names));
        }

        if (present.Contains("Decimal"))
        {
            stdlib.Add("from decimal import Decimal");
        }

        // `abc` exports (a domain service with an abstract seam is an `ABC`).
        var abcMod = new List<string>();
        if (present.Contains("ABC"))
        {
            abcMod.Add("ABC");
        }
        if (present.Contains("abstractmethod"))
        {
            abcMod.Add("abstractmethod");
        }
        if (abcMod.Count > 0)
        {
            stdlib.Add("from abc import " + string.Join(", ", abcMod));
        }

        // `collections.abc` exports both `Mapping` (Map<K,V> fields) and `Callable` (enum
        // match/switch handler parameters); collapse them into one deterministic import line.
        var abc = new List<string>();
        if (present.Contains("Callable"))
        {
            abc.Add("Callable");
        }
        if (present.Contains("Mapping"))
        {
            abc.Add("Mapping");
        }
        if (abc.Count > 0)
        {
            abc.Sort(StringComparer.Ordinal);
            stdlib.Add("from collections.abc import " + string.Join(", ", abc));
        }

        // `typing` exports: `Protocol` (repository/service contracts) and `TypeVar` (a smart enum's
        // generic `match` return). Collapse into one deterministic import line when both appear.
        var typing = new List<string>();
        if (present.Contains("Protocol"))
        {
            typing.Add("Protocol");
        }
        if (present.Contains("TypeVar"))
        {
            typing.Add("TypeVar");
        }
        if (typing.Count > 0)
        {
            typing.Sort(StringComparer.Ordinal);
            stdlib.Add("from typing import " + string.Join(", ", typing));
        }

        if (present.Contains("enum"))
        {
            stdlib.Add("import enum");
        }

        if (codeView.Contains("re.") && present.Contains("re"))
        {
            stdlib.Add("import re");
        }

        // The third-party `regex` module is emitted only when a `matches` guard opted into the
        // RegexMatchTimeoutMs bound (#794/#812): its `regex.search(..., timeout=…)` is the one Python
        // path with a per-call match timeout. The trailing note flags the opt-in dependency; it appears
        // only in modules that actually use the bounded form, so output stays byte-identical when unset.
        if (codeView.Contains("regex.") && present.Contains("regex"))
        {
            stdlib.Add("import regex  # third-party: `pip install regex` (required for the matches timeout)");
        }

        if (present.Contains("uuid"))
        {
            stdlib.Add("import uuid");
        }

        stdlib.Sort(StringComparer.Ordinal);
        foreach (var line in stdlib)
        {
            sb.Append(line).Append('\n');
        }

        // Runtime imports — a single `from koine_runtime import …` for the symbols present.
        var runtime = RuntimeSymbols.Where(present.Contains).OrderBy(s => s, StringComparer.Ordinal).ToList();
        if (runtime.Count > 0)
        {
            sb.Append("from ").Append(PyRuntime.ModuleName).Append(" import ").Append(string.Join(", ", runtime)).Append('\n');
        }

        // Local cross-type imports: any known user type that appears in the body and is NOT declared
        // by this module. A type shared across contexts resolves to THIS context's copy. Grouped per
        // module, modules sorted, symbols within a module sorted — fully deterministic.
        var thisContext = ContextOf(ns);
        var bySymbol = new Dictionary<string, List<PyTypeLocation>>(StringComparer.Ordinal);
        foreach (PyTypeLocation loc in emit.TypeLocations)
        {
            if (!bySymbol.TryGetValue(loc.ExportName, out List<PyTypeLocation>? list))
            {
                bySymbol[loc.ExportName] = list = new List<PyTypeLocation>();
            }
            list.Add(loc);
        }

        var imports = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (var (symbol, candidates) in bySymbol)
        {
            if (symbol == declaredName || !present.Contains(symbol))
            {
                continue;
            }
            // Prefer the symbol's declared-in context when one is supplied (ACL), else this module's
            // context — falling back to the first candidate when neither has a copy.
            var preferred = symbolContext is not null && symbolContext.TryGetValue(symbol, out var pc) ? pc : thisContext;
            PyTypeLocation chosen = candidates.FirstOrDefault(c => c.Context == preferred, candidates[0]);
            imports[symbol] = chosen.ModuleDotted;
        }

        foreach (var group in imports.GroupBy(kv => kv.Value).OrderBy(g => g.Key, StringComparer.Ordinal))
        {
            var symbols = group.Select(kv => kv.Key).OrderBy(s => s, StringComparer.Ordinal);
            sb.Append("from ").Append(group.Key).Append(" import ").Append(string.Join(", ", symbols)).Append('\n');
        }

        sb.Append('\n').Append('\n');
        sb.Append(body);
        if (!body.EndsWith('\n'))
        {
            sb.Append('\n');
        }
        return sb.ToString();
    }

    // ----------------------------------------------------------------------
    // Package __init__.py emission
    // ----------------------------------------------------------------------

    /// <summary>
    /// Emits an empty (header-only) <c>__init__.py</c> for every package directory implied by the
    /// emitted module paths, so the tree imports cleanly and mypy treats each directory as a package.
    /// Directories are collected from the already-emitted <c>.py</c> files (every ancestor folder of
    /// each module), then sorted for deterministic output.
    /// </summary>
    private static void EmitPackageInits(List<EmittedFile> files)
    {
        const string initBody = "# <auto-generated/>\n";

        var dirs = new SortedSet<string>(StringComparer.Ordinal);
        foreach (EmittedFile f in files)
        {
            if (!f.RelativePath.EndsWith(".py", StringComparison.Ordinal))
            {
                continue;
            }

            // Every ancestor directory of this module is a package (skip the output root itself —
            // `koine_runtime.py` lives there and should not be turned into a package).
            var slash = f.RelativePath.LastIndexOf('/');
            while (slash > 0)
            {
                dirs.Add(f.RelativePath[..slash]);
                slash = f.RelativePath.LastIndexOf('/', slash - 1);
            }
        }

        foreach (var dir in dirs)
        {
            files.Add(new EmittedFile($"{dir}/__init__.py", initBody));
        }
    }

    // ----------------------------------------------------------------------
    // Type-location map (typeName -> dotted import module + export name)
    // ----------------------------------------------------------------------

    private IReadOnlyList<PyTypeLocation> BuildTypeLocations(KoineModel model)
    {
        var locations = new List<PyTypeLocation>();
        ModelIndex index = new SemanticModel(model).Index;

        foreach (ContextNode ctx in model.Contexts)
        {
            // Aggregate-root entities emit at the context package root (no `entities/` subfolder, see
            // EmitEntity), so their recorded location must match — otherwise a cross-module importer
            // (e.g. the root's repository Protocol) would resolve a non-existent `entities/<root>`.
            var rootEntityNames = new HashSet<string>(
                ctx.AllTypeDecls().OfType<AggregateDecl>().Select(a => a.RootName), StringComparer.Ordinal);

            var idsHere = new HashSet<string>(StringComparer.Ordinal);
            foreach (TypeDecl type in ctx.AllTypeDecls())
            {
                var ns = ModelIndex.NamespaceOf(ctx.Name, type.ModulePath);
                if (index.IsSharedKernelType(type.Name))
                {
                    // Recorded once, from the owner, at the kernel package (#2120).
                    if (index.KernelOwnerOfType(type.Name) != ctx.Name)
                    {
                        continue;
                    }

                    ns = index.KernelNamespaceOfType(type.Name) ?? ns;
                }

                Record(locations, ctx.Name, type, ns, rootEntityNames);
                if (type is EntityDecl entity)
                {
                    // The branded ID type lives alongside value objects.
                    var idName = PythonNaming.ToPascalCase(entity.IdentityName);
                    locations.Add(new PyTypeLocation(ctx.Name, ModuleDottedFor(ns, KindFolder.ValueObjects, entity.IdentityName), idName));
                    idsHere.Add(entity.IdentityName);
                }
            }

            // Foreign *Id types referenced here but not owned by a local entity are materialized at
            // the context package root (value_objects/) — register their location so importers
            // resolve them. Mirrors the TS emitter's unowned-id registration.
            foreach (var idName in OrderedUnownedIds(ctx, index))
            {
                if (idsHere.Add(idName))
                {
                    var py = PythonNaming.ToPascalCase(idName);
                    locations.Add(new PyTypeLocation(ctx.Name, ModuleDottedFor(ctx.Name, KindFolder.ValueObjects, idName), py));
                }
            }
        }

        return locations;
    }

    private void Record(List<PyTypeLocation> locations, string context, TypeDecl type, string ns, IReadOnlySet<string> rootEntityNames)
    {
        switch (type)
        {
            case ValueObjectDecl vo:
                Add(locations, context, vo.Name, ns, KindFolder.ValueObjects);
                break;
            case EnumDecl en:
                Add(locations, context, en.Name, ns, KindFolder.Enums);
                break;
            // An aggregate-root entity is recorded at the context package root (KindFolder.Root) so
            // importers resolve `sales.order`, not `sales.entities.order`; non-root entities stay in
            // `entities/`. This MUST agree with EmitEntity's PathFor decision.
            case EntityDecl entity:
                Add(locations, context, entity.Name, ns,
                    rootEntityNames.Contains(entity.Name) ? KindFolder.Root : KindFolder.Entities);
                break;
            case EventDecl ev:
                Add(locations, context, ev.Name, ns, KindFolder.Events);
                break;
            case IntegrationEventDecl iev:
                Add(locations, context, iev.Name, ns, KindFolder.Events);
                break;
            // A read model's DTO is referenced by its queries' handler Protocols (and other
            // contexts); register it so the cross-module import resolves to read_models/.
            case ReadModelDecl rm:
                Add(locations, context, rm.Name, ns, KindFolder.ReadModels);
                break;
            // A query DTO may be referenced cross-module; register it in queries/.
            case QueryDecl q:
                Add(locations, context, q.Name, ns, KindFolder.Queries);
                break;
        }
    }

    private void Add(List<PyTypeLocation> locations, string context, string name, string ns, string kindFolder)
    {
        var py = PythonNaming.ToPascalCase(name);
        locations.Add(new PyTypeLocation(context, ModuleDottedFor(ns, kindFolder, name), py));
    }

    // ----------------------------------------------------------------------
    // Enum member map (member name -> owning enum), for translator qualification
    // ----------------------------------------------------------------------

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

    // ----------------------------------------------------------------------
    // Formatting helpers
    // ----------------------------------------------------------------------

    /// <summary>A member's doc plus a <c>.. deprecated::</c> note when it carries <c>@deprecated</c> (#2115).</summary>
    private static string? MemberDoc(Member m) =>
        m.Deprecated is null ? m.Doc : (m.Doc is null ? "" : m.Doc + "\n\n") + ".. deprecated:: " + m.Deprecated;

    /// <summary>
    /// Decorates the module's declared class with <c>@deprecated("reason")</c> (PEP 702; the
    /// <c>typing_extensions</c> backport, since the generated package targets Python 3.11) and imports it.
    /// Only modules of deprecated types change, so every other module stays byte-identical (#2115).
    /// </summary>
    private static EmittedFile ApplyDeprecated(EmittedFile file, string className, string reason)
    {
        var lines = file.Contents.Split('\n').ToList();
        var cls = lines.FindIndex(l => l.StartsWith("class " + className + "(", StringComparison.Ordinal)
                                    || l.StartsWith("class " + className + ":", StringComparison.Ordinal));
        if (cls < 0)
        {
            return file;
        }

        var top = cls;
        while (top > 0 && lines[top - 1].StartsWith('@'))
        {
            top--;
        }

        lines.Insert(top, "@deprecated(" + PyString(reason) + ")");
        var future = lines.FindIndex(l => l == "from __future__ import annotations");
        if (future < 0)
        {
            return file;
        }

        lines.Insert(future + 1, "from typing_extensions import deprecated");
        return file with { Contents = string.Join('\n', lines) };
    }

    private static string PyString(string s) =>
        "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"").Replace("\n", "\\n") + "\"";

    /// <summary>Renders a target-agnostic doc string as a Python triple-quoted docstring at <paramref name="indent"/>.</summary>
    private static void WriteDoc(StringBuilder sb, string? doc, string indent)
    {
        if (string.IsNullOrEmpty(doc))
        {
            return;
        }

        var lines = doc.Split('\n');
        if (lines.Length == 1)
        {
            var escaped = EscapeDoc(lines[0]);

            // A trailing `"` would abut the closing delimiter into `""""` — the tokenizer closes the
            // docstring after three quotes and is left with a dangling `"`, a module-level SyntaxError.
            // Promote it to the multi-line form (closing `"""` on its own line), the already-safe shape.
            if (escaped.EndsWith('"'))
            {
                sb.Append(indent).Append("\"\"\"").Append(escaped).Append('\n')
                    .Append(indent).Append("\"\"\"\n");
                return;
            }

            sb.Append(indent).Append("\"\"\"").Append(escaped).Append("\"\"\"\n");
            return;
        }

        sb.Append(indent).Append("\"\"\"").Append(EscapeDoc(lines[0])).Append('\n');
        for (var i = 1; i < lines.Length; i++)
        {
            sb.Append(indent).Append(EscapeDoc(lines[i])).Append('\n');
        }
        sb.Append(indent).Append("\"\"\"\n");
    }

    /// <summary>Escapes a backslash and a triple-quote run so a doc line can't break the docstring.</summary>
    private static string EscapeDoc(string line) =>
        line.Replace("\\", "\\\\").Replace("\"\"\"", "\\\"\\\"\\\"");

    /// <summary>A Python single-quoted string literal for an invariant rule message.</summary>
    private static string RuleLiteral(string rule) =>
        "\"" + rule.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
}
