// Desktop (Tauri) platform backend. This is the studio's original behavior, extracted verbatim
// behind the Platform/LspTransport interfaces: the LSP runs as a `koine lsp` child brokered by
// the Rust host over IPC (lsp_start/lsp_send + lsp://message|exit|restart events), and files go
// through the Rust workspace commands (list_koi_files / read_text_file / write_text_file) and the
// dialog plugin. Folder/file tokens are absolute filesystem paths.
import { invoke } from '@tauri-apps/api/core';
import { listen, type UnlistenFn } from '@tauri-apps/api/event';
import { getCurrentWindow } from '@tauri-apps/api/window';
import { appDataDir, documentDir, join } from '@tauri-apps/api/path';
import { openUrl, revealItemInDir } from '@tauri-apps/plugin-opener';
import type {
  AcpTransport,
  AgentSpec,
  AgentTerminalExit,
  AgentTerminalHost,
  AgentTerminalOutput,
  ApprovedAgent,
  FsEntry,
  GitLogEntry,
  GitNumstatEntry,
  GitStatus,
  KoiFile,
  CollabParticipant,
  CollabPresence,
  CollabSessionInfo,
  CollabSessionRequest,
  CollabTransport,
  LspTransport,
  McpEndpoint,
  Platform,
  SourceDoc,
  TerminalTransport,
} from '@/host/types';
import { buildLogLArgs, parseLogL, type ChangeEntry } from '@/host/gitHistory';
import { saveMetaFor } from '@/host/saveMeta';
import { loadSettings } from '@/settings/persistence';
import {
  normalizeCompileTarget,
  normalizeMcpValidate,
  runEditToolStaging,
  stagedWorkspaceFiles,
} from '@/ai/assistantTools';
import type { EditSession } from '@/ai/editSession';
import { mcpCall } from '@/mcp/mcp';
import { basename } from '@/shared/path';

/** LSP transport over Tauri IPC. Mirrors the wiring previously inlined in lsp.ts. */
class TauriLspTransport implements LspTransport {
  private msgCb?: (json: string) => void;
  private exitCb?: (code: number) => void;
  private restartCb?: () => void;
  private unlistenMsg?: UnlistenFn;
  private unlistenExit?: UnlistenFn;
  private unlistenRestart?: UnlistenFn;

  onMessage(cb: (json: string) => void): void {
    this.msgCb = cb;
  }

  onExit(cb: (code: number) => void): void {
    this.exitCb = cb;
  }

  onRestart(cb: () => void): void {
    this.restartCb = cb;
  }

  // Attach the event listeners FIRST (so no message is missed), then spawn the child.
  async start(): Promise<void> {
    this.unlistenMsg = await listen<string>('lsp://message', (e) => this.msgCb?.(e.payload));
    this.unlistenExit = await listen<number>('lsp://exit', (e) =>
      this.exitCb?.(typeof e.payload === 'number' ? e.payload : -1),
    );
    this.unlistenRestart = await listen('lsp://restart', () => this.restartCb?.());
    await invoke('lsp_start');
  }

  send(message: string): Promise<void> {
    return invoke('lsp_send', { message });
  }

  async stop(): Promise<void> {
    this.unlistenMsg?.();
    this.unlistenExit?.();
    this.unlistenRestart?.();
    // Intentional improvement over the studio's original inline dispose() (which only detached the
    // event listeners): also ask the host to stop the sidecar so it isn't leaked. lsp_stop is
    // idempotent and safe when nothing is running; errors are swallowed.
    try {
      await invoke('lsp_stop');
    } catch {
      // best effort — the host may already be gone
    }
  }
}

/**
 * ACP transport over Tauri IPC (#1970, ADR 0022). Mirrors {@link TauriLspTransport}: the Rust broker
 * streams the agent's stdout over `acp://message` and announces its death over `acp://exit`, while
 * outbound messages and teardown go out as `acp_*` invoke commands.
 *
 * Listeners are attached in `start` BEFORE `acp_start` — the agent's `initialize` response is the very
 * first thing on the wire, so subscribing after the spawn would race it away — and a re-`start` on the
 * same instance detaches the previous pair first, so a restarted agent cannot deliver every message
 * twice through a leaked listener.
 *
 * There is deliberately no `onRestart`: unlike the language server, an agent is never relaunched
 * behind the client's back (see the Rust module header).
 */
class TauriAcpTransport implements AcpTransport {
  private msgCb?: (json: string) => void;
  private exitCb?: (code: number) => void;
  private unlistenMsg?: UnlistenFn;
  private unlistenExit?: UnlistenFn;

  onMessage(cb: (json: string) => void): void {
    this.msgCb = cb;
  }

  onExit(cb: (code: number) => void): void {
    this.exitCb = cb;
  }

