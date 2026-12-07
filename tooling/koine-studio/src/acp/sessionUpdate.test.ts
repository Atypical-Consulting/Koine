import { describe, it, expect } from 'vitest';
import type { SessionUpdate } from '@agentclientprotocol/sdk';
import { applySessionUpdate } from '@/acp/sessionUpdate';
import type { ChatStreamingTurn } from '@/store/slices/chat';

const EMPTY: ChatStreamingTurn = { text: '', toolCalls: [], turnId: 1 };

const run = (updates: SessionUpdate[]): ChatStreamingTurn => updates.reduce(applySessionUpdate, EMPTY);
const text = (t: string) => ({ type: 'text' as const, text: t });

describe('applySessionUpdate', () => {
  it('keeps message and thought chunks on separate channels, however they interleave', () => {
    const turn = run([
      { sessionUpdate: 'agent_thought_chunk', content: text('Let me ') },
      { sessionUpdate: 'agent_message_chunk', content: text('Hello') },
      { sessionUpdate: 'agent_thought_chunk', content: text('think.') },
      { sessionUpdate: 'agent_message_chunk', content: text(', world') },
    ]);
    expect(turn.text).toBe('Hello, world');
    expect(turn.thought).toBe('Let me think.');
  });

  it('a tool_call then its tool_call_update settle ONE card, not two', () => {
    const turn = run([
      { sessionUpdate: 'tool_call', toolCallId: 'call-a', title: 'Read model.koi', kind: 'read', rawInput: { path: '/w/model.koi' } },
      { sessionUpdate: 'tool_call_update', toolCallId: 'call-a', status: 'in_progress' },
      {
        sessionUpdate: 'tool_call_update',
        toolCallId: 'call-a',
        status: 'completed',
        content: [{ type: 'content', content: text('context Billing {}') }],
      },
    ]);
    expect(turn.toolCalls).toHaveLength(1);
    expect(turn.toolCalls[0]).toMatchObject({
      id: 1,
      acpId: 'call-a',
      name: 'Read model.koi',
      args: JSON.stringify({ path: '/w/model.koi' }),
      state: 'ok',
      result: 'context Billing {}',
    });
  });

  it('a failed update settles the card as an error; parallel calls keep stable, distinct ids', () => {
    const turn = run([
      { sessionUpdate: 'tool_call', toolCallId: 'a', title: 'One' },
      { sessionUpdate: 'tool_call', toolCallId: 'b', title: 'Two' },
      { sessionUpdate: 'tool_call_update', toolCallId: 'b', status: 'failed', rawOutput: { error: 'nope' } },
    ]);
    expect(turn.toolCalls.map((c) => [c.id, c.acpId, c.state])).toEqual([
      [1, 'a', 'pending'],
      [2, 'b', 'error'],
    ]);
    expect(turn.toolCalls[1].result).toBe(JSON.stringify({ error: 'nope' }));
  });

  it('text before a tool call is kept, set apart from what follows — an answer then a final tool call is not lost', () => {
    const turn = run([
      { sessionUpdate: 'agent_message_chunk', content: text('Here is the model.') },
      { sessionUpdate: 'tool_call', toolCallId: 'a', title: 'Validate' },
      { sessionUpdate: 'agent_message_chunk', content: text('It validates.') },
    ]);
    expect(turn.text).toBe('Here is the model.\n\nIt validates.');
  });

  it('a tool_call announced already finished is settled at once, never left pending', () => {
    const turn = run([
      { sessionUpdate: 'tool_call', toolCallId: 'a', title: 'Read', status: 'completed', content: [{ type: 'content', content: text('ok') }] },
    ]);
    expect(turn.toolCalls[0]).toMatchObject({ state: 'ok', result: 'ok' });
  });

  it('an update for an unknown tool call, or a kind this mapper does not render, changes nothing', () => {
    const before = run([{ sessionUpdate: 'agent_message_chunk', content: text('x') }]);
    expect(applySessionUpdate(before, { sessionUpdate: 'tool_call_update', toolCallId: 'ghost', status: 'completed' })).toBe(before);
    expect(applySessionUpdate(before, { sessionUpdate: 'plan', entries: [] })).toBe(before);
  });
});
