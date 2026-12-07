using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The opt-in SignalR <b>realtime layer</b> (W3, issue #1039, ratified by ADR-0006): per bounded
/// context, a typed client contract (one method per domain event the context's aggregate roots
/// record), a <c>Hub</c> with standard <c>Join&lt;Aggregate&gt;</c>/<c>Leave&lt;Aggregate&gt;</c>
/// methods, and a broadcaster implementing W1's post-commit <c>IDomainEventDispatcher</c> seam that
/// pushes each committed event to the group of the aggregate identity it carries.
///
/// <para>Gated on <see cref="CSharpEmitterOptions.EmitsRealtime"/>, which implies the Application
/// layer and post-commit dispatch, so the layer is absent (and every other file byte-identical) when
/// off. SignalR is referenced by <c>using</c>; the consumer supplies
/// <c>&lt;FrameworkReference Include="Microsoft.AspNetCore.App" /&gt;</c> and wires
/// <c>AddSignalR()</c>, <c>Add&lt;Context&gt;Realtime()</c> per context and <c>MapHub</c>. Convention-only
/// in v1: the group key is <c>"&lt;Aggregate&gt;:" + identity</c>; custom keys (<c>@broadcast</c>) are v2.</para>
///
/// <para>Each context's broadcaster is an <c>IRealtimeBroadcaster</c>, registered as an enumerable
/// service; one runtime <c>RealtimeDomainEventDispatcher</c> fans every committed event out to all of
/// them, so a multi-context model loses no context's events to a single DI registration (issue #2084).
/// An event that carries no identity of its root is skipped unless
/// <see cref="CSharpEmitterOptions.RealtimeBroadcastAll"/> opts in to <c>Clients.All</c>.</para>
/// </summary>
public sealed partial class CSharpEmitter
{
    private static readonly string[] SignalRUsings =
    {
        "Microsoft.AspNetCore.SignalR",
        "Microsoft.Extensions.DependencyInjection",
        "Microsoft.Extensions.DependencyInjection.Extensions",
    };

    /// <summary>
    /// Emits one context's <c>&lt;Context&gt;Realtime.cs</c>, or nothing when none of its aggregate roots
    /// records a domain event it can broadcast. Returns whether it emitted the file.
    /// </summary>
    private bool EmitRealtimeLayer(EmitContext emit, List<EmittedFile> files, ContextNode ctx, ModelIndex index)
    {
        var ns = ctx.Name;
        var aggregates = new List<AggregateDecl>();

        // Each event once (first-seen order: aggregates, then each root's commands, then its factories),
        // with the group expression its broadcast targets (null: it carries no identity of its root).
        var events = new List<(string Name, string? Target)>();

        foreach (AggregateDecl agg in ctx.Types.OfType<AggregateDecl>().Where(a => a.RootEntity() is not null))
        {
            EntityDecl root = agg.RootEntity()!;
            IReadOnlyList<string> repoOps = agg.Repository?.Operations ?? DefaultRepositoryOps;

            // Only behaviors whose Application-layer handler exists ever dispatch — mirror that layer's
            // gates (commands load by getById, factories add) so the contract never lists an event no
            // handler can deliver.
            IEnumerable<CommandStmt> body = (repoOps.Contains("getById") ? root.Commands.SelectMany(c => c.Body) : [])
                .Concat(repoOps.Contains("add") ? root.Factories.SelectMany(f => f.Body) : []);
            var names = body.OfType<EmitClause>().Select(e => e.EventName).ToList();
            if (names.Count == 0)
            {
                continue;
            }

            aggregates.Add(agg);
            foreach (var name in names)
            {
                var target = BroadcastTarget(ctx, agg, root, name, index);
                var at = events.FindIndex(e => e.Name == name);
                if (at < 0)
                {
                    events.Add((name, target));
                }
                else if (events[at].Target is null)
                {
                    // An event several roots record routes to the first root whose identity it carries.
                    events[at] = (name, target);
                }
            }
        }

        // An identity-less event goes to every client only on opt-in (issue #2084); by default it is
        // skipped, so a model never leaks events to clients that joined no group.
        if (_options.RealtimeBroadcastAll)
        {
            events = events.Select(e => (e.Name, (string?)(e.Target ?? "All"))).ToList();
        }

        if (!events.Any(e => e.Target is not null))
        {
            return false;
        }

        var client = "I" + ns + "RealtimeClient";
        var hub = ns + "Hub";
        var sb = new StringBuilder();

        WriteXmlDoc(sb, $"The typed SignalR client contract for {ns}: one method per domain event its aggregates record.", "");
        sb.Append("public partial interface ").Append(client).Append("\n{\n");
        foreach (var (name, _) in events.Where(e => e.Target is not null))
        {
            // A trailing CancellationToken is not sent to the client: SignalR passes it to the send.
            sb.Append(Indent).Append("Task ").Append(name).Append('(').Append(name)
              .Append(" domainEvent, CancellationToken cancellationToken = default);\n");
        }

        sb.Append("}\n\n");

        WriteXmlDoc(sb, $"The {ns} realtime hub: a client joins an aggregate's group to receive its domain events. " +
            $"Map it with app.MapHub for {hub}, adding .RequireAuthorization() so only authenticated clients can join a group; " +
            "partial, so hand-written hub methods, lifecycle and attributes extend it.", "");
        sb.Append("public sealed partial class ").Append(hub).Append(" : Hub<").Append(client).Append(">\n{\n");
        for (var i = 0; i < aggregates.Count; i++)
        {
            var name = aggregates[i].Name;
            var idType = aggregates[i].RootEntity()!.IdentityName;

            // Only Koine's synthesized identity has a TryParse; a declared identity value object keeps
            // the raw string key.
            var parses = !DeclaredIdentityValueObject.IsDeclaredIn(index, ctx.Name, idType);
            if (i > 0)
            {
                sb.Append('\n');
            }

            sb.Append(Indent).Append("public Task Join").Append(name).Append("(string id)\n");
            sb.Append(Indent).Append(Indent).Append("=> Groups.AddToGroupAsync(Context.ConnectionId, ").Append(name).Append("Group(id));\n\n");
            sb.Append(Indent).Append("public Task Leave").Append(name).Append("(string id)\n");
            sb.Append(Indent).Append(Indent).Append("=> Groups.RemoveFromGroupAsync(Context.ConnectionId, ").Append(name).Append("Group(id));\n\n");
            if (!parses)
            {
                sb.Append(Indent).Append("private static string ").Append(name).Append("Group(string id)\n");
                sb.Append(Indent).Append(Indent).Append("=> \"").Append(name).Append(":\" + id;\n");
                continue;
            }

            // The group key is normalised through the identity's own TryParse (issue #2084), so an
            // uppercase or braced Guid joins the same group the broadcaster's `.Value` form targets.
            sb.Append(Indent).Append("private static string ").Append(name).Append("Group(string id)\n");
            sb.Append(Indent).Append(Indent).Append("=> ").Append(idType).Append(".TryParse(id, out var parsed) ? \"")
              .Append(name).Append(":\" + parsed.Value : throw new HubException($\"'{id}' is not a valid ")
              .Append(idType).Append(".\");\n");
        }

        sb.Append("}\n\n");

        WriteXmlDoc(sb, $"Pushes each committed {ns} domain event to its aggregate's group. Register it with " +
            $"Add{ns}Realtime() (and AddSignalR) so the Application-layer handlers broadcast after each commit.", "");
        var hubContext = $"IHubContext<{hub}, {client}>";
        sb.Append("public sealed class ").Append(ns).Append("RealtimeBroadcaster : IRealtimeBroadcaster\n{\n");
        sb.Append(Indent).Append("private readonly ").Append(hubContext).Append(" _hub;\n\n");
        sb.Append(Indent).Append("public ").Append(ns).Append("RealtimeBroadcaster(").Append(hubContext).Append(" hub)\n");
        sb.Append(Indent).Append(Indent).Append("=> _hub = hub;\n\n");
        sb.Append(Indent).Append("public Task DispatchAsync(IDomainEvent domainEvent, CancellationToken ct = default) => domainEvent switch\n");
        sb.Append(Indent).Append("{\n");
        foreach (var (name, target) in events)
        {
            if (target is null)
            {
                sb.Append(Indent).Append(Indent).Append("// ").Append(name)
                  .Append(" carries no identity of its aggregate root: not broadcast (opt in with realtime.broadcastAll).\n");
                continue;
            }

            sb.Append(Indent).Append(Indent).Append(name).Append(" e => _hub.Clients.").Append(target)
              .Append('.').Append(name).Append("(e, ct),\n");
        }

        sb.Append(Indent).Append(Indent).Append("_ => Task.CompletedTask,\n");
        sb.Append(Indent).Append("};\n");
        sb.Append("}\n\n");

        // Each context adds its broadcaster to the enumerable set; the shared fan-out dispatcher is
        // registered once (TryAdd), so Add<Context>Realtime() composes across contexts (issue #2084).
        WriteXmlDoc(sb, $"Registers the {ns} realtime broadcaster and the shared RealtimeDomainEventDispatcher, which fans each " +
            "committed domain event out to every context's broadcaster. Call it once per context, after AddSignalR(); an " +
            "IDomainEventDispatcher you registered earlier is kept.", "");
        sb.Append("public static class ").Append(ns).Append("RealtimeServiceCollectionExtensions\n{\n");
        sb.Append(Indent).Append("public static IServiceCollection Add").Append(ns).Append("Realtime(this IServiceCollection services)\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("services.TryAddEnumerable(ServiceDescriptor.Singleton<IRealtimeBroadcaster, ")
          .Append(ns).Append("RealtimeBroadcaster>());\n");
        sb.Append(Indent).Append(Indent).Append("services.TryAddSingleton<IDomainEventDispatcher, RealtimeDomainEventDispatcher>();\n");
        sb.Append(Indent).Append(Indent).Append("return services;\n");
        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");

        files.Add(new EmittedFile(PathFor(emit, ns, KindFolder.Realtime, $"{ns}Realtime.cs"),
            Assemble(emit, LayerNs(ns, KindFolder.Realtime), sb.ToString(), usesLinq: false, SignalRUsings)));
        return true;
    }

    /// <summary>
    /// Emits <c>RealtimeDomainEventDispatcher</c> and its <c>IRealtimeBroadcaster</c> marker once into
    /// Koine.Runtime, beside <c>IDomainEventDispatcher</c>: the fan-out every context's
    /// <c>Add&lt;Context&gt;Realtime()</c> registers (issue #2084). SignalR- and DI-free, so it compiles
    /// with the domain under any layout.
    /// </summary>
    private EmittedFile EmitRealtimeDispatcher(EmitContext emit)
    {
        var sb = new StringBuilder();
        sb.Append("/// <summary>One bounded context's realtime broadcaster, fanned out by <see cref=\"RealtimeDomainEventDispatcher\"/>.</summary>\n");
        sb.Append("public interface IRealtimeBroadcaster : IDomainEventDispatcher\n");
        sb.Append("{\n");
        sb.Append("}\n\n");
        sb.Append("/// <summary>Dispatches each committed domain event to every registered <see cref=\"IRealtimeBroadcaster\"/>.</summary>\n");
        sb.Append("public sealed class RealtimeDomainEventDispatcher : IDomainEventDispatcher\n");
        sb.Append("{\n");
        sb.Append(Indent).Append("private readonly IEnumerable<IRealtimeBroadcaster> _broadcasters;\n\n");
        sb.Append(Indent).Append("public RealtimeDomainEventDispatcher(IEnumerable<IRealtimeBroadcaster> broadcasters)\n");
        sb.Append(Indent).Append(Indent).Append("=> _broadcasters = broadcasters;\n\n");
        sb.Append(Indent).Append("public async Task DispatchAsync(IDomainEvent domainEvent, CancellationToken ct = default)\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("foreach (var broadcaster in _broadcasters)\n");
        sb.Append(Indent).Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("await broadcaster.DispatchAsync(domainEvent, ct);\n");
        sb.Append(Indent).Append(Indent).Append("}\n");
        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");
        return new EmittedFile($"{FolderFor(RuntimeNamespace)}/RealtimeDomainEventDispatcher.cs",
            Assemble(emit, RuntimeNamespace, sb.ToString(), usesLinq: false));
    }

    /// <summary>
    /// The <c>Clients.*</c> target for one event (v1 convention): the group of the recording aggregate,
    /// keyed by the event's first required member typed as the root's identity —
    /// <c>Group("Order:" + e.OrderId.Value)</c> — or <c>null</c> when the event carries no such member.
    /// </summary>
    private static string? BroadcastTarget(ContextNode ctx, AggregateDecl agg, EntityDecl root, string eventName, ModelIndex index)
    {
        if (index.TryGetDecl(ctx.Name, eventName, out TypeDecl decl) && decl is EventDecl ev)
        {
            Member? id = ev.Members.FirstOrDefault(m =>
                m.Type.Name == root.IdentityName && !m.Type.IsOptional && m.Initializer is null);
            if (id is not null)
            {
                return $"Group(\"{agg.Name}:\" + e.{CSharpNaming.ToPascalCase(id.Name)}.Value)";
            }
        }

        return null;
    }
}
