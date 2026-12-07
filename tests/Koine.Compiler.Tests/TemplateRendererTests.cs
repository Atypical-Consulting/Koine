using Koine.Compiler.Diagnostics;

namespace Koine.Compiler.Tests;

/// <summary>The sandbox-safe template renderer behind template-pack emit targets (issue #1938, ADR 0031).</summary>
public class TemplateRendererTests
{
    private static readonly TemplateType Order = new(
        "OrderLine",
        "value",
        "One line of an order.",
        [
            new TemplateField("unitPrice", "Money", IsOptional: false, IsCollection: false, Doc: null),
            new TemplateField("tags", "String", IsOptional: false, IsCollection: true, Doc: null),
            new TemplateField("note", "String", IsOptional: true, IsCollection: false, Doc: null),
        ]);

    private static readonly Dictionary<string, object?> Model = new() { ["name"] = "OrderLine", ["type"] = Order };

    [Theory]
    [InlineData("{{ name | snake }}", "order_line")]
    [InlineData("{{ name | kebab }}", "order-line")]
    [InlineData("{{ name | camel }}", "orderLine")]
    [InlineData("{{ type.fields | }}", null)]
    [InlineData("{{ name | pascal | plural }}", "OrderLines")]
    [InlineData("{{ name | upper }}-{{ name | lower }}", "ORDERLINE-orderline")]
    [InlineData("{{ type.kind }}/{{ type.doc }}", "value/One line of an order.")]
    public void InterpolatesNamesThroughFilters(string template, string? expected)
    {
        string rendered = TemplateRenderer.Render(template, Model, out var diags);

        if (expected is null)
        {
            diags.ShouldNotBeEmpty();
            return;
        }

        diags.ShouldBeEmpty();
        rendered.ShouldBe(expected);
    }

    [Fact]
    public void IteratesBranchesAndDropsStandaloneTagLines()
    {
        const string template = """
            type {{ type.name }} struct {
            {{ for f in type.fields }}
              {{ f.name | pascal }} {{ if f.is_collection }}[]{{ end }}{{ if f.is_optional }}*{{ end }}{{ f.type_name | type }}{{ if loop.last }} // last{{ end }}
            {{ end }}
            }
            """;
        var options = new TemplateRenderOptions { TypeMap = new Dictionary<string, string> { ["String"] = "string" } };

        string rendered = TemplateRenderer.Render(template, Model, options, out var diags);

        diags.ShouldBeEmpty();
        rendered.ShouldBe("""
            type OrderLine struct {
              UnitPrice Money
              Tags []string
              Note *string // last
            }
            """);
    }

    [Fact]
    public void RendersIncludedPartialsFromTheGivenSetOnly()
    {
        var options = new TemplateRenderOptions { Partials = new Dictionary<string, string> { ["doc"] = "// {{ type.doc }}" } };

        TemplateRenderer.Render("{{ include \"doc\" }}", Model, options, out var ok).ShouldBe("// One line of an order.");
        ok.ShouldBeEmpty();

        TemplateRenderer.Render("{{ include \"../../etc/passwd\" }}", Model, options, out var traversal).ShouldBeEmpty();
        traversal.ShouldNotBeEmpty();
        TemplateRenderer.Render("{{ include \"missing\" }}", Model, options, out var missing).ShouldBeEmpty();
        missing.ShouldHaveSingleItem().Message.ShouldContain("no partial named 'missing'");
    }

    [Fact]
    public void TemplateAttemptingAmbientAuthorityIsRejected()
    {
        string rendered = TemplateRenderer.Render(
            "{{ system.io.file.read_all_text '/etc/passwd' }}", Model, out var diags);

        diags.ShouldNotBeEmpty();
        rendered.ShouldNotContain("root:");
        rendered.ShouldBeEmpty();
    }

    [Theory]
    [InlineData("{{ system.io.file }}", "unknown name 'system'")]
    [InlineData("{{ type.GetType }}", "'type' has no member 'GetType'")]
    [InlineData("{{ name.Length }}", "'name' has no member 'Length'")]
    [InlineData("{{ name | exec }}", "unknown filter 'exec'")]
    public void NothingBeyondTheViewModelIsReachable(string template, string message)
    {
        string rendered = TemplateRenderer.Render(template, Model, out var diags);

        rendered.ShouldBeEmpty();
        diags.ShouldHaveSingleItem().Message.ShouldContain(message);
    }

    [Fact]
    public void SyntaxErrorIsADiagnosticNamingTheTemplateAndLineNotAnException()
    {
        var options = new TemplateRenderOptions { TemplateName = "aggregate.tmpl" };

        string rendered = TemplateRenderer.Render("line one\nline two\n{{ for f in type.fields }}\n{{ f.name }}\n", Model, options, out var diags);

        rendered.ShouldBeEmpty();
        Diagnostic diag = diags.ShouldHaveSingleItem();
        diag.Code.ShouldBe(DiagnosticCodes.TemplatePackTemplateError);
        diag.Severity.ShouldBe(DiagnosticSeverity.Error);
        diag.Message.ShouldStartWith("aggregate.tmpl:3:");
        diag.Span.Line.ShouldBe(3);
        diag.Span.File.ShouldBe("aggregate.tmpl");
    }

    [Fact]
    public void RecursiveIncludeIsStoppedWithADiagnostic()
    {
        var options = new TemplateRenderOptions { Partials = new Dictionary<string, string> { ["loop"] = "x{{ include \"loop\" }}" } };

        TemplateRenderer.Render("{{ include \"loop\" }}", Model, options, out var diags).ShouldBeEmpty();

        diags.ShouldHaveSingleItem().Message.ShouldContain("nest deeper");
    }

    [Fact]
    public void AnUnsupportedViewModelValueIsADiagnosticNotAReflectiveRead()
    {
        var model = new Dictionary<string, object?> { ["file"] = new FileInfo("/etc/passwd") };

        TemplateRenderer.Render("{{ file }}", model, out var diags).ShouldBeEmpty();

        diags.ShouldNotBeEmpty();
        diags[0].Message.ShouldContain("cannot be rendered");
    }

    [Fact]
    public void ABlockTagSharingItsLineWithAnotherTagKeepsTheLineIndentation()
    {
        string rendered = TemplateRenderer.Render("a\n\t{{ if name }} {{ name }}{{ end }}\nb", Model, out var diags);

        diags.ShouldBeEmpty();
        rendered.ShouldBe("a\n\t OrderLine\nb");
    }
}
