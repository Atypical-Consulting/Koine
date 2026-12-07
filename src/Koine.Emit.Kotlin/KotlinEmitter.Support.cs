using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// Orchestration support for <see cref="KotlinEmitter"/>: the per-emit state threaded through the construct
/// emitters, the per-context package computation, the source-path layout, and the file header/assemble step
/// every construct emitter shares (each emits one top-level type per <c>.kt</c> file). The Kotlin analogue of
/// the Java backend's <c>JavaEmitter.Support.cs</c> — a package per bounded context
/// (<c>&lt;base&gt;.&lt;context&gt;</c>) mapped to a directory tree, and — because JDK / runtime types are
/// referenced fully qualified and Kotlin's own <c>List</c>/<c>Set</c>/<c>Map</c> are auto-imported — a header
/// with no <c>import</c> bookkeeping at all, so the output always compiles. Later tasks (events,
/// repositories, context extras) extend this file rather than duplicate the plumbing.
/// </summary>
public sealed partial class KotlinEmitter
{
    /// <summary>The four-space unit of Kotlin indentation used throughout the construct emitters.</summary>
    internal const string Indent = "    ";

    /// <summary>
    /// The immutable per-emit state threaded through every construct emitter. Carries the model index, the
    /// demand-driven value-object operator needs (which VOs need a <c>plus</c> from a <c>sum</c> fold or a
    /// plain <c>+</c>/<c>-</c>, which scalar types each is multiplied / divided by) so the value-object slice
    /// emits only the arithmetic operators the model actually uses, and an enum-member → owning-enum map that
    /// disambiguates a bare reference to a member shared across enums. One unified per-VO need model (#1126)
    /// exposes every signal — scalar factors, the <c>sum</c>-fold flag, the plain binary ops, and the
    /// precomputed <c>NeedsAdd</c> union — off a single analyzer entry.
    /// </summary>
    internal sealed record KotlinEmitContext(
        ModelIndex Index,
        IReadOnlyDictionary<string, OperatorNeedsAnalyzer.ValueObjectOperatorNeeds> OperatorNeeds,
        IReadOnlyDictionary<string, string> EnumMemberToType,
        IReadOnlySet<EntityDecl>? VersionedRoots = null,
        IReadOnlyDictionary<string, IReadOnlyList<string>>? ContextPackages = null);

    // ----------------------------------------------------------------------
    // Package / path / file assembly
    // ----------------------------------------------------------------------

    /// <summary>
    /// The Kotlin package a bounded context's types live in: the configured remap for the (lowercased)
    /// context name if one is present, else <c>&lt;base&gt;.&lt;context&gt;</c> (e.g. base
    /// <c>koine.generated</c> + context <c>Billing</c> → <c>koine.generated.billing</c>). Each segment is
    /// backtick-escaped when it collides with a Kotlin hard keyword (a context named <c>object</c> →
    /// <c>koine.generated.`object`</c>), so the emitted <c>package</c> declaration and every cross-context
    /// type qualification (<see cref="KotlinTypeMapper"/>, which consumes this same method) are valid Kotlin
    /// and byte-for-byte identical. The single source of the qualified package: the <c>package</c> line and
    /// the qualification never diverge. The <em>file path</em> (<see cref="FilePathFor"/>) strips the
    /// backticks back off — a directory name carries no backticks. A user <see cref="PackageMap"/> override
    /// is assumed already-valid and returned verbatim.
    /// </summary>
    private string PackageFor(string context)
    {
        if (_options.PackageMap.TryGetValue(context.ToLowerInvariant(), out var mapped))
        {
            return _options.LayerFirst ? mapped + "." + DomainLayer : mapped;
        }

        // Escape per segment: only a keyword segment gets backticks, and the base package's own segments
        // (a user could configure `com.when.app`) are escaped by the same rule.
        return $"{EscapedBasePackage()}.{KotlinNaming.ToPackageSegmentEscaped(context)}";
    }

    /// <summary>The layer package segment domain types live under with the layer-first layout (issue #2216).</summary>
    private const string DomainLayer = "domain";

    /// <summary>
    /// The base package, with the <c>domain</c> layer segment appended under the layer-first layout
    /// (<c>koine.generated</c> → <c>koine.generated.domain</c>), so every default package reads
    /// <c>&lt;base&gt;.domain.&lt;context&gt;</c>. A remapped context package gets the layer as a trailing segment
    /// instead (<c>com.acme.billing</c> → <c>com.acme.billing.domain</c>).
    /// </summary>
    private string EscapedBasePackage()
    {
        var basePackage = string.Join('.', _options.BasePackage.Split('.').Select(KotlinNaming.EscapeIdentifier));
        return _options.LayerFirst ? basePackage + "." + DomainLayer : basePackage;
    }

