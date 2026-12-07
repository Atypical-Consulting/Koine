using Koine.Cli;
using Koine.Cli.Commands;
using Koine.Cli.Infrastructure;
using Koine.Compiler.Services;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using EmittedFile = Koine.Compiler.Emit.EmittedFile;

namespace Koine.Compiler.Tests;

/// <summary>
/// Issue #1040 — the opt-in C# <c>layerFirst</c> layout and its architecture test. This suite covers
/// the option plumbing: <c>targets.csharp.layout</c> / <c>--layout</c> and
/// <c>targets.csharp.archTest</c> / <c>--emit-arch-test</c> reach <see cref="CSharpEmitterOptions"/>,
/// bad values are hard errors, and the unconfigured / <c>filePerType</c> path stays the default.
/// </summary>
public class R18CSharpLayoutTests
{
    [Fact]
    public void Config_parses_layout_and_arch_test()
    {
        var opts = KoineConfig.Parse(
            "targets.csharp.layout = layerFirst\n" +
            "targets.csharp.archTest = true\n").OptionsFor("csharp");

        opts.Layout.ShouldBe("layerFirst");
        opts.ArchTest.ShouldBeTrue();
        opts.TryValidate("csharp", out var error).ShouldBeTrue(error);
    }

    [Fact]
    public void Cli_flags_resolve_layout_and_arch_test_onto_the_plan()
    {
        var settings = new BuildSettings { Path = "x.koi", Layout = "layerFirst", EmitArchTest = true };
        settings.TryResolve(out var plan, out var error).ShouldBeTrue(error);
        plan.Options.Layout.ShouldBe("layerFirst");
        plan.Options.ArchTest.ShouldBeTrue();

        EmitterRegistry.TryCreate("csharp", plan.Options, out var emitter).ShouldBeTrue();
        emitter.CacheDiscriminator.ShouldContain("layout=LayerFirst");
        emitter.CacheDiscriminator.ShouldContain("archTest=True");
    }

    [Fact]
    public void Layout_flag_is_case_insensitive()
    {
        new BuildSettings { Path = "x.koi", Layout = "LAYERFIRST" }
            .TryResolve(out _, out var e1).ShouldBeTrue(e1);
        new BuildSettings { Path = "x.koi", Layout = "fileperType" }
            .TryResolve(out _, out var e2).ShouldBeTrue(e2);
    }

    [Fact]
    public void Unknown_layout_is_a_hard_error_naming_both_values()
    {
        new BuildSettings { Path = "x.koi", Layout = "sideways" }
            .TryResolve(out _, out var error).ShouldBeFalse();
        error.ShouldNotBeNull();
        error.ShouldContain("sideways");
        error.ShouldContain("filePerType");
        error.ShouldContain("layerFirst");
    }

    [Fact]
    public void Emit_arch_test_without_layer_first_is_a_hard_error()
    {
        new BuildSettings { Path = "x.koi", EmitArchTest = true }
            .TryResolve(out _, out var e1).ShouldBeFalse();
        e1.ShouldNotBeNull();
        e1.ShouldContain("requires --layout layerFirst");

        new BuildSettings { Path = "x.koi", Layout = "filePerType", EmitArchTest = true }
            .TryResolve(out _, out var e2).ShouldBeFalse();
        e2.ShouldNotBeNull();
        e2.ShouldContain("requires --layout layerFirst");
    }

    [Fact]
    public void Config_arch_test_without_layer_first_is_a_hard_error()
    {
        var opts = KoineConfig.Parse("targets.csharp.archTest = true\n").OptionsFor("csharp");
        opts.TryValidate("csharp", out var error).ShouldBeFalse();
        error.ShouldNotBeNull();
        error.ShouldContain("requires --layout layerFirst");
    }

