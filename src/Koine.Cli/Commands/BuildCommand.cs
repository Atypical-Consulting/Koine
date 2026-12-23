using System.Collections.Frozen;
using System.ComponentModel;
using Koine.Cli.Infrastructure;
using Koine.Compiler;
using Koine.Compiler.Emit.Glossary;
using Koine.Compiler.Services;
using Spectre.Console.Cli;

namespace Koine.Cli.Commands;

/// <summary>Flags for <c>build</c> (and, via <see cref="WatchSettings"/>, <c>watch</c>).</summary>
internal class BuildSettings : CommandSettings
{
    [CommandArgument(0, "<path>")]
    [Description("The .koi file or directory to compile (a directory is compiled as one model).")]
    public string Path { get; init; } = "";

    [CommandOption("--target <TARGET>")]
    [Description("Output target: csharp (default), typescript, python, php, rust, glossary, docs, asyncapi, or openapi.")]
    public string? Target { get; init; }

    [CommandOption("--out <DIR>")]
    [Description("Directory to write generated files into; omit to only parse/validate.")]
    public string? Out { get; init; }

    [CommandOption("--glossary <FILE>")]
    [Description("Also write a Markdown glossary to this file (independent of --target).")]
    public string? Glossary { get; init; }

    [CommandOption("--docs <DIR>")]
    [Description("Also write living documentation (Mermaid-in-Markdown) to this directory (independent of --target).")]
    public string? Docs { get; init; }

    [CommandOption("--config <FILE>")]
    [Description("Read defaults (target/out) from this koine.config instead of discovering one.")]
    public string? Config { get; init; }

    [CommandOption("--warnings-as-errors")]
    [Description("Promote every warning to an error (after any diagnostics.<CODE> config override).")]
    public bool WarningsAsErrors { get; init; }

    [CommandOption("--strict-target")]
    [Description("Fail the build when the chosen target cannot emit a construct the model uses (or an option it was given): KOI1701 becomes an error instead of a warning.")]
    public bool StrictTarget { get; init; }

    [CommandOption("--source-maps")]
    [Description("Emit source-map debug info linking generated code back to the .koi source (C# #line directives; TypeScript *.ts.map sidecars).")]
    public bool SourceMaps { get; init; }

    [CommandOption("--reference-only")]
    [Description("Emit a reference-assembly-style contract surface: all type/member signatures, interfaces and contracts, with implementation bodies stripped to stubs.")]
    public bool ReferenceOnly { get; init; }

    [CommandOption("--layers <LAYERS>")]
    [Description("Comma-separated C# layers to emit: domain (default), application, infrastructure, api (ASP.NET endpoints; implies application), realtime (SignalR hub + domain-event broadcaster; implies application and --app-dispatch-events). Opt-in layers imply domain. Omit for the default domain-only output.")]
    public string? Layers { get; init; }

    [CommandOption("--app-mediatr")]
    [Description("Application layer: emit the MediatR request/handler shape with validation + transaction pipeline behaviors (default: plain handlers).")]
    public bool AppMediatr { get; init; }

    [CommandOption("--app-mapping <MODE>")]
    [Description("Application layer: DTO/read-model mapping strategy, plain (default) or mapperly.")]
    public string? AppMapping { get; init; }

    [CommandOption("--app-handler-result <MODE>")]
    [Description("Application layer: what a command handler returns, void (default), aggregate (the loaded, mutated aggregate root), or readModel (a read-model projection of it; falls back to the aggregate when the root has no read model).")]
    public string? AppHandlerResult { get; init; }

    [CommandOption("--app-not-found <MODE>")]
    [Description("Application layer: how a handler treats a missing aggregate, throw (default), nullable (return null, e.g. for a 404), or result (return a Result<T>). Also applies to by-identity query handlers.")]
    public string? AppNotFound { get; init; }

    [CommandOption("--app-dispatch-events")]
    [Description("Application layer: dispatch each domain event an aggregate recorded after the transaction commits, via the emitted IDomainEventDispatcher contract (you supply the implementation).")]
    public bool AppDispatchEvents { get; init; }

