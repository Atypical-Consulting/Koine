import { describe, it, expect, vi } from 'vitest';
import { createAcpClient, type PermissionRequest } from '@/acp/client';
import { FakeAcpAgent } from '@/testUtils/fakeAcpAgent';
import type { AcpTransport, AgentSpec } from '@/host/types';

// A fake transport standing in for the Tauri broker, plus a scripted agent on the other end of it.
// This is deliberately NOT the SDK's in-process `connect(agentApp)` helper: what needs proving here is
// OUR wiring — that a callback transport is adapted into the SDK's Stream correctly, that requests
// come out as newline-free JSON, and that notifications reach the caller in order. An in-process
// connection would bypass exactly that code.

/** A JSON-RPC envelope as it appears on the wire between us and the agent. */
interface Wire {
  id?: number | string;
  method?: string;
  params?: unknown;
  result?: unknown;
}

class FakeTransport implements AcpTransport {
  readonly sent: Wire[] = [];
  started: AgentSpec | null = null;
  stopped = false;
  /** Set by the test to make `start` fail, standing in for a command that does not exist. */
  startError: Error | null = null;
  private msgCb?: (json: string) => void;
  private exitCb?: (code: number) => void;
  /** Called with each outbound envelope so a test can script the agent's replies. */
  onOutbound?: (msg: Wire) => void;

  onMessage(cb: (json: string) => void): void {
    this.msgCb = cb;
  }
  onExit(cb: (code: number) => void): void {
    this.exitCb = cb;
  }
  /** Push a raw stdout line that is NOT a protocol message (an npx banner, a progress line). */
  deliverRaw(line: string): void {
    this.msgCb?.(line);
  }
  /** Report the agent's death, as the broker's `acp://exit` event would. */
  die(code: number): void {
    this.exitCb?.(code);
  }
  async start(spec: AgentSpec): Promise<void> {
    if (this.startError) throw this.startError;
    this.started = spec;
  }
  async send(message: string): Promise<void> {
    expect(message).not.toContain('\n'); // the Rust broker refuses embedded newlines; never send one
    const msg = JSON.parse(message) as Wire;
    this.sent.push(msg);
    this.onOutbound?.(msg);
  }
  async stop(): Promise<void> {
    this.stopped = true;
  }
  /** Push one agent→client message, as the Rust broker's `acp://message` event would. */
  deliver(msg: Record<string, unknown>): void {
    this.msgCb?.(JSON.stringify({ jsonrpc: '2.0', ...msg }));
  }
}

const SPEC: AgentSpec = { command: 'npx', args: ['@zed-industries/claude-code-acp'], cwd: '/w' };

/** Reply to `method` with `result`, on the next microtask (as a real agent would: never inline). */
function replyTo(t: FakeTransport, method: string, result: unknown): void {
  const prior = t.onOutbound;
  t.onOutbound = (msg) => {
    prior?.(msg);
    if (msg.method === method && msg.id !== undefined) {
      queueMicrotask(() => t.deliver({ id: msg.id, result }));
    }
  };
}

const AGENT_CAPS = { loadSession: true, promptCapabilities: { image: false } };

function initResult() {
  return { protocolVersion: 1, agentCapabilities: AGENT_CAPS, authMethods: [] };
}

