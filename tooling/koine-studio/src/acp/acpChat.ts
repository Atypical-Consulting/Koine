// The assistant panel's ACP session driver (#2123, ADR 0022 + ADR 0027).
//
// Owns ONE agent session for the panel: the agent is launched lazily on the first prompt (the host's
// consent dialog runs inside `acp_start`), opened with Koine's own MCP server (`koineMcpServers`),
// and reused turn after turn. It is relaunched only when it has to be — the selected agent or the
// opened root changed (a different launch spec), or the agent died — and never behind the user's
// back mid-turn: a dead agent fails the turn in flight (the client errors every pending request) and
// the NEXT prompt starts a fresh one.
//
// A relaunch RESUMES (#2229): the session id is remembered per launch (`sessions`), and when the agent
// declares `loadSession` the next launch `session/load`s it — the agent's replay then replaces the
// panel's local transcript (`onHistory`), so no turn shows twice. A load that fails opens a new session.
// The handshake is bounded (`handshakeTimeoutMs`): an agent that never answers fails the turn instead
// of spinning until Stop. The clock starts once the host has STARTED the agent — its consent dialog and
// the spawn are the user's time, not the agent's.
//
// Each turn gets its own staging session: the agent's `fs/write_text_file` calls land there through
// `createFsBridge` and come back to the panel, which stages them into the change-set review. A write
// arriving between turns is refused — there is no review for it to land in.
import type { SessionModeState, SessionUpdate } from '@agentclientprotocol/sdk';
import { createAcpClient, type AcpClient, type AcpClientOptions } from '@/acp/client';
import { createFsBridge, type FsBridge } from '@/acp/fsBridge';
import { koineMcpServers } from '@/acp/mcpHandoff';
import { replayedMessages } from '@/acp/sessionUpdate';
import { createTerminalBridge } from '@/acp/terminalBridge';
import type { ChatMessage } from '@/ai/chatTypes';
import type { WorkspaceFilesSnapshot } from '@/ai/aiPanel';
import { createEditSession, type EditSession } from '@/ai/editSession';
import type { AcpTransport, AgentSpec, AgentTerminalHost, McpEndpoint } from '@/host/types';

export interface AcpChatDeps {
  /** `Platform.createAcpTransport` — one per launched agent. */
  createTransport: () => AcpTransport;
  /** The selected agent against the opened root, or null when no folder is open. Read per prompt; may
   *  wait (e.g. for the boot's secret warm) before answering. */
  agentSpec: () => AgentSpec | null | Promise<AgentSpec | null>;
  /** `Platform.mcpEndpoint` — the running sidecar handed to the agent. */
  mcpEndpoint: () => Promise<McpEndpoint | null>;
  /** `Platform.readTextFile` — the host-gated read behind `fs/read_text_file`. */
  readFile: (path: string) => Promise<string>;
  /** `Platform.acpTerminal` — the broker behind `terminal/*`. Omitted, the agent is offered no terminal. */
  terminal?: AgentTerminalHost;
  /** Every `session/update` of the live session, in or out of a turn — commands and modes (#2229). */
  onSessionUpdate?: (update: SessionUpdate) => void;
  /** A session started (with the modes `session/new` declared, or null) or ended (null): whatever the
   *  previous session advertised no longer holds. */
  onSessionReset?: (modes: SessionModeState | null) => void;
  /** Each launch's last session id, so a relaunch can resume it. Omitted, every launch starts afresh. */
  sessions?: { load(launch: string): string | null; save(launch: string, sessionId: string | null): void };
  /** How long `initialize` + `session/new|load` may take, counted from the started process, before the
   *  launch fails. Default 120s: a first-run `npx --yes` downloads the agent package inside it. */
  handshakeTimeoutMs?: number;
}

/** The agent could not be started — spawn, consent, `initialize` or session open failed or timed out.
 *  The message is the panel's error text, the host's own reason kept verbatim. */
export class AgentStartError extends Error {
  constructor(reason: string) {
    super(`The agent could not start: ${reason}`);
    this.name = 'AgentStartError';
  }
}

export interface AcpTurnOptions {
  /** The send-time workspace snapshot the turn's staging session is seeded from. */
  snapshot: WorkspaceFilesSnapshot;
  /** Aborting sends `session/cancel` and answers open permission prompts `cancelled`. */
  signal: AbortSignal;
  /** Every `session/update` of the turn, in order. */
  onUpdate: (update: SessionUpdate) => void;
  /** Ask the user about a `session/request_permission` (the panel's PermissionPrompt). Omitted, or
   *  outside a turn, a request is answered `cancelled` — never allowed on the user's behalf. */
  requestPermission?: AcpClientOptions['requestPermission'];
  /** A resumed session's replayed transcript, oldest first — it REPLACES the locally kept one. Called
   *  before the prompt is sent, and only when the replay held at least one message. */
  onHistory?: (messages: ChatMessage[]) => void;
}

export interface AcpChat {
  /** Run one prompt turn and resolve with its staging session (empty when the agent wrote nothing). */
  prompt(text: string, turn: AcpTurnOptions): Promise<EditSession>;
  /** Switch the live session's mode; reported back through `onSessionUpdate` once the agent accepts.
   *  Refused when no session is live or the agent declared no modes. */
  setMode(modeId: string): Promise<void>;
  /** End the session and stop the agent; open permission prompts resolve `cancelled`. */
  close(): Promise<void>;
  /** {@link close}, and forget the saved session — the conversation was cleared, so never resume it. */
  clear(): Promise<void>;
}