    [CommandOption("--regex-match-timeout-ms <MS>")]
    [Description("Override the C# regex match timeout (ms) for this invocation; wins over targets.csharp.regexMatchTimeoutMs. Must be a positive integer.")]
    public string? RegexMatchTimeoutMs { get; init; }

    [CommandOption("--layout <VALUE>")]
    [Description("C# file layout: filePerType (default) or layerFirst (top-level Domain/, Application/, Infrastructure/, Api/ folders). Wins over targets.csharp.layout.")]
    public string? Layout { get; init; }

    [CommandOption("--realtime-broadcast-all")]
    [Description("Realtime layer: send a domain event that carries no identity of its aggregate root to every client (Clients.All). Off by default: such an event is not broadcast. Same as targets.csharp.realtime.broadcastAll = true.")]
    public bool RealtimeBroadcastAll { get; init; }

    [CommandOption("--force-overwrite")]
    [Description("Replace top-level folders in --out/--docs that Koine's .koine-output.json manifest never recorded (refused by default, so a hand-written folder is never overwritten).")]
    public bool ForceOverwrite { get; init; }

    [CommandOption("--emit-arch-test")]
    [Description("Also emit a layer-boundary architecture test (Tests/LayerBoundaryTests.cs). Requires --layout layerFirst.")]
    public bool EmitArchTest { get; init; }

