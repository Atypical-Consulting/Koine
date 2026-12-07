using Koine.Compiler.Diagnostics;

namespace Koine.Compiler.Extensions;

/// <summary>
/// A catalogue over a folder of extension folders (issue #1941) — the dev/local source the gallery is
/// built against before any registry exists. Each folder is loaded through
/// <see cref="ExtensionLoader.Discover"/>, so an entry passed the same validator CI and the client run;
/// one that did not is omitted and its diagnostics are kept on <see cref="Diagnostics"/>.
/// </summary>
public sealed class LocalExtensionCatalogue : IExtensionCatalogue
{
    private readonly IReadOnlyList<CatalogueEntry> _entries;

    /// <summary>Discover and validate every extension under <paramref name="root"/> once, now.</summary>
    public LocalExtensionCatalogue(string root)
    {
        IReadOnlyList<LoadedExtension> found = ExtensionLoader.Discover(root);
        bool Loadable(LoadedExtension e) => e.Manifest is not null && !e.Diagnostics.Any(d => d.Severity == DiagnosticSeverity.Error);
        _entries = [.. found.Where(Loadable).Select(e => CatalogueEntry.From(e.Manifest!, Path.GetFullPath(e.FolderPath)))];
        Diagnostics = [.. found.Where(e => !Loadable(e)).SelectMany(e => e.Diagnostics)];
    }

    /// <summary>The diagnostics of every extension the catalogue omitted.</summary>
    public IReadOnlyList<Diagnostic> Diagnostics { get; }

    /// <inheritdoc/>
    public Task<IReadOnlyList<CatalogueEntry>> SearchAsync(string query, CancellationToken ct)
    {
        bool Has(string s) => s.Contains(query, StringComparison.OrdinalIgnoreCase);
        return Task.FromResult<IReadOnlyList<CatalogueEntry>>(
            [.. _entries.Where(e => query.Length == 0 || Has(e.Id) || Has(e.Name) || Has(e.Description))]);
    }

    /// <inheritdoc/>
    public Task<CatalogueEntry?> GetAsync(string id, CancellationToken ct) =>
        Task.FromResult(_entries.FirstOrDefault(e => e.Id == id));
}
