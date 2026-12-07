// The assistant panel's ACP session driver (#2123, ADR 0022 + ADR 0027).
//
// Owns ONE agent session for the panel: the agent is launched lazily on the first prompt (the host's
// consent dialog runs inside `acp_start`), opened with Koine's own MCP server (`koineMcpServers`),
// and reused turn after turn. It is relaunched only when it has to be — the selected agent or the
// opened root changed (a different launch spec), or the agent died — and never behind the user's
// back mid-turn: a dead agent fails the turn in flight (the client errors every pending request) and
// the NEXT prompt starts a fresh one.
//
// Each turn gets its own staging session: the agent's `fs/write_text_file` calls land there through
// `createFsBridge` and come back to the panel, which stages them into the change-set review. A write
// arriving between turns is refused — there is no review for it to land in.
import type { SessionModeState, SessionUpdate } from '@agentclientprotocol/sdk';
import { createAcpClient, type AcpClient, type AcpClientOptions } from '@/acp/client';
import { createFsBridge, type FsBridge } from '@/acp/fsBridge';
import { koineMcpServers } from '@/acp/mcpHandoff';
import { createTerminalBridge } from '@/acp/terminalBridge';
import type { WorkspaceFilesSnapshot } from '@/ai/aiPanel';
import { createEditSession, type EditSession } from '@/ai/editSession';
import type { AcpTransport, AgentSpec, AgentTerminalHost, McpEndpoint } from '@/host/types';

export interface AcpChatDeps {
  /** `Platform.createAcpTransport` — one per launched agent. */
  createTransport: () => AcpTransport;
  /** The selected agent against the opened root, or null when no folder is open. Read per prompt. */
  agentSpec: () => AgentSpec | null;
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
}

export interface AcpChat {
  /** Run one prompt turn and resolve with its staging session (empty when the agent wrote nothing). */
  prompt(text: string, turn: AcpTurnOptions): Promise<EditSession>;
  /** Switch the live session's mode; reported back through `onSessionUpdate` once the agent accepts.
   *  Refused when no session is live or the agent declared no modes. */
  setMode(modeId: string): Promise<void>;
  /** End the session and stop the agent; open permission prompts resolve `cancelled`. */
  close(): Promise<void>;
}

export function createAcpChat(deps: AcpChatDeps): AcpChat {
  let live: { client: AcpClient; launch: string; dead: boolean } | null = null;
  let bridge: FsBridge | null = null;
  let ask: AcpClientOptions['requestPermission'] | null = null;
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

  async function connect(spec: AgentSpec, signal: AbortSignal): Promise<AcpClient> {
    const launch = JSON.stringify(spec);
    if (live && live.launch === launch && !live.dead) return live.client;
    await close();
    const t = deps.createTransport();
    const session = { client: null as unknown as AcpClient, launch, dead: false };
    // Watch the exit too, so the next prompt knows to relaunch rather than talk to a dead agent.
    const watched: AcpTransport = {
      start: (s) => t.start(s),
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
    try {
      await Promise.race([
        (async () => {
          await session.client.initialize(spec);
          const mcpServers = await koineMcpServers(deps.mcpEndpoint, session.client.capabilities);
          await session.client.newSession({ cwd: spec.cwd, mcpServers });
        })(),
        stopped,
      ]);
    } catch (e) {
      // A refused consent, a missing command or a failed handshake leaves no half-open agent behind.
      await session.client.close().catch(() => {});
      deps.onSessionReset?.(null);
      throw e;
    }
    live = session;
    return session.client;
  }

  return {
    async prompt(text, turn) {
      const spec = deps.agentSpec();
      if (!spec) throw new Error('Open a folder to start an agent session — the agent runs in it.');
      const client = await connect(spec, turn.signal);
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
  };
}
