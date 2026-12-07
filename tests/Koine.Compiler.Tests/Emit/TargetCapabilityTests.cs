using Koine.Cli.Commands;
using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;
using Shouldly;
using Xunit;

namespace Koine.Compiler.Tests;

/// <summary>
/// Issue #2221 / ADR 0033: a code target that cannot emit a construct reports a KOI1701 warning per
/// occurrence instead of silently dropping it, from the emitter's own
/// <see cref="IEmitter.UnsupportedConstructs"/> declaration, and that declaration stays in step with
/// the target feature matrix page.
/// </summary>
public class TargetCapabilityTests
{
    /// <summary>The matrix's code-target columns, in page order.</summary>
    private static readonly string[] MatrixTargets = ["csharp", "typescript", "python", "php", "rust", "java", "kotlin"];

    /// <summary>Which construct each matrix row stands for.</summary>
    private static readonly Dictionary<string, EmitConstruct[]> RowConstructs = new(StringComparer.Ordinal)
    {
        ["T12"] = [EmitConstruct.VersionedAggregate],
        ["T15"] = [EmitConstruct.StateMachine],
        ["T17"] = [EmitConstruct.Specification],
        ["T18"] = [EmitConstruct.DomainService],
        ["A02"] = [EmitConstruct.UseCase],
        ["A05"] = [EmitConstruct.Policy],
        ["A08"] = [EmitConstruct.Subscriber],
        ["S04"] = [EmitConstruct.AclTranslator],
        ["A09"] = [EmitConstruct.ApplicationLayer],
        ["O01"] = [EmitConstruct.InfrastructureLayer],
        ["O02"] = [EmitConstruct.InfrastructureLayer],
        ["O03"] = [EmitConstruct.InfrastructureLayer],
        ["O04"] = [EmitConstruct.ApiLayer],
        ["O05"] = [EmitConstruct.RealtimeLayer],
        ["O06"] = [EmitConstruct.LayerFirstLayout],
        ["O07"] = [EmitConstruct.ReferenceOnly, EmitConstruct.SourceMaps],
    };

    private static readonly EmitConstruct[] ModelConstructs =
    [
        EmitConstruct.VersionedAggregate, EmitConstruct.StateMachine, EmitConstruct.Specification,
        EmitConstruct.DomainService, EmitConstruct.UseCase, EmitConstruct.Policy, EmitConstruct.Subscriber,
        EmitConstruct.AclTranslator,
    ];

    private static readonly EmitterRegistry Registry = new(BuiltInEmitterProviders.All);

    private static IEmitter Create(string target, EmitterOptions? options = null)
    {
        Registry.TryCreate(target, options ?? EmitterOptions.Empty, out var emitter).ShouldBeTrue(target);
        return emitter;
    }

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

    /// <summary>Row id (e.g. <c>T12</c>) → the seven cells, read off the matrix page's tables.</summary>
    private static Dictionary<string, string[]> MatrixRows()
    {
        var page = File.ReadAllLines(Path.Combine(
            RepoRoot(), "website", "src", "content", "docs", "reference", "target-feature-matrix.md"));
        var rows = new Dictionary<string, string[]>(StringComparer.Ordinal);
        foreach (var line in page.Where(l => l.StartsWith("| [", StringComparison.Ordinal)))
        {
            // | [T12](#ev-t12) | Name | C# | TS | Python | PHP | Rust | Java | Kotlin |
            var cells = line.Trim().Trim('|').Split('|').Select(c => c.Trim()).ToArray();
            var id = cells[0][1..cells[0].IndexOf(']', StringComparison.Ordinal)];
            rows[id] = cells[2..(2 + MatrixTargets.Length)];
        }

        rows.ShouldNotBeEmpty();
        return rows;
    }

    private static List<SourceFile> Pizzeria() =>
        Directory.GetFiles(Path.Combine(RepoRoot(), "templates", "pizzeria"), "*.koi")
            .Order(StringComparer.Ordinal)
            .Select(f => new SourceFile(f, File.ReadAllText(f)))
            .ToList();

    private static List<Diagnostic> Koi1701(CompileResult result) =>
        result.Diagnostics.Where(d => d.Code == DiagnosticCodes.ConstructUnsupportedByTarget).ToList();

