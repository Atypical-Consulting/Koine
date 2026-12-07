// Map an ACP `session/update` onto the live transcript turn (#2123 Task 1).
//
// A pure reducer over the chat slice's ephemeral {@link ChatStreamingTurn}: message chunks append to
// `text`, thought chunks to the separate `thought` channel, and `tool_call` / `tool_call_update` open
// and settle the SAME tool card the legacy tool loop renders (`ChatToolCall`). ACP correlates tool
// calls by a string `toolCallId`; the card keeps the numeric per-turn `id` Transcript keys by (#1286)
// and carries the agent's id alongside as `acpId`, so an update finds its card instead of opening a
// second one. Update kinds this mapper does not render yet (plans, commands, modes) return the turn
// unchanged — ignored, never half-rendered.
import type { SessionUpdate, ToolCallContent } from '@agentclientprotocol/sdk';
import type { ChatToolCall } from '@/ai/ai';
import type { ChatStreamingTurn } from '@/store/slices/chat';

/** JSON for a raw tool input/output, '' when the agent sent none. */
function json(value: unknown): string {
  return value === undefined || value === null ? '' : JSON.stringify(value);
}

/** The card body: the tool call's text content, else its raw output. */
function resultOf(content: readonly ToolCallContent[] | null | undefined, rawOutput: unknown): string {
  const texts = (content ?? []).flatMap((c) =>
    c.type === 'content' && c.content.type === 'text' ? [c.content.text] : [],
  );
  return texts.length ? texts.join('\n') : json(rawOutput);
}

export function applySessionUpdate(turn: ChatStreamingTurn, update: SessionUpdate): ChatStreamingTurn {
  switch (update.sessionUpdate) {
    case 'agent_message_chunk':
      return update.content.type === 'text' ? { ...turn, text: turn.text + update.content.text } : turn;
    case 'agent_thought_chunk':
      return update.content.type === 'text'
        ? { ...turn, thought: (turn.thought ?? '') + update.content.text }
        : turn;
    case 'tool_call': {
      const card: ChatToolCall = {
        id: turn.toolCalls.length + 1,
        acpId: update.toolCallId,
        name: update.title,
        args: json(update.rawInput),
        state: 'pending',
        summary: null,
        result: null,
        durationMs: null,
      };
      // Text streamed before a tool call was a preamble: cleared, exactly as the slice's
      // `startToolCall` does for the legacy loop, so the card and the answer stay in order.
      return { ...turn, text: '', toolCalls: [...turn.toolCalls, card] };
    }
    case 'tool_call_update': {
      if (!turn.toolCalls.some((c) => c.acpId === update.toolCallId)) return turn;
      const settled = update.status === 'completed' || update.status === 'failed';
      return {
        ...turn,
        toolCalls: turn.toolCalls.map((c) => {
          if (c.acpId !== update.toolCallId) return c;
          const name = update.title ?? c.name;
          if (!settled) return { ...c, name };
          return {
            ...c,
            name,
            state: update.status === 'completed' ? 'ok' : 'error',
            summary: update.status === 'completed' ? 'done' : 'failed',
            result: resultOf(update.content, update.rawOutput),
          };
        }),
      };
    }
    default:
      return turn;
  }
}