    /// <summary>
    /// Resolves the flags against a <c>koine.config</c> (explicit <c>--config</c>, or one
    /// discovered beside the input): an explicit flag wins, then <c>targets.&lt;t&gt;.out</c>,
    /// then the flat <c>out</c>; <c>--target</c> defaults to <c>csharp</c> (R16.1). Returns
    /// <c>false</c> with an <paramref name="error"/> when an explicit <c>--config</c> is missing.
    /// </summary>
    public bool TryResolve(out BuildPlan plan, out string? error)
    {
        plan = default;
        error = null;

        KoineConfig config;
        if (Config is not null)
        {
            if (!File.Exists(Config))
            {
                error = $"config not found: {Config}";
                return false;
            }

            config = KoineConfig.Parse(File.ReadAllText(Config));
        }
        else
        {
            config = KoineConfig.Discover(Path);
        }

        var resolvedTarget = Target ?? config.Target ?? "csharp";
        var targetOptions = config.OptionsFor(resolvedTarget);
        var resolvedOut = Out ?? targetOptions.OutDir ?? config.OutDir;

        // The C# matches-invariant ReDoS-guard match timeout (issues #794/#641/#811): the
        // --regex-match-timeout-ms flag wins over the targets.csharp.regexMatchTimeoutMs config key
        // (same flag-wins-over-config precedence as --target/--out/--layers/--app-mapping). Fold the
        // flag value into the raw text slot BEFORE TryValidate so a present-but-invalid flag value
        // goes through the existing validator and yields the existing diagnostic — no second code path.
        if (RegexMatchTimeoutMs is not null)
        {
            targetOptions = targetOptions with { RegexMatchTimeoutMsText = RegexMatchTimeoutMs };
        }

        // The C# layout (issue #1040): --layout wins over targets.<t>.layout; --emit-arch-test is a bare
        // switch, so flag-OR-config. Folded in before TryValidate for the same reason as the timeout:
        // one validator (bad layout / archTest without layerFirst) for flags and config alike.
        if (Layout is not null)
        {
            targetOptions = targetOptions with { Layout = Layout };
        }

        if (EmitArchTest)
        {
            targetOptions = targetOptions with { ArchTest = true };
        }

        if (RealtimeBroadcastAll)
        {
            targetOptions = targetOptions with { RealtimeBroadcastAll = true };
        }

        if (!targetOptions.TryValidate(resolvedTarget, out error))
        {
            return false;
        }

        // The C# layer selector (issues #128/#129): an explicit --layers wins over targets.<t>.layers
        // (same precedence as --target/--out). Unknown names are a hard error; both opt-in layers
        // imply domain. Absent ⇒ null ⇒ Domain-only (byte-identical to today). The Application-layer
        // sub-options merge over any config block: an explicit CLI flag wins, else the config value.
        if (!TryResolveLayers(Layers, targetOptions.Layers, out var resolvedLayers, out error))
        {
            return false;
        }

        var applicationMediatr = AppMediatr || targetOptions.ApplicationMediatr;
        var applicationMapping = AppMapping ?? targetOptions.ApplicationMapping;
        var applicationHandlerResult = AppHandlerResult ?? targetOptions.ApplicationHandlerResult;
        var applicationNotFound = AppNotFound ?? targetOptions.ApplicationNotFound;

        // Boolean sub-option, so flag-OR-config rather than flag-overrides-config (the --app-mediatr
        // precedent): a bare switch has no way to express "explicitly false", so a config `true`
        // cannot be turned off by omitting the flag.
        var applicationDispatchEvents = AppDispatchEvents || targetOptions.ApplicationDispatchEvents;

        // The DTO/read-model mapping strategy (issue #630): validate the resolved value — the explicit
        // --app-mapping flag or the application.mapping config key — against the modes the emitter
        // understands. An unknown/typo'd value (e.g. "mapperley") is a hard error rather than a silent
        // fall-back to plain, matching how --layers rejects an unknown layer name.
        if (applicationMapping is { } mapping && !ValidAppMappings.Contains(mapping))
        {
            error = $"unknown app-mapping '{mapping}' (valid modes: plain, mapperly)";
            return false;
        }

        // The command-handler result shape (W1: make the Application layer adoptable): void (default)
        // or aggregate. Same hard-error-on-typo rule as --app-mapping so a misspelled value can't
        // silently fall back to void.
        if (applicationHandlerResult is { } handlerResult && !ValidHandlerResults.Contains(handlerResult))
        {
            error = $"unknown app-handler-result '{handlerResult}' (valid modes: void, aggregate, readModel)";
            return false;
        }

        // The missing-aggregate policy (W1): throw (default) or nullable. Same hard-error-on-typo rule.
        if (applicationNotFound is { } notFound && !ValidNotFoundPolicies.Contains(notFound))
        {
            error = $"unknown app-not-found '{notFound}' (valid modes: throw, nullable, result)";
            return false;
        }

        // The Application sub-options imply the Application layer (issue #618). A user who reaches for
        // --app-mediatr/--app-mapping clearly wants the Application layer, so honor that the same way
        // application/infrastructure already imply domain — otherwise the flag is a silent no-op when
        // the resolved layers default to Domain-only. Run this after layer resolution so an explicit
        // --layers domain (or a config block) is still upgraded to include application.
        if (applicationMediatr || applicationMapping is not null || applicationHandlerResult is not null
            || applicationNotFound is not null || applicationDispatchEvents)
        {
            resolvedLayers = WithApplicationLayer(resolvedLayers);
        }

        targetOptions = targetOptions with
        {
            Layers = resolvedLayers,
            ApplicationMediatr = applicationMediatr,
            ApplicationMapping = applicationMapping,
            ApplicationHandlerResult = applicationHandlerResult,
            ApplicationNotFound = applicationNotFound,
            ApplicationDispatchEvents = applicationDispatchEvents,
        };

        plan = new BuildPlan(
            Path, resolvedTarget, resolvedOut, Glossary, Docs, targetOptions,
            StrictTarget ? WithStrictTarget(config.DiagnosticSeverity) : config.DiagnosticSeverity,
            WarningsAsErrors, config.Analyzers, config.Emitters, SourceMaps, ReferenceOnly, ForceOverwrite);
        return true;
    }