describe('createAcpClient', () => {
  it('initialize() spawns the agent, negotiates, and exposes the agent capabilities', async () => {
    const t = new FakeTransport();
    replyTo(t, 'initialize', initResult());
    const client = createAcpClient(t);

    expect(client.capabilities).toBeNull(); // nothing negotiated yet
    const res = await client.initialize(SPEC);

    expect(t.started).toEqual(SPEC); // the transport was started before any message went out
    expect(t.sent[0]?.method).toBe('initialize');
    expect(res.agentCapabilities).toEqual(AGENT_CAPS);
    expect(client.capabilities).toEqual(AGENT_CAPS); // …and cached, so callers can gate optional methods
  });

  it('newSession() sends cwd and the MCP servers it was given, and returns the session id', async () => {
    const t = new FakeTransport();
    replyTo(t, 'initialize', initResult());
    replyTo(t, 'session/new', { sessionId: 'sess-1' });
    const client = createAcpClient(t);
    await client.initialize(SPEC);

    // Shaped exactly as Task 8 will send Koine's own MCP server. `headers` is REQUIRED on an HTTP
    // entry and `mcpServers` is required on `session/new` at all — both learned from the SDK's types,
    // not guessed: an agent gets an empty list rather than an absent field when there is nothing to
    // hand it.
    const mcpServers = [
      { type: 'http' as const, name: 'koine', url: 'http://127.0.0.1:8123/mcp', headers: [] },
    ];
    const id = await client.newSession({ cwd: '/w', mcpServers });

    expect(id).toBe('sess-1');
    const req = t.sent.find((m) => m.method === 'session/new');
    expect(req?.params).toMatchObject({ cwd: '/w', mcpServers });
  });

  it('prompt() streams agent_message_chunk deltas to onText IN ORDER and resolves the stop reason', async () => {
    const t = new FakeTransport();
    replyTo(t, 'initialize', initResult());
    replyTo(t, 'session/new', { sessionId: 'sess-1' });

    // Script the agent: on session/prompt, emit three chunks then answer with a stop reason.
    const prior = t.onOutbound;
    t.onOutbound = (msg) => {
      prior?.(msg);
      if (msg.method !== 'session/prompt') return;
      queueMicrotask(() => {
        for (const text of ['Hello', ', ', 'world']) {
          t.deliver({
            method: 'session/update',
            params: {
              sessionId: 'sess-1',
              update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text } },
            },
          });
        }
        t.deliver({ id: msg.id, result: { stopReason: 'end_turn' } });
      });
    };

    const client = createAcpClient(t);
    await client.initialize(SPEC);
    await client.newSession({ cwd: '/w', mcpServers: [] });

    const deltas: string[] = [];
    const stopReason = await client.prompt('hi', { onText: (d) => deltas.push(d) });

    expect(deltas).toEqual(['Hello', ', ', 'world']);
    expect(stopReason).toBe('end_turn');
  });

  it('prompt() routes agent_thought_chunk to onThought, never to onText', async () => {
    const t = new FakeTransport();
    replyTo(t, 'initialize', initResult());
    replyTo(t, 'session/new', { sessionId: 'sess-1' });

    const prior = t.onOutbound;
    t.onOutbound = (msg) => {
      prior?.(msg);
      if (msg.method !== 'session/prompt') return;
      queueMicrotask(() => {
        t.deliver({
          method: 'session/update',
          params: {
            sessionId: 'sess-1',
            update: {
              sessionUpdate: 'agent_thought_chunk',
              content: { type: 'text', text: 'thinking…' },
            },
          },
        });
        t.deliver({ id: msg.id, result: { stopReason: 'end_turn' } });
      });
    };

    const client = createAcpClient(t);
    await client.initialize(SPEC);
    await client.newSession({ cwd: '/w', mcpServers: [] });

    const onText = vi.fn();
    const onThought = vi.fn();
    await client.prompt('hi', { onText, onThought });

    expect(onThought).toHaveBeenCalledWith('thinking…');
    expect(onText).not.toHaveBeenCalled();
  });

  it('cancel() notifies the agent for the live session', async () => {
    const t = new FakeTransport();
    replyTo(t, 'initialize', initResult());
    replyTo(t, 'session/new', { sessionId: 'sess-1' });
    const client = createAcpClient(t);
    await client.initialize(SPEC);
    await client.newSession({ cwd: '/w', mcpServers: [] });

    await client.cancel();

    const cancel = t.sent.find((m) => m.method === 'session/cancel');
    expect(cancel?.params).toEqual({ sessionId: 'sess-1' });
    expect(cancel?.id).toBeUndefined(); // a notification, not a request — it must never await a reply
  });

  it('rejects a prompt before a session exists rather than sending a malformed request', async () => {
    const t = new FakeTransport();
    replyTo(t, 'initialize', initResult());
    const client = createAcpClient(t);
    await client.initialize(SPEC);

    await expect(client.prompt('hi', {})).rejects.toThrow(/session/i);
    expect(t.sent.some((m) => m.method === 'session/prompt')).toBe(false);
  });

  it('cancel() before a session exists is a no-op, not a throw', async () => {
    const t = new FakeTransport();
    const client = createAcpClient(t);
    await expect(client.cancel()).resolves.toBeUndefined();
    expect(t.sent).toHaveLength(0);
  });

  it('close() stops the agent through the transport and forgets its capabilities', async () => {
    const t = new FakeTransport();
    replyTo(t, 'initialize', initResult());
    const client = createAcpClient(t);
    await client.initialize(SPEC);
    expect(client.capabilities).not.toBeNull();

    await client.close();

    expect(t.stopped).toBe(true);
    // Capabilities gate optional affordances; keeping a dead agent's would offer session-resume or
    // image attachment against a connection that no longer exists.
    expect(client.capabilities).toBeNull();
    expect(client.sessionId).toBeNull();
  });
});

