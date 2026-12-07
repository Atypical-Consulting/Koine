using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// Emits a model through a template pack (issue #1938, ADR 0031): one file per domain type whose
/// stereotype has a template, at the path the pack's <c>layout</c> renders. Structure only — the view
/// model carries no behaviour bodies. A template that fails, or a layout path that would leave the output
/// directory, is a diagnostic on <see cref="EmitDiagnostics"/>, never an exception or a stray write.
/// </summary>
public sealed class TemplatePackEmitter : IEmitter, IEmitDiagnostics
{
    private readonly TemplatePack _pack;

    internal TemplatePackEmitter(TemplatePack pack) => _pack = pack;

    /// <inheritdoc />
    public string TargetName => _pack.Target;

    /// <summary>The emitter type, the pack id, the target and a SHA-256 of every template, partial, layout and type-map entry.</summary>
    public string CacheDiscriminator => $"{typeof(TemplatePackEmitter).FullName}:{_pack.PackId}:{_pack.Target}:{_pack.ContentHash}";

    /// <inheritdoc />
    public IReadOnlyList<Diagnostic> EmitDiagnostics { get; private set; } = [];

    /// <inheritdoc />
    public IReadOnlyList<EmittedFile> Emit(KoineModel model) => Emit(model, null);

    /// <inheritdoc />
    public IReadOnlyList<EmittedFile> Emit(KoineModel model, SemanticModel? semantic)
    {
        var diags = new List<Diagnostic>();
        var files = new List<EmittedFile>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        TemplateDomainModel domain = TemplateDomainModel.Project(semantic ?? new SemanticModel(model));
        foreach (TemplateContext context in domain.Contexts.TakeWhile(_ => diags.Count == 0))
        {
            IEnumerable<(string Stereotype, TemplateType Type)> types =
            [
                .. context.Aggregates.Select(t => ("aggregate", t)),
                .. context.Entities.Select(t => ("entity", t)),
                .. context.ValueObjects.Select(t => ("value-object", t)),
                .. context.Events.Select(t => ("event", t)),
                .. context.Enums.Select(t => ("enum", t)),
            ];
            // Stop at the first failure: a broken shared partial would otherwise repeat once per type.
            foreach ((string stereotype, TemplateType type) in types.TakeWhile(_ => diags.Count == 0))
            {
                if (!_pack.Templates.TryGetValue(stereotype, out string? template))
                {
                    continue;
                }

                var scope = new Dictionary<string, object?>(StringComparer.Ordinal)
                {
                    ["name"] = type.Name,
                    ["kind"] = type.Kind,
                    ["doc"] = type.Doc,
                    ["fields"] = type.Fields,
                    ["identity"] = type.Identity,
                    ["root"] = type.Root,
                    ["values"] = type.Values,
                    ["context"] = context.Name,
                };
                string pattern = _pack.Layout.TryGetValue(stereotype, out string? custom)
                    ? custom
                    : "{{ context | snake }}/{{ name | snake }}" + _pack.FileExtension;
                string path = Render(pattern, scope, $"layout '{stereotype}'", diags).Trim();
                string contents = Render(template, scope, stereotype + ".tmpl", diags);
                if (diags.Count > 0)
                {
                    break;
                }

                if ((OutputPathProblem(path) ?? (seen.Add(path) ? null : "another type already renders to it")) is { } problem)
                {
                    diags.Add(new Diagnostic(
                        DiagnosticSeverity.Error,
                        DiagnosticCodes.TemplatePackOutputPathEscapes,
                        $"Emit target '{_pack.Target}': the {stereotype} layout rendered '{path}' for {type.Name}, which is rejected: {problem}.",
                        new SourceSpan(1, 1, $"layout '{stereotype}'")));
                    continue;
                }

                files.Add(new EmittedFile(path, contents, Kind: type.Kind));
            }
        }

        EmitDiagnostics = diags;
        return diags.Count == 0 ? files : [];
    }

    private string Render(string template, Dictionary<string, object?> scope, string name, List<Diagnostic> diags)
    {
        var options = new TemplateRenderOptions { TemplateName = name, Partials = _pack.Partials, TypeMap = _pack.TypeMap };
        string rendered = TemplateRenderer.Render(template, scope, options, out IReadOnlyList<Diagnostic> renderDiags);
        diags.AddRange(renderDiags);
        return rendered;
    }

    /// <summary>
    /// Why <paramref name="path"/> may not be an emitted file's relative path, or null when it may. The
    /// path is joined under the output directory by the host, and its first folder is replaced
    /// wholesale on every build, so it must be relative, stay below that directory, and have a folder.
    /// </summary>
    internal static string? OutputPathProblem(string path)
    {
        if (path.Length == 0)
        {
            return "it is empty";
        }

        if (path.Contains('\\') || path.Contains(':') || path.Any(char.IsControl))
        {
            return "it holds a backslash, a colon or a control character";
        }

        if (path.StartsWith('/'))
        {
            return "it is absolute";
        }

        string[] segments = path.Split('/');
        if (segments.Any(s => s is "" or "." or ".."))
        {
            return "it has an empty, '.' or '..' segment";
        }

        return segments.Length < 2 ? "it has no folder (start the layout with one, e.g. '{{ context | snake }}/')" : null;
    }
}