  async start(spec: AgentSpec): Promise<void> {
    // Detach any previous pair first — `start` is re-entered when the user switches agents.
    this.unlistenMsg?.();
    this.unlistenExit?.();
    // Then stop whatever was running. `acp_start` REFUSES while an agent is alive (it will not
    // silently keep the old child under the new spec), so switching agents is stop-then-start and
    // this is where that contract is honoured. `acp_stop` is idempotent, so the first start pays only
    // one no-op round-trip for it.
    try {
      await invoke('acp_stop');
    } catch {
      // nothing was running, or the host is gone — either way `acp_start` below is the real gate
    }
    this.unlistenMsg = await listen<string>('acp://message', (e) => this.msgCb?.(e.payload));
    this.unlistenExit = await listen<number>('acp://exit', (e) =>
      this.exitCb?.(typeof e.payload === 'number' ? e.payload : -1),
    );
    await invoke('acp_start', { spec });
  }

  send(message: string): Promise<void> {
    return invoke('acp_send', { message });
  }

  async stop(): Promise<void> {
    this.unlistenMsg?.();
    this.unlistenExit?.();
    this.unlistenMsg = undefined;
    this.unlistenExit = undefined;
    try {
      await invoke('acp_stop');
    } catch {
      // best effort — the host may already be gone
    }
  }
}

/**
 * Terminal transport over Tauri IPC. Mirrors {@link TauriLspTransport}: the Rust PTY broker streams
 * shell output over `pty://data` and announces the exit over `pty://exit`, while keystrokes, resizes
 * and teardown go out as `pty_*` invoke commands. Listeners are attached in `start` (before
 * `pty_start`) so no early output is missed, and detached in `stop`.
 */
class TauriTerminalTransport implements TerminalTransport {
  private dataCb?: (data: string) => void;
  private exitCb?: (code: number) => void;
  private unlistenData?: UnlistenFn;
  private unlistenExit?: UnlistenFn;

  onData(cb: (data: string) => void): void {
    this.dataCb = cb;
  }

  onExit(cb: (code: number) => void): void {
    this.exitCb = cb;
  }

  // Attach the event listeners FIRST (so no output chunk is missed), then spawn the shell. Idempotent
  // on re-entry: the panel's restart-after-exit calls start() again on the SAME transport, so detach
  // any prior listeners before re-subscribing — otherwise each restart would stack another pty://data
  // listener and the relaunched shell's output would be written to the terminal twice (then 3×, …),
  // and the earlier handles would leak (stop() only holds the latest pair).
  async start(cwd: string | null, shellArgs?: string[] | null): Promise<void> {
    this.unlistenData?.();
    this.unlistenExit?.();
    this.unlistenData = await listen<string>('pty://data', (e) => this.dataCb?.(e.payload));
    this.unlistenExit = await listen<number>('pty://exit', (e) =>
      this.exitCb?.(typeof e.payload === 'number' ? e.payload : -1),
    );
    // Pass the args override only when the user configured a non-empty one (#467), so the Rust host's
    // default `["-l"]` login shell (#462) stays authoritative otherwise. The camelCase `shellArgs`
    // key maps to the Rust command's `shell_args` param (Tauri's arg-name conversion). The host refuses
    // a non-allowlisted arg or a cwd outside the opened roots (#2082); that rejection propagates so the
    // panel shows "failed to start shell" instead of a silent dead terminal.
    await invoke('pty_start', shellArgs && shellArgs.length > 0 ? { cwd, shellArgs } : { cwd });
  }

  write(data: string): Promise<void> {
    return invoke('pty_write', { data });
  }

  resize(cols: number, rows: number): Promise<void> {
    return invoke('pty_resize', { cols, rows });
  }

  // Flow control (#441): the panel calls these when xterm's backlog crosses its water marks. The Rust
  // reader parks while paused, so the kernel PTY buffer fills and the shell blocks on write — real
  // backpressure — and drains again on resume.
  pause(): Promise<void> {
    return invoke('pty_pause');
  }

  resume(): Promise<void> {
    return invoke('pty_resume');
  }

  async stop(): Promise<void> {
    this.unlistenData?.();
    this.unlistenExit?.();
    // pty_stop is idempotent and safe when nothing is running; swallow any error (the host may
    // already be gone) so teardown never throws.
    try {
      await invoke('pty_stop');
    } catch {
      // best effort
    }
  }
}

/**
 * The desktop {@link CollabTransport} (#481 Task 5): a thin bridge from the `CollabTransport` shape onto
 * the Rust session broker's `collab_*` commands and `collab://*` events, exactly as
 * {@link TauriTerminalTransport} bridges the PTY. It moves OPAQUE bytes — merge logic lives in the CRDT
 * binding and authority is whatever the broker says, never anything decided here.
 *
 * Which broker it talks to is the Rust side's business: the embedded sidecar by default, or the relay in
 * `collabRelayUrl` when one is configured. Both speak the same protocol, so nothing branches here.
 */
class TauriCollabTransport implements CollabTransport {
  private updateCb?: (update: Uint8Array) => void;
  private restartCb?: (frame: Uint8Array) => void;
  private presenceCb?: (presence: CollabPresence) => void;
  private joinCb?: (peer: CollabParticipant) => void;
  private leaveCb?: (participantId: string) => void;
  private unlisten: UnlistenFn[] = [];