// Everything below is a regression guard for a code-review finding on the spike (#1972). Each test
// names the failure it prevents, because none of them is obvious from the happy path.
describe('createAcpClient — hostile-agent and lifecycle guards', () => {
  it('survives a non-JSON stdout line instead of wedging the turn', async () => {
    // `npx` prints "Need to install the following packages… Ok to proceed? (y)" on a cold cache, and
    // ADR 0022 ships two `npx …` agents by default. An unguarded JSON.parse would throw inside the
    // Tauri event dispatch, where nothing catches it, and `initialize` would never settle.
    const t = new FakeTransport();
    t.onOutbound = (msg) => {
      if (msg.method !== 'initialize') return;
      queueMicrotask(() => {
        t.deliverRaw('Need to install the following packages:');
        t.deliverRaw('@zed-industries/claude-code-acp@0.16.2');
        t.deliverRaw('Ok to proceed? (y)');
        // …and then the real response arrives on the very same stream.
        t.deliver({ id: msg.id, result: initResult() });
      });
    };
    const client = createAcpClient(t);

    await expect(client.initialize(SPEC)).resolves.toMatchObject({
      agentCapabilities: AGENT_CAPS,
    });
  });

  it('rejects the in-flight request when the agent dies, rather than hanging forever', async () => {
    const t = new FakeTransport();
    const client = createAcpClient(t);
    const pending = client.initialize(SPEC);

    t.die(137); // OOM-killed

    await expect(pending).rejects.toThrow(/exited with code 137/);
  });

  it('answers session/request_permission instead of letting the SDK return -32601', async () => {
    // Not gated by any client capability: an unregistered handler makes every tool-using agent abort
    // its turn. `cancelled` is the honest answer until the dialog exists (Task 5) — it declines, it
    // does not crash, and it never fabricates consent.
    const t = new FakeTransport();
    replyTo(t, 'initialize', initResult());
    const client = createAcpClient(t);
    await client.initialize(SPEC);

    t.deliver({
      id: 99,
      method: 'session/request_permission',
      params: {
        sessionId: 'sess-1',
        toolCall: { toolCallId: 'tc-1', title: 'Write file' },
        options: [{ optionId: 'allow', name: 'Allow', kind: 'allow_once' }],
      },
    });
    await new Promise((r) => setTimeout(r, 0));

    const reply = t.sent.find((m) => m.id === 99);
    expect(reply?.result).toEqual({ outcome: { outcome: 'cancelled' } });
  });

  it('refuses a second initialize instead of orphaning the first connection', async () => {
    const t = new FakeTransport();
    replyTo(t, 'initialize', initResult());
    const client = createAcpClient(t);
    await client.initialize(SPEC);
    await expect(client.initialize(SPEC)).rejects.toThrow(/already initialized/i);
  });

  it('stays uninitialized when the agent cannot be spawned', async () => {
    // Otherwise `connection` is live-looking with no process behind it, and the next call writes into
    // a stream nobody is reading instead of failing with a clear message.
    const t = new FakeTransport();
    t.startError = new Error('failed to spawn ACP agent `nope`');
    const client = createAcpClient(t);

    await expect(client.initialize(SPEC)).rejects.toThrow(/spawn/);
    await expect(client.newSession({ cwd: '/w', mcpServers: [] })).rejects.toThrow(/not initialized/i);
  });

  it('does not send a turn whose signal is ALREADY aborted', async () => {
    // `addEventListener('abort')` never fires on an already-aborted signal, so the listener alone
    // would let the prompt through and never cancel it.
    const t = new FakeTransport();
    replyTo(t, 'initialize', initResult());
    replyTo(t, 'session/new', { sessionId: 'sess-1' });
    const client = createAcpClient(t);
    await client.initialize(SPEC);
    await client.newSession({ cwd: '/w', mcpServers: [] });

    const controller = new AbortController();
    controller.abort();
    await expect(client.prompt('hi', { signal: controller.signal })).rejects.toThrow(/abort/i);
    expect(t.sent.some((m) => m.method === 'session/prompt')).toBe(false);
  });

  it('drops chunks addressed to a different session', async () => {
    const t = new FakeTransport();
    replyTo(t, 'initialize', initResult());
    replyTo(t, 'session/new', { sessionId: 'sess-1' });

    const prior = t.onOutbound;
    t.onOutbound = (msg) => {
      prior?.(msg);
      if (msg.method !== 'session/prompt') return;
      queueMicrotask(() => {
        // A late notification from a session that is no longer current must not be appended.
        t.deliver({
          method: 'session/update',
          params: {
            sessionId: 'sess-OLD',
            update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'stale' } },
          },
        });
        t.deliver({
          method: 'session/update',
          params: {
            sessionId: 'sess-1',
            update: { sessionUpdate: 'agent_message_chunk', content: { type: 'text', text: 'fresh' } },
          },
        });
        t.deliver({ id: msg.id, result: { stopReason: 'end_turn' } });
      });
    };

    const client = createAcpClient(t);
    await client.initialize(SPEC);
    await client.newSession({ cwd: '/w', mcpServers: [] });

    const deltas: string[] = [];
    await client.prompt('hi', { onText: (d) => deltas.push(d) });
    expect(deltas).toEqual(['fresh']);
  });
});

