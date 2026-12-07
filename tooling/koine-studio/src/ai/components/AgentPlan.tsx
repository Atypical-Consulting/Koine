import type { PlanEntry } from '@agentclientprotocol/sdk';

// An ACP agent's `plan` as a live checklist in the streaming turn (#2229). The entries are the agent's
// own, rendered in order; every `plan` update REPLACES the whole list (sessionUpdate.ts), so this is a
// pure view of the latest one. Status reads as text for screen readers — the mark is decoration only,
// never colour or glyph alone.

const MARK: Record<PlanEntry['status'], string> = { pending: '○', in_progress: '◐', completed: '✓' };
const STATUS: Record<PlanEntry['status'], string> = {
  pending: 'pending',
  in_progress: 'in progress',
  completed: 'completed',
};

export function AgentPlan({ entries }: { entries: readonly PlanEntry[] }) {
  if (!entries.length) return null;
  return (
    <section class="koi-agent-plan" aria-label="Agent plan">
      <ol>
        {entries.map((e, i) => (
          <li key={i} class={`koi-agent-plan-entry koi-agent-plan-${e.status}`}>
            <span class="koi-agent-plan-mark" aria-hidden="true">
              {MARK[e.status]}
            </span>
            <span class="koi-agent-plan-content">{e.content}</span>
            {e.priority === 'high' && <span class="koi-agent-plan-priority">high priority</span>}
            <span class="koi-sr-only">({STATUS[e.status]})</span>
          </li>
        ))}
      </ol>
    </section>
  );
}
