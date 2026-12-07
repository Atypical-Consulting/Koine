using System.Buffers;
using System.Security.Cryptography;
using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Semantics;

namespace Koine.Compiler.Services;

/// <summary>One source unit of a compilation: its (display) path and its text.</summary>
public readonly record struct SourceFile(string Path, string Source);

/// <summary>The outcome of a compilation: the model, all diagnostics, emitted files.</summary>
public sealed record CompileResult(
    KoineModel? Model,
    IReadOnlyList<Diagnostic> Diagnostics,
    IReadOnlyList<EmittedFile> Files)
{
    public bool Success => !Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
}

/// <summary>
/// Orchestrates the strictly-layered pipeline:
/// source(s) → lexer/parser → model builder → merge → semantic validation → emitter.
/// Multiple <c>.koi</c> files compile into ONE model: contexts of the same name are
/// open/additive and their declarations are merged (R13.1).
/// All parse and merge logic is delegated to <see cref="KoineCompilation"/> so both
/// the warm (incremental) and cold paths share a single implementation.
/// </summary>
public sealed class KoineCompiler
{
    /// <summary>
    /// External semantic analyzers (issue #69) appended after the built-ins on every validation pass.
    /// Empty by default, so behavior is identical to today; the CLI loads these from the
    /// <c>analyzers</c> config key via <see cref="Semantics.AnalyzerLoader"/>.
    /// </summary>
    private readonly IReadOnlyList<IModelAnalyzer>? _externalAnalyzers;

    /// <summary>
    /// Content-addressed emit cache (issue #71, Task 9). Keyed on a SHA-256 of the input source
    /// (path + text of every <see cref="SourceFile"/>, in order — the same source produces the same
    /// bound model) mixed with the emitter's <see cref="IEmitter.CacheDiscriminator"/> (so any
    /// output-affecting option toggle busts the entry). On a hit, the previously-emitted files are
    /// returned verbatim, skipping <see cref="IEmitter.Emit(KoineModel, SemanticModel)"/> entirely;
    /// the returned bytes are therefore byte-identical to a cold emit. The cache is instance-scoped:
    /// the CLI builds a fresh <see cref="KoineCompiler"/> per run (no reuse), so this only ever helps
    /// in-process repeat compiles (watch, the LSP/Studio host). Always on — the key fully discriminates
    /// model and emitter, so a cache hit can only return what a cold emit would have produced.
    /// </summary>
    private readonly Dictionary<string, IReadOnlyList<EmittedFile>> _emitCache =
        new(StringComparer.Ordinal);

    /// <summary>Creates a compiler that runs only the built-in analyzers (today's behavior).</summary>
    public KoineCompiler()
        : this(externalAnalyzers: null)
    {
    }

    /// <summary>
    /// Creates a compiler that, during semantic validation, runs the supplied external analyzers
    /// (issue #69) after the built-in ones. A null/empty list is identical to the default constructor.
    /// </summary>
    public KoineCompiler(IReadOnlyList<IModelAnalyzer>? externalAnalyzers)
    {
        _externalAnalyzers = externalAnalyzers;
    }

    /// <summary>A validator wired with this compiler's external analyzers (built-ins always run first).</summary>
    private SemanticValidator CreateValidator() => new(_externalAnalyzers);

    /// <summary>
    /// Maps the emitter actually being run to the <see cref="EmitTargetSet"/> the validator should
    /// reason about (issue #495). A build commits to ONE target, so a target-aware check can relax a
    /// collision that target won't hit. Only the spec-predicate-emitting targets are distinguished;
    /// any other (or unknown) target falls back to <see cref="EmitTargetSet.All"/> — the conservative,
    /// pre-#495 strict behaviour. The no-emitter paths (<see cref="Diagnose(string, string)"/>,
    /// <see cref="DiagnoseWorkspace(IReadOnlyList{SourceFile})"/>) never call this and stay strict.
    /// </summary>
    private static EmitTargetSet TargetsFor(IEmitter emitter) => emitter.TargetName switch
    {
        "csharp" => EmitTargetSet.CSharp,
        "typescript" => EmitTargetSet.TypeScript,
        "php" => EmitTargetSet.Php,
        _ => EmitTargetSet.All,
    };

