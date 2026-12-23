namespace Koine.Compiler;

/// <summary>
/// The layers the Java backend can emit. <see cref="Domain"/> is always on; <see cref="Infrastructure"/>
/// (issue #241's <c>--layers infrastructure</c>, brought to Java in #1090) is opt-in, mirroring the
/// C#/Python/TypeScript selectors. The layer NAMES are target-agnostic and parsed in the provider; this
/// enum is the Java emitter's own view of them.
/// </summary>
internal enum JavaLayer
{
    /// <summary>The domain model — value objects, entities, aggregates, events, CQRS, policies, ACL.</summary>
    Domain,

    /// <summary>The opt-in wiring layer: in-memory repository implementations and the transactional outbox.</summary>
    Infrastructure,

    /// <summary>The opt-in concrete application layer (issue #2188): command/factory/query handlers, validators and wiring.</summary>
    Application,

    /// <summary>The opt-in API layer (issue #2191): a framework-free HTTP route table over the application handlers.</summary>
    Api,

    /// <summary>The opt-in realtime layer (issue #2192): a broadcaster pushing committed domain events to aggregate groups.</summary>
    Realtime,
}

/// <summary>
/// Per-emit configuration for the Java backend, mapped from the CLI's <c>targets.java.*</c> block.
/// <see cref="BasePackage"/> is the root package the per-context packages hang under
/// (<c>&lt;base&gt;.&lt;context&gt;</c>, e.g. <c>com.example.billing</c>), defaulting to
/// <see cref="DefaultBasePackage"/> when unconfigured. <see cref="PackageMap"/> remaps a bounded
/// context's emitted package segment (keyed by the lowercased context name the emitter computes, so a
/// lookup is a plain ordinal match). <see cref="Layers"/> selects which layers are emitted; <c>null</c>
/// (the default) means Domain-only. <see cref="Empty"/> applies no remapping and uses the default base
/// package, so emitted output is byte-identical to the unconfigured emitter.
/// <para>
/// <see cref="LayerFirst"/> (#2193, ADR 0029) roots the tree by layer instead of by context
/// (<c>&lt;base&gt;.domain.&lt;context&gt;</c>, <c>&lt;base&gt;.infrastructure.&lt;context&gt;</c>);
/// <see cref="EmitArchTest"/> additionally emits a dependency-free <c>LayerBoundaryTest</c>.
/// <see cref="ReferenceOnly"/> (#2194) stubs every generated body with a throwing
/// <c>UnsupportedOperationException</c>; <see cref="EmitSourceMaps"/> adds a Source Map v3 sidecar per
/// generated type file. All four default off, so unconfigured output is byte-identical.
/// </para>
/// </summary>
internal sealed record JavaEmitterOptions(
    string BasePackage,
    IReadOnlyDictionary<string, string> PackageMap,
    IReadOnlySet<JavaLayer>? Layers = null,
    int RegexMatchTimeoutMs = JavaEmitterOptions.DefaultRegexMatchTimeoutMs,
    bool LayerFirst = false,
    bool EmitArchTest = false,
    bool ReferenceOnly = false,
    bool EmitSourceMaps = false)
{
    /// <summary>The per-match regex timeout (ms) baked into the runtime's <c>KoineRegex</c>; matches the C# default.</summary>
    public const int DefaultRegexMatchTimeoutMs = 1000;

    /// <summary>The base package used when none is configured — the widest-reach neutral default.</summary>
    public const string DefaultBasePackage = "koine.generated";

    /// <summary>An options bag that applies no remapping and uses all defaults.</summary>
    public static readonly JavaEmitterOptions Empty =
        new(DefaultBasePackage, new Dictionary<string, string>(StringComparer.Ordinal));

    /// <summary>
    /// True when the opt-in Infrastructure layer was selected. The Domain layer is always emitted, so a
    /// null/empty <see cref="Layers"/> set means Domain-only — output byte-identical to Phase 1's.
    /// </summary>
    public bool EmitsInfrastructure => Layers is not null && Layers.Contains(JavaLayer.Infrastructure);

    /// <summary>True when <c>--layers</c> selected the application layer (issue #2188).</summary>
    public bool EmitsApplication => Layers is not null && Layers.Contains(JavaLayer.Application);

    /// <summary>True when <c>--layers</c> selected the API layer (issue #2191).</summary>
    public bool EmitsApi => Layers is not null && Layers.Contains(JavaLayer.Api);

    /// <summary>True when <c>--layers</c> selected the realtime layer (issue #2192).</summary>
    public bool EmitsRealtime => Layers is not null && Layers.Contains(JavaLayer.Realtime);
}
