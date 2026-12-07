using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// Orchestration support for <see cref="JavaEmitter"/>: the per-emit state threaded through the
/// construct emitters, the per-context package computation, the source-path layout, and the file
/// header/assemble step every construct emitter shares (each emits one public type per <c>.java</c>
/// file). The Java analogue of the Rust backend's <c>RustEmitter.Support.cs</c>, but laid out the Java
/// way: a package per bounded context (<c>&lt;base&gt;.&lt;context&gt;</c>) mapped to a directory
/// tree, and — because stdlib and runtime types are referenced fully qualified — a header with no
/// <c>import</c> bookkeeping at all, so the output always compiles. Later tasks (events, repositories)
/// extend this file rather than duplicate the plumbing.
/// </summary>
public sealed partial class JavaEmitter
{
    /// <summary>The four-space unit of Java indentation used throughout the construct emitters.</summary>
    internal const string Indent = "    ";

    /// <summary>
    /// The immutable per-emit state threaded through every construct emitter. Carries the model index and
    /// the demand-driven value-object operator needs (which VOs need a <c>plus</c> from a <c>sum</c> fold,
    /// which scalar types each is multiplied / divided by, and which plain binary <c>+</c>/<c>-</c> each
    /// participates in) so the value-object slice emits only the arithmetic methods the model actually uses
    /// and the translator lowers <c>+</c>/<c>-</c>/<c>*</c>/<c>/</c> on value objects to those method calls.
    /// One unified per-VO need model (#1126) exposes every signal — scalar factors, the <c>sum</c>-fold
    /// flag, the plain binary ops, and the precomputed <c>NeedsAdd</c> union — off a single analyzer entry.
    /// </summary>
    internal sealed record JavaEmitContext(
        ModelIndex Index,
        IReadOnlyDictionary<string, OperatorNeedsAnalyzer.ValueObjectOperatorNeeds> OperatorNeeds)
    {
        /// <summary>Per-type-file declaration spans awaiting source-map materialization (#2194).</summary>
        public List<(int Index, SourceSpan Span, string Context)> SourceMaps { get; } = new();

        /// <summary>Indices of event files, which stay in the context package when their declaration sits in a module (#2189).</summary>
        public HashSet<int> EventFiles { get; } = new();
    }

    // ----------------------------------------------------------------------
    // Package / path / file assembly
    // ----------------------------------------------------------------------

    /// <summary>
    /// The Java package a bounded context's types live in: the configured remap for the (lowercased)
    /// context name if one is present, else <c>&lt;base&gt;.&lt;context&gt;</c> (e.g. base
    /// <c>koine.generated</c> + context <c>Billing</c> → <c>koine.generated.billing</c>).
    /// </summary>
    private string PackageFor(string context) => PackageForLayer(context, JavaLayer.Domain);

    /// <summary>
    /// <see cref="PackageFor(string)"/> for a given layer. Under the opt-in layer-first layout (#2193) the
    /// layer is the root, inserted just before the context segment (<c>koine.generated.billing</c> →
    /// <c>koine.generated.domain.billing</c> / <c>koine.generated.infrastructure.billing</c>; a remapped
    /// <c>com.acme.billing</c> → <c>com.acme.domain.billing</c>); otherwise the layer is ignored.
    /// </summary>
    private string PackageForLayer(string context, JavaLayer layer)
    {
        var package = ContextPackage(context);
        var segment = layer switch
        {
            JavaLayer.Infrastructure => "infrastructure",
            JavaLayer.Application => "application",
            JavaLayer.Api => "api",
            JavaLayer.Realtime => "realtime",
            _ => "domain",
        };
        if (!_options.LayerFirst)
        {
            // The application/api/realtime layers (#2188, #2191, #2192) get their own `<context>.<layer>`
            // sub-package, so their types never share a package with the domain types they orchestrate. A
            // `module` of the same name already owns that sub-package, so the layer steps aside to
            // `<layer>layer` rather than mixing its types into the module's (#2267 follow-up).
            if (layer is JavaLayer.Domain or JavaLayer.Infrastructure)
            {
                return package;
            }

            while (_moduleHeads is not null && _moduleHeads.TryGetValue(context, out var heads) && heads.Contains(segment))
            {
                segment += "layer";
            }

            return package + "." + segment;
        }

        var cut = package.LastIndexOf('.');
        if (!_options.PackageMap.ContainsKey(context.ToLowerInvariant())
            && package.StartsWith(_options.BasePackage + ".", StringComparison.Ordinal))
        {
            // Not remapped: the layer always follows the base package, whatever the context segment looks like.
            cut = _options.BasePackage.Length;
        }
        else if (context.EndsWith(KernelSuffix, StringComparison.Ordinal) && cut > 0)
        {
            // `<base>.lo__hi.kernel`: the layer goes before the `lo__hi` pair segment.
            cut = package.LastIndexOf('.', cut - 1);
        }

        return cut < 0 ? segment + "." + package : package[..cut] + "." + segment + package[cut..];
    }

