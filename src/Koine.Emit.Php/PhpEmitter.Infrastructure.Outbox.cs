using System.Text;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The transactional-outbox slice of the opt-in PHP Infrastructure layer (#2140), a port of
/// <c>TypeScriptEmitter.Infrastructure.Outbox.cs</c> (itself mirroring <c>CSharpEmitter.Infrastructure.Outbox.cs</c>). For a
/// context that publishes integration events, the unit of work writes each enqueued event as an <c>OutboxMessage</c> on
/// <c>commit()</c> (<see cref="EmitUnitOfWorkImpl"/>), and the per-context <c>IntegrationEventDispatcher</c> drains the
/// unprocessed messages, in order, to the single <c>IntegrationEventHandler</c> seam, marking each processed. The shared
/// <c>OutboxMessage</c>/<c>OutboxStore</c>/<c>InMemoryOutboxStore</c>/<c>IntegrationEventHandler</c> live once in the runtime.
/// A subscribe-only context gets no dispatcher: a publisher never depends on its subscribers.
/// </summary>
public sealed partial class PhpEmitter
{
    private EmittedFile EmitIntegrationEventDispatcher(string context)
    {
        const string className = "IntegrationEventDispatcher";
        var i2 = Indent + Indent;
        var sb = new StringBuilder();
        WriteDoc(sb, $"Drains the {context} outbox and delivers each integration event to the handler in order.", "");
        sb.Append("final class ").Append(className).Append("\n{\n");
        sb.Append(Indent).Append("public function __construct(\n");
        sb.Append(i2).Append("private readonly \\Koine\\Runtime\\OutboxStore $outbox,\n");
        sb.Append(i2).Append("private readonly \\Koine\\Runtime\\IntegrationEventHandler $handler,\n");
        sb.Append(Indent).Append(") {\n").Append(Indent).Append("}\n\n");
        sb.Append(Indent).Append("public function dispatchPending(): void\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(i2).Append("foreach ($this->outbox->unprocessed() as $message) {\n");
        sb.Append(i2).Append(Indent).Append("$this->handler->handle($message);\n");
        sb.Append(i2).Append(Indent).Append("$this->outbox->markProcessed($message);\n");
        sb.Append(i2).Append("}\n");
        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");
        return InfraFile(context, className, sb.ToString());
    }
}
