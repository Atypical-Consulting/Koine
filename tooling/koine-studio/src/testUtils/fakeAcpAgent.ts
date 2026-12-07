// A scripted ACP agent behind a fake {@link AcpTransport} (#2123), for the session-driver and panel
// tests. Like `src/acp/client.test.ts`'s own fake, it moves whole JSON-RPC envelopes through OUR
// transport adapter rather than the SDK's in-process connection, so the wiring under test is the real
// one. The agent answers `initialize` and `session/new` on its own; a test scripts the turn through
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
    if (msg.method === 'initialize') reply({ protocolVersion: 1, agentCapabilities: this.agentCapabilities, authMethods: [] });
    else if (msg.method === 'session/new') reply({ sessionId: 'sess-1' });
    else if (msg.method === 'session/prompt') {
      void this.onPrompt(msg.params ?? {}).then((stop) => reply({ stopReason: stop ?? 'end_turn' }));
    }
  }
  /** Stream one `session/update` for the open session. */
  update(update: Record<string, unknown>): void {
    this.deliver({ method: 'session/update', params: { sessionId: 'sess-1', update } });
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
