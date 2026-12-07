using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>Provider for the Kotlin backend. Maps the neutral options to <see cref="KotlinEmitterOptions"/>.</summary>
public sealed class KotlinEmitterProvider : IEmitterProvider
{
    /// <summary>The <c>NamespaceMap</c> key that configures the base package instead of remapping one context.</summary>
    internal const string BasePackageKey = "*";

    public string Target => "kotlin";

    public string DisplayName => "Kotlin";

    public string FileExtension => ".kt";

    public IEmitter Create(EmitterOptions options) => new KotlinEmitter(ToKotlinOptions(options));

    /// <summary>
    /// Maps the neutral <see cref="EmitterOptions"/> to <see cref="KotlinEmitterOptions"/>. The shared
    /// namespace map is reused as the Kotlin package remap; context keys are lowercased to match the
    /// package heads the emitter computes (<c>Billing → billing</c>). An empty bag maps to
    /// <see cref="KotlinEmitterOptions.Empty"/>, so unconfigured targets emit byte-identical output.
    /// </summary>
    private static KotlinEmitterOptions ToKotlinOptions(EmitterOptions options)
    {
        var timeout = options.RegexMatchTimeoutMs ?? KotlinEmitterOptions.DefaultRegexMatchTimeoutMs;
        var layerFirst = string.Equals(options.Layout, "layerFirst", StringComparison.OrdinalIgnoreCase);
        var layers = options.Layers?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? [];
        var application = layers.Contains("application", StringComparer.OrdinalIgnoreCase);
        var infrastructure = layers.Contains("infrastructure", StringComparer.OrdinalIgnoreCase);
        if (options.NamespaceMap.Count == 0 && timeout == KotlinEmitterOptions.DefaultRegexMatchTimeoutMs
            && !layerFirst && !options.EmitArchTest && !options.ReferenceOnly && !options.EmitSourceMaps && !application && !infrastructure)
        {
            return KotlinEmitterOptions.Empty;
        }

        // The reserved `*` key (targets.kotlin.namespaces.* = "com.acme") sets the BASE package every
        // un-remapped context hangs under; no context can be named `*`, so it never collides with a remap.
        var basePackage = KotlinEmitterOptions.DefaultBasePackage;
        var packageMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (context, package) in options.NamespaceMap)
        {
            if (context == BasePackageKey)
            {
                basePackage = package;
            }
            else
            {
                packageMap[context.ToLowerInvariant()] = package;
            }
        }

        return new KotlinEmitterOptions(
            basePackage, packageMap, timeout, layerFirst, options.EmitArchTest, options.ReferenceOnly, options.EmitSourceMaps, application, infrastructure);
    }
}
