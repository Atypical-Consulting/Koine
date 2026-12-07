using Koine.Compiler.Diagnostics;

namespace Koine.Compiler.Emit;

/// <summary>
/// An emitter whose own inputs can be wrong, independently of the model — a template-pack emit target
/// whose template fails to render (issue #1938). After <see cref="IEmitter.Emit(KoineModel, SemanticModel)"/>
/// it reports what went wrong here instead of throwing; <see cref="Services.KoineCompiler"/> appends
/// these to the compile's diagnostics, and an error among them withholds the emitted files.
/// </summary>
public interface IEmitDiagnostics
{
    /// <summary>The diagnostics of the most recent <c>Emit</c> call; empty when it succeeded.</summary>
    IReadOnlyList<Diagnostic> EmitDiagnostics { get; }
}
