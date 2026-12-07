using System.Collections.Frozen;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

// What the Python target cannot emit yet (issue #2221, ADR 0033); each line is a ❌ cell of the target
// feature matrix. The change that implements a construct deletes its line here and flips its cell:
// TargetCapabilityDeclarationTests keeps the two in step.
public sealed partial class PythonEmitter
{
    private static readonly FrozenSet<EmitConstruct> Unsupported = new[]
    {
        EmitConstruct.Specification,    // T17 #2113
        EmitConstruct.Subscriber,       // A08 #2118
        EmitConstruct.ApplicationLayer, // A09 #2119
        EmitConstruct.ApiLayer,         // O04 #2121
        EmitConstruct.RealtimeLayer,    // O05 #2122
        EmitConstruct.LayerFirstLayout, // O06 #2124
        EmitConstruct.ReferenceOnly,    // O07 #2125
        EmitConstruct.SourceMaps,       // O07 #2125
    }.ToFrozenSet();

    /// <inheritdoc />
    public IReadOnlySet<EmitConstruct> UnsupportedConstructs => Unsupported;
}
