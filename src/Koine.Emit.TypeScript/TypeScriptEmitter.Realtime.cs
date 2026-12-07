using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The opt-in Realtime layer of <see cref="TypeScriptEmitter"/> (<c>--layers realtime</c>, #2110), the TS
/// port of <c>CSharpEmitter.Realtime.cs</c>. One <c>realtime/&lt;Context&gt;Realtime.ts</c> per context whose
/// roots record a broadcastable domain event: a typed client contract (socket.io's
/// <c>ServerToClientEvents</c> shape), a hub that joins/leaves a connection to an aggregate's group, and a
/// broadcaster implementing the application layer's <c>DomainEventDispatcher</c>. Framework-free: both
/// write to the runtime's <c>RealtimeTransport</c> seam.
/// </summary>
public sealed partial class TypeScriptEmitter
{
    /// <summary>
    /// The aggregates whose handlers record events, and each event once (first-seen order) with the
    /// identity member its broadcast is keyed by (<c>null</c>: it carries no identity of its root, so it is
    /// not broadcast). Mirrors the C# gates: commands need getById, factories need add.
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
                var target = id is null ? null : TypeScriptNaming.ToCamelCase(id.Name);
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

    private static IEnumerable<(string Name, string? Target, string? Aggregate)> RealtimeEvents(ContextNode ctx, ModelIndex index) =>
        RealtimeModel(ctx, index).Events;

    /// <summary>Emits one context's realtime module, or nothing when none of its events can be broadcast.</summary>
    private void EmitRealtimeLayer(TsEmitContext emit, List<EmittedFile> files, ContextNode ctx)
    {
        var (aggregates, events) = RealtimeModel(ctx, emit.Index);
        if (!events.Any(e => e.Target is not null))
        {
            return;
        }

        var ctxPascal = TypeScriptNaming.ToPascalCase(ctx.Name);
        var sb = new StringBuilder();
        WriteDoc(sb, $"The typed realtime client contract for {ctx.Name}: one handler per domain event its aggregates record "
            + "(socket.io's ServerToClientEvents shape).", "");
        sb.Append("export interface ").Append(ctxPascal).Append("RealtimeClient {\n");
        foreach (var (name, _, _) in events.Where(e => e.Target is not null))
        {
            sb.Append(Indent).Append(name).Append("(domainEvent: ").Append(name).Append("): void;\n");
        }

        sb.Append("}\n\n");

        foreach (AggregateDecl agg in aggregates)
        {
            WriteDoc(sb, $"The realtime group of one {agg.Name}: every client watching it joins this group.", "");
            sb.Append("export function ").Append(TypeScriptNaming.ToCamelCase(agg.Name)).Append("Group(id: string): string {\n");
            if (agg.RootEntity()!.IdStrategy == IdentityStrategy.Guid
                && !DeclaredIdentityValueObject.IsDeclaredIn(emit.Index, ctx.Name, agg.RootEntity()!.IdentityName))
            {
                // Normalised like C#'s TryParse (#2084): an uppercase or braced Guid joins the broadcaster's group.
                sb.Append(Indent).Append("const key = id.trim().replace(/^\\{(.*)\\}$/, '$1').toLowerCase();\n");
                sb.Append(Indent).Append("if (!/^[0-9a-f]{8}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{4}-?[0-9a-f]{12}$/.test(key)) {\n");
                sb.Append(Indent).Append(Indent).Append("throw new Error(`'${id}' is not a valid ").Append(agg.RootEntity()!.IdentityName).Append(".`);\n");
                sb.Append(Indent).Append("}\n");
                sb.Append(Indent).Append("return `").Append(agg.Name).Append(":${key}`;\n");
            }
            else
            {
                sb.Append(Indent).Append("return `").Append(agg.Name).Append(":${id}`;\n");
            }

            sb.Append("}\n\n");
        }

        WriteDoc(sb, $"The {ctx.Name} realtime hub: a connection joins an aggregate's group to receive its domain events. "
            + "Authenticate the connection before routing a join here.", "");
        sb.Append("export class ").Append(ctxPascal).Append("RealtimeHub {\n");
        sb.Append(Indent).Append("constructor(private readonly transport: RealtimeTransport) {}\n");
        foreach (AggregateDecl agg in aggregates)
        {
            var group = TypeScriptNaming.ToCamelCase(agg.Name) + "Group";
            foreach (var verb in new[] { "join", "leave" })
            {
                sb.Append('\n');
                sb.Append(Indent).Append(verb).Append(agg.Name).Append("(connectionId: string, id: string): Promise<void> {\n");
                sb.Append(Indent).Append(Indent).Append("return this.transport.").Append(verb).Append("(connectionId, ").Append(group).Append("(id));\n");
                sb.Append(Indent).Append("}\n");
            }
        }

        sb.Append("}\n\n");

        WriteDoc(sb, $"Pushes each committed {ctx.Name} domain event to its aggregate's group. Pass it to "
            + $"register{ctxPascal}Application as the dispatcher so the handlers broadcast after each commit.", "");
        sb.Append("export class ").Append(ctxPascal).Append("RealtimeBroadcaster implements DomainEventDispatcher {\n");
        sb.Append(Indent).Append("constructor(private readonly transport: RealtimeTransport) {}\n\n");
        sb.Append(Indent).Append("dispatch(domainEvent: DomainEvent): Promise<void> {\n");
        foreach (var (name, target, aggregate) in events)
        {
            if (target is null)
            {
                sb.Append(Indent).Append(Indent).Append("// ").Append(name).Append(" carries no identity of its aggregate root: not broadcast.\n");
                continue;
            }

            sb.Append(Indent).Append(Indent).Append("if (domainEvent instanceof ").Append(name).Append(") {\n");
            sb.Append(Indent).Append(Indent).Append(Indent).Append("return this.transport.send(").Append(TypeScriptNaming.ToCamelCase(aggregate!))
              .Append("Group(idKey(domainEvent.").Append(target).Append(")), '").Append(name).Append("', domainEvent);\n");
            sb.Append(Indent).Append(Indent).Append("}\n");
        }

        sb.Append(Indent).Append(Indent).Append("return Promise.resolve();\n");
        sb.Append(Indent).Append("}\n}\n");

        var fileName = ctxPascal + "Realtime";
        var extra = new List<(string Symbol, string Module)>
        {
            ("DomainEventDispatcher", TsRuntime.ModuleName),
            ("RealtimeTransport", TsRuntime.ModuleName),
            ("idKey", TsRuntime.ModuleName),
        };
        files.Add(new EmittedFile(PathFor(ctx.Name, KindFolder.Realtime, fileName),
            Assemble(emit, ctx.Name, KindFolder.Realtime, sb.ToString(), name: null, SourceSpan.None, extra)));
    }
}
