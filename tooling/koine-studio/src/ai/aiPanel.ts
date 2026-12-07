// The AI assistant host factory. `createAssistantChat` binds the host deps (the ACP agent session,
// editor context, persistence) into the send effect behind the declarative AssistantChat view
// (src/ai/components/AssistantChat.tsx — Transcript + ChangeSetPanel + Composer over the store's `chat`
// slice) and returns the small imperative handle the shell consumes (focusInput / syncWorkspace /
// explainSelection).
//
// The only send path is the ACP coding agent (#2123, ADR 0022 — the raw-LLM chat, its tool loop and its
// grammar/apply gate went in #2229): this module keeps the effectful host logic — the AbortController,
// the agent turn (its updates stream into the chat slice, Stop sends `session/cancel`), the change-set
// apply flow with drift detection (#473/#633/#684) for the agent's staged fs writes, the saveChat commit
// points, and the workspace-sync deferral. Ephemeral view state the slice deliberately doesn't carry (the
// error notice, the "Stopped." marker) lives in this factory's closure and re-renders AssistantChat as props.
import { createElement, render } from 'preact';
import type { ChatMessage } from '@/ai/chatTypes';
// The pure prompt builders + context types live in ./aiPrompts; re-export them so existing importers
// keep resolving `import { … } from '@/ai/aiPanel'` unchanged.
export * from '@/ai/aiPrompts';
import { buildExplainPrompt, type AssistantContext } from '@/ai/aiPrompts';
import { AssistantChat, PERMISSION_HOST_CLASS } from '@/ai/components/AssistantChat';
import { permissionPromptHandler } from '@/ai/components/PermissionPrompt';
import { files } from '@/ai/components/ChangeSetPanel';
import type { ComposerQuickAction } from '@/ai/components/Composer';
import type { TranscriptNotice } from '@/ai/components/Transcript';
import { buildDisplayIndex } from '@/ai/assistantTools';
import { newFileKeyInRoot, parseNewFileKey, type EditSession, type StagedEdit } from '@/ai/editSession';
import { AgentStartError, type AcpChat } from '@/acp/acpChat';
import { applySessionUpdate } from '@/acp/sessionUpdate';
import { loadChat, saveChat, clearChat } from '@/settings/persistence';
import { appStore, type AppState } from '@/store/index';
import type { ChangeSetFileState } from '@/store/slices/chat';
import type { StoreApi } from 'zustand/vanilla';

/**
 * The per-send workspace snapshot (#472): the current text of every `.koi` buffer keyed by its OPAQUE
 * session key (the buffer uri — unique even when two roots of a multi-root workspace hold the same
 * workspace-relative path; single-root/legacy hosts key by relPath), plus each key's workspace-relative
 * display path. The keys seed the agent turn's {@link EditSession}; the display paths are what the
 * change-set review shows.
 */
export interface WorkspaceFilesSnapshot {
  /** Current text per session key (buffer uri, or relPath in single-root hosts). */
  files: Record<string, string>;
  /** Workspace-relative display path per key — NOT unique across the roots of a multi-root workspace. */
  displayPath: Record<string, string>;
  /**
   * Each key's owning workspace root token (#1132), when the host can supply it. Optional so a
   * legacy/test snapshot built without it still compiles and behaves as "no root info available" —
   * {@link inferNewFileRoot} and the new-file drift check both treat a missing map the same way.
   */
  rootOf?: Record<string, string>;
}

/**
 * Infer which workspace root a brand-new staged file should be created under (#1132), from the roots
 * of the OTHER staged edits this turn — a new file names no root of its own, but a turn that also
 * revises existing files gives a strong signal of which part of the workspace the model was working
 * in. Collects the distinct roots (via `rootOf`) of every staged edit that is NOT itself new; exactly
 * one distinct root ⇒ that root, zero or several (ambiguous) ⇒ null, so the caller falls back to
 * today's behavior (create under the primary root) rather than guess. `rootOf` absent (the host can't
 * supply root info, or a single-root/legacy snapshot) ⇒ null, same as ambiguous.
 */
