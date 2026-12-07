import { render } from 'preact';
import type { AcpClientOptions, PermissionRequest } from '@/acp/client';

// The mid-turn permission prompt for an ACP agent's `session/request_permission` (#2086 Task 2, ADR
// 0027 rule 4). It shows the agent's options VERBATIM — each one's own label and its kind — and never
// picks one itself. It is a review step, not a boundary: the agent already runs with the user's
// authority (ADR 0027), so what this prompt guards is work the agent routes through Studio.
//
// `permissionPromptHandler` is the glue the assistant panel hands to `createAcpClient` as its
// `requestPermission`: it renders the prompt into a host element and resolves with the user's choice,
// or null when the client aborts it (turn cancelled, session ended, client closed) — the client then
// answers the agent `cancelled` itself.

export interface PermissionPromptProps {
  request: PermissionRequest;
  /** The user picked one of the agent's options (its id), or dismissed the prompt (null). */
  onChoose: (optionId: string | null) => void;
}

export function PermissionPrompt({ request, onChoose }: PermissionPromptProps) {
  const { toolCall, options } = request;
  const titleId = `koi-acp-permission-${toolCall.toolCallId}`;
  return (
    <div class="koi-acp-permission" role="group" aria-labelledby={titleId}>
      <p id={titleId} class="koi-acp-permission-title">
        The agent asks to run: <strong>{toolCall.title ?? toolCall.toolCallId}</strong>
        {toolCall.kind ? <span class="koi-acp-permission-kind"> ({toolCall.kind})</span> : null}
      </p>
      <div class="koi-acp-permission-options">
        {options.map((o) => (
          <button
            key={o.optionId}
            type="button"
            class={o.kind.startsWith('reject') ? 'koi-acp-permission-reject' : 'koi-acp-permission-allow'}
            onClick={() => onChoose(o.optionId)}
          >
            {o.name} <span class="koi-acp-permission-option-kind">· {o.kind}</span>
          </button>
        ))}
        <button type="button" class="koi-acp-permission-dismiss" onClick={() => onChoose(null)}>
          Dismiss
        </button>
      </div>
    </div>
  );
}

/** A `requestPermission` handler that shows {@link PermissionPrompt} in `host` until the user answers
 *  or the client aborts it, and always unmounts it afterwards. Each request gets its own slot, so an
 *  agent's parallel tool calls each stay visible until answered. */
export function permissionPromptHandler(host: HTMLElement): NonNullable<AcpClientOptions['requestPermission']> {
  return (request, signal) =>
    new Promise<string | null>((resolve) => {
      if (signal.aborted) {
        resolve(null);
        return;
      }
      const slot = host.appendChild(document.createElement('div'));
      const done = (choice: string | null) => {
        signal.removeEventListener('abort', onAbort);
        render(null, slot);
        slot.remove();
        resolve(choice);
      };
      const onAbort = () => done(null);
      signal.addEventListener('abort', onAbort, { once: true });
      render(<PermissionPrompt request={request} onChoose={done} />, slot);
    });
}