    private string ContextPackage(string context) =>
        context.EndsWith(KernelSuffix, StringComparison.Ordinal)
            // A shared-kernel namespace (`Lo__Hi.Kernel`, ModelIndex.KernelNamespaceOf) keeps its `__`
            // pair separator: <base>.lo__hi.kernel.
            ? $"{_options.BasePackage}.{context[..^KernelSuffix.Length].ToLowerInvariant()}.kernel"
            : _options.PackageMap.TryGetValue(context.ToLowerInvariant(), out var mapped)
                ? mapped
                : $"{_options.BasePackage}.{JavaNaming.Package(context)}";

    private const string KernelSuffix = ".Kernel";

    // java.lang types a domain type could share a simple name with. An infrastructure file imports its
    // domain package on demand, and two on-demand imports of one simple name are ambiguous, so a clash
    // gets a single-type import (which shadows java.lang) next to the wildcard.
    private static readonly HashSet<string> JavaLangNames = new(StringComparer.Ordinal)
    {
        "Appendable", "AutoCloseable", "Boolean", "Byte", "CharSequence", "Character", "Class", "ClassLoader",
        "Cloneable", "Comparable", "Double", "Enum", "Error", "Exception", "Float", "Integer", "Iterable", "Long",
        "Math", "Module", "Number", "Object", "Package", "Process", "ProcessBuilder", "Readable", "Record",
        "Runnable", "Runtime", "RuntimeException", "Short", "StackWalker", "StrictMath", "String", "StringBuffer",
        "StringBuilder", "System", "Thread", "ThreadLocal", "Throwable", "Void", "Override", "Deprecated",
    };

    private void ImportClashingDomainTypes(List<EmittedFile> files)
    {
        var domainByPackage = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var file in files)
        {
            if (!file.RelativePath.EndsWith(".java", StringComparison.Ordinal) || IsRuntimeFile(file.RelativePath)
                || PackageLine.Match(file.Contents) is not { Success: true } pkg)
            {
                continue;
            }

            var stem = file.RelativePath[(file.RelativePath.LastIndexOf('/') + 1)..^".java".Length];
            if (JavaLangNames.Contains(stem))
            {
                if (!domainByPackage.TryGetValue(pkg.Groups[1].Value, out var names))
                {
                    domainByPackage[pkg.Groups[1].Value] = names = new List<string>();
                }

                names.Add(stem);
            }
        }

        if (domainByPackage.Count == 0)
        {
            return;
        }