    /// <summary>Issue #2087: layout/archTest are validated for C# only, so another target's block or flags never fail.</summary>
    [Fact]
    public void Layout_options_are_validated_for_the_csharp_target_only()
    {
        var ts = KoineConfig.Parse("targets.typescript.layout = x\ntargets.typescript.archTest = true\n").OptionsFor("typescript");
        ts.TryValidate("typescript", out var error).ShouldBeTrue(error);

        new BuildSettings { Path = "x.koi", Target = "python", Layout = "layerFirst", EmitArchTest = true }
            .TryResolve(out var plan, out var e2).ShouldBeTrue(e2);
        BuildCommand.CSharpOnlyOptionsWarning(plan.Target, plan.Options).ShouldBeNull();
    }

    /// <summary>Every non-C# target honours --layout and --emit-arch-test now (Python, Java, Kotlin…), so only
    /// --realtime-broadcast-all is still reported as C#-only.</summary>
    [Theory]
    [InlineData("python")]
    [InlineData("java")]
    [InlineData("kotlin")]
    [InlineData("typescript")]
    [InlineData("php")]
    [InlineData("rust")]
    public void Layout_and_arch_test_are_not_warned_for_targets_that_honour_them(string target)
    {
        new BuildSettings { Path = "x.koi", Target = target, Layout = "layerFirst", EmitArchTest = true }
            .TryResolve(out var plan, out var error).ShouldBeTrue(error);
        BuildCommand.CSharpOnlyOptionsWarning(plan.Target, plan.Options).ShouldBeNull();

        var broadcast = BuildCommand.CSharpOnlyOptionsWarning(target, plan.Options with { RealtimeBroadcastAll = true });
        broadcast.ShouldNotBeNull().ShouldContain("--realtime-broadcast-all");
        broadcast.ShouldNotContain("--layout");
        broadcast.ShouldNotContain("--emit-arch-test");
        broadcast.ShouldContain($"'{target}'");
    }

    /// <summary>A docs/spec target honours neither option, so it is still warned about both.</summary>
    [Fact]
    public void Layout_and_arch_test_are_still_warned_for_a_target_that_ignores_them()
    {
        new BuildSettings { Path = "x.koi", Target = "openapi", Layout = "layerFirst", EmitArchTest = true }
            .TryResolve(out var plan, out var error).ShouldBeTrue(error);
        var warning = BuildCommand.CSharpOnlyOptionsWarning(plan.Target, plan.Options);
        warning.ShouldNotBeNull().ShouldContain("--layout");
        warning.ShouldContain("'openapi'");
    }

    /// <summary>Issue #2087: under layerFirst a context type or module named like an emitted layer
    /// namespace is reported by name instead of surfacing as CS0101.</summary>
    [Fact]
    public void Layer_first_reports_a_type_or_module_named_like_a_layer_namespace()
    {
        const string source = """
            context Billing {
              value Application { name: String }
              module Api { value Money { amount: Decimal } }
              value Infrastructure { name: String }
              aggregate Invoice root Invoice {
                repository { operations: getById, add, update }
                entity Invoice identified by InvoiceId {
                  paid: Bool = false
                  command pay { paid -> true }
                }
              }
            }
            """;
        var result = new KoineCompiler().Compile(source, new CSharpEmitter(LayerFirstAll with
        {
            Layers = new HashSet<CSharpLayer> { CSharpLayer.Domain, CSharpLayer.Application, CSharpLayer.Api },
        }));
        var model = result.Model!;
        var options = TargetOptions.Empty with { Layout = "layerFirst" };

        var clashes = BuildCommand.LayerFirstNameClashes(options, model, result.Files, "billing.koi");

        // No Infrastructure file is emitted here, so that name is no clash.
        clashes.Count.ShouldBe(2);
        clashes[0].ShouldContain(":2:3: context 'Billing'");
        clashes[0].ShouldContain("declares type 'Application'");
        clashes[0].ShouldContain("'Billing.Application'");
        clashes[1].ShouldContain("declares module 'Api'");

        BuildCommand.LayerFirstNameClashes(options with { Layout = "filePerType" }, model, result.Files, "billing.koi").ShouldBeEmpty();
    }

    [Fact]
    public void Csharp_target_raises_no_csharp_only_warning()
    {
        new BuildSettings { Path = "x.koi", Layout = "layerFirst" }.TryResolve(out var plan, out _).ShouldBeTrue();
        BuildCommand.CSharpOnlyOptionsWarning(plan.Target, plan.Options).ShouldBeNull();
        BuildCommand.CSharpOnlyOptionsWarning("python", TargetOptions.Empty).ShouldBeNull();
    }

