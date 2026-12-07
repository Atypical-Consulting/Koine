// Tests for AgentPlan (#2229 Task 1): an ACP agent's `plan` as a live checklist. Each `plan` update
// carries the COMPLETE plan, so the rendered list is always exactly the latest one.
import { describe, expect, test } from 'vitest';
import { render } from '@testing-library/preact';
import { axe } from 'vitest-axe';
import type { SessionUpdate } from '@agentclientprotocol/sdk';
import { AgentPlan } from '@/ai/components/AgentPlan';
import { applySessionUpdate } from '@/acp/sessionUpdate';
import type { ChatStreamingTurn } from '@/store/slices/chat';

const FIRST: SessionUpdate = {
  sessionUpdate: 'plan',
  entries: [{ content: 'Read the model', priority: 'medium', status: 'in_progress' }],
};
const SECOND: SessionUpdate = {
  sessionUpdate: 'plan',
  entries: [
    { content: 'Read the model', priority: 'medium', status: 'completed' },
    { content: 'Add the Invoice aggregate', priority: 'high', status: 'in_progress' },
    { content: 'Validate', priority: 'low', status: 'pending' },
  ],
};

describe('AgentPlan', () => {
  test('a replaced plan renders the latest entries once each, with their status', async () => {
    const turn = [FIRST, SECOND].reduce(applySessionUpdate, { text: '', toolCalls: [], turnId: 1 } as ChatStreamingTurn);
    const { container, getByRole } = render(<AgentPlan entries={turn.plan!} />);
    const items = [...container.querySelectorAll('li')];
    expect(items).toHaveLength(3);
    expect(items[0].textContent).toContain('Read the model');
    expect(items[0].textContent).toContain('completed');
    expect(items[1].textContent).toContain('in progress');
    expect(items[1].textContent).toContain('high priority');
    expect(items[2].textContent).toContain('pending');
    expect(getByRole('region', { name: 'Agent plan' })).toBeTruthy();
    expect(await axe(container)).toHaveNoViolations();
  });

  test('an empty plan renders nothing', () => {
    const { container } = render(<AgentPlan entries={[]} />);
    expect(container.innerHTML).toBe('');
  });
});