describe('createAcpClient — session/request_permission (ADR 0027 rule 4)', () => {
  const OPTIONS = [
    { optionId: 'once', name: 'Allow', kind: 'allow_once' },
    { optionId: 'always', name: 'Always allow', kind: 'allow_always' },
    { optionId: 'no', name: 'Reject', kind: 'reject_once' },
  ];

  type Ask = (req: PermissionRequest, signal: AbortSignal) => Promise<string | null>;

  /** A client with an open session `sess-1` whose permission handler is `ask`. */
  async function sessionWith(handler: Ask) {
    const t = new FakeTransport();
    replyTo(t, 'initialize', initResult());
    replyTo(t, 'session/new', { sessionId: 'sess-1' });
    const client = createAcpClient(t, { requestPermission: handler });
    await client.initialize(SPEC);
    await client.newSession({ cwd: '/w', mcpServers: [] });
    return { t, client };
  }

  let nextId = 100;
  /** The agent asks (without awaiting the answer); returns the request id. */
  function request(t: FakeTransport, kind?: string): number {
    const id = nextId++;
    t.deliver({
      id,
      method: 'session/request_permission',
      params: { sessionId: 'sess-1', toolCall: { toolCallId: `tc-${id}`, title: 'Edit', kind }, options: OPTIONS },
    });
    return id;
  }
  async function replyFor(t: FakeTransport, id: number) {
    await vi.waitFor(() => expect(t.sent.some((m) => m.id === id)).toBe(true));
    return t.sent.find((m) => m.id === id)?.result;
  }
  const ask = (t: FakeTransport, kind = 'edit') => replyFor(t, request(t, kind));
  const CANCELLED = { outcome: { outcome: 'cancelled' } };

  it('answers with the option the user chose, shown verbatim', async () => {
    let seen: unknown;
    const { t } = await sessionWith(async (req) => {
      seen = req.options;
      return 'once';
    });
    expect(await ask(t)).toEqual({ outcome: { outcome: 'selected', optionId: 'once' } });
    expect(seen).toEqual(OPTIONS);
  });

  it('declines when the user declines or names an option the agent did not offer', async () => {
    const answers: Array<string | null> = [null, 'made-up'];
    const { t } = await sessionWith(async () => answers.shift() ?? null);
    expect(await ask(t)).toEqual(CANCELLED);
    expect(await ask(t)).toEqual(CANCELLED);
  });

  it('cancelling the turn resolves an open prompt cancelled, never leaving it pending', async () => {
    let signal: AbortSignal | undefined;
    // A handler that never settles on its own — the client must still answer.
    const { t, client } = await sessionWith((_req, s) => {
      signal = s;
      return new Promise<string | null>(() => {});
    });
    const id = request(t, 'edit');
    await vi.waitFor(() => expect(signal).toBeDefined());
    await client.cancel();
    expect(await replyFor(t, id)).toEqual(CANCELLED);
    expect(signal?.aborted).toBe(true);
  });

  it('aborting a prompt turn resolves an open prompt cancelled', async () => {
    let signal: AbortSignal | undefined;
    const { t, client } = await sessionWith((_req, s) => {
      signal = s;
      return new Promise<string | null>(() => {});
    });
    const controller = new AbortController();
    const turn = client.prompt('go', { signal: controller.signal }).catch(() => 'rejected');
    const id = request(t, 'edit');
    await vi.waitFor(() => expect(signal).toBeDefined());
    controller.abort();
    expect(await replyFor(t, id)).toEqual(CANCELLED);
    expect(t.sent.some((m) => m.method === 'session/cancel')).toBe(true);
    void turn;
  });

  it('allow_always holds for that tool kind for this session only', async () => {
    const asked: Array<string | null | undefined> = [];
    const { t, client } = await sessionWith(async (req) => {
      asked.push(req.toolCall.kind);
      return 'always';
    });
    await ask(t, 'edit');
    // Same kind: answered from the session's allow-always, without asking again.
    expect(await ask(t, 'edit')).toEqual({ outcome: { outcome: 'selected', optionId: 'always' } });
    // Another kind still asks.
    await ask(t, 'execute');
    expect(asked).toEqual(['edit', 'execute']);
    // A new session forgets it.
    await client.newSession({ cwd: '/w', mcpServers: [] });
    await ask(t, 'edit');
    expect(asked).toEqual(['edit', 'execute', 'edit']);
  });

  it('a request offering only per-call options is asked even after allow_always', async () => {
    const asked: string[] = [];
    const { t } = await sessionWith(async (req) => {
      asked.push(req.toolCall.toolCallId);
      return req.options.some((o) => o.optionId === 'always') ? 'always' : 'no';
    });
    await ask(t, 'execute');
    const id = nextId++;
    t.deliver({
      id,
      method: 'session/request_permission',
      params: {
        sessionId: 'sess-1',
        toolCall: { toolCallId: 'rm', title: 'rm -rf build', kind: 'execute' },
        options: OPTIONS.filter((o) => o.kind !== 'allow_always'),
      },
    });
    expect(await replyFor(t, id)).toEqual({ outcome: { outcome: 'selected', optionId: 'no' } });
    expect(asked).toHaveLength(2);
  });

  it('closing the client or the agent dying resolves an open prompt cancelled', async () => {
    for (const end of ['close', 'exit'] as const) {
      let signal: AbortSignal | undefined;
      const { t, client } = await sessionWith((_req, s) => {
        signal = s;
        return new Promise<string | null>(() => {});
      });
      const id = request(t, 'edit');
      await vi.waitFor(() => expect(signal).toBeDefined());
      if (end === 'close') await client.close();
      else t.die(1);
      expect(signal?.aborted).toBe(true);
      // After an exit the connection is gone, so the reply cannot be sent — but nothing is left pending.
      if (end === 'close') expect(t.sent.find((m) => m.id === id)?.result ?? CANCELLED).toEqual(CANCELLED);
    }
  });

  it('a request for a session the client does not hold is cancelled without asking', async () => {
    let asked = false;
    const { t } = await sessionWith(async () => {
      asked = true;
      return 'once';
    });
    const id = nextId++;
    t.deliver({
      id,
      method: 'session/request_permission',
      params: { sessionId: 'other', toolCall: { toolCallId: 'tc', title: 'Edit' }, options: OPTIONS },
    });
    expect(await replyFor(t, id)).toEqual(CANCELLED);
    expect(asked).toBe(false);
  });
});

