namespace Koine.Compiler;

/// <summary>
/// Per-emit configuration for the Rust backend, mapped from the CLI's <c>targets.rust.*</c> block.
/// <see cref="ModuleMap"/> remaps a bounded context's emitted Rust module name (e.g.
/// <c>billing → acme_billing</c>): the mapped value replaces the snake_case context-name head of the
/// module path the emitter computes. Keys are the <c>snake_case</c> module head the emitter computes
/// (the provider lowers the config's context names when building this map), so <see cref="RemapModule"/>
/// can match with a plain ordinal lookup. <see cref="Empty"/> applies no remapping, so emitted output
/// is byte-identical to the unconfigured emitter. <see cref="EmitApplication"/> turns on the opt-in
/// application layer (<c>--layers application</c>, issue #2164); <see cref="EmitInfrastructure"/> the opt-in
/// infrastructure layer (<c>--layers infrastructure</c>, issues #2169–#2171), which implies the application layer.
/// </summary>
internal sealed record RustEmitterOptions(
    IReadOnlyDictionary<string, string> ModuleMap,
    bool LayerFirst = false,
    bool EmitArchTest = false,
    bool ReferenceOnly = false,
    bool EmitSourceMaps = false,
    bool EmitApplication = false,
    bool EmitInfrastructure = false)
{
    /// <summary>The layer module (<c>src/domain/</c>) the layer-first layout (issue #2174) homes every context under.</summary>
    public const string DomainLayer = "domain";

    /// <summary>
    /// The full module path a bounded context emits into: the remapped snake_case context name, prefixed
    /// with the <see cref="DomainLayer"/> module under the layer-first layout (<c>domain::billing</c>).
    /// </summary>
    public string ModulePath(string snakeContext) => Layered(RemapModule(snakeContext));

    /// <summary>
    /// The module path of a shared-kernel namespace (<c>Menu__Ordering.Kernel</c> →
    /// <c>menu__ordering_kernel</c>), homed beside the context modules (so under the domain layer when
    /// layer-first).
    /// </summary>
    public string KernelModulePath(string kernelNamespace) => Layered(KernelModuleName(kernelNamespace));

    /// <summary>The layer-less module name of a shared-kernel namespace (<c>menu__ordering_kernel</c>).</summary>
    public static string KernelModuleName(string kernelNamespace) =>
        string.Join("__", kernelNamespace.Split('.')[0].Split("__").Select(RustNaming.ToSnakeCase)) + "_kernel";

    /// <summary>Prefixes <see cref="DomainLayer"/> to a module path under the layer-first layout; identity otherwise.</summary>
    public string Layered(string module) => LayerFirst ? DomainLayer + "::" + module : module;

    /// <summary>An options bag that applies no remapping and uses all defaults.</summary>
    public static readonly RustEmitterOptions Empty =
        new(new Dictionary<string, string>(StringComparer.Ordinal));

    /// <summary>
    /// Remaps a logical module path (whose first segment is a snake_case bounded-context name) to its
    /// emitted form by replacing that context head per <see cref="ModuleMap"/>. A sub-module
    /// (e.g. <c>catalog::pricing</c>) keeps its tail; an unmapped context passes through unchanged.
    /// </summary>
    public string RemapModule(string logicalModule)
    {
        if (ModuleMap.Count == 0)
        {
            return logicalModule;
        }

        var sep = logicalModule.IndexOf("::", StringComparison.Ordinal);
        var head = sep < 0 ? logicalModule : logicalModule[..sep];
        if (!ModuleMap.TryGetValue(head, out var mapped))
        {
            return logicalModule;
        }

        return sep < 0 ? mapped : mapped + logicalModule[sep..];
    }
}
