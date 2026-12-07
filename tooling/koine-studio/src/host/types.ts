// Platform abstraction — everything Koine Studio needs from its host.
//
// The studio's UI (ide.ts / editor.ts / about.ts) and its LSP client (lsp.ts) talk ONLY to
// these interfaces; they never import Tauri or the WASM runtime directly. Two backends
// implement them:
//   • TauriPlatform  (src/host/tauri.ts)   — the desktop shell: brokers a real `koine lsp`
//                                             child over Tauri IPC and uses the native FS.
//   • BrowserPlatform (src/host/browser/)  — a plain browser tab: runs the compiler in process
//                                             via the Koine.Wasm module and uses the File System
//                                             Access API for files.
//
// Folders and saved files are addressed by opaque string TOKENS: an absolute path on the
// desktop, a registry id on the browser. The UI persists tokens (e.g. recent folders) and passes
// them back to the platform — it never interprets them.

import type { EditSession } from '@/ai/editSession';
import type { ChangeEntry } from '@/host/gitHistory';

/** A `.koi` file discovered under an opened folder. `path` is an opaque read/write token. */
export interface KoiFile {
  path: string; // opaque file token (absolute path on desktop; synthetic on browser)
  name: string; // file name (last path component)
  relPath: string; // path relative to the opened folder, forward-slashed
}

/**
 * One node in the workspace explorer tree under an opened folder — folders are included, not
 * just `.koi` files (so the IDE can render the real directory hierarchy and create into it).
 * `token` is the same opaque read/write token scheme as {@link KoiFile.path}.
 */
export interface FsEntry {
  token: string; // opaque file/folder token (absolute path on desktop; `<folderToken>/<relPath>` on browser)
  name: string; // last path segment
  relPath: string; // path relative to the opened folder, forward-slashed
  kind: 'file' | 'dir';
  children?: FsEntry[]; // populated for directories (full eager tree; folders-first then alpha)
}

/** One open document, as the WASM/LSP layer wants it. */
export interface SourceDoc {
  uri: string;
  text: string;
}

/**
 * The local MCP server endpoint a desktop host serves: the loopback URL an MCP client connects to, plus
 * whether the host had to fall back to an OS-assigned port because the configured `mcpPort` was busy. The
 * requested port is the persisted `mcpPort` setting (the UI reads it back for the fallback warning), so it
 * is deliberately NOT carried here — only the observable outcome (`url` + `fallback`).
 */
export interface McpEndpoint {
  /** The `http://127.0.0.1:PORT/mcp` URL an MCP client connects to. */
  url: string;
  /** True when the configured port was busy and the server fell back to an OS-assigned one. */
  fallback: boolean;
}

/**
 * Transport for the JSON-RPC language server. {@link import('@/lsp/lsp').KoineLsp} frames the
 * messages; the transport just moves the bytes and surfaces server→client messages. On the
 * desktop this brokers stdio to the `koine lsp` child; in the browser it drives an in-process
 * WASM-backed language server.
 */
export interface LspTransport {
  /** Bring the server up. Resolves once it is ready to receive `send`. */
  start: () => Promise<void>;
  /** Send one framed JSON-RPC message (already serialized) to the server. */
  send(message: string): Promise<void>;
  /** Register the handler for every server→client message (JSON string). Call before `start`. */
  onMessage(cb: (json: string) => void): void;
  /** Register the handler for an unexpected server exit (code). */
  onExit(cb: (code: number) => void): void;
  /** Register the handler for a server restart (the client re-handshakes + re-opens docs). */
  onRestart(cb: () => void): void;
  /** Tear the server down. */
  stop: () => Promise<void>;
}

/**
 * How a host is told to launch an ACP coding agent (#1970, ADR 0022). Mirrors the Rust `AgentSpec`
 * verbatim — `env` is an ordered `name`/`value` list rather than a map because that is the shape ACP
 * itself uses for both agent env and MCP server config, and a map would not round-trip duplicates.
 */
export interface AgentSpec {
  /** The executable to run (`npx`, `goose`, an absolute path…). */
  command: string;
  args?: string[];
  env?: { name: string; value: string }[];
  /**
   * Working directory for the agent: an opened workspace root. Required — the host refuses a launch
   * without one, and refuses a root it has not verified as opened (ADR 0027 rule 3).
   */
  cwd: string;
  /** The entry's display name. The host's consent dialog shows it as the caller's claim, nothing more. */
  label?: string;
  /** Where the entry came from (`built-in`, `user`, a registry URL). Display only, never trusted. */
  source?: string;
}

/** One launch the user approved with "Always allow" (ADR 0027). Display fields only — the host never
 *  stores an env value with it. `label` is the caller's own words, not verified. */
export interface ApprovedAgent {
  /** The keyed launch fingerprint: the approval's id. */
  fingerprint: string;
  label: string;
  /** The absolute executable the host resolved. */
  program: string;
  /** The workspace root the approval covers. */
  root: string;
}

/**
 * Transport for an ACP coding agent. The desktop host spawns the agent as a child and brokers
 * newline-delimited JSON-RPC over Tauri IPC (`acp_start`/`acp_send`/`acp_stop` +
 * `acp://message`/`acp://exit`); a browser tab cannot spawn a child, so it offers no transport at all
 * (see {@link Platform.createAcpTransport}).
 *
 * There is no `onRestart` counterpart to {@link LspTransport}'s, and that asymmetry is the point: an
 * agent owns conversation state and an authenticated session, so the host never relaunches one behind
 * the client's back — a dead agent surfaces through `onExit` and the UI decides what to do.
 */
