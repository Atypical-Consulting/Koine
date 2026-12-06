import type { TargetedDragEvent, TargetedEvent, TargetedKeyboardEvent, TargetedMouseEvent } from 'preact';
import { useEffect, useLayoutEffect, useMemo, useRef, useState } from 'preact/hooks';
import type { ComponentChildren, JSX } from 'preact';
import type { StoreApi } from 'zustand/vanilla';
import type { FsEntry } from '@/host';
import type { ExplorerCallbacks, ExplorerRootGroup } from '@/shell/explorer';
import {
  analyze,
  findFileForContext,
  flattenVisible,
  indexEntries,
  invalidSegment,
  koiStem,
  parentDirOf,
  parentMapOf,
  scopeMatchOf,
} from '@/shell/explorerModel';
import { ExplorerItem, INVALID_NAME_TITLE, ItemIcon } from '@/shell/ExplorerItem';
import { handleTreeKeydown, type RovingTreeNav } from '@/shell/rovingTreeNav';
import { appStore, type AppState } from '@/store/index';
import { useAppStore } from '@/store/hooks';
import { useEditableField } from '@/shared/useEditableField';
import {
  createFloatingMenu,
  createModal,
  type FloatingMenu,
  type FloatingMenuItem,
  type ModalHandle,
} from '@atypical/koine-ui';

// The workspace explorer as a keyed Preact component tree (#989 task 2, corrected in the task-2a
// follow-up). This is the Preact counterpart of `createExplorer()` in explorer.ts, which stays untouched
// (and mounted) until the facade swap (#989 task 8) — ExplorerPanel is purely additive today.
//
// STRUCTURE (task-2a): a directory's children render as a nested `<ExplorerItem>` tree — a
// `<ul class="explorer-children" role="group">` DIRECTLY inside the directory's own `<li>` — via the
// recursive `renderEntry()` below, not a flat `aria-level`-only row list. All roots share ONE
// `<ul class="explorer-tree" role="tree" aria-label="Workspace files">`; a 2+-root workspace wraps each
// root's entries in one `.explorer-group[data-root]` `<li role="treeitem">` that is itself a direct child
// of that single tree (see `renderGroupWrapper()` for why `role="treeitem"` — not explorer.ts's
// `role="none"`, and NOT `role="group"` either — is what actually keeps this axe-clean). Single-root has
// no wrapper at all — entries are direct tree children.
//
// Row visibility/filtering is delegated to explorerModel.ts's pure `analyze()` (extracted verbatim from
// explorer.ts's internal analyze() in task 1) exactly as task 2 wired it: `analyze()` supplies the
// filter-match count and the per-token `visible` set that `renderEntry()` consults while walking each
// group's entries (the "matched-dir-reveals-subtree"/"dir-counted-in-matches" rules live there).
// `flattenVisible()` is still used, but only for the empty/no-match row COUNT (its flat shape is
// irrelevant there — counting doesn't care about nesting). Each row renders as a keyed `ExplorerItem`;
// unrelated rows keep their DOM identity across a re-render — see ExplorerPanel.test.tsx's keyed-identity
// test, the assertion the rest of the #989 arc leans on to retire explorer.ts's re-render-deferral
// machinery.
//
// KEYBOARD NAV (#989 task 3): one delegated `onKeyDown` on the shared `ul[role="tree"]` — see
// `onTreeKeyDown` below — routed through the SAME shared WAI-ARIA roving-tabindex router
// (`shell/rovingTreeNav.ts`'s `handleTreeKeydown`, #1105) that explorer.ts's old per-row `rowNav` used,
// so ArrowUp/Down/Left/Right and Enter behave identically to the pre-migration explorer. `focusedToken`
// is Preact state; `ExplorerItem`'s `tabIndex` is a pure function of it (`token === focusedToken`), not
// an imperative DOM sweep. There are NO per-row keydown listeners — a nested row's keydown simply bubbles
// to the one handler on `ul[role="tree"]`, which is what makes the old "double-fire through nested
// treeitem ancestors" bug (and its `stopPropagation` workaround) structurally impossible here.
//
// NOT in this task: the "…" per-row context-menu trigger.
//
// ACTIVE-CONTEXT SCOPE EMPHASIS (ADR 0009 / #1188, #989 gap-fill): the `activeContext` prop (default
// `null`) drives a per-FILE-row `is-scoped`/`dim` class exactly as explorer.ts's `setActiveContext` +
// its private `analyze()`'s `scopeMatch` + `buildItem`'s emphasis application do — ported here as pure
// helpers in explorerModel.ts (`koiStem`, `scopeMatchOf`) rather than widening that module's own
// `analyze()` (whose current `ExplorerAnalysis` shape the other #989 tasks above already depend on).
// `normalizedContext` (below) mirrors `setActiveContext`'s own normalization (trim + lowercase, empty
// string → `null`) so a caller can pass the raw, as-typed scope value. `scopeMatch` gates the whole
// thing: a scope naming no present `.koi` file is a genuine no-op (nothing dimmed), not a whole-tree
// dim. Per row (`renderEntry` below): directories and non-`.koi` files never get either class; the
// `.koi` file whose stem equals the active scope gets `is-scoped`; every OTHER context's `.koi` file
// gets `dim` UNLESS it's the currently active/open file (`active`, already computed per-row below for
// `ExplorerItem`'s own `active` prop) — the open file is never dimmed, matching explorer.ts exactly.
//
// STORE-BACKED FILTER + COLLAPSED STATE (#989 task 7): the filter query and the collapsed-directories set
// live in the app's Zustand `uiChrome` slice (`explorerFilter`/`explorerCollapsed` +
// `setExplorerFilter`/`toggleExplorerCollapsed`/`setExplorerCollapsedMany`/`expandExplorerTokens`) —
// exactly the same rationale, and the same shape, as `outlineFilter` (the syntax-outline panel's
// precedent): a workspace reload unmounts + remounts `ExplorerPanel`, which would otherwise wipe a
// component-local query/collapsed-set mid-task. `store` is injectable (defaults to the singleton
// `appStore`) so tests/stories can isolate their own state, mirroring `GlossaryPanel`'s `{ store }` prop.
// The store field is a plain `readonly string[]` (a serializable-shaped value, not a `Set`); this
// component converts it to a `Set` locally (`collapsed`, via `useMemo`) wherever `Set` operations are more
// convenient — the store itself never holds a `Set`. The debounced `filterText` (trimmed + lowercased,
// used for matching/highlighting) stays local `useState`, now keyed off the store's `explorerFilter`
// instead of a local `filterInput` — only the raw, as-typed query needs to survive a remount; the debounced
// derived value is cheap to recompute fresh on mount.
//
// CONTEXT MENUS + DELETE CONFIRM (#989 task 4): right-click a row, the `ContextMenu` key on a focused
// row, or right-click the tree's empty background all open a `createFloatingMenu` (row: New File/New
// Folder/Rename/Duplicate/Delete; background: New File/New Folder only) — see `openRowMenu`/
// `openRootMenu` below. Delete (menu item OR the `Delete` key) runs `confirmDelete`, a `createModal`-based
// in-pane confirm. BOTH overlays are the SAME imperative `@atypical/koine-ui` primitives explorer.ts uses
// (`createFloatingMenu`/`createModal`), NOT reimplemented as JSX — they mount on `document.body`, built
// once per `ExplorerPanel` instance in the mount effect below and torn down on unmount, so a re-render can
// never touch (or need to defer for) them; there is no `interactionOpen()`/`pendingRender`/
// `flushPendingRender()` machinery here, unlike explorer.ts.
//
// INLINE CREATE/RENAME (#989 task 5): New File/New Folder/Rename/F2 open a CONTROLLED, keyed `<input>` —
// `editing` state (below) drives a create-row (`renderCreateRow`) or a rename swapped into the target
// row (`ExplorerItem`'s `renaming` prop) — instead of explorer.ts's imperative DOM-insert-an-`<input>`
// technique. This is the structural point of the whole #989 migration: because the row is a KEYED Preact
// element (`key={entry.token}`), a re-render that happens mid-edit (e.g. a diagnostics push changing an
// unrelated file's badge count) reconciles onto the SAME `<input>` DOM node rather than tearing it down —
// see ExplorerPanel.test.tsx's "survives a changed re-render mid-edit" test. explorer.ts needed a whole
// `renaming`/`creating` flag pair plus `flushPendingRender()` to defend against exactly this; here there
// is nothing to defend, because keyed reconciliation makes the tear-down structurally impossible. The
// commit/cancel/invalid-mark lifecycle is owned by the shared `useEditableField` primitive in transient-
// session mode (#1385/#1396 — see the call below): it ports explorer.ts's `wireInlineEdit` semantics 1:1
// (Enter commits a valid name, Escape cancels, blur commits-or-cancels, an invalid name stays open) plus
// the `input.isConnected` blur guard. The create input runs UNCONTROLLED off the hook's `ref`/
// `defaultValue`; the rename input (rendered by `ExplorerItem`) stays CONTROLLED, keeping its `editValue`.
//
// DRAG-AND-DROP MOVE (#989 task 6): every row is draggable AND a drop target - a directory accepts a drop
// INTO itself, a file routes to its own containing directory (so a drop onto a file row is never a dead
// zone), and the tree's empty background drops to the PRIMARY root. Per-row handlers
// (`onRowDragStart`/`onRowDragOver`/`onRowDrop`/`endDrag`) are built inside `renderEntry` below; the
// tree-background equivalents (`onTreeDragOver`/`onTreeDragLeave`/`onTreeDrop`) are wired on the shared
// `ul[role="tree"]`. THE STRUCTURAL POINT of this task: drop validity (`canDropTo` below) is checked via
// DATA ancestry - `parentMap` (explorerModel.ts's `parentMapOf`, already computed above for ArrowLeft) -
// never `Element.contains()`, which is how explorer.ts's `wireDrag`/`canDropTo` do it. explorer.ts NEEDS
// DOM containment because its rebuild-based render would otherwise detach the dragged `<li>` mid-drag and
// invalidate any cached ancestry - which is exactly why it also needs `flushPendingRender()` to defer any
// re-render for the drag's whole lifetime. Here a mid-drag re-render (e.g. a diagnostics push) just runs
// normally: the dragged row is still the SAME keyed `<li key={token}>`, so its DOM identity survives by
// construction, and `parentMap` is recomputed fresh off the current `groups` on every render regardless -
// there is nothing to defend and nothing to defer (see ExplorerPanel.test.tsx's mid-drag re-render test,
// strictly stronger than explorer.test.ts's own parity test since it changes real data, not just re-runs
// an identical render). `.is-dragging`/`.is-drop-target`/`.is-drop-root` are preserved verbatim
// (`_explorer.scss` styles them); a row mid-rename/mid-create (`editing` state, not a DOM query for
// `.explorer-rename`) suppresses its own `dragstart`, since its input owns its own native text-drag.
export interface ExplorerPanelProps {
  cb: ExplorerCallbacks;
  groups: ExplorerRootGroup[];
  /** The app store the filter query + collapsed-directories set are read from/written to (#989 task 7) —
   *  defaults to the singleton `appStore`. Tests/stories inject their own `createAppStore()` so state
   *  doesn't leak between cases (mirrors `GlossaryPanel`'s `{ store }` prop). */
  store?: StoreApi<AppState>;
  /**
   * The active bounded-context scope (ADR 0009 / #1188) — see the file-header note above. Accepted in
   * any case/with surrounding whitespace (normalized internally, mirroring explorer.ts's
   * `setActiveContext`); pass `null` (the default) for the *All contexts* view, which clears all
   * emphasis.
   */
  activeContext?: string | null;
  /**
   * A "Reveal in Files" request (#453, #989 task 8) — bump `seq` (even for a repeat `context`) to
   * re-trigger the reveal effect below; a plain string wouldn't detect revealing the SAME context
   * twice in a row. `createExplorer()`'s facade is the sole producer: it resolves `context` via
   * `explorerModel.findFileForContext` BEFORE bumping, so a miss (no matching `.koi`) never reaches
   * here — a silent no-op, mirroring explorer.ts's old `revealByContext`. `null`/omitted (the default)
   * is "no pending reveal".
   */
  reveal?: { context: string; seq: number } | null;
}