  onUpdate(cb: (update: Uint8Array) => void): void {
    this.updateCb = cb;
  }

  onRestart(cb: (frame: Uint8Array) => void): void {
    this.restartCb = cb;
  }

  onPresence(cb: (presence: CollabPresence) => void): void {
    this.presenceCb = cb;
  }

  onPeerJoin(cb: (peer: CollabParticipant) => void): void {
    this.joinCb = cb;
  }

  onPeerLeave(cb: (participantId: string) => void): void {
    this.leaveCb = cb;
  }

  async start(request: CollabSessionRequest): Promise<CollabSessionInfo> {
    // Subscribe BEFORE the invoke that opens the session: a peer that joins in the same tick would
    // otherwise deliver its frames into the void. Prior handles are dropped first so a re-start
    // (which is how the session layer reconnects) doesn't stack listeners.
    await this.detach();
    this.unlisten.push(
      await listen<number[]>('collab://update', (e) => this.updateCb?.(Uint8Array.from(e.payload ?? []))),
      await listen<number[]>('collab://restart', (e) => this.restartCb?.(Uint8Array.from(e.payload ?? []))),
      await listen<CollabPresence>('collab://presence', (e) => this.presenceCb?.(e.payload)),
      await listen<CollabParticipant>('collab://peer-join', (e) => this.joinCb?.(e.payload)),
      await listen<string>('collab://peer-leave', (e) => this.leaveCb?.(e.payload)),
    );

    const settings = loadSettings();
    try {
      return await invoke<CollabSessionInfo>('collab_start', {
        mode: request.mode,
        // camelCase JS keys map onto the Rust snake_case params (bindAddress → bind_address).
        token: request.mode === 'join' ? (request.token ?? '') : null,
        identity: request.identity,
        bindAddress: settings.collabBindAddress,
        relay: settings.collabRelayUrl,
      });
    } catch (err) {
      // A failed start leaves no session, so it must leave no listeners either.
      await this.detach();
      throw err instanceof Error ? err : new Error(String(err));
    }
  }

  send(update: Uint8Array): Promise<void> {
    // `Array.from` because Tauri IPC carries JSON, not binary — the Rust side reads it back as Vec<u8>.
    return invoke('collab_send', { update: Array.from(update) });
  }

  sendRestart(frame: Uint8Array): Promise<void> {
    // Same JSON-array encoding as `send`; the broker drops it unless this window is the authority.
    return invoke('collab_send_restart', { frame: Array.from(frame) });
  }

  sendPresence(presence: CollabPresence): Promise<void> {
    return invoke('collab_send_presence', { presence });
  }

  async stop(): Promise<void> {
    await this.detach();
    try {
      await invoke('collab_leave');
    } catch {
      /* best effort — leaving a session that is already gone is not an error */
    }
  }

  private async detach(): Promise<void> {
    for (const unlisten of this.unlisten.splice(0)) unlisten();
  }
}

// The LEGACY app-data subdirectory under which desktop workspaces materialized before #915
// (`<appData>/workspaces/<id>`). New workspaces now live under `<documentDir>/Koine` (see
// workspacesRoot); this constant survives so isAutoRestorableToken still recognizes pre-existing tokens
// and the best-effort migration can find leftover content to move over.
const WORKSPACES_SUBDIR = 'workspaces';

/**
 * The raw payload the Rust `mcp_endpoint` command serializes (camelCase). `requestedPort` is echoed back
 * for diagnostics; the host-facing {@link McpEndpoint} keeps only `url` + `fallback` (the Settings UI reads
 * the requested port back from the `mcpPort` setting for its fallback warning).
 */
interface McpEndpointInfo {
  url: string;
  requestedPort: number;
  fallback: boolean;
}

export class TauriPlatform implements Platform {
  readonly kind = 'tauri' as const;
  readonly canHostMcp = true;
  readonly compatNeedsInProcessSources = false;
  readonly usesServiceWorker = false;
  readonly canOpenFolders = true;
  readonly canSaveProjects = false;
  readonly persistsWorkspace = true;
  // The desktop shell brokers a real PTY (see TauriTerminalTransport / the Rust pty_* commands).
  readonly canRunShell = true;
  // The desktop shell can spawn an ACP coding agent as a child and broker its stdio (see
  // TauriAcpTransport / the Rust acp_* commands), which is the whole reason ADR 0022 puts agent
  // hosting here and nowhere else.
  readonly canHostAgents = true;
  // Real-time co-editing (#481). The desktop shell brokers the session itself — the Rust `collab_*`
  // commands bind a listener and fan CRDT updates and presence between participants — so the capability
  // is unconditionally available here, exactly like the PTY. A configured relay changes WHICH broker
  // carries the frames (see `collabRelayUrl`), not whether the host can collaborate at all.
  readonly canCollaborate = true;
  // The brokered `koine lsp` child can spawn the sandboxed `koine scenario-exec` grandchild (ADR 0011),
  // so the scenario runner may offer executed mode (#236).
  readonly supportsScenarioExecution = true;
  // The desktop shell shells out to a real `git` (see the Rust git_* commands), so the Source Control
  // panel (issue #272) is available. A CONSTANT capability flag — "this host CAN do git" — not a
  // per-folder probe: whether the *opened* folder is actually a work tree is decided at runtime, where
  // gitStatus rejects for a non-repo and the panel shows its "not a git repository" empty state.
  readonly canUseGit = true;