export function inferNewFileRoot(staged: StagedEdit[], rootOf: Record<string, string> | undefined): string | null {
  if (!rootOf) return null;
  const roots = new Set<string>();
  for (const edit of staged) {
    if (edit.isNew) continue;
    const root = rootOf[edit.key];
    if (root === undefined) continue;
    roots.add(root);
  }
  return roots.size === 1 ? [...roots][0] : null;
}

export interface AssistantPanelOptions {
  container: HTMLElement;
  /**
   * The app store carrying the `chat` slice (transcript + turn lifecycle, #984). Defaults to the
   * app-wide singleton; tests inject their own `createAppStore()` so panels don't leak conversation
   * state across tests — the same injection pattern as `useAppStore`'s two-argument overload.
   */
  store?: StoreApi<AppState>;
  /** The current editor model + diagnostics, read when a quick action or Explain builds its prompt. */
  getContext: () => AssistantContext | Promise<AssistantContext>;
  /** The current editor selection (the construct to explain), or null when there's nothing useful. */
  getSelection: () => { text: string } | null;
  /** Replace the active editor document with a model (the transcript's "Apply to editor"). */
  onApplyModel: (source: string) => void;
  /** Open Preferences (a transcript notice's "Open Settings" link). */
  onOpenPrefs: () => void;
  /**
   * The per-workspace storage key for the conversation (the folder identity, or the literal
   * 'scratch' in scratch mode), so each opened folder keeps its own transcript across reloads.
   */
  getWorkspaceKey: () => string;
  /**
   * Snapshot the open workspace's .koi files (key→current-text plus key→display-relPath, #472),
   * captured fresh per send: the agent turn's staging session is seeded from it, and an apply re-reads
   * it to detect drift.
   */
  getWorkspaceFiles?: () => WorkspaceFilesSnapshot;
  /**
   * Validate the WHOLE staged workspace once, after a turn that staged writes (desktop MCP
   * `koine_validate`, issue #474); the diagnostics are shown in the change-set panel for pre-apply review.
   */
  validateStaged?: (session: EditSession) => Promise<string>;
  /**
   * Commit an accepted multi-file change set: write each accepted file through the workspace
   * controller (new files under the folder root), then re-validate. Resolves with the relPaths whose
   * write FAILED (empty when all succeeded) so the panel can report a partial apply instead of a
   * false "Applied ✓".
   */
  onApplyChangeSet?: (files: StagedEdit[]) => Promise<{ failed: string[] }>;
  /**
   * The ACP agent session (#2123): a send prompts the selected agent — its updates stream into the
   * transcript, Stop sends `session/cancel`, and its `fs/write_text_file` calls come back staged for the
   * change-set review below.
   */
  acp: AcpChat;
}

export interface AssistantPanel {
  /** Move keyboard focus into the prompt input. */
  focusInput: () => void;
  /**
   * Re-point the panel at the current workspace's conversation when the folder changed: rehydrate the
   * chat slice from storage. A no-op when the workspace key is unchanged, so the host can call it on
   * every tab show without recreating the panel. Deferred until the in-flight request settles when one
   * is streaming (a mid-stream hydrate would swap the transcript out from under the turn being
   * committed — the slice's own no-op is the belt-and-braces half).
   */
  syncWorkspace: () => void;
  /**
   * Explain the current construct (the editor selection, or the whole model when there's none) in
   * plain language — an explanatory turn that does NOT offer to apply anything. For the command palette.
   */
  explainSelection(): void;
}