export interface AcpTransport {
  /** Spawn the agent described by `spec`. Resolves once it is ready to receive `send`. */
  start: (spec: AgentSpec) => Promise<void>;
  /** Send one serialized JSON-RPC message to the agent. */
  send(message: string): Promise<void>;
  /** Register the handler for every agent→client message (JSON string). Call before `start`. */
  onMessage(cb: (json: string) => void): void;
  /** Register the handler for the agent exiting (its exit code). Call before `start`. */
  onExit(cb: (code: number) => void): void;
  /** Kill the agent and detach listeners. */
  stop: () => Promise<void>;
}

/** An agent's `terminal/create`, as the host receives it (ACP's own field names). The host resolves
 *  `command` itself — no shell, never from the workspace — and refuses a `cwd` outside an opened root. */
export interface AgentTerminalRequest {
  command: string;
  args?: string[];
  env?: { name: string; value: string }[];
  /** Absolute, or relative to the running agent's root; omitted, the agent's root. */
  cwd?: string | null;
  /** Keep at most this many bytes of output, dropping from the start. */
  outputByteLimit?: number | null;
}

/** How an agent terminal's command ended: an exit code, or the signal that killed it. */
export interface AgentTerminalExit {
  exitCode?: number | null;
  signal?: string | null;
}

/** An agent terminal's output so far (ACP `terminal/output`). */
export interface AgentTerminalOutput {
  output: string;
  truncated: boolean;
  /** Present once the command has exited. */
  exitStatus?: AgentTerminalExit | null;
}

/**
 * The host's broker for an ACP agent's `terminal/*` requests (#2229, ADR 0027 rule 4). Not the PTY
 * ({@link TerminalTransport}): the host runs the agent's command with no shell, through the same
 * launch checks as the agent itself, and owns every terminal by id — stopping or losing the agent
 * kills and releases them all.
 */
export interface AgentTerminalHost {
  /** Spawn the command; resolves with the terminal id. */
  create(request: AgentTerminalRequest): Promise<string>;
  output(terminalId: string): Promise<AgentTerminalOutput>;
  /** Resolves once the command exits. */
  waitForExit(terminalId: string): Promise<AgentTerminalExit>;
  /** Kill the command; the terminal stays readable until released. */
  kill(terminalId: string): Promise<void>;
  /** Kill the command if still running and forget the terminal. */
  release(terminalId: string): Promise<void>;
}

/**
 * Transport for the integrated terminal's pseudo-terminal (PTY). The desktop host brokers a real
 * shell over Tauri IPC (`pty_start`/`pty_write`/`pty_resize`/`pty_stop` + `pty://data`/`pty://exit`
 * events); the browser has no host shell, so it offers no transport at all (see
 * {@link Platform.createTerminal}). The panel (src/shell/terminal) drives this: it attaches the
 * `onData`/`onExit` handlers, then `start`s; feeds keystrokes via `write`; reflows on `resize`;
 * `pause`s/`resume`s the reader for flow control when the renderer backs up; and `stop`s on teardown.
 */
export interface TerminalTransport {
  /** Spawn the shell, rooted at `cwd` when given (null lets the host pick the default). `shellArgs`
   *  overrides the shell's arguments (the Studio `terminal.shellArgs` setting, #467); an omitted, null,
   *  or empty value keeps the host's built-in default (a `-l` login shell). The host decides the rest
   *  (#2082): the shell is always the user's login shell, `cwd` must be an opened workspace folder,
   *  and only login/interactive flags are accepted — anything else rejects the start. */
  start: (cwd: string | null, shellArgs?: string[] | null) => Promise<void>;
  /** Feed keystrokes / pasted text to the shell. */
  write: (data: string) => Promise<void>;
  /** Tell the shell the viewport changed so it (and full-screen TUIs) re-flow. */
  resize: (cols: number, rows: number) => Promise<void>;
  /** Backpressure (#441): stop the host draining the PTY so the kernel buffer fills and the shell
   *  blocks on write — called when xterm's unparsed backlog crosses the high-water mark. */
  pause: () => Promise<void>;
  /** Backpressure (#441): resume draining the PTY once the renderer has caught up (the backlog drains
   *  below the low-water mark). Safe to call when not paused. */
  resume: () => Promise<void>;
  /** Register the handler for a chunk of shell output. Call before `start`. */
  onData(cb: (data: string) => void): void;
  /** Register the handler for the shell exiting (its exit code). Call before `start`. */
  onExit(cb: (code: number) => void): void;
  /** Kill the shell and detach listeners. */
  stop: () => Promise<void>;
}

/**
 * One participant in a real-time collaboration session (issue #481, Phase 2 of #259): a stable id, the
 * name shown on their remote caret, and the colour their cursor/selection is painted in. Host-provided —
 * Phase 2 deliberately needs no account system.
 */
export interface CollabParticipant {
  /** Stable within a session; the key presence and peer-join/leave events are addressed by. */
  readonly id: string;
  /** Shown on the remote caret's name label. */
  readonly displayName: string;
  /** CSS colour for this participant's caret and selection decorations (one colour per participant). */
  readonly color: string;
}

/** A half-open document range `[from, to)` in editor offsets — one piece of a remote selection. */
export interface CollabRange {
  readonly from: number;
  readonly to: number;
}

/**
 * One participant's EPHEMERAL cursor/selection state, re-broadcast on every local selection change.
 * Presence carries **no document authority**: it is painted as decorations and dropped on leave or
 * timeout, and losing a frame costs nothing because the next one supersedes it. Identity is carried
 * inline (rather than looked up in a peer table) so a renderer can paint a frame it receives before the
 * corresponding `onPeerJoin`.
 */
export interface CollabPresence {
  readonly participantId: string;
  readonly displayName: string;
  readonly color: string;
  /** Document offset of the participant's caret. */
  readonly cursor: number;
  /** Their selected ranges; empty for a bare caret. */
  readonly selection: readonly CollabRange[];
}

