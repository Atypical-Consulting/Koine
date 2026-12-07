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

    // ------------------------------------------------------------------
    // Task 2 — the emitted client contract, hub and broadcaster.
    // ------------------------------------------------------------------

    /// <summary>An event that carries no member of the root's identity type — broadcast to everyone.</summary>
    private const string NoIdentityEventFixture = """
        context Sales {
          aggregate Order root Order {
            repository {
              operations: getById, add, update
            }

            event OrderNoted {
              note: String
            }

            entity Order identified by OrderId {
              note: String

              command ping {
                emit OrderNoted(note: note)
              }
            }
          }
        }
        """;

    /// <summary>A context with nothing to broadcast.</summary>
    private const string NoEventsFixture = """
        context Sales {
          value Money {
            amount: Decimal
          }
        }
        """;

    [Fact]
    public void Realtime_layer_emits_a_typed_client_contract_per_domain_event()
    {
        var realtime = FileText(Gen(RealtimeOn), "Sales/Realtime/SalesRealtime.cs");
        realtime.ShouldContain("public interface ISalesRealtimeClient");
        realtime.ShouldContain("Task OrderPlaced(OrderPlaced domainEvent);");
        realtime.ShouldContain("using Microsoft.AspNetCore.SignalR;");
    }

    [Fact]
    public void Realtime_layer_emits_a_hub_with_join_and_leave_per_aggregate()
    {
        var realtime = FileText(Gen(RealtimeOn), "SalesRealtime.cs");
        realtime.ShouldContain("public sealed class SalesHub : Hub<ISalesRealtimeClient>");
        realtime.ShouldContain("public Task JoinOrder(string id)");
        realtime.ShouldContain("=> Groups.AddToGroupAsync(Context.ConnectionId, \"Order:\" + id);");
        realtime.ShouldContain("public Task LeaveOrder(string id)");
        realtime.ShouldContain("=> Groups.RemoveFromGroupAsync(Context.ConnectionId, \"Order:\" + id);");
    }

    [Fact]
    public void Realtime_broadcaster_routes_an_event_to_its_aggregate_group()
    {
        var realtime = FileText(Gen(RealtimeOn), "SalesRealtime.cs");
        realtime.ShouldContain("public sealed class SalesRealtimeBroadcaster : IDomainEventDispatcher");
        realtime.ShouldContain("OrderPlaced e => _hub.Clients.Group(\"Order:\" + e.OrderId.Value).OrderPlaced(e),");
        realtime.ShouldContain("_ => Task.CompletedTask,");
    }

    [Fact]
    public void Realtime_broadcaster_routes_an_event_without_an_identity_to_all_clients()
    {
        var realtime = FileText(Gen(RealtimeOn, NoIdentityEventFixture), "SalesRealtime.cs");
        realtime.ShouldContain("OrderNoted e => _hub.Clients.All.OrderNoted(e),");
    }

    [Fact]
    public void Realtime_layer_implies_post_commit_dispatch()
    {
        // RealtimeOn leaves DispatchEvents off: the layer must turn it on, or nothing calls the broadcaster.
        var files = Gen(RealtimeOn);
        files.ShouldContain(f => f.RelativePath.EndsWith("/IDomainEventDispatcher.cs", StringComparison.Ordinal));
        FileText(files, "OrderPlaceHandler.cs").ShouldContain("await _dispatcher.DispatchAsync(domainEvent,");
    }

    [Fact]
    public void Realtime_layer_without_events_emits_no_realtime_file()
    {
        Gen(RealtimeOn, NoEventsFixture).ShouldNotContain(f => f.RelativePath.Contains("Realtime", StringComparison.Ordinal));
    }

    [Fact]
    public void Realtime_layer_output_compiles()
    {
        var (assembly, errors) = TestSupport.Compile(Gen(RealtimeOn));
        assembly.ShouldNotBeNull(string.Join("\n", errors));
    }

    [Fact]
    public void Realtime_layer_without_identity_event_output_compiles()
    {
        var (assembly, errors) = TestSupport.Compile(Gen(RealtimeOn, NoIdentityEventFixture));
        assembly.ShouldNotBeNull(string.Join("\n", errors));
    }

    [Fact]
    public void Realtime_layer_mediatr_output_compiles()
    {
        var (assembly, errors) = TestSupport.Compile(Gen(RealtimeOn with { ApplicationMediatr = true }));
        assembly.ShouldNotBeNull(string.Join("\n", errors));
    }
}