// The one inline-edit session that can be open at a time (#989 task 5) — replaces task 4's placeholder
// `PendingEdit` (which only recorded a routing target for test observability, since no input rendered
// yet). `create`'s `parent` is the New File/Folder target dir token (or a workspace root token for a
// top-level create); `rename`'s `token` is the renamed entry's own token. `null` when no edit is open —
// `beginCreate`/`startRename` both no-op if one already is (mirrors explorer.ts's
// `if (creating || renaming) return;` / `if (row.querySelector('.explorer-rename')) return;` guards:
// only one inline edit is ever in flight).
type EditingState = { kind: 'create'; parent: string; entryKind: 'file' | 'dir' } | { kind: 'rename'; token: string } | null;

// The delete-confirm dialog's imperative handle — one `createModal()` instance reused across every
// delete (its title/message/OK-label are rewritten per call), mirroring explorer.ts's
// ensureConfirmModal()/confirmModal/confirmTitleEl/confirmMsgEl/confirmOkBtn/confirmResolve exactly,
// just bundled into one object instead of five module-scoped `let`s (there's one of these per
// `ExplorerPanel` instance, not one for the whole module). `.explorer-confirm-btn` /
// `.explorer-confirm-btn-danger` are preserved verbatim — explorer.test.ts's parity assertions and this
// panel's own tests both query them.
interface ConfirmHandle {
  modal: ModalHandle;
  titleEl: HTMLElement | null;
  msgEl: HTMLParagraphElement;
  okBtn: HTMLButtonElement;
  /** The in-flight `openConfirm()` caller's resolver, or `null` when no confirm is pending. */
  resolve: ((ok: boolean) => void) | null;
}

// Build the confirm-dialog chrome once atop the shared `createModal()` engine — same engine, same
// `.explorer-confirm-btn`/`.explorer-confirm-btn-danger` classes, same Cancel/OK wiring and dismissal
// semantics (Esc / backdrop / ✕ all resolve `false` via `onClose`) as explorer.ts's
// ensureConfirmModal()/settleConfirm()/resolveConfirm(). No `flushPendingRender()` call anywhere here —
// that machinery doesn't exist in this component (see the file-header note on why).
function buildConfirmHandle(): ConfirmHandle {
  const modal = createModal({ title: 'Confirm', ariaLabel: 'Confirm' });
  const titleEl = modal.backdrop.querySelector<HTMLElement>('.koi-modal-title');
  const msgEl = document.createElement('p');
  msgEl.className = 'explorer-confirm-msg';
  modal.body.appendChild(msgEl);

  const cancelBtn = document.createElement('button');
  cancelBtn.type = 'button';
  cancelBtn.className = 'explorer-confirm-btn';
  cancelBtn.textContent = 'Cancel';
  const okBtn = document.createElement('button');
  okBtn.type = 'button';
  okBtn.className = 'explorer-confirm-btn explorer-confirm-btn-danger';
  modal.footer.append(cancelBtn, okBtn);

  const handle: ConfirmHandle = { modal, titleEl, msgEl, okBtn, resolve: null };
  const settle = (ok: boolean): void => {
    const resolve = handle.resolve;
    handle.resolve = null;
    resolve?.(ok);
  };
  cancelBtn.addEventListener('click', () => {
    settle(false);
    modal.close();
  });
  okBtn.addEventListener('click', () => {
    settle(true);
    modal.close();
  });
  // Esc / backdrop / ✕ all route through createModal's own dismissal paths → its onClose hook: resolve
  // false (a no-op if Cancel/OK already settled the promise, since `handle.resolve` is already null).
  modal.onClose(() => settle(false));
  // The danger action gets default focus on open (createModal itself focuses the ✕ close button), so a
  // reflexive Enter still lands on OK — matching explorer.ts's own confirmOkBtn?.focus() right after
  // modal.open(). Registered once here (rather than at every call site) so it always applies.
  modal.onOpen(() => okBtn.focus());
  return handle;
}

