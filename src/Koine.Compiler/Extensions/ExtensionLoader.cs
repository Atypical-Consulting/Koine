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

    /// <summary>Read, parse and validate the <c>koine-extension.json</c> in <paramref name="extensionFolder"/>.</summary>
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

        return new LoadedExtension(
            manifest,
            extensionFolder,
            ExtensionManifestValidator.Validate(manifest, extensionFolder, ExtensionManifestValidator.BuiltInCommandIds));
    }
}
