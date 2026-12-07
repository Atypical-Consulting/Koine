// Table-driven structural guard for Studio's oversized files (#981), generalizing the single-file
// ide.tsx ratchet that `src/shell/ide.budget.test.ts` (#757) proved out. Left unguarded, a file grows
// into a god-file silently — issue #180 carved the old 2,615-LOC `ide.ts` into tested modules but added
// no guard, so it silently regrew to ~2,451 LOC; #757 re-carved it to 1,307 LOC AND added the guard so
// it could not happen a third time. The 2026-07-02 audit found eight more files at or beyond god-file
// size with no guard at all — this table closes that gap for all nine at once.
//
// Each row reads the REAL file from disk (not a fixture) and asserts its total line count stays under a
// ceiling, counted like `wc -l` (total newline-terminated lines) so reformatting never flips the guard;
// only real growth does. When a guarded file crosses its ceiling this fails CI (`npm test`), pointing
// the contributor at the file's owning decomposition issue (or, for ide.tsx, at a controller to extend)
// instead of growing the file further.
//
// Ratchet discipline (carried forward from #757, now table-wide): ceilings only move DOWN — each
// decomposition issue in this arc lowers its row as it lands — or UP with a justification comment on
// the row, reviewed in the PR that raises it. Freezing a ceiling prevents regrowth; it does not force a
// split — the linked decomposition issues own the actual shrinking.
//
// Headroom rule: a freeze ceiling is `ceil(measured wc -l × 1.02)` — enough that a comment tweak or
// small legitimate wiring never trips the guard, small enough that a real feature landing in a frozen
// file does. ide.tsx is the one exception: its ceiling is the live #757 ratchet value, carried over
// verbatim rather than recomputed.
import { describe, expect, it } from 'vitest';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';

interface LineBudget {
  /** Path relative to tooling/koine-studio (resolve(process.cwd(), file)). */
  readonly file: string;
  /** Inclusive ceiling, wc -l semantics. DOWN freely; UP only with a justification comment. */
  readonly maxLines: number;
}