    /// <summary>
    /// The package a declared type lives in (issues #2208, #2210): a shared-kernel type goes to its dedicated
    /// <c>&lt;base&gt;.&lt;a__b&gt;.kernel</c> package, a <c>module</c> type to <c>&lt;context package&gt;.&lt;module&gt;</c>, and
    /// everything else to the context package. Events stay in the context package whatever their module: the
    /// per-context <c>sealed interface DomainEvent</c> they implement requires one package in Kotlin.
    /// </summary>
    private string PackageOfType(ModelIndex index, string owner, string typeName)
    {
        var found = index.TryGetDecl(owner, typeName, out TypeDecl decl);
        if (found && decl is EventDecl or IntegrationEventDecl)
        {
            return PackageFor(owner);
        }

        if (index.KernelNamespaceOfType(typeName) is { } kernelNamespace)
        {
            return EscapedBasePackage() + "." + string.Join('.', kernelNamespace.Split('.').Select(seg => KotlinNaming.EscapeIdentifier(seg.ToLowerInvariant())));
        }

        return found ? PackageOfDecl(index, owner, decl) : PackageFor(owner);
    }

    /// <summary>The module sub-package of a declared type (the context package for a non-module type or an event).</summary>
    private string PackageOfDecl(ModelIndex index, string context, TypeDecl decl) =>
        decl is EventDecl or IntegrationEventDecl
            ? PackageFor(context)
            : index.KernelNamespaceOfType(decl.Name) is not null
                ? PackageOfType(index, context, decl.Name)
                : decl.ModulePath.Count == 0
                    ? PackageFor(context)
                    : PackageFor(context) + "." + string.Join('.', decl.ModulePath.Select(KotlinNaming.ToPackageSegmentEscaped));

    /// <summary>
    /// For each context whose types span more than one package (module sub-packages, or shared-kernel types homed
    /// in a kernel package), the packages every one of its files star-imports so unqualified same-context
    /// references keep resolving. Contexts with a single package are absent, so their output is unchanged.
    /// </summary>
    private IReadOnlyDictionary<string, IReadOnlyList<string>> ContextPackagesOf(KoineModel model, ModelIndex index)
    {
        var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        foreach (ContextNode ctx in model.Contexts)
        {
            var packages = new SortedSet<string>(StringComparer.Ordinal) { PackageFor(ctx.Name) };
            foreach (TypeDecl type in ctx.AllTypeDecls())
            {
                if (index.IsSharedKernelType(type.Name) && index.KernelOwnerOfType(type.Name) != ctx.Name)
                {
                    continue;
                }

                packages.Add(PackageOfDecl(index, ctx.Name, type));
            }

            if (packages.Count > 1)
            {
                result[ctx.Name] = packages.ToList();
            }
        }

        return result;
    }

    /// <summary>A type mapper whose cross-context qualification understands module and kernel packages.</summary>
    private KotlinTypeMapper NewTypeMapper(ModelIndex index, string context) =>
        new(index, context, PackageFor, (owner, name) => PackageOfType(index, owner, name));

    /// <summary>
    /// The source path for a top-level type: the package's dot segments become directories and the Kotlin
    /// type name is the file stem (e.g. package <c>koine.generated.billing</c> + type <c>Money</c> →
    /// <c>koine/generated/billing/Money.kt</c>). <paramref name="kotlinTypeName"/> is the already-cased Kotlin
    /// type name, so it matches the top-level type declared inside. Any backticks that
    /// <see cref="PackageFor"/> put on a keyword segment are stripped first: they are Kotlin source syntax,
    /// so a context named <c>object</c> still lands under the raw <c>object/</c> directory.
    /// </summary>
    private static string FilePathFor(string package, string kotlinTypeName) =>
        package.Replace("`", "", StringComparison.Ordinal).Replace('.', '/') + "/" + kotlinTypeName + ".kt";

    /// <summary>
    /// Wraps a rendered type body in its file header — the <c>// &lt;auto-generated/&gt;</c> banner and the
    /// <c>package</c> declaration (no semicolon) — and guarantees a trailing newline. No <c>import</c> lines
    /// are needed: JDK types (<see cref="KotlinTypeMapper"/>) and the runtime <c>koine.runtime.*</c> are
    /// referenced fully qualified, and Kotlin's collection types are auto-imported. The extension point later
    /// tasks reuse for every construct they emit.
    /// </summary>
    private static string Assemble(string package, string body, IReadOnlyList<string>? imports = null)
    {
        var sb = new StringBuilder();
        sb.Append("// <auto-generated/>\n");
        sb.Append("package ").Append(package).Append("\n\n");
        if (imports is { Count: > 0 })
        {
            foreach (var import in imports)
            {
                sb.Append("import ").Append(import).Append(".*\n");
            }

            sb.Append('\n');
        }

        sb.Append(body);
        if (!body.EndsWith('\n'))
        {
            sb.Append('\n');
        }

        return sb.ToString();
    }

