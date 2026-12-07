// The assistant transcript's message and tool-card types — moved out of ai.ts when #2229 narrowed it to
// the inline-completions endpoint. Shared by the chat slice, the transcript and the ACP update mapper.

/**
 * One tool call inside a turn (#990 Task 4, #1133): the state behind a `koi-assistant-tool` card.
 * Mirrors exactly what the card displays — nothing more.
 */
export interface ChatToolCall {
  /** The per-turn card id (1, 2, …) — the card correlation key. */
  readonly id: number;
  /** The ACP agent's own `toolCallId` (#2123): what a `tool_call_update` finds its card by. */
  readonly acpId?: string;
  readonly name: string;
  /** The raw argsJson the model produced (pretty-printed at render time, like the card's dataset.args). */
  readonly args: string;
  /** The card's data-state: pending when opened, ok/error once settled. */
  readonly state: 'pending' | 'ok' | 'error';
  /** The chip text on the card's summary row; null while pending. */
  readonly summary: string | null;
  /**
   * The card body's Result text — the tool's result on success, the error message on failure. Stored
   * RAW; the renderer clamps it to TOOL_RESULT_CLAMP with a "(truncated)" note. Null while pending.
   */
  readonly result: string | null;
  readonly durationMs: number | null;
}

/** A turn in the assistant transcript. */
export interface ChatMessage {
  role: 'user' | 'assistant';
  content: string;
  /**
   * Transcript-only metadata: false on an assistant turn whose reply must NOT offer "Apply to editor",
   * so the suppression survives a reload/replay. Absent ⇒ apply is offered as usual.
   */
  offerApply?: boolean;
  /**
   * The turn's settled tool-call cards (#1133), attached at commit time so a card the user expanded
   * survives the commit remount and a failed follow-up's rollback leaves it untouched. Transcript-only —
   * stripped by `saveChat` (raw tool results are unclamped and must not enter the persisted blob).
   * Absent/empty ⇒ no cards for this message.
   */
  toolCalls?: readonly ChatToolCall[];
  /**
   * The committing turn's {@link ChatStreamingTurn.turnId} (#1286), carried alongside `toolCalls` so
   * a settled card's identity (Transcript.tsx) derives from this stable id rather than the message's
   * position in `messages`. Assistant-only in practice. Transcript-only, stripped the same way as
   * `toolCalls` (never persisted by `saveChat`).
   */
  turnId?: number;
}
