// A scripted ACP agent behind a fake {@link AcpTransport} (#2123), for the session-driver and panel
// tests. Like `src/acp/client.test.ts`'s own fake, it moves whole JSON-RPC envelopes through OUR
// transport adapter rather than the SDK's in-process connection, so the wiring under test is the real
// one. The agent answers `initialize`, `session/new` (with optional `modes`) and `session/set_mode` on
// its own — and `session/load` (#2229), streaming `replay` first as the spec requires; `initialize` can be
// scripted to fail or never answer. A test scripts the turn through
// `onPrompt`, which can stream updates, call back into the client (`request`) and pick a stop reason.
import type { AcpTransport, AgentSpec } from '@/host/types';

export interface Wire {
  id?: number | string;
  method?: string;
  params?: Record<string, unknown>;
  result?: unknown;
  error?: { message: string };
}

export class FakeAcpAgent implements AcpTransport {
  readonly sent: Wire[] = [];
  started: AgentSpec | null = null;
  stopped = false;
  /** The capabilities `initialize` answers with. */
  agentCapabilities: Record<string, unknown> = {};
  /** The `modes` `session/new` answers with (declaring `session/set_mode`); null omits them. */
  modes: Record<string, unknown> | null = null;
  /** Updates streamed right after the `session/new` reply, as agents announce their commands. */
  updatesAfterNewSession: Record<string, unknown>[] = [];
  /** How `initialize` is answered: normally, with a JSON-RPC error, or never (an agent stuck starting). */
  initialize: 'answer' | 'fail' | 'never' = 'answer';
  /** The history a `session/load` replays as `session/update`s before it answers. */
  replay: Record<string, unknown>[] = [];
  /** Answer `session/load` with an error (a session the agent no longer knows). */
  loadFails = false;
  /** Scripts a `session/prompt`: resolve with the stop reason (default `end_turn`). */
  onPrompt: (params: Record<string, unknown>) => Promise<string | void> = async () => {};
  private msgCb?: (json: string) => void;
  private exitCb?: (code: number) => void;
  private nextId = 1000;
  private pending = new Map<number, (msg: Wire) => void>();

  onMessage(cb: (json: string) => void): void {
    this.msgCb = cb;
  }
  onExit(cb: (code: number) => void): void {
    this.exitCb = cb;
  }
  async start(spec: AgentSpec): Promise<void> {
    this.started = spec;
  }
  async stop(): Promise<void> {
    this.stopped = true;
  }
  async send(message: string): Promise<void> {
    const msg = JSON.parse(message) as Wire;
    this.sent.push(msg);
    if (msg.method === undefined && typeof msg.id === 'number' && this.pending.has(msg.id)) {
      this.pending.get(msg.id)!(msg);
      this.pending.delete(msg.id);
      return;
    }
    const reply = (result: unknown) => queueMicrotask(() => this.deliver({ id: msg.id, result }));
    const fail = (message: string) => queueMicrotask(() => this.deliver({ id: msg.id, error: { code: -32603, message } }));
    if (msg.method === 'initialize') {
      if (this.initialize === 'fail') fail('unsupported protocol version');
      else if (this.initialize === 'answer') reply({ protocolVersion: 1, agentCapabilities: this.agentCapabilities, authMethods: [] });
    } else if (msg.method === 'session/load') {
      const sessionId = String(msg.params?.sessionId);
      if (this.loadFails) return fail(`unknown session ${sessionId}`);
      for (const u of this.replay) queueMicrotask(() => this.update(u, sessionId));
      reply(this.modes ? { modes: this.modes } : {});
    } else if (msg.method === 'session/new') {
      reply(this.modes ? { sessionId: 'sess-1', modes: this.modes } : { sessionId: 'sess-1' });
      for (const u of this.updatesAfterNewSession) queueMicrotask(() => this.update(u));
    } else if (msg.method === 'session/set_mode') reply({});
    else if (msg.method === 'session/prompt') {
      void this.onPrompt(msg.params ?? {}).then((stop) => reply({ stopReason: stop ?? 'end_turn' }));
    }
  }
  /** Stream one `session/update` for the open session (or the one named). */
  update(update: Record<string, unknown>, sessionId = 'sess-1'): void {
    this.deliver({ method: 'session/update', params: { sessionId, update } });
  }
  /** Call a client method (e.g. `fs/write_text_file`) and resolve with the client's reply. */
  request(method: string, params: Record<string, unknown>): Promise<Wire> {
    const id = this.nextId++;
    return new Promise((resolve) => {
      this.pending.set(id, resolve);
      this.deliver({ id, method, params: { sessionId: 'sess-1', ...params } });
    });
  }
  /** Report the agent's death, as the broker's `acp://exit` event would. */
  die(code: number): void {
    this.exitCb?.(code);
  }
  /** Envelopes the client sent with `method`. */
  calls(method: string): Wire[] {
    return this.sent.filter((m) => m.method === method);
  }
  private deliver(msg: Record<string, unknown>): void {
    this.msgCb?.(JSON.stringify({ jsonrpc: '2.0', ...msg }));
  }
}