export function createAssistantChat(opts: AssistantPanelOptions): AssistantPanel {
  // The transcript + turn lifecycle live in the app store's `chat` slice (#984): chat.messages is
  // the conversation for the workspace this panel is pointed at, chat.workspaceKey tracks which one,
  // and chat.status drives the busy treatment. Restored from storage on mount and re-pointed by
  // syncWorkspace() when the folder changes.
  const store = opts.store ?? appStore;
  const chat = () => store.getState().chat;
  store.getState().hydrateChat(opts.getWorkspaceKey(), loadChat(opts.getWorkspaceKey()));

  let aborter: AbortController | null = null;

  // --- ephemeral view state the slice deliberately doesn't carry (never persisted) --------------
  // Each field re-renders AssistantChat as a prop when it changes; the durable conversation renders
  // from the chat slice, to which the components subscribe on their own.
  let notice: TranscriptNotice | null = null;
  let stoppedPartial = false;

  function busy(): boolean {
    return chat().status === 'streaming';
  }

  // The canned quick-action prompts by Composer identity; each is built from FRESH editor context.
  const QUICK_PROMPTS: Record<ComposerQuickAction, (ctx: AssistantContext) => string> = {
    'explain-diagnostics': (ctx) =>
      ctx.diagnostics.length
        ? 'Explain each current diagnostic in plain language and show how to fix it.'
        : 'The model currently compiles with no diagnostics. Point out any latent modeling risks anyway.',
    'suggest-invariants': () =>
      'Suggest domain invariants this model is probably missing, with the Koine syntax to add each.',
    'review-model': () =>
      'Review this model for DDD smells (anemic types, leaked identity, missing aggregates, wrong boundaries) and suggest concrete fixes.',
    'add-aggregate': () =>
      'Propose one additional aggregate that would round out this domain, and give the full updated model.',
  };

  // Drop the trailing-turn ephemera (the notice/error bubble, the "Stopped." marker) — called whenever
  // the transcript moves on: a new send, a workspace swap, Clear conversation. The caller re-renders. Tool cards are NOT ephemera (#1133): they live
  // on their committed message in the chat slice, so a failed follow-up's rollback — which pops only
  // the trailing user message — leaves a previous turn's cards untouched without any help from here.
  function clearTurnEphemera(): void {
    notice = null;
    stoppedPartial = false;
  }

  function focusComposer(): void {
    opts.container.querySelector<HTMLTextAreaElement>('.koi-assistant-input')?.focus();
  }

  // (Re)render AssistantChat with the current ephemeral state. Preact diffs against the previous
  // render, so component state (an open tool card) survives.
  function rerender(): void {
    render(
      createElement(AssistantChat, {
        store,
        onApplyModel: opts.onApplyModel,
        onOpenPrefs: opts.onOpenPrefs,
        notice,
        stoppedPartial,
        onApplyChangeSet: applyChangeSet,
        onDiscardChangeSet: () => store.getState().discardChangeSet(),
        onSend: (draft) => void send(draft, { fromInput: true }),
        onStop: () => aborter?.abort(),
        // The composer's mode select moves only once the agent accepts; a refused switch leaves it be.
        onSetMode: (id: string) => void opts.acp.setMode(id).catch(() => {}),
        onQuickAction: (id) => {
          if (busy()) return;
          void (async () => send(QUICK_PROMPTS[id](await opts.getContext())))();
        },
        onExplain: () => {
          if (busy()) return;
          void runExplain();
        },
        // Forget this workspace's conversation: empty the slice history and drop the stored blob.
        // Refused while a request is in flight (the Composer also disables the button) so it can't
        // race the streaming reply (which would re-persist the half-finished turn after the clear).
        onClear: () => {
          if (busy()) return;
          store.getState().clearChatTranscript();
          clearChat(opts.getWorkspaceKey());
          // The agent's session holds the same conversation: end it, and never resume it (#2229).
          void opts.acp.clear();
          clearTurnEphemera();
          rerender();
        },
      }),
      opts.container,
    );
  }

  // "Explain this construct": an EXPLANATORY turn for a non-coding domain expert — explains the
  // selection (or whole model) in plain language.
  async function runExplain(): Promise<void> {
    if (busy()) return;
    const sel = opts.getSelection();
    const ctx = await opts.getContext();
    await send(buildExplainPrompt(sel?.text ?? null, ctx.source));
  }

  // Whether a workspace sync arrived while a request was streaming; send()'s finally replays it.
  let pendingSync = false;

  // Re-point the panel at the current workspace's conversation when the folder changed. Deferred
  // while a request is in flight: a mid-stream hydrate would swap the slice transcript out from under
  // the in-flight turn, cross-wiring one workspace's transcript into another's storage key. The
  // slice's hydrateChat is itself a no-op while streaming (belt-and-braces); the pendingSync flag is
  // the SCHEDULING half — send()'s finally replays the deferred sync once the turn settles.
  function syncWorkspace(): void {
    if (busy()) {
      pendingSync = true;
      return;
    }
    pendingSync = false;
    const key = opts.getWorkspaceKey();
    if (key === chat().workspaceKey) return;
    store.getState().hydrateChat(key, loadChat(key));
    // The agent session belongs to the folder it was launched in (#2123): end it with the switch.
    void opts.acp.close();
    // The replaced transcript takes its trailing ephemera with it (the imperative rebuild did too).
    clearTurnEphemera();
    rerender();
  }

  // Drift check (#473): has `file`'s LIVE text moved away from the send-time `before` it was staged
  // against? A drifted file must be skipped so a stale full-file body can't clobber newer work.
  // `fresh` is ONE live workspace read taken at apply time, uri-keyed like the send-time snapshot
  // (#472 Task 4): an existing file resolves by the row's OWN key — never a same-relPath twin under
  // another root. `freshPaths` is `fresh.displayPath`'s value set, built ONCE per apply (null iff
  // `fresh` is) so the new-file branch stays O(1) per row instead of rescanning the display map. The
  // slice normalizes an absent send-time text to '' (`before` is always a string).
  function isDrifted(
    file: ChangeSetFileState,
    fresh: WorkspaceFilesSnapshot | null,
    freshPaths: ReadonlySet<string> | null,
  ): boolean {
    if (file.isNew) {
      // A brand-new file's key is synthetic (`new:<relPath>`/`new-in:<root>:<relPath>`) and never
      // appears in the live snapshot: drift iff the path it would CREATE now exists — in a root's
      // display map, or as a raw key in a legacy relPath-keyed host — so a file created since SEND is
      // never clobbered. Absent ⇒ still new ⇒ no drift.
      if (!fresh) return false;
      // #1132: when this row has a CHOSEN destination root and the fresh read can supply root info,
      // scope the check to THAT root — a same-relPath hit under a DIFFERENT root must not block
      // creating this file under its own (two roots may each legitimately want their own events.koi).
      // No target root yet, or the fresh read can't supply root info: fall back to today's any-root check.
      if (file.targetRoot && fresh.rootOf) {
        const rootOf = fresh.rootOf;
        for (const key of Object.keys(rootOf)) {
          if (fresh.displayPath[key] === file.relPath && rootOf[key] === file.targetRoot) return true;
        }
        return false;
      }
      return (freshPaths?.has(file.relPath) ?? false) || file.relPath in fresh.files;
    }
    const cur = fresh?.files[file.key];
    if (cur === undefined) {
      // The buffer isn't currently readable (closed/removed): safe only if there was nothing to
      // overwrite (base empty); otherwise we can't confirm the target is still the reviewed text → warn.
      return file.before !== '';
    }
    // An existing modification: drift iff the live text differs from the reviewed `before`.
    return cur !== file.before;
  }

  // Apply the change set under review (#984's state machine renders it; this owns the EFFECT): a
  // LIVE workspace read partitions the accepted files into drifted (warned + skipped, #473) and clean;
  // only the clean subset is written via the host, and the settle dispatches walk the slice —
  // beginChangeSetApply → resolveChangeSetApply / rejectChangeSetApply (#633) — with the stale-set
  // guards keeping a late settle from un-retiring a superseded set (#684). The host still COMPOSES the
  // wording (the clean count, the skip notices) but rides it into the live region entirely through the
  // slice's phase `note` (#1136) — the panel is a pure consumer of `chat.changeSet.phase`, no side
  // channel, no `forId` staleness match (the phase transitions themselves are already keyed to the
  // right set by the store's own guards).
  function applyChangeSet(_accepted: readonly ChangeSetFileState[]): void {
    // Belt-and-braces re-entrancy guard alongside the disabled button: only the CURRENT set, still
    // under review, can be applied — 'applying' (in flight) and the terminal phases bail here.
    const cs = store.getState().chat.changeSet;
    if (!cs || cs.phase.kind !== 'reviewing') return;
    const id = cs.id;
    // Derive the accepted list from the STORE the guard just read — never from the panel's render-time
    // argument (`_accepted` stays in the onApply signature but a stale render must not pick the files).
    const list = cs.files.filter((f) => f.accepted);
    if (!list.length) return;

    // Partition the accepted files against a LIVE read taken NOW (#473): a file the user edited while
    // the turn ran (drift) is warned + skipped; only the clean subset is written. The send-time `before`
    // still backs the REVIEWED diff — drift is judged against the current text at apply time. Detection
    // stays here in the host; the RESULT goes through the slice, whose state warns the rows (by key).
    // One pass over the rows, with the display-path set built once for the new-file drift branch.
    const fresh = opts.getWorkspaceFiles?.() ?? null;
    const freshPaths = fresh ? new Set(Object.values(fresh.displayPath)) : null;
    const drifted: ChangeSetFileState[] = [];
    const clean: ChangeSetFileState[] = [];
    for (const f of list) (isDrifted(f, fresh, freshPaths) ? drifted : clean).push(f);
    if (drifted.length) store.getState().markChangeSetDrift(drifted.map((f) => f.key));

    if (!clean.length) {
      // Everything selected drifted: write nothing (beginChangeSetApply is never dispatched — the
      // phase stays reviewing, so Apply stays usable for a fresh review), keep the panel open with
      // the warnings and announce why in the live region.
      store
        .getState()
        .noteChangeSetReview(
          `${drifted.length} ${files(drifted.length)} changed since ` +
            `${drifted.length === 1 ? 'it was' : 'they were'} proposed; nothing was applied. ` +
            `Send again for a fresh proposal.`,
        );
      return;
    }

    const skipped = drifted.length
      ? ` Skipped ${drifted.length} that changed since ${drifted.length === 1 ? 'it was' : 'they were'} proposed.`
      : '';
    // reviewing → applying; the phase guards the in-flight window and snapshots the clean count for the
    // truthful terminal label (#1136). Announce the skip synchronously (drift detection is synchronous)
    // so the warning is visible the instant Apply is clicked; the async result below refines it to the
    // final "Applied N" message.
    store
      .getState()
      .beginChangeSetApply(
        clean.length,
        drifted.length ? `Applying ${clean.length} clean ${files(clean.length)}.${skipped}` : undefined,
      );
    // Address each write by the row's OWN opaque key (#472 Task 4): the rows carry the staged edit's
    // key end-to-end through the review, so a revision applies to exactly the buffer it was staged
    // from — even when several roots share the relPath — and a brand-new file keeps the `new:<relPath>`
    // key it was staged under. The row's DISPLAY label rides in the relPath slot as the failure
    // report's name, so a partial apply names the exact twin (a bare colliding relPath could mean
    // either root); the write itself never reads it.
    // A new-file row with a RESOLVED destination root (#1132 — inferred at stage time, or a later
    // explicit pick) mints a `new-in:<root>:<relPath>` key so the host creates it under that root
    // instead of always the primary one; an existing-file row, or a new file with no resolved root,
    // keeps its original key exactly as before.
    const payload: StagedEdit[] = clean.map((f) => ({
      key: f.isNew && f.targetRoot ? newFileKeyInRoot(f.targetRoot, f.relPath) : f.key,
      relPath: f.display,
      body: f.body,
      isNew: f.isNew,
    }));
    void Promise.resolve(opts.onApplyChangeSet?.(payload) ?? { failed: [] as string[] })
      .then((result) => {
        // A set superseded or replaced WHILE this apply was in flight is terminal (#684): a late settle
        // must not un-retire it — the slice would no-op the dispatch anyway, and bailing here keeps the
        // status live region from overwriting the "superseded" notice. Covers { failed } and success.
        const cur = store.getState().chat.changeSet;
        if (!cur || cur.id !== id || cur.phase.kind !== 'applying') return;
        if (result.failed.length) {
          // Partial/total failure: back to reviewing (no false "Applied ✓") with Apply re-opened by the
          // phase, and report exactly which files didn't write so the user can retry the checked set.
          const wrote = clean.length - result.failed.length;
          store.getState().resolveChangeSetApply({
            failed: result.failed,
            note:
              `${wrote ? `Applied ${wrote} ${files(wrote)}; ` : ''}` +
              `couldn't write ${result.failed.length}: ${result.failed.join(', ')}. Re-apply to retry.` +
              skipped,
          });
          return;
        }
        // Success: terminal applied — the phase locks the review (checkboxes disabled so a later
        // toggle can't trigger a second write), flips Apply to "Applied ✓", and drops Discard.
        store
          .getState()
          .resolveChangeSetApply({ failed: [], note: `Applied ${clean.length} ${files(clean.length)}.${skipped}` });
      })
      .catch((e) => {
        // A set superseded mid-apply stays terminal (#684): a late rejection must not re-enable Apply
        // or replace the "superseded" notice with an "Apply failed" one that invites a retry on a
        // retired change set.
        const cur = store.getState().chat.changeSet;
        if (!cur || cur.id !== id || cur.phase.kind !== 'applying') return;
        // onApply REJECTED (#633): applyFileEdit only turns disk-write errors into a { failed } result;
        // an un-guarded throw from a non-disk op (renderer/LSP sync, dirty refresh, saved-callback)
        // escapes as a rejection. rejectChangeSetApply releases the in-flight lock back to reviewing
        // (re-opening Apply for a retry of the still-checked set) and stores the error as the reviewing
        // phase's own note (#1136 — no duplicate side-channel note to keep in sync) so the failure is
        // announced and recoverable.
        store.getState().rejectChangeSetApply(`Apply failed: ${String(e)}${skipped}`);
      });
  }

  // Stage an agent turn's fs writes (#2123) for per-file review BEFORE any disk write.
  function stageEdits(
    editSession: EditSession,
    snapshot: WorkspaceFilesSnapshot | null,
    stagedDiagnostics: string | null,
  ): void {
    // Stage the set in the chat slice (#984): the state machine owns accepted/drift/phase — a
    // later send supersedes it via invalidateChangeSet, and the declarative ChangeSetPanel is
    // its consumer. The slice's rows resolve their send-time text by the staged edit's KEY
    // (`before[f.key]`, #472 Task 4), so the key-keyed snapshot feeds the before map directly —
    // two roots staging the SAME relPath keep their own entries (a new file's minted key has no
    // snapshot entry, so its before stays the slice default '').
    const before: Record<string, string> = {};
    for (const edit of editSession.staged()) {
      const sendTime = snapshot?.files[edit.key];
      if (sendTime !== undefined) before[edit.key] = sendTime;
    }
    // Carry the display labels onto the staged rows — the per-session index that disambiguates
    // colliding relPaths across roots (buildDisplayIndex, #472). Row order is STAGE order, which for colliding twins can be the
    // OPPOSITE of the index's session order; a label re-derived from row order would swap them.
    const displayFor = buildDisplayIndex(editSession).displayFor;
    const display: Record<string, string> = {};
    for (const edit of editSession.staged()) {
      const label = displayFor.get(edit.key);
      if (label !== undefined) display[edit.key] = label;
    }
    // Infer a destination root for every brand-new file from the roots of this turn's OTHER staged
    // (existing-file) edits (#1132): computed ONCE per turn — exactly one distinct root among them
    // resolves every new-file row to it; ambiguous/none leaves them at the slice's default null,
    // which is also correct (today's create-under-primary-root behavior, until a later explicit pick).
    // An ACP write already names its root in its `new-in:` key (#2123): that root wins over inference.
    const inferredRoot = inferNewFileRoot(editSession.staged(), snapshot?.rootOf);
    const targetRoots: Record<string, string> = {};
    for (const edit of editSession.staged()) {
      const root = edit.isNew ? (parseNewFileKey(edit.key)?.root ?? inferredRoot) : null;
      if (root) targetRoots[edit.key] = root;
    }
    store.getState().stageChangeSet(editSession.staged(), before, stagedDiagnostics, display, targetRoots);
    rerender();
  }

  // The once-per-turn whole-staged-workspace validation (issue #474). A failure must NOT sink a turn the
  // agent already finished: it becomes a diagnostics note, and the staged files stay reviewable.
  async function validateStaged(edits: EditSession): Promise<string | null> {
    if (!opts.validateStaged) return null;
    try {
      return await opts.validateStaged(edits);
    } catch (e) {
      return `ok: false — could not validate the staged workspace: ${e instanceof Error ? e.message : String(e)}`;
    }
  }

  async function send(text: string, sendOpts?: { fromInput?: boolean }): Promise<void> {
    // Whether the prompt came from the composer (Send button / Ctrl+Enter). Quick actions and
    // Explain pass their own built prompt, so they must not clear — or, on rollback, overwrite —
    // a draft the user typed but hasn't sent.
    const fromInput = sendOpts?.fromInput ?? false;
    const prompt = text.trim();
    if (!prompt || busy()) return;

    // #473: a new turn supersedes any still-un-applied change set from a prior turn — its staged bodies
    // were computed against an older workspace snapshot, so retire it (disable Apply + accept checkboxes,
    // announce "superseded") rather than let a late click clobber everything done since. The slice
    // no-ops on a terminal set (an "Applied ✓" survives, #473) and on none at all.
    store.getState().invalidateChangeSet('superseded');

    // Re-point at the CURRENT workspace before this turn touches history: the folder can switch in
    // place while the AI rail stays visible (the host only calls syncWorkspace on tab re-show), and
    // this turn must never be pushed onto the previous folder's transcript.
    syncWorkspace();

    // The transcript moves on: the prior turn's trailing ephemera (a notice, a Stopped marker) must
    // not annotate this turn's bubbles.
    clearTurnEphemera();
    rerender();

    if (fromInput) store.getState().setChatDraft('');
    store.getState().appendChatMessage({ role: 'user', content: prompt });

    // Acquire the busy lock synchronously — BEFORE the first await — so a second rapid send (Enter
    // twice, or Enter then a quick action) can't slip past the busy() guard while the agent starts:
    // startChatTurn flips chat.status to 'streaming', which is what busy() reads. Capture the
    // workspace key now, so a folder switch mid-stream can't persist this turn under the wrong
    // workspace; the transcript needs no capture — hydrateChat is a no-op while streaming, so the
    // slice transcript can't be swapped out from under the in-flight turn.
    aborter = new AbortController();
    store.getState().startChatTurn();
    const workspaceKey = opts.getWorkspaceKey();
    // Commit a finished assistant turn to history + storage under the captured key. An agent edits
    // through fs writes (#2123), so its replies never offer "Apply to editor" — live, stopped or
    // replayed. `commitChatTurn` (#1133) appends the message — carrying the live turn's settled tool
    // cards, if any — AND clears the ephemeral turn in ONE store transition, so no subscriber ever sees
    // the committed bubble without its cards.
    const commitAssistantTurn = (content: string): void => {
      const turn: ChatMessage = { role: 'assistant', content, offerApply: false };
      store.getState().commitChatTurn(turn);
      saveChat(workspaceKey, [...chat().messages]);
      rerender();
    };
    let full = '';
    try {
      // ponytail: one store set() per agent update; coalesce per animation frame if a long stream lags.
      const snapshot = opts.getWorkspaceFiles?.() ?? { files: {}, displayPath: {} };
      const edits = await opts.acp.prompt(prompt, {
        snapshot,
        signal: aborter.signal,
        onUpdate: (u) => store.getState().updateChatTurn((t) => applySessionUpdate(t, u)),
        // A resumed session's replay is the agent's own record: it replaces the local copy (#2229).
        onHistory: (history) => store.getState().replaceChatHistory(history),
        requestPermission: permissionPromptHandler(
          opts.container.querySelector<HTMLElement>(`.${PERMISSION_HOST_CLASS}`) ?? opts.container,
        ),
      });
      full = (chat().turn?.text ?? '').trimEnd();
      // A stopped turn resolves `cancelled` agent-side: settle it through the abort path below.
      if (aborter.signal.aborted) throw new Error('stopped');
      commitAssistantTurn(full);
      if (edits.staged().length > 0) stageEdits(edits, snapshot, await validateStaged(edits));
    } catch (e) {
      // Keep the stored history in lock-step with the transcript on both failure paths.
      const aborted = aborter?.signal.aborted ?? false;
      if (aborted && full.trim()) {
        // Stopped mid-stream with usable output: commit the (user, partial-assistant) pair so the
        // visible reply and the history agree, and mark the bubble with the ephemeral "Stopped." note.
        commitAssistantTurn(full);
        stoppedPartial = true;
        rerender();
      } else {
        // Aborted with nothing, or a real error: roll the whole turn back from BOTH history and the
        // ephemeral turn (no dangling user turn or orphaned tool cards), and restore the prompt to retry.
        store.getState().abortChatTurn({ rollbackUserTurn: true });
        // Restore the prompt for a retry only when it came from the composer; a quick action's canned
        // prompt must not overwrite a draft the user typed but hasn't sent.
        if (fromInput) store.getState().setChatDraft(prompt);
        if (aborted) {
          notice = { kind: 'error', text: 'Stopped.' };
        } else {
          const raw = e instanceof Error ? e.message : String(e);
          // Extract the human "message" from any JSON error body rather than dumping the whole blob.
          const jsonMsg = raw.match(/"message"\s*:\s*"([^"]+)"/)?.[1];
          notice = { kind: 'error', text: e instanceof AgentStartError ? raw : 'Request failed: ' + (jsonMsg ?? raw) };
        }
        rerender();
      }
    } finally {
      aborter = null;
      // Close the turn's busy window exactly where the old `aborter = null` unlock sat: a turn that
      // completed (or aborted with a usable partial) settles streaming → idle here; the rollback
      // path already left 'error' via abortChatTurn, which must not be clobbered back to idle.
      if (chat().status === 'streaming') store.getState().finishChatTurn();
      // Replay a workspace sync that arrived mid-stream, now that the transcript is quiescent.
      if (pendingSync) syncWorkspace();
      // Flush the settle synchronously BEFORE focusing: the Composer's `disabled={busy}` update via
      // its own store subscription is deferred (Preact batches the hook flush), so focus() would hit
      // a still-disabled textarea and no-op. render() is synchronous and the children re-read the
      // store during render, so the textarea is enabled by the time focus runs.
      rerender();
      focusComposer();
    }
  }

  opts.container.classList.add('koi-assistant');
  // Start from a clean host node (panelHost hands us a fresh mount, but a re-created panel must not
  // leave stale non-Preact content behind for render() to contend with).
  opts.container.replaceChildren();
  rerender();

  return {
    focusInput() {
      focusComposer();
    },
    syncWorkspace,
    explainSelection() {
      void runExplain();
    },
  };
}
