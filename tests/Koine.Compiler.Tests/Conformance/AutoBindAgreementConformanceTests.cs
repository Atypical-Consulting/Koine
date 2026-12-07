using System.Text.RegularExpressions;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Issue #1754: all seven emitters consult the shared <c>MemberAnalysis.AutoBinds</c> predicate (#1731).
/// Per-target suites prove each one alone; this proves they AGREE with each other on the same
/// reproducers. It asserts a structural, target-agnostic fact — "is the raw factory parameter passed
/// into the entity constructor call?" — never each target's literal fall-through value.
/// </summary>
/// <remarks>
/// A hardening / regression-guard test, not a red-to-green case: it passes on current <c>main</c>.
/// A failure means one emitter drifted back to name-only matching.
/// </remarks>
public class AutoBindAgreementConformanceTests
{
    // (member decl type, factory parameter, expected: parameter bound into the ctor call)
    public static TheoryData<string, string, bool> Reproducers => new()
    {
        { "Decimal", "total: Decimal", true },     // name + type + optionality agree
        { "Decimal?", "total: Decimal", true },    // non-optional param -> optional member is legal
        { "Decimal", "total: Decimal?", false },   // optional param must not bind a non-optional member (#1731)
        { "Decimal", "total: String", false },     // type shape differs
        { "Decimal", "quantity: Decimal", false }, // name differs
    };

    // Per target: emitter, the file holding the Product entity, and a regex capturing its ctor call args.
    private static readonly (string Name, Func<IEmitter> Make, Func<EmittedFile, bool> IsEntity, Regex Ctor)[] Targets =
    [
        ("csharp", () => new CSharpEmitter(), f => f.Contents.Contains("class Product"), new(@"new Product\((?<a>.*)\);")),
        ("typescript", () => new TypeScriptEmitter(), f => f.Contents.Contains("class Product "), new(@"new Product\((?<a>.*)\);")),
        ("python", () => new PythonEmitter(), f => f.Contents.Contains("class Product"), new(@"\bcls\((?<a>.*)\)")),
        ("php", () => new PhpEmitter(), f => f.RelativePath.EndsWith("/Product.php"), new(@"\$instance = new self\((?<a>.*)\);")),
        ("rust", () => new RustEmitter(), f => f.Contents.Contains("struct Product "), new(@"Self::new\((?<a>.*)\)")),
        ("kotlin", () => new KotlinEmitter(), f => f.RelativePath.EndsWith("/Product.kt"), new(@"return Product\((?<a>.*)\)")),
        ("java", () => new JavaEmitter(), f => f.RelativePath.EndsWith("/Product.java"), new(@"return new Product\((?<a>.*)\);")),
    ];

    private static readonly Regex ArgLabel = new(@"\b\w+\s*[:=]\s*(?![=:])|""[^""]*""");
    private static readonly Regex RawParam = new(@"(?<![\w.])\$?total\b");

    [Theory]
    [MemberData(nameof(Reproducers))]
    public void All_emitters_agree_on_the_auto_bind_decision(string memberType, string parameter, bool expectBound)
    {
        var src =
            $$"""
            context Shop {
              entity Product identified by ProductId {
                total: {{memberType}}

                create make({{parameter}}) {
                }
              }
            }
            """;

        var disagreements = new List<string>();
        foreach (var (name, make, isEntity, ctor) in Targets)
        {
            var result = new KoineCompiler().Compile(src, make());
            result.Success.ShouldBeTrue($"{name}: " + string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

            var calls = result.Files.Where(isEntity)
                .SelectMany(f => ctor.Matches(f.Contents).Select(m => m.Groups["a"].Value))
                .ToList();
            calls.Count.ShouldBe(1, $"{name}: expected exactly one Product constructor call in the factory");

            var bound = RawParam.IsMatch(ArgLabel.Replace(calls[0], ""));
            if (bound != expectBound)
            {
                disagreements.Add($"{name}: bound={bound} (args: {calls[0]})");
            }
        }

        disagreements.ShouldBeEmpty(
            $"member `total: {memberType}` / make({parameter}) should {(expectBound ? "" : "NOT ")}auto-bind on every emitter");
    }
}
