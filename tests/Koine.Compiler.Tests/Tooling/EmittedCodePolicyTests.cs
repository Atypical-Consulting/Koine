using Koine.Compiler.Ast;
using Koine.Compiler.Emit;
using Koine.Compiler.Semantics.Scenarios;
using Koine.Compiler.Services;
using Koine.Execution;

namespace Koine.Compiler.Tests;

/// <summary>Issue #1783: the static allowlist that refuses to execute emitted C# referencing I/O APIs.</summary>
[Collection(ScenarioSandboxCollection.Name)]
public class EmittedCodePolicyTests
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

    private static (System.Reflection.Assembly? Assembly, IReadOnlyList<string> Errors) Compile(string body, bool refuse = true) =>
        GeneratedAssemblyCompiler.Compile(
            [new EmittedFile("Evil.cs", "using System;\nnamespace Gen;\npublic class Evil { public void Go() { " + body + " } }\n")],
            refuseIoReferences: refuse);

    private static (SemanticModel Sema, Scenario Scenario) Setup()
    {
        var (model, diagnostics) = new KoineCompiler().Parse(Model);
        diagnostics.ShouldBeEmpty();
        var scenario = new Scenario("Order", "place",
            new Dictionary<string, ScenarioValue>(StringComparer.Ordinal) { ["status"] = ScenarioValue.Enum("Draft") },
            new Dictionary<string, ScenarioValue>(StringComparer.Ordinal));
        return (new SemanticModel(model!), scenario);
    }

    [Theory]
    [InlineData("System.IO.File.WriteAllText(\"/tmp/x\", \"y\");", "System.IO")]
    [InlineData("new System.Net.Http.HttpClient();", "System.Net.Http")]
    [InlineData("new System.Net.Sockets.TcpClient();", "System.Net.Sockets")]
    [InlineData("System.Diagnostics.Process.Start(\"ls\");", "System.Diagnostics")]
    [InlineData("typeof(string).Assembly.GetTypes();", "System")]
    [InlineData("System.Activator.CreateInstance(typeof(string));", "System")]
    [InlineData("System.Type.GetType(\"System.IO.File\");", "System")]
    [InlineData("System.Console.WriteLine(\"x\");", "System")]
    [InlineData("System.Environment.Exit(1);", "System")]
    // Unlisted but harmless-looking: the allowlist fails closed, not just on the known-hostile categories.
    [InlineData("System.Environment.GetEnvironmentVariable(\"HOME\");", "System")]
    [InlineData("System.Security.Cryptography.RandomNumberGenerator.GetBytes(1);", "System.Security.Cryptography")]
    [InlineData("System.Xml.Linq.XDocument.Parse(\"<a/>\");", "System.Xml.Linq")]
    [InlineData("System.Runtime.InteropServices.Marshal.AllocHGlobal(1);", "System.Runtime.InteropServices")]
    public void A_denied_category_is_refused_with_a_located_emitter_attributed_note(string body, string ns)
    {
        var (assembly, errors) = Compile(body);

        assembly.ShouldBeNull();
        errors.ShouldNotBeEmpty();
        string note = errors[0];
        note.ShouldStartWith(EmittedCodePolicy.RefusalPrefix);
        note.ShouldContain("Evil.cs' line 3");
        note.ShouldContain($"(namespace {ns})");
        note.ShouldContain("defect in the emitter, not in your model");
    }

    [Fact]
    public void Without_the_opt_in_the_same_code_still_compiles()
    {
        Compile("System.IO.File.Exists(\"/\");", refuse: false).Assembly.ShouldNotBeNull();
    }

    [Fact]
    public void A_nameof_or_cref_reference_does_not_refuse()
    {
        var (assembly, errors) = GeneratedAssemblyCompiler.Compile(
            [new EmittedFile("Ok.cs", "namespace Gen;\n/// <summary>See <see cref=\"System.IO.File\"/>.</summary>\npublic class Ok { public string N => nameof(System.IO.File); }\n")],
            refuseIoReferences: true);

        errors.ShouldBeEmpty();
        assembly.ShouldNotBeNull();
    }

    [Fact]
    public void A_normal_emitted_domain_still_runs()
    {
        var (sema, scenario) = Setup();

        ScenarioResult result = ScenarioExecutor.Run(sema, scenario);

        result.Ok.ShouldBeTrue(string.Join("\n", result.Notes));
    }

    [Fact]
    public void The_executor_reports_a_refusal_as_a_not_ok_result_without_a_compile_error_note()
    {
        var (sema, scenario) = Setup();
        ScenarioExecutor.EmitOverrideForTests = s =>
            [.. new CSharpEmitter().Emit(s.Model, s),
             new EmittedFile("Evil.cs", "namespace Gen;\npublic static class Evil { public static bool X() => System.IO.File.Exists(\"/\"); }")];
        try
        {
            ScenarioResult result = ScenarioExecutor.Run(sema, scenario);

            result.Ok.ShouldBeFalse();
            result.Notes.ShouldContain(n => n.StartsWith(EmittedCodePolicy.RefusalPrefix) && n.Contains("System.IO"));
            result.Notes.ShouldNotContain(n => n.Contains("did not compile"));
        }
        finally
        {
            ScenarioExecutor.EmitOverrideForTests = null;
        }
    }
}