    [Fact]
    public void Every_construct_is_tied_to_a_matrix_row()
    {
        RowConstructs.Values.SelectMany(c => c).Distinct().Order()
            .ShouldBe(Enum.GetValues<EmitConstruct>().Order());
    }

    [Fact]
    public void Every_unsupported_matrix_cell_has_a_construct()
    {
        foreach (var (id, cells) in MatrixRows())
        {
            if (cells.Any(c => c.StartsWith('❌')))
            {
                RowConstructs.ShouldContainKey(id, $"matrix row {id} has a ❌ cell but no EmitConstruct stands for it");
            }
        }
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void Each_emitter_declares_exactly_its_unsupported_matrix_cells(string target)
    {
        var column = Array.IndexOf(MatrixTargets, target);
        var rows = MatrixRows();
        var expected = RowConstructs
            .Where(r => rows.TryGetValue(r.Key, out var cells) && cells[column].StartsWith('❌'))
            .SelectMany(r => r.Value)
            .Distinct()
            .Order()
            .ToList();

        Create(target).UnsupportedConstructs.Order().ToList().ShouldBe(
            expected,
            $"'{target}' must declare an EmitConstruct exactly where its target-feature-matrix cell is ❌: "
            + "flip the cell and edit <Target>Emitter.Capabilities.cs together");
    }

    public static TheoryData<string> Targets() => new(MatrixTargets);

    [Theory]
    [MemberData(nameof(Targets))]
    public void A_model_construct_the_target_cannot_emit_is_a_warning_with_its_source_span(string target)
    {
        var emitter = Create(target);
        var result = new KoineCompiler().Compile(Pizzeria(), emitter);

        result.Success.ShouldBeTrue();
        var warnings = Koi1701(result);
        warnings.ShouldAllBe(d => d.Severity == DiagnosticSeverity.Warning && d.Line > 0 && d.File != null);
        warnings.ShouldAllBe(d => d.Properties!["target"] == target);

        // The pizzeria uses every model construct, so each declared one is reported and nothing else.
        warnings.Select(d => Enum.Parse<EmitConstruct>(d.Properties!["construct"])).Distinct().Order()
            .ShouldBe(emitter.UnsupportedConstructs.Intersect(ModelConstructs).Order());
    }

    [Fact]
    public void Csharp_reports_nothing_for_the_full_feature_set()
    {
        var options = new EmitterOptions(
            new Dictionary<string, string>(StringComparer.Ordinal),
            Layout: "layerFirst",
            EmitSourceMaps: true,
            Layers: "domain,application,infrastructure,api,realtime",
            EmitArchTest: true);

        var result = new KoineCompiler().Compile(
            Pizzeria(), Create("csharp", options), DiagnosticFilterOptions.None, options);

        Koi1701(result).ShouldBeEmpty();
    }

    [Fact]
    public void A_requested_option_the_target_cannot_honour_is_a_spanless_warning()
    {
        var options = new EmitterOptions(
            new Dictionary<string, string>(StringComparer.Ordinal),
            Layers: "domain,infrastructure,application,api,realtime");
        const string src = "context C {\n  value Money { amount: Decimal }\n}\n";

        var result = new KoineCompiler().Compile(
            [new SourceFile("c.koi", src)], new NoApiRealtimeEmitter(), DiagnosticFilterOptions.None, options);

        var warnings = Koi1701(result);
        warnings.Select(d => d.Properties!["construct"]).ShouldBe(
            [nameof(EmitConstruct.ApiLayer), nameof(EmitConstruct.RealtimeLayer)]);
        warnings.ShouldAllBe(d => d.Span == SourceSpan.None);
    }

    [Fact]
    public void Strict_target_makes_the_warnings_errors_and_blocks_emit()
    {
        var filter = new DiagnosticFilterOptions(BuildSettings.WithStrictTarget(
            new Dictionary<string, string> { [DiagnosticCodes.ConstructUnsupportedByTarget] = "none" }));

        var options = new EmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal), Layers: "application");

        // A stub target lacking the application layer (every built-in code target now emits it, or lacks more).
        var result = new KoineCompiler().Compile(Pizzeria(), new StubEmitter(EmitConstruct.ApplicationLayer), filter, options);

