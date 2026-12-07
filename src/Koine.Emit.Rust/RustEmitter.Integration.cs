using System.Text;
using Koine.Compiler.Ast;

namespace Koine.Compiler;

/// <summary>
/// The integration-event subscriber slice of <see cref="RustEmitter"/> (R14.3, issue #2163), the Rust
/// analogue of the C# <c>EmitIntegrationEventHandler</c>: each <c>subscribes &lt;Pub&gt;.&lt;Event&gt;</c>
/// emits a <c>Handle&lt;Event&gt;</c> trait seam into the subscriber's module, taking the publisher's event
/// by its <c>crate::&lt;publisher&gt;::&lt;Event&gt;</c> path. Publisher-qualified (<c>Handle&lt;Pub&gt;&lt;Event&gt;</c>)
/// when the subscriber consumes the same event name from several publishers, as the other targets do.
/// </summary>
public sealed partial class RustEmitter
{
    private void EmitSubscribers(StringBuilder body, RustEmitContext emit, ContextNode ctx)
    {
        var typeMapper = new RustTypeMapper(emit.Index, ctx.Name, _options);
        foreach (SubscribeDecl sub in ctx.Subscribes)
        {
            var eventType = RustNaming.ToPascalCase(sub.EventName);
            var trait = emit.Index.SubscriptionEventNameIsAmbiguous(ctx.Name, sub.EventName)
                ? "Handle" + RustNaming.ToPascalCase(sub.Context) + eventType
                : "Handle" + eventType;

            // Resolved against the PUBLISHER the subscription names, not whichever same-named copy sorts first.
            var eventPath = typeMapper.QualifyTypeName(sub.EventName, sub.Context);

            body.Append('\n');
            body.Append("/// Handles the `").Append(sub.Context).Append('.').Append(sub.EventName)
                .Append("` integration event published by context `").Append(sub.Context).Append("`.\n");
            body.Append("pub trait ").Append(trait).Append(" {\n");
            body.Append(Indent).Append("fn handle(&mut self, event: &").Append(eventPath).Append(") -> Result<(), DomainError>;\n");
            body.Append("}\n");
        }
    }
}
