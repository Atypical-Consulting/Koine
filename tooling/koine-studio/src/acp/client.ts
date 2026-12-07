// The Agent Client Protocol client core (#1970 Task 3, ADR 0022).
//
// Adapts Studio's callback-shaped {@link AcpTransport} onto the ACP SDK's `Stream` and exposes the
// calls the assistant panel needs: `initialize`, `newSession`, `loadSession`, `prompt`, `setMode`, `cancel`.
//
// WHY NOT `ndJsonStream`. The SDK ships a helper that frames newline-delimited JSON over byte
// streams — but our Rust broker ALREADY owns that framing (`acp.rs`: `write_line` appends the `\n`,
// `read_line_frame` strips it). Using it here would encode the newline twice and hand the agent a
// stream neither side could parse. So the adapter below moves whole JSON-RPC envelopes and leaves
// framing where it belongs: at the process boundary.
//
// CAPABILITIES ARE PROMISES. `fs` is advertised only when the caller hands in an {@link AcpFs} (the
// assistant panel's change-set bridge, #2123), and `terminal` only with an {@link AcpTerminal} (the
// host's agent-terminal broker, #2229): an agent told we can `terminal/create` would otherwise call a
// method that does not exist. Under-promising degrades; over-promising breaks the turn.
import { client, PROTOCOL_VERSION, RequestError } from '@agentclientprotocol/sdk';
import type {
  AgentRequestParamsByMethod,
  CreateTerminalRequest,
  EnvVariable,
  ReadTextFileRequest,
  AgentRequestResponsesByMethod,
  AnyMessage,
  ClientConnection,
  PermissionOption,
  RequestPermissionRequest,
  RequestPermissionResponse,
  SessionModeState,
  SessionUpdate,
  Stream,
  TerminalExitStatus,
  TerminalOutputResponse,
  WriteTextFileRequest,
} from '@agentclientprotocol/sdk';
import { isCodeLoadingEnv } from '@/acp/agentEnvSecrets';
import type { AcpTransport, AgentSpec } from '@/host/types';

type InitializeResponse = AgentRequestResponsesByMethod['initialize'];
type NewSessionParams = AgentRequestParamsByMethod['session/new'];
type LoadSessionParams = AgentRequestParamsByMethod['session/load'];
/** The agent's negotiated capabilities — what the caller gates optional methods on. */
export type AgentCapabilities = InitializeResponse['agentCapabilities'];

export interface AcpPromptOptions {
  /** Called with each `agent_message_chunk` text delta, in arrival order. */
  onText?: (delta: string) => void;
  /** Called with each `agent_thought_chunk` delta — the agent's reasoning, rendered distinctly. */
  onThought?: (delta: string) => void;
  /** Called with EVERY `session/update` of the turn, in arrival order (the transcript mapper, #2123). */
  onUpdate?: (update: SessionUpdate) => void;
  /** Aborting cancels the turn agent-side (`session/cancel`), not just locally. */
  signal?: AbortSignal;
}

/** An agent's `session/request_permission`, verbatim: the tool call it wants to run and its options. */
export type PermissionRequest = RequestPermissionRequest;

export interface AcpClientOptions {
  /** Name announced to the agent at `initialize`. */
  clientName?: string;
  /**
   * Ask the user about a `session/request_permission` (ADR 0027 rule 4) — the panel shows the agent's
   * options verbatim. Resolve with the chosen option's id, or null to decline. `signal` aborts when
   * the turn is cancelled, a new session starts or the client closes; the client then answers
   * `cancelled` itself, so a handler that never settles cannot hang the agent. Omitted, every request
   * is answered `cancelled`: the client never fabricates consent.
   */
  requestPermission?: (request: PermissionRequest, signal: AbortSignal) => Promise<string | null>;
  /** Serve `fs/read_text_file` / `fs/write_text_file`. Omitted, the `fs` capability is not advertised. */
  fs?: AcpFs;
  /** Serve `terminal/*`. Omitted, the `terminal` capability is not advertised. */
  terminal?: AcpTerminal;
  /**
   * Every `session/update` of the LIVE session, in or out of a turn (#2229). Session-scoped kinds —
   * `available_commands_update`, `current_mode_update` — typically arrive right after `session/new`
   * or between turns, where the per-turn `onUpdate` cannot hear them.
   */
  onSessionUpdate?: (update: SessionUpdate) => void;
  /** A session opened, with the modes its `session/new` declared (or null) — called before any of its
   *  updates reach `onSessionUpdate`, so state from the previous session can be dropped first. */
  onSessionStart?: (modes: SessionModeState | null) => void;
}

