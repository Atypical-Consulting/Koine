using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The policy slice of <see cref="KotlinEmitter"/> (R10.3, Phase 2 / issue #1104) — the Kotlin port of
/// <c>JavaEmitter.Policies.cs</c>. A domain event → command reaction emits as a <c>&lt;Name&gt;Policy</c>
/// <c>fun interface</c> with a single <c>fun react(event: &lt;Event&gt;)</c> the consumer implements. Like
/// every other backend, Koine does not generate the imperative cross-aggregate call: the intended reaction
/// (target command plus arguments, rendered from the trigger event's own fields) is a KDoc sketch.
/// </summary>
public sealed partial class KotlinEmitter
{
    /// <summary>
    /// Emits a policy as a reactor seam. The trigger event is package-qualified when another context owns
    /// it, and the sketch renders the command arguments rooted at the <c>event</c> parameter — so
    /// <c>amount: capturedAmount</c> reads as <c>event.capturedAmount</c>.
    /// </summary>
    private EmittedFile EmitPolicy(KotlinEmitContext emit, string context, PolicyDecl policy)
    {
        var typeMapper = new KotlinTypeMapper(emit.Index, context, PackageFor);
        var policyType = KotlinNaming.ToTypeName(policy.Name) + "Policy";
        var eventType = typeMapper.QualifyTypeName(new TypeRef(policy.EventName));

        var translator = new KotlinExpressionTranslator(
            emit.Index, EventMembers(emit.Index, context, policy.EventName), typeMapper,
            context: context, memberReceiver: "event", enumMemberToType: emit.EnumMemberToType);

        PolicyReaction r = policy.Reaction;
        var argText = string.Join(
            ", ",
            r.Args.Select(a => KotlinNaming.ToMemberName(a.Parameter) + " = "
                + translator.Translate(a.Value, KotlinExpressionTranslator.NameMode.Property)));
        var sketch = $"{KotlinNaming.ToTypeName(r.TargetType)}.{KotlinNaming.ToMemberName(r.CommandName)}({argText})";

        var sb = new StringBuilder();
        WriteKdoc(
            sb,
            "Policy seam: when [" + eventType + "] occurs, the intended reaction is\n`" + sketch
            + "`. Koine does not generate the cross-aggregate call\n(no imperative logic in the model); implement react to wire it.",
            string.Empty);
        sb.Append("fun interface ").Append(policyType).Append(" {\n");
        WriteKdoc(sb, "Reacts to a [" + eventType + "] event.", Indent);
        sb.Append(Indent).Append("fun react(event: ").Append(eventType).Append(")\n");
        sb.Append("}\n");

        return TypeFile(context, policyType, sb.ToString());
    }

    /// <summary>
    /// The declared members of an event named by a policy, resolved context-first (so a same-named event in
    /// another context cannot shadow the local one) with the flat-index fallback for a foreign trigger —
    /// the same <c>TryGetDecl(context, …)</c> every policy emitter uses (#1849). Empty when it does not
    /// resolve (already a validation error), so the sketch degrades rather than throwing.
    /// </summary>
    private static IReadOnlyList<Member> EventMembers(ModelIndex index, string context, string eventName) =>
        !index.TryGetDecl(context, eventName, out TypeDecl decl)
            ? Array.Empty<Member>()
            : decl switch
            {
                EventDecl ev => ev.Members,
                IntegrationEventDecl iev => iev.Members,
                _ => Array.Empty<Member>(),
            };
}
