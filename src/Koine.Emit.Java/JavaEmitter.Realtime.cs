using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The opt-in realtime layer of the Java backend (<c>--layers realtime</c>, #2192), the Java port of
/// <c>CSharpEmitter.Realtime.cs</c> by way of the TypeScript one. Per context whose roots record a broadcastable
/// domain event, <c>&lt;context&gt;.realtime</c> holds a typed <c>&lt;Context&gt;RealtimeClient</c> contract, a
/// <c>&lt;Context&gt;RealtimeHub</c> joining/leaving a connection to an aggregate's group, and a
/// <c>&lt;Context&gt;RealtimeBroadcaster</c> implementing the application layer's <c>DomainEventDispatcher</c>. Both
/// write to the runtime's framework-free <c>RealtimeTransport</c> seam.
/// </summary>
public sealed partial class JavaEmitter
{
    private void EmitRealtime(JavaEmitContext emit, KoineModel model, List<EmittedFile> files)
    {
        var start = files.Count;
        foreach (ContextNode ctx in model.Contexts)
        {
            EmitRealtimeLayer(emit, files, ctx);
        }

        if (files.Count > start)
        {
            files.Add(new EmittedFile(JavaRuntime.RealtimeTransportFileName, JavaRuntime.RealtimeTransportSource + "\n"));
        }
    }

    /// <summary>
    /// The aggregates whose handlers record events, and each event once (first-seen order) with the identity member
    /// its broadcast is keyed by (<c>null</c>: it carries no identity of its root, so it is not broadcast). Mirrors
    /// the application layer's gates: commands need getById, factories need add.
    /// </summary>
    private static (List<AggregateDecl> Aggregates, List<(string Name, string? Target, string? Aggregate)> Events) RealtimeModel(ContextNode ctx, ModelIndex index)
    {
        var aggregates = new List<AggregateDecl>();
        var events = new List<(string Name, string? Target, string? Aggregate)>();
        foreach (AggregateDecl agg in ctx.Types.OfType<AggregateDecl>().Where(a => a.RootEntity() is not null))
        {
            EntityDecl root = agg.RootEntity()!;
            IReadOnlyList<string> ops = agg.Repository?.Operations ?? DefaultRepositoryOps;
            var names = (ops.Contains("getById") ? root.Commands.SelectMany(c => c.Body) : [])
                .Concat(ops.Contains("add") ? root.Factories.SelectMany(f => f.Body) : [])
                .OfType<EmitClause>().Select(e => e.EventName).ToList();
            if (names.Count == 0)
            {
                continue;
            }

            aggregates.Add(agg);
            foreach (var name in names)
            {
                Member? id = index.TryGetDecl(ctx.Name, name, out TypeDecl decl) && decl is EventDecl ev
                    ? ev.Members.FirstOrDefault(m => m.Type.Name == root.IdentityName && !m.Type.IsOptional && m.Initializer is null)
                    : null;
                var target = id is null ? null : JavaNaming.Member(id.Name);
                var at = events.FindIndex(e => e.Name == name);
                if (at < 0)
                {
                    events.Add((name, target, target is null ? null : agg.Name));
                }
                else if (events[at].Target is null && target is not null)
                {
                    // An event several roots record routes to the first root whose identity it carries.
                    events[at] = (name, target, agg.Name);
                }
            }
        }

        return (aggregates, events);
    }

    /// <summary>Emits one context's realtime types, or nothing when none of its events can be broadcast.</summary>
    private void EmitRealtimeLayer(JavaEmitContext emit, List<EmittedFile> files, ContextNode ctx)
    {
        var (aggregates, events) = RealtimeModel(ctx, emit.Index);
        if (!events.Any(e => e.Target is not null))
        {
            return;
        }

        var ctxName = JavaNaming.Type(ctx.Name);
        var client = ctxName + "RealtimeClient";
        var hub = ctxName + "RealtimeHub";
        var broadcaster = ctxName + "RealtimeBroadcaster";
        const string Transport = JavaRuntime.Package + ".RealtimeTransport";
        var i2 = Indent + Indent;

        var sb = new StringBuilder();
        WriteJavadoc(sb, $"The typed realtime client contract for {ctx.Name}: one handler per domain event its aggregates record.", string.Empty);
        sb.Append("public interface ").Append(client).Append(" {\n");
        sb.Append(string.Join("\n", events.Where(e => e.Target is not null).Select(e =>
            $"{Indent}void {JavaNaming.Member(e.Name)}({JavaNaming.Type(e.Name)} domainEvent);\n")));
        sb.Append("}\n");
        files.Add(TypeFile(ctx.Name, client, sb.ToString(), JavaLayer.Realtime));

        sb.Clear();
        WriteJavadoc(sb, $"The {ctx.Name} realtime hub: a connection joins an aggregate's group to receive its domain events. "
            + "Authenticate the connection before routing a join here.", string.Empty);
        sb.Append("public final class ").Append(hub).Append(" {\n");
        sb.Append(Indent).Append("private final ").Append(Transport).Append(" transport;\n\n");
        sb.Append(Indent).Append("public ").Append(hub).Append('(').Append(Transport).Append(" transport) {\n");
        sb.Append(i2).Append("this.transport = java.util.Objects.requireNonNull(transport);\n");
        sb.Append(Indent).Append("}\n");
        foreach (AggregateDecl agg in aggregates)
        {
            var aggName = JavaNaming.Type(agg.Name);
            var group = JavaNaming.Member(agg.Name) + "Group";
            sb.Append('\n');
            WriteJavadoc(sb, $"The realtime group of one {agg.Name}: every client watching it joins this group.", Indent);
            sb.Append(Indent).Append("public static String ").Append(group).Append("(String id) {\n");
            EntityDecl groupRoot = agg.RootEntity()!;
            if (JavaIdBacking(groupRoot).Kind == JavaIdKind.Uuid
                && !DeclaredIdentityValueObject.IsDeclaredIn(emit.Index, ctx.Name, groupRoot.IdentityName))
            {
                // Normalised like C#'s TryParse (#2084): an uppercase or braced Guid joins the broadcaster's group.
                sb.Append(i2).Append("try {\n");
                sb.Append(i2).Append(Indent).Append("return ").Append(JavaStringLiteral(agg.Name + ":"))
                  .Append(" + java.util.UUID.fromString(id.trim().replaceAll(\"^\\\\{|\\\\}$\", \"\"));\n");
                sb.Append(i2).Append("} catch (IllegalArgumentException ex) {\n");
                sb.Append(i2).Append(Indent).Append("throw new IllegalArgumentException(\"'\" + id + \"' is not a valid ")
                  .Append(JavaNaming.Type(groupRoot.IdentityName)).Append(".\", ex);\n");
                sb.Append(i2).Append("}\n");
            }
            else
            {
                sb.Append(i2).Append("return ").Append(JavaStringLiteral(agg.Name + ":")).Append(" + id;\n");
            }

            sb.Append(Indent).Append("}\n");
            foreach (var verb in new[] { "join", "leave" })
            {
                sb.Append('\n');
                sb.Append(Indent).Append("public void ").Append(verb).Append(aggName).Append("(String connectionId, String id) {\n");
                sb.Append(i2).Append("this.transport.").Append(verb).Append("(connectionId, ").Append(group).Append("(id));\n");
                sb.Append(Indent).Append("}\n");
            }
        }

        sb.Append("}\n");
        files.Add(TypeFile(ctx.Name, hub, sb.ToString(), JavaLayer.Realtime));

        sb.Clear();
        WriteJavadoc(sb, $"Pushes each committed {ctx.Name} domain event to its aggregate's group. Pass it to "
            + $"{ApplicationShape(ctx, emit.Index)}.create as the dispatcher so the handlers broadcast after each commit.", string.Empty);
        sb.Append("public final class ").Append(broadcaster).Append(" implements ").Append(JavaRuntime.Package)
          .Append(".DomainEventDispatcher<DomainEvent> {\n");
        sb.Append(Indent).Append("private final ").Append(Transport).Append(" transport;\n\n");
        sb.Append(Indent).Append("public ").Append(broadcaster).Append('(').Append(Transport).Append(" transport) {\n");
        sb.Append(i2).Append("this.transport = java.util.Objects.requireNonNull(transport);\n");
        sb.Append(Indent).Append("}\n\n");
        sb.Append(Indent).Append("@Override\n");
        sb.Append(Indent).Append("public void dispatch(DomainEvent domainEvent) {\n");
        foreach (var (name, _, _) in events.Where(e => e.Target is null))
        {
            sb.Append(i2).Append("// ").Append(JavaNaming.Type(name)).Append(" carries no identity of its aggregate root: not broadcast.\n");
        }

        var first = true;
        foreach (var (name, target, aggregate) in events.Where(e => e.Target is not null))
        {
            var type = JavaNaming.Type(name);
            sb.Append(i2).Append(first ? "if" : "} else if").Append(" (domainEvent instanceof ").Append(type).Append(" e) {\n");
            sb.Append(i2).Append(Indent).Append("this.transport.send(").Append(hub).Append('.').Append(JavaNaming.Member(aggregate!))
              .Append("Group(String.valueOf(e.").Append(target).Append("().value())), ").Append(JavaStringLiteral(name)).Append(", e);\n");
            first = false;
        }

        sb.Append(i2).Append("}\n");
        sb.Append(Indent).Append("}\n}\n");
        files.Add(TypeFile(ctx.Name, broadcaster, sb.ToString(), JavaLayer.Realtime));
    }
}