export function ExplorerPanel(props: ExplorerPanelProps): JSX.Element {
  const { cb, groups, activeContext = null, reveal = null } = props;
  const store = props.store ?? appStore;
  // ADR-0009 scope emphasis (see the file-header note above): normalize the raw prop exactly as
  // explorer.ts's `setActiveContext` does (trim + lowercase, empty string → `null`), then gate the
  // whole feature on `scopeMatchOf` so a scope naming no present `.koi` file is a genuine no-op.
  const normalizedContext = useMemo(() => {
    const trimmed = activeContext?.trim().toLowerCase() ?? '';
    return trimmed === '' ? null : trimmed;
  }, [activeContext]);
  const scopeMatch = useMemo(
    () => normalizedContext !== null && scopeMatchOf(groups, normalizedContext),
    [groups, normalizedContext],
  );
  // The filter query + collapsed-directories set (#989 task 7) — read from / written to the injected
  // store's `uiChrome` slice (see the file-header note above). `useAppStore(store, selector)` subscribes
  // this component to exactly these slices, so an unrelated store change never re-renders this panel.
  const explorerFilter = useAppStore(store, (s) => s.explorerFilter);
  const setExplorerFilter = useAppStore(store, (s) => s.setExplorerFilter);
  const explorerCollapsedTokens = useAppStore(store, (s) => s.explorerCollapsed);
  const toggleExplorerCollapsed = useAppStore(store, (s) => s.toggleExplorerCollapsed);
  const setExplorerCollapsedMany = useAppStore(store, (s) => s.setExplorerCollapsedMany);
  const expandExplorerTokens = useAppStore(store, (s) => s.expandExplorerTokens);
  // The `Set` view of the store's collapsed-tokens array — `Set` operations (`.has()`) are far more
  // convenient than `Array.prototype.includes()` throughout the rest of this component; the store itself
  // stays a plain, serializable `readonly string[]` (see the file-header note above).
  const collapsed = useMemo(() => new Set(explorerCollapsedTokens), [explorerCollapsedTokens]);
  // The debounced, trimmed+lowercased filter text used for matching/highlighting — still local state (only
  // the raw `explorerFilter` needs to survive a remount; this derived value is cheap to recompute fresh).
  // Lazily seeded from whatever `explorerFilter` already holds at mount time (e.g. a value the store
  // retained across a remount), so a seeded filter takes effect immediately rather than waiting out the
  // debounce below.
  const [filterText, setFilterText] = useState(() => explorerFilter.trim().toLowerCase());
  // Hoisted above its first (#989 task 8) use — the reveal effects below need it, and the pre-existing
  // uses further down (renderEntry et al.) are unaffected by the earlier position.
  const filtering = filterText !== '';
  // The lone WAI-ARIA roving tab stop's token (#989 task 3) — `null` until the tree has been focused at
  // least once, in which case the first visible row is the default tab stop (see `effectiveFocusedToken`).
  const [focusedToken, setFocusedToken] = useState<string | null>(null);
  const treeRef = useRef<HTMLUListElement>(null);

  // The one open inline create/rename session (#989 task 5) — see {@link EditingState}. `editValue`/
  // `editInvalid` are SEPARATE state (not nested in `editing`) so a keystroke never touches the `editing`
  // reference — it changes only twice per edit (start, end), letting a mid-edit re-render leave the same
  // `<input>` DOM node mounted (see the file-header note above). `editValue` backs ONLY the CONTROLLED
  // rename input (`ExplorerItem` binds `value=`); the create input runs UNCONTROLLED off the shared hook's
  // `ref`/`defaultValue` (see the `useEditableField` call below) and reads no value state. `editInvalid`
  // (the invalid-name mark) is shared by both inputs and clears on the next keystroke.
  const [editing, setEditing] = useState<EditingState>(null);
  const [editValue, setEditValue] = useState('');
  const [editInvalid, setEditInvalid] = useState(false);

  // Debounce the filter — 110ms, mirroring explorer.ts's `setTimeout(applyFilter, 110)` — so each
  // keystroke doesn't re-derive visibility/highlighting for the whole tree. Keyed off the store's
  // `explorerFilter` (#989 task 7) rather than a local `filterInput` — the raw query itself now lives in
  // the store (see the file-header note above).
  useEffect(() => {
    const id = setTimeout(() => setFilterText(explorerFilter.trim().toLowerCase()), 110);
    return () => clearTimeout(id);
  }, [explorerFilter]);

  // The row/root context menu and the delete-confirm dialog (#989 task 4) — the SAME imperative
  // `createFloatingMenu`/`createModal` overlay primitives explorer.ts uses, not a JSX reimplementation.
  // Both mount on `document.body`, OUTSIDE this component's own tree, so a Preact re-render can never
  // touch (or need to defer for) them — hence no `interactionOpen()`/`pendingRender`/
  // `flushPendingRender()` plumbing here, unlike explorer.ts. Built once per `ExplorerPanel` instance in
  // this mount effect and torn down on unmount: the floating menu's own `close(false)` already removes
  // its DOM node, but `createModal`'s backdrop has no such teardown of its own (it only hides on close),
  // so the cleanup below removes it explicitly — otherwise a remounted panel (e.g. across tests, or a
  // Storybook control change) would leave a stale, empty `.koi-modal-backdrop` sitting in `document.body`
  // forever, and a later `document.querySelector('.explorer-confirm-btn-danger')` could resolve to the
  // WRONG (stale) instance's button instead of the live one.
  const ctxMenuRef = useRef<FloatingMenu | null>(null);
  const confirmRef = useRef<ConfirmHandle | null>(null);
  useEffect(() => {
    ctxMenuRef.current = createFloatingMenu({
      menuClass: 'explorer-menu',
      itemClass: 'explorer-menu-item',
      markTriggerExpanded: false,
      guardTriggerSubtree: false,
      refocusTriggerOnActivate: true,
    });
    confirmRef.current = buildConfirmHandle();
    return () => {
      ctxMenuRef.current?.close(false);
      ctxMenuRef.current = null;
      confirmRef.current?.modal.close();
      confirmRef.current?.modal.backdrop.remove();
      confirmRef.current = null;
    };
  }, []);

  // matchCount (the filter-count chip) — the visibility SET itself comes from the per-group
  // flattenVisible() calls below, not from this pass, so this analyze() call exists for matchCount +
  // liveDirs (collapsed-set hygiene) only.
  const analysis = useMemo(() => analyze(groups, filterText, cb.isActive), [groups, filterText, cb.isActive]);

  // Prune stale collapsed tokens (a folder deleted/renamed/moved away since the last render) so the set
  // can't grow unbounded or wrongly re-collapse a brand-new folder that reuses an old token — ported from
  // explorer.ts's renderRoots(). Writes back through `setExplorerCollapsedMany` (#989 task 7) ONLY when the
  // pruned intersection actually differs in size from the current store value — calling the setter
  // unconditionally would re-`set()` the store (a fresh array reference) on every render even when nothing
  // was pruned, which would re-trigger this very effect (its own dependency) and loop forever.
  useEffect(() => {
    const pruned = explorerCollapsedTokens.filter((t) => analysis.liveDirs.has(t));
    if (pruned.length !== explorerCollapsedTokens.length) {
      setExplorerCollapsedMany(pruned);
    }
  }, [analysis.liveDirs, explorerCollapsedTokens, setExplorerCollapsedMany]);

  // The ordered, flattened visible rows — the SAME data this render walks (via `analysis.visible` inside
  // `renderEntry`) to decide what to show, reused as-is for keyboard-nav ordering (`navTokens` below) so
  // the two can never drift apart. Also backs the empty/no-match state (`totalRows`). Passes `analysis`'s
  // own `visible` set through (code-review fix) so `flattenVisible` doesn't re-walk the whole entry tree
  // via its own internal `analyze()` call — `analysis` above already computed the identical set this
  // render, and `flatRows` is keyed on `collapsed`, which changes on every single directory
  // collapse/expand click, the most common explorer interaction.
  const flatRows = useMemo(
    () => flattenVisible(groups, collapsed, filterText, analysis.visible),
    [groups, collapsed, filterText, analysis.visible],
  );
  const totalRows = flatRows.length;
  const showEmpty = totalRows === 0;

  // Ports directly to the store's `toggleExplorerCollapsed` action (#989 task 7) — the exact toggle
  // semantic a directory row's click always had (add if absent, remove if present).
  const toggleDir = (token: string): void => toggleExplorerCollapsed(token);

  // --- keyboard navigation (#989 task 3) --------------------------------------------------------------
  // `navTokens` is `flatRows`' token order — the exact visible-row sequence ArrowUp/Down walk. `rowByToken`
  // resolves a token back to its kind (dir/file) for expand/collapse/activate; `parentMap` (from
  // `explorerModel.ts`'s `parentMapOf`, not a DOM walk) resolves ArrowLeft's ascend-to-parent target.
  const navTokens = useMemo(() => flatRows.map((r) => r.token), [flatRows]);
  const rowByToken = useMemo(() => new Map(flatRows.map((r) => [r.token, r] as const)), [flatRows]);
  const parentMap = useMemo(() => parentMapOf(groups), [groups]);
  const navTokenSet = useMemo(() => new Set(navTokens), [navTokens]);
  // The default tab stop: the currently roving-focused token when it's still visible, else the first
  // visible row (mirrors explorer.ts's renderRoots() falling back to `tree.querySelector('li[role=treeitem]')`
  // when there's no explicit refocus target) — keeps the tree Tab-reachable even before any key is pressed,
  // and recovers gracefully if the focused row was hidden by a collapse/filter change elsewhere.
  const effectiveFocusedToken = focusedToken != null && navTokenSet.has(focusedToken) ? focusedToken : (navTokens[0] ?? null);

  // Find a row's <li role="treeitem"> in the live DOM (not a CSS attribute-value selector, since a token
  // is an opaque path that could contain characters unsafe to interpolate into a selector string).
  const findRowEl = (token: string): HTMLLIElement | null => {
    const root = treeRef.current;
    if (!root) return null;
    for (const li of root.querySelectorAll<HTMLLIElement>('li[role="treeitem"][data-token]')) {
      if (li.dataset.token === token) return li;
    }
    return null;
  };

  // Move the roving tab stop to `token` AND move real browser focus there synchronously — like
  // explorer.ts's `focusItem()`, but the tabIndex flip itself is a derived render (via `focusedToken`),
  // not an imperative sweep. The target row is always already mounted: every token this is ever called
  // with comes from `navTokens` (already-visible rows) or is the SAME token whose subtree just expanded.
  const focusToken = (token: string | null): void => {
    setFocusedToken(token);
    if (token == null) return;
    findRowEl(token)?.focus();
  };

  // --- reveal (#989 task 8) ------------------------------------------------------------------------------
  // Two independent reveal mechanisms, both ported from explorer.ts's `renderRoots()`/`revealByContext()`:
  //
  // 1. AUTO-REVEAL ON ACTIVE CHANGE: when the open/active file CHANGES (not on every re-render — an
  //    unrelated diagnostics push must not re-fight a folder the user just collapsed), expand its ancestor
  //    directories so it stays visible. `revealedActiveRef` tracks the last token this already fired for —
  //    a REF (not state), exactly mirroring explorer.ts's module-scoped `revealedActive`, so recording it
  //    doesn't itself trigger a re-render.
  // 2. REVEAL BY CONTEXT ("Reveal in Files", #453): the `reveal` prop (`{ context, seq }`) is bumped by
  //    `createExplorer()`'s facade once it has confirmed (via `findFileForContext`) that `context` resolves
  //    to a real `.koi` file — a miss never reaches here. Re-derives the ancestors/token here (rather than
  //    threading them through the prop) so this component stays the single owner of the tree-walk. Unlike
  //    the auto-reveal above, `revealedToken` IS plain state — it drives the `is-revealed` row class, so a
  //    change here must re-render.
  //
  // Both use `useLayoutEffect` (not `useEffect`): `explorer.tsx`'s facade — and its `explorer.test.ts`
  // parity suite — fires a raw `row.click()` / `ex.render(...)` / `ex.revealByContext(...)` and asserts on
  // the DOM synchronously, with no `act()` wrapper and no awaited tick. `useLayoutEffect` callbacks run
  // synchronously as part of the SAME commit that triggered them (unlike `useEffect`, whose flush is
  // deferred to `options.requestAnimationFrame`), so the expand/reveal is visible by the time the
  // triggering call returns — see explorer.tsx's sync-render note for the other half of this contract
  // (the state-driven re-render itself must also run synchronously, not just the effect reacting to it).
  //
  // SCROLL RETRY (code-review fix): `expandExplorerTokens` is a STORE WRITE — it only becomes a
  // `collapsed` (and thus `flatRows`) change on Preact's NEXT re-render, not synchronously within this
  // same effect. So when the target sits inside a currently-collapsed ancestor, `findRowEl` can't find it
  // yet in THIS pass — its `<ul class="explorer-children">` doesn't even exist until the deferred
  // re-render commits (`ExplorerItem` only renders it while `expanded`). Each mechanism below is therefore
  // split into two effects: this one triggers the expand + highlight; a companion "scroll" effect, also
  // keyed on `flatRows`, retries `scrollIntoView` on every subsequent commit until the row actually exists
  // (then clears its own pending token so a later, unrelated `flatRows` change can't re-trigger a stale
  // scroll). Both scroll effects also skip (never retry) the actual scroll while a context menu is open —
  // a reveal firing while the user has a row/root menu open would otherwise strand that menu's
  // fixed-position chrome relative to a tree that just scrolled out from under it; the expand/highlight
  // still apply regardless (only the scroll is gated).
  const revealedActiveRef = useRef<string | null>(null);
  const activeToken = analysis.active?.token ?? null;
  const [pendingActiveScroll, setPendingActiveScroll] = useState<string | null>(null);
  useLayoutEffect(() => {
    if (filtering || activeToken == null) {
      revealedActiveRef.current = null;
      return;
    }
    if (activeToken === revealedActiveRef.current) return; // unchanged — don't re-fight a manual collapse
    revealedActiveRef.current = activeToken;
    const ancestors = analysis.active?.ancestors ?? [];
    if (ancestors.length) expandExplorerTokens(ancestors);
    setPendingActiveScroll(activeToken);
    // Deliberately gated on the TOKEN only (see the comment above): re-firing whenever
    // `analysis`/`expandExplorerTokens` identity changes (without the active token itself changing) would
    // re-fight a manual collapse made after the file was already revealed.
    // eslint-disable-next-line react-hooks/exhaustive-deps -- gated on the token only, see the comment above: re-firing on every analysis/expandExplorerTokens identity change would re-fight a manual collapse
  }, [activeToken, filtering]);
  useLayoutEffect(() => {
    if (pendingActiveScroll == null) return;
    const row = findRowEl(pendingActiveScroll);
    if (!row) return; // ancestor not expanded in the DOM yet — retry once `flatRows` changes again
    if (!ctxMenuRef.current?.isOpen) row.scrollIntoView?.({ block: 'nearest' });
    setPendingActiveScroll(null);
  }, [pendingActiveScroll, flatRows]);

  const [revealedToken, setRevealedToken] = useState<string | null>(null);
  const [pendingRevealScroll, setPendingRevealScroll] = useState<string | null>(null);
  useLayoutEffect(() => {
    if (!reveal) return;
    const found = findFileForContext(groups, reveal.context);
    if (!found) return; // best-effort: no matching .koi → silent no-op (mirrors explorer.ts)
    if (found.ancestors.length) expandExplorerTokens(found.ancestors);
    setRevealedToken(found.token);
    setPendingRevealScroll(found.token);
    // Deliberately gated on `reveal`'s IDENTITY only: createExplorer() bumps `seq` on every
    // revealByContext() call (even a repeat context), which is what should re-trigger this — not an
    // unrelated `groups` change.
    // eslint-disable-next-line react-hooks/exhaustive-deps -- gated on reveal's identity only, see the comment above: an unrelated groups change must not re-trigger this
  }, [reveal]);
  useLayoutEffect(() => {
    if (pendingRevealScroll == null) return;
    const row = findRowEl(pendingRevealScroll);
    if (!row) return; // ancestor not expanded in the DOM yet — retry once `flatRows` changes again
    if (!ctxMenuRef.current?.isOpen) row.scrollIntoView?.({ block: 'nearest' });
    setPendingRevealScroll(null);
  }, [pendingRevealScroll, flatRows]);

  // The reveal highlight is TRANSIENT (see `_explorer.scss`'s own `.is-revealed` comment: "cleared on the
  // next reveal / re-render") — but `setRevealedToken` above had exactly one call site, so once set it
  // persisted forever. Code-review fix: clear it once the ACTIVE file changes to something other than the
  // revealed token itself — the closest Preact-idiomatic equivalent of explorer.ts's old rebuild-driven
  // mark (wiped on virtually any state change, since every state change drove a full imperative rebuild
  // there). Gated on `activeToken` actually CHANGING (`prevActiveTokenRef`, updated on every run) rather
  // than just "currently differs from revealedToken" — a reveal-by-context target usually ISN'T the open
  // file, so a plain mismatch check would clear the highlight the instant it was set, before the user did
  // anything at all. Opening the just-revealed file itself (`activeToken === revealedToken`) is not
  // treated as staling it.
  const prevActiveTokenRef = useRef<string | null>(activeToken);
  useLayoutEffect(() => {
    const prevActiveToken = prevActiveTokenRef.current;
    prevActiveTokenRef.current = activeToken;
    if (activeToken !== prevActiveToken && activeToken !== revealedToken) {
      setRevealedToken((current) => (current !== null ? null : current));
    }
  }, [activeToken, revealedToken]);

  // --- context menus + delete confirm (#989 task 4) ----------------------------------------------------
  // token → FsEntry + token → parentDir, for the keyboard-triggered (Delete key / ContextMenu key) paths
  // below — a right-click's own `renderEntry` closure already has both for free (see `parentDirOf` usage
  // there), but the roving-tabindex row order (`navTokens`/`rowByToken`) only carries a bare token.
  const entryIndex = useMemo(() => indexEntries(groups), [groups]);
  // The PRIMARY root token (the first group's): the root-menu New File/New Folder target, mirroring
  // explorer.ts's `rootToken` (always `groups[0]?.root` there too).
  const primaryRoot = groups[0]?.root ?? '';
  // Every workspace root token — distinguishes a top-level create (lands directly in a group's own rows)
  // from a directory-target create (lands nested inside that directory's children), mirroring
  // explorer.ts's `rootTokens.has(parentDirToken)` branch in `beginCreate`.
  const rootTokens = useMemo(() => new Set(groups.map((g) => g.root)), [groups]);

  // --- drag-and-drop move (#989 task 6) -----------------------------------------------------------------
  // `drag` is the in-flight drag's token — replaces explorer.ts's module-scoped `dragEntry`/`dragLi`
  // mutable DOM refs with plain state; being DATA (not a DOM reference), it survives a re-render
  // unaffected by construction, which is the whole point of this task (see the file-header note above).
  // `dropMark` is the current visual drop-target mark — a directory row's token, the tree background
  // ('root'), or `null` for none — replacing explorer.ts's imperative markDropTarget()/clearDropMarks()
  // classList calls.
  const [drag, setDrag] = useState<{ token: string } | null>(null);
  const [dropMark, setDropMark] = useState<{ kind: 'dir'; token: string } | { kind: 'root' } | null>(null);

  // The destination directory for a drop ONTO `entry`: the entry itself when it's a directory, else its
  // PARENT directory via `parentMap` (not a DOM walk) — ported from explorer.ts's `dropDirOf`. `null` means
  // the tree's PRIMARY root (a top-level entry has no parent).
  const dropDirOf = (entry: FsEntry): string | null => (entry.kind === 'dir' ? entry.token : (parentMap.get(entry.token) ?? null));

  // Can the in-flight drag drop into `destToken` (`null` = the PRIMARY root)? Ported from explorer.ts's
  // `canDropTo`: reject if nothing is dragged; a root-drop is valid only when the dragged item isn't
  // ALREADY at the root (no-op guard); reject dropping onto itself; reject dropping into its own subtree —
  // via a `parentMap`-based ancestor walk UP from `destToken`, not `Element.contains()`; reject dropping
  // back into the dragged item's current parent (no-op).
  const canDropTo = (destToken: string | null): boolean => {
    if (!drag) return false;
    const dragParent = parentMap.get(drag.token) ?? null;
    if (destToken === null) return dragParent !== null; // already at root -> no-op guard
    if (destToken === drag.token) return false; // onto itself
    for (let cur: string | null = destToken; cur != null; cur = parentMap.get(cur) ?? null) {
      if (cur === drag.token) return false; // into its own subtree
    }
    if (dragParent === destToken) return false; // already a direct child -> no-op
    return true;
  };

  // Clear ALL drag state — idempotent, so calling it from both a successful `drop` (which doesn't wait for
  // `dragend`, which may not fire after a synthetic/edge drop) and `dragend` itself can never strand stale
  // state, mirroring explorer.ts's `endDrag`.
  const endDrag = (): void => {
    setDrag(null);
    setDropMark(null);
  };

  // Tree-background drop target ("move to the PRIMARY root"): only handled when the event target isn't
  // inside a row — a row handles its own dragover/drop first (and `ev.stopPropagation()`s so it never also
  // reaches here) — mirrors explorer.ts's tree-level dragover/dragleave/drop listeners.
  const onTreeDragOver = (ev: TargetedDragEvent<HTMLUListElement>): void => {
    if ((ev.target as HTMLElement | null)?.closest('.explorer-row')) return;
    if (!canDropTo(null)) return;
    ev.preventDefault();
    if (ev.dataTransfer) ev.dataTransfer.dropEffect = 'move';
    setDropMark({ kind: 'root' });
  };
  const onTreeDragLeave = (ev: TargetedDragEvent<HTMLUListElement>): void => {
    if (ev.target === ev.currentTarget) setDropMark(null);
  };
  const onTreeDrop = (ev: TargetedDragEvent<HTMLUListElement>): void => {
    if ((ev.target as HTMLElement | null)?.closest('.explorer-row')) return;
    if (!canDropTo(null)) return;
    ev.preventDefault();
    const moved = drag ? entryIndex.entries.get(drag.token) : undefined;
    endDrag();
    if (moved) cb.onMove(moved, primaryRoot);
  };

  // --- inline create/rename (#989 task 5) ---------------------------------------------------------------
  // `beginCreate`/`startRename` open the ONE inline-edit session `editing` tracks — see its doc comment.
  // Both no-op while an edit is already open (ported from explorer.ts's `creating`/`renaming` guards).
  const beginCreate = (parentDirToken: string, kind: 'file' | 'dir'): void => {
    if (editing) return;
    // Force-expand a directory target so its create row (rendered as its first child, see
    // `renderEntry`) is actually visible — mirrors explorer.ts's `setExpanded(dirLi, true)`.
    // `expandExplorerTokens` is a no-op when `parentDirToken` isn't in the set (#989 task 7).
    if (!rootTokens.has(parentDirToken)) {
      expandExplorerTokens([parentDirToken]);
    }
    setEditing({ kind: 'create', parent: parentDirToken, entryKind: kind });
    // No `editValue` seed — the create input is uncontrolled (see the hook call below); only the shared
    // invalid mark needs resetting for the fresh session.
    setEditInvalid(false);
  };
  const startRename = (token: string): void => {
    if (editing) return;
    const entry = entryIndex.entries.get(token);
    if (!entry) return;
    setEditing({ kind: 'rename', token });
    setEditValue(entry.name);
    setEditInvalid(false);
  };

  // The inline create/rename editor is the TRANSIENT-SESSION form of the shared editable-field primitive
  // (#1385/#1396): one `useEditableField` call now owns the whole Enter/Escape/blur/validity/`isConnected`
  // lifecycle the hand-rolled `commitEdit`/`cancelEdit`/`onEditBlur` cluster used to re-implement (the bug
  // class #1385 exists to kill — see the hook's own header for the full session-mode matrix). `identity`/
  // `value` derive from the open `editing` session; when none is open the field is inert (no input renders).
  // Only a valid, CHANGED value commits (dispatching the matching `cb` once); Escape / a blank, invalid, or
  // unchanged blur / a blur on an already-unmounted element all cancel.
  const {
    ref: editInputRef,
    defaultValue: editSeedValue,
    onKeyDown: editKeyDown,
    onBlur: onEditBlur,
  } = useEditableField<HTMLInputElement>({
    identity:
      editing == null
        ? 'none'
        : editing.kind === 'create'
          ? `create:${editing.parent}:${editing.entryKind}`
          : `rename:${editing.token}`,
    // Create seeds blank; rename seeds the entry's current name — the committed value the hook's no-op
    // (unchanged) check and its imperative identity-reset both compare against.
    value: editing?.kind === 'rename' ? (entryIndex.entries.get(editing.token)?.name ?? '') : '',
    validate: (s) => !invalidSegment(s),
    onInvalid: () => setEditInvalid(true),
    onCancel: () => setEditing(null),
    onCommit: (next) => {
      if (editing == null) return;
      if (editing.kind === 'create') {
        const { parent, entryKind } = editing;
        setEditing(null);
        if (entryKind === 'dir') cb.onNewFolder(parent, next);
        else cb.onNewFile(parent, next);
      } else {
        // The hook only reaches `onCommit` for a valid, CHANGED value, so no `next !== entry.name` guard
        // is needed here — a no-op rename already cancelled (closing the edit) without ever arriving.
        const entry = entryIndex.entries.get(editing.token);
        setEditing(null);
        if (entry) cb.onRename(entry, next);
      }
    },
  });

  // The tree's ArrowUp/Down/Left/Right/Delete/Enter routing is ONE delegated handler on `ul[role="tree"]`;
  // a keypress inside the edit input (arrow keys moving the text cursor, or a literal "Delete") must never
  // reach it. Stop propagation unconditionally, THEN delegate Enter/Escape to the hook — ported from
  // explorer.ts's `wireInlineEdit`'s own unconditional `ev.stopPropagation()`.
  const onEditKeyDown = (ev: TargetedKeyboardEvent<HTMLInputElement>): void => {
    ev.stopPropagation();
    editKeyDown(ev);
  };
  // Typing clears the invalid mark (mirrors explorer.ts's `input` listener). The create input runs
  // uncontrolled (clearing the mark is all it needs); the rename input is CONTROLLED by `ExplorerItem`, so
  // it additionally tracks `editValue` here (see `renaming` in `renderEntry`).
  const onCreateInput = (): void => setEditInvalid(false);
  const onRenameInput = (ev: TargetedEvent<HTMLInputElement>): void => {
    setEditValue(ev.currentTarget.value);
    setEditInvalid(false);
  };

  // Autofocus the create-row input the moment its row appears — the rename input's focus + stem-preselect
  // are owned by `ExplorerItem` (it renders that input), but the create row is built inline below, so it
  // focuses here via the hook's exposed `ref`.
  useEffect(() => {
    if (editing?.kind === 'create') editInputRef.current?.focus();
  }, [editing, editInputRef]);

  // The shared confirm dialog (#989 task 4), ported from explorer.ts's openConfirm()/confirmDelete():
  // resolves true on the danger OK button, false on Cancel/Escape/backdrop-click (createModal's own
  // onClose hook covers all three dismissal paths uniformly via `buildConfirmHandle`'s wiring above).
  const openConfirm = (title: string, message: string, confirmLabel: string): Promise<boolean> => {
    const handle = confirmRef.current;
    if (!handle) return Promise.resolve(false);
    handle.resolve?.(false); // settle any stale promise defensively before reusing the dialog
    if (handle.titleEl) handle.titleEl.textContent = title;
    handle.msgEl.textContent = message;
    handle.okBtn.textContent = confirmLabel;
    return new Promise<boolean>((resolve) => {
      handle.resolve = resolve;
      handle.modal.open();
    });
  };
  const confirmDelete = async (entry: FsEntry): Promise<void> => {
    const what = entry.kind === 'dir' ? 'folder and everything in it' : 'file';
    const ok = await openConfirm(`Delete ${entry.name}?`, `This removes the ${what}. It can’t be undone.`, 'Delete');
    if (ok) cb.onDelete(entry);
  };

  // Open the row action menu for `entry` at viewport coords (x, y) — the New File/New Folder target is
  // `parentDirOf(entry, parentDir)`, where `parentDir` is `entry`'s own containing-directory token (the
  // owning group's root for a top-level entry), resolved via `entryIndex.parentDirs`.
  const openRowMenu = (entry: FsEntry, x: number, y: number): void => {
    const menu = ctxMenuRef.current;
    if (!menu) return;
    const parent = parentDirOf(entry, entryIndex.parentDirs.get(entry.token) ?? primaryRoot);
    const items: FloatingMenuItem[] = [
      { id: 'new-file', label: 'New File', run: () => beginCreate(parent, 'file') },
      { id: 'new-folder', label: 'New Folder', run: () => beginCreate(parent, 'dir') },
      { id: 'rename', label: 'Rename', run: () => startRename(entry.token) },
      { id: 'duplicate', label: 'Duplicate', run: () => cb.onDuplicate(entry) },
      { id: 'delete', label: 'Delete', run: () => void confirmDelete(entry) },
    ];
    menu.open({ trigger: document.activeElement as HTMLElement | null, at: { x, y }, items });
  };

  // Open the empty-space (background) menu at viewport coords (x, y), targeting the PRIMARY root —
  // mirrors explorer.ts's openRootMenu.
  const openRootMenu = (x: number, y: number): void => {
    const menu = ctxMenuRef.current;
    if (!menu) return;
    const items: FloatingMenuItem[] = [
      { id: 'new-file', label: 'New File', run: () => beginCreate(primaryRoot, 'file') },
      { id: 'new-folder', label: 'New Folder', run: () => beginCreate(primaryRoot, 'dir') },
    ];
    menu.open({ trigger: document.activeElement as HTMLElement | null, at: { x, y }, items });
  };

  // Delegated `contextmenu` fallback on the shared tree: fires ONLY for a right-click that lands outside
  // every row's own `.explorer-row` (i.e. the tree's empty background, or a multi-root group header) —
  // mirrors explorer.ts's tree-level `contextmenu` listener, which guards itself the same way so it never
  // double-opens a menu for a click a row's own `onContextMenu` (wired in ExplorerItem) already handled.
  const onTreeContextMenu = (ev: TargetedMouseEvent<HTMLUListElement>): void => {
    if ((ev.target as HTMLElement | null)?.closest('.explorer-row')) return;
    ev.preventDefault();
    openRootMenu(ev.clientX, ev.clientY);
  };

  // One delegated `onKeyDown` on the shared `ul[role="tree"]` (NOT one listener per row) — routes
  // ArrowUp/Down/Left/Right/Enter through the shared `handleTreeKeydown` router (rovingTreeNav.ts, #1105),
  // exactly as explorer.ts's old per-row `rowNav`/`onRowKeydown` did, minus the `stopPropagation()` that
  // router needed: with only ONE handler total, a nested row's keydown simply bubbles here once, so there
  // is nothing left to double-fire. `supportsHomeEnd`/`supportsSpaceActivate` stay `false` — this pane
  // deliberately never wired Home/End or Space-activation, matching explorer.ts's rowNav exactly.
  const onTreeKeyDown = (ev: TargetedKeyboardEvent<HTMLUListElement>): void => {
    if (navTokens.length === 0) return;
    const rowEl = (ev.target as HTMLElement | null)?.closest<HTMLElement>('li[role="treeitem"][data-token]') ?? null;
    // `rowToken`: the row the keydown ACTUALLY originated on, or `null` when it didn't (e.g. Tab landed on
    // the multi-root `.explorer-group-remove` button — a real tabbable `<button>` nested in a
    // `.explorer-group` `<li>` that has `data-root`, not `data-token`, so `rowEl` misses it). Code-review
    // fix: Delete/F2/ContextMenu below must target a real row under the event, never a fallback guess —
    // see `token` (which DOES fall back to `effectiveFocusedToken`) for why the two are kept separate.
    const rowToken = rowEl?.dataset.token ?? null;
    // `token`: the roving tab stop's effective target, falling back to `effectiveFocusedToken` when the
    // keydown didn't land on a row — correct ONLY for the Arrow/Enter navigation below, which by design
    // operates on "whatever's the current roving tab stop" regardless of where the event originated.
    const token = rowToken ?? effectiveFocusedToken;
    const idx = token != null ? navTokens.indexOf(token) : -1;

    // Panel-specific keys the shared router doesn't own (matches explorer.ts's onRowKeydown switch).
    // F2 is wired (#989 task 5) to the same startRename the row's context-menu "Rename" item uses — for
    // ANY row kind, file or directory: explorer.ts's own onRowKeydown calls startRename(li, entry)
    // unconditionally, with no `entry.kind === 'file'` guard, so a focused directory renames just like a
    // file. Delete/ContextMenu are wired (#989 task 4) to the same confirmDelete/openRowMenu the row's
    // right-click and menu items use. All three use `rowToken` (NOT `token`) — a keydown that didn't
    // originate on an actual treeitem row (see `rowToken` above) must no-op here, not act on whatever the
    // roving tab stop happens to default to.
    switch (ev.key) {
      case 'F2':
        ev.preventDefault();
        if (rowToken != null) startRename(rowToken);
        return;
      case 'Delete': {
        ev.preventDefault();
        const entry = rowToken != null ? entryIndex.entries.get(rowToken) : undefined;
        if (entry) void confirmDelete(entry);
        return;
      }
      case 'ContextMenu': {
        ev.preventDefault();
        const entry = rowToken != null ? entryIndex.entries.get(rowToken) : undefined;
        const li = rowToken != null ? findRowEl(rowToken) : null;
        if (entry && li) {
          const r = li.getBoundingClientRect();
          openRowMenu(entry, r.left, r.bottom);
        }
        return;
      }
    }

    const nav: RovingTreeNav<string> = {
      items: () => navTokens,
      activeIndex: () => idx,
      focusIndex: (i) => focusToken(navTokens[i] ?? null),
      // ArrowRight: open a closed directory in place (focus stays on it), or step into an already-open
      // one's next visible row. Always reports the key consumed — a file has nothing to expand. `!open`
      // (not filtering) implies `collapsed.has(t)`, so `expandExplorerTokens([t])` (#989 task 7) always
      // removes a token that's actually present here.
      expand: (i) => {
        const t = navTokens[i];
        const row = rowByToken.get(t);
        if (row?.kind === 'dir') {
          const open = filtering || !collapsed.has(t);
          if (!open) {
            expandExplorerTokens([t]);
          } else if (i < navTokens.length - 1) {
            focusToken(navTokens[i + 1]);
          }
        }
        return true;
      },
      // ArrowLeft: collapse an open directory in place, else ascend to the parent row. While filtering,
      // `open` can be true even when `t` is ALREADY in the collapsed set (filtering force-expands
      // regardless) — guard with `!collapsed.has(t)` before calling `toggleExplorerCollapsed` (#989 task 7)
      // so this only ever ADDS the token, never wrongly flips an already-collapsed one back open.
      collapse: (i) => {
        const t = navTokens[i];
        const row = rowByToken.get(t);
        const open = row?.kind === 'dir' && (filtering || !collapsed.has(t));
        if (open) {
          if (!collapsed.has(t)) toggleExplorerCollapsed(t);
        } else {
          const parent = parentMap.get(t) ?? null;
          if (parent != null) focusToken(parent);
        }
        return true;
      },
      // Enter: toggle a directory, or open a file.
      activate: (i) => {
        const t = navTokens[i];
        const row = rowByToken.get(t);
        if (row?.kind === 'dir') toggleDir(t);
        else cb.onOpenFile(t);
        return true;
      },
      supportsHomeEnd: false,
      supportsSpaceActivate: false,
    };
    handleTreeKeydown(nav, ev);
  };

  const collapseAllDirs = (): void => {
    const all: string[] = [];
    const walk = (e: FsEntry): void => {
      if (e.kind !== 'dir') return;
      all.push(e.token);
      for (const c of e.children ?? []) walk(c);
    };
    for (const g of groups) for (const e of g.entries) walk(e);
    // REPLACES the whole set wholesale (#989 task 7) — every directory token at once, not a per-token
    // toggle.
    setExplorerCollapsedMany(all);
  };
  const expandAllDirs = (): void => setExplorerCollapsedMany([]);

  // The transient inline-create row (#989 task 5) — ported from explorer.ts's `beginCreate`'s DOM-build
  // (`<li class="explorer-create-li"><div class="explorer-row explorer-create">…`), as JSX instead of
  // imperative element construction. A stable literal key: at most ONE of these is ever rendered at a
  // time (`editing` is a single value, not a list), and — same as every other row — a stable key is what
  // lets this survive a re-render triggered by something else changing mid-edit, rather than being torn
  // down and rebuilt from scratch every render.
  const renderCreateRow = (kind: 'file' | 'dir', level: number): JSX.Element => (
    <li key="__explorer-create__" class="explorer-create-li">
      <div class="explorer-row explorer-create" style={{ '--depth': String(level - 1) }}>
        <span class="explorer-twisty" aria-hidden="true" />
        {/* Always the dir/koi glyph regardless of what's typed so far — matches explorer.ts's
            beginCreate, which never re-classifies the icon off the in-progress name. */}
        <ItemIcon kind={kind} name={kind === 'dir' ? 'new folder' : 'new.koi'} expanded={false} />
        <input
          ref={editInputRef}
          type="text"
          class={editInvalid ? 'explorer-rename is-invalid' : 'explorer-rename'}
          id="koi-explorer-new"
          name="koi-explorer-new"
          placeholder={kind === 'dir' ? 'folder name' : 'name.koi'}
          aria-label={kind === 'dir' ? 'New folder name' : 'New file name'}
          title={editInvalid ? INVALID_NAME_TITLE : undefined}
          spellcheck={false}
          defaultValue={editSeedValue}
          onInput={onCreateInput}
          onKeyDown={onEditKeyDown}
          onBlur={onEditBlur}
          onClick={(e: TargetedMouseEvent<HTMLInputElement>) => e.stopPropagation()}
        />
      </div>
    </li>
  );

  // Recursively render one entry (and, when it's an expanded directory, its own children) as a keyed
  // `ExplorerItem` — the DOM-shape fix (#989 task-2a): a directory's children nest INSIDE its own `<li>`
  // (via `ExplorerItem`'s `children` prop) rather than sitting flat beside it. Filter-visibility reuses
  // `analysis.visible` (from explorerModel.ts's `analyze()`) exactly as task 2 wired it — only the
  // render SHAPE changed here, not the visibility rule. Returns null when a filter is active and neither
  // this entry nor any descendant matches (mirrors explorer.ts's `buildItem()` early return).
  //
  // The row's right-click New File/New Folder target (#989 task 4) is resolved via `openRowMenu` →
  // `entryIndex.parentDirs`, not threaded down through this recursion as an extra parameter — `entryIndex`
  // already carries the exact same `parentDir` explorer.ts's `buildItem(entry, level, parentDir)` threads,
  // for every entry, so there is no need for a second, redundant way to get there.
  const renderEntry = (entry: FsEntry, level: number): JSX.Element | null => {
    if (filtering && !analysis.visible.has(entry.token)) return null;
    const isDir = entry.kind === 'dir';
    const expanded = isDir && (filtering || !collapsed.has(entry.token));
    const active = !isDir && cb.isActive(entry.token);
    const dirty = !isDir && cb.isDirty(entry.token);
    const diag = isDir ? { errors: 0, warnings: 0 } : cb.diagCounts(entry.token);

    // ADR-0009 scope emphasis (see the file-header note above) — files only, and only once a scope is
    // active AND actually names some present `.koi` file (`scopeMatch`). `active` (just computed above)
    // doubles as the "is this the currently open file" check `currentAnalysis.active?.token === entry.token`
    // performed in explorer.ts — a file is never dimmed while it's the open buffer, even out of scope.
    let scopeClass: 'is-scoped' | 'dim' | undefined;
    if (!isDir && normalizedContext !== null && scopeMatch) {
      const stem = koiStem(entry.name);
      if (stem === normalizedContext) scopeClass = 'is-scoped';
      else if (stem !== null && !active) scopeClass = 'dim';
    }

    // Only compute (and pass) children when this directory is actually expanded — a collapsed directory
    // simply doesn't render its subtree at all (the JS/Preact equivalent of the original's CSS
    // `display:none`), rather than building it and hiding it. A create targeting THIS directory (#989
    // task 5) renders as the FIRST child, ahead of its real entries — mirrors explorer.ts's
    // `container.prepend(li)` in `beginCreate`.
    let childNodes: JSX.Element[] | undefined;
    if (isDir && expanded) {
      childNodes = (entry.children ?? []).map((c) => renderEntry(c, level + 1)).filter(nonNull);
      if (editing?.kind === 'create' && editing.parent === entry.token) {
        childNodes = [renderCreateRow(editing.entryKind, level + 1), ...childNodes];
      }
    }

    const renaming = editing?.kind === 'rename' && editing.token === entry.token
      ? { value: editValue, invalid: editInvalid, onInput: onRenameInput, onKeyDown: onEditKeyDown, onBlur: onEditBlur }
      : undefined;

    // --- drag-and-drop move (#989 task 6): per-row handlers -----------------------------------------------
    // `dragging`/`isDropTarget` derive purely from `drag`/`dropMark` state (compared to THIS entry's own
    // token) — no DOM query, unlike explorer.ts's `dragLi`/`destLi` element comparisons.
    const dragging = drag?.token === entry.token;
    const isDropTarget = dropMark?.kind === 'dir' && dropMark.token === entry.token;
    // A rename/create input owns its own native text-drag; don't start a row move from inside it — ported
    // from explorer.ts's `row.querySelector('.explorer-rename')` guard, checked here via `editing` state
    // (this row IS being renamed iff `renaming` above is defined) instead of a DOM query.
    const onRowDragStart = (ev: TargetedDragEvent<HTMLDivElement>): void => {
      if (renaming) {
        ev.preventDefault();
        return;
      }
      setDrag({ token: entry.token });
      ev.dataTransfer?.setData('text/plain', entry.name);
      if (ev.dataTransfer) ev.dataTransfer.effectAllowed = 'move';
    };
    const onRowDragOver = (ev: TargetedDragEvent<HTMLDivElement>): void => {
      const dest = dropDirOf(entry);
      if (!canDropTo(dest)) return;
      ev.preventDefault();
      ev.stopPropagation();
      if (ev.dataTransfer) ev.dataTransfer.dropEffect = 'move';
      setDropMark(dest === null ? { kind: 'root' } : { kind: 'dir', token: dest });
    };
    const onRowDragLeave = (): void => setDropMark(null);
    const onRowDrop = (ev: TargetedDragEvent<HTMLDivElement>): void => {
      const dest = dropDirOf(entry);
      if (!canDropTo(dest)) return;
      ev.preventDefault();
      ev.stopPropagation();
      const moved = drag ? entryIndex.entries.get(drag.token) : undefined;
      endDrag();
      if (moved) cb.onMove(moved, dest ?? primaryRoot);
    };

    return (
      <ExplorerItem
        key={entry.token}
        token={entry.token}
        kind={entry.kind}
        name={entry.name}
        level={level}
        expanded={expanded}
        active={active}
        dirty={dirty}
        errors={diag.errors}
        warnings={diag.warnings}
        filterText={filterText}
        focused={entry.token === effectiveFocusedToken}
        renaming={renaming}
        dragging={dragging}
        dropTarget={isDropTarget}
        scopeClass={scopeClass}
        revealed={entry.token === revealedToken}
        onToggle={() => toggleDir(entry.token)}
        onOpen={() => cb.onOpenFile(entry.token)}
        onContextMenu={(e) => {
          e.preventDefault();
          openRowMenu(entry, e.clientX, e.clientY);
        }}
        onDragStart={onRowDragStart}
        onDragEnd={endDrag}
        onDragOver={onRowDragOver}
        onDragLeave={onRowDragLeave}
        onDrop={onRowDrop}
      >
        {childNodes}
      </ExplorerItem>
    );
  };

  // A group's top-level rows: its entries recursively rendered, filtered rows dropped. Level 1 in
  // single-root mode (no wrapper); level 2 in multi-root mode, since the wrapper ITSELF now occupies
  // level 1 (see renderGroupWrapper below) — the top-level entries genuinely ARE one level deeper than
  // the workspace-root node that contains them, mirroring how a directory's own children are level+1. A
  // top-level create targeting THIS root (#989 task 5) renders first — mirrors explorer.ts's
  // `container.prepend(li)`, where `container` is this same group's `.explorer-group-items` (or the bare
  // tree in single-root mode). `group` may be `undefined` when the workspace has zero roots but a
  // top-level create is still open (see the tree/empty-state branch below) — falls back to an empty row
  // list, targeted via `primaryRoot` (which is `''` in that same degenerate case, so the two agree).
  const renderGroupRows = (group: ExplorerRootGroup | undefined, level: number): JSX.Element[] => {
    const rows = (group?.entries ?? []).map((e) => renderEntry(e, level)).filter(nonNull);
    if (editing?.kind === 'create' && editing.parent === (group?.root ?? primaryRoot)) {
      rows.unshift(renderCreateRow(editing.entryKind, level));
    }
    return rows;
  };

  // Multi-root (2+ groups) only: one `.explorer-group[data-root]` wrapper per root, itself a direct child
  // of the single shared tree below, containing that root's header (name + Remove) and its top-level rows.
  //
  // WHY role="treeitem" (not explorer.ts's role="none", and NOT role="group" either): explorer.ts marks
  // this wrapper `role="none"` (presentational), which removes its OWN boundary from the accessibility
  // tree, so its child `.explorer-group-header` — a plain, roleless `<div>` around a real, focusable
  // Remove `<button>` — ends up exposed straight onto `ul[role="tree"]`; `tree`'s `aria-required-children`
  // check flags that bare button. The natural-seeming fix — give the wrapper `role="group"` instead —
  // does NOT actually work: axe's aria-required-children walk treats `group` (and `rowgroup`) as
  // TRANSPARENT whenever the ancestor `tree`/`grid`-family role accepts `group` as an owned role (which
  // `tree` does), so it tunnels straight through any number of nested `group`s looking for the first
  // non-group/treeitem descendant — and finds the button regardless of how many `role="group"` wrappers
  // sit between it and the tree (confirmed empirically: a `role="group"` wrapper here still fails
  // aria-required-children with the exact same "button is not allowed" violation). `role="treeitem"` is
  // NOT given that transparency treatment — it's a genuine terminal leaf for this check, exactly like
  // every ordinary file/folder row already is (a directory's own `.explorer-more` action button, in
  // explorer.ts, sits inside its `<li role="treeitem">` without tripping this same rule, for the identical
  // reason). So: treat a multi-root workspace root exactly like a folder — a `treeitem` whose "row" is
  // `.explorer-group-header` (name + Remove, playing the part `.explorer-row` plays for a real directory)
  // and whose nested `.explorer-group-items` list is its `role="group"` child (playing the part
  // `.explorer-children` plays) — verified axe-clean this way for multi-root, nested-subdirectory and
  // empty-state cases (see ExplorerPanel.test.tsx). `<li>` (matching explorer.ts's own element choice) is
  // fine here — unlike `role="group"`, `role="treeitem"` IS an axe-allowed role for `<li>` (every ordinary
  // row already relies on exactly that).
  //
  // The decorative folder-name text is `aria-hidden` (visually unchanged) so it isn't double-announced
  // alongside the wrapper's own accessible name (`aria-label`, required for `treeitem`); the Remove button
  // keeps its own accessible name via its own `aria-label` regardless of the ancestor's role.
  const renderGroupWrapper = (group: ExplorerRootGroup): JSX.Element => {
    const name = folderNameOf(group.root);
    return (
      <li
        key={group.root}
        class="explorer-group"
        role="treeitem"
        aria-level={1}
        aria-expanded="true"
        aria-label={`Files in ${name}`}
        data-root={group.root}
        tabIndex={-1}
      >
        <div class="explorer-group-header">
          <span class="explorer-group-name" aria-hidden="true">
            {name}
          </span>
          <button
            type="button"
            class="explorer-group-remove"
            aria-label={`Remove folder ${name}`}
            title={`Remove folder ${name}`}
            onClick={(e) => {
              e.stopPropagation();
              cb.onRemoveRoot?.(group.root);
            }}
          >
            ✕
          </button>
        </div>
        <ul class="explorer-group-items" role="group">
          {renderGroupRows(group, 2)}
        </ul>
      </li>
    );
  };

  const matchCount = analysis.matchCount;

  return (
    <div class="explorer">
      <div class="explorer-head">
        <div class="explorer-filter-row">
          <input
            type="search"
            class="explorer-filter"
            id="koi-explorer-filter"
            name="koi-explorer-filter"
            placeholder="Filter files…"
            aria-label="Filter workspace files"
            spellcheck={false}
            value={explorerFilter}
            onInput={(e) => setExplorerFilter(e.currentTarget.value)}
            onKeyDown={(e) => {
              // Escape clears immediately, bypassing the debounce (matches explorer.ts).
              if (e.key === 'Escape' && explorerFilter) {
                e.preventDefault();
                e.stopPropagation();
                setExplorerFilter('');
                setFilterText('');
              }
            }}
          />
          <span class="explorer-filter-count" aria-live="polite">
            {filterText ? `${matchCount} match${matchCount === 1 ? '' : 'es'}` : ''}
          </span>
        </div>
        <div class="explorer-toolbar">
          {/* Both target the PRIMARY (first) workspace root (#989 task 5) — mirrors explorer.ts's
              toolbar, which wires New file/New folder to `beginCreate(rootToken, 'file'|'dir')`. */}
          <ToolbarButton label="New file" onClick={() => beginCreate(primaryRoot, 'file')}>
            <NewFileGlyph />
          </ToolbarButton>
          <ToolbarButton label="New folder" onClick={() => beginCreate(primaryRoot, 'dir')}>
            <NewFolderGlyph />
          </ToolbarButton>
          <ToolbarButton label="Add folder to workspace" extraClass="explorer-add-root" onClick={() => cb.onAddRoot?.()}>
            <AddRootGlyph />
          </ToolbarButton>
          <span class="explorer-toolbar-spacer" aria-hidden="true" />
          <ToolbarButton label="Collapse all" onClick={collapseAllDirs}>
            <CollapseAllGlyph />
          </ToolbarButton>
          <ToolbarButton label="Expand all" onClick={expandAllDirs}>
            <ExpandAllGlyph />
          </ToolbarButton>
        </div>
      </div>
      {/* A create in flight (#989 task 5) always shows the tree (with its create row) even when the
          workspace is otherwise empty — clicking the empty-state's own "New file" action opens exactly
          that create, so the empty message must yield to it rather than the create row having nowhere
          to render. */}
      {showEmpty && editing?.kind !== 'create' ? (
        <div class="explorer-empty">
          {filterText ? (
            `No files match “${explorerFilter.trim()}”.`
          ) : (
            <>
              <p class="explorer-empty-line">This folder is empty.</p>
              <button type="button" class="explorer-empty-action" onClick={() => beginCreate(primaryRoot, 'file')}>
                New file
              </button>
            </>
          )}
        </div>
      ) : (
        // ONE shared `<ul role="tree">` for every root — matching explorer.ts's `tree` element exactly
        // (byte-identical single-root shape, and the same tree instance multi-root groups attach to) —
        // rather than task 2's per-root `role="tree"` split. A single tree is what #989's own design spec
        // requires (one delegated `onKeyDown` on `ul[role="tree"]`, so arrow-key nav can cross group
        // boundaries — see `onTreeKeyDown` above) and what explorer.test.ts's structural assertions pin (a
        // lone `ul[role="tree"]` queried singular throughout).
        <ul
          class={dropMark?.kind === 'root' ? 'explorer-tree is-drop-root' : 'explorer-tree'}
          role="tree"
          aria-label="Workspace files"
          ref={treeRef}
          onKeyDown={onTreeKeyDown}
          onContextMenu={onTreeContextMenu}
          onDragOver={onTreeDragOver}
          onDragLeave={onTreeDragLeave}
          onDrop={onTreeDrop}
        >
          {groups.length <= 1 ? renderGroupRows(groups[0], 1) : groups.map(renderGroupWrapper)}
        </ul>
      )}
    </div>
  );
}

