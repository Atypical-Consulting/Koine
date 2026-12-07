using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using System.Runtime.Loader;

namespace Koine.Compiler.Extensions;

/// <summary>
/// A collectible <see cref="AssemblyLoadContext"/>, one per .NET extension folder (issue #1939). It
/// resolves the extension's <b>own</b> dependencies from its folder (through its <c>.deps.json</c> when
/// there is one) while sharing every assembly the host itself ships — <c>Koine.Compiler</c> above all —
/// so an <c>IEmitterProvider</c> or <c>IModelAnalyzer</c> built against the contract is assignable to
/// the host's interface type. Two extensions may therefore carry different versions of a dependency
/// <b>the host does not ship</b> (one the host does ship always binds to the host's copy), and
/// <see cref="Dispose"/> lets a host that holds the context unload the extension's assemblies.
/// </summary>
/// <remarks>
/// <b>This is dependency isolation and unload, not a security or resource boundary.</b> Code loaded
/// here runs in the host process with the host's full authority: it can read and write files, open
/// sockets and start processes, and nothing bounds its CPU or memory. A plugin that never returns is
/// not stopped, because .NET cannot abort a running managed thread
/// (<see href="https://github.com/Atypical-Consulting/Koine/blob/main/adr/0011-scenario-execution-sandbox.md">ADR 0011</see>).
/// In-process .NET extensions are trusted code (ADR 0020). The <c>koine.config</c> seams
/// (<c>EmitterLoader</c>/<c>AnalyzerLoader</c>) keep their plugins for the life of the process and
/// never unload them. Unload is also best-effort: a plugin that
/// leaves a static reference, a running thread or a registered callback behind keeps its context
/// alive, so callers must treat "disabled" as authoritative for behaviour (drop the plugin's
/// contributions) even when its assembly lingers.
/// </remarks>
public sealed class KoineExtensionLoadContext : AssemblyLoadContext, IDisposable
{
    private const string PluginLoadingIsTrimUnsafe =
        "Loads external, user-supplied plugin assemblies named in koine.config. This is a CLI and MCP " +
        "filesystem feature; the only trimmed build (the browser-wasm publish) does no plugin loading, " +
        "and external plugin assemblies are never part of a trimmed bundle.";

    // Simple names the default context can resolve on its own (the host's trusted platform
    // assemblies: the framework, Koine.Compiler and the host's own dependencies).
    private static readonly Lazy<HashSet<string>> HostAssemblyNames = new(() =>
        new HashSet<string>(
            ((AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string) ?? "")
                .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
                .Select(Path.GetFileNameWithoutExtension)
                .OfType<string>(),
            StringComparer.OrdinalIgnoreCase));

    private readonly string _folder;
    private readonly AssemblyDependencyResolver? _resolver;

    /// <summary>
    /// A context for the extension in <paramref name="extensionFolder"/>. When
    /// <paramref name="mainAssemblyPath"/> is given, its <c>.deps.json</c> drives dependency resolution;
    /// otherwise (or when it names nothing) a dependency is looked up as <c>&lt;name&gt;.dll</c> in the folder.
    /// </summary>
    public KoineExtensionLoadContext(string extensionFolder, string? mainAssemblyPath = null)
        : base($"koine-extension:{Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(extensionFolder)))}", isCollectible: true)
    {
        _folder = Path.GetFullPath(extensionFolder);
        if (mainAssemblyPath is not null)
        {
            try
            {
                _resolver = new AssemblyDependencyResolver(Path.GetFullPath(mainAssemblyPath));
            }
            catch (InvalidOperationException)
            {
                // No host policy to read .deps.json with (e.g. a single-file host): probe the folder.
            }
        }
    }

    /// <inheritdoc/>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = PluginLoadingIsTrimUnsafe)]
    protected override Assembly? Load(AssemblyName assemblyName)
    {
        // Shared with the host: anything the default context already holds or can resolve itself.
        // Returning null defers to the default context, so contract types unify across the boundary.
        if (assemblyName.Name is not { } name
            || HostAssemblyNames.Value.Contains(name)
            || Default.Assemblies.Any(a => string.Equals(a.GetName().Name, name, StringComparison.OrdinalIgnoreCase)))
        {
            return null;
        }

        string? path = _resolver?.ResolveAssemblyToPath(assemblyName);
        if (path is null)
        {
            // The name comes from the plugin's own metadata, so it goes through the containment
            // primitive: a dependency is only ever probed inside the extension folder.
            path = ContainedPath.TryResolve(_folder, name + ".dll", out string candidate, out _) && File.Exists(candidate)
                ? candidate
                : null;
        }

        return path is null ? null : LoadFromAssemblyPath(path);
    }

    /// <inheritdoc/>
    protected override IntPtr LoadUnmanagedDll(string unmanagedDllName) =>
        _resolver?.ResolveUnmanagedDllToPath(unmanagedDllName) is { } path ? LoadUnmanagedDllFromPath(path) : IntPtr.Zero;

    /// <summary>Begin unloading this extension's assemblies (best-effort; see the type remarks).</summary>
    public void Dispose() => Unload();

    // The koine.config seams' contexts, one per plugin folder, so two assemblies of one extension share
    // a context (and each other's types). They live as long as the process: nothing disables them.
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, KoineExtensionLoadContext> PluginContexts =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    /// <summary>
    /// Load the plugin assembly at <paramref name="assemblyPath"/> into the context for its folder.
    /// Throws like <see cref="AssemblyLoadContext.LoadFromAssemblyPath"/> when the file is not a
    /// loadable assembly.
    /// </summary>
    [UnconditionalSuppressMessage("Trimming", "IL2026", Justification = PluginLoadingIsTrimUnsafe)]
    internal static Assembly LoadPlugin(string assemblyPath)
    {
        string full = Path.GetFullPath(assemblyPath);
        KoineExtensionLoadContext context =
            PluginContexts.GetOrAdd(Path.GetDirectoryName(full)!, folder => new KoineExtensionLoadContext(folder, full));
        return context.LoadFromAssemblyPath(full);
    }
}
