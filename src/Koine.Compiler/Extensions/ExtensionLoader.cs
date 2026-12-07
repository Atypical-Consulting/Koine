using System.Text.Json;
using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;

namespace Koine.Compiler.Extensions;

/// <summary>One extension folder as discovered: its manifest (when it parsed) and every diagnostic it raised.</summary>
/// <param name="Manifest">The parsed manifest, or <see langword="null"/> when it was missing or malformed (KOI5009).</param>
/// <param name="FolderPath">The extension folder.</param>
/// <param name="Diagnostics">Parse and validation diagnostics; empty means the extension is loadable.</param>
public sealed record LoadedExtension(ExtensionManifest? Manifest, string FolderPath, IReadOnlyList<Diagnostic> Diagnostics);

/// <summary>
/// Finds and validates declarative extensions on disk (issue #1937). Like <c>EmitterLoader</c>, it
/// never throws over a bad extension: a missing, unreadable or malformed manifest becomes a
/// <see cref="DiagnosticCodes.ExtensionManifestMalformed"/> diagnostic on that extension alone.
/// </summary>
public static class ExtensionLoader
{
    /// <summary>
    /// Load every immediate subfolder of <paramref name="extensionsRoot"/> as an extension, in ordinal
    /// folder-name order. Hidden (dot-prefixed) folders such as <c>.git</c> are skipped; a missing
    /// root yields an empty list.
    /// </summary>
    public static IReadOnlyList<LoadedExtension> Discover(string extensionsRoot) =>
        Directory.Exists(extensionsRoot)
            ?
            [
                .. Directory.EnumerateDirectories(extensionsRoot)
                    .Where(dir => !Path.GetFileName(dir).StartsWith('.'))
                    .Order(StringComparer.Ordinal)
                    .Select(Load),
            ]
            : [];

    /// <summary>
    /// The manifest's path inside <paramref name="extensionFolder"/>: a constant file name on the folder
    /// the CALLER chose — no third-party input is composed here.
    /// </summary>
    internal static string ManifestPathOf(string extensionFolder) => Path.Combine(extensionFolder, ExtensionManifest.FileName);

    /// <summary>
    /// Read, parse and validate the <c>koine-extension.json</c> in <paramref name="extensionFolder"/>,
    /// then negotiate its <c>apiVersion</c> against <see cref="KoineExtensionApi"/>: an extension
    /// targeting an API outside <c>[MinVersion, MaxVersion]</c> carries a
    /// <see cref="DiagnosticCodes.ExtensionApiVersionUnsupported"/> diagnostic and is not loadable.
    /// </summary>
    public static LoadedExtension Load(string extensionFolder)
    {
        string manifestPath = ManifestPathOf(extensionFolder);
        ExtensionManifest manifest;
        try
        {
            manifest = ExtensionManifest.Parse(File.ReadAllText(manifestPath));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            string reason = ex is FileNotFoundException or DirectoryNotFoundException
                ? $"no {ExtensionManifest.FileName} in the extension folder"
                : ex.Message;
            var diag = new Diagnostic(
                DiagnosticSeverity.Error,
                DiagnosticCodes.ExtensionManifestMalformed,
                $"Cannot load extension manifest: {reason}",
                new SourceSpan(1, 1, manifestPath));
            return new LoadedExtension(null, extensionFolder, [diag]);
        }

        List<Diagnostic> diagnostics =
            [.. ExtensionManifestValidator.Validate(manifest, extensionFolder, ExtensionManifestValidator.BuiltInCommandIds)];

        // A non-semver apiVersion is already KOI5002 (its message starts with the field name); every
        // other apiVersion is negotiated. One that is semver but does not parse to a version this host
        // can compare (a component past int.MaxValue) fails closed as unsupported.
        bool apiNotSemver = diagnostics.Any(d =>
            d.Code == DiagnosticCodes.ExtensionVersionNotSemver && d.Message.StartsWith("'apiVersion'", StringComparison.Ordinal));
        Version? api = KoineExtensionApi.ParseApiVersion(manifest.ApiVersion);
        if (!apiNotSemver && (api is null || !KoineExtensionApi.IsSupported(api)))
        {
            string min = KoineExtensionApi.MinVersion.ToString(3);
            string max = KoineExtensionApi.MaxVersion.ToString(3);
            string reason = api is null || api > KoineExtensionApi.MaxVersion
                ? $"requires a newer Koine: it targets extension API {manifest.ApiVersion}, and this Koine supports {min} to {max}"
                : $"targets extension API {manifest.ApiVersion}, older than the oldest this Koine supports ({min})";
            diagnostics.Add(new Diagnostic(
                DiagnosticSeverity.Error,
                DiagnosticCodes.ExtensionApiVersionUnsupported,
                $"Extension '{manifest.Id}' {reason}.",
                new SourceSpan(1, 1, manifestPath)));
        }

        return new LoadedExtension(manifest, extensionFolder, diagnostics);
    }
}
