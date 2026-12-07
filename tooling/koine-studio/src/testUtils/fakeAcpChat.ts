// A scripted `AcpChat` for the assistant-panel tests (#2229): no agent process, no protocol — each
// prompt runs `turn`, which stages writes into the turn's staging session (seeded from the panel's
// snapshot, as the real driver does) and streams updates. For the protocol itself use FakeAcpAgent.
import type { AcpChat, AcpTurnOptions } from '@/acp/acpChat';
import { createEditSession, type EditSession } from '@/ai/editSession';

/** One scripted turn: stage into `session`, `say` reply text, or push any update through `turn`. */
export type FakeTurn = (session: EditSession, say: (text: string) => void, turn: AcpTurnOptions) => unknown;

export interface FakeAcpChat extends AcpChat {
  /** What the next prompt does (replaceable per test). Default: says "reply". */
  turn: FakeTurn;
  /** Every prompt text received, in order. */
  readonly prompts: string[];
  /** Fail the next prompt with `error`, then go back to {@link turn}. */
  failOnce(error: unknown): void;
}

export function fakeAcpChat(turn: FakeTurn = (_s, say) => say('reply')): FakeAcpChat {
  let failure: { error: unknown } | null = null;
  const fake: FakeAcpChat = {
    turn,
    prompts: [],
    failOnce(error) {
      failure = { error };
    },
    async prompt(text, t) {
      fake.prompts.push(text);
      if (failure) {
        const { error } = failure;
        failure = null;
        throw error;
      }
      const session = createEditSession(t.snapshot.files, t.snapshot.displayPath);
      const say = (chunk: string): void =>
        t.onUpdate({ sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: chunk } });
      await fake.turn(session, say, t);
      return session;
    },
    setMode: async () => {},
    close: async () => {},
    clear: async () => {},
  };
  return fake;
}