/** The client side of ACP's `fs/*` methods. A throw is answered to the agent as a JSON-RPC error. */
export interface AcpFs {
  read(params: ReadTextFileRequest): Promise<string>;
  write(params: WriteTextFileRequest): void | Promise<void>;
}

/** The client side of ACP's `terminal/*` methods, by terminal id. A throw is answered as a JSON-RPC error. */
export interface AcpTerminal {
  /** Run the command (the client has already asked the user); resolves with the terminal id. */
  create(params: CreateTerminalRequest): Promise<string>;
  output(terminalId: string): Promise<TerminalOutputResponse>;
  waitForExit(terminalId: string): Promise<TerminalExitStatus>;
  kill(terminalId: string): Promise<void>;
  release(terminalId: string): Promise<void>;
  /** Release every terminal opened so far — the session ended. */
  releaseAll(): Promise<void>;
}

/** A word as a reader would type it: one with spaces or quotes is JSON-quoted. */
const quote = (a: string): string => (a === '' || /[\s"'\\$`]/.test(a) ? JSON.stringify(a) : a);

/** `command args…` as a reader would type it. */
function commandLine(command: string, args: readonly string[] = []): string {
  return [command, ...args].map(quote).join(' ');
}

/** The env a create sets, by name. A code-loading variable is shown WITH its value and flagged — it
 *  changes which code runs, so it is never hidden (ADR 0027 rules 2–3); any other value stays hidden. */
function envLine(env: readonly EnvVariable[]): string {
  if (!env.length) return '';
  const shown = env.map((e) => (isCodeLoadingEnv(e.name) ? `${e.name}=${quote(e.value)} (code-loading)` : e.name));
  return `, with ${shown.join(', ')} set`;
}

const RUN = 'allow_once';
const CANCELLED: RequestPermissionResponse = { outcome: { outcome: 'cancelled' } };

export interface AcpClient {
  /** The agent's capabilities once `initialize` has resolved; null before that. */
  readonly capabilities: AgentCapabilities | null;
  /** The live session id, or null before `newSession`. */
  readonly sessionId: string | null;
  /** The modes `session/new` declared, or null — the agent then takes no `session/set_mode`. */
  readonly modes: SessionModeState | null;
  /** Spawn the agent and negotiate versions/capabilities. */
  initialize(spec: AgentSpec): Promise<InitializeResponse>;
  /** Open a session and remember its id. Returns the id. */
  newSession(params: NewSessionParams): Promise<string>;
  /**
   * Resume a previous session (`session/load`, #2229) — only when `initialize` declared `loadSession`.
   * Resolves with the history the agent replayed before answering, in order; that replay is relayed to
   * `onSessionUpdate` too, after `onSessionStart`, so session-scoped kinds land on the new session.
   */
  loadSession(params: LoadSessionParams): Promise<SessionUpdate[]>;
  /** Send a prompt turn; resolves with the agent's stop reason. */
  prompt(text: string, options?: AcpPromptOptions): Promise<string>;
  /** Switch the live session's mode (`session/set_mode`); refused unless `session/new` declared modes. */
  setMode(modeId: string): Promise<void>;
  /** Cancel the turn in flight. A no-op when no session is open. */
  cancel(): Promise<void>;
  /** Close the connection and stop the agent. */
  close(): Promise<void>;
}

/**
 * Bridge the callback transport to the SDK's message stream. The readable side is wired in
 * `start(controller)`, which runs synchronously at construction — so the handler is attached before
 * anything can arrive, and the agent's very first message cannot be dropped.
 */
function streamOver(transport: AcpTransport, onExit: () => void): Stream {
  let controller: ReadableStreamDefaultController<AnyMessage> | null = null;
  const readable = new ReadableStream<AnyMessage>({
    start(c) {
      controller = c;
      transport.onMessage((json) => {
        let message: AnyMessage;
        try {
          message = JSON.parse(json) as AnyMessage;
        } catch {
          // NOT a protocol message, and not an error either. A third-party agent shares its stdout
          // with whatever it feels like printing — `npx` announces a cold-cache install, agents emit
          // banners and progress lines — and the broker only filters blank ones. Dropping the line
          // keeps the connection alive; throwing would escape into Tauri's event dispatch, where
          // nothing catches it, and the in-flight request would hang forever instead of failing.
          return;
        }
        controller?.enqueue(message);
      });
      transport.onExit((code) => {
        onExit(); // the session ended with the process: open permission prompts resolve `cancelled`
        // The child is gone. Error the readable so the SDK rejects every pending request: a dead
        // agent must surface as a failed turn, not as a promise that can no longer settle.
        try {
          controller?.error(new Error(`ACP agent exited with code ${code}`));
        } catch {
          // already closed or errored — nothing to report twice
        }
        controller = null;
      });
    },
  });
  const writable = new WritableStream<AnyMessage>({
    async write(message) {
      await transport.send(JSON.stringify(message));
    },
  });
  return { readable, writable };
}

/** The turn currently in flight, and the session it belongs to. */
interface ActiveTurn {
  readonly sessionId: string;
  readonly options: AcpPromptOptions;
}

export function createAcpClient(
  transport: AcpTransport,
  options: AcpClientOptions = {},
): AcpClient {
  // The turn currently in flight. `session/update` is a connection-level notification, so this is
  // what routes a chunk to the caller that asked for it; null between turns means chunks from a
  // cancelled-but-still-draining turn are dropped rather than appended to the next one.
  let active: ActiveTurn | null = null;
  let sessionId: string | null = null;
  /** The live session's root — where a `terminal/create` without a cwd runs. */
  let sessionCwd = '';
  let modes: SessionModeState | null = null;
  let capabilities: AgentCapabilities | null = null;
  let connection: ClientConnection | null = null;
  /** The `session/load` in flight: the replay it streams is collected here, not routed to a turn. */
  let loading: { readonly sessionId: string; readonly replay: SessionUpdate[] } | null = null;

  const app = client({ name: options.clientName ?? 'koine-studio' });

  app.onNotification('session/update', ({ params }) => {
    // Match the session as well as the turn: `session/update` is connection-scoped, so after a second
    // `newSession` a late notification from the previous one would otherwise be appended to the
    // current turn's text.
    const update = params.update;
    if (loading && params.sessionId === loading.sessionId) {
      loading.replay.push(update);
      return;
    }
    if (params.sessionId === sessionId) options.onSessionUpdate?.(update);
    if (!active || params.sessionId !== active.sessionId) return;
    active.options.onUpdate?.(update);
    if (update.sessionUpdate === 'agent_message_chunk' && update.content.type === 'text') {
      active.options.onText?.(update.content.text);
    } else if (update.sessionUpdate === 'agent_thought_chunk' && update.content.type === 'text') {
      active.options.onThought?.(update.content.text);
    }
    // Every other update kind reaches the caller only through `onUpdate`.
  });

  // `session/request_permission` is a BASELINE client method — unlike `fs/*` and `terminal/*` there is
  // no client capability that can decline to offer it, so an unregistered handler makes the SDK answer
  // `-32601 Method not found` and the agent aborts the turn.
  //
  // ADR 0027 rule 4: the user answers with one of the agent's own options; `allow_always` holds for
  // the tool kind for THIS session only (never persisted, never a host pin); a cancelled turn, a new
  // session or a closed client resolves an open prompt `cancelled`; and nothing here answers "allow"
  // on the user's behalf except that session-scoped allow-always.
  const allowAlwaysKinds = new Set<string>();
  const pendingPermissions = new Set<AbortController>();
  /** Resolve every open prompt `cancelled`. `endSession` also forgets the session's allow-always answers. */
  function abortPermissions(endSession = false): void {
    for (const c of pendingPermissions) c.abort();
    pendingPermissions.clear();
    if (endSession) allowAlwaysKinds.clear();
  }

  /** The session is over: its prompts resolve `cancelled` and every terminal it opened is released. */
  function endSession(): void {
    abortPermissions(true);
    void terminal?.releaseAll().catch(() => {});
  }

  /** Ask the user; resolves with the offered option they picked, or null (declined, dismissed, aborted,
   *  no handler). Never answers on the user's behalf. */
  async function askUser(params: RequestPermissionRequest): Promise<PermissionOption | null> {
    const ask = options.requestPermission;
    if (!ask) return null;
    const controller = new AbortController();
    pendingPermissions.add(controller);
    try {
      const aborted = new Promise<null>((resolve) =>
        controller.signal.addEventListener('abort', () => resolve(null), { once: true }),
      );
      const choice = await Promise.race([ask(params, controller.signal), aborted]).catch(() => null);
      if (controller.signal.aborted) return null;
      // Only an option the agent offered is an answer; anything else declines.
      return params.options.find((o) => o.optionId === choice) ?? null;
    } finally {
      pendingPermissions.delete(controller);
    }
  }

  app.onRequest('session/request_permission', async ({ params }) => {
    if (!sessionId || params.sessionId !== sessionId) return CANCELLED;
    const selected = (optionId: string): RequestPermissionResponse => ({
      outcome: { outcome: 'selected', optionId },
    });
    const kind = params.toolCall.kind ?? null;
    // Answered from memory only when the agent offers allow-always again: a request that asks for
    // per-call consent (allow_once/reject only) is always shown to the user.
    const remembered = params.options.find((o) => o.kind === 'allow_always');
    if (kind && allowAlwaysKinds.has(kind) && remembered) return selected(remembered.optionId);
    const option = await askUser(params);
    if (!option) return CANCELLED;
    if (option.kind === 'allow_always' && kind) allowAlwaysKinds.add(kind);
    return selected(option.optionId);
  });

  // `fs/*` and `terminal/*` for the live session only — a request naming another session is refused,
  // never served. Errors go back as `invalid params` WITH their message: the SDK reports any other
  // throw as a bare "Internal error", and an agent told only that cannot tell a refused path from a crash.
  const serve = async <T>(id: string, run: () => Promise<T>): Promise<T> => {
    try {
      if (!sessionId || id !== sessionId) throw new Error('request for a session that is not open');
      return await run();
    } catch (e) {
      throw RequestError.invalidParams(undefined, e instanceof Error ? e.message : String(e));
    }
  };

  const fs = options.fs;
  if (fs) {
    app.onRequest('fs/read_text_file', ({ params }) =>
      serve(params.sessionId, async () => ({ content: await fs.read(params) })),
    );
    app.onRequest('fs/write_text_file', ({ params }) =>
      serve(params.sessionId, async () => {
        await fs.write(params);
        return {};
      }),
    );
  }

  const terminal = options.terminal;
  if (terminal) {
    // A prompt per create (#2229): the full command line and where it runs, Run or Deny only. Never
    // remembered — no allow-always is offered, so the session memory above cannot answer it — and
    // anything but Run (deny, dismiss, abort, no handler) refuses the create before the host is asked.
    let asked = 0;
    app.onRequest('terminal/create', ({ params }) =>
      serve(params.sessionId, async () => {
        const cwd = !params.cwd
          ? sessionCwd
          : /^([/\\]|[A-Za-z]:[/\\])/.test(params.cwd)
            ? params.cwd
            : `${sessionCwd}/${params.cwd}`;
        const env = envLine(params.env ?? []);
        const choice = await askUser({
          sessionId: params.sessionId,
          toolCall: {
            toolCallId: `terminal-create-${++asked}`,
            title: `${commandLine(params.command, params.args)} (in ${cwd}${env})`,
            kind: 'execute',
          },
          options: [
            { optionId: RUN, name: 'Run', kind: 'allow_once' },
            { optionId: 'reject_once', name: 'Deny', kind: 'reject_once' },
          ],
        });
        if (choice?.optionId !== RUN) throw new Error(`running \`${params.command}\` was denied`);
        return { terminalId: await terminal.create(params) };
      }),
    );
    app.onRequest('terminal/output', ({ params }) =>
      serve(params.sessionId, () => terminal.output(params.terminalId)),
    );
    app.onRequest('terminal/wait_for_exit', ({ params }) =>
      serve(params.sessionId, () => terminal.waitForExit(params.terminalId)),
    );
    app.onRequest('terminal/kill', ({ params }) =>
      serve(params.sessionId, async () => {
        await terminal.kill(params.terminalId);
        return {};
      }),
    );
    app.onRequest('terminal/release', ({ params }) =>
      serve(params.sessionId, async () => {
        await terminal.release(params.terminalId);
        return {};
      }),
    );
  }

  /** The live connection, or a clear error — never an implicit re-`initialize`. */
  function requireConnection(): ClientConnection {
    if (!connection) throw new Error('ACP client is not initialized');
    return connection;
  }

  function requireSession(): string {
    if (!sessionId) throw new Error('no ACP session is open — call newSession first');
    return sessionId;
  }

  return {
    get capabilities() {
      return capabilities;
    },
    get sessionId() {
      return sessionId;
    },
    get modes() {
      return modes;
    },

    async initialize(spec: AgentSpec): Promise<InitializeResponse> {
      // A second `initialize` would re-register the transport's single `onMessage`, silently orphaning
      // the previous connection with its pending requests unresolvable. Refuse instead.
      if (connection) throw new Error('ACP client is already initialized — call close() first');
      // Wire the stream first (so the agent cannot out-run our reader), spawn second, and only then
      // publish `connection` — a spawn that fails must leave the client uninitialized rather than
      // holding a live-looking connection with no process behind it.
      const stream = streamOver(transport, endSession);
      await transport.start(spec);
      const connected = app.connect(stream);
      connection = connected;
      const response = await connected.agent.request('initialize', {
        protocolVersion: PROTOCOL_VERSION,
        clientCapabilities: {
          // See the module header: advertised only when served.
          fs: { readTextFile: !!fs, writeTextFile: !!fs },
          terminal: !!terminal,
        },
      });
      capabilities = response.agentCapabilities;
      return response;
    },

    async newSession(params: NewSessionParams): Promise<string> {
      // The previous session ends here: its prompts resolve `cancelled`, its allow-always answers are
      // forgotten, its terminals released, and no request from it is answered while `session/new` is in flight.
      endSession();
      sessionId = null;
      modes = null;
      const response = await requireConnection().agent.request('session/new', params);
      sessionId = response.sessionId;
      sessionCwd = params.cwd;
      modes = response.modes ?? null;
      options.onSessionStart?.(modes);
      return response.sessionId;
    },

    async loadSession(params: LoadSessionParams): Promise<SessionUpdate[]> {
      if (!capabilities?.loadSession) throw new Error('the agent does not support session/load (no loadSession capability)');
      // Ends the previous session exactly as `newSession` does.
      endSession();
      sessionId = null;
      modes = null;
      const replay: SessionUpdate[] = [];
      loading = { sessionId: params.sessionId, replay };
      try {
        const response = await requireConnection().agent.request('session/load', params);
        sessionId = params.sessionId;
        sessionCwd = params.cwd;
        modes = response.modes ?? null;
      } finally {
        loading = null;
      }
      options.onSessionStart?.(modes);
      for (const update of replay) options.onSessionUpdate?.(update);
      return replay;
    },

    async setMode(modeId: string): Promise<void> {
      const session = requireSession();
      // A `modes` field in the `session/new` response is how an agent declares `session/set_mode`.
      if (!modes) throw new Error('the agent declared no session modes');
      await requireConnection().agent.request('session/set_mode', { sessionId: session, modeId });
    },

    async prompt(text: string, promptOptions: AcpPromptOptions = {}): Promise<string> {
      const connected = requireConnection();
      const session = requireSession();
      // An ALREADY-aborted signal never fires `abort`, so registering a listener would silently do
      // nothing and the turn would be sent anyway — the exact outcome the listener exists to prevent.
      if (promptOptions.signal?.aborted) throw new Error('prompt aborted before it was sent');

      const turn: ActiveTurn = { sessionId: session, options: promptOptions };
      active = turn;
      // An abort must reach the AGENT — cancelling only locally would leave it working (and billing)
      // on a turn nobody is reading. The rejection is swallowed because the connection may already be
      // closed (an agent that crashed mid-turn), and cancelling a dead turn is moot, not an error.
      const onAbort = () => {
        abortPermissions();
        void connected.agent.notify('session/cancel', { sessionId: session }).catch(() => {});
      };
      promptOptions.signal?.addEventListener('abort', onAbort, { once: true });
      try {
        const response = await connected.agent.request('session/prompt', {
          sessionId: session,
          prompt: [{ type: 'text', text }],
        });
        return response.stopReason;
      } finally {
        promptOptions.signal?.removeEventListener('abort', onAbort);
        // Only clear OUR turn: if an overlapping prompt has since taken the slot, blanking it here
        // would mute every remaining chunk of a turn that is still running.
        if (active === turn) active = null;
      }
    },

    async cancel(): Promise<void> {
      // Deliberately a no-op rather than a throw: "stop" is a UI affordance that can legitimately be
      // hit when nothing is running, and making the caller guard would just push this check upward.
      if (!connection || !sessionId) return;
      abortPermissions();
      await connection.agent.notify('session/cancel', { sessionId });
    },

    async close(): Promise<void> {
      endSession();
      connection?.close();
      connection = null;
      sessionId = null;
      modes = null;
      active = null;
      // Cleared too: `capabilities` is what callers gate optional affordances on, so leaving the dead
      // agent's capabilities behind would keep offering session-resume or image attachment against a
      // connection that no longer exists.
      capabilities = null;
      await transport.stop();
    },
  };
}