    /// <summary>
    /// Lexes, parses, and builds the model for a single source. Returns syntax diagnostics only.
    /// Parsing is error-tolerant (R-resilience): even when the source has a syntax error, a
    /// <em>partial</em> model is built from ANTLR's recovered tree (so the valid declarations are
    /// still available) and returned alongside the syntax diagnostics, instead of a null model.
    /// When <paramref name="file"/> is <c>null</c> the diagnostics carry a null
    /// <see cref="Diagnostic.File"/> stamp — that null is preserved; no fabricated path is substituted.
    /// </summary>
    public (KoineModel? Model, IReadOnlyList<Diagnostic> Diagnostics) Parse(string source, string? file = null)
    {
        var unit = KoineCompilation.ParseUnit(source, file);
        return (KoineCompilation.Merge(unit.Contexts, unit.Relations), unit.Diagnostics);
    }

    /// <summary>
    /// Parses and merges many sources into a single model (R13.1). Every file is parsed;
    /// all syntax diagnostics (each naming its own file) are collected. Parsing is
    /// error-tolerant: good files contribute full contexts, broken files contribute the
    /// partial contexts recovered from their tree (plus their syntax diagnostics). The merged
    /// model is always returned (never blanked by one broken file), so a workspace with a typo
    /// in one file still surfaces the other files' declarations.
    /// </summary>
    public (KoineModel? Model, IReadOnlyList<Diagnostic> Diagnostics) Parse(IReadOnlyList<SourceFile> files)
    {
        var comp = KoineCompilation.Create(files);
        return (comp.Model, comp.SyntaxDiagnostics);
    }

    /// <summary>
    /// Parses and validates without emitting, returning all diagnostics. Parsing is
    /// error-tolerant, so even a source with a syntax error yields a partial model: the semantic
    /// validator runs over the valid parts and its diagnostics are combined with the syntax
    /// diagnostics (the syntax errors are never dropped). Used by editors (the LSP server), which
    /// can therefore answer semantic features over the valid parts of a broken file.
    /// When <paramref name="file"/> is <c>null</c> the diagnostics carry a null
    /// <see cref="Diagnostic.File"/> stamp — that null is preserved; no fabricated path is substituted.
    /// </summary>
    public IReadOnlyList<Diagnostic> Diagnose(string source, string? file = null)
    {
        var (model, syntax) = Parse(source, file);
        var semantic = CreateValidator().Validate(new SemanticModel(model!));
        return Combine(syntax, semantic);
    }

    /// <summary>
    /// Parses and validates a whole workspace as ONE model (like <see cref="Compile(IReadOnlyList{SourceFile}, IEmitter)"/>
    /// but without emitting), so cross-file errors surface. Returns every diagnostic; each
    /// carries its originating <see cref="Diagnostic.File"/> (when the model builder stamped one).
    /// Used by the LSP server to publish per-file diagnostics over the merged workspace.
    /// </summary>
    public IReadOnlyList<Diagnostic> DiagnoseWorkspace(IReadOnlyList<SourceFile> files)
        => DiagnoseWorkspace(KoineCompilation.Create(files));

    /// <summary>Validates an already-built workspace snapshot (no re-parse) and returns all diagnostics.</summary>
    public IReadOnlyList<Diagnostic> DiagnoseWorkspace(KoineCompilation compilation)
    {
        var semantic = CreateValidator().Validate(compilation.SemanticModel);
        return Combine(compilation.SyntaxDiagnostics, semantic);
    }

    /// <summary>Concatenates syntax then semantic diagnostics (syntax errors are never dropped).</summary>
    private static IReadOnlyList<Diagnostic> Combine(IReadOnlyList<Diagnostic> syntax, IReadOnlyList<Diagnostic> semantic)
    {
        if (syntax.Count == 0)
        {
            return semantic;
        }

        if (semantic.Count == 0)
        {
            return syntax;
        }

        var combined = new List<Diagnostic>(syntax.Count + semantic.Count);
        combined.AddRange(syntax);
        combined.AddRange(semantic);
        return combined;
    }

    /// <summary>Runs the full pipeline for a single source through the given emitter.</summary>
    public CompileResult Compile(string source, IEmitter emitter) =>
        Compile(source, emitter, DiagnosticFilterOptions.None);

