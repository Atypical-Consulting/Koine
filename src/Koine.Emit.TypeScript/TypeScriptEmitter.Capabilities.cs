using Koine.Compiler.Emit;

namespace Koine.Compiler;

// What the TypeScript target cannot emit yet (issue #2221, ADR 0033): nothing — every row of the target
// feature matrix is ✅ since the API layer (O04, #2109). A construct that regresses to ❌ goes back in
// here as a set, with its matrix cell flipped: TargetCapabilityDeclarationTests keeps the two in step.
public sealed partial class TypeScriptEmitter
{
    /// <inheritdoc />
    public IReadOnlySet<EmitConstruct> UnsupportedConstructs => EmitConstructs.None;
}