/** What {@link CollabTransport.start} is asked to do: open a new session, or attach to one by token. */
export interface CollabSessionRequest {
  /** `create` opens a session (this participant becomes the document authority); `join` attaches to one. */
  readonly mode: 'create' | 'join';
  /** Required for `join`, ignored for `create`. A SECRET — it grants edit access; never log it. */
  readonly token?: string;
  /** How this participant introduces itself to its peers. */
  readonly identity: CollabParticipant;
}

/** The session {@link CollabTransport.start} resolves once the participant is connected. */
export interface CollabSessionInfo {
  /** Opaque session identifier, for diagnostics. */
  readonly sessionId: string;
  /** The join token to hand a second participant. A SECRET — short-lived, never logged. */
  readonly token: string;
  /** True for the session CREATOR only: the document authority that owns the canonical `.koi` save. */
  readonly authority: boolean;
  /** The identity this participant was admitted under. */
  readonly self: CollabParticipant;
}

/**
 * Transport for one real-time collaboration session (issue #481). Shaped like {@link LspTransport} /
 * {@link TerminalTransport}: the host brokers the connection and this interface just moves bytes and
 * surfaces peer events. It moves **opaque** CRDT-update payloads and presence frames — it does not
 * understand `.koi`, and collaboration state never reaches the semantic model or the emitters.
 *
 * A browser tab can neither listen as a server nor open a TCP socket, so a broker-capable host supplies
 * this: the Tauri desktop shell, or — in a browser — a configured WebSocket relay (`koine collab-relay`,
 * #1810); see {@link Platform.canCollaborate}.
 * Register the `on*` handlers BEFORE `start`, exactly like the terminal and LSP transports.
 */
export interface CollabTransport {
  /** Create or join the session, resolving once connected. Rejects on an unknown/expired join token.
   *  Leaves any session this transport is already in first, so a reconnect can simply `start` again. */
  start: (request: CollabSessionRequest) => Promise<CollabSessionInfo>;
  /** Broadcast an opaque CRDT update to the other participants (never echoed back to the sender). */
  send(update: Uint8Array): Promise<void>;
  /** Broadcast this participant's cursor/selection on the presence channel (also never echoed back). */
  sendPresence(presence: CollabPresence): Promise<void>;
  /** Register the handler for an inbound CRDT update from a peer. Call before `start`. */
  onUpdate(cb: (update: Uint8Array) => void): void;
  /** Register the handler for an inbound presence frame from a peer. Call before `start`. */
  onPresence(cb: (presence: CollabPresence) => void): void;
  /** Register the peer-joined handler. On `join`, it also replays the peers already in the session. */
  onPeerJoin(cb: (peer: CollabParticipant) => void): void;
  /** Register the peer-left handler (their presence must be dropped). */
  onPeerLeave(cb: (participantId: string) => void): void;
  /**
   * Broadcast a "replica restarted" frame (#1806): the document authority compacted the CRDT replica and
   * every other participant must adopt the snapshot it carries. Travels on its OWN channel, never the
   * update channel, so a restart can never be mistaken for an ordinary update (or vice versa); the broker
   * fans it out to every participant except the sender (and drops it unless the sender is the document
   * authority) and, exactly like updates, treats it as OPAQUE
   * bytes. Optional: a transport that omits it simply never compacts (the desktop sidecar carries it as
   * `collab_send_restart` / `collab://restart` since #2030). The Rust broker must match `collab.test.ts`'s reference behaviour.
   */
  sendRestart?(frame: Uint8Array): Promise<void>;
  /** Register the handler for an inbound restart frame. Call before `start`. Optional with `sendRestart`. */
  onRestart?(cb: (frame: Uint8Array) => void): void;
  /** Leave the session: peers are notified and nothing further is delivered. The `on*` handlers stay
   *  registered so a reconnect can `start` again without re-attaching them. Idempotent; a send after
   *  leaving is inert, never a throw. */
  stop: () => Promise<void>;
}

/**
 * One path reported by `git status`, modeled per (file, area): a file changed in BOTH the index and
 * the working tree appears TWICE — once with `staged: true` (its staged change) and once with
 * `staged: false` (its unstaged change). The Source Control panel (issue #272) can therefore group
 * entries into "Staged Changes" / "Changes" by the flag alone, with no further parsing.
 */
export interface GitFile {
  /** Path relative to the workspace folder, forward-slashed (same scheme as {@link KoiFile.relPath}). */
  relPath: string;
  /** True when the entry sits in the index (the staged area); false for a worktree/untracked change. */
  staged: boolean;
  /** The kind of change git reports for this (file, area). `untracked` only ever appears unstaged. */
  status: 'modified' | 'added' | 'deleted' | 'renamed' | 'copied' | 'untracked' | 'conflicted';
}

/**
 * Upstream-tracking state for the current branch: the tracked ref plus how far local has diverged.
 * Present only when the branch tracks an upstream; null/absent for a detached HEAD, a fresh local
 * branch with no upstream, or a repo with no remote.
 */
export interface GitUpstream {
  /** The upstream ref name, e.g. `origin/main` (git's `# branch.upstream` value). */
  ref: string;
  /** Commits the local branch is AHEAD of its upstream (unpushed). */
  ahead: number;
  /** Commits the local branch is BEHIND its upstream (unpulled). */
  behind: number;
}