  createLspTransport(): LspTransport {
    return new TauriLspTransport();
  }

  createTerminal(): TerminalTransport {
    return new TauriTerminalTransport();
  }

  createAcpTransport(): AcpTransport {
    return new TauriAcpTransport();
  }

  listApprovedAgents(): Promise<ApprovedAgent[]> {
    return invoke<ApprovedAgent[]>('acp_approved_list');
  }

  revokeApprovedAgent(fingerprint: string): Promise<void> {
    return invoke('acp_revoke', { fingerprint });
  }

  readonly acpTerminal: AgentTerminalHost = {
    create: (request) => invoke<string>('acp_terminal_create', { request }),
    output: (terminalId) => invoke<AgentTerminalOutput>('acp_terminal_output', { terminalId }),
    waitForExit: (terminalId) => invoke<AgentTerminalExit>('acp_terminal_wait', { terminalId }),
    kill: (terminalId) => invoke('acp_terminal_kill', { terminalId }),
    release: (terminalId) => invoke('acp_terminal_release', { terminalId }),
  };

  createCollabTransport(): CollabTransport {
    return new TauriCollabTransport();
  }

  appVersion(): Promise<string> {
    return invoke<string>('app_version');
  }

  // Lazily starts the `koine mcp --http` sidecar (the same `koine` binary brokered for `koine lsp`) on the
  // configured `mcpPort` (0 = OS-assigned) and resolves the loopback endpoint it bound, or null if it can't
  // be brought up. The Rust host falls back to an OS-assigned port if the requested one is busy; that shows
  // up as `fallback: true` here. The raw McpEndpointInfo (which also echoes requestedPort) is mapped down to
  // the host-facing { url, fallback } — the Settings UI reads the requested port from the setting itself.
  async mcpEndpoint(): Promise<McpEndpoint | null> {
    const port = loadSettings().mcpPort;
    const info = await invoke<McpEndpointInfo | null>('mcp_endpoint', { port });
    return info ? { url: info.url, fallback: info.fallback } : null;
  }

  // Kill the `koine mcp --http` sidecar (and clear its cached endpoint) so disabling MCP in Settings
  // actually stops the background server; a later mcpEndpoint() re-spawns a fresh one.
  mcpStop(): Promise<void> {
    return invoke('mcp_stop');
  }

  // The Assistant's koine tools run through the `koine mcp --http` sidecar (the same server the MCP
  // panel offers to external clients) — mcpEndpoint() lazily starts it. The model's single-file
  // `{source[,target]}` args are translated into the MCP tools' multi-file `{files[,target]}` shape.
  async runCompilerTool(name: string, argsJson: string): Promise<string> {
    const endpoint = await this.mcpEndpoint();
    if (!endpoint) return 'Error: the Koine MCP server is not available. Enable MCP in Settings, then retry.';
    const url = endpoint.url;
    let args: { source?: unknown; target?: unknown };
    try {
      args = JSON.parse(argsJson || '{}') as { source?: unknown; target?: unknown };
    } catch {
      return 'Error: the tool arguments were not valid JSON.';
    }
    const source = typeof args.source === 'string' ? args.source : '';
    const files = [{ path: 'model.koi', source }];
    const mcpArgs =
      name === 'koine_format'
        ? { source }
        : name === 'koine_compile'
          ? { files, target: normalizeCompileTarget(args.target) }
          : { files };
    try {
      const text = await mcpCall(url, name, mcpArgs);
      // The MCP `koine_validate` tool returns the ValidateTool JSON payload; normalize it to the browser
      // `ok:` string so the apply-gate's parseValidationOutcome reads it correctly (issue #445).
      return name === 'koine_validate' ? normalizeMcpValidate(text) : text;
    } catch (e) {
      return `Error: ${e instanceof Error ? e.message : String(e)}`;
    }
  }

  // The host-local edit tools dispatch against the per-turn staging session via the host-independent
  // runEditToolStaging. Writes are stage-only; the whole-staged-workspace validation runs once per
  // agentic turn via validateStagedWorkspace (issue #474), not after every write.
  runEditTool(name: string, argsJson: string, session: EditSession): Promise<string> {
    return runEditToolStaging(name, argsJson, session);
  }