    /// <summary>
    /// Assembles a single per-type Kotlin source file for <paramref name="context"/>: computes the package, the
    /// file path, and prepends the header/package to <paramref name="body"/>. Every construct emitter funnels
    /// through here so the layout stays uniform across value objects, enums, entities, and events.
    /// </summary>
    private EmittedFile TypeFile(KotlinEmitContext emit, string context, string kotlinTypeName, string body, TypeDecl? decl = null)
    {
        var package = decl is null ? PackageFor(context) : PackageOfDecl(emit.Index, context, decl);
        return new EmittedFile(FilePathFor(package, kotlinTypeName), Assemble(package, body, ImportsFor(emit, context, package)));
    }

    /// <summary>
    /// The star imports a file needs to see the rest of its bounded context: a context whose types are split
    /// across module sub-packages (or that homes shared-kernel types in a kernel package) keeps every
    /// unqualified same-context reference resolving by importing its sibling packages. Empty (so the output is
    /// byte-identical) for a context with a single package.
    /// </summary>
    private static IReadOnlyList<string> ImportsFor(KotlinEmitContext emit, string context, string ownPackage) =>
        emit.ContextPackages is not null && emit.ContextPackages.TryGetValue(context, out var packages)
            ? packages.Where(p => !string.Equals(p, ownPackage, StringComparison.Ordinal)).ToList()
            : Array.Empty<string>();

    // ----------------------------------------------------------------------
    // Shared formatting helpers
    // ----------------------------------------------------------------------

    /// <summary>Renders a target-agnostic doc string as a Kotlin <c>/** … */</c> KDoc block at <paramref name="indent"/> (a no-op when empty).</summary>
    internal static void WriteKdoc(StringBuilder sb, string? doc, string indent)
    {
        if (string.IsNullOrEmpty(doc))
        {
            return;
        }

        sb.Append(indent).Append("/**\n");
        foreach (var line in doc.Split('\n'))
        {
            sb.Append(indent).Append(" *");
            if (line.Length > 0)
            {
                // Neutralize an embedded `*/` so a doc string containing it can't close the KDoc block early
                // (leaving the tail as stray tokens in declaration position).
                sb.Append(' ').Append(line.Replace("*/", "* /", StringComparison.Ordinal));
            }

            sb.Append('\n');
        }

        sb.Append(indent).Append(" */\n");
    }

    /// <summary>Writes <c>@Deprecated("reason")</c> at <paramref name="indent"/> for a <c>@deprecated</c> declaration (a no-op when not deprecated).</summary>
    internal static void WriteDeprecated(StringBuilder sb, string? reason, string indent)
    {
        if (reason is not null)
        {
            sb.Append(indent).Append("@Deprecated(").Append(KotlinStringLiteral(reason)).Append(")\n");
        }
    }

    /// <summary>Renders <paramref name="raw"/> as a Kotlin double-quoted string literal (escaping backslash, quote, <c>$</c>, and the C0 whitespace escapes).</summary>
    internal static string KotlinStringLiteral(string raw)
    {
        var sb = new StringBuilder(raw.Length + 2);
        sb.Append('"');
        foreach (var c in raw)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '$': sb.Append("\\$"); break; // Kotlin string templates: `$` must be escaped in a literal.
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c); break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }

    /// <summary>
    /// Builds the enum-member → owning-enum-type map: a member name maps to its enum only when exactly one
    /// enum in the model declares it, so the expression translator can qualify a bare member reference
    /// (<c>Draft</c> → <c>OrderStatus.Draft</c>) without ambiguity. Members shared across two enums are left
    /// out (the translator falls back to the field-type hint).
    /// </summary>
    private static IReadOnlyDictionary<string, string> BuildEnumMemberMap(KoineModel model)
    {
        var owners = new Dictionary<string, string?>(StringComparer.Ordinal);
        foreach (EnumDecl e in model.Contexts.SelectMany(c => c.AllTypeDecls()).OfType<EnumDecl>())
        {
            foreach (EnumMember m in e.Members)
            {
                owners[m.Name] = owners.ContainsKey(m.Name) ? null : e.Name;
            }
        }

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (member, owner) in owners)
        {
            if (owner is not null)
            {
                map[member] = owner;
            }
        }

        return map;
    }
}