/** A snapshot of `git status` for a workspace folder: the current branch plus its changed paths. */
export interface GitStatus {
  /** The current branch name, or a detached-HEAD marker (e.g. `(detached)` or a short SHA). */
  branch: string;
  /** Every changed path — staged entries, unstaged entries, and untracked files (see {@link GitFile}). */
  files: GitFile[];
  /** Upstream-tracking counts for {@link branch}, or null/absent when the branch has no upstream.
   *  Optional so existing gitStatus producers and panel test fakes stay valid (mirrors how the panel's
   *  `dirtyCount`/`onSaveAll` props were added additively). */
  upstream?: GitUpstream | null;
}

/** Per-(file, area) line churn from `git diff --numstat`, keyed like {@link GitFile} by (relPath, staged).
 *  `added`/`removed` are null for a binary file (git prints `-`), so the row shows the neutral placeholder. */
export interface GitNumstatEntry {
  relPath: string;
  staged: boolean; // true = staged area (index vs HEAD); false = worktree (working tree vs index)
  added: number | null;
  removed: number | null;
}

/**
 * One commit in `git log` — the SAME field shape as {@link ChangeEntry} from `gitHistory.ts`, so the
 * commit-history UI can render either source uniformly. {@link Platform.gitLog} returns these newest
 * first.
 */
export interface GitLogEntry {
  /** The full commit SHA. */
  sha: string;
  /** The author name. */
  author: string;
  /** The author date as a strict ISO-8601 string; the renderer formats it for display. */
  date: string;
  /** The commit subject line. */
  message: string;
}

/** The host environment the studio runs in, and its capabilities. */
export interface Platform {
  /**
   * Capability convention: a `readonly` flag (`canX`/`usesX`) is the single source of truth for a
   * host capability. An optional method (`x?()`) MAY accompany a flag and exists iff the flag is true.
   * An always-present method must DEGRADE (null/empty/no-op or async reject) — never a sync throw.
   * NEVER branch the UI on {@link kind}; ask a capability.
   */
  readonly kind: 'tauri' | 'browser'; // diagnostics/telemetry only — see convention above

  /** Whether this host can serve a local `koine mcp --http` sidecar (desktop yes; a browser tab cannot listen). */
  readonly canHostMcp: boolean;
  /** Whether the compatibility check runs in-process and must be handed the baseline `.koi` sources (browser yes; the desktop server reads the path). */
  readonly compatNeedsInProcessSources: boolean;
  /** Whether this host receives app updates via a service worker (browser yes; the Tauri shell serves natively and needs none). */
  readonly usesServiceWorker: boolean;

  /** Whether opening a folder of models is available (native dialog / File System Access API). */
  readonly canOpenFolders: boolean;

  /** Create the LSP transport for this host (one per KoineLsp instance). */
  createLspTransport(): LspTransport;

  /**
   * Whether this host can run a real shell in an integrated terminal. True on the Tauri desktop
   * (it brokers a PTY); false in the browser, where the terminal panel shows a graceful
   * "desktop only" placeholder instead. Gates {@link createTerminal} — true iff that factory exists.
   */
  readonly canRunShell: boolean;

  /**
   * Create a terminal transport (one per terminal session) for hosts that {@link canRunShell}. The
   * browser host omits it entirely, so callers must guard on `canRunShell` (or the optional chain)
   * before invoking it.
   */
  createTerminal?: () => TerminalTransport;

  /**
   * Whether this host can run an ACP coding agent (#1970, ADR 0022). True on the Tauri desktop, which
   * spawns the agent as a child process; **false in a browser tab**, and not for want of effort —
   * stdio is ACP's only stable transport (streamable HTTP is a draft proposal, and there is no
   * WebSocket transport), and a tab cannot spawn a child. That is why ADR 0022 scopes agent hosting to
   * the desktop and drops the assistant from the web build outright, rather than degrading it. Gates
   * {@link createAcpTransport} — true iff that factory exists, exactly as {@link canRunShell} gates
   * {@link createTerminal}. Never branch on {@link kind}.
   */
  readonly canHostAgents: boolean;

  /**
   * Create an ACP transport for hosts that {@link canHostAgents}. Hosts that cannot spawn a child omit
   * it entirely, so callers must guard on the flag (or the optional chain) first.
   *
   * **At most one transport may be started at a time**, per process — not one per session. The desktop
   * broker owns a single agent child and its `acp://` events are app-global, so two started transports
   * would each receive every message from the one agent and interleave two JSON-RPC id spaces into its
   * stdin. `acp_start` refuses a second agent, which turns that into an error rather than silent
   * cross-talk; a caller that wants a different agent must `stop()` first.
   */
  createAcpTransport?: () => AcpTransport;

  /**
   * The agent launches the user approved with "Always allow" in the host's consent dialog (ADR 0027),
   * for the Settings list. Read-only: no Platform method, and no IPC command, can add an approval —
   * only the host dialog writes one. Present iff {@link canHostAgents}.
   */
  listApprovedAgents?: () => Promise<ApprovedAgent[]>;

  /** Revoke one approval by fingerprint, so that launch prompts again. Delete-only. Present iff
   *  {@link canHostAgents}. */
  revokeApprovedAgent?: (fingerprint: string) => Promise<void>;

  /** The broker behind an agent's `terminal/*` requests (#2229). Present iff {@link canHostAgents}. */
  acpTerminal?: AgentTerminalHost;

  /**
   * Whether this host can broker a real-time co-editing session (issue #481) — true iff it can relay
   * CRDT updates and presence between participants, which means the Tauri desktop shell's session
   * broker or a user-configured relay. In a browser tab it is true only while `collab.relayUrl` names a
   * WebSocket relay (#1810) — a tab can neither listen as a server nor open the desktop's TCP socket —
   * and otherwise the collaboration affordance renders a graceful "configure a relay / desktop" placeholder. Gates {@link createCollabTransport} — true iff that factory
   * exists — exactly as {@link canRunShell} gates {@link createTerminal}. Never branch on {@link kind}.
   */
  readonly canCollaborate: boolean;