/** Type guard for filtering `null`s out of a mapped array while keeping the element type non-nullable. */
function nonNull<T>(value: T | null): value is T {
  return value !== null;
}

/** The folder name shown in a group header: the root token's last non-empty path segment. */
function folderNameOf(root: string): string {
  const segs = root.split(/[\\/]/).filter(Boolean);
  return segs.length ? segs[segs.length - 1] : root;
}

function ToolbarButton(props: {
  label: string;
  extraClass?: string;
  onClick?: () => void;
  children: ComponentChildren;
}): JSX.Element {
  return (
    <button
      type="button"
      class={props.extraClass ? `explorer-tool ${props.extraClass}` : 'explorer-tool'}
      aria-label={props.label}
      title={props.label}
      onClick={props.onClick}
    >
      <span class="explorer-tool-icon" aria-hidden="true">
        {props.children}
      </span>
    </button>
  );
}

// Toolbar glyphs, ported verbatim (same paths) from explorer.ts's TOOL_ICON as literal JSX <svg> (the
// innerHTML ban rules out reusing the original's markup-string constants — see ExplorerItem.tsx's same
// note on ItemIcon). Duplicated rather than imported: explorer.ts's TOOL_ICON/ICON are module-private,
// and explorer.ts itself must stay untouched until task 8's facade swap.
function NewFileGlyph(): JSX.Element {
  return (
    <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.2" stroke-linecap="round" stroke-linejoin="round">
      <path d="M8.6 2H4.4c-.6 0-1 .4-1 1v10c0 .6.4 1 1 1h7.2c.6 0 1-.4 1-1V6z" />
      <path d="M8.6 2v4h4" />
      <path d="M8 8.3v3.4M6.3 10h3.4" />
    </svg>
  );
}

