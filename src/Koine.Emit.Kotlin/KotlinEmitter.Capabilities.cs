using System.Collections.Frozen;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

// What the Kotlin target cannot emit yet (issue #2221, ADR 0033); each line is a ❌ cell of the target
// feature matrix. The change that implements a construct deletes its line here and flips its cell:
// TargetCapabilityDeclarationTests keeps the two in step.
public sealed partial class KotlinEmitter
{
    private static readonly FrozenSet<EmitConstruct> Unsupported = new[]
    {
        EmitConstruct.VersionedAggregate,  // T12 #2200
        EmitConstruct.Specification,       // T17 #2203
        EmitConstruct.ApplicationLayer,    // A09 #2207
        EmitConstruct.InfrastructureLayer, // O01–O03 #2211 #2212 #2213
        EmitConstruct.ApiLayer,            // O04 #2214
        EmitConstruct.RealtimeLayer,       // O05 #2215
        EmitConstruct.LayerFirstLayout,    // O06 #2216
        EmitConstruct.ReferenceOnly,       // O07 #2217
        EmitConstruct.SourceMaps,          // O07 #2217
    }.ToFrozenSet();

    /// <inheritdoc />
    public IReadOnlySet<EmitConstruct> UnsupportedConstructs => Unsupported;
}
