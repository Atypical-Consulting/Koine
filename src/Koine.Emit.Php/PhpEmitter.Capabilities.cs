using System.Collections.Frozen;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

// What the PHP target cannot emit yet (issue #2221, ADR 0033); each line is a ❌ cell of the target
// feature matrix. The change that implements a construct deletes its line here and flips its cell:
// TargetCapabilityDeclarationTests keeps the two in step.
public sealed partial class PhpEmitter
{
    private static readonly FrozenSet<EmitConstruct> Unsupported = new[]
    {
        EmitConstruct.StateMachine,        // T15 #2130
        EmitConstruct.ApplicationLayer,    // A09 #2136
        EmitConstruct.InfrastructureLayer, // O01–O03 #2139 #2140 #2141
        EmitConstruct.ApiLayer,            // O04 #2142
        EmitConstruct.RealtimeLayer,       // O05 #2143
        EmitConstruct.LayerFirstLayout,    // O06 #2144
        EmitConstruct.ReferenceOnly,       // O07 #2145
        EmitConstruct.SourceMaps,          // O07 #2145
    }.ToFrozenSet();

    /// <inheritdoc />
    public IReadOnlySet<EmitConstruct> UnsupportedConstructs => Unsupported;
}
