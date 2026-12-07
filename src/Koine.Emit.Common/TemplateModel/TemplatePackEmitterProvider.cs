using System.Security.Cryptography;
using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Extensions;

namespace Koine.Compiler;

/// <summary>
/// The <see cref="IEmitterProvider"/> for one template-pack emit target (issue #1938, ADR 0031): an
/// <c>emitTargets</c> contribution of a declarative extension, with its templates already read. To every
/// consumer of the emitter registry it is indistinguishable from a built-in target.
/// </summary>
public sealed class TemplatePackEmitterProvider : IEmitterProvider
{
    private readonly TemplatePack _pack;

    private TemplatePackEmitterProvider(TemplatePack pack) => _pack = pack;

    /// <inheritdoc />
    public string Target => _pack.Target;

    /// <inheritdoc />
    public string DisplayName => _pack.DisplayName;

    /// <inheritdoc />
    public string FileExtension => _pack.FileExtension;

    /// <inheritdoc />
    public bool IsEmitTarget => true;

    /// <inheritdoc />
    public IEmitter Create(EmitterOptions options) => new TemplatePackEmitter(_pack);

    /// <summary>
    /// Build a provider for every <c>emitTargets</c> contribution of <paramref name="extensions"/>. An
    /// extension with manifest diagnostics contributes nothing. A target that collides with one of
    /// <paramref name="reservedTargets"/> (the built-ins) or with an earlier pack is refused
    /// (<see cref="DiagnosticCodes.ExtensionEmitTargetCollision"/>): a pack adds a target, never replaces one.
    /// Every template file is read through <see cref="ContainedPath"/>; the renderer never touches disk.
    /// </summary>
    public static IReadOnlyList<TemplatePackEmitterProvider> FromExtensions(
        IEnumerable<LoadedExtension> extensions,
        IEnumerable<string> reservedTargets,
        out IReadOnlyList<Diagnostic> diagnostics)
    {
        var diags = new List<Diagnostic>();
        var taken = new HashSet<string>(reservedTargets, StringComparer.OrdinalIgnoreCase);
        var providers = new List<TemplatePackEmitterProvider>();
        foreach (LoadedExtension extension in extensions)
        {
            if (extension.Manifest is not { } manifest || extension.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error))
            {
                continue;
            }

            var span = new SourceSpan(1, 1, ExtensionLoader.ManifestPathOf(extension.FolderPath));
            foreach (EmitTargetContribution target in manifest.Contributes.EmitTargets)
            {
                if (!taken.Add(target.Target))
                {
                    diags.Add(new Diagnostic(
                        DiagnosticSeverity.Error,
                        DiagnosticCodes.ExtensionEmitTargetCollision,
                        $"Extension '{manifest.Id}' contributes emit target '{target.Target}', which is already served by a built-in target or another template pack.",
                        span));
                    continue;
                }

                if (Load(manifest.Id, extension.FolderPath, target, span, diags) is { } pack)
                {
                    providers.Add(new TemplatePackEmitterProvider(pack));
                }
            }
        }

        diagnostics = diags;
        return providers;
    }

    private static TemplatePack? Load(
        string packId, string extensionFolder, EmitTargetContribution target, SourceSpan span, List<Diagnostic> diags)
    {
        try
        {
            return LoadCore(packId, extensionFolder, target, span, diags);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            diags.Add(new Diagnostic(
                DiagnosticSeverity.Error, DiagnosticCodes.ExtensionPathMissing,
                $"Emit target '{target.Target}': cannot read its templates ({ex.Message}).", span));
            return null;
        }
    }

    private static TemplatePack? LoadCore(
        string packId, string extensionFolder, EmitTargetContribution target, SourceSpan span, List<Diagnostic> diags)
    {
        void Missing(string message) =>
            diags.Add(new Diagnostic(DiagnosticSeverity.Error, DiagnosticCodes.ExtensionPathMissing, message, span));

        // Through the containment primitive, never a raw join: a template path is third-party data.
        string? Read(string fileName) =>
            ContainedPath.TryResolve(extensionFolder, target.Templates + "/" + fileName, out string resolved, out _)
            && File.Exists(resolved)
                ? File.ReadAllText(resolved)
                : null;

        var templates = new SortedDictionary<string, string>(StringComparer.Ordinal);
        foreach (string stereotype in ExtensionManifestValidator.TemplateStereotypes)
        {
            if (Read(stereotype + ".tmpl") is { } source)
            {
                templates[stereotype] = source;
            }
        }

        if (templates.Count == 0)
        {
            Missing($"Emit target '{target.Target}' has no templates: '{target.Templates}' holds none of "
                + string.Join(", ", ExtensionManifestValidator.TemplateStereotypes.Select(s => s + ".tmpl")) + ".");
            return null;
        }

        // Partials are the folder's `_*.tmpl` files, in ordinal order, each re-read through the primitive.
        var partials = new SortedDictionary<string, string>(StringComparer.Ordinal);
        if (ContainedPath.TryResolve(extensionFolder, target.Templates, out string folder, out _) && Directory.Exists(folder))
        {
            foreach (string fileName in Directory.EnumerateFiles(folder, "_*.tmpl").Select(Path.GetFileName).OfType<string>().Order(StringComparer.Ordinal))
            {
                if (Read(fileName) is { } source)
                {
                    partials[fileName[1..^".tmpl".Length]] = source;
                }
            }
        }

        var layout = new SortedDictionary<string, string>(target.Layout.ToDictionary(), StringComparer.Ordinal);
        var typeMap = new SortedDictionary<string, string>(target.TypeMap.ToDictionary(), StringComparer.Ordinal);
        return new TemplatePack(
            packId, target.Target, target.DisplayName, target.FileExtension, templates, partials, layout, typeMap,
            ContentHash(target, templates, partials, layout, typeMap));
    }

    // A stable SHA-256 over everything that shapes the output, length-prefixed so no two inputs collide:
    // editing a template, a partial, the layout or the type map busts the compiler's emit cache.
    private static string ContentHash(
        EmitTargetContribution target,
        params IReadOnlyDictionary<string, string>[] parts)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        void Add(string value)
        {
            hash.AppendData(Encoding.UTF8.GetBytes(value.Length.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":"));
            hash.AppendData(Encoding.UTF8.GetBytes(value));
        }

        Add(target.Target);
        Add(target.FileExtension);
        foreach (IReadOnlyDictionary<string, string> part in parts)
        {
            Add(part.Count.ToString(System.Globalization.CultureInfo.InvariantCulture));
            foreach ((string key, string value) in part)
            {
                Add(key);
                Add(value);
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}

/// <summary>A template pack's emit target with every template already read; immutable.</summary>
internal sealed record TemplatePack(
    string PackId,
    string Target,
    string DisplayName,
    string FileExtension,
    IReadOnlyDictionary<string, string> Templates,
    IReadOnlyDictionary<string, string> Partials,
    IReadOnlyDictionary<string, string> Layout,
    IReadOnlyDictionary<string, string> TypeMap,
    string ContentHash);