function NewFolderGlyph(): JSX.Element {
  return (
    <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.2" stroke-linecap="round" stroke-linejoin="round">
      <path d="M1.9 4.4c0-.6.4-1 1-1h2.7c.3 0 .6.1.8.4l.7.9h6c.5 0 1 .4 1 1v5.5c0 .6-.5 1-1 1H2.9c-.6 0-1-.4-1-1z" />
      <path d="M8 7.6v3.3M6.4 9.2h3.3" />
    </svg>
  );
}

function CollapseAllGlyph(): JSX.Element {
  return (
    <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round">
      <path d="M4.5 8.2 8 4.8l3.5 3.4" />
      <path d="M4.5 11.6 8 8.2l3.5 3.4" />
    </svg>
  );
}

function ExpandAllGlyph(): JSX.Element {
  return (
    <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.4" stroke-linecap="round" stroke-linejoin="round">
      <path d="M4.5 4.4 8 7.8l3.5-3.4" />
      <path d="M4.5 7.8 8 11.2l3.5-3.4" />
    </svg>
  );
}

// Same path data as NewFolderGlyph in explorer.ts's TOOL_ICON (a folder-with-"+" glyph reused for the
// "add a second workspace root" affordance, distinguished by sitting alone in the toolbar).
function AddRootGlyph(): JSX.Element {
  return (
    <svg viewBox="0 0 16 16" fill="none" stroke="currentColor" stroke-width="1.2" stroke-linecap="round" stroke-linejoin="round">
      <path d="M1.9 4.4c0-.6.4-1 1-1h2.7c.3 0 .6.1.8.4l.7.9h6c.5 0 1 .4 1 1v5.5c0 .6-.5 1-1 1H2.9c-.6 0-1-.4-1-1z" />
      <path d="M8 7.6v3.3M6.4 9.2h3.3" />
    </svg>
  );
}
