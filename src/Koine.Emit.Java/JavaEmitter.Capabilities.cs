using System.Collections.Frozen;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

// What the Java target cannot emit yet (issue #2221, ADR 0033); each line is a ❌ cell of the target
// feature matrix. The change that implements a construct deletes its line here and flips its cell:
// TargetCapabilityDeclarationTests keeps the two in step.
public sealed partial class JavaEmitter
{
    private static readonly FrozenSet<EmitConstruct> Unsupported = new[]
    {
        EmitConstruct.VersionedAggregate, // T12 #2180
        EmitConstruct.Specification,      // T17 #2183
        EmitConstruct.ApplicationLayer,   // A09 #2188
        EmitConstruct.ApiLayer,           // O04 #2191
        EmitConstruct.RealtimeLayer,      // O05 #2192
        EmitConstruct.LayerFirstLayout,   // O06 #2193
        EmitConstruct.ReferenceOnly,      // O07 #2194
        EmitConstruct.SourceMaps,         // O07 #2194
    }.ToFrozenSet();

    /// <inheritdoc />
    public IReadOnlySet<EmitConstruct> UnsupportedConstructs => Unsupported;
}
