// Map an ACP `session/update` onto the live transcript turn (#2123 Task 1).
//
// A pure reducer over the chat slice's ephemeral {@link ChatStreamingTurn}: message chunks append to
// `text`, thought chunks to the separate `thought` channel, and `tool_call` / `tool_call_update` open
// and settle the SAME tool card the legacy tool loop renders (`ChatToolCall`). ACP correlates tool
// calls by a string `toolCallId`; the card keeps the numeric per-turn `id` Transcript keys by (#1286)
// and carries the agent's id alongside as `acpId`, so an update finds its card instead of opening a
// second one. Update kinds this mapper does not render yet (plans, commands, modes) return the turn
// unchanged — ignored, never half-rendered.
import type { SessionUpdate, ToolCallContent, ToolCallUpdate } from '@agentclientprotocol/sdk';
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

/** Settle `card` when the agent reports the call finished; otherwise only refresh its title. */
function settle(
  card: ChatToolCall,
  update: Pick<ToolCallUpdate, 'status' | 'title' | 'content' | 'rawOutput'>,
): ChatToolCall {
  const name = update.title ?? card.name;
  if (update.status !== 'completed' && update.status !== 'failed') return { ...card, name };
  const ok = update.status === 'completed';
  return {
    ...card,
    name,
    state: ok ? 'ok' : 'error',
    summary: ok ? 'done' : 'failed',
    result: resultOf(update.content, update.rawOutput),
  };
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
      const card: ChatToolCall = settle({
        id: turn.toolCalls.length + 1,
        acpId: update.toolCallId,
        name: update.title,
        args: json(update.rawInput),
        state: 'pending',
        summary: null,
        result: null,
        durationMs: null,
      }, update);
      // Text before a tool call is KEPT — unlike the legacy loop's preamble, an agent often answers
      // first and then calls a tool (a final validation), and clearing would commit an empty reply.
      // A paragraph break keeps the text on either side of the call from running together.
      const text = turn.text && !turn.text.endsWith('\n') ? `${turn.text}\n\n` : turn.text;
      return { ...turn, text, toolCalls: [...turn.toolCalls, card] };
    }
    case 'tool_call_update': {
      if (!turn.toolCalls.some((c) => c.acpId === update.toolCallId)) return turn;
      return {
        ...turn,
        toolCalls: turn.toolCalls.map((c) => (c.acpId === update.toolCallId ? settle(c, update) : c)),
      };
    }
    default:
      return turn;
  }
}
