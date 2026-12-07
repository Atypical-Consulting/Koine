// Tests for PermissionPrompt (#2086 Task 2, ADR 0027 rule 4): the agent's options shown verbatim, the
// user's pick returned as-is, and the handler glue that never leaves a pending promise behind.
import { describe, expect, test, vi } from 'vitest';
import { fireEvent, render } from '@testing-library/preact';
import { axe } from 'vitest-axe';
import { PermissionPrompt, permissionPromptHandler } from '@/ai/components/PermissionPrompt';
import type { PermissionRequest } from '@/acp/client';

const REQUEST: PermissionRequest = {
  sessionId: 's1',
  toolCall: { toolCallId: 'tc-1', title: 'Write ordering/order.koi', kind: 'edit' },
  options: [
    { optionId: 'a1', name: 'Allow', kind: 'allow_once' },
    { optionId: 'a2', name: 'Always allow edits', kind: 'allow_always' },
    { optionId: 'r1', name: 'Reject', kind: 'reject_once' },
  ],
};

describe('PermissionPrompt', () => {
  test('shows every option verbatim and returns the one the user picks', async () => {
    const onChoose = vi.fn();
    const { getByRole, container } = render(<PermissionPrompt request={REQUEST} onChoose={onChoose} />);
    expect(container.textContent).toContain('Write ordering/order.koi');
    expect(getByRole('button', { name: /Always allow edits/ })).toBeTruthy();
    fireEvent.click(getByRole('button', { name: /^Reject/ }));
    expect(onChoose).toHaveBeenCalledWith('r1');
    expect(await axe(container)).toHaveNoViolations();
  });

  test('dismissing declines without picking an option', () => {
    const onChoose = vi.fn();
    const { getByRole } = render(<PermissionPrompt request={REQUEST} onChoose={onChoose} />);
    fireEvent.click(getByRole('button', { name: 'Dismiss' }));
    expect(onChoose).toHaveBeenCalledWith(null);
  });
});

describe('permissionPromptHandler', () => {
  test('resolves with the chosen option and unmounts the prompt', async () => {
    const host = document.createElement('div');
    const answer = permissionPromptHandler(host)(REQUEST, new AbortController().signal);
    fireEvent.click(host.querySelector<HTMLButtonElement>('.koi-acp-permission-allow')!);
    await expect(answer).resolves.toBe('a1');
    expect(host.childElementCount).toBe(0);
  });

  test('parallel requests each stay visible until answered', async () => {
    const host = document.createElement('div');
    const handler = permissionPromptHandler(host);
    const first = handler(REQUEST, new AbortController().signal);
    const second = handler(
      { ...REQUEST, toolCall: { ...REQUEST.toolCall, toolCallId: 'tc-2' } },
      new AbortController().signal,
    );
    expect(host.childElementCount).toBe(2);
    fireEvent.click(host.lastElementChild!.querySelector<HTMLButtonElement>('.koi-acp-permission-reject')!);
    await expect(second).resolves.toBe('r1');
    expect(host.childElementCount).toBe(1);
    fireEvent.click(host.querySelector<HTMLButtonElement>('.koi-acp-permission-allow')!);
    await expect(first).resolves.toBe('a1');
  });

  test('cancelling the turn while the prompt is open resolves it null and unmounts it', async () => {
    const host = document.createElement('div');
    const controller = new AbortController();
    const answer = permissionPromptHandler(host)(REQUEST, controller.signal);
    expect(host.childElementCount).toBe(1);
    controller.abort();
    await expect(answer).resolves.toBeNull();
    expect(host.childElementCount).toBe(0);
  });
});