    /// <summary>The C# layers a user may request (issues #128/#129).</summary>
    private static readonly IReadOnlySet<string> ValidLayers =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "domain", "application", "infrastructure", "api", "realtime" };

    /// <summary>The DTO/read-model mapping strategies a user may request via <c>--app-mapping</c> /
    /// <c>application.mapping</c> (issue #630). An unknown value is a hard error, not a silent
    /// fall-back to <c>plain</c>.</summary>
    private static readonly IReadOnlySet<string> ValidAppMappings =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "plain", "mapperly" };

    /// <summary>The command-handler result shapes a user may request via <c>--app-handler-result</c> /
    /// <c>application.handlerResult</c> (W1). An unknown value is a hard error, not a silent fall-back
    /// to <c>void</c>.</summary>
    private static readonly IReadOnlySet<string> ValidHandlerResults =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "void", "aggregate", "readmodel" };

    /// <summary>The missing-aggregate policies a user may request via <c>--app-not-found</c> /
    /// <c>application.notFound</c> (W1). An unknown value is a hard error, not a silent fall-back
    /// to <c>throw</c>.</summary>
    private static readonly IReadOnlySet<string> ValidNotFoundPolicies =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "throw", "nullable", "result" };

    /// <summary>
    /// Resolves the layer selector: the explicit <c>--layers</c> flag wins over the config's
    /// <c>targets.&lt;t&gt;.layers</c>. Each name must be a <see cref="ValidLayers"/> member
    /// (case-insensitive) or it is a hard error; both opt-in layers (<c>application</c>,
    /// <c>infrastructure</c>) always imply <c>domain</c>. The result is normalized to the canonical
    /// lower-case names in stable order (<c>domain</c> first), or <c>null</c> when no layers were
    /// requested anywhere (⇒ Domain-only).
    /// </summary>
    private static bool TryResolveLayers(string? flag, IReadOnlyList<string>? fromConfig, out IReadOnlyList<string>? resolved, out string? error)
    {
        resolved = null;
        error = null;

        IEnumerable<string>? requested = flag is not null
            ? flag.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : fromConfig;
        if (requested is null)
        {
            return true; // nothing requested anywhere ⇒ Domain-only default
        }

        var wantsApplication = false;
        var wantsInfrastructure = false;
        var wantsApi = false;
        var wantsRealtime = false;
        foreach (var name in requested)
        {
            if (!ValidLayers.Contains(name))
            {
                error = $"unknown layer '{name}' (valid layers: domain, application, infrastructure, api, realtime)";
                return false;
            }

            if (string.Equals(name, "application", StringComparison.OrdinalIgnoreCase))
            {
                wantsApplication = true;
            }
            else if (string.Equals(name, "infrastructure", StringComparison.OrdinalIgnoreCase))
            {
                wantsInfrastructure = true;
            }
            else if (string.Equals(name, "api", StringComparison.OrdinalIgnoreCase))
            {
                wantsApi = true;
            }
            else if (string.Equals(name, "realtime", StringComparison.OrdinalIgnoreCase))
            {
                wantsRealtime = true;
            }
        }

        // domain is always present (the opt-in layers imply it); the api layer additionally implies
        // application (it binds to those handlers). List in a stable order for byte-identical output.
        var layers = new List<string> { "domain" };
        if (wantsApplication || wantsApi || wantsRealtime)
        {
            layers.Add("application");
        }

        if (wantsInfrastructure)
        {
            layers.Add("infrastructure");
        }

        if (wantsApi)
        {
            layers.Add("api");
        }

        if (wantsRealtime)
        {
            layers.Add("realtime");
        }

        resolved = layers;
        return true;
    }

    /// <summary>
    /// <c>--strict-target</c> (issue #2221): the config's severity overrides with
    /// <c>KOI1701</c> (a construct the target cannot emit) forced to <c>error</c>; the flag wins over a
    /// config entry for the same code.
    /// </summary>
    internal static IReadOnlyDictionary<string, string> WithStrictTarget(IReadOnlyDictionary<string, string>? overrides) =>
        new Dictionary<string, string>(overrides ?? new Dictionary<string, string>(), StringComparer.OrdinalIgnoreCase)
        {
            [Compiler.Diagnostics.DiagnosticCodes.ConstructUnsupportedByTarget] = "error",
        };

    /// <summary>
    /// Returns <paramref name="resolved"/> with the <c>application</c> layer guaranteed present (issue
    /// #618: the <c>--app-mediatr</c>/<c>--app-mapping</c> sub-options imply the Application layer).
    /// <c>domain</c> stays first and a previously requested <c>infrastructure</c> layer is preserved,
    /// matching the canonical order <see cref="TryResolveLayers"/> produces; <c>application</c> is
    /// never duplicated when it was already selected.
    /// </summary>
    private static IReadOnlyList<string> WithApplicationLayer(IReadOnlyList<string>? resolved)
    {
        var wantsInfrastructure = resolved is not null
            && resolved.Any(l => string.Equals(l, "infrastructure", StringComparison.OrdinalIgnoreCase));
        var wantsApi = resolved is not null
            && resolved.Any(l => string.Equals(l, "api", StringComparison.OrdinalIgnoreCase));
        var wantsRealtime = resolved is not null
            && resolved.Any(l => string.Equals(l, "realtime", StringComparison.OrdinalIgnoreCase));

        var layers = new List<string> { "domain", "application" };
        if (wantsInfrastructure)
        {
            layers.Add("infrastructure");
        }

        if (wantsApi)
        {
            layers.Add("api");
        }

        if (wantsRealtime)
        {
            layers.Add("realtime");
        }

        return layers;
    }
}