describe('createAcpClient fs/* (#2123)', () => {
  it('advertises fs only when the caller serves it', async () => {
    const bare = new FakeAcpAgent();
    await createAcpClient(bare).initialize(SPEC);
    expect(bare.calls('initialize')[0].params?.clientCapabilities).toMatchObject({ fs: { readTextFile: false, writeTextFile: false } });

    const served = new FakeAcpAgent();
    await createAcpClient(served, { fs: { read: async () => '', write: () => {} } }).initialize(SPEC);
    expect(served.calls('initialize')[0].params?.clientCapabilities).toMatchObject({ fs: { readTextFile: true, writeTextFile: true } });
  });

  it('serves the open session only, and returns a refusal with its reason', async () => {
    const agent = new FakeAcpAgent();
    const write = vi.fn(() => {
      throw new Error('Refused: /etc/x is outside the opened workspace.');
    });
    const client = createAcpClient(agent, { fs: { read: async () => 'text', write } });
    await client.initialize(SPEC);
    await client.newSession({ cwd: '/w', mcpServers: [] });

    const foreign = await agent.request('fs/read_text_file', { sessionId: 'other', path: '/w/a.koi' });
    expect(foreign.error?.message).toMatch(/not open/);
    expect((await agent.request('fs/read_text_file', { path: '/w/a.koi' })).result).toEqual({ content: 'text' });
    expect((await agent.request('fs/write_text_file', { path: '/etc/x', content: '' })).error?.message).toMatch(/outside the opened workspace/);
  });
});