  // Validate the WHOLE staged workspace by running the `koine_validate` MCP tool (the sidecar's
  // compiler) over the staged set, mirroring the browser host's in-WASM DiagnoseWorkspace. Called ONCE
  // at end of an agentic turn (issue #474) rather than after every staged write, so a multi-file
  // refactor pays a single whole-model compile instead of one per write. The MCP→browser `ok:`
  // normalization matches runCompilerTool, keeping ONE validation contract (issue #445).
  async validateStagedWorkspace(session: EditSession): Promise<string> {
    const endpoint = await this.mcpEndpoint();
    if (!endpoint) return '(could not validate: the Koine MCP server is not available)';
    // Label each file by the tool layer's disambiguated DISPLAY path via the shared
    // stagedWorkspaceFiles derivation (#472) — never the opaque key, and never a bare relPath, which
    // would duplicate when two roots hold the same path and fail the sidecar's Uri-keyed validate.
    const files = stagedWorkspaceFiles(session).map((f) => ({ path: f.display, source: f.text }));
    return normalizeMcpValidate(await mcpCall(endpoint.url, 'koine_validate', { files }));
  }

  openExternal(url: string): void {
    // Surface a denied/failed OS handoff (e.g. scheme not in the opener allowlist) instead of
    // swallowing the rejection, so a dead link leaves a trace rather than nothing at all.
    openUrl(url).catch((err) => console.error(`Failed to open external URL: ${url}`, err));
  }

  /** The desktop shells out to a real OS file manager via the opener plugin. */
  readonly canRevealInFileManager = true;

  /** Reveal `path` in Finder / Explorer, selecting it in its folder (plugin-opener `revealItemInDir`). */
  revealPath(path: string): Promise<void> {
    return revealItemInDir(path);
  }

  // The host only operates inside folders it saw the user pick (#2058). On the first launch after that
  // registry shipped it adopts the folders already in Recents, once, so they keep opening; the host
  // ignores the call on every later launch.
  async adoptRecentFolders(paths: string[]): Promise<void> {
    await invoke('adopt_recent_folders', { paths });
  }

  async pickFolder(title: string): Promise<string | null> {
    // The HOST opens the native dialog and registers the picked folder as an opened workspace root
    // (#2058): every workspace command refuses a folder the host never saw the user pick, so the pick
    // has to happen host-side rather than be reported back by the webview.
    return invoke<string | null>('pick_folder', { title });
  }

  // Browser-first: desktop keeps "Open folder…". A ~/koine-style root here is a follow-up.
  saveProjectToRoot(_name: string, _files: { relPath: string; contents: string }[]): Promise<string | null> {
    return Promise.resolve(null);
  }

  workspaceRootName(): Promise<string | null> {
    return Promise.resolve(null);
  }

  pickWorkspaceRoot(): Promise<string | null> {
    return Promise.resolve(null);
  }

  // The desktop workspace root: `<documentDir>/Koine` (#915) — a discoverable, user-owned location
  // (e.g. ~/Documents/Koine) rather than the hidden `<appData>/Roaming/...` dir workspaces lived in
  // before. The mint side (materializeWorkspace / defaultWorkspace) and the recognize side
  // (isAutoRestorableToken) both derive from THIS one helper so the two can never drift.
  private async workspacesRoot(): Promise<string> {
    return join(await documentDir(), 'Koine');
  }

  // Materialize a synthetic workspace under the user's Documents dir (`<documentDir>/Koine/<name>`,
  // #915), mirroring the browser's OPFS example semantics. `persist` (default false) controls the
  // lifecycle, exactly as the Platform contract and the browser host declare it (#816):
  //   • persist === true  → seed-once-and-preserve: seed the bundled files only when the folder holds no
  //     `.koi` yet, otherwise leave it untouched, so a user's edits to an opened example survive a
  //     re-open (and a cold boot, now that #807 restores the token). Reuses defaultWorkspace's seed-once
  //     idiom so the two stay consistent.
  //   • persist === false → wipe-and-rewrite: discard any prior copy and re-seed, so each open reflects
  //     exactly its own payload (shared-workspace links / one-shot imports).
  async materializeWorkspace(
    name: string,
    files: { relPath: string; contents: string }[],
    persist = false,
  ): Promise<string | null> {
    const root = await this.workspacesRoot();
    const dir = await join(root, name);
    if (persist) {
      const existing = await this.listKoiFiles(dir).catch(() => [] as KoiFile[]);
      if (existing.length === 0) for (const f of files) await this.createFile(dir, f.relPath, f.contents);
      return dir;
    }
    try {
      await this.deleteEntry(root, dir); // discard a previous copy
    } catch {
      // not present — nothing to clear
    }
    for (const f of files) await this.createFile(dir, f.relPath, f.contents);
    return dir;
  }

  // The persistent default workspace: <documentDir>/Koine/Untitled (#915). Seed model.koi only when the
  // folder holds no .koi yet, so a reload restores the user's model instead of overwriting it.
  async defaultWorkspace(seed: string): Promise<string | null> {
    // First boot after the #915 move: best-effort migrate any pre-existing legacy workspaces into the
    // new root BEFORE seeding Untitled here — seeding would make the root non-empty and skip migration.
    await this.migrateLegacyWorkspaces();
    const dir = await join(await this.workspacesRoot(), 'Untitled');
    const existing = await this.listKoiFiles(dir).catch(() => [] as KoiFile[]);
    if (existing.length === 0) await this.createFile(dir, 'model.koi', seed);
    return dir;
  }

