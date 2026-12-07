namespace Koine.Compiler;

/// <summary>
/// Per-emit configuration for the Kotlin backend, mapped from the CLI's <c>targets.kotlin.*</c> block.
/// <see cref="BasePackage"/> is the root package the per-context packages hang under
/// (<c>&lt;base&gt;.&lt;context&gt;</c>, e.g. <c>com.example.billing</c>), defaulting to
/// <see cref="DefaultBasePackage"/> when unconfigured. <see cref="PackageMap"/> remaps a bounded
/// context's emitted package segment (keyed by the lowercased context name the emitter computes, so a
/// lookup is a plain ordinal match). <see cref="Empty"/> applies no remapping and uses the default base
/// package, so emitted output is byte-identical to the unconfigured emitter — mirroring
/// <see cref="JavaEmitterOptions"/>, the JVM sibling. <see cref="LayerFirst"/> (issue #2216) homes each
/// context's domain types under a <c>domain</c> layer package (<c>&lt;base&gt;.domain.&lt;context&gt;</c>) and
/// <see cref="EmitArchTest"/> adds a dependency-free layer-boundary check; <see cref="ReferenceOnly"/> and
/// <see cref="EmitSourceMaps"/> (issue #2217) emit <c>TODO()</c> stub bodies and <c>.kt.map</c> sidecars.
/// <see cref="Application"/> (issue #2207, <c>--layers application</c>) adds the application layer;
/// <see cref="Infrastructure"/> (issues #2211–#2213, <c>--layers infrastructure</c>) adds the in-memory
/// infrastructure layer.
/// </summary>
internal sealed record KotlinEmitterOptions(
    string BasePackage,
    IReadOnlyDictionary<string, string> PackageMap,
    int RegexMatchTimeoutMs = KotlinEmitterOptions.DefaultRegexMatchTimeoutMs,
    bool LayerFirst = false,
    bool EmitArchTest = false,
    bool ReferenceOnly = false,
    bool EmitSourceMaps = false,
    bool Application = false,
    bool Infrastructure = false)
{
    /// <summary>The per-call regex match budget (milliseconds) a <c>matches</c> guard gets unless configured (issue #641, same as C#).</summary>
    public const int DefaultRegexMatchTimeoutMs = 1000;

    /// <summary>The base package used when none is configured — the widest-reach neutral default.</summary>
    public const string DefaultBasePackage = "koine.generated";

    /// <summary>An options bag that applies no remapping and uses all defaults.</summary>
    public static readonly KotlinEmitterOptions Empty =
        new(DefaultBasePackage, new Dictionary<string, string>(StringComparer.Ordinal));
}