/// <summary>Compiles a .koi model and (optionally) emits code.</summary>
internal sealed class BuildCommand : Command<BuildSettings>
{
    public override int Execute(CommandContext context, BuildSettings settings, CancellationToken cancellationToken)
    {
        if (!settings.TryResolve(out var plan, out var error))
        {
            return CliError.Runtime(error!);
        }

        return BuildOnce(plan);
    }

    /// <summary>
    /// Runs one build for <paramref name="r"/>, printing diagnostics and progress, and returns
    /// the exit code (0 success, 1 failure). Shared by <c>build</c> (once) and <c>watch</c> (per change).
    /// </summary>
    public static int BuildOnce(BuildPlan r)
    {
        // External emitter providers from the `emitters` config key (issue #69) resolve alongside the
        // built-ins; no key → built-ins only → behavior identical to before.
        if (!EmitterRegistry.TryCreate(r.Target, r.Options, r.Emitters, r.SourceMaps, r.ReferenceOnly, out var emitter))
        {
            return CliError.Runtime($"unsupported target '{r.Target}' (supported: {EmitterRegistry.SupportedList})");
        }

        if (CSharpOnlyOptionsWarning(r.Target, r.Options) is { } ignored)
        {
            Console.Error.WriteLine(ignored);
        }

        if (RustIgnoredAppOptionsWarning(r.Target, r.Options) is { } ignoredApp)
        {
            Console.Error.WriteLine(ignoredApp);
        }

        // A path may be a single .koi file or a directory of them (compiled as one model).
        if (!SourceLoader.TryReadSources(r.File, "file", out var sources, out var exitCode))
        {
            return exitCode;
        }

        // External semantic analyzers from the `analyzers` config key (issue #69), loaded once and
        // appended after the built-ins. No key → zero externals → behavior identical to before.
        var externalAnalyzers = Compiler.Semantics.AnalyzerLoader.Load(r.Analyzers);
        var compiler = new KoineCompiler(externalAnalyzers);
        var filterOptions = new Compiler.Diagnostics.DiagnosticFilterOptions(r.DiagnosticSeverity, r.WarningsAsErrors);
        var result = compiler.Compile(
            sources, emitter, filterOptions, EmitterRegistry.ToEmitterOptions(r.Options, r.SourceMaps, r.ReferenceOnly));

        // Diagnostics print plain (MSBuild/Roslyn-parseable) when redirected, pretty in a terminal.
        if (DiagnosticPrinter.Print(result.Diagnostics, sources, r.File))
        {
            return 1;
        }

        // Under --layout layerFirst a context type or module named like an emitted layer namespace
        // (issue #2087) would fail the generated C# with an unexplained CS0101; name it instead.
        if (result.Model is not null && string.Equals(r.Target, "csharp", StringComparison.OrdinalIgnoreCase))
        {
            var clashes = LayerFirstNameClashes(r.Options, result.Model, result.Files, r.File);
            foreach (var clash in clashes)
            {
                CliError.Runtime(clash, "rename it, or build with --layout filePerType");
            }

            if (clashes.Count > 0)
            {
                return 1;
            }
        }

        // A koine.config namespace-map key that matches no real context (issue #1255) silently no-ops
        // otherwise; warn once the model's context names are known, naming the offending key and target.
        if (result.Model is not null)
        {
            foreach (var warning in NamespaceMapAudit.UnmatchedKeyWarnings(r.Target, r.Options, result.Model))
            {
                Console.Error.WriteLine(warning);
            }
        }

        // --glossary writes a Markdown glossary to a specific file, independent of
        // the chosen --target/--out (so you can emit C# AND a glossary in one run).
        if (r.GlossaryFile is not null && result.Model is not null)
        {
            var glossary = new GlossaryEmitter().Emit(result.Model)[0];
            var dir = Path.GetDirectoryName(r.GlossaryFile);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            OutputWriter.WriteFileAtomic(r.GlossaryFile, glossary.Contents);
            Console.WriteLine($"wrote glossary to {r.GlossaryFile}");
        }

        // Check --out for folders Koine never recorded before --docs writes anything (issue #2087), so a
        // refused build leaves both directories as they were.
        if (r.OutDir is not null && !r.ForceOverwrite && Refused(() => OutputWriter.ThrowIfUnmanaged(r.OutDir, result.Files)))
        {
            return 1;
        }

        // --docs writes living documentation (Mermaid-in-Markdown) to a directory, independent of
        // the chosen --target/--out (so you can emit C# AND living docs in one run).
        if (r.DocsDir is not null && result.Model is not null)
        {
            var docs = new DocsEmitter().Emit(result.Model);
            var docsCount = 0;
            if (Refused(() => docsCount = OutputWriter.WriteOutputAtomic(r.DocsDir, docs, r.ForceOverwrite)))
            {
                return 1;
            }

            Console.WriteLine($"wrote {docsCount} doc files to {r.DocsDir}");
        }

        if (r.OutDir is null)
        {
            if (r.GlossaryFile is null && r.DocsDir is null)
            {
                Console.WriteLine($"OK: {r.File} parsed and validated");
            }

            return 0;
        }

        var count = 0;
        if (Refused(() => count = OutputWriter.WriteOutputAtomic(r.OutDir, result.Files, r.ForceOverwrite)))
        {
            return 1;
        }

        Console.WriteLine($"wrote {count} files to {r.OutDir}");
        return 0;
    }

