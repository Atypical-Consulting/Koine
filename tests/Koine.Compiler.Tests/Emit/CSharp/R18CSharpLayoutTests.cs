using Koine.Cli;
using Koine.Cli.Commands;
using Koine.Cli.Infrastructure;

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
        opts.TryValidate(out var error).ShouldBeTrue(error);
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
        opts.TryValidate(out var error).ShouldBeFalse();
        error.ShouldNotBeNull();
        error.ShouldContain("requires --layout layerFirst");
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
}
