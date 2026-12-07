using System.Collections.Frozen;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

// What the TypeScript target cannot emit yet (issue #2221, ADR 0033); each line is a ❌ cell of the
// target feature matrix. The change that implements a construct deletes its line here and flips its
// cell: TargetCapabilityDeclarationTests keeps the two in step.
public sealed partial class TypeScriptEmitter
{
    private static readonly FrozenSet<EmitConstruct> Unsupported = new[]
    {
        EmitConstruct.ApplicationLayer,   // A09 #2107
        EmitConstruct.ApiLayer,           // O04 #2109
        EmitConstruct.RealtimeLayer,      // O05 #2110
    }.ToFrozenSet();

    /// <inheritdoc />
    public IReadOnlySet<EmitConstruct> UnsupportedConstructs => Unsupported;
}