const LINE_BUDGETS: readonly LineBudget[] = [
  // The #757 decomposition carved ide.tsx from 2,451 → 1,307 LOC across seven controllers
  // (commandWiring, layout, exportShare, overlays, panelHost, canvasWrite, lifecycleBoot). This is the
  // FINAL ratchet value: the end-state LOC plus a small headroom margin so a trivial edit doesn't trip
  // the guard, while the next feature that bloats init() (instead of extending a controller — see
  // ide.tsx's composition-root contract) fails CI. Lower it again only if ide.tsx is deliberately
  // shrunk further.
  // Raised 1320 → 1330: #746 added the Settings Esc-dismiss handler (legitimate composition-root
  // wiring) and #789 named it (+ onSaveKey + onHistoryKey) for proper teardown, together adding ~5 LOC
  // net.
  // Raised 1330 → 1340: #789's PR CI validated a ≤1330-line ide.tsx, but its squash-merge landed the
  // file at 1334 lines (4 over the ceiling it set in the same PR) — the squashed snapshot grew past the
  // one CI tested, so the guard has failed on main ever since. The 1334 lines are legitimate #789
  // teardown wiring, so ratchet the ceiling to its real end-state plus headroom rather than re-trimming
  // working code.
  // Raised 1340 → 1365: #923's chrome-v2 shell wires two new controls into init() — the emit-target
  // selector and the status-bar reactive panels. Both keep their logic in their own modules per the
  // contract (emitTargetControl.tsx, statusBar.tsx); only the composition-root wiring grew init() — the
  // two createX deps calls, the emit lookups, and the one-line store mirror in applyEffectiveScoped,
  // ~18 LOC net. Ratchet to the real end-state plus a little headroom.
  // carried over from #757's ratchet — normative, do not recompute via the +2% rule.
  // Lowered 1365 → 1364: #982 inverted workspace ownership — ide.tsx lost the refreshDirtyIndicator
  // projection glue + the two setFolderRootToken pushes (Tasks 2/3) and the four on* seam registrations
  // (Task 4), but the single consolidated seq subscription that replaced them roughly offset the savings
  // (net −1 LOC). Ratchet to the measured end-state.
  // Raised 1364 → 1377: #1017 exported the "New model" seed constant (BLANK) so main.ts can reuse it
  // to seed a first file when a user opts to open a cloned-but-empty folder anyway, plus a new
  // onOpenRecentSucceeded IdeHooks seam (openRecentFolder now reports a successful open, not just a
  // failed one, so the boot layer's one-shot "just cloned" tracking can clear on success too instead of
  // staying pinned to a path forever); measured end-state.
  // Raised 1377 → 1401: #1143 wires the Spotlight launcher into the composition root — the four new
  // CommandWiringDeps seams in the createCommandWiring() call (modelIndex / canUseGit / gitLog /
  // revealLocation) plus the `revealLocation` open-file-and-reveal nav helper (a sibling of
  // navigateToDefinition that opens an unopened file first), ~24 LOC of composition-root wiring for the
  // launcher's go-to actions. Measured end-state.
  // Raised 1401 → 1408: concept-7 "Flush" builds the Output file-rail scaffold inside #view-preview and
  // mounts the CodeMirror OutputView into its `.out-code` slot (ensureOutputScaffold + the import), plus a
  // one-line initInstantTooltip() boot call, ~7 LOC of composition-root wiring. Measured end-state.
  // Raised 1408 → 1411: #1188 (ADR 0009) wires the Files-tree scope emphasis into the composition root —
  // the one `scopeFiles` dep forwarding the controller's scope fan-out to `explorer.setActiveContext`,
  // ~3 LOC. Measured end-state.
  // Raised 1411 → 1457: #1165 wires the Spotlight launcher's degraded quick actions into the composition
  // root — the shared open-file-then-act helper `activateFileThen` (go-to / find-usages / rename reuse it),
  // `revertCommitFromLauncher`, the reveal-in-file-manager thunk, and the five CommandWiringDeps seam
  // registrations (findReferences / renameSymbol / gitRevert / canRevealInFileManager / revealPath). A
  // code-review DRY pass collapsed three near-identical activate helpers into one. Measured post-merge + 2.
  // Raised 1459 → 1463: #1010 wires `writeBuffer` into `createHistoryController({ ... })` — the
  // historyController.restore write path now goes through the workspace slice's `upsertBuffer` instead of
  // mutating a store-owned Buffer in place, ~6 LOC of composition-root wiring. Measured end-state.
  // Raised 1463 → 1470: #1231 swaps the `writeBuffer` dep for the batched `writeBuffers` — the
  // composition-root wiring now maps N patches to their live buffers and drops any whose uri closed
  // since the snapshot, then fires ONE `appStore.getState().upsertBuffers(...)` call instead of per-buffer
  // `upsertBuffer` calls, ~7 LOC net. Measured end-state.
  // Raised 1470 → 1488: #1088 hoists the workspace-open lock to the composition root — one
  // `createWorkspaceOpLock()` instance plus the four entry points that previously bypassed it (toolbar
  // Open-folder, the palette/mod+Shift+O openFolder, overlays' requestNewModel reset, and the reactive
  // onWorkspaceEmptied) now wrapped in `workspaceOpLock.run(...)`. The wraps are one-liners; most of the
  // growth is the comments recording WHY the lifecycleBoot closures beneath them must stay unwrapped
  // (the FIFO queue has no re-entrancy detection, so self-locking deadlocks the boot). ~18 LOC net,
  // measured end-state — the lock has to live here, above every consumer, so this cannot be extracted.
  // Raised 1488 → 1489: #1274 wraps the fifth bypass #1088 missed — `saveProjectToDisk`'s own
  // reopen-from-disk — in the same shared `workspaceOpLock.run(...)`, +1 LOC (the wrap plus its
  // one-line justification comment). Measured end-state.
  // Raised 1489 → 1490: #760 injects the app store into createEditorSession instead of editorSession.tsx
  // reaching for the `appStore` singleton itself — the composition root now passes `store: appStore` into
  // the createEditorSession(...) call, +1 LOC. Measured end-state.
  // Raised 1490 → 1502: #1275 routes every workspace-opening consumer through one locked `openWorkspace`
  // facade defined beside the lock (the per-call-site `workspaceOpLock.run(...)` wraps #1088 added kept
  // the raw closures freely callable, and a fifth bypass had already slipped in), and renames the
  // deliberately-unlocked closures handed to createLifecycleBoot to `newModelUnlocked`/`openFolderUnlocked`.
  // The growth is the facade + the comments naming the deadlock exception. Measured end-state — the
  // facade must live here, beside the lock and above every consumer, so this cannot be extracted.
  // Raised 1502 → 1531: #1275 item 2 surfaces the lock's busy state — the onBusyChanged subscription
  // that greys out #btn-new/#btn-open-folder (aria-disabled + explanatory title, restoring the
  // capability gate on idle), the `workspaceOpBusy` CommandWiringDeps seam, and the disposer that
  // releases the subscription at teardown. Lock-derived chrome wired at the composition root beside
  // the lock it reads. Measured end-state.
  { file: 'src/shell/ide.tsx', maxLines: 1531 },
  // Frozen 2026-07-02 at 2286 LOC (grown from the audit's 2266 @ fc83bcf5), ceil(2286 × 1.02) = 2332.
  // #985 ratchets this down as it decomposes inspectorController.tsx. Freezing prevents further
  // regrowth; it does not mandate the split — #985 owns that.
  // Raised 2332 → 2355: #890 wires the new Syntax Tree right-rail view (RightView) into the controller —
  // a self-fetching panel mirroring the sibling Source Control view that already lives here (the
  // #rview-syntax-tree host lookup + renderSyntaxTree/loadSyntaxTree pair + the rightViews/label map
  // entries + the selectRightView branch + the debounced doc-changed reload), ~23 LOC of legitimate
  // composition-root wiring. Raised 2355 → 2393: #890's bidirectional source↔tree navigation adds the
  // renderSyntaxTree onNodeClick/caret props + the debounced cursor-slice subscription (caret → panel
  // highlight) with its dispose cleanup, ~38 LOC of the same wiring. Measured end-state (2393), no
  // headroom — the next feature here should ratchet again rather than inherit slack; #985 owns the split.
  // Raised 2393 → 2402: merging main into #890 brought in #983/#1086's view-chrome consolidation, which
  // re-homes railAxis + diagCollapsed onto the uiChrome slice — the setAxis/applyDiagCollapsed paths here
  // become thin slice writers + seed-then-subscribe wiring (guarded readRaw/writeRaw helpers), net +9 LOC
  // of legitimate composition-root glue. Measured end-state (2402), no headroom; #985 owns the split.
  // Raised 2402 → 2444: concept-7 "Flush" turns the Generated preview from one concatenated blob into a
  // per-file rail — loadPreview keeps res.files as a list and drives a single-file viewer via the new
  // showOutputFile/clearOutput/targetLabel helpers + the outputRail import (the rail/crumb DOM rendering
  // itself lives in the extracted src/shell/outputRail.ts, not here), ~42 LOC. Measured end-state; #985
  // owns the split.
  // Raised 2444 → 2482: #146 makes the status-bar Context segment a clickable scope picker — the
  // canonical scope control after #1180 removed the top-bar breadcrumb <select>. The controller gains a
  // createFloatingMenu instance + the scopeMenuItems/toggleScopeMenu pair + the #sb-context click wiring
  // and its dispose cleanup, ~38 LOC of composition-root glue reusing the existing applyScope/
  // setActiveContext/`contexts` machinery. Measured end-state (2482), no headroom; #985 owns the split.
  // Raised 2482 → 2491: ADR 0009 makes the Output rail obey the active scope by EMPHASIS — a paintOutputRail
  // helper reads the scope and the `activeContext` fan-out repaints the rail's emphasis without a re-emit
  // (#1188). ~9 LOC of glue over the extracted outputRail renderer. Measured end-state (2491); #985 owns the split.
  // Raised 2491 → 2503: #1188 (ADR 0009) also extends the same scope fan-out to the SOURCE side — the new
  // `scopeFiles` dep (interface + JSDoc) and its call inside rerenderScopedSurfaces that points the Files
  // tree at the active context, ~10 LOC of glue reusing the existing activeContext/`isAllContexts`
  // machinery (measured after merging the Output-rail slice in). Measured end-state (2503); #985 owns the split.
  // Raised 2503 → 2570: two features that each grew inspectorController.tsx landed together in this merge.
  // #1165 threads two launcher focus targets into the right-rail — the sourceControlFocus/nonce pair + two
  // <SourceControlPanel> focus props + the selectRight focus arg, plus a cached-model + renderGlossaryPanel
  // helper and the selectDocsTab term arg (with a code-review one-shot-clear so a remount can't re-scroll to
  // a stale term). #1188 (ADR 0009) focuses the active context's NODE on the Context Map centre — the
  // `emphasiseContextMapScope` helper (a `.koi-svg-node[data-qname]` mark mirroring applySelectionHighlight)
  // called from paintContextMap and the scope fan-out. Combined measured end-state 2568 + 2; #985 owns the split.
  // Lowered 2570 → 1259: #985's four-task decomposition is complete. Task 1 extracted contextMapPanel.tsx,
  // Task 2 activeContextController.ts, Task 3 surfaceLoaders.tsx, Task 4 centerDeckController.tsx (each
  // ratcheted below as its own row); this Task 5 sweep confirmed (via `tsc --noEmit`'s noUnusedLocals/
  // noUnusedParameters) the facade holds nothing dead — it retains only the public exports, the deps
  // partitioning/wiring that constructs the four sub-modules and injects their cross-module hooks, the
  // selection handle + its store subscription (#980), renderSelectedInspector + the #221 mobile sheet, the
  // joined model index (ensureModelIndex/buildDomainIndex/getCachedDomainIndex), applySelectionHighlight
  // (left shallow for #992), renderCanvasPalette, and dispose() (sub-modules torn down before the deck
  // Preact trees unmount). Measured end-state (1234), ceil(1234 × 1.02) = 1259.
  // Raised 1259 → 1295: #484 (domain-navigator code-health cleanups) landed on `main` while #985 was in
  // flight, adding the shared `fetchGlossaryModel`/`fetchStructuredModel` in-flight-promise memoizer to
  // what was then still the monolithic inspectorController.tsx, alongside `ensureModelIndex` — both of
  // which stay facade-owned per #985's own Task 5 sweep (a selection concern, not a loader concern), so
  // the memoizer and its `invalidateDocViews()`-clearing fix (ported onto the facade's own
  // `invalidateModelDerivedCaches()`, the hook `surfaceLoaders.tsx`'s `invalidateDocViews()` already
  // calls) land HERE, not on surfaceLoaders.tsx. Also folds in #484's unified `contextOf(name, fallback)`
  // helper into `nodeContext()`. Measured end-state (1269), ceil(1269 × 1.02) = 1295.
  // Raised 1295 → 1343: #1447 guards getCachedDomainIndex()/ensureModelIndex() against a stale, orphaned
  // build clobbering fresher cache state after a later invalidateModelDerivedCaches() call — a
  // `cacheGeneration` counter, bumped there and captured/checked around each post-await write. Measured
  // end-state (1316), ceil(1316 × 1.02) = 1343.
  // Raised 1343 → 1392: #1737 makes the Domain navigator's tactical-leaf jump file-aware — the
  // `bestJumpSpan` helper (prefers the resolved element's own diagram-node span over an active-document
  // + glossary-name-range fallback, mirroring loadHistory's same rule) plus `tacticalHandlers.goto`
  // routing through it. Measured end-state (1364), ceil(1364 × 1.02) = 1392.
  { file: 'src/shell/inspectorController.tsx', maxLines: 1392 },
  // Frozen 2026-07-09 at 281 LOC, ceil(281 × 1.02) = 287. #985 Task 1's new sibling — the Context Map
  // panel (maxGraph handle lifecycle, Graph/Table toggle, hover tooltip, ADR 0009 scope-focus repaint)
  // extracted from inspectorController.tsx. Guards it from regrowing unguarded — see #981/#757.
  // Raised 287 → 288: #1352 migrated this panel's hand-rolled disposed/seq lifecycle pattern onto the
  // shared createLifecycleGuard() primitive, adding one new import line. Measured end-state (288).
  { file: 'src/shell/inspector/contextMapPanel.tsx', maxLines: 288 },
  // Frozen 2026-07-09 at 254 LOC, ceil(254 × 1.02) = 260. #985 Task 2's new sibling — the #146
  // bounded-context scope switcher (handle, per-workspace persist/restore, status-bar sync, context-list
  // refresh) extracted from inspectorController.tsx. Guards it from regrowing unguarded — see #981/#757.
  { file: 'src/shell/inspector/activeContextController.ts', maxLines: 260 },
  // Frozen 2026-07-09 at 876 LOC, ceil(876 × 1.02) = 894. #985 Task 3's new sibling — the eleven lazy
  // surface loaders (Generated preview, diagrams, glossary, left-rail model, ADR/Notes docs, Source
  // Control, Events/Relationships, Compatibility check) consolidated onto the docViews slice and
  // extracted from inspectorController.tsx. Guards it from regrowing unguarded — see #981/#757.
  // Raised 894 → 922: three changes touch this file across this merge. #871 (browse generated output
  // file-by-file via a file tree) grows the Generated-preview loader; #992 (Docs pages JSX conversion)
  // rewires loadAdr/loadNotes to mount <AdrPanel>/<NotesPanel> via the existing renderPanel pattern
  // instead of the retired renderAdrPanel/renderNotesPanel DOM builders; #1352 (shared lifecycleGuard
  // primitive) migrates this file's hand-rolled disposed/seq state onto createLifecycleGuard(), touching
  // every disposed-check call site. Measured end-state after merging all three (903), ceil(903 × 1.02) = 922.
  { file: 'src/shell/inspector/surfaceLoaders.tsx', maxLines: 922 },
  // Lowered 736 → 731: the #985 whole-branch code-review's dead-code finding — `ensureTerminal`/
  // `ensureReview` were declared on `CenterDeckControllerDeps` and passed in by the facade, but never
  // actually called (the real Terminal/Review dispatch lives entirely in the injected
  // `ensureBottomLoaded` hook) — removed. Frozen 2026-07-09 at 721 LOC originally (#985 Task 4's new
  // sibling — the deck/chrome orchestration: center/deck/facet tabs, right-rail stripe, rail-axis switch,
  // left morph-collapse, bottom-strip tabs/collapse/resizer — extracted from inspectorController.tsx).
  // Measured end-state (716), ceil(716 × 1.02) = 731. Guards it from regrowing unguarded — see #981/#757.
  { file: 'src/shell/inspector/centerDeckController.tsx', maxLines: 731 },
  // Frozen 2026-07-02 at 2205 LOC, ceil(2205 × 1.02) = 2250. #987 ratchets this down as it decomposes
  // prefs.ts. Freezing prevents further regrowth; it does not mandate the split — #987 owns that.
  // Lowered 2250 → 517: #987's seven-task split carved every category out into prefsSections/ (Appearance,
  // About, Editor, Keyboard, Output, Assistant, MCP, Advanced) plus the shared prefsControls.ts factories
  // and prefsSections/{scopeKit,types}.ts. prefs.ts is now a thin assembler — ctx/scopeKit construction,
  // the 8 section builder calls, the category rail/tab wiring, and populate/applyOpenState/refresh/
  // suspend/destroy/onReset. End-state 506 LOC, ceil(506 × 1.02) = 517.
  // Raised 517 → 530: #434's raw keybindings.json editor added the OTHER genuine cross-section fan-out
  // in this pane (alongside onReset) — a successful Apply must repaint the Keyboard panel's rows, which
  // buildAdvancedSection can't reach into directly. onKeybindingsApplied (repaint Keyboard + live-apply
  // via cb.onKeybindingsChanged) stays in the assembler for the same reason onReset does. Measured
  // end-state 519 LOC, ceil(519 × 1.02) = 530.
  // Raised 530 → 533: #1941 added the Extensions category — its import, section build, rail entry and
  // rail icon. Measured end-state 533 LOC (the section body itself lives in prefsSections/extensions.ts).
  { file: 'src/settings/prefs.ts', maxLines: 533 },
  // Frozen 2026-07-02 at 1745 LOC, ceil(1745 × 1.02) = 1780. #986 ratchets this down as it decomposes
  // editor.ts. Freezing prevents further regrowth; it does not mandate the split — #986 owns that.
  // Lowered 1780 → 953: #986 split editor.ts's 38-export grab-bag into four sibling modules behind
  // facade re-exports — cmTheme.ts (the shared highlight/theme leaf), outputView.ts (the read-only
  // output/JSON viewers), settingsJsonEditor.ts (the editable settings.json editor), and
  // lspExtensions.ts (hover/inlay-hints/semantic-tokens + the LSP provider function types). editor.ts
  // now holds only the `.koi` editor core (createKoineEditor + its language/completions/touch theme)
  // plus the facade re-exports; end-state 938 LOC + ~15 lines headroom.
  // Raised 953 → 1025: #431 adds the DOM-free `loadedReservedChords()` accessor (its RESERVED_CHORD_LABELS
  // table, the `normalizeChord()` helper that rewrites CodeMirror keys into chordFromEvent's canonical
  // form, and doc comments) so the Settings keybinding conflict-check derives its reserved set from the
  // keymaps the editor actually loads (searchKeymap/defaultKeymap/Mod-Alt-h) instead of a hand-maintained
  // table that could drift. It lives here by design — editor.ts is where those keymaps are composed, so a
  // second module would just re-import them. Measured end-state (1025), no headroom; #986 owns the split.
  // Raised 1025 → 1040: #481's presence layer (Phase 2 collaboration) adds the `presence` Compartment,
  // its one-line `presence.of([])` slot in the extension list, and the `setPresenceEnabled` method +
  // its interface declaration — ~13 LOC net. The layer's own logic lives in `src/editor/presence.ts`
  // (builder, StateField, publisher); only the compartment wiring can live here, because a compartment
  // has to be declared inside `createKoineEditor` to be reconfigurable. Measured end-state (1038) plus
  // a little headroom; #986 still owns the split.
  // Raised 1040 → 1062: #481's CRDT shared document (Phase 2 collaboration, Task 3) adds the `crdt`
  // Compartment, its one-line `crdt.of([])` slot, the `setCrdtEnabled` method + its interface
  // declaration, and the import — ~22 LOC net, the same compartment-wiring-only shape presence took
  // above. The binding's own logic (delta translation, echo guard, hydration) lives in
  // `src/editor/collab/crdtBinding.ts`. Measured end-state (1060) plus a little headroom; #986 still
  // owns the split.
  { file: 'src/editor/editor.ts', maxLines: 1062 },
  // Frozen 2026-07-09 at 113 LOC, ceil(113 × 1.02) = 116. Guards the #986 split's new sibling from
  // regrowing unguarded — see #981/#757.
  { file: 'src/editor/cmTheme.ts', maxLines: 116 },
  // Frozen 2026-07-09 at 130 LOC, ceil(130 × 1.02) = 133. Guards the #986 split's new sibling from
  // regrowing unguarded — see #981/#757.
  // Raised 133 → 176: #434 added createEditableJsonView, the writable twin of createJsonView, for the
  // Advanced-settings raw keybindings.json editor — it belongs beside its read-only sibling rather than
  // a new leaf module (both are small CodeMirror view factories with no schema/lint wiring). Measured
  // end-state 172 LOC, ceil(172 × 1.02) = 176.
  { file: 'src/editor/outputView.ts', maxLines: 176 },
  // Frozen 2026-07-09 at 176 LOC, ceil(176 × 1.02) = 180. Guards the #986 split's new sibling from
  // regrowing unguarded — see #981/#757.
  { file: 'src/editor/settingsJsonEditor.ts', maxLines: 180 },
  // Frozen 2026-07-09 at 534 LOC, ceil(534 × 1.02) = 545. Guards the #986 split's new sibling from
  // regrowing unguarded — see #981/#757.
  { file: 'src/editor/lspExtensions.ts', maxLines: 545 },
  // Frozen 2026-07-02 at 1354 LOC, ceil(1354 × 1.02) = 1382. #990 ratchets this down as it decomposes
  // aiPanel.ts. Freezing prevents further regrowth; it does not mandate the split — #990 owns that.
  // Raised 1382 → 1424: #984 Task 4 rewires the change-set sub-panel onto the chat slice's state
  // machine — the closure state (accepted Set / applied / invalidated / inFlight booleans) becomes a
  // state-driven repaint + one panel-level store subscription, with per-dispatch stale-set guards
  // replacing the old flags. Behavior-preserving but structurally larger (~+50 LOC of consumer wiring,
  // not feature growth). Measured end-state, no headroom — #990's decomposition (ChangeSetPanel et al.)
  // ratchets this back down.
  // Lowered 1424 → 1309: #990 Task 1 extracts the pure prompt builders (formatDomainIndex/buildSystem/
  // buildExplainPrompt/buildRepairPrompt + WORKSPACE_EDIT_GUIDE + the DomainIndex/AssistantContext
  // types) to aiPrompts.ts, leaving re-exports. Measured end-state, no headroom — the remaining #990
  // tasks keep ratcheting down.
  // Lowered 1309 → 865: #990 Task 6 retires the imperative DOM panel — rendering moved to the
  // declarative AssistantChat composition (Transcript/ChangeSetPanel/Composer over the chat slice),
  // leaving only the host factory (the send effect, grammar-constraint/repair loop, apply-gate, and
  // change-set apply flow). Measured end-state, no headroom.
  // Raised 865 → 905: #472 Task 2 keys the workspace snapshot by opaque session key — the documented
  // WorkspaceFilesSnapshot shape ({files, displayPath}), the liveTextFor display-map resolution behind
  // the drift check, and the relPath-keyed before-map derivation at stageChangeSet, ~40 LOC of
  // multi-root wiring (not regrowth of the retired DOM panel). Measured end-state, no headroom.
  // Raised 905 → 919: #472 Task 3 addresses the change-set apply by opaque key — the shared
  // snapshotKeyFor reverse-lookup (relPath → snapshot key, also backing liveTextFor) and the payload
  // mint that resolves a revision's buffer uri / mints a brand-new file's `new:<relPath>` key, ~14 LOC
  // of multi-root wiring. Measured end-state, no headroom.
  // Lowered 919 → 910: #472 Task 4 rounds the key through the review rows — the apply payload uses
  // each row's own key, so the snapshotKeyFor/liveTextFor reverse lookups are deleted and drift
  // resolves per key against one fresh snapshot. Measured end-state, no headroom.
  // Raised 910 → 926: code-review fixes on the #984/#990/#472 arc — applyChangeSet derives the
  // accepted list from the store (not the panel's render-time argument), the drift partition becomes
  // a single pass with a once-per-apply display-path Set, and send()'s finally flushes a synchronous
  // rerender() before focusComposer() so focus lands on an ENABLED textarea; correctness wiring plus
  // its comments, not feature growth. Measured end-state, no headroom.
  // Raised 926 → 939: review-label fix on the same arc — the staging branch now carries the TOOL
  // layer's display labels onto the staged rows (buildDisplayIndex over the turn's session → the
  // stageChangeSet display map), so colliding-twin review rows can never swap relative to the paths
  // the model addressed (#472); ~13 LOC of wiring plus its comments, and ChangeSetPanel.tsx DELETED
  // its row-order label re-derivation in exchange. Measured end-state, no headroom.
  // Raised 939 → 953: review perf fix on the same arc — streamed deltas now coalesce into ONE
  // appendStreamingText per animation frame (the batcher itself lives in textCoalescer.ts; this is
  // only its wiring: the per-send coalescer + the synchronous flushNow() at each semantic boundary —
  // tool-call start, commit, abort — with their ordering comments), and the `files(n)` pluralizer
  // moved to its single home in ChangeSetPanel.tsx. Measured end-state, no headroom.
  // Raised 953 → 1014: #1132 Task 3 infers a default target root for a model-proposed new file from the
  // turn's staged existing-file edits (`inferNewFileRoot`), mints the root-qualified apply-payload key,
  // and scopes new-file drift to the chosen root — 994 LOC, ceil(994 × 1.02) = 1014.
  // Raised 1014 → 1056: #2123 drives an ACP agent session from the panel — the `acp` option, the agent
  // branch of send() (prompt → transcript reducer → commit/stage) and the change-set staging lifted into
  // a stageEdits() both turn kinds share, with ACP `new-in:` keys keeping their own root. The session
  // driver itself lives in src/acp/acpChat.ts, the permission prompt mounts per turn. 1035 LOC,
  // ceil(1035 × 1.02) = 1056.
  { file: 'src/ai/aiPanel.ts', maxLines: 1056 },
  // Lowered 1387 → 261: #989 task 8 (the final task of the arc) retired the entire imperative tree-build/
  // diff/interaction-defer implementation this ceiling used to track — `createExplorer()` is now a thin
  // facade (a per-instance vanilla-zustand props store + a small mount wrapper) over the keyed Preact
  // `ExplorerPanel` (#989 tasks 1-7 own the actual widget logic now, tested via ExplorerPanel.test.tsx).
  // Renamed .ts → .tsx (the mount wrapper is a JSX-authored Preact component). 255 LOC, ceil(255 × 1.02)
  // = 261. This ratchet is now a plain god-file guard again, not an in-progress-decomposition tracker.
  // Lowered 261 → 202: #989 task 8 follow-up moved the `installSyncRendering()` Preact-internals patch
  // (a test-only concern that was risky to ship in production — an undocumented, build-mangled `__c`
  // internal, patched process-wide for the app's whole lifetime) out of this file entirely, into
  // `src/test-setup.ts` (opt-in, called only from explorer.test.ts). 198 LOC, ceil(198 × 1.02) = 202.
  { file: 'src/shell/explorer.tsx', maxLines: 202 },
  // #982 decomposed workspaceController.ts into a thin facade + three sibling modules
  // (workspaceBuffers / workspaceMutations / workspaceSave). The facade measured 775 LOC post-split.
  // Raised 791 → 849: #1005 re-homes its Home resume/recents capture onto the facade after the #982 merge
  // — the rememberLastSession snapshot helper (reading the store slice), the folder-open branch/language
  // capture, and the save/dirty facade wraps — 832 LOC, ceil(832 × 1.02) = 849. The three modules stay
  // frozen at their post-split sizes so no single one regrows toward a god-file.
  // Raised 849 → 880: #1012 adds the bulk setBuffers action (O(N) open/teardown, one notification) +
  // #1016 guards the async recents branch capture (openedAt-preserving updateRecentFolderMeta + a
  // roots[0]-still-active guard) + #1018 makes the resume-card file semantics deliberate (clarifying
  // comment + a pinning test) — 863 LOC, ceil(863 × 1.02) = 880.
  { file: 'src/shell/workspaceController.ts', maxLines: 880 },
  // Raised 158 → 165: #1081 guards applyFileEdit's post-write lsp.didSave() against a write that went
  // stale before the freshness check (the same stillFresh gate its markSaved call already used) —
  // 161 LOC, ceil(161 × 1.02) = 165.
  // Raised 165 → 173: #472 Task 3 re-keys applyFileEdit by the opaque session key — the O(1)
  // buffers.get resolution, the `new:<relPath>` create-under-primary-root branch, and the
  // unknown-key → null guard — 169 LOC, ceil(169 × 1.02) = 173.
  // Raised 173 → 179: #1132 Task 3 routes a `new-in:<root>:<relPath>` key to `platform.createFile`
  // under the chosen (validated-live) root instead of always `roots[0]`, honestly failing (null, no
  // fallback) when that root is gone — 175 LOC, ceil(175 × 1.02) = 179.
  { file: 'src/shell/workspaceBuffers.ts', maxLines: 179 },
  { file: 'src/shell/workspaceMutations.ts', maxLines: 179 },
  // Raised 178 → 195: #1009 guards saveActive/saveAllDirty's post-write lsp.didSave() against a
  // buffer switch during the write/format await AND a mid-write keystroke re-dirtying the saved
  // buffer (savedUris tracking gated on the same freshness check as markSaved, plus an active-uri
  // check) — 191 LOC, ceil(191 × 1.02) = 195.
  // Raised 195 → 209: #1055 closes the sibling gap (the active buffer's own write failing, with no
  // switch, must also skip didSave) and extracts the shared shouldNotifyDidSave eligibility guard used
  // by both saveActive and saveAllDirty — 204 LOC, ceil(204 × 1.02) = 209.
  { file: 'src/shell/workspaceSave.ts', maxLines: 209 },
  // Frozen 2026-07-02 at 1017 LOC, ceil(1017 × 1.02) = 1038. #988 ratchets this down as it decomposes
  // persistence.ts. Freezing prevents further regrowth; it does not mandate the split — #988 owns that.
  // Raised 1038 → 1099: #1005's Home resume card needs a persisted last-session snapshot — a new
  // LastSession interface plus its guarded getLastSession/setLastSession accessors (~60 LOC of genuine
  // new API, not regrowth). Ratchet to the real end-state (1077) plus the standard +2% headroom.
  // Lowered 1099 → 40: #988 completed the decomposition (Tasks 1-5) — persistence.ts is now a pure
  // re-export barrel (27 LOC) over five domain modules split out below (storage / secrets /
  // settingsStore / workspaceState / diagramState), each carrying its own ratchet so none of them can
  // silently regrow into a new monolith. Real end-state (27) plus headroom for a doc-comment tweak.
  { file: 'src/settings/persistence.ts', maxLines: 40 },
  // #988 split: internal localStorage read/write guards (present/absent key checks, JSON parse/
  // stringify with corrupt-data fallback, best-effort write swallowing quota/security errors)
  // extracted to storage.ts. Measured 40 LOC, +15% headroom = 46.
  // Raised 46 → 66: #1241 added removeKey (the shared home for what used to be six independent
  // guarded-remove call sites across diagramState.ts/workspaceState.ts/settingsStore.ts) and widened
  // the header comment now that readJsonObject/patchJsonBlob genuinely serve all three sibling
  // domain modules. Measured 57 LOC, +15% headroom = 66.
  { file: 'src/settings/storage.ts', maxLines: 66 },
  // #988 split: the API-key secret cache singleton (secretCache) plus its lifecycle
  // (initSecrets/whenSecretsReady/saveApiKey/clearApiKey/getCachedApiKey) extracted to secrets.ts —
  // the one piece of mutable module state in the settings layer, now isolated from the rest of the
  // barrel. Measured 74 LOC, +15% headroom = 86.
  { file: 'src/settings/secrets.ts', maxLines: 86 },
  // #988 split: the Settings model (types, defaults, coercion, load/save/patch), the workspace-override
  // store, and the keybinding-override store extracted to settingsStore.ts. Measured 488 LOC, +15%
  // headroom = 562.
  { file: 'src/settings/settingsStore.ts', maxLines: 562 },
  // #988 split: the recent-folders list, legacy scratch migration, workspace center/deck, last-opened-
  // workspace pointer, last-session resume snapshot, active-context scope, and per-workspace chat
  // transcript extracted to workspaceState.ts. Measured 392 LOC, +15% headroom = 451.
  { file: 'src/settings/workspaceState.ts', maxLines: 451 },
  // #988 split: diagram canvas zoom, node positions, and canvas-only annotations extracted to
  // diagramState.ts. Measured 124 LOC, +15% headroom = 143.
  { file: 'src/settings/diagramState.ts', maxLines: 143 },
  // Raised 908 → 1012: #1005 Home redesign — imperative-DOM growth; will tighten to real end-state LOC.
  // The full-bleed shell (top bar + brand + split grid), the multi-target emit caption and the
  // relocated colophon all add real imperative construction to welcome.ts; ceil(992 × 1.02) = 1012.
  // Raised 1012 → 1105: #1005 resume card — the rich last-session card (play tile + ping dot + project ·
  // file + relative time + unsaved count) plus the timeAgo/prefersReducedMotion helpers; ceil(1083 × 1.02) = 1105.
  // Raised 1105 → 1197: #1005 dense recents — the compact recent rows (teal monogram + name/language tag +
  // git branch + relative time) with a header count pill, an always-available filter and a View all/Show
  // less collapse, split into a buildRecentRow helper; ceil(1173 × 1.02) = 1197.
  // Raised 1197 → 1342: #1005 clone row — the "Clone repository" Start row + its inline URL form (monospace
  // input, validated Clone button, busy/error states, stopPropagation guard) plus the onClone callback and
  // canClone plumbing; ceil(1315 × 1.02) = 1342.
  // Raised 1342 → 1442: #1005 keycaps — per-action shortcut keycaps (the KEYCAP_* glyphs + appendKeycap
  // helper) plus the document-level Home keydown handler (mod+N/E, ⇧mod+O/C, focused-field guard) and its
  // destroy() teardown; ceil(1413 × 1.02) = 1442.
  // Raised 1442 → 1513: #1005 hi-fi visual-fidelity pass — single-line recent rows (side group) + shortLang
  // codes, header-mounted filter (magnifier wrap), resume chevron, boxed per-key keycaps (keys/key), sun/moon
  // theme icon and text-only colophon; net imperative-DOM growth to 1483 LOC, ceil(1483 × 1.02) = 1513.
  // Raised 1513 → 1522: #1017 cloned-empty recovery — the notifyClonedEmpty seam (mirrors dead-recent
  // recover()) plus its HomeHandle/WelcomeCallbacks doc comments; measured end-state, no headroom needed
  // (the next feature here should ratchet again rather than inherit slack).
  // Lowered 1522 → 90: #991 migrated welcome.ts's imperative Home view to the Preact component Home.tsx
  // (see its row below). welcome.ts is now a thin facade (mountHome + render(<Home/>) + the re-exported
  // filterTemplates/DIFFICULTY_ORDER helpers) at 75 LOC; facade ceiling with headroom for doc tweaks.
  { file: 'src/welcome/welcome.ts', maxLines: 90 },
  // #991 Preact migration: welcome.ts's 1483-LOC imperative Home view became the Home.tsx component
  // (controlled recents/gallery inputs, state-driven roving tabindex, an effect-scoped registerOverlay
  // Esc-stack). Measured 1042 LOC, ceil(1042 × 1.02) = 1063.
  { file: 'src/welcome/Home.tsx', maxLines: 1063 },
];

describe('line-budget guard', () => {
  it.each(LINE_BUDGETS)('keeps $file within its budget ($maxLines lines)', ({ file, maxLines }) => {
    const source = readFileSync(resolve(process.cwd(), file), 'utf8');
    // Count total lines like `wc -l` (newline-terminated): the number of newline characters. Robust to
    // a missing trailing newline (split-then-trim) and indifferent to blank/whitespace lines.
    const lines = source.split('\n');
    const lineCount = lines.length > 0 && lines[lines.length - 1] === '' ? lines.length - 1 : lines.length;
    expect(lineCount).toBeLessThanOrEqual(maxLines);
  });
});