    /// <summary>
    /// Runs the full pipeline for a single source, applying the diagnostic remap/suppression
    /// <paramref name="filterOptions"/> (config severity overrides + warnings-as-errors) plus any
    /// in-source <c># koine:disable</c> directives before <c>CompileResult.Success</c> is computed.
    /// </summary>
    public CompileResult Compile(string source, IEmitter emitter, DiagnosticFilterOptions filterOptions) =>
        Compile(new[] { new SourceFile("<source>", source) }, emitter, filterOptions);

    /// <summary>Runs the full pipeline over one or more sources through the given emitter.</summary>
    public CompileResult Compile(IReadOnlyList<SourceFile> files, IEmitter emitter) =>
        Compile(files, emitter, DiagnosticFilterOptions.None);

    /// <summary>
    /// Runs the full pipeline over one or more sources, applying the diagnostic remap/suppression
    /// <paramref name="filterOptions"/> (config severity overrides + warnings-as-errors) plus any
    /// in-source <c># koine:disable</c> directives so the returned <see cref="CompileResult.Diagnostics"/>
    /// are the effective (remapped) set and <see cref="CompileResult.Success"/> is computed from them.
    /// With <see cref="DiagnosticFilterOptions.None"/> (the default) behaviour is unchanged.
    /// </summary>
    public CompileResult Compile(IReadOnlyList<SourceFile> files, IEmitter emitter, DiagnosticFilterOptions filterOptions) =>
        Compile(KoineCompilation.Create(files), emitter, filterOptions);

    /// <summary>
    /// Like <see cref="Compile(IReadOnlyList{SourceFile}, IEmitter, DiagnosticFilterOptions)"/>, also
    /// told the <paramref name="emitterOptions"/> the <paramref name="emitter"/> was built from, so a
    /// requested option the target cannot honour (a <c>--layers</c> value, the layout, reference-only,
    /// source maps) is reported as a <c>KOI1701</c> warning like an unsupported model construct (#2221).
    /// </summary>
    public CompileResult Compile(
        IReadOnlyList<SourceFile> files, IEmitter emitter, DiagnosticFilterOptions filterOptions, EmitterOptions emitterOptions) =>
        Compile(KoineCompilation.Create(files), emitter, filterOptions, emitterOptions);

    /// <summary>
    /// Runs the full pipeline over an already-built <see cref="KoineCompilation"/> snapshot through
    /// the given emitter. This is the warm/incremental path (issue #464): the caller supplies the
    /// pre-reconciled snapshot from <c>CompilerInterop.GetWarmCompilation</c> so the parse step is
    /// skipped entirely for unchanged files. The returned <see cref="CompileResult"/> is byte-identical
    /// to the cold <see cref="Compile(IReadOnlyList{SourceFile},IEmitter)"/> overload for the same inputs.
    /// </summary>
    public CompileResult Compile(KoineCompilation compilation, IEmitter emitter) =>
        Compile(compilation, emitter, DiagnosticFilterOptions.None);

    /// <summary>
    /// Snapshot-accepting overload of
    /// <see cref="Compile(IReadOnlyList{SourceFile},IEmitter,DiagnosticFilterOptions)"/>: runs
    /// validation + emission over an already-built <see cref="KoineCompilation"/>, applying
    /// <paramref name="filterOptions"/>. The emit-cache key (#71) is derived from the snapshot's
    /// own ordered source list, so it is byte-identical to the cold path's key for the same inputs.
    /// </summary>
    public CompileResult Compile(KoineCompilation compilation, IEmitter emitter, DiagnosticFilterOptions filterOptions) =>
        Compile(compilation, emitter, filterOptions, EmitterOptions.Empty);