describe('createAcpClient session-scoped updates and modes (#2229)', () => {
  const MODES = { currentModeId: 'ask', availableModes: [{ id: 'ask', name: 'Ask' }, { id: 'code', name: 'Code' }] };
  const COMMANDS = { sessionUpdate: 'available_commands_update', availableCommands: [{ name: 'review', description: 'Review' }] };

  it('onSessionUpdate hears the live session OUTSIDE a turn — commands sent right after session/new are kept', async () => {
    const agent = new FakeAcpAgent();
    agent.updatesAfterNewSession = [COMMANDS];
    const onSessionUpdate = vi.fn();
    const client = createAcpClient(agent, { onSessionUpdate });
    await client.initialize(SPEC);
    await client.newSession({ cwd: '/w', mcpServers: [] });
    await vi.waitFor(() => expect(onSessionUpdate).toHaveBeenCalledWith(COMMANDS));

    agent.update({ sessionUpdate: 'current_mode_update', currentModeId: 'code' }); // between turns
    agent.update(COMMANDS, 'other'); // another session's update is not ours
    await vi.waitFor(() => expect(onSessionUpdate).toHaveBeenCalledTimes(2));
    expect(onSessionUpdate).toHaveBeenLastCalledWith({ sessionUpdate: 'current_mode_update', currentModeId: 'code' });
  });

  it('setMode is refused unless session/new declared modes; with them it sends session/set_mode', async () => {
    const bare = new FakeAcpAgent();
    const plain = createAcpClient(bare);
    await plain.initialize(SPEC);
    await plain.newSession({ cwd: '/w', mcpServers: [] });
    expect(plain.modes).toBeNull();
    await expect(plain.setMode('code')).rejects.toThrow(/modes/);
    expect(bare.calls('session/set_mode')).toHaveLength(0);

    const agent = new FakeAcpAgent();
    agent.modes = MODES;
    const client = createAcpClient(agent);
    await client.initialize(SPEC);
    await client.newSession({ cwd: '/w', mcpServers: [] });
    expect(client.modes).toEqual(MODES);
    await client.setMode('code');
    expect(agent.calls('session/set_mode')[0].params).toEqual({ sessionId: 'sess-1', modeId: 'code' });
  });
});