  // Guard so the one-time legacy move runs at most once per process; set BEFORE any work so a failure
  // neither retries nor loops.
  private legacyMigrationAttempted = false;

  // Best-effort, one-time migration (#915) of a user's pre-existing desktop workspaces from the legacy
  // `<appData>` roots into the new `<documentDir>/Koine` root, so an upgrading user finds their projects
  // in the discoverable location too. It ONLY migrates into a still-EMPTY new root (never merges over
  // workspaces already there), and every filesystem call is wrapped so a failure is swallowed and boot
  // continues — the safety net if it does nothing is that legacy tokens stay auto-restorable
  // (isAutoRestorableToken), so old workspaces still open from Recents.
  private async migrateLegacyWorkspaces(): Promise<void> {
    if (this.legacyMigrationAttempted) return;
    this.legacyMigrationAttempted = true;
    try {
      const root = await this.workspacesRoot();
      // Only migrate into a pristine new root. list_entries rejects when the dir doesn't exist yet,
      // which the catch treats as "empty" so a first-ever boot still migrates.
      const existing = await this.listEntries(root).catch(() => [] as FsEntry[]);
      if (existing.length > 0) return;

      const appData = await appDataDir();
      // Move each legacy materialized workspace to <documentDir>/Koine/<name>.
      const legacyWorkspaces = await join(appData, WORKSPACES_SUBDIR);
      const legacy = await this.listEntries(legacyWorkspaces).catch(() => [] as FsEntry[]);
      for (const entry of legacy) {
        if (entry.kind !== 'dir') continue;
        await this.moveEntry(legacyWorkspaces, entry.token, root, entry.name, false).catch(() => undefined);
      }

      // Move the legacy default scratch workspace to <documentDir>/Koine/Untitled if it holds anything.
      const legacyUntitled = await join(appData, 'Untitled');
      const untitled = await this.listEntries(legacyUntitled).catch(() => [] as FsEntry[]);
      if (untitled.length > 0)
        await this.moveEntry(appData, legacyUntitled, root, 'Untitled', false).catch(() => undefined);
    } catch {
      // best effort — never block boot on a migration failure; legacy tokens remain restorable
    }
  }

  // Cold-boot may silently re-open a materialized template/example dir because, unlike the browser's
  // File System Access handles, a desktop path needs no permission gesture to read. A token is
  // auto-restorable when it lives under the current `<documentDir>/Koine` root (#915) OR — for
  // back-compat — the legacy `<appData>/workspaces` root, so an upgrading user's already-open desktop
  // token still cold-boot restores. Two exclusions stay a manual Recents click: the default workspace
  // (`<documentDir>/Koine/Untitled` — it has its own defaultWorkspace re-open flow; note it now shares
  // the root with materialized workspaces, so it must be excluded explicitly, where the legacy
  // `<appData>/Untitled` fell outside `<appData>/workspaces` naturally) and any externally *picked*
  // folder. Without this, a desktop template token (an absolute path, not a browser `example-*` slug)
  // matched nothing and every reload reverted to the blank default.
  async isAutoRestorableToken(token: string): Promise<boolean> {
    const root = await this.workspacesRoot();
    // The default scratch workspace now sits under the same root as materialized workspaces (#915), so
    // exclude it explicitly — it re-opens via defaultWorkspace, not auto-restore.
    if (token === (await join(root, 'Untitled'))) return false;
    const legacyRoot = await join(await appDataDir(), WORKSPACES_SUBDIR);
    return this.isUnderRoot(token, root) || this.isUnderRoot(token, legacyRoot);
  }

  // A token is "under" a root when it is the root itself or a descendant of it, tolerating either path
  // separator so a Windows (`\`) or POSIX (`/`) absolute path both match.
  private isUnderRoot(token: string, root: string): boolean {
    return token === root || token.startsWith(`${root}/`) || token.startsWith(`${root}\\`);
  }

  folderName(token: string): string {
    return basename(token);
  }

  listKoiFiles(token: string): Promise<KoiFile[]> {
    return invoke<KoiFile[]>('list_koi_files', { dir: token });
  }

  // Dirs already shown to be outside a git work tree (or where git can't run) — cached so a non-git
  // workspace doesn't spawn a `git` process on every selection. A per-file failure (e.g. an untracked
  // file) does NOT poison the dir, since sibling tracked files there still have history.
  private readonly nonGitDirs = new Set<string>();