    /// <summary>
    /// The full snapshot-accepting pipeline: validation, the target-capability check against the
    /// <paramref name="emitter"/>'s own <see cref="IEmitter.UnsupportedConstructs"/> (issue #2221: one
    /// <c>KOI1701</c> warning per construct the target would drop, plus one per requested
    /// <paramref name="emitterOptions"/> value it cannot honour), the diagnostic filter, then emission.
    /// </summary>
    public CompileResult Compile(
        KoineCompilation compilation, IEmitter emitter, DiagnosticFilterOptions filterOptions, EmitterOptions emitterOptions)
    {
        // Derive the ordered source list from the snapshot so the #71 emit-cache key is identical
        // to the key a cold Compile(files, …) would produce for the same source content.
        var files = compilation.Uris.Select(uri => new SourceFile(uri, compilation.Documents[uri])).ToList();

        // Parsing is now error-tolerant and returns a partial model even for broken input, but the
        // emit path must NOT regress: syntax diagnostics are always carried forward, and broken
        // input never emits. If there is any syntax error, bail before semantic validation/emission
        // (the partial model is intentionally never emitted) — CompileResult.Success then stays
        // false because the syntax error is a DiagnosticSeverity.Error.
        if (compilation.SyntaxDiagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            return new CompileResult(compilation.Model, Filter(compilation.SyntaxDiagnostics, filterOptions, files), Array.Empty<EmittedFile>());
        }

        // Reuse the snapshot's single shared SemanticModel — build resolution once, reuse for
        // both validation and emission. Tell the validator which target this compile is for (issue
        // #495), so a target-aware check (KOI1007) can relax a collision the chosen target won't hit.
        var semantic = CreateValidator().Validate(compilation.SemanticModel, TargetsFor(emitter));
        // Constructs the chosen target would silently drop are reported before the filter runs, so a
        // diagnostics.KOI1701 override, --strict-target or --warnings-as-errors can promote them (#2221).
        // A model that already fails validation never emits, so it gets no target notices on top.
        var capability = semantic.Any(d => d.Severity == DiagnosticSeverity.Error)
            ? []
            : TargetCapabilityCheck.Check(compilation.Model, emitter, emitterOptions);
        var diagnostics = Filter(
            Combine(compilation.SyntaxDiagnostics, Combine(semantic, capability)), filterOptions, files);

        // Success is computed from the *filtered* diagnostics (a config-promoted/warnings-as-errors
        // Error now blocks emit; a suppressed/dropped warning no longer does).
        if (diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
        {
            return new CompileResult(compilation.Model, diagnostics, Array.Empty<EmittedFile>());
        }

        var emitted = EmitCached(files, emitter, compilation, out var rawEmitDiagnostics);
        var emitDiagnostics = rawEmitDiagnostics.Count == 0 ? rawEmitDiagnostics : Filter(rawEmitDiagnostics, filterOptions, files);
        if (emitDiagnostics.Count > 0)
        {
            // The emitter's own inputs failed (a template-pack template, issue #1938): report it like
            // any other diagnostic, and withhold the files when it is an error.
            diagnostics = [.. diagnostics, .. emitDiagnostics];
            if (emitDiagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            {
                return new CompileResult(compilation.Model, diagnostics, Array.Empty<EmittedFile>());
            }
        }

        AssertNoDuplicateEmittedPaths(emitter.TargetName, emitted);
        return new CompileResult(compilation.Model, diagnostics, emitted);
    }

    /// <summary>
    /// Guards a bug class that a disk write silently hides (#1848): two <see cref="EmittedFile"/>
    /// entries sharing one <see cref="EmittedFile.RelativePath"/> is ALWAYS an emitter defect — never a
    /// legitimate output shape — because the second would silently overwrite the first on disk while
    /// both still reach an in-memory consumer (e.g. the Roslyn meta-test harness) as if distinct. Rather
    /// than let that divergence surface as a downstream compile error far from its cause, fail loudly
    /// here, at the one seam every <see cref="Compile(KoineCompilation, IEmitter, DiagnosticFilterOptions, EmitterOptions)"/>
    /// call passes through.
    /// </summary>
    private static void AssertNoDuplicateEmittedPaths(string targetName, IReadOnlyList<EmittedFile> files)
    {
        var duplicates = files
            .GroupBy(f => f.RelativePath, StringComparer.Ordinal)
            .Where(g => g.Count() > 1)
            .Select(g => $"{g.Key} (x{g.Count()})")
            .ToList();

        if (duplicates.Count > 0)
        {
            throw new InvalidOperationException(
                $"The '{targetName}' emitter produced {duplicates.Count} duplicate output path(s), " +
                $"which a disk write would silently mask by overwrite: {string.Join(", ", duplicates)}");
        }
    }

    /// <summary>
    /// Returns the emitted files for this (source set, emitter) pair, reusing a previously-emitted
    /// result when the content address matches and otherwise running the emitter once and caching it.
    /// The result is byte-identical to a cold emit either way; see <see cref="_emitCache"/>.
    /// </summary>
    private IReadOnlyList<EmittedFile> EmitCached(
        IReadOnlyList<SourceFile> files, IEmitter emitter, KoineCompilation comp, out IReadOnlyList<Diagnostic> emitDiagnostics)
    {
        emitDiagnostics = [];
        var key = ComputeCacheKey(files, emitter);
        if (_emitCache.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var emitted = emitter.Emit(comp.Model, comp.SemanticModel);

        // Read the emitter's diagnostics right after the call that produced them, and cache only a
        // diagnostic-free result: a cache hit then never needs (stale) diagnostics of its own.
        if (emitter is IEmitDiagnostics { EmitDiagnostics.Count: > 0 } reporting)
        {
            emitDiagnostics = reporting.EmitDiagnostics;
            return emitted;
        }

        _emitCache[key] = emitted;
        return emitted;
    }

    /// <summary>
    /// Builds the content-addressed cache key: a SHA-256 over the emitter's
    /// <see cref="IEmitter.CacheDiscriminator"/> followed by each source's path and text (with
    /// explicit length-prefixed separators so distinct file boundaries can never collide). Uses a
    /// stable cryptographic hash, never <c>string.GetHashCode</c> (which is not stable across runs).
    /// Hashes incrementally via <see cref="IncrementalHash"/>, feeding the bytes in chunks (the
    /// fixed separators inline, the variable path/discriminator/source text through a pooled UTF-8
    /// buffer) so no intermediate giant string or byte array is ever materialized. The hashed byte
    /// sequence — and therefore the key — is byte-identical to the prior StringBuilder version.
    /// </summary>
    private static string ComputeCacheKey(IReadOnlyList<SourceFile> files, IEmitter emitter)
    {
        // The original StringBuilder key separated fields with the NUL char (U+0000 → UTF-8 0x00),
        // not a space; reproduce that exact byte so the key stays identical to the prior version.
        const string sep = "\0";

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        AppendAscii(hash, "emitter:");
        AppendUtf8(hash, emitter.CacheDiscriminator);
        AppendAscii(hash, sep);
        foreach (var file in files)
        {
            AppendAscii(hash, "path:");
            AppendInt(hash, file.Path.Length);
            AppendAscii(hash, ":");
            AppendUtf8(hash, file.Path);
            AppendAscii(hash, sep);
            AppendAscii(hash, "src:");
            AppendInt(hash, file.Source.Length);
            AppendAscii(hash, ":");
            AppendUtf8(hash, file.Source);
            AppendAscii(hash, sep);
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());

        // Fixed ASCII fragment ("emitter:", "path:", "src:", ":", sep): one byte per char, tiny.
        static void AppendAscii(IncrementalHash hash, ReadOnlySpan<char> ascii)
        {
            Span<byte> buffer = stackalloc byte[ascii.Length];
            for (var i = 0; i < ascii.Length; i++)
            {
                buffer[i] = (byte)ascii[i];
            }

            hash.AppendData(buffer);
        }

        // Decimal digits of a (non-negative) length — same text StringBuilder.Append(int) produced.
        static void AppendInt(IncrementalHash hash, int value)
        {
            Span<char> chars = stackalloc char[16];
            value.TryFormat(chars, out var written);
            AppendAscii(hash, chars[..written]);
        }

        // Variable-length text (path/discriminator/source): encode straight into a pooled buffer so
        // each call reuses scratch space instead of allocating a fresh per-file byte array.
        static void AppendUtf8(IncrementalHash hash, string value)
        {
            var buffer = ArrayPool<byte>.Shared.Rent(Encoding.UTF8.GetMaxByteCount(value.Length));
            try
            {
                var count = Encoding.UTF8.GetBytes(value.AsSpan(), buffer);
                hash.AppendData(buffer, 0, count);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }
    }

    /// <summary>
    /// Applies the diagnostic filter (no-op for <see cref="DiagnosticFilterOptions.None"/> with no
    /// <c># koine:disable</c> directives), passing the source texts so the filter can scan them.
    /// </summary>
    private static IReadOnlyList<Diagnostic> Filter(
        IReadOnlyList<Diagnostic> diagnostics, DiagnosticFilterOptions filterOptions, IReadOnlyList<SourceFile> files)
    {
        var sources = new (string?, string)[files.Count];
        for (var i = 0; i < files.Count; i++)
        {
            sources[i] = (files[i].Path, files[i].Source);
        }

        return DiagnosticFilter.Apply(diagnostics, filterOptions, sources);
    }
}
