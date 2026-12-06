using Koine.Compiler.Ast;
using Koine.Compiler.Semantics.Scenarios;
using Koine.Compiler.Services;
using Koine.Execution;

namespace Koine.Compiler.Tests;

/// <summary>
/// The sandbox's resource ceiling is named wherever inside <see cref="ScenarioExecutor"/> it surfaces,
/// emit included (issue #1815). Injection seam: <c>ScenarioExecutor.EmitOverrideForTests</c>, a
/// thread-static replacement for the emit step, so the OOM is thrown rather than raced.
/// Shares <see cref="ScenarioSandboxCollection"/> because it sets the process-wide heap-limit variable.
/// </summary>
[Collection(ScenarioSandboxCollection.Name)]
public class ScenarioExecutorCeilingNoteTests
{
    private const string Model = """
        context Guarding {
          enum OrderStatus { Draft, Placed }

          entity Order identified by OrderId {
            status: OrderStatus = Draft

            command place {
              requires status == Draft
              status -> Placed
            }
          }
        }
        """;

    private static ScenarioResult RunWithEmitFailure(Exception failure, string? heapLimitHex)
    {
        var (model, diagnostics) = new KoineCompiler().Parse(Model);
        diagnostics.ShouldBeEmpty();
        var scenario = new Scenario(
            "Order",
            "place",
            new Dictionary<string, ScenarioValue>(StringComparer.Ordinal) { ["status"] = ScenarioValue.Enum("Draft") },
            new Dictionary<string, ScenarioValue>(StringComparer.Ordinal));

        string? previous = Environment.GetEnvironmentVariable(ScenarioSandbox.HeapHardLimitVariable);
        Environment.SetEnvironmentVariable(ScenarioSandbox.HeapHardLimitVariable, heapLimitHex);
        ScenarioExecutor.EmitOverrideForTests = _ => throw failure;
        try
        {
            return ScenarioExecutor.Run(new SemanticModel(model!), scenario);
        }
        finally
        {
            ScenarioExecutor.EmitOverrideForTests = null;
            Environment.SetEnvironmentVariable(ScenarioSandbox.HeapHardLimitVariable, previous);
        }
    }

    [Fact]
    public void An_OOM_during_emit_names_the_memory_ceiling()
    {
        ScenarioResult result = RunWithEmitFailure(new OutOfMemoryException(), "1000000");

        result.Ok.ShouldBeFalse();
        result.Notes.ShouldContain(n => n.Contains("memory ceiling of"));
        result.Notes.ShouldNotContain(n => n.Contains("could not be emitted to C#"));
    }

    [Fact]
    public void An_OOM_during_emit_with_no_ceiling_configured_keeps_the_generic_wording()
    {
        ScenarioResult result = RunWithEmitFailure(new OutOfMemoryException(), null);

        result.Notes.ShouldContain(n => n.Contains("The model could not be emitted to C#, so 'place' could not be executed"));
        result.Notes.ShouldNotContain(n => n.Contains("memory ceiling of"));
    }

    [Fact]
    public void A_non_ceiling_emit_failure_keeps_its_message()
    {
        ScenarioResult result = RunWithEmitFailure(new InvalidOperationException("boom"), "1000000");

        string note = result.Notes.ShouldHaveSingleItem();
        note.ShouldStartWith("The model could not be emitted to C#, so 'place' could not be executed: ");
        note.ShouldContain("boom");
    }
}