    /// <summary>The <c>layerFirst</c> namespace segments the opt-in C# layers emit into.</summary>
    private static readonly string[] LayerNamespaces = ["Application", "Infrastructure", "Api", "Realtime"];

    /// <summary>
    /// Under <c>layerFirst</c> each emitted outer layer lives in <c>&lt;Context&gt;.&lt;Layer&gt;</c>, so a
    /// context-level type or module with that name collides with the namespace (CS0101 in the
    /// generated C#). Only a layer namespace the <paramref name="files"/> actually declare for that
    /// context is reserved. Returns one located message per clash (issue #2087); empty for <c>filePerType</c>.
    /// </summary>
    internal static IReadOnlyList<string> LayerFirstNameClashes(
        TargetOptions options, Compiler.Ast.KoineModel model, IReadOnlyList<Compiler.Emit.EmittedFile> files, string fallbackFile)
    {
        if (!string.Equals(options.Layout, "layerFirst", StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        var clashes = new List<string>();
        foreach (var ctx in model.Contexts)
        {
            var ns = options.NamespaceMap.TryGetValue(ctx.Name, out var mapped) ? mapped : ctx.Name;
            var reserved = LayerNamespaces
                .Where(layer => files.Any(f => f.RelativePath.StartsWith(layer + "/", StringComparison.Ordinal)
                    && f.Contents.Contains($"\nnamespace {ns}.{layer};", StringComparison.Ordinal)))
                .ToHashSet(StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var type in ctx.Types)
            {
                var isModule = type.ModulePath.Count > 0;
                var name = isModule ? type.ModulePath[0] : type.Name;
                if (reserved.Contains(name) && seen.Add(name))
                {
                    var at = $"{type.Span.File ?? fallbackFile}:{type.Span.Line}:{type.Span.Column}";
                    clashes.Add($"{at}: context '{ctx.Name}' declares {(isModule ? "module" : "type")} '{name}', "
                        + $"which clashes with the layerFirst namespace '{ctx.Name}.{name}'");
                }
            }
        }

        return clashes;
    }

    /// <summary>The code targets besides C# that honour <c>--layout</c> and <c>--emit-arch-test</c>.</summary>
    private static readonly FrozenSet<string> LayoutTargets =
        new[] { "typescript", "python", "php", "rust", "java", "kotlin" }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Options another target would ignore — <c>--realtime-broadcast-all</c> everywhere but C#, and
    /// <c>--layout</c>/<c>--emit-arch-test</c> on a target outside <see cref="LayoutTargets"/> (the docs/spec
    /// targets), or their keys in the target's config block — are reported instead of ignored silently
    /// (issue #2087). <c>null</c> for <c>csharp</c> or when nothing ignored is set.
    /// </summary>
    internal static string? CSharpOnlyOptionsWarning(string target, TargetOptions options)
    {
        if (string.Equals(target, "csharp", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        if (!LayoutTargets.Contains(target))
        {
            return options.Layout is not null || options.ArchTest || options.RealtimeBroadcastAll
                ? $"warning: layout/archTest/realtime.broadcastAll (--layout, --emit-arch-test, --realtime-broadcast-all) apply to the csharp target only; ignored for target '{target}'"
                : null;
        }

        return options.RealtimeBroadcastAll
            ? $"warning: realtime.broadcastAll (--realtime-broadcast-all) applies to the csharp target only; ignored for target '{target}'"
            : null;
    }

    /// <summary>
    /// The application sub-options (<c>--app-*</c>, or their <c>application.*</c> config keys) shape the C# application
    /// layer only. For Rust they still turn its application layer on (issue #618's implication), but the option itself
    /// changes nothing, so say so rather than ignore it silently (follow-up of #2276). <c>null</c> for any other target
    /// or when none is set.
    /// </summary>
    internal static string? RustIgnoredAppOptionsWarning(string target, TargetOptions options)
    {
        if (!string.Equals(target, "rust", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var flags = new List<string>();
        if (options.ApplicationMediatr)
        {
            flags.Add("--app-mediatr");
        }

        if (options.ApplicationMapping is not null)
        {
            flags.Add("--app-mapping");
        }

        if (options.ApplicationHandlerResult is not null)
        {
            flags.Add("--app-handler-result");
        }

        if (options.ApplicationNotFound is not null)
        {
            flags.Add("--app-not-found");
        }

        if (options.ApplicationDispatchEvents)
        {
            flags.Add("--app-dispatch-events");
        }

        return flags.Count == 0
            ? null
            : $"warning: {string.Join(", ", flags)} appl{(flags.Count == 1 ? "ies" : "y")} to the csharp target only; ignored for target '{target}' (its application layer is still emitted)";
    }

    /// <summary>
    /// Runs an <see cref="OutputWriter"/> call, turning its refusal to replace a folder Koine never
    /// recorded (issue #2087) into a CLI error instead of an unhandled exception. True when refused.
    /// </summary>
    private static bool Refused(Action write)
    {
        try
        {
            write();
            return false;
        }
        catch (UnmanagedOutputRootsException ex)
        {
            CliError.Runtime(ex.Message, "move those folders aside, choose another output directory, or pass --force-overwrite to replace them");
            return true;
        }
    }
}
