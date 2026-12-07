using System.Text.Json;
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
    /// <c>contributes</c> keys reserved for the executable tier (ADR 0025). Refused with a
    /// "not yet supported" diagnostic so a newer extension fails loudly in this Koine rather than
    /// silently doing nothing; when a kind ships it moves from here into
    /// <see cref="ExtensionContributions"/> (as <c>analyzers</c> did in #2047).
    /// </summary>
    public static readonly IReadOnlySet<string> ReservedContributionKeys = new HashSet<string>(StringComparer.Ordinal)
    {
        "emitters", "panels", "diagramRenderers", "languageServers",
    };

    private const string SupportedKinds =
        "themes, snippets, templates, commands, settings, mcpServers, exportPresets, severityProfiles, emitTargets, analyzers";

    [GeneratedRegex("^[a-z0-9][a-z0-9-]*$")]
    internal static partial Regex IdPattern();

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
        var span = new SourceSpan(1, 1, ExtensionLoader.ManifestPathOf(extensionFolder));

        // The folder canonicalized through the containment primitive ("." resolves to the root itself),
        // so `.`, `./` and `foo/.` yield the real folder name and the root compares by its real path.
        string root = ContainedPath.TryResolve(extensionFolder, ".", out string canonical, out _)
            ? Path.TrimEndingDirectorySeparator(canonical)
            : Path.TrimEndingDirectorySeparator(extensionFolder);
        var diags = new List<Diagnostic>();
        void Error(string code, string message) => diags.Add(new Diagnostic(DiagnosticSeverity.Error, code, message, span));

        // 1. id shape + id == folder name.
        string folderName = Path.GetFileName(root);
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
        // Then existence: a contained path must name an asset (a path resolving to the folder itself does not).
        IEnumerable<(string Kind, string Path, bool IsFolder)> paths =
            c.Themes.Select(t => ("themes", t.Path, false))
                .Concat(c.Snippets.Select(s => ("snippets", s.Path, false)))
                .Concat(c.Templates.Select(t => ("templates", t.Path, true)))
                .Concat(c.Analyzers.Select(a => ("analyzers", a.Path, false)));

        // `icon` is an emoji or a path; anything path-shaped is held to the same rule.
        if (manifest.Icon is { } icon && icon.IndexOfAny(['/', '\\', '.']) >= 0)
        {
            paths = paths.Append(("icon", icon, false));
        }

        foreach ((string kind, string path, bool isFolder) in paths)
        {
            if (!ContainedPath.TryResolve(extensionFolder, path, out string resolved, out PathEscapeReason reason))
            {
                Error(DiagnosticCodes.ExtensionPathEscapes, $"{kind} path '{path}' does not resolve inside the extension folder ({reason}).");
            }
            else if (isFolder
                ? Path.TrimEndingDirectorySeparator(resolved) == root
                    || !ContainedPath.TryResolve(resolved, "template.json", out string templateJson, out _)
                    || !File.Exists(templateJson)
                : !File.Exists(resolved))
            {
                Error(DiagnosticCodes.ExtensionPathMissing, isFolder
                    ? $"{kind} path '{path}' is not a template folder holding a template.json."
                    : $"{kind} path '{path}' names no file in the extension folder.");
            }
        }

        // A template-pack emit target's template folder: contained, and a real folder (issue #1938).
        foreach (EmitTargetContribution target in c.EmitTargets)
        {
            if (!ContainedPath.TryResolve(extensionFolder, target.Templates, out string resolved, out PathEscapeReason reason))
            {
                Error(DiagnosticCodes.ExtensionPathEscapes, $"emitTargets templates '{target.Templates}' does not resolve inside the extension folder ({reason}).");
            }
            else if (Path.TrimEndingDirectorySeparator(resolved) == root || !Directory.Exists(resolved))
            {
                Error(DiagnosticCodes.ExtensionPathMissing, $"emitTargets templates '{target.Templates}' is not a folder in the extension folder.");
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
                : $"'{key}' is not a contribution kind. Supported: {SupportedKinds}.");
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
            ("emitTargets", c.EmitTargets.Select(x => x.Target)),
            ("analyzers", c.Analyzers.Select(x => x.Id)),
        ];
        foreach ((string kind, IEnumerable<string> ids) in idsByKind)
        {
            foreach (string dup in ids.GroupBy(id => id, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key))
            {
                Error(DiagnosticCodes.ExtensionDuplicateContribution, $"{kind} declares '{dup}' more than once.");
            }
        }

        // Schema values the shape alone does not catch (the schema's enums, patterns and minLength).
        foreach (string problem in InvalidValues(manifest))
        {
            Error(DiagnosticCodes.ExtensionInvalidValue, problem);
        }

        // Capability kinds (kind-checked here; granted by CapabilityGranter, #1939).
        foreach (ExtensionCapabilityDeclaration cap in manifest.Capabilities.Where(cap => !ExtensionCapabilityDeclaration.KnownKinds.Contains(cap.Kind)))
        {
            Error(DiagnosticCodes.ExtensionUnknownCapability, $"Capability kind '{cap.Kind}' is unknown. Known: {string.Join(", ", ExtensionCapabilityDeclaration.KnownKinds.Order(StringComparer.Ordinal))}.");
        }

        // Capability scopes (#1939): each known kind carries exactly its own scope, non-empty and never
        // a wildcard, so a grant always names what it reaches.
        foreach (ExtensionCapabilityDeclaration cap in manifest.Capabilities.Where(cap => ExtensionCapabilityDeclaration.KnownKinds.Contains(cap.Kind)))
        {
            if (ExtensionCapability.FromDeclaration(cap, out string? problem) is null)
            {
                Error(DiagnosticCodes.ExtensionCapabilityInvalidScope, problem!);
            }
        }

        return diags;
    }

    private static readonly HashSet<string> SettingTypes = new(StringComparer.Ordinal) { "boolean", "number", "string", "enum" };
    private static readonly HashSet<string> ExportFormats = new(StringComparer.Ordinal) { "svg", "png", "plantuml" };
    private static readonly HashSet<string> Severities = new(StringComparer.Ordinal) { "none", "hidden", "info", "warning", "error" };

    /// <summary>
    /// The template stereotypes a template-pack emit target renders, one <c>&lt;name&gt;.tmpl</c> each,
    /// and the keys its <c>layout</c> may use (issue #1938).
    /// </summary>
    public static readonly IReadOnlyList<string> TemplateStereotypes = ["aggregate", "entity", "value-object", "event", "enum"];

    [GeneratedRegex(@"^\.[A-Za-z0-9]+(\.[A-Za-z0-9]+)*$")]
    private static partial Regex FileExtensionPattern();

    [GeneratedRegex("^KOI[0-9]{4}$")]
    private static partial Regex DiagnosticCodePattern();

    private static IEnumerable<string> InvalidValues(ExtensionManifest m)
    {
        ExtensionContributions c = m.Contributes;
        IEnumerable<(string Where, string Value)> required =
        [
            ("name", m.Name), ("description", m.Description), ("license", m.License),
            .. c.Themes.SelectMany(t => new[] { ("themes[].label", t.Label), ("themes[].path", t.Path) }),
            .. c.Snippets.SelectMany(s => new[] { ("snippets[].language", s.Language), ("snippets[].path", s.Path) }),
            .. c.Templates.Select(t => ("templates[].path", t.Path)),
            .. c.Commands.SelectMany(x => new[] { ("commands[].id", x.Id), ("commands[].title", x.Title) }),
            .. c.Settings.Select(x => ("settings[].label", x.Label)),
            .. c.McpServers.SelectMany(x => new[] { ("mcpServers[].label", x.Label), ("mcpServers[].command", x.Command) }),
            .. c.ExportPresets.Select(x => ("exportPresets[].label", x.Label)),
            .. c.SeverityProfiles.Select(x => ("severityProfiles[].label", x.Label)),
            .. c.EmitTargets.SelectMany(x => new[]
            {
                ("emitTargets[].displayName", x.DisplayName), ("emitTargets[].fileExtension", x.FileExtension),
                ("emitTargets[].templates", x.Templates),
            }),
            .. c.Analyzers.Select(x => ("analyzers[].path", x.Path)),
        ];
        foreach ((string where, _) in required.Where(r => string.IsNullOrWhiteSpace(r.Value)))
        {
            yield return $"'{where}' must not be blank.";
        }

        IEnumerable<(string Kind, string Id)> kebabIds =
        [
            .. c.Themes.Select(x => ("themes", x.Id)),
            .. c.McpServers.Select(x => ("mcpServers", x.Id)),
            .. c.ExportPresets.Select(x => ("exportPresets", x.Id)),
            .. c.SeverityProfiles.Select(x => ("severityProfiles", x.Id)),
            .. c.EmitTargets.Select(x => ("emitTargets target", x.Target)),
            .. c.Analyzers.Select(x => ("analyzers", x.Id)),
        ];
        foreach ((string kind, string id) in kebabIds.Where(x => !IdPattern().IsMatch(x.Id)))
        {
            yield return $"{kind} id '{id}' must match ^[a-z0-9][a-z0-9-]*$.";
        }

        // The koine:host ABI (ADR 0025): a module built for another version cannot link against this host.
        foreach (AnalyzerContribution a in c.Analyzers)
        {
            if (a.Abi != AnalyzerContribution.SupportedAbi)
            {
                yield return $"Analyzer '{a.Id}' targets koine:host ABI {a.Abi}; this Koine implements ABI {AnalyzerContribution.SupportedAbi}.";
            }

            if (!a.Path.EndsWith(".wasm", StringComparison.OrdinalIgnoreCase))
            {
                yield return $"Analyzer '{a.Id}' path '{a.Path}' must name a .wasm module.";
            }
        }

        foreach (SettingContribution s in c.Settings.Where(s => !SettingTypes.Contains(s.Type)))
        {
            yield return $"Setting '{s.Key}' has type '{s.Type}'; expected boolean, number, string or enum.";
        }

        foreach (ExportPresetContribution p in c.ExportPresets.Where(p => !ExportFormats.Contains(p.Format)))
        {
            yield return $"Export preset '{p.Id}' has format '{p.Format}'; expected svg, png or plantuml.";
        }

        foreach (SeverityProfileContribution p in c.SeverityProfiles)
        {
            foreach ((string code, string severity) in p.Rules)
            {
                if (!DiagnosticCodePattern().IsMatch(code) || !Severities.Contains(severity))
                {
                    yield return $"Severity profile '{p.Id}' maps '{code}' to '{severity}'; expected KOIxxxx → none, hidden, info, warning or error.";
                }
            }
        }

        foreach (EmitTargetContribution t in c.EmitTargets)
        {
            if (!FileExtensionPattern().IsMatch(t.FileExtension))
            {
                yield return $"Emit target '{t.Target}' has fileExtension '{t.FileExtension}'; expected a dot and letters or digits, e.g. '.go'.";
            }

            foreach (string key in t.Layout.Keys.Where(k => !TemplateStereotypes.Contains(k)))
            {
                yield return $"Emit target '{t.Target}' has a layout for '{key}'; expected one of {string.Join(", ", TemplateStereotypes)}.";
            }
        }

        IEnumerable<(string Where, JsonElement? Value)> objects =
        [
            .. c.Commands.Select(x => ($"commands '{x.Id}' args", x.Args)),
            .. c.ExportPresets.Select(x => ($"exportPresets '{x.Id}' options", x.Options)),
        ];
        foreach ((string where, _) in objects.Where(o => o.Value is { ValueKind: not JsonValueKind.Object }))
        {
            yield return $"{where} must be a JSON object.";
        }
    }
}
