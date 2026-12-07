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
    public void Realtime_layer_off_adds_no_realtime_file()
    {
        Gen(R18CSharpApplicationTests.AppOn)
            .ShouldNotContain(f => f.RelativePath.Contains("Realtime", StringComparison.Ordinal));
    }

    [Fact]
    public void Realtime_layer_adds_only_its_own_files_to_the_dispatching_application_output()
    {
        // Realtime = application + post-commit dispatch + the realtime file and the runtime fan-out
        // dispatcher (issue #2084); every other byte is unchanged.
        var dispatching = Gen(R18CSharpApplicationTests.AppOn with { DispatchEvents = true });
        var realtime = Gen(RealtimeOn).Where(f => !f.RelativePath.Contains("/Realtime/", StringComparison.Ordinal)
            && !f.RelativePath.EndsWith("/RealtimeDomainEventDispatcher.cs", StringComparison.Ordinal));

        TestSupport.Render(realtime).ShouldBe(TestSupport.Render(dispatching));
    }

    [Fact]
    public void Realtime_layer_maps_through_the_provider_by_name()
    {
        // The CLI/config path: the neutral layer string reaches the C# emitter through ParseLayers.
        new EmitterRegistry(BuiltInEmitterProviders.All).TryCreate(
            "csharp", new EmitterOptions(new Dictionary<string, string>(), Layers: "domain,application,realtime"), out var emitter)
            .ShouldBeTrue();

        var files = new KoineCompiler().Compile(new[] { new SourceFile("sales.koi", Fixture) }, emitter).Files;
        files.ShouldContain(f => f.RelativePath.EndsWith("Sales/Realtime/SalesRealtime.cs", StringComparison.Ordinal));
        files.ShouldContain(f => f.RelativePath.EndsWith("/IDomainEventDispatcher.cs", StringComparison.Ordinal));
    }

    [Fact]
    public void Realtime_layer_implies_application_when_the_options_omit_it()
    {
        var files = Gen(CSharpEmitterOptions.Empty with
        {
            Layers = new HashSet<CSharpLayer> { CSharpLayer.Domain, CSharpLayer.Realtime },
        });
        files.ShouldContain(f => f.RelativePath.EndsWith("OrderPlaceHandler.cs", StringComparison.Ordinal));
        var (assembly, errors) = TestSupport.Compile(files);
        assembly.ShouldNotBeNull(string.Join("\n", errors));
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

    /// <summary>An optional identity field cannot key a group (<c>.Value</c> on null) — broadcast to everyone.</summary>
    private const string OptionalIdentityEventFixture = """
        context Sales {
          aggregate Order root Order {
            repository {
              operations: getById, add, update
            }

            event OrderNoted {
              orderId: OrderId?
            }

            entity Order identified by OrderId {
              command ping {
                emit OrderNoted(orderId: id)
              }
            }
          }
        }
        """;

    /// <summary>One event recorded by two roots: it routes by the root whose identity it carries. The
    /// third aggregate's command is never handled (no getById), so its event is not broadcast.</summary>
    private const string SharedEventFixture = """
        context Stock {
          event StockChanged {
            productId: ProductId
          }

          event Audited {
            note: String
          }

          aggregate Inventory root Inventory {
            repository {
              operations: getById, add, update
            }

            entity Inventory identified by InventoryId {
              product: ProductId

              command recount {
                emit StockChanged(productId: product)
              }
            }
          }

          aggregate Product root Product {
            repository {
              operations: getById, add, update
            }

            entity Product identified by ProductId {
              command restock {
                emit StockChanged(productId: id)
              }
            }
          }

          aggregate Ledger root Ledger {
            repository {
              operations: add
            }

            entity Ledger identified by LedgerId {
              note: String

              command audit {
                emit Audited(note: note)
              }
            }
          }
        }
        """;

    /// <summary>Issue #2084: --app-dispatch-events changes emitted bytes, so toggling it alone must
    /// change the incremental cache key (it predates the realtime layer, from #1721).</summary>
    [Fact]
    public void Cache_discriminator_changes_with_dispatch_events()
    {
        var app = R18CSharpApplicationTests.AppOn;
        new CSharpEmitter(app with { DispatchEvents = true }).CacheDiscriminator
            .ShouldNotBe(new CSharpEmitter(app).CacheDiscriminator);
    }

    /// <summary>The realtime layer with the identity-less broadcast-all fallback opted in (issue #2084).</summary>
    private static CSharpEmitterOptions BroadcastAllOn => RealtimeOn with { RealtimeBroadcastAll = true };

    [Fact]
    public void Realtime_broadcaster_routes_an_event_with_an_optional_identity_to_all_clients_on_opt_in()
    {
        var realtime = FileText(Gen(BroadcastAllOn, OptionalIdentityEventFixture), "SalesRealtime.cs");
        realtime.ShouldContain("OrderNoted e => _hub.Clients.All.OrderNoted(e, ct),");
    }

    [Fact]
    public void Realtime_broadcaster_routes_a_shared_event_by_the_root_whose_identity_it_carries()
    {
        var files = Gen(RealtimeOn, SharedEventFixture);
        var realtime = FileText(files, "StockRealtime.cs");
        realtime.ShouldContain("StockChanged e => _hub.Clients.Group(\"Product:\" + e.ProductId.Value).StockChanged(e, ct),");
        realtime.ShouldContain("public Task JoinInventory(string id)");
        realtime.ShouldContain("public Task JoinProduct(string id)");
        realtime.ShouldNotContain("Audited");
        realtime.ShouldNotContain("JoinLedger");
        var (assembly, errors) = TestSupport.Compile(files);
        assembly.ShouldNotBeNull(string.Join("\n", errors));
    }

    [Fact]
    public void Realtime_layer_emits_a_typed_client_contract_per_domain_event()
    {
        var realtime = FileText(Gen(RealtimeOn), "Sales/Realtime/SalesRealtime.cs");
        realtime.ShouldContain("public partial interface ISalesRealtimeClient");
        realtime.ShouldContain("Task OrderPlaced(OrderPlaced domainEvent, CancellationToken cancellationToken = default);");
        realtime.ShouldContain("using Microsoft.AspNetCore.SignalR;");
    }

    [Fact]
    public void Realtime_layer_emits_a_hub_with_join_and_leave_per_aggregate()
    {
        var realtime = FileText(Gen(RealtimeOn), "SalesRealtime.cs");
        realtime.ShouldContain("public sealed partial class SalesHub : Hub<ISalesRealtimeClient>");
        realtime.ShouldContain("public Task JoinOrder(string id)");
        realtime.ShouldContain("=> Groups.AddToGroupAsync(Context.ConnectionId, OrderGroup(id));");
        realtime.ShouldContain("public Task LeaveOrder(string id)");
        realtime.ShouldContain("=> Groups.RemoveFromGroupAsync(Context.ConnectionId, OrderGroup(id));");
        realtime.ShouldContain(".RequireAuthorization()");
    }

    [Fact]
    public void Realtime_broadcaster_routes_an_event_to_its_aggregate_group()
    {
        var realtime = FileText(Gen(RealtimeOn), "SalesRealtime.cs");
        realtime.ShouldContain("public sealed class SalesRealtimeBroadcaster : IRealtimeBroadcaster");
        realtime.ShouldContain("OrderPlaced e => _hub.Clients.Group(\"Order:\" + e.OrderId.Value).OrderPlaced(e, ct),");
        realtime.ShouldContain("_ => Task.CompletedTask,");
    }

    [Fact]
    public void Realtime_broadcaster_routes_an_event_without_an_identity_to_all_clients_on_opt_in()
    {
        var realtime = FileText(Gen(BroadcastAllOn, NoIdentityEventFixture), "SalesRealtime.cs");
        realtime.ShouldContain("OrderNoted e => _hub.Clients.All.OrderNoted(e, ct),");
        realtime.ShouldContain("Task OrderNoted(OrderNoted domainEvent, CancellationToken cancellationToken = default);");
    }

    /// <summary>Issue #2084: broadcast-all is opt-in; by default an identity-less event is skipped.</summary>
    [Fact]
    public void Realtime_broadcaster_skips_an_identity_less_event_by_default()
    {
        // The only event carries no identity, so there is nothing to broadcast at all.
        Gen(RealtimeOn, NoIdentityEventFixture)
            .ShouldNotContain(f => f.RelativePath.Contains("Realtime", StringComparison.Ordinal));

        // Beside a routable event, the identity-less one is left out of the contract and the switch.
        var realtime = FileText(Gen(RealtimeOn, MixedEventsFixture), "SalesRealtime.cs");
        realtime.ShouldContain("OrderPlaced e => _hub.Clients.Group(");
        realtime.ShouldNotContain("Clients.All");
        realtime.ShouldNotContain("Task OrderNoted(");
        realtime.ShouldContain("// OrderNoted carries no identity of its aggregate root: not broadcast");
    }

    /// <summary>A routable event and an identity-less one on the same root.</summary>
    private const string MixedEventsFixture = """
        context Sales {
          aggregate Order root Order {
            repository {
              operations: getById, add, update
            }

            event OrderPlaced {
              orderId: OrderId
            }

            event OrderNoted {
              note: String
            }

            entity Order identified by OrderId {
              note: String

              command place {
                emit OrderPlaced(orderId: id)
              }

              command ping {
                emit OrderNoted(note: note)
              }
            }
          }
        }
        """;

    [Fact]
    public void Realtime_broadcast_all_is_reachable_from_flag_and_config()
    {
        new BuildSettings { Path = "x.koi", Layers = "realtime", RealtimeBroadcastAll = true }
            .TryResolve(out var plan, out var error).ShouldBeTrue(error);
        plan.Options.RealtimeBroadcastAll.ShouldBeTrue();
        KoineConfig.Parse("targets.csharp.realtime.broadcastAll = true\n").OptionsFor("csharp").RealtimeBroadcastAll.ShouldBeTrue();

        // It changes emitted bytes, so it must change the incremental cache key.
        new CSharpEmitter(BroadcastAllOn).CacheDiscriminator.ShouldNotBe(new CSharpEmitter(RealtimeOn).CacheDiscriminator);
        new EmitterRegistry(BuiltInEmitterProviders.All).TryCreate(
            "csharp", new EmitterOptions(new Dictionary<string, string>(), Layers: "realtime", RealtimeBroadcastAll: true), out var emitter)
            .ShouldBeTrue();
        emitter.CacheDiscriminator.ShouldBe(new CSharpEmitter(BroadcastAllOn).CacheDiscriminator);
    }

    /// <summary>Issue #2084: <c>Join&lt;Aggregate&gt;</c> keys the group through the identity's TryParse,
    /// so any Guid spelling joins the broadcaster's group, and a malformed id is rejected.</summary>
    [Fact]
    public void Realtime_hub_normalises_the_group_key_through_the_identity()
    {
        var files = Gen(RealtimeOn);
        FileText(files, "SalesRealtime.cs").ShouldContain(
            "=> OrderId.TryParse(id, out var parsed) ? \"Order:\" + parsed.Value : throw new HubException($\"'{id}' is not a valid OrderId.\");");

        var (assembly, errors) = TestSupport.Compile(files);
        assembly.ShouldNotBeNull(string.Join("\n", errors));
        var group = assembly.GetType("Sales.SalesHub", throwOnError: true)!
            .GetMethod("OrderGroup", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
        var guid = Guid.NewGuid();
        group.Invoke(null, ["{" + guid.ToString().ToUpperInvariant() + "}"]).ShouldBe("Order:" + guid);
        var ex = Should.Throw<System.Reflection.TargetInvocationException>(() => group.Invoke(null, ["not-a-guid"]));
        ex.InnerException.ShouldBeOfType<Microsoft.AspNetCore.SignalR.HubException>();
    }

    /// <summary>A declared identity value object has no TryParse, so its hub keeps the raw key.</summary>
    [Fact]
    public void Realtime_hub_keeps_the_raw_group_key_for_a_declared_identity()
    {
        const string source = """
            context Sales {
              value OrderId { value: String }
              aggregate Order root Order {
                repository {
                  operations: getById, add, update
                }

                event OrderPlaced {
                  orderId: OrderId
                }

                entity Order identified by OrderId {
                  command place {
                    emit OrderPlaced(orderId: id)
                  }
                }
              }
            }
            """;
        var files = Gen(RealtimeOn, source);
        FileText(files, "SalesRealtime.cs").ShouldContain("=> \"Order:\" + id;");
        var (assembly, errors) = TestSupport.Compile(files);
        assembly.ShouldNotBeNull(string.Join("\n", errors));
    }

    /// <summary>Issue #2084: the emitted registration resolves through real SignalR + DI, and the
    /// broadcasters send through the typed hub proxy with the forwarded token.</summary>
    [Fact]
    public void Realtime_registration_dispatches_through_real_signalr()
    {
        var (assembly, errors) = TestSupport.Compile(Gen(RealtimeOn, TwoContextFixture));
        assembly.ShouldNotBeNull(string.Join("\n", errors));

        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        Microsoft.Extensions.DependencyInjection.LoggingServiceCollectionExtensions.AddLogging(services);
        // AddSignalR lives in two shared-framework assemblies under one type name; take the full one.
        typeof(Microsoft.AspNetCore.Builder.HubEndpointConventionBuilder).Assembly
            .GetType("Microsoft.Extensions.DependencyInjection.SignalRDependencyInjectionExtensions", throwOnError: true)!
            .GetMethod("AddSignalR", [typeof(Microsoft.Extensions.DependencyInjection.IServiceCollection)])!.Invoke(null, [services]);
        foreach (var ctx in new[] { "Sales", "Shipping" })
        {
            assembly.GetType($"{ctx}.{ctx}RealtimeServiceCollectionExtensions", throwOnError: true)!
                .GetMethod($"Add{ctx}Realtime")!.Invoke(null, [services]);
        }

        using var provider = Microsoft.Extensions.DependencyInjection.ServiceCollectionContainerBuilderExtensions.BuildServiceProvider(services);
        var dispatcherType = assembly.GetType("Koine.Runtime.IDomainEventDispatcher", throwOnError: true)!;
        var dispatcher = provider.GetService(dispatcherType).ShouldNotBeNull();
        dispatcher.GetType().Name.ShouldBe("RealtimeDomainEventDispatcher");

        using var cts = new CancellationTokenSource();
        foreach (var (eventType, idType) in new[] { ("Sales.OrderPlaced", "Sales.OrderId"), ("Shipping.ShipmentSent", "Shipping.ShipmentId") })
        {
            var id = assembly.GetType(idType, throwOnError: true)!.GetMethod("New")!.Invoke(null, null);
            var ev = Activator.CreateInstance(assembly.GetType(eventType, throwOnError: true)!, id)!;
            var send = (Task)dispatcherType.GetMethod("DispatchAsync")!.Invoke(dispatcher, [ev, cts.Token])!;
            Should.NotThrow(() => send.GetAwaiter().GetResult()); // no client connected: the send is a no-op
        }
    }

    /// <summary>Two contexts, each with a realtime layer and a domain event.</summary>
    private const string TwoContextFixture = """
        context Sales {
          aggregate Order root Order {
            repository {
              operations: getById, add, update
            }

            event OrderPlaced {
              orderId: OrderId
            }

            entity Order identified by OrderId {
              command place {
                emit OrderPlaced(orderId: id)
              }
            }
          }
        }

        context Shipping {
          aggregate Shipment root Shipment {
            repository {
              operations: getById, add, update
            }

            event ShipmentSent {
              shipmentId: ShipmentId
            }

            entity Shipment identified by ShipmentId {
              command send {
                emit ShipmentSent(shipmentId: id)
              }
            }
          }
        }
        """;

    /// <summary>Issue #2084: every context's broadcaster is registered as an enumerable
    /// IRealtimeBroadcaster behind one fan-out IDomainEventDispatcher, so both contexts' events
    /// reach their broadcaster instead of the last registration winning.</summary>
    [Fact]
    public void Realtime_layers_of_two_contexts_all_receive_their_events()
    {
        var files = Gen(RealtimeOn, TwoContextFixture);
        files.Count(f => f.RelativePath.EndsWith("/RealtimeDomainEventDispatcher.cs", StringComparison.Ordinal)).ShouldBe(1);

        // A recording broadcaster per context stands in for the SignalR hub context.
        var recorder = new EmittedFile("Recorder.cs", """
            using System.Collections.Generic;
            using System.Threading;
            using System.Threading.Tasks;
            using Koine.Runtime;

            public sealed class Recorder : IRealtimeBroadcaster
            {
                public static readonly List<string> Seen = new();
                private readonly string _name;
                public Recorder(string name) => _name = name;
                public Task DispatchAsync(IDomainEvent domainEvent, CancellationToken ct = default)
                {
                    Seen.Add(_name + ":" + domainEvent.GetType().Name);
                    return Task.CompletedTask;
                }
            }
            """);
        var (assembly, errors) = TestSupport.Compile(files.Append(recorder));
        assembly.ShouldNotBeNull(string.Join("\n", errors));

        // The registrations compose: two broadcasters, one fan-out dispatcher.
        var services = new Microsoft.Extensions.DependencyInjection.ServiceCollection();
        foreach (var ctx in new[] { "Sales", "Shipping" })
        {
            assembly.GetType($"{ctx}.{ctx}RealtimeServiceCollectionExtensions", throwOnError: true)!
                .GetMethod($"Add{ctx}Realtime")!.Invoke(null, [services]);
        }

        services.Where(d => d.ServiceType.Name == "IRealtimeBroadcaster").Select(d => d.ImplementationType!.Name)
            .ShouldBe(["SalesRealtimeBroadcaster", "ShippingRealtimeBroadcaster"]);
        services.Single(d => d.ServiceType.Name == "IDomainEventDispatcher").ImplementationType!.Name
            .ShouldBe("RealtimeDomainEventDispatcher");

        // The fan-out delivers each event to every broadcaster.
        var broadcasterType = assembly.GetType("Koine.Runtime.IRealtimeBroadcaster", throwOnError: true)!;
        var broadcasters = Array.CreateInstance(broadcasterType, 2);
        var recorderType = assembly.GetType("Recorder", throwOnError: true)!;
        broadcasters.SetValue(Activator.CreateInstance(recorderType, "Sales"), 0);
        broadcasters.SetValue(Activator.CreateInstance(recorderType, "Shipping"), 1);
        var dispatcher = Activator.CreateInstance(assembly.GetType("Koine.Runtime.RealtimeDomainEventDispatcher", throwOnError: true)!, broadcasters)!;
        var dispatch = dispatcher.GetType().GetMethod("DispatchAsync")!;
        foreach (var eventType in new[] { "Sales.OrderPlaced", "Shipping.ShipmentSent" })
        {
            var ev = System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(assembly.GetType(eventType, throwOnError: true)!);
            ((Task)dispatch.Invoke(dispatcher, [ev, CancellationToken.None])!).GetAwaiter().GetResult();
        }

        var seen = (List<string>)recorderType.GetField("Seen")!.GetValue(null)!;
        seen.ShouldBe(["Sales:OrderPlaced", "Shipping:OrderPlaced", "Sales:ShipmentSent", "Shipping:ShipmentSent"]);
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
