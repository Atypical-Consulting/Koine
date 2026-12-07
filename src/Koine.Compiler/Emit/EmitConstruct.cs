using System.Collections.Frozen;

namespace Koine.Compiler.Emit;

/// <summary>
/// A Koine construct, or an opt-in emit option, that a code target may not be able to emit yet
/// (issue #2221, ADR 0033). Each value names a <em>Koine</em> concept (the row of the target feature
/// matrix it stands for is in brackets), never a target-language one, so the set stays target-agnostic.
/// An emitter declares the values it cannot emit through <see cref="IEmitter.UnsupportedConstructs"/>;
/// <see cref="Services.KoineCompiler"/> then warns once per occurrence instead of letting the construct
/// silently vanish from the output.
/// </summary>
public enum EmitConstruct
{
    /// <summary>A <c>versioned</c> aggregate's optimistic concurrency [T12].</summary>
    VersionedAggregate,

    /// <summary>A <c>states</c> block's legal-transition guards [T15].</summary>
    StateMachine,

    /// <summary>A <c>spec</c> declaration [T17].</summary>
    Specification,

    /// <summary>A domain service's operations [T18].</summary>
    DomainService,

    /// <summary>An application-service use case [A02].</summary>
    UseCase,

    /// <summary>A <c>policy</c> reacting to an event [A05].</summary>
    Policy,

    /// <summary>A <c>subscribe</c> to another context's integration event [A08].</summary>
    Subscriber,

    /// <summary>An anti-corruption-layer translator on a context-map relation [S04].</summary>
    AclTranslator,

    /// <summary>The <c>application</c> value of <c>--layers</c> [A09].</summary>
    ApplicationLayer,

    /// <summary>The <c>infrastructure</c> value of <c>--layers</c> [O01–O03].</summary>
    InfrastructureLayer,

    /// <summary>The <c>api</c> value of <c>--layers</c> [O04].</summary>
    ApiLayer,

    /// <summary>The <c>realtime</c> value of <c>--layers</c> [O05].</summary>
    RealtimeLayer,

    /// <summary>The <c>layerFirst</c> layout and its architecture test [O06].</summary>
    LayerFirstLayout,

    /// <summary>The <c>--reference-only</c> contract surface [O07].</summary>
    ReferenceOnly,

    /// <summary>The <c>--source-maps</c> debug info [O07].</summary>
    SourceMaps,
}

/// <summary>Helpers for <see cref="EmitConstruct"/> declarations.</summary>
public static class EmitConstructs
{
    /// <summary>The empty declaration: the emitter supports every construct (the C# reference, doc emitters).</summary>
    public static readonly IReadOnlySet<EmitConstruct> None = FrozenSet<EmitConstruct>.Empty;

    /// <summary>
    /// The option-driven constructs a build asks for through <paramref name="options"/>: each
    /// <c>--layers</c> value beyond <c>domain</c>, the <c>layerFirst</c> layout (or its architecture
    /// test), <c>--reference-only</c> and <c>--source-maps</c>.
    /// </summary>
    public static IEnumerable<EmitConstruct> RequestedBy(EmitterOptions options)
    {
        foreach (var layer in (options.Layers ?? string.Empty)
                     .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            EmitConstruct? construct = layer.ToLowerInvariant() switch
            {
                "application" => EmitConstruct.ApplicationLayer,
                "infrastructure" => EmitConstruct.InfrastructureLayer,
                "api" => EmitConstruct.ApiLayer,
                "realtime" => EmitConstruct.RealtimeLayer,
                _ => null,
            };
            if (construct is { } c)
            {
                yield return c;
            }
        }

        if (options.EmitArchTest || string.Equals(options.Layout, "layerFirst", StringComparison.OrdinalIgnoreCase))
        {
            yield return EmitConstruct.LayerFirstLayout;
        }

        if (options.ReferenceOnly)
        {
            yield return EmitConstruct.ReferenceOnly;
        }

        if (options.EmitSourceMaps)
        {
            yield return EmitConstruct.SourceMaps;
        }
    }
}
