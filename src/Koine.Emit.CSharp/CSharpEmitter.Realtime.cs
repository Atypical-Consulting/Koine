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
/// <c>AddSignalR()</c>, the dispatcher registration and <c>MapHub</c>. Convention-only in v1: the group
/// key is <c>"&lt;Aggregate&gt;:" + identity</c>; custom keys (<c>@broadcast</c>) are v2.</para>
/// </summary>
public sealed partial class CSharpEmitter
{
    private static readonly string[] SignalRUsings = { "Microsoft.AspNetCore.SignalR" };

    /// <summary>
    /// Emits one context's <c>&lt;Context&gt;Realtime.cs</c>, or nothing when none of its aggregate roots
    /// records a domain event (there would be nothing to broadcast).
    /// </summary>
    private void EmitRealtimeLayer(EmitContext emit, List<EmittedFile> files, ContextNode ctx, ModelIndex index)
    {
        var ns = ctx.Name;
        var aggregates = new List<AggregateDecl>();

        // Each event once (first-seen order: aggregates, then each root's commands, then its factories),
        // with the group expression its broadcast targets.
        var events = new List<(string Name, string Target)>();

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
                else if (events[at].Target == "All")
                {
                    // An event several roots record routes to the first root whose identity it carries.
                    events[at] = (name, target);
                }
            }
        }

        if (events.Count == 0)
        {
            return;
        }

        var client = "I" + ns + "RealtimeClient";
        var hub = ns + "Hub";
        var sb = new StringBuilder();

        WriteXmlDoc(sb, $"The typed SignalR client contract for {ns}: one method per domain event its aggregates record.", "");
        sb.Append("public partial interface ").Append(client).Append("\n{\n");
        foreach (var (name, _) in events)
        {
            sb.Append(Indent).Append("Task ").Append(name).Append('(').Append(name).Append(" domainEvent);\n");
        }

        sb.Append("}\n\n");

        WriteXmlDoc(sb, $"The {ns} realtime hub: a client joins an aggregate's group to receive its domain events. " +
            $"Map it with app.MapHub for {hub}; partial, so hand-written hub methods, lifecycle and attributes extend it.", "");
        sb.Append("public sealed partial class ").Append(hub).Append(" : Hub<").Append(client).Append(">\n{\n");
        for (var i = 0; i < aggregates.Count; i++)
        {
            var name = aggregates[i].Name;
            if (i > 0)
            {
                sb.Append('\n');
            }

            sb.Append(Indent).Append("public Task Join").Append(name).Append("(string id)\n");
            sb.Append(Indent).Append(Indent).Append("=> Groups.AddToGroupAsync(Context.ConnectionId, \"").Append(name).Append(":\" + id);\n\n");
            sb.Append(Indent).Append("public Task Leave").Append(name).Append("(string id)\n");
            sb.Append(Indent).Append(Indent).Append("=> Groups.RemoveFromGroupAsync(Context.ConnectionId, \"").Append(name).Append(":\" + id);\n");
        }

        sb.Append("}\n\n");

        WriteXmlDoc(sb, $"Pushes each committed {ns} domain event to its aggregate's group. Register it as the " +
            "IDomainEventDispatcher (with AddSignalR) so the Application-layer handlers broadcast after each commit.", "");
        var hubContext = $"IHubContext<{hub}, {client}>";
        sb.Append("public sealed class ").Append(ns).Append("RealtimeBroadcaster : IDomainEventDispatcher\n{\n");
        sb.Append(Indent).Append("private readonly ").Append(hubContext).Append(" _hub;\n\n");
        sb.Append(Indent).Append("public ").Append(ns).Append("RealtimeBroadcaster(").Append(hubContext).Append(" hub)\n");
        sb.Append(Indent).Append(Indent).Append("=> _hub = hub;\n\n");
        sb.Append(Indent).Append("public Task DispatchAsync(IDomainEvent domainEvent, CancellationToken ct = default) => domainEvent switch\n");
        sb.Append(Indent).Append("{\n");
        foreach (var (name, target) in events)
        {
            sb.Append(Indent).Append(Indent).Append(name).Append(" e => _hub.Clients.").Append(target)
              .Append('.').Append(name).Append("(e),\n");
        }

        sb.Append(Indent).Append(Indent).Append("_ => Task.CompletedTask,\n");
        sb.Append(Indent).Append("};\n");
        sb.Append("}\n");

        files.Add(new EmittedFile(PathFor(emit, ns, KindFolder.Realtime, $"{ns}Realtime.cs"),
            Assemble(emit, LayerNs(ns, KindFolder.Realtime), sb.ToString(), usesLinq: false, SignalRUsings)));
    }

    /// <summary>
    /// The <c>Clients.*</c> target for one event (v1 convention): the group of the recording aggregate,
    /// keyed by the event's first required member typed as the root's identity —
    /// <c>Group("Order:" + e.OrderId.Value)</c> — or <c>All</c> when the event carries no such member.
    /// </summary>
    private static string BroadcastTarget(ContextNode ctx, AggregateDecl agg, EntityDecl root, string eventName, ModelIndex index)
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

        return "All";
    }
}
