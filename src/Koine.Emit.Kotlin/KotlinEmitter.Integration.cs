using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The integration-subscriber slice of <see cref="KotlinEmitter"/> (R14.3, Phase 2 / issue #1104) — the
/// Kotlin port of <c>JavaEmitter.Integration.cs</c>. Each <c>subscribes &lt;Pub&gt;.&lt;Event&gt;</c> emits a
/// <c>Handle&lt;Event&gt;</c> delivery seam into the SUBSCRIBING context, taking the publisher's integration
/// event (package-qualified) through a <c>suspend fun handle</c> — the stdlib-only analogue of Java's
/// <c>CompletableFuture&lt;Void&gt;</c>. A plain <c>interface</c>, since a <c>fun interface</c> cannot declare
/// an abstract <c>suspend</c> member.
/// </summary>
public sealed partial class KotlinEmitter
{
    /// <summary>
    /// Emits the subscriber seam for one subscription. When the subscriber consumes the same event short
    /// name from two or more publishers (#420) the bare name would collide on one file path, so it is
    /// qualified by the publisher (<c>Handle&lt;Pub&gt;&lt;Event&gt;</c>), mirroring the C#/TS/Java emitters.
    /// </summary>
    private EmittedFile EmitIntegrationEventHandler(KotlinEmitContext emit, string subscriberContext, SubscribeDecl sub)
    {
        var typeMapper = new KotlinTypeMapper(emit.Index, subscriberContext, PackageFor);
        var eventName = KotlinNaming.ToTypeName(sub.EventName);

        // Resolved against the PUBLISHER's context: a same-named local event must never be substituted.
        var eventType = typeMapper.QualifyTypeName(new TypeRef(sub.EventName, Qualifier: sub.Context));

        var iface = emit.Index.SubscriptionEventNameIsAmbiguous(subscriberContext, sub.EventName)
            ? "Handle" + KotlinNaming.ToTypeName(sub.Context) + eventName
            : "Handle" + eventName;

        var sb = new StringBuilder();
        WriteKdoc(
            sb,
            $"Handles the {sub.Context}.{sub.EventName} integration event published by context {sub.Context}.",
            string.Empty);
        sb.Append("interface ").Append(iface).Append(" {\n");
        WriteKdoc(sb, "Delivers one [" + eventType + "], returning when it has been handled.", Indent);
        sb.Append(Indent).Append("suspend fun handle(event: ").Append(eventType).Append(")\n");
        sb.Append("}\n");

        return TypeFile(subscriberContext, iface, sb.ToString());
    }
}