  /**
   * Create a collaboration transport (one per session) for hosts that {@link canCollaborate}. Hosts that
   * can't broker omit it entirely, so callers must guard on the flag (or the optional chain) first.
   */
  createCollabTransport?: () => CollabTransport;

  /**
   * Whether the scenario runner may offer EXECUTED mode (#236) — running the model's own emitted code
   * instead of interpreting it. True on the Tauri desktop, whose backend spawns the sandboxed
   * `koine scenario-exec` child (ADR 0011); false in the browser, where a tab has no process to spawn
   * and the request degrades to an interpreted answer. It gates the panel's opt-in toggle, so the
   * affordance is simply absent where it could never do what it says — the panel asks this flag rather
   * than the platform {@link kind}. Nothing else is gated: `koine/runScenario` itself stays available
   * on both hosts, and the answer's `mode` always states which engine ran.
   */
  readonly supportsScenarioExecution: boolean;

  /** The application version, for the About dialog. */
  appVersion(): Promise<string>;

  /**
   * The local MCP server endpoint to hand to an external MCP client such as LM Studio — the loopback URL
   * plus whether the host fell back to an OS-assigned port (see {@link McpEndpoint}) — or null when the
   * host can't serve one. The desktop shell lazily launches a `koine mcp --http` sidecar on the configured
   * `mcpPort` (falling back to an OS-assigned port if it is busy) and returns what it bound; a browser tab
   * cannot listen as a server, so it returns null and the UI hides the affordance.
   */
  mcpEndpoint: () => Promise<McpEndpoint | null>;

  /**
   * Stop the local MCP sidecar if one is running and forget its endpoint, so the next
   * {@link mcpEndpoint} re-launches a fresh server. On the desktop this kills the `koine mcp --http`
   * child; in the browser, where nothing is hosted, it is a no-op. Idempotent.
   */
  mcpStop: () => Promise<void>;

  /**
   * Execute a Koine compiler tool (`koine_validate` / `koine_compile` / `koine_format`) by name with a
   * JSON args string, resolving its result as text for the Assistant's agentic tool loop (src/ai.ts).
   * The browser host runs it in-process via Koine.Wasm; the desktop host proxies it to the
   * `koine mcp --http` sidecar. Both hosts implement it; a host that couldn't would omit it and the
   * Assistant would stay plain chat. Resolves an error string (never throws) on bad input so the model
   * can recover.
   */
  runCompilerTool?(name: string, argsJson: string): Promise<string>;

  /**
   * Run a host-local edit tool (koine_list_files/koine_read_file/koine_write_file) against the per-turn
   * staging `session`. list/read are pure session reads; write STAGES a body (NO disk write) and is
   * stage-only — the whole-staged-workspace validation now runs once per turn via
   * {@link validateStagedWorkspace}, not after every write (issue #474). Returns the model-facing text;
   * never throws.
   */
  runEditTool?(name: string, argsJson: string, session: EditSession): Promise<string>;

  /**
   * Validate the WHOLE staged workspace once, at the end of an agentic turn (browser: in-process WASM
   * `DiagnoseWorkspace`; desktop: the MCP `koine_validate` sidecar — both over the staged set). The
   * Assistant calls this a single time per turn instead of after every staged write (issue #474), so a
   * multi-file refactor pays one whole-model compile (O(N)) rather than one per write (≈O(M×N)).
   * Returns the model-facing `ok:` diagnostics string; never throws. Paired with {@link runEditTool}.
   */
  validateStagedWorkspace?(session: EditSession): Promise<string>;

  /**
   * The llama.cpp GBNF grammar for constrained `.koi` decoding (issue #257), used to constrain a
   * grammar-capable local model so the assistant's generated model can only parse. Browser-host ONLY:
   * the in-process Koine.Wasm module exposes `GbnfGrammar()`, so the web host implements this; the
   * desktop host routes interop differently and omits it, in which case the Assistant falls back to
   * validate-and-repair. Optional so a host that can't derive the grammar simply leaves it off.
   */
  gbnfGrammar?(): Promise<string>;

  /**
   * Open an absolute http(s) URL in the user's default browser. In the browser host this is a new
   * tab; on the desktop it hands off to the OS via the opener plugin (a normal `<a>` navigation
   * would otherwise try to load the page inside the Tauri webview). Used by the About dialog's
   * project links.
   */
  openExternal(url: string): void;

  /**
   * Whether the host can reveal a file in the OS file manager (Finder / Explorer). The desktop reports
   * true (it shells out to the opener plugin); the browser reports false — there is no OS file manager
   * from a tab. Callers MUST check this before {@link revealPath} and degrade gracefully when it's false,
   * exactly like {@link canRunShell} / {@link canUseGit} — never branch on the platform kind.
   */
  readonly canRevealInFileManager: boolean;

  /**
   * Reveal the file at an absolute path in the OS file manager, selecting it in its containing folder
   * (Finder / Explorer). Desktop only; the browser host is a graceful no-op (it resolves without doing
   * anything). Callers must check {@link canRevealInFileManager} first.
   */
  revealPath: (path: string) => Promise<void>;

  /** Prompt for a folder. Resolves to its opaque token, or null when cancelled/unsupported. */
  pickFolder(title: string): Promise<string | null>;
  /** Desktop only (#2058): hand the host the existing Recents ONCE, on the first launch after its
   *  opened-roots registry shipped, so folders opened before the upgrade keep opening. */
  adoptRecentFolders?(paths: string[]): Promise<void>;

  /**
   * Whether the host can save the current workspace as a real, reopenable on-disk project. True in
   * the browser when the File System Access API is present; false on the Tauri desktop for now.
   */
  readonly canSaveProjects: boolean;

