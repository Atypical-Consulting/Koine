using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The integration-event subscriber slice of <see cref="PythonEmitter"/> (R14.3, issue #2118): each
/// <c>subscribes &lt;Pub&gt;.&lt;Event&gt;</c> emits a <c>Handle&lt;Event&gt;</c> <c>Protocol</c> with one
/// <c>async def handle(self, event) -&gt; None</c> seam into the subscriber context's
/// <c>abstractions/</c> package — the Python counterpart of the C# <c>IHandle&lt;Event&gt;</c>.
/// </summary>
public sealed partial class PythonEmitter
{
    private EmittedFile EmitIntegrationEventHandler(PyEmitContext emit, SubscribeDecl sub, string subscriberContext)
    {
        var eventType = PythonNaming.ToPascalCase(sub.EventName);

        // Same short name from two publishers (#420): qualify by publisher so the seams don't collide.
        var handler = emit.Index.SubscriptionEventNameIsAmbiguous(subscriberContext, sub.EventName)
            ? "Handle" + PythonNaming.ToPascalCase(sub.Context) + eventType
            : "Handle" + eventType;

        // Import the event from the publisher's copy, never a same-named local one.
        var symbolContext = new Dictionary<string, string>(StringComparer.Ordinal) { [eventType] = sub.Context };

        var sb = new StringBuilder();
        sb.Append("class ").Append(handler).Append("(Protocol):\n");
        WriteDoc(sb, $"Handles the {sub.Context}.{sub.EventName} integration event published by context {sub.Context}.", Indent);
        sb.Append('\n');
        sb.Append(Indent).Append("async def handle(self, event: ").Append(eventType).Append(") -> None: ...\n");

        return new EmittedFile(
            PathFor(subscriberContext, KindFolder.Abstractions, handler),
            Assemble(emit, subscriberContext, sb.ToString(), handler, symbolContext));
    }
}
