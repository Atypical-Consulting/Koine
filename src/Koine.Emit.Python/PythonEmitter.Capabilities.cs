using System.Collections.Frozen;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

// What the Python target cannot emit yet (issue #2221, ADR 0033); each line is a ❌ cell of the target
// feature matrix. The change that implements a construct deletes its line here and flips its cell:
// TargetCapabilityDeclarationTests keeps the two in step.
public sealed partial class PythonEmitter
{
    private static readonly FrozenSet<EmitConstruct> Unsupported = FrozenSet<EmitConstruct>.Empty;

    /// <inheritdoc />
    public IReadOnlySet<EmitConstruct> UnsupportedConstructs => Unsupported;
}
