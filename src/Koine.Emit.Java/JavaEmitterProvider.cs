using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>Provider for the Java backend. Maps the neutral options to <see cref="JavaEmitterOptions"/>.</summary>
public sealed class JavaEmitterProvider : IEmitterProvider
{
    public string Target => "java";

    public string DisplayName => "Java";

    public string FileExtension => ".java";

    public IEmitter Create(EmitterOptions options) => new JavaEmitter(ToJavaOptions(options));

    /// <summary>
    /// Maps the neutral <see cref="EmitterOptions"/> to <see cref="JavaEmitterOptions"/>. The shared
    /// namespace map is reused as the Java package remap; context keys are lowercased to match the
    /// package heads the emitter computes (<c>Billing → billing</c>). A bag with neither a namespace map
    /// nor a layer selector maps to <see cref="JavaEmitterOptions.Empty"/>, so unconfigured targets emit
    /// byte-identical output — but a layers-ONLY bag must not collapse to Empty, or
    /// <c>--layers infrastructure</c> would silently do nothing (the same guard the Python/C# providers
    /// carry for their own layers/timeout keys).
    /// </summary>
    private static JavaEmitterOptions ToJavaOptions(EmitterOptions options)
    {
        if (options.RegexMatchTimeoutMs <= 0)
        {
            throw new ArgumentOutOfRangeException(
                nameof(options), options.RegexMatchTimeoutMs, "RegexMatchTimeoutMs must be a positive integer (milliseconds).");
        }

        if (options.NamespaceMap.Count == 0 && options.Layers is null && options.RegexMatchTimeoutMs is null
            && !IsLayerFirst(options) && !options.EmitArchTest && !options.ReferenceOnly && !options.EmitSourceMaps)
        {
            return JavaEmitterOptions.Empty;
        }

        var packageMap = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (context, package) in options.NamespaceMap)
        {
            packageMap[context.ToLowerInvariant()] = package;
        }

        return new JavaEmitterOptions(JavaEmitterOptions.DefaultBasePackage, packageMap, ParseLayers(options.Layers),
            options.RegexMatchTimeoutMs ?? JavaEmitterOptions.DefaultRegexMatchTimeoutMs,
            IsLayerFirst(options), options.EmitArchTest, options.ReferenceOnly, options.EmitSourceMaps);
    }

    private static bool IsLayerFirst(EmitterOptions options) =>
        string.Equals(options.Layout, "layerFirst", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Parses the comma-separated <c>layers</c> selector into a <see cref="JavaLayer"/> set, mirroring the
    /// C#/Python providers' parsers. <c>null</c> (the default) maps to <c>null</c> ⇒ Domain-only; the
    /// opt-in <c>infrastructure</c> (issue #241) always implies <c>domain</c>. Names are case-insensitive;
    /// unknown names are dropped here (the CLI rejects them up front). The opt-in <c>application</c> layer
    /// (issue #2188) also implies <c>domain</c>; <c>api</c> (#2191) and <c>realtime</c> (#2192) imply <c>application</c>,
    /// whose handlers the routes call and whose dispatcher seam the broadcaster implements.
    /// </summary>
    private static IReadOnlySet<JavaLayer>? ParseLayers(string? layers)
    {
        if (layers is null)
        {
            return null;
        }

        var set = new HashSet<JavaLayer> { JavaLayer.Domain };
        foreach (var name in layers.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(name, "infrastructure", StringComparison.OrdinalIgnoreCase))
            {
                set.Add(JavaLayer.Infrastructure);
            }
            else if (string.Equals(name, "application", StringComparison.OrdinalIgnoreCase))
            {
                set.Add(JavaLayer.Application);
            }
            else if (string.Equals(name, "api", StringComparison.OrdinalIgnoreCase))
            {
                set.Add(JavaLayer.Application);
                set.Add(JavaLayer.Api);
            }
            else if (string.Equals(name, "realtime", StringComparison.OrdinalIgnoreCase))
            {
                set.Add(JavaLayer.Application);
                set.Add(JavaLayer.Realtime);
            }
        }

        return set;
    }
}
