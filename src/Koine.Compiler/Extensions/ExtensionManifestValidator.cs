using System.Text.RegularExpressions;
using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;

namespace Koine.Compiler.Extensions;

/// <summary>
/// The rules a <c>koine-extension.json</c> must satisfy beyond its JSON shape (issue #1937): the id
/// equals the folder, versions are semver, every path stays inside the folder, commands run only
/// existing commands, settings are namespaced, unknown or executable contribution kinds are refused,
/// ids are unique per kind, and capability kinds are known. One implementation, shared by the CLI
/// (<c>koine ext validate</c>) and both Studio hosts.
/// </summary>
public static partial class ExtensionManifestValidator
{
    /// <summary>
    /// The Studio command ids a <c>commands</c> contribution may name in <c>runs</c> — the ids
    /// registered in <c>tooling/koine-studio/src/shell/commandWiring.ts</c> (a test keeps the two in
    /// step). The parameterized <c>goto:</c> family is deliberately absent.
    /// </summary>
    public static readonly IReadOnlySet<string> BuiltInCommandIds = new HashSet<string>(StringComparer.Ordinal)
    {
        "undo", "redo", "format", "home", "open-folder", "search", "new-model", "save-all", "share", "check",
        "generate-project", "export-source-zip", "export-diagram-svg", "export-diagram-png",
        "export-diagram-plantuml", "copy-diagram-mermaid", "save-project-to-disk", "toggle-theme", "prefs",
        "help", "about", "view-preview", "view-glossary", "view-decisions", "view-notes", "view-diagrams",
        "split-code-canvas", "view-contextmap", "view-check", "view-scenarios", "view-assistant",
        "assistant-explain", "add-comment", "view-review", "stop-compile",
    };