  /**
   * Whether an opened workspace PERSISTS across reloads. True with real storage (OPFS in the browser,
   * the desktop filesystem on Tauri); false on the browser's in-memory fallback used when OPFS is
   * unavailable (Safari / Firefox Private) — there the editor still works, but work is session-only,
   * so the shell warns the user.
   */
  readonly persistsWorkspace: boolean;

  /**
   * Write the given files as a named project under the host's workspace root (picked once and
   * remembered), registering the new folder so it reopens like any opened folder. Returns the new
   * folder token, null when the user dismisses the root picker, and throws `already exists` on a
   * name collision. Browser-only today; the desktop stub returns null.
   */
  saveProjectToRoot(name: string, files: { relPath: string; contents: string }[]): Promise<string | null>;

  /** The remembered workspace root's display name (for Settings), or null before one is picked. */
  workspaceRootName: () => Promise<string | null>;

  /** Re-pick the workspace root (Settings → Change…); returns its name, or null if dismissed/unsupported. */
  pickWorkspaceRoot: () => Promise<string | null>;

  /**
   * Materialize a set of in-memory files into a real, openable workspace folder and return its
   * token (then opened via the normal folder-mode path, so the explorer + file mutations all
   * work). Used by the multi-file starter examples. `name` is a stable per-example slug; `files`
   * carry forward-slashed relPaths.
   *
   * `persist` (default false) controls the lifecycle: when true the workspace is addressed by a
   * stable token, seeded only on first creation, and remembered across reloads — so a user's edits
   * to an opened example survive (the examples pass true). When false it is recreated fresh on every
   * call under a session-only token, so each call reflects exactly its own files (shared-link imports
   * pass false / omit it).
   */
  materializeWorkspace(
    name: string,
    files: { relPath: string; contents: string }[],
    persist?: boolean,
  ): Promise<string | null>;

  /**
   * Open (or first-time create + seed) the host's persistent default workspace — the single-model
   * workspace Studio boots into when no folder/share is opened. Seeds one `model.koi` with `seed`
   * only on first creation; never clobbers existing files. Returns its token (opened via the normal
   * folder-mode path), or null when the host can't back one (e.g. no OPFS in the browser).
   */
  defaultWorkspace(seed: string): Promise<string | null>;

  /**
   * Whether the cold-boot ladder may SILENTLY re-open `token` (the persisted last workspace) with no
   * user gesture. True only for host-internal, materialized workspaces that re-acquire without a
   * permission prompt: in the browser the OPFS-backed example dirs (token `example-*`); on the desktop
   * the materialized template dirs under `<appData>/workspaces/*`. A browser *picked* folder needs a
   * `requestPermission` re-grant boot can't supply, so it stays a manual Recents click; the default
   * workspace is excluded (it has its own re-open flow, {@link defaultWorkspace}). This is a host
   * capability rather than a token-shape guess so the boot path never branches on {@link kind}: the
   * browser uses `example-*` slugs, the desktop uses absolute `<appData>` paths, and only the host
   * knows which of its own tokens are safe to restore. Never throws.
   */
  isAutoRestorableToken: (token: string) => Promise<boolean>;

  /** A human-readable display name for a folder token (the last path segment). */
  folderName(token: string): string;

  /** Every `.koi` file under an opened folder, sorted by relPath. */
  listKoiFiles(token: string): Promise<KoiFile[]>;

  /**
   * The git change history of lines `startLine..endLine` (1-based, inclusive) of the file addressed by
   * `path` — the per-element "Change history" the inspector renders (issue #150). The desktop host
   * shells out to `git log -L start,end:file` in the file's directory; the browser host (no git) returns
   * `null`. Resolves `null` — never rejects — whenever history is unavailable (not a git repo, git
   * missing, the file untracked), so the caller simply hides the section. Newest commit first.
   */
  gitLogForRange(path: string, startLine: number, endLine: number): Promise<ChangeEntry[] | null>;

  // --- source control (git) --------------------------------------------------
  // A capability-gated surface for the Source Control panel (issue #272), shaped like the terminal one:
  // `canUseGit` gates the whole block, and every method takes the workspace `folderToken` (the same
  // opaque folder token the file ops use) as its first argument. Only the desktop host can run a real
  // `git`; the browser tab has none, so it reports `canUseGit = false` and every method below rejects.
  // **Callers MUST check `canUseGit` before calling any `git*` method.** Unlike {@link gitLogForRange}
  // (always present, returns `null` when history is unavailable), these methods return their data type
  // directly and the browser stub REJECTS — asynchronously, never a synchronous throw, never a console
  // message — so a missed guard surfaces as a handled rejection rather than fake "clean" data. Every
  // `relPath`/`relPaths` is forward-slashed and relative to `folderToken`.

  /**
   * Whether this host can run git for the Source Control panel. True on the Tauri desktop (it shells
   * out to a real `git`); false in the browser, which has no git — there the panel renders a graceful
   * "desktop only" placeholder. Gates every `git*` method below: callers guard on this flag first.
   */
  readonly canUseGit: boolean;

  /**
   * The `git status` of the workspace `folderToken`: the current branch and its changed paths — staged,
   * unstaged, and untracked (see {@link GitFile}/{@link GitStatus}). Desktop only; the browser stub
   * rejects. Callers must check {@link canUseGit} first.
   */
  gitStatus(folderToken: string): Promise<GitStatus>;

  /**
   * The unified diff for one path under the workspace folder: the STAGED diff (index vs HEAD) when
   * `staged` is true, otherwise the WORKTREE diff (working tree vs index). Resolves the patch text, or
   * the empty string when there is no diff. Desktop only; the browser stub rejects. Callers must check
   * {@link canUseGit} first.
   */
  gitDiff(folderToken: string, relPath: string, staged: boolean): Promise<string>;