        for (var i = 0; i < files.Count; i++)
        {
            // Last import first, so the earlier match offsets stay valid as lines are inserted.
            foreach (var import in ImportLine.Matches(files[i].Contents).Reverse())
            {
                if (!domainByPackage.TryGetValue(import.Groups[1].Value, out var clashes))
                {
                    continue;
                }

                var own = files[i].RelativePath[(files[i].RelativePath.LastIndexOf('/') + 1)..^".java".Length];
                var extra = string.Concat(clashes.Where(c => c != own).OrderBy(c => c, StringComparer.Ordinal)
                    .Select(c => "import " + import.Groups[1].Value + "." + c + ";\n"));
                if (extra.Length > 0)
                {
                    var at = import.Index + import.Length;
                    files[i] = files[i] with { Contents = files[i].Contents.Insert(at + 1, extra) };
                }
            }
        }
    }

    private static readonly System.Text.RegularExpressions.Regex ImportLine =
        new(@"^import ([\w.]+)\.\*;$", System.Text.RegularExpressions.RegexOptions.Multiline | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Moves the files appended since <paramref name="start"/> (one shared-kernel value object or enum, R14.2)
    /// out of its owning context's package into the dedicated kernel package: the path directory and the
    /// <c>package</c> declaration both change, nothing else.
    /// </summary>
    private void RelocateToKernel(List<EmittedFile> files, int start, string context, string kernelNamespace) =>
        Relocate(files, start, PackageFor(context), PackageFor(kernelNamespace), keep: null);

    /// <summary>
    /// Moves the files appended since <paramref name="start"/> (one <c>module</c> declaration, issue #2189) into
    /// its <c>&lt;context package&gt;.&lt;module&gt;</c> sub-package, except the files in <paramref name="keep"/> —
    /// an aggregate's events, which stay beside the context's sealed <c>DomainEvent</c>.
    /// </summary>
    private void RelocateToModule(List<EmittedFile> files, int start, string context, string suffix, IReadOnlySet<int> keep) =>
        Relocate(files, start, PackageFor(context), PackageFor(context) + suffix, keep);

    private static void Relocate(List<EmittedFile> files, int start, string from, string to, IReadOnlySet<int>? keep)
    {
        for (var i = start; i < files.Count; i++)
        {
            if (keep?.Contains(i) == true)
            {
                continue;
            }

            var file = files[i];
            files[i] = file with
            {
                RelativePath = to.Replace('.', '/') + file.RelativePath[from.Length..],
                Contents = file.Contents.Replace("package " + from + ";", "package " + to + ";", StringComparison.Ordinal),
            };
        }
    }

    /// <summary>
    /// Module sub-packages (issue #2189): every file of a context split across <c>module</c> sub-packages
    /// star-imports the context's other packages, so the bare same-context references the construct emitters
    /// write keep resolving across the module boundary. A context without modules is left byte-identical.
    /// </summary>
    private void ImportModulePackages(KoineModel model, ModelIndex index, List<EmittedFile> files)
    {
        foreach (ContextNode ctx in model.Contexts)
        {
            var root = PackageFor(ctx.Name);
            var visible = ctx.Types
                .Select(t => JavaTypeMapper.ModuleSuffix(index, ctx.Name, t.Name))
                .Where(suffix => suffix.Length > 0)
                .Select(suffix => root + suffix)
                .Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .Prepend(root)
                .ToList();
            if (visible.Count == 1)
            {
                continue;
            }

            var owned = new HashSet<string>(visible, StringComparer.Ordinal)
            {
                PackageForLayer(ctx.Name, JavaLayer.Infrastructure),
                PackageForLayer(ctx.Name, JavaLayer.Application),
                PackageForLayer(ctx.Name, JavaLayer.Api),
                PackageForLayer(ctx.Name, JavaLayer.Realtime),
            };
            for (var i = 0; i < files.Count; i++)
            {
                var contents = files[i].Contents;
                if (PackageLine.Match(contents) is not { Success: true } pkg || !owned.Contains(pkg.Groups[1].Value))
                {
                    continue;
                }

                var imports = string.Concat(visible
                    .Where(p => p != pkg.Groups[1].Value && !contents.Contains("import " + p + ".*;", StringComparison.Ordinal))
                    .Select(p => "import " + p + ".*;\n"));
                if (imports.Length == 0)
                {
                    continue;
                }

                // After `package …;\n\n`: appended to an existing import block, or opening one followed by a blank line.
                var at = pkg.Index + pkg.Length + 2;
                var tail = "\n";
                while (contents.AsSpan(at).StartsWith("import ", StringComparison.Ordinal))
                {
                    at = contents.IndexOf('\n', at) + 1;
                    tail = "";
                }

                files[i] = files[i] with { Contents = contents.Insert(at, imports + tail) };
            }
        }
    }

    /// <summary>
    /// The source path for a top-level type: the package's dot segments become directories and the Java
    /// type name is the file stem (e.g. package <c>koine.generated.billing</c> + type <c>Money</c> →
    /// <c>koine/generated/billing/Money.java</c>). <paramref name="javaTypeName"/> is the already-cased
    /// Java type name, so it matches the public type declared inside.
    /// </summary>
    private static string FilePathFor(string package, string javaTypeName) =>
        package.Replace('.', '/') + "/" + javaTypeName + ".java";

    /// <summary>
    /// Wraps a rendered type body in its file header — the <c>// &lt;auto-generated/&gt;</c> banner and the
    /// <c>package</c> declaration — and guarantees a trailing newline. No <c>import</c> lines are needed:
    /// stdlib types (<see cref="JavaTypeMapper"/>) and the runtime <c>koine.runtime.DomainException</c>
    /// are all referenced fully qualified, so the assembled file always compiles. The extension point
    /// later tasks reuse for every construct they emit.
    /// </summary>
    private static string Assemble(string package, string body, params string[] imports)
    {
        var sb = new StringBuilder();
        sb.Append("// <auto-generated/>\n");
        sb.Append("package ").Append(package).Append(";\n\n");
        if (imports.Length > 0)
        {
            // Layer-first (#2193): an infrastructure file sits in its own package but names its context's
            // domain types bare, so it imports them on demand (its own declarations still win).
            foreach (var import in imports)
            {
                sb.Append("import ").Append(import).Append(".*;\n");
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
    /// Assembles a single per-type Java source file for <paramref name="context"/>: computes the package,
    /// the file path, and prepends the header/package to <paramref name="body"/>. Every construct emitter
    /// funnels through here so the layout stays uniform across value objects, enums, entities, and events.
    /// </summary>
    private EmittedFile TypeFile(string context, string javaTypeName, string body, JavaLayer layer = JavaLayer.Domain)
    {
        var package = PackageForLayer(context, layer);
        string[] imports = layer switch
        {
            JavaLayer.Infrastructure when _options.LayerFirst => [PackageFor(context)],
            JavaLayer.Application or JavaLayer.Realtime => [PackageFor(context)],
            // The routes name both the domain types they decode and the application requests/handlers they call.
            JavaLayer.Api => [PackageFor(context), PackageForLayer(context, JavaLayer.Application)],
            _ => [],
        };
        return new EmittedFile(FilePathFor(package, javaTypeName), Assemble(package, body, imports));
    }

    // ----------------------------------------------------------------------
    // Shared formatting helpers
    // ----------------------------------------------------------------------

    /// <summary>Renders a target-agnostic doc string as a Java <c>/** … */</c> Javadoc block at <paramref name="indent"/> (a no-op when empty).</summary>
    internal static void WriteJavadoc(StringBuilder sb, string? doc, string indent)
    {
        if (string.IsNullOrEmpty(doc))
        {
            return;
        }

        sb.Append(indent).Append("/**\n");
        // A `*/` anywhere in the text would close the comment early and leave the rest of it as stray
        // source — a hard `javac` error. It cannot appear in a doc comment the modeller wrote (the lexer
        // would not produce one), but Phase 2's policy sketches interpolate TRANSLATED EXPRESSIONS, which
        // can carry an arbitrary string literal. Neutralize it with the HTML entity for `/`, which renders
        // identically in the generated Javadoc.
        foreach (var line in doc.Replace("*/", "*&#47;", StringComparison.Ordinal).Split('\n'))
        {
            sb.Append(indent).Append(" *");
            if (line.Length > 0)
            {
                sb.Append(' ').Append(line);
            }

            sb.Append('\n');
        }

        sb.Append(indent).Append(" */\n");
    }

    /// <summary>
    /// <see cref="WriteJavadoc(StringBuilder, string?, string)"/> for a possibly <c>@deprecated</c>
    /// declaration (R15.1): the reason becomes a Javadoc <c>@deprecated</c> tag and the declaration also
    /// carries the <c>@Deprecated</c> annotation (the Java analogue of C#'s <c>[Obsolete]</c>), so
    /// <c>javac</c> flags its uses. With no reason this is exactly the plain overload.
    /// </summary>
    internal static void WriteJavadoc(StringBuilder sb, string? doc, string indent, string? deprecated)
    {
        if (string.IsNullOrEmpty(deprecated))
        {
            WriteJavadoc(sb, doc, indent);
            return;
        }

        var tag = "@deprecated " + deprecated.Replace('\n', ' ');
        WriteJavadoc(sb, string.IsNullOrEmpty(doc) ? tag : doc + "\n" + tag, indent);
        sb.Append(indent).Append("@Deprecated\n");
    }

    /// <summary>A record component declaration (<c>Type name</c>), annotated <c>@Deprecated</c> when the member is.</summary>
    internal static string ComponentDecl(Member m, JavaTypeMapper typeMapper) =>
        (string.IsNullOrEmpty(m.Deprecated) ? "" : "@Deprecated ")
        + typeMapper.Map(m.Type) + " " + JavaNaming.Member(m.Name);

    /// <summary>Renders <paramref name="raw"/> as a Java double-quoted string literal (escaping backslash, quote, and the C0 whitespace escapes).</summary>
    internal static string JavaStringLiteral(string raw)
    {
        var sb = new StringBuilder(raw.Length + 2);
        sb.Append('"');
        foreach (var c in raw)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default: sb.Append(c); break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }
}