    /// <summary>
    /// <c>contributes</c> keys reserved for the executable tier (ADR 0025, #2047). Refused with a
    /// "not yet supported" diagnostic so a newer extension fails loudly in this Koine rather than
    /// silently doing nothing; when a kind ships it moves from here into
    /// <see cref="ExtensionContributions"/>.
    /// </summary>
    public static readonly IReadOnlySet<string> ReservedContributionKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "analyzers", "emitters", "panels", "diagramRenderers", "languageServers",
    };

    private const string DeclarativeKinds =
        "themes, snippets, templates, commands, settings, mcpServers, exportPresets, severityProfiles";

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*$")]
    private static partial Regex IdPattern();

    // Semver 2.0.0's own recommended regex (https://semver.org).
    [GeneratedRegex(@"^(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)(?:-((?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*)(?:\.(?:0|[1-9]\d*|\d*[a-zA-Z-][0-9a-zA-Z-]*))*))?(?:\+([0-9a-zA-Z-]+(?:\.[0-9a-zA-Z-]+)*))?$")]
    private static partial Regex SemverPattern();

    /// <summary>
    /// Validate <paramref name="manifest"/>, read from <paramref name="extensionFolder"/>, against the
    /// Stage 0 rules. <paramref name="knownCommandIds"/> is the set a command contribution may run
    /// (normally <see cref="BuiltInCommandIds"/>). Every diagnostic is an error located at the
    /// manifest file; an empty list means the extension is loadable.
    /// </summary>
    public static IReadOnlyList<Diagnostic> Validate(
        ExtensionManifest manifest, string extensionFolder, IReadOnlySet<string> knownCommandIds)
    {
        var span = new SourceSpan(1, 1, Path.Combine(extensionFolder, ExtensionManifest.FileName));
        var diags = new List<Diagnostic>();
        void Error(string code, string message) => diags.Add(new Diagnostic(DiagnosticSeverity.Error, code, message, span));

        // 1. id shape + id == folder name.
        string folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(extensionFolder));
        if (!IdPattern().IsMatch(manifest.Id))
        {
            Error(DiagnosticCodes.ExtensionIdMismatch, $"Extension id '{manifest.Id}' must match ^[a-z0-9][a-z0-9-]*$.");
        }
        else if (manifest.Id != folderName)
        {
            Error(DiagnosticCodes.ExtensionIdMismatch, $"Extension id '{manifest.Id}' must equal its folder name '{folderName}'.");
        }

        // 2. semver.
        foreach ((string field, string value) in new[] { ("version", manifest.Version), ("apiVersion", manifest.ApiVersion) })
        {
            if (!SemverPattern().IsMatch(value))
            {
                Error(DiagnosticCodes.ExtensionVersionNotSemver, $"'{field}' value '{value}' is not a valid semantic version (MAJOR.MINOR.PATCH).");
            }
        }

        // 3. path containment — through the shared containment primitive (#1942), never a string prefix check.
        ExtensionContributions c = manifest.Contributes;
        IEnumerable<(string Kind, string Path)> paths =
            c.Themes.Select(t => ("themes", t.Path))
                .Concat(c.Snippets.Select(s => ("snippets", s.Path)))
                .Concat(c.Templates.Select(t => ("templates", t.Path)));
        foreach ((string kind, string path) in paths)
        {
            if (!ContainedPath.TryResolve(extensionFolder, path, out _, out PathEscapeReason reason))
            {
                Error(DiagnosticCodes.ExtensionPathEscapes, $"{kind} path '{path}' does not resolve inside the extension folder ({reason}).");
            }
        }

        // 4. commands run only existing commands.
        foreach (CommandContribution command in c.Commands.Where(cmd => !knownCommandIds.Contains(cmd.Runs)))
        {
            Error(DiagnosticCodes.ExtensionUnknownCommand, $"Command '{command.Id}' runs '{command.Runs}', which is not an existing command.");
        }

        // 5. settings namespaced by the extension id.
        foreach (SettingContribution setting in c.Settings.Where(s => !s.Key.StartsWith(manifest.Id + ".", StringComparison.Ordinal)))
        {
            Error(DiagnosticCodes.ExtensionSettingNotNamespaced, $"Setting '{setting.Key}' must be prefixed with '{manifest.Id}.'.");
        }

        // 6. unknown / reserved contribution keys.
        foreach (string key in c.UnrecognizedKeys)
        {
            Error(DiagnosticCodes.ExtensionUnsupportedContribution, ReservedContributionKeys.Contains(key)
                ? $"Contribution kind '{key}' is reserved for executable extensions, which this version of Koine does not support yet."
                : $"'{key}' is not a contribution kind. Supported: {DeclarativeKinds}.");
        }

        // 7. ids unique per kind.
        IEnumerable<(string Kind, IEnumerable<string> Ids)> idsByKind =
        [
            ("themes", c.Themes.Select(x => x.Id)),
            ("commands", c.Commands.Select(x => x.Id)),
            ("settings", c.Settings.Select(x => x.Key)),
            ("mcpServers", c.McpServers.Select(x => x.Id)),
            ("exportPresets", c.ExportPresets.Select(x => x.Id)),
            ("severityProfiles", c.SeverityProfiles.Select(x => x.Id)),
        ];
        foreach ((string kind, IEnumerable<string> ids) in idsByKind)
        {
            foreach (string dup in ids.GroupBy(id => id, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key))
            {
                Error(DiagnosticCodes.ExtensionDuplicateContribution, $"{kind} declares '{dup}' more than once.");
            }
        }

        // Capability kinds (parsed and kind-checked here; granted by Stage 1, #1939).
        foreach (ExtensionCapabilityDeclaration cap in manifest.Capabilities.Where(cap => !ExtensionCapabilityDeclaration.KnownKinds.Contains(cap.Kind)))
        {
            Error(DiagnosticCodes.ExtensionUnknownCapability, $"Capability kind '{cap.Kind}' is unknown. Known: {string.Join(", ", ExtensionCapabilityDeclaration.KnownKinds.Order(StringComparer.Ordinal))}.");
        }

        return diags;
    }
}