  // Per-element change history (#150): shell out to `git log -L start,end:file` in the file's directory
  // and parse the result. The arg vector is built in tested TS (gitHistory.ts); the Rust `git_log_for_range`
  // command is a thin exec wrapper. Any failure resolves null so the inspector hides the section.
  async gitLogForRange(path: string, startLine: number, endLine: number): Promise<ChangeEntry[] | null> {
    // Split into directory + basename on the normalized (forward-slashed) form so both halves use one
    // separator — git -C accepts forward slashes on every platform, so a Windows path stays consistent.
    const norm = path.replace(/\\/g, '/');
    const slash = norm.lastIndexOf('/');
    const dir = slash >= 0 ? norm.slice(0, slash) : '.';
    const base = slash >= 0 ? norm.slice(slash + 1) : norm;
    if (this.nonGitDirs.has(dir)) return null;
    try {
      const out = await invoke<string>('git_log_for_range', { dir, args: buildLogLArgs(base, startLine, endLine) });
      return parseLogL(out);
    } catch (e) {
      // Remember dirs that aren't a git repo / where git is missing so we stop probing them; leave
      // per-file failures (an untracked file) uncached so other tracked files in the dir still resolve.
      const msg = e instanceof Error ? e.message : String(e);
      if (/not a git repository|git-unavailable|not found|no such file|enoent/i.test(msg)) this.nonGitDirs.add(dir);
      return null;
    }
  }

  // --- source control (git) --------------------------------------------------
  // Thin wrappers over the Rust git_* commands (src-tauri/src/lib.rs) for the Source Control panel
  // (issue #272). Each takes the workspace `folderToken` as `dir`; Tauri maps these camelCase JS arg
  // keys to the snake_case Rust params. The Rust structs already serialize to the TS types
  // (GitStatus/GitLogEntry), so the results are returned as-is — no manual remapping. A non-work-tree
  // folder (or any git failure) surfaces as a rejected promise the panel handles.

  /** The `git status` of the workspace folder: current branch + every changed path (see {@link GitStatus}). */
  gitStatus(folderToken: string): Promise<GitStatus> {
    return invoke<GitStatus>('git_status', { dir: folderToken });
  }

  /** The unified diff for `relPath`: the staged diff (index vs HEAD) when `staged`, else the worktree diff. */
  gitDiff(folderToken: string, relPath: string, staged: boolean): Promise<string> {
    return invoke<string>('git_diff', { dir: folderToken, relPath, staged });
  }

  /** Per-(file, area) `+n/−n` line counts — one bounded `git diff --numstat` pair (worktree + `--cached`). */
  gitNumstat(folderToken: string): Promise<GitNumstatEntry[]> {
    return invoke<GitNumstatEntry[]>('git_numstat', { dir: folderToken });
  }

  /** Stage (`git add`) the given paths, moving each worktree/untracked change into the index. */
  gitStage(folderToken: string, relPaths: string[]): Promise<void> {
    return invoke('git_stage', { dir: folderToken, relPaths });
  }

  /** Unstage (`git restore --staged`) the given paths, moving each change back out of the index. */
  gitUnstage(folderToken: string, relPaths: string[]): Promise<void> {
    return invoke('git_unstage', { dir: folderToken, relPaths });
  }

  /** Discard the worktree changes of the given paths — revert `trackedPaths`, DELETE `untrackedPaths`.
   *  The caller supplies the tracked/untracked split (the panel knows each row's status); the host runs
   *  each bucket verbatim. Destructive and unrecoverable; the caller confirms before invoking. */
  gitDiscard(folderToken: string, trackedPaths: string[], untrackedPaths: string[]): Promise<void> {
    return invoke('git_discard', { dir: folderToken, trackedPaths, untrackedPaths });
  }

  /** Commit the currently-staged changes with `message` (`git commit -m`); `opts.amend` rewrites the
   *  tip commit instead (`git commit --amend`, `--no-edit` when `message` is empty). */
  gitCommit(folderToken: string, message: string, opts?: { amend?: boolean }): Promise<void> {
    return invoke('git_commit', {
      dir: folderToken,
      message,
      amend: opts?.amend ?? false,
    });
  }

  /** Push the current branch to its upstream (`git push`); rejects with git's stderr when it refuses.
   *  `opts.setUpstream` publishes the branch instead (`git push -u origin <branch>`). */
  gitPush(folderToken: string, opts?: { setUpstream?: boolean }): Promise<void> {
    return invoke('git_push', {
      dir: folderToken,
      setUpstream: opts?.setUpstream ?? false,
    });
  }

  /** Fetch the default remote (`git fetch`) — updates remote-tracking refs, never the worktree. */
  gitFetch(folderToken: string): Promise<void> {
    return invoke('git_fetch', { dir: folderToken });
  }

  /** Pull the current branch's upstream with a fast-forward-only merge (`git pull --ff-only`). */
  gitPull(folderToken: string): Promise<void> {
    return invoke('git_pull', { dir: folderToken });
  }

  /** Revert the commit `sha`, recording a new commit that undoes it (`git revert --no-edit <sha>`). */
  gitRevert(folderToken: string, sha: string): Promise<void> {
    return invoke('git_revert', { dir: folderToken, sha });
  }