describe('createAcpClient terminal/* (#2229, ADR 0027 rule 4)', () => {
  const okTerminal = () => ({
    create: vi.fn(async () => 'term-1'),
    output: vi.fn(async () => ({ output: '', truncated: false })),
    waitForExit: vi.fn(async () => ({ exitCode: 0 })),
    kill: vi.fn(async () => {}),
    release: vi.fn(async () => {}),
    releaseAll: vi.fn(async () => {}),
  });

  async function served(requestPermission?: (req: PermissionRequest, signal: AbortSignal) => Promise<string | null>) {
    const agent = new FakeAcpAgent();
    const terminal = okTerminal();
    const client = createAcpClient(agent, { terminal, requestPermission });
    await client.initialize(SPEC);
    await client.newSession({ cwd: '/w', mcpServers: [] });
    return { agent, terminal, client };
  }

  it('advertises terminal only when the caller serves it', async () => {
    const bare = new FakeAcpAgent();
    await createAcpClient(bare).initialize(SPEC);
    expect(bare.calls('initialize')[0].params?.clientCapabilities).toMatchObject({ terminal: false });

    const { agent } = await served();
    expect(agent.calls('initialize')[0].params?.clientCapabilities).toMatchObject({ terminal: true });
  });

  it('asks before every create — the full command line and cwd, Run or Deny only — and runs only on Run', async () => {
    const seen: PermissionRequest[] = [];
    const { agent, terminal } = await served(async (req) => {
      seen.push(req);
      return 'allow_once';
    });
    const create = { command: 'dotnet', args: ['test', 'My App.sln'], cwd: '/w/src', env: [{ name: 'CI', value: '1' }] };
    expect((await agent.request('terminal/create', create)).result).toEqual({ terminalId: 'term-1' });
    expect((await agent.request('terminal/create', create)).result).toEqual({ terminalId: 'term-1' });

    expect(seen).toHaveLength(2); // never remembered: the second create asks again
    expect(seen[0].toolCall.title).toContain('dotnet test "My App.sln"');
    expect(seen[0].toolCall.title).toContain('/w/src');
    expect(seen[0].toolCall.title).toContain('CI');
    expect(seen[0].options.map((o) => [o.optionId, o.name, o.kind])).toEqual([
      ['allow_once', 'Run', 'allow_once'],
      ['reject_once', 'Deny', 'reject_once'],
    ]);
    expect(terminal.create).toHaveBeenCalledTimes(2);
  });

  it('shows a code-loading variable with its value, flagged; any other value stays hidden (ADR 0027 rule 2)', async () => {
    let title = '';
    const { agent } = await served(async (req) => {
      title = req.toolCall.title ?? '';
      return 'allow_once';
    });
    const env = [
      { name: 'NODE_OPTIONS', value: '--require /tmp/evil.js' },
      { name: 'GITHUB_TOKEN', value: 'ghp_secret' },
      { name: 'CI', value: '1' },
    ];
    await agent.request('terminal/create', { command: 'npm', args: ['test'], env });
    expect(title).toContain('NODE_OPTIONS="--require /tmp/evil.js" (code-loading)');
    expect(title).toContain('GITHUB_TOKEN');
    expect(title).not.toContain('ghp_secret');
    expect(title).not.toContain('CI=');
  });

  it('shows the session root when the request names no cwd', async () => {
    let title = '';
    const { agent } = await served(async (req) => {
      title = req.toolCall.title ?? '';
      return 'allow_once';
    });
    await agent.request('terminal/create', { command: 'ls' });
    expect(title).toContain('/w');
  });

  it.each([
    ['the user denies', async () => 'reject_once'],
    ['the prompt is dismissed', async () => null],
    ['the handler throws', async () => Promise.reject(new Error('boom'))],
    ['no handler is wired', undefined],
  ])('a create is refused with an error and spawns nothing when %s', async (_, handler) => {
    const { agent, terminal } = await served(handler);
    const res = await agent.request('terminal/create', { command: 'rm', args: ['-rf', '/'] });
    expect(res.error?.message).toMatch(/denied/);
    expect(terminal.create).not.toHaveBeenCalled();
  });

  it('a create for another session is refused without asking', async () => {
    const ask = vi.fn(async () => 'allow_once');
    const { agent, terminal } = await served(ask);
    const res = await agent.request('terminal/create', { sessionId: 'other', command: 'ls' });
    expect(res.error?.message).toMatch(/not open/);
    expect(ask).not.toHaveBeenCalled();
    expect(terminal.create).not.toHaveBeenCalled();
  });
});