  /**
   * Per-file added/removed line counts for the workspace folder — the staged area (`--cached`) and the
   * worktree in ONE bounded pair of `git diff --numstat` runs, so the panel shows churn without opening each
   * diff. One {@link GitNumstatEntry} per (relPath, staged), with null counts for a binary file. Desktop
   * only; the browser stub rejects. Callers must check {@link canUseGit} first.
   */
  gitNumstat(folderToken: string): Promise<GitNumstatEntry[]>;

  /**
   * Stage (`git add`) the given paths under the workspace folder, moving each worktree/untracked change
   * into the index. Desktop only; the browser stub rejects. Callers must check {@link canUseGit} first.
   */
  gitStage(folderToken: string, relPaths: string[]): Promise<void>;

  /**
   * Unstage (`git restore --staged`) the given paths under the workspace folder, moving each change back
   * out of the index into the working tree. Desktop only; the browser stub rejects. Callers must check
   * {@link canUseGit} first.
   */
  gitUnstage(folderToken: string, relPaths: string[]): Promise<void>;

  /**
   * Discard the working-tree changes of the given paths under the workspace folder — REVERT each
   * `trackedPaths` entry to its index state (`git restore --worktree`) and REMOVE each
   * `untrackedPaths` entry from disk. The CALLER supplies the tracked/untracked split — the Source
   * Control panel already knows each row's status — and the host runs each bucket verbatim: deriving
   * the split host-side (via `git ls-files`) wasted a subprocess and SILENTLY no-opped on a C-quoted
   * (non-ASCII) filename, where the quoted ls-files output never matched the raw path and `clean -f`
   * then skipped the actually-tracked file while exiting 0.
   *
   * An `untrackedPaths` entry ending in `/` is the porcelain marker for an entirely-untracked directory
   * `git status` collapsed into one row; the host cleans those via `git clean -fd` (pathspec-scoped to
   * only the rows named as directories) so the folder itself is removed, not just its contents, while
   * a plain file discard never gains directory-removal capability it doesn't need.
   *
   * This is DESTRUCTIVE and not recoverable — the working-tree bytes are gone — so callers MUST
   * confirm with the user first. Resolves once the working tree is reverted; rejects on git failure.
   * Desktop only; the browser stub rejects. Callers must check {@link canUseGit} first.
   */
  gitDiscard(folderToken: string, trackedPaths: string[], untrackedPaths: string[]): Promise<void>;

  /**
   * Commit the currently-staged changes of the workspace folder with `message` (`git commit -m`).
   * Resolves once the commit is recorded; rejects when nothing is staged or git fails. Desktop only;
   * the browser stub rejects. Callers must check {@link canUseGit} first.
   *
   * `opts.amend` (default `false`) rewrites the tip commit instead of creating a new one (`git
   * commit --amend`): a non-empty `message` replaces the tip's message, while an EMPTY `message`
   * reuses the previous one unchanged (`--no-edit`) — either way the amend picks up whatever is
   * newly staged.
   */
  gitCommit(folderToken: string, message: string, opts?: { amend?: boolean }): Promise<void>;

  /**
   * Push the current branch of the workspace folder to its upstream (`git push`). Resolves once the
   * push completes; rejects when the branch has no upstream or git refuses (non-fast-forward, auth,
   * offline). Callers key the affordance off {@link GitStatus.upstream} being present. Desktop only;
   * the browser stub rejects. Callers must check {@link canUseGit} first.
   *
   * `opts.setUpstream` (default `false`) is the "publish branch" case: instead of a bare push, it
   * runs `git push -u origin <current-branch>`, which succeeds even when the branch has no upstream
   * yet and sets the tracking ref.
   */
  gitPush(folderToken: string, opts?: { setUpstream?: boolean }): Promise<void>;

  /**
   * Fetch updates from the default remote of the workspace folder (`git fetch`) — refreshes the
   * remote-tracking refs (e.g. `origin/main`) so {@link GitStatus}'s ahead/behind counts stay
   * current, WITHOUT touching the checked-out branch or worktree. Resolves once the fetch
   * completes; rejects when there is no remote configured or git refuses (auth, offline). Desktop
   * only; the browser stub rejects. Callers must check {@link canUseGit} first.
   */
  gitFetch(folderToken: string): Promise<void>;

  /**
   * Pull the current branch of the workspace folder with a fast-forward-only merge (`git pull
   * --ff-only`): fetches, then advances the checked-out branch only when it can be done without a
   * merge commit. Resolves once the pull completes; rejects when there is no upstream, the
   * histories have diverged (a real merge/rebase would be needed), or git refuses (auth, offline).
   * Desktop only; the browser stub rejects. Callers must check {@link canUseGit} first.
   */
  gitPull(folderToken: string): Promise<void>;

  /**
   * Revert the commit `sha` of the workspace folder (`git revert --no-edit <sha>`), recording a new
   * commit that undoes it — a forward commit, never a history rewrite. Rejects (with git's stderr) on a
   * dirty working tree, a revert conflict, or a merge commit needing an explicit parent; the caller
   * surfaces that message rather than swallowing it. Desktop only; the browser stub rejects. Callers
   * must check {@link canUseGit} first.
   */
  gitRevert: (folderToken: string, sha: string) => Promise<void>;

  /**
   * The local branch names of the workspace folder. The currently checked-out branch is reported by
   * {@link gitStatus} (its `branch` field), so the picker can mark it without a second shape. Desktop
   * only; the browser stub rejects. Callers must check {@link canUseGit} first.
   */
  gitBranches(folderToken: string): Promise<string[]>;