  /** The local branch names of the workspace folder (the current one is reported by {@link gitStatus}). */
  gitBranches(folderToken: string): Promise<string[]> {
    return invoke<string[]>('git_branches', { dir: folderToken });
  }

  /** Check out an existing local branch of the workspace folder (`git checkout <branch>`). */
  gitCheckout(folderToken: string, branch: string): Promise<void> {
    return invoke('git_checkout', { dir: folderToken, branch });
  }

  /** The commit history newest-first — whole repo, or only commits touching `relPath` when given. */
  gitLog(folderToken: string, relPath?: string): Promise<GitLogEntry[]> {
    return invoke<GitLogEntry[]>('git_log', { dir: folderToken, relPath });
  }

  /** Initialize a new git repository in the workspace folder (`git init`). */
  gitInit(folderToken: string): Promise<void> {
    return invoke('git_init', { dir: folderToken });
  }

  /** Clone `url` into `parentDir` (`dirName` names the folder; defaults to the repo name); returns the cloned path. */
  gitClone(url: string, parentDir: string, dirName?: string): Promise<string> {
    return invoke('git_clone', { url, parentDir, dirName });
  }

  readTextFile(path: string): Promise<string> {
    return invoke<string>('read_text_file', { path });
  }

  writeTextFile(path: string, contents: string): Promise<void> {
    return invoke('write_text_file', { path, contents });
  }

  // Save generated-project bytes: prompt for a destination, then write the raw zip via the Rust
  // `write_bytes` command (the text-only `write_text_file` would corrupt binary). Bytes cross the
  // IPC boundary as a JSON number array — fine for the small archives Koine emits. Returns false
  // when the user dismisses the save dialog so the caller doesn't claim a save happened.
  async saveZip(defaultName: string, data: Uint8Array): Promise<boolean> {
    // The dialog title + type filter are derived from the filename extension (#271) so a diagram export
    // (`.svg`/`.png`/`.puml`) doesn't reuse the zip-only filter; `.zip` callers keep their original dialog.
    // The HOST opens the save dialog (#2076): `write_bytes` refuses a path outside every opened root
    // unless it is the one the user just picked there, so the pick cannot be reported by the webview.
    const meta = saveMetaFor(defaultName);
    const path = await invoke<string | null>('pick_save_path', {
      title: meta.title,
      defaultName,
      filterName: meta.filterName,
      extensions: meta.ext ? [meta.ext] : [],
    });
    if (!path) return false; // cancelled
    await invoke('write_bytes', { path, contents: Array.from(data) });
    return true;
  }

  // The desktop compatibility check reads the baseline path server-side, so this is unused; it is
  // implemented for interface parity (and would work if a caller ever needs it).
  async readFolderSources(token: string): Promise<SourceDoc[]> {
    const files = await this.listKoiFiles(token);
    const out: SourceDoc[] = [];
    for (const f of files) {
      try {
        out.push({ uri: f.path, text: await this.readTextFile(f.path) });
      } catch {
        // skip unreadable files
      }
    }
    return out;
  }

  // --- workspace file management ---------------------------------------------
  // Tokens are absolute paths; the Rust host does the filesystem work. Tauri converts these
  // camelCase JS arg keys to the snake_case Rust command parameters.

  listEntries(folderToken: string): Promise<FsEntry[]> {
    return invoke<FsEntry[]>('list_entries', { dir: folderToken });
  }

  listDir(folderToken: string, relPath: string): Promise<FsEntry[]> {
    return invoke<FsEntry[]>('list_dir', { dir: folderToken, relPath });
  }

  createFile(folderToken: string, relPath: string, contents?: string): Promise<string> {
    return invoke<string>('create_file', { folder: folderToken, relPath, contents: contents ?? '' });
  }

  createFolder(folderToken: string, relPath: string): Promise<string> {
    return invoke<string>('create_folder', { folder: folderToken, relPath });
  }

  renameEntry(folderToken: string, token: string, newName: string): Promise<string> {
    return invoke<string>('rename_entry', { root: folderToken, token, newName });
  }

  deleteEntry(folderToken: string, token: string): Promise<void> {
    return invoke('delete_entry', { root: folderToken, token });
  }

  moveEntry(
    srcFolderToken: string,
    token: string,
    destFolderToken: string,
    newRelPath: string,
    copy?: boolean,
  ): Promise<string> {
    return invoke<string>('move_entry', {
      srcRoot: srcFolderToken,
      token,
      destFolder: destFolderToken,
      newRelPath,
      copy: copy ?? false,
    });
  }

  // Intercept the native window-close button. `onCloseRequested` awaits this handler and then
  // destroys the window UNLESS preventDefault() was called — so an async confirm dialog works:
  // we cancel the close only when `decide()` says not to proceed. (window.destroy bypasses the
  // close-requested event, so confirming doesn't loop back through this handler.)
  async onCloseRequested(decide: () => Promise<boolean>): Promise<void> {
    const win = getCurrentWindow();
    await win.onCloseRequested(async (event) => {
      if (!(await decide())) event.preventDefault();
    });
  }
}