    [Fact]
    public void Cache_discriminator_differs_by_layout_and_arch_test()
    {
        var fileOpts = CSharpEmitterOptions.Empty with { Layout = CSharpLayout.FilePerType };
        var layerOpts = CSharpEmitterOptions.Empty with { Layout = CSharpLayout.LayerFirst };
        var archOpts = layerOpts with { EmitArchTest = true };

        layerOpts.IsLayerFirst.ShouldBeTrue();
        fileOpts.IsLayerFirst.ShouldBeFalse();

        var file = new CSharpEmitter(fileOpts).CacheDiscriminator;
        var layer = new CSharpEmitter(layerOpts).CacheDiscriminator;
        var arch = new CSharpEmitter(archOpts).CacheDiscriminator;

        file.ShouldNotBe(layer);
        layer.ShouldNotBe(arch);
    }

    [Fact]
    public void Unconfigured_and_file_per_type_map_to_the_default_options()
    {
        var expected = new CSharpEmitter().CacheDiscriminator;

        EmitterRegistry.TryCreate("csharp", TargetOptions.Empty, out var unconfigured).ShouldBeTrue();
        unconfigured.CacheDiscriminator.ShouldBe(expected);
        unconfigured.CacheDiscriminator.ShouldContain("layout=FilePerType");
        unconfigured.CacheDiscriminator.ShouldContain("archTest=False");

        var filePerType = KoineConfig.Parse("targets.csharp.layout = filePerType\n").OptionsFor("csharp");
        EmitterRegistry.TryCreate("csharp", filePerType, out var explicitDefault).ShouldBeTrue();
        explicitDefault.CacheDiscriminator.ShouldBe(expected);
    }

    // ----------------------------------------------------------------------
    // Task 2 — layerFirst paths and per-layer namespaces
    // ----------------------------------------------------------------------

    private static readonly HashSet<CSharpLayer> AllLayers = new()
    {
        CSharpLayer.Domain, CSharpLayer.Application, CSharpLayer.Infrastructure, CSharpLayer.Api, CSharpLayer.Realtime,
    };

    private static readonly CSharpEmitterOptions LayerFirstAll =
        CSharpEmitterOptions.Empty with { Layers = AllLayers, Layout = CSharpLayout.LayerFirst };

