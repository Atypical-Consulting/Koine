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
        EmitConstruct.InfrastructureLayer, // O01, O02 #2139 #2140 (O03 #2141 ships behaviors + composition root)
        EmitConstruct.ApiLayer,            // O04 #2142
        EmitConstruct.RealtimeLayer,       // O05 #2143
    }.ToFrozenSet();

    /// <inheritdoc />
    public IReadOnlySet<EmitConstruct> UnsupportedConstructs => Unsupported;
}
