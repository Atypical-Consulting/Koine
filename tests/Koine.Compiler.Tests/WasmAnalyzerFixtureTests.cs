using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Extensions;
using Koine.Compiler.Semantics;
using Koine.Compiler.Services;
using Shouldly;
using Xunit;

namespace Koine.Compiler.Tests;

/// <summary>
/// Pins Studio's wasm-analyzer fixtures (#2047, <c>tooling/koine-studio/src/extensions/wasm/__fixtures__</c>)
/// to the real compiler, so the TS tests that compare the <c>unique-type-names.wasm</c> guest against them
/// prove parity with the C# validator rather than with a hand-written expectation: the model views are what
/// the koine:host ABI's view of each model is, the expected output is what
/// <see cref="SemanticValidator.ValidateUniqueTypeNames"/> reports, and the syntax tree Studio's
/// <c>modelView</c> reads is what <see cref="SyntaxTreeProvider"/> produces. The ABI version is also held
/// equal across the C# model, the schema and Studio's <c>abi.ts</c>.
/// </summary>
public class WasmAnalyzerFixtureTests
{
    // The spike's model that trips every branch: a duplicate, a reserved name, the aggregate exemption
    // and a service collision (#1940).
    private const string Tricky = """
        context A {
          value Money { amount: Decimal }
          value Money { amount: Decimal }
          value String { v: Int }
          aggregate Money root Order {
            entity Order identified by OrderId { n: Int }
          }
          service Money { operation zero(): Int = 0 }
        }
        context B { value Money { amount: Decimal } }
        """;

    private static string RepoRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Koine.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException($"no Koine.slnx above {AppContext.BaseDirectory}");
    }

    private static string WasmDir() => Path.Combine(RepoRoot(), "tooling", "koine-studio", "src", "extensions", "wasm");

    private static string Fixture(string name) =>
        File.ReadAllText(Path.Combine(WasmDir(), "__fixtures__", name)).ReplaceLineEndings("\n");

    /// <summary>The koine:host ABI v1 model view (see abi.ts): per context its types, then its services.</summary>
    private static string ModelView(KoineModel model)
    {
        var sb = new StringBuilder();
        foreach (ContextNode ctx in model.Contexts)
        {
            sb.Append("C\t").Append(ctx.Name).Append('\n');
            foreach (TypeDecl t in ctx.AllTypeDecls())
            {
                string kind = t.GetType().Name.Replace("Decl", string.Empty, StringComparison.Ordinal);
                sb.Append($"T\t{t.Name}\t{kind}\t{t.Span.Line}\t{t.Span.Column}\n");
            }

            foreach (ServiceDecl s in ctx.Services)
            {
                sb.Append($"S\t{s.Name}\t{s.Span.Line}\t{s.Span.Column}\n");
            }
        }

        return sb.ToString();
    }

    private static string Validator(KoineModel model)
    {
        var sink = new List<Diagnostic>();
        SemanticValidator.ValidateUniqueTypeNames(model, sink);
        return string.Concat(sink.Select(d => $"{d.Code}\t{d.Line}\t{d.Column}\t{d.Message}\n"));
    }

    private static KoineModel ParseTricky() => new KoineCompiler().Parse(Tricky).Model!;

    private static KoineModel ParsePizzeria()
    {
        List<SourceFile> files = Directory.EnumerateFiles(Path.Combine(RepoRoot(), "templates", "pizzeria"), "*.koi")
            .Order(StringComparer.Ordinal).Select(p => new SourceFile(p, File.ReadAllText(p))).ToList();
        return new KoineCompiler().Parse(files).Model!;
    }

    [Fact]
    public void The_tricky_fixtures_are_the_real_view_and_the_real_validator_output()
    {
        KoineModel model = ParseTricky();
        Fixture("view-tricky.txt").ShouldBe(ModelView(model));
        Fixture("expected-tricky.txt").ShouldBe(Validator(model));
        Validator(model).Split('\n', StringSplitOptions.RemoveEmptyEntries).Length.ShouldBe(3);
    }

    [Fact]
    public void The_pizzeria_view_is_the_real_view_and_the_validator_finds_nothing()
    {
        KoineModel model = ParsePizzeria();
        Fixture("view-pizzeria.txt").ShouldBe(ModelView(model));
        Validator(model).ShouldBeEmpty(); // the TS test expects the guest's output to be '' too
    }

    [Fact]
    public void The_syntax_tree_fixture_is_what_koine_syntaxTree_returns()
    {
        string actual = JsonSerializer.Serialize(
            SyntaxTreeProvider.Build(ParseTricky(), Tricky), new JsonSerializerOptions(JsonSerializerDefaults.Web));
        JsonNode.DeepEquals(JsonNode.Parse(actual), JsonNode.Parse(Fixture("syntax-tree-tricky.json"))).ShouldBeTrue();
    }

    [Fact]
    public void The_abi_version_is_one_number_across_the_model_the_schema_and_Studio()
    {
        using JsonDocument schema = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "extensions", "koine-extension.schema.json")));
        schema.RootElement.GetProperty("properties").GetProperty("contributes").GetProperty("properties")
            .GetProperty("analyzers").GetProperty("items").GetProperty("properties").GetProperty("abi")
            .GetProperty("const").GetInt32().ShouldBe(AnalyzerContribution.SupportedAbi);
        File.ReadAllText(Path.Combine(WasmDir(), "abi.ts"))
            .ShouldContain($"export const ABI_VERSION = {AnalyzerContribution.SupportedAbi};");
    }
}