  /**
   * Check out an existing local branch of the workspace folder (`git checkout <branch>`). Resolves once
   * switched; rejects on an unknown branch or a checkout git refuses (e.g. conflicting local changes).
   * Desktop only; the browser stub rejects. Callers must check {@link canUseGit} first.
   */
  gitCheckout(folderToken: string, branch: string): Promise<void>;

  /**
   * The commit history of the workspace folder, newest first — the whole repo's log, or only the commits
   * touching `relPath` when it is given. Returns {@link GitLogEntry}s (the {@link ChangeEntry} field
   * shape). Desktop only; the browser stub rejects. Callers must check {@link canUseGit} first.
   */
  gitLog(folderToken: string, relPath?: string): Promise<GitLogEntry[]>;

  /**
   * Initialize a new git repository in the workspace `folderToken` (`git init`). Resolves once the
   * repo exists, after which {@link gitStatus} succeeds and the Source Control panel leaves its
   * "not a git repository" empty state. Idempotent — re-initializing an existing repo still resolves.
   * Desktop only; the browser stub rejects. Callers must check {@link canUseGit} first.
   */
  gitInit(folderToken: string): Promise<void>;

  /**
   * Clone the repo at `url` into `parentDir`, returning the cloned directory's absolute path.
   * `dirName` names the destination folder (defaults to the url's repo name). Desktop only; the
   * browser stub rejects. Callers MUST check {@link canUseGit} first.
   */
  gitClone(url: string, parentDir: string, dirName?: string): Promise<string>;

  /** Read a file's UTF-8 text by its token. */
  readTextFile(path: string): Promise<string>;

  /** Write UTF-8 text to a file token, creating/replacing it. */
  writeTextFile(path: string, contents: string): Promise<void>;

  /**
   * Save binary bytes (a generated-project `.zip`) to a host-chosen destination: a browser
   * download in the web host, or a native save dialog + write on the desktop. `defaultName` is the
   * suggested file name (e.g. `Shop.zip`). Resolves `true` once the bytes are delivered, or `false`
   * when the user cancels a native save dialog (so callers don't report a false success).
   */
  saveZip: (defaultName: string, data: Uint8Array) => Promise<boolean>;

  /**
   * Read every `.koi` source under an opened folder as `{uri,text}`. Used by the browser
   * compatibility check, which must pass the baseline contents to the in-process compiler
   * (there is no filesystem to read a path from). Unused on the desktop.
   */
  readFolderSources(token: string): Promise<SourceDoc[]>;

  /**
   * Register a guard for the desktop window's close button. `decide` runs when the user tries to
   * close the window and resolves whether the close should proceed (e.g. true once unsaved work is
   * saved, or the user confirms discarding it). Desktop-only — the browser host omits it and relies
   * on the `beforeunload` guard instead.
   */
  onCloseRequested?(decide: () => Promise<boolean>): Promise<void>;

  // --- workspace file management (explorer tree + mutations) ------------------
  // All operations are addressed by opaque tokens; the UI never parses a token. `relPath` is
  // forward-slashed and relative to the opened folder. Mutating ops return the NEW token of the
  // affected entry so the caller can re-key its in-memory state and the LSP workspace.

  /**
   * The full entry tree (directories AND `.koi` files) under an opened folder, for the explorer.
   * Directories are included even when empty; build-output/VCS dirs are skipped. Sorted
   * folders-first then alphabetically at every level.
   */
  listEntries(folderToken: string): Promise<FsEntry[]>;

  /**
   * The IMMEDIATE children (files AND directories, regardless of extension) of `relPath` under an
   * opened folder — a flat, single-level listing for non-`.koi` workspace docs such as the ADR /
   * Notes surface (`docs/adr/*.md`). The counterpart to {@link listEntries}, which is the recursive,
   * `.koi`-only explorer tree. Children carry no `children` array (no recursion), and every listed
   * file is registered so {@link readTextFile}/{@link writeTextFile} resolve its token afterwards.
   * `relPath` is forward-slashed and relative to the opened folder. Rejects when the directory does
   * not exist — callers (the docs store) treat that as an empty list / "no docs yet".
   */
  listDir(folderToken: string, relPath: string): Promise<FsEntry[]>;

  /** Create a file at `relPath` under the folder (creating intermediate dirs); returns its file token. */
  createFile(folderToken: string, relPath: string, contents?: string): Promise<string>;

  /** Create a (possibly nested) directory at `relPath` under the folder; returns its folder token. */
  createFolder(folderToken: string, relPath: string): Promise<string>;

  /**
   * Rename a file or directory in place to `newName`; returns the new token. `folderToken` is the
   * opened folder that owns `token` — the desktop host refuses a token that is not inside it (#1957).
   */
  renameEntry(folderToken: string, token: string, newName: string): Promise<string>;

  /**
   * Delete a file, or a directory and everything under it. `folderToken` is the opened folder that
   * owns `token` — the desktop host refuses a token that is not inside it (#1957).
   */
  deleteEntry(folderToken: string, token: string): Promise<void>;

  /**
   * Move (or, when `copy` is true, duplicate) the entry to `newRelPath` under `destFolderToken`.
   * Returns the new token. `srcFolderToken` is the opened folder that owns `token` — the desktop host
   * refuses a token that is not inside it (#1957), or a destination inside the source (#1958). On the browser this is implemented as create-at-destination + copy +
   * (unless `copy`) delete-source, since the File System Access API has no atomic rename/move.
   */
  moveEntry(
    srcFolderToken: string,
    token: string,
    destFolderToken: string,
    newRelPath: string,
    copy?: boolean,
  ): Promise<string>;
}
