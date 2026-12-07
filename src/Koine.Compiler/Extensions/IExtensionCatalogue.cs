namespace Koine.Compiler.Extensions;

/// <summary>
/// What a gallery shows about an extension BEFORE it is installed (issue #1941): identity, the
/// extension API it targets, and — unlike Zed's three-key index — the capabilities it declares, so a
/// user sees what it will ask for before anything is downloaded.
/// </summary>
/// <param name="Id">The extension id.</param>
/// <param name="Version">The extension's own semver.</param>
/// <param name="ApiVersion">The extension API it targets (see <see cref="KoineExtensionApi"/>).</param>
/// <param name="Name">The display name.</param>
/// <param name="Description">The one-line description.</param>
/// <param name="License">The SPDX license.</param>
/// <param name="Capabilities">The declared capabilities, typed.</param>
/// <param name="Kinds">The contribution kinds it ships (<c>themes</c>, <c>mcpServers</c>, …), in manifest order.</param>
/// <param name="ArtifactUrl">Where the installable artifact lives: a folder or archive path for a local source.</param>
/// <param name="SourceUrl">The author's repository, when declared.</param>
/// <param name="Sha256">The artifact's expected SHA-256 (lowercase hex), when the source publishes one.</param>
public sealed record CatalogueEntry(
    string Id,
    string Version,
    string ApiVersion,
    string Name,
    string Description,
    string License,
    IReadOnlyList<ExtensionCapability> Capabilities,
    IReadOnlyList<string> Kinds,
    string? ArtifactUrl,
    string? SourceUrl,
    string? Sha256 = null)
{
    /// <summary>Describe a validated manifest. Only call on a manifest with no error diagnostics: its capabilities all type.</summary>
    internal static CatalogueEntry From(ExtensionManifest m, string? artifact, string? sha256 = null) => new(
        m.Id,
        m.Version,
        m.ApiVersion,
        m.Name,
        m.Description,
        m.License,
        [.. m.Capabilities.Select(d => ExtensionCapability.FromDeclaration(d, out _)).OfType<ExtensionCapability>()],
        KindsOf(m.Contributes),
        artifact,
        m.Repository,
        sha256);

    private static IReadOnlyList<string> KindsOf(ExtensionContributions c) =>
    [
        .. new (string Kind, int Count)[]
        {
            ("themes", c.Themes.Count), ("snippets", c.Snippets.Count), ("templates", c.Templates.Count),
            ("commands", c.Commands.Count), ("settings", c.Settings.Count), ("mcpServers", c.McpServers.Count),
            ("exportPresets", c.ExportPresets.Count), ("severityProfiles", c.SeverityProfiles.Count),
            ("emitTargets", c.EmitTargets.Count), ("analyzers", c.Analyzers.Count),
        }.Where(k => k.Count > 0).Select(k => k.Kind),
    ];
}

/// <summary>
/// A source of installable extensions (issue #1941). The local folder source ships first; a remote
/// index source implements the same interface, so the gallery and <c>koine ext</c> never change.
/// </summary>
public interface IExtensionCatalogue
{
    /// <summary>Every entry whose id, name or description contains <paramref name="query"/> (case-insensitive); all of them for an empty query.</summary>
    Task<IReadOnlyList<CatalogueEntry>> SearchAsync(string query, CancellationToken ct);

    /// <summary>The entry with this exact id, or <see langword="null"/>.</summary>
    Task<CatalogueEntry?> GetAsync(string id, CancellationToken ct);
}
