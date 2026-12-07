using System.Collections.Frozen;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

// What the Rust target cannot emit yet (issue #2221, ADR 0033); each line is a ❌ cell of the target
// feature matrix. The change that implements a construct deletes its line here and flips its cell:
// TargetCapabilityDeclarationTests keeps the two in step.
public sealed partial class RustEmitter
{
    private static readonly FrozenSet<EmitConstruct> Unsupported = new[]
    {
        EmitConstruct.VersionedAggregate,  // T12 #2151
        EmitConstruct.StateMachine,        // T15 #2152
        EmitConstruct.Specification,       // T17 #2154
        EmitConstruct.DomainService,       // T18 #2155
        EmitConstruct.UseCase,             // A02 #2159
        EmitConstruct.Policy,              // A05 #2161
        EmitConstruct.Subscriber,          // A08 #2163
        EmitConstruct.AclTranslator,       // S04 #2168
        EmitConstruct.ApplicationLayer,    // A09 #2164
        EmitConstruct.InfrastructureLayer, // O01–O03 #2169 #2170 #2171
        EmitConstruct.ApiLayer,            // O04 #2172
        EmitConstruct.RealtimeLayer,       // O05 #2173
        EmitConstruct.LayerFirstLayout,    // O06 #2174
        EmitConstruct.ReferenceOnly,       // O07 #2175
        EmitConstruct.SourceMaps,          // O07 #2175
    }.ToFrozenSet();

    /// <inheritdoc />
    public IReadOnlySet<EmitConstruct> UnsupportedConstructs => Unsupported;
}
