using Koine.Cli;
using Koine.Cli.Commands;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// Issue #1039 (vertical-stack W3) — the opt-in C# <b>realtime</b> layer: per context, a typed SignalR
/// client contract, a <c>Hub</c> with per-aggregate join/leave, and an <c>IDomainEventDispatcher</c>
/// broadcaster pushing each committed domain event to its aggregate's group. Selected via
/// <c>--layers realtime</c> (implies <c>application</c> and post-commit dispatch); off by default.
/// </summary>
public class R18CSharpRealtimeTests
{
    private const string Fixture = R18CSharpApplicationTests.Fixture;

    private static IReadOnlyList<EmittedFile> Gen(CSharpEmitterOptions options, string source = Fixture) =>
        R18CSharpApplicationTests.Emit(options, source);

    private static string FileText(IReadOnlyList<EmittedFile> files, string suffix) =>
        R18CSharpApplicationTests.File(files, suffix).Contents;

    /// <summary>The realtime layer on (it implies application).</summary>
    internal static CSharpEmitterOptions RealtimeOn =>
        CSharpEmitterOptions.Empty with
        {
            Layers = new HashSet<CSharpLayer> { CSharpLayer.Domain, CSharpLayer.Application, CSharpLayer.Realtime },
        };

    [Fact]
    public void Config_parses_the_realtime_layer()
    {
        var opts = KoineConfig.Parse("targets.csharp.layers = domain, application, realtime\n").OptionsFor("csharp");
        opts.Layers.ShouldBe(new[] { "domain", "application", "realtime" });
    }

    [Fact]
    public void Realtime_layer_implies_application()
    {
        var settings = new BuildSettings { Path = "x.koi", Layers = "realtime" };
        settings.TryResolve(out var plan, out var error).ShouldBeTrue(error);
        plan.Options.Layers.ShouldBe(new[] { "domain", "application", "realtime" });
    }

    [Fact]
    public void Realtime_layer_survives_an_application_sub_option()
    {
        // --app-mediatr re-derives the layer list (WithApplicationLayer); realtime must not be dropped.
        var settings = new BuildSettings { Path = "x.koi", Layers = "api,realtime", AppMediatr = true };
        settings.TryResolve(out var plan, out var error).ShouldBeTrue(error);
        plan.Options.Layers.ShouldBe(new[] { "domain", "application", "api", "realtime" });
    }

    [Fact]
    public void Unknown_layer_is_a_hard_error_listing_realtime()
    {
        var settings = new BuildSettings { Path = "x.koi", Layers = "bogus" };
        settings.TryResolve(out _, out var error).ShouldBeFalse();
        error.ShouldNotBeNull();
        error.ShouldContain("realtime");
    }

    [Fact]
    public void Realtime_layer_off_is_byte_identical_and_adds_no_realtime_file()
    {
        var appOnly = Gen(R18CSharpApplicationTests.AppOn);
        appOnly.ShouldNotContain(f => f.RelativePath.Contains("Realtime", StringComparison.Ordinal));

        var unconfigured = new KoineCompiler().Compile(
            new[] { new SourceFile("sales.koi", Fixture) }, new CSharpEmitter()).Files;
        TestSupport.Render(Gen(CSharpEmitterOptions.Empty)).ShouldBe(TestSupport.Render(unconfigured));
    }
}