    private static IReadOnlyList<EmittedFile> EmitLayout(
        CSharpEmitterOptions options, string source = R18CSharpApplicationTests.Fixture)
    {
        var result = new KoineCompiler().Compile(source, new CSharpEmitter(options));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static string[] Under(IReadOnlyList<EmittedFile> files, string prefix) =>
        files.Where(f => f.RelativePath.StartsWith(prefix, StringComparison.Ordinal))
            .Select(f => f.Contents).ToArray();

    [Fact]
    public void Layer_first_roots_every_non_runtime_file_under_a_layer_folder()
    {
        var files = EmitLayout(LayerFirstAll);

        foreach (var f in files.Where(f => !f.RelativePath.StartsWith("Koine/Runtime/", StringComparison.Ordinal)))
        {
            new[] { "Domain/", "Application/", "Infrastructure/", "Api/", "Realtime/" }
                .ShouldContain(p => f.RelativePath.StartsWith(p, StringComparison.Ordinal), f.RelativePath);
        }

        // Domain kind subfolders survive under Domain/.
        files.ShouldContain(f => f.RelativePath.StartsWith("Domain/Sales/ValueObjects/", StringComparison.Ordinal));
        files.ShouldContain(f => f.RelativePath == "Domain/Sales/Order.cs");
        files.ShouldContain(f => f.RelativePath.StartsWith("Application/Sales/", StringComparison.Ordinal));
        files.ShouldContain(f => f.RelativePath.StartsWith("Infrastructure/Sales/", StringComparison.Ordinal));
        files.ShouldContain(f => f.RelativePath == "Api/Sales/SalesEndpoints.cs");
    }

    [Fact]
    public void Layer_first_gives_each_layer_its_own_namespace()
    {
        var files = EmitLayout(LayerFirstAll);

        var domain = Under(files, "Domain/");
        domain.ShouldNotBeEmpty();
        domain.ShouldAllBe(c => c.Contains("namespace Sales;"));

        var app = Under(files, "Application/");
        app.ShouldNotBeEmpty();
        app.ShouldAllBe(c => c.Contains("namespace Sales.Application;"));

        var infra = Under(files, "Infrastructure/");
        infra.ShouldNotBeEmpty();
        infra.ShouldAllBe(c => c.Contains("namespace Sales.Infrastructure;"));

        var api = Under(files, "Api/");
        api.ShouldNotBeEmpty();
        api.ShouldAllBe(c => c.Contains("namespace Sales.Api;") && c.Contains("using Sales.Application;"));
    }

    [Fact]
    public void Layer_first_follows_the_namespace_map()
    {
        var files = EmitLayout(LayerFirstAll with
        {
            NamespaceMap = new Dictionary<string, string> { ["Sales"] = "Acme.Sales" },
        });

        var app = files.Where(f => f.RelativePath.StartsWith("Application/", StringComparison.Ordinal)).ToList();
        app.ShouldNotBeEmpty();
        app.ShouldAllBe(f => f.RelativePath.StartsWith("Application/Acme/Sales/", StringComparison.Ordinal)
                             && f.Contents.Contains("namespace Acme.Sales.Application;"));
        files.Single(f => f.RelativePath.StartsWith("Api/", StringComparison.Ordinal))
            .Contents.ShouldContain("using Acme.Sales.Application;");
        TestSupport.Compile(files).Errors.ShouldBeEmpty();
    }

    [Fact]
    public void Layer_first_output_compiles()
    {
        var (assembly, errors) = TestSupport.Compile(EmitLayout(LayerFirstAll));
        errors.ShouldBeEmpty("generated C# failed to compile:\n" + string.Join("\n", errors));
        assembly.ShouldNotBeNull();
    }

    /// <summary>Two contexts with an outbox, an integration-event dispatcher and a cross-context
    /// subscriber: the infrastructure paths the single-context fixture never reaches.</summary>
    [Fact]
    public void Layer_first_cross_context_outbox_output_compiles()
    {
        var files = EmitLayout(LayerFirstAll, R18CSharpInfrastructureTests.Fixture);
        files.ShouldContain(f => f.RelativePath == "Infrastructure/Sales/IntegrationEventDispatcher.cs"
                                 || f.RelativePath == "Infrastructure/Shipping/IntegrationEventDispatcher.cs");
        var (assembly, errors) = TestSupport.Compile(files);
        errors.ShouldBeEmpty("generated C# failed to compile:\n" + string.Join("\n", errors));
        assembly.ShouldNotBeNull();
    }

    // ----------------------------------------------------------------------
    // Task 3 — the per-layer assembly split compiles
    // ----------------------------------------------------------------------

    // Same reference set as Koine.Execution's GeneratedAssemblyCompiler (it exposes no accessor).
    private static readonly Lazy<MetadataReference[]> FrameworkReferences = new(() =>
        (AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES") as string ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToArray());

    private static (byte[] Image, IReadOnlyList<string> Errors) CompileLayer(
        string assemblyName, IEnumerable<EmittedFile> files, params MetadataReference[] refs)
    {
        var compilation = CSharpCompilation.Create(
            assemblyName,
            files.Select(f => CSharpSyntaxTree.ParseText(f.Contents, path: f.RelativePath)),
            FrameworkReferences.Value.Concat(refs),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary,
                nullableContextOptions: NullableContextOptions.Enable));
        using var ms = new MemoryStream();
        var result = compilation.Emit(ms);
        var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString()).ToList();
        return (ms.ToArray(), errors);
    }

    /// <summary>Each layer compiles as its own assembly, referencing only the layers inward of it:
    /// Domain (+ runtime) ← Application ← Api, and Domain ← Infrastructure.</summary>
    [Theory]
    [InlineData(R18CSharpApplicationTests.Fixture)]
    [InlineData(R18CSharpInfrastructureTests.Fixture)]
    public void Layer_first_layers_compile_as_separate_assemblies(string source)
    {
        var files = EmitLayout(LayerFirstAll, source);
        IEnumerable<EmittedFile> In(params string[] prefixes) =>
            files.Where(f => prefixes.Any(p => f.RelativePath.StartsWith(p, StringComparison.Ordinal)));

        MetadataReference Ok(string name, (byte[] Image, IReadOnlyList<string> Errors) r)
        {
            r.Errors.ShouldBeEmpty($"{name} layer failed to compile:\n" + string.Join("\n", r.Errors));
            return MetadataReference.CreateFromImage(r.Image);
        }

        var domain = Ok("Domain", CompileLayer("Layer.Domain", In("Domain/", "Koine/Runtime/")));
        var app = Ok("Application", CompileLayer("Layer.Application", In("Application/"), domain));
        Ok("Infrastructure", CompileLayer("Layer.Infrastructure", In("Infrastructure/"), domain));
        Ok("Api", CompileLayer("Layer.Api", In("Api/"), domain, app));
        Ok("Realtime", CompileLayer("Layer.Realtime", In("Realtime/"), domain));
    }

    [Fact]
    public void File_per_type_is_byte_identical_to_the_unset_layout()
    {
        var unset = EmitLayout(CSharpEmitterOptions.Empty with { Layers = AllLayers });
        var filePerType = EmitLayout(CSharpEmitterOptions.Empty with { Layers = AllLayers, Layout = CSharpLayout.FilePerType });
        TestSupport.Render(filePerType).ShouldBe(TestSupport.Render(unset));
    }

    // ----------------------------------------------------------------------
    // Task 4 — the emitted reflection architecture test (--emit-arch-test)
    // ----------------------------------------------------------------------

    private static readonly CSharpEmitterOptions LayerFirstArch = LayerFirstAll with { EmitArchTest = true };

    private static void RunArchTest(IEnumerable<EmittedFile> files)
    {
        var (assembly, errors) = TestSupport.Compile(files);
        errors.ShouldBeEmpty("generated C# failed to compile:\n" + string.Join("\n", errors));
        var type = assembly!.GetType("Koine.ArchitectureTests.Sales.LayerBoundaryTests", throwOnError: true)!;
        type.GetMethod("Domain_does_not_reference_outer_layers")!.Invoke(Activator.CreateInstance(type), null);
    }

    [Fact]
    public void Arch_test_is_emitted_under_layer_first_and_passes_on_clean_output()
    {
        var files = EmitLayout(LayerFirstArch);
        var test = files.Single(f => f.RelativePath == "Tests/LayerBoundaryTests.cs").Contents;
        test.ShouldContain("namespace Koine.ArchitectureTests.Sales;");
        test.ShouldContain("[global::Xunit.Fact]");

        RunArchTest(files);
    }

    [Fact]
    public void Arch_test_fails_when_a_domain_type_references_an_outer_layer()
    {
        var leak = new EmittedFile("Domain/Sales/Leak.cs",
            "namespace Sales;\npublic sealed class Leak { public Sales.Application.OrderPlaceHandler? H { get; set; } }\n");
        var files = EmitLayout(LayerFirstArch).Append(leak);

        var ex = Should.Throw<System.Reflection.TargetInvocationException>(() => RunArchTest(files));
        ex.InnerException.ShouldNotBeNull();
        ex.InnerException.Message.ShouldContain("Sales.Leak -> Sales.Application.OrderPlaceHandler");
    }

    /// <summary>Issue #2087: the arch test's namespace follows the model, so two models' tests can
    /// share one test project.</summary>
    [Fact]
    public void Arch_test_namespace_is_derived_from_the_model()
    {
        string ArchTestOf(string source) =>
            EmitLayout(LayerFirstArch, source).Single(f => f.RelativePath == "Tests/LayerBoundaryTests.cs").Contents;

        ArchTestOf(R18CSharpApplicationTests.Fixture).ShouldContain("namespace Koine.ArchitectureTests.Sales;");
        ArchTestOf(ModuleFixture).ShouldContain("namespace Koine.ArchitectureTests.Billing;");
    }

    [Fact]
    public void Arch_test_is_not_emitted_for_file_per_type()
    {
        var files = EmitLayout(CSharpEmitterOptions.Empty with { Layers = AllLayers, EmitArchTest = true });
        files.ShouldNotContain(f => f.RelativePath.StartsWith("Tests/", StringComparison.Ordinal));
    }

    /// <summary>A context whose aggregate lives in a module (R13.3), with a value object in another.</summary>
    private const string ModuleFixture = """
            context Billing {
              module Pricing { value Money { amount: Decimal } }
              module Invoicing {
                aggregate Invoice root Invoice {
                  repository { operations: getById, add, update }
                  entity Invoice identified by InvoiceId {
                    total: Money
                    paid:  Bool = false
                    command pay { paid -> true }
                  }
                }
              }
            }
            """;

    /// <summary>Issue #2087: the infrastructure unit of work and DI extension name a module-scoped
    /// <c>I&lt;Root&gt;Repository</c> and must import its module namespace, under both layouts.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void Module_aggregate_infrastructure_compiles(bool layerFirst, bool remapped)
    {
        var files = EmitLayout(
            CSharpEmitterOptions.Empty with
            {
                Layers = new HashSet<CSharpLayer> { CSharpLayer.Domain, CSharpLayer.Infrastructure },
                Layout = layerFirst ? CSharpLayout.LayerFirst : CSharpLayout.FilePerType,
                NamespaceMap = remapped
                    ? new Dictionary<string, string>(StringComparer.Ordinal) { ["Billing"] = "Acme.Billing" }
                    : new Dictionary<string, string>(StringComparer.Ordinal),
            },
            ModuleFixture);

        var moduleNs = remapped ? "Acme.Billing.Invoicing" : "Billing.Invoicing";
        files.Single(f => f.RelativePath.EndsWith("/UnitOfWork.cs", StringComparison.Ordinal))
            .Contents.ShouldContain($"using {moduleNs};");
        var (_, errors) = TestSupport.Compile(files);
        errors.ShouldBeEmpty(string.Join("\n", errors));
    }

    [Fact]
    public void Layer_first_keeps_module_folders_in_the_domain_tree()
    {
        var files = EmitLayout(LayerFirstAll, ModuleFixture);

        var money = files.Single(f => f.RelativePath.EndsWith("/Money.cs", StringComparison.Ordinal));
        money.RelativePath.ShouldStartWith("Domain/Billing/Pricing/");
        money.Contents.ShouldContain("namespace Billing.Pricing;");

        files.ShouldContain(f => f.RelativePath == "Domain/Billing/Invoicing/Invoice.cs");

        // The application layer emits into the context namespace even for a module's aggregate,
        // so its handlers land under Application/<Context>/ in <Context>.Application.
        var appFiles = files.Where(f => f.RelativePath.StartsWith("Application/", StringComparison.Ordinal)).ToList();
        appFiles.ShouldNotBeEmpty();
        appFiles.ShouldAllBe(f => f.RelativePath.StartsWith("Application/Billing/", StringComparison.Ordinal)
            && f.Contents.Contains("namespace Billing.Application;"));

        var (_, errors) = TestSupport.Compile(files);
        errors.ShouldBeEmpty(string.Join("\n", errors));
    }

    [Fact]
    public void Kotlin_target_is_not_warned_about_the_layout_or_the_arch_test()
    {
        new BuildSettings { Path = "x.koi", Target = "kotlin", Layout = "layerFirst", EmitArchTest = true }
            .TryResolve(out var plan, out var error).ShouldBeTrue(error);
        BuildCommand.CSharpOnlyOptionsWarning(plan.Target, plan.Options).ShouldBeNull();

        var broadcast = BuildCommand.CSharpOnlyOptionsWarning("kotlin", plan.Options with { RealtimeBroadcastAll = true });
        broadcast.ShouldNotBeNull().ShouldContain("--realtime-broadcast-all");
        broadcast.ShouldNotContain("--layout");
        broadcast.ShouldContain("'kotlin'");
    }
}