export function createAcpChat(deps: AcpChatDeps): AcpChat {
  let live: { client: AcpClient; launch: string; dead: boolean } | null = null;
  let bridge: FsBridge | null = null;
  let ask: AcpClientOptions['requestPermission'] | null = null;
  /** The session key the last launch used — what `clear` must forget, whatever is selected now. */
  let lastKey: string | null = null;
  const turnBridge = (): FsBridge => {
    if (!bridge) throw new Error('no turn is in flight to stage this write into');
    return bridge;
  };

  async function close(): Promise<void> {
    const ending = live;
    live = null;
    if (ending) deps.onSessionReset?.(null);
    await ending?.client.close();
  }

  /** What a saved session id is keyed by: workspace root + agent. Never env values — they may be secrets. */
  const sessionKey = (spec: AgentSpec): string => JSON.stringify([spec.cwd, spec.command, spec.args ?? []]);

  async function connect(spec: AgentSpec, turn: AcpTurnOptions): Promise<AcpClient> {
    const { signal } = turn;
    const launch = JSON.stringify(spec);
    if (live && live.launch === launch && !live.dead) return live.client;
    await close();
    const t = deps.createTransport();
    const session = { client: null as unknown as AcpClient, launch, dead: false };
    // The handshake timer, armed only once `start` resolved: the host's consent dialog and the spawn
    // run inside `start`, and a user reading the dialog must not fail the launch.
    let stage = 'initialize';
    let timer: ReturnType<typeof setTimeout> | undefined;
    let settled = false;
    let arm = () => {};
    const ms = deps.handshakeTimeoutMs ?? 120_000;
    const timedOut = new Promise<never>((_, reject) => {
      arm = () => {
        if (!settled) timer = setTimeout(() => reject(new Error(`it did not answer ${stage} within ${ms / 1000}s`)), ms);
      };
    });
    // Watch the exit too, so the next prompt knows to relaunch rather than talk to a dead agent.
    const watched: AcpTransport = {
      start: async (s) => {
        await t.start(s);
        arm();
      },
      send: (m) => t.send(m),
      onMessage: (cb) => t.onMessage(cb),
      onExit: (cb) =>
        t.onExit((code) => {
          session.dead = true;
          if (live === session) deps.onSessionReset?.(null);
          cb(code);
        }),
      stop: () => t.stop(),
    };
    session.client = createAcpClient(watched, {
      requestPermission: (request, signal) => (ask ? ask(request, signal) : Promise.resolve(null)),
      fs: { read: (p) => turnBridge().read(p), write: (p) => turnBridge().write(p) },
      // One bridge per agent: the client releases its terminals whenever the session ends.
      terminal: deps.terminal ? createTerminalBridge(deps.terminal) : undefined,
      onSessionUpdate: (u) => deps.onSessionUpdate?.(u),
      onSessionStart: (modes) => deps.onSessionReset?.(modes),
    });
    // Stop must work while the agent is still starting (a cold `npx` install, an agent waiting on a
    // login, a command that never speaks ACP): the handshake races the turn's abort.
    const stopped = new Promise<never>((_, reject) => {
      const stop = () => reject(new Error('stopped before the agent was ready'));
      if (signal.aborted) stop();
      else signal.addEventListener('abort', stop, { once: true });
    });
    const key = sessionKey(spec);
    lastKey = key;
    const handshake = async () => {
      const client = session.client;
      await client.initialize(spec);
      const mcpServers = await koineMcpServers(deps.mcpEndpoint, client.capabilities);
      const saved = client.capabilities?.loadSession ? deps.sessions?.load(key) : null;
      if (saved) {
        stage = 'session/load';
        try {
          const history = replayedMessages(await client.loadSession({ sessionId: saved, cwd: spec.cwd, mcpServers }));
          if (history.length) turn.onHistory?.(history);
          return;
        } catch {
          // The agent no longer knows the session (or refused it): start a new one below.
        }
      }
      stage = 'session/new';
      const sessionId = await client.newSession({ cwd: spec.cwd, mcpServers });
      deps.sessions?.save(key, sessionId);
    };
    try {
      await Promise.race([handshake(), stopped, timedOut]);
    } catch (e) {
      // A refused consent, a missing command or a failed handshake leaves no half-open agent behind.
      await session.client.close().catch(() => {});
      deps.onSessionReset?.(null);
      if (signal.aborted) throw e;
      throw new AgentStartError(e instanceof Error ? e.message : String(e));
    } finally {
      settled = true;
      clearTimeout(timer);
    }
    live = session;
    return session.client;
  }

  return {
    async prompt(text, turn) {
      const spec = await deps.agentSpec();
      if (!spec) throw new Error('Open a folder to start an agent session — the agent runs in it.');
      const client = await connect(spec, turn);
      const { snapshot } = turn;
      const session = createEditSession(snapshot.files, snapshot.displayPath);
      // The agent's root plus every root an open buffer lives under: what the fs bridge may address.
      const roots = [...new Set([spec.cwd, ...Object.values(snapshot.rootOf ?? {})])];
      bridge = createFsBridge({ roots, snapshot, session, readFile: deps.readFile });
      ask = turn.requestPermission ?? null;
      try {
        await client.prompt(text, { signal: turn.signal, onUpdate: turn.onUpdate });
        return session;
      } finally {
        bridge = null;
        ask = null;
      }
    },
    async setMode(modeId) {
      if (!live || live.dead) throw new Error('no agent session is live');
      await live.client.setMode(modeId);
      deps.onSessionUpdate?.({ sessionUpdate: 'current_mode_update', currentModeId: modeId });
    },
    close,
    async clear() {
      // The session that held the cleared conversation first (synchronously, before a quick next send
      // can relaunch), then the current selection's — it would replay into the emptied transcript too.
      if (lastKey) deps.sessions?.save(lastKey, null);
      const closing = close();
      const spec = await deps.agentSpec();
      if (spec) deps.sessions?.save(sessionKey(spec), null);
      await closing;
    },
  };
}