        result.Success.ShouldBeFalse();
        result.Files.ShouldBeEmpty();
        Koi1701(result).ShouldNotBeEmpty();
        Koi1701(result).ShouldAllBe(d => d.Severity == DiagnosticSeverity.Error);
    }

    [Theory]
    [MemberData(nameof(Targets))]
    public void Every_requested_option_the_target_cannot_honour_is_reported(string target)
    {
        var options = new EmitterOptions(
            new Dictionary<string, string>(StringComparer.Ordinal),
            Layout: "layerFirst",
            EmitSourceMaps: true,
            ReferenceOnly: true,
            Layers: "domain,application,infrastructure,api,realtime");
        const string src = "context C {\n  value Money { amount: Decimal }\n}\n";
        var emitter = Create(target, options);

        var result = new KoineCompiler().Compile(
            [new SourceFile("c.koi", src)], emitter, DiagnosticFilterOptions.None, options);

        var optionConstructs = Enum.GetValues<EmitConstruct>().Except(ModelConstructs);
        Koi1701(result).Select(d => Enum.Parse<EmitConstruct>(d.Properties!["construct"])).Order()
            .ShouldBe(emitter.UnsupportedConstructs.Intersect(optionConstructs).Order());
    }

    [Fact]
    public void The_arch_test_alone_requests_the_layer_first_layout()
    {
        var options = new EmitterOptions(new Dictionary<string, string>(StringComparer.Ordinal), EmitArchTest: true);

        EmitConstructs.RequestedBy(options).ShouldBe([EmitConstruct.LayerFirstLayout]);
    }

    [Fact]
    public void A_use_case_is_reported_at_its_line()
    {
        // No built-in target lacks use cases any more, so a stub target declares them unsupported.
        const string src =
            "context Sales {\n" +
            "  service Pricing {\n" +
            "    usecase Quote(amount: Int): Int\n" +
            "  }\n" +
            "}\n";

        var result = new KoineCompiler().Compile([new SourceFile("sales.koi", src)], new StubEmitter(EmitConstruct.UseCase));

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        var warning = Koi1701(result).ShouldHaveSingleItem();
        warning.Properties!["construct"].ShouldBe(nameof(EmitConstruct.UseCase));
        warning.Line.ShouldBe(3);
    }

    [Fact]
    public void Each_occurrence_is_reported_not_just_each_construct()
    {
        // Three contexts, each in its own file, each declaring a use case (unsupported by the stub target).
        static SourceFile Ctx(string name) => new(name + ".koi",
            "context " + name + " {\n" +
            "  service Pricing {\n" +
            "    usecase Quote(amount: Int): Int\n" +
            "  }\n" +
            "}\n");
        var useCases = Koi1701(new KoineCompiler().Compile([Ctx("Sales"), Ctx("Billing"), Ctx("Shipping")], new StubEmitter(EmitConstruct.UseCase)))
            .Where(d => d.Properties!["construct"] == nameof(EmitConstruct.UseCase))
            .ToList();

        useCases.Count.ShouldBe(3);
        useCases.Select(d => d.File).Distinct().Count().ShouldBe(3);
    }

    /// <summary>A target whose only gaps are the given constructs (it emits through the Rust backend).</summary>
    private sealed class StubEmitter(params EmitConstruct[] unsupported) : IEmitter
    {
        private readonly RustEmitter _inner = new();

        public string TargetName => "stub";

        public IReadOnlySet<EmitConstruct> UnsupportedConstructs { get; } = unsupported.ToHashSet();

        public IReadOnlyList<EmittedFile> Emit(KoineModel model) => _inner.Emit(model);
    }

    /// <summary>A target that cannot emit the api or realtime layers, to exercise option-construct reporting.</summary>
    private sealed class NoApiRealtimeEmitter : IEmitter
    {
        private readonly RustEmitter _inner = new();

        public string TargetName => "stub";

        public IReadOnlySet<EmitConstruct> UnsupportedConstructs { get; } =
            new HashSet<EmitConstruct> { EmitConstruct.ApiLayer, EmitConstruct.RealtimeLayer };

        public IReadOnlyList<EmittedFile> Emit(KoineModel model) => _inner.Emit(model);
    }
}
