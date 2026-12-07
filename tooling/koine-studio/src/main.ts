// Brand typefaces, self-hosted (offline-safe for the Tauri shell) and shared with the docs site:
// Archivo (display / wordmark), Hanken Grotesk (body), JetBrains Mono (code). Bundled by Vite.
import '@fontsource-variable/archivo';
import '@fontsource-variable/hanken-grotesk';
import '@fontsource-variable/jetbrains-mono';
import '@maxgraph/core/css/common.css';
import '@xterm/xterm/css/xterm.css';
// The --koi-* design tokens (dark/light theme + DDD-construct hues) now live in the
// @atypical/koine-ui package (issue #905, Task 2). Import it before main.scss so every
// var(--koi-*) reference in the component styles below resolves at load time.
import '@atypical/koine-ui/styles.css';
import '@/styles/main.scss';
import { init, BLANK } from '@/shell/ide';
import { mountHome, type WelcomeCallbacks, type HomeHandle } from '@/welcome/welcome';
import { appStore } from '@/store';
import { getPlatform } from '@/host';
import { type Route, routeFromHash, hashFromRoute, resolveInitialRoute } from '@/store/slices/route';
import { hasPersistedWorkspace, markWorkspaceOpened } from '@/shell/workspaceFlag';
import { getRecentFolders, loadSettings, pushRecentFolder } from '@/settings/persistence';
import { setStartIntent, type StartIntent } from '@/shell/bootIntent';
import { readModelFromHash } from '@/export/share';
import { connectInstallAffordance, createInstallController } from '@/shell/pwaInstall';
import {
  connectUpdateAffordance,
  createUpdateController,
  registerStudioServiceWorker,
  scheduleCompilerPrecache,
} from '@/shell/serviceWorkerUpdate';

/**
 * The Studio boot switch. Resolves the initial route **synchronously** (no async workspace probe) and
 * mounts exactly one view — Home *or* the editor — then swaps on route changes. Mounting only one view
 * is what removes the historic IDE→Home flash (#368): the home overlay used to fade in over an
 * already-painted editor because its visibility was gated on an async flow that resolved a frame late.
 *
 * The IDE shell (`init()`) is started lazily, the first time the editor route is active, and is never
 * torn down on a later Home↔Editor swap (the shell's LSP/workspace stay alive; only visibility toggles).
 */
export function bootStudio(homeRoot: HTMLElement | null = document.getElementById('home-root')): () => void { // eslint-disable-line no-restricted-properties -- #home-root is optional by design (typed HTMLElement | null; every use is `if (homeRoot)` guarded), so a hard throw would break boot on a host that omits it
  // Before anything can open a folder: the desktop host only operates inside folders it saw the user
  // pick, and on the first launch after that registry shipped it adopts the existing Recents (#2058).
  try {
    void getPlatform()
      .adoptRecentFolders?.(getRecentFolders().map((r) => r.path))
      ?.catch(() => undefined);
  } catch {
    // no platform installed (unit tests that boot without one)
  }
  const appEl = document.getElementById('app'); // eslint-disable-line no-restricted-properties -- #app is route-hidden chrome read nullably (every use is `if (appEl)` guarded); throwing would wrongly hard-fail boot

  // Perceivability signal for the toolbar affordances (#573). The install/update affordances live in the
  // toolbar inside #app, which is route-hidden until the editor route. Their shared live region is
  // body-level (#522), so without a gate an affordance armed on Home — the install one is wired at boot,
  // and `beforeinstallprompt` often fires pre-editor — would be announced to a screen reader before its
  // control is reachable. Gate the announcement on the route: `route === 'editor'` is the canonical
  // "#app is shown" signal (apply() un-hides #app exactly then), read live from the store so it's
  // correct regardless of subscriber order; the route→editor edge flushes any deferred announcement,
  // never dropping it.
  const isToolbarPerceivable = (): boolean => appStore.getState().route === 'editor';
  const subscribeToolbarPerceivable = (cb: () => void): (() => void) =>
    appStore.subscribe((s, prev) => {
      if (s.route !== prev.route) cb();
    });

  // PWA install affordance (#442): wired here, at boot, rather than in the lazy IDE init() — the
  // browser's one-shot `beforeinstallprompt` fires early in page load, often while a first-time visitor
  // is still on Home (before the editor route ever activates init()). Capturing it here, regardless of
  // route, means the deferred event isn't lost; connectInstallAffordance stashes it and reveals the
  // toolbar's dismissible Install button once the editor is shown. The toolbar nodes live inside #app
  // (present but hidden until the editor route), so they resolve at boot. A no-op where the event never
  // fires (Safari/iOS, already installed, or a prior dismissal persisted in localStorage).
  const installRoot = document.getElementById('install-affordance'); // eslint-disable-line no-restricted-properties -- install affordance is optional; the `installRoot && installButton && installDismiss` ternary no-ops when absent (Safari/iOS, already installed)
  const installButton = document.getElementById('btn-install'); // eslint-disable-line no-restricted-properties -- see install-affordance above: optional, guarded by the null-checking ternary
  const installDismiss = document.getElementById('btn-install-dismiss'); // eslint-disable-line no-restricted-properties -- see install-affordance above: optional, guarded by the null-checking ternary
  const disposeInstall =
    installRoot && installButton && installDismiss
      ? connectInstallAffordance(createInstallController(), {
          root: installRoot,
          installButton: installButton as HTMLButtonElement,
          dismissButton: installDismiss as HTMLButtonElement,
          // Defer the "can be installed" announcement until the editor toolbar is perceivable (#573).
          isPerceivable: isToolbarPerceivable,
          subscribePerceivable: subscribeToolbarPerceivable,
        })
      : null;

  // Service-worker offline support + update flow (#443): register koine-studio-sw.js (guarded for
  // browsers without the API; skipped under the Tauri desktop shell), then reveal a dismissible
  // "reload to update" affordance when a new build is deployed so an installed PWA never gets stuck on
  // a stale offline cache. Wired here at boot for the same reason as the install affordance: the
  // toolbar nodes live inside #app (present but hidden until the editor route) and resolve now, and
  // registration shouldn't wait on the lazy editor init().
  const swUpdateRoot = document.getElementById('sw-update'); // eslint-disable-line no-restricted-properties -- SW-update affordance is optional; the `swUpdateRoot && swReloadButton && swDismissButton` ternary no-ops when absent (no SW / Tauri desktop)
  const swReloadButton = document.getElementById('btn-sw-reload'); // eslint-disable-line no-restricted-properties -- see sw-update above: optional, guarded by the null-checking ternary
  const swDismissButton = document.getElementById('btn-sw-dismiss'); // eslint-disable-line no-restricted-properties -- see sw-update above: optional, guarded by the null-checking ternary
  const updateController = createUpdateController();
  const disposeSwUpdate =
    swUpdateRoot && swReloadButton && swDismissButton
      ? connectUpdateAffordance(updateController, {
          root: swUpdateRoot,
          reloadButton: swReloadButton as HTMLButtonElement,
          dismissButton: swDismissButton as HTMLButtonElement,
          // Defer the "new version" announcement until the editor toolbar is perceivable (#573).
          isPerceivable: isToolbarPerceivable,
          subscribePerceivable: subscribeToolbarPerceivable,
        })
      : null;
  registerStudioServiceWorker({ onUpdateReady: () => updateController.markUpdateReady() });

  // A shared playground link (`#model=…`) always opens the editor. Otherwise the startup policy
  // decides: by default a plain open (``, `#/`, unknown hash) lands on Home (#766), but the user can
  // opt into "Last workspace" via Settings → On startup, which auto-resumes the editor when a prior
  // workspace exists (#770). Both inputs are read here (IO boundary) and passed pure to the resolver.
  const isShareLink = readModelFromHash() !== null;
  const initial: Route = isShareLink
    ? 'editor'
    : resolveInitialRoute(location.hash, {
        startupView: loadSettings().startupView,
        hasWorkspace: hasPersistedWorkspace(),
      });
  appStore.setState({ route: initial });

  // Canonicalise the URL hash to the resolved route so a refresh / bookmark lands on the same view —
  // but never clobber a share link; the IDE consumes and clears `#model=…` itself.
  if (!isShareLink) {
    const wantHash = hashFromRoute(initial);
    if (location.hash !== wantHash) {
      try {
        history.replaceState(null, '', wantHash);
      } catch {
        // history unavailable — harmless; routing still works off the in-memory slice.
      }
    }
  }

  let ideStarted = false;
  let ideDispose: (() => void) | null = null;
  let home: HomeHandle | null = null;
  // The path of the most recent clone (or "Open anyway" retry), so a subsequent open-recent OUTCOME
  // (success or failure) can tell "this came from Clone" apart from an ordinary Recent-folder click —
  // only the former gets the cloned-empty notice below (#1017). One-shot: cleared the moment EITHER
  // onOpenRecentSucceeded or onOpenRecentFailed reports back for THIS path (never unconditionally —
  // an unrelated open resolving for a DIFFERENT path must not wipe out a still-pending clone's tracking),
  // so a later plain click on the same folder doesn't replay stale clone messaging, and a clone that
  // opens straight away doesn't leave the association pinned forever.
  let lastClonedPath: string | null = null;

  // Home actions: each queues what the editor should do on its next boot (the start-intent), remembers a
  // workspace was opened (so a later cold-open Home offers a one-click Resume back to it — #766), then
  // navigates to the editor — where the IDE consumes the intent and performs the real work. Home can't
  // call the IDE directly because, by design (#368), the editor isn't mounted while Home is showing.
  // Nested here (rather than a top-level function taking a callback) so onClone/onOpenEmptyAnyway can
  // read and write `lastClonedPath` directly — it has exactly one caller (showHome, below).
  function homeCallbacks(): WelcomeCallbacks {
    const go = (intent: StartIntent): void => {
      setStartIntent(intent);
      markWorkspaceOpened();
      appStore.getState().navigate('editor');
    };
    return {
      onNewModel: () => go({ kind: 'new' }),
      onOpenFolder: () => go({ kind: 'open-folder' }),
      onOpenRecent: (path) => go({ kind: 'open-recent', path }),
      onOpenExample: (template) => go({ kind: 'open-example', template }),
      // Resume (#392 / #766): return to the editor. It sets no start-intent and opens no workspace, so the
      // outcome depends on whether the IDE is already live. Warm — returning Home after an editor visit
      // this session — is a pure route swap that leaves the session exactly as it was (the IDE stayed
      // initialised behind the route, #368). Cold — a returning user whose Home offered Resume from the
      // persisted-workspace flag before the IDE booted this session (#766) — navigates in, boots the IDE,
      // and the cold-boot ladder restores the last workspace via getLastWorkspace(): the old auto-skip,
      // now an explicit choice.
      onResume: () => appStore.getState().navigate('editor'),
      // Settings gear on Home (#1005): Home can't render Settings itself (it's an editor-hosted overlay),
      // so navigate to the editor first — showEditor() mounts the IDE synchronously on the route change —
      // then flip the uiChrome `settingsOpen` flag, which the now-mounted editor renders reactively. The
      // order matters: the overlay must be shown AFTER the editor exists to host it.
      onOpenSettings: () => {
        appStore.getState().navigate('editor');
        appStore.getState().showSettings();
      },
      // Clone repository (#1005): only wired on hosts that can clone (Home renders the row on canUseGit).
      // Pick a parent folder, run the desktop git clone, remember the clone as a recent so it's visible
      // in the list right away (the #1017 cloned-empty notice depends on it already being "saved in
      // Recent"), then open it via the same go() flow onOpenRecent uses. The eager push carries NO
      // language: appStore.getState().emitTarget here is whatever workspace was PREVIOUSLY open (or the
      // default) — the clone's own effective target isn't known until openFolderPath resolves it, and
      // that path already re-tags the recent with the correct value once it does (#1015). Leaving it
      // untagged (rather than stamping the stale value) means a clone that stays empty — and so never
      // reaches that re-tagging — shows no language badge instead of a wrong one (#1072). A cancelled
      // folder pick is a quiet no-op; a gitClone rejection propagates so the Home form can show its
      // inline error and stay open for a retry (it is never swallowed here).
      onClone: async (url) => {
        const parent = await getPlatform().pickFolder('Choose a folder to clone the repository into');
        if (parent === null) return; // user dismissed the folder picker — nothing to do
        const clonedPath = await getPlatform().gitClone(url, parent);
        pushRecentFolder(clonedPath);
        lastClonedPath = clonedPath;
        go({ kind: 'open-recent', path: clonedPath });
      },
      // "Open anyway" on the cloned-empty notice (#1017): seed a first model in the (still-empty) cloned
      // folder, then reopen it via the same open-recent flow — which now succeeds since the folder is no
      // longer empty. Re-arms `lastClonedPath` (the first failure already consumed/cleared it) so that IF
      // this retry ALSO comes back empty (e.g. a host-side read-after-write race), the notice still shows
      // instead of silently bouncing to Home a second time. A seeding failure is logged and left there:
      // the user is still on Home with the folder safely in Recent, free to retry.
      onOpenEmptyAnyway: (path) => {
        lastClonedPath = path;
        void getPlatform()
          .createFile(path, 'model.koi', BLANK)
          .then(() => ensureGitignored(path, 'model.koi'))
          .then(() => go({ kind: 'open-recent', path }))
          .catch((e: unknown) => {
            console.error('seeding a first model in the cloned folder failed:', e);
          });
      },
    };
  }

  function showEditor(): void {
    home?.destroy();
    home = null;
    if (homeRoot) homeRoot.hidden = true;
    if (appEl) appEl.hidden = false;
    if (!ideStarted) {
      ideStarted = true;
      ideDispose = init({
        // The editor→Home leg of the route hand-off (#391): an open-recent start-intent that fails to
        // open its folder recovers on Home, not via an overlay over the editor. Returning to Home
        // re-mounts it (showHome runs synchronously inside navigate), so `home` is set before recover();
        // for a vanished folder we then offer to forget the dead entry there. An empty (no .koi files)
        // folder gets the same Home-based treatment, but ONLY the cloned-empty notice (#1017) — never
        // the dead-recent one — and only when this open-recent intent was the clone's own, not an
        // unrelated later click on the same (still-empty) recent entry.
        onOpenRecentFailed: (path, reason) => {
          appStore.getState().navigate('home');
          const clonedEmpty = reason === 'empty' && path === lastClonedPath;
          if (path === lastClonedPath) lastClonedPath = null;
          if (reason === 'unreadable') void home?.recover(path);
          else if (clonedEmpty) void home?.notifyClonedEmpty(path);
        },
        // A successful open-recent for the tracked clone path clears its tracking too (#1017) — without
        // this, a clone that opens cleanly (has .koi files from the start) would leave lastClonedPath
        // pinned to that path for the rest of the session, so an unrelated LATER failure on the same
        // path (e.g. its files deleted outside Studio) would be misattributed to "just cloned".
        onOpenRecentSucceeded: (path) => {
          if (path === lastClonedPath) lastClonedPath = null;
        },
      });
      // Warm the offline WASM compiler cache now that the editor (the only surface that needs the
      // multi-MB bundle) is in use — on idle, never blocking first paint, and never on a Home-only
      // visit. No-op where the SW didn't register (unsupported browser / Tauri desktop). (#443)
      scheduleCompilerPrecache();
    }
  }

  function showHome(): void {
    if (appEl) appEl.hidden = true;
    if (homeRoot) {
      homeRoot.hidden = false;
      // The resume-session card (#1005). `warm` (= `ideStarted`, #392) drives the card's live "ping" dot.
      // `canResume` guarantees the returning-user one-click Resume that #766 requires — true when the
      // editor booted this session OR a prior visit left the workspace-opened flag — so the card shows
      // even before Task 4's snapshot is written (with a snapshot it renders full metadata; without one
      // it degrades to a minimal "Resume editing" card). `onResume` navigates to the editor, which boots
      // the IDE and restores the last workspace (#766). The two `undefined`s keep mountHome's `templates`
      // and `canOpenFolders` defaults (a default param applies when the arg is undefined).
      if (!home) {
        home = mountHome(homeRoot, homeCallbacks(), undefined, undefined, {
          warm: ideStarted,
          canResume: ideStarted || hasPersistedWorkspace(),
          // Surface the Clone-repository row only where the host can actually clone (#1005): desktop
          // git yes, browser no — the same capability the Source Control panel gates on.
          canClone: getPlatform().canUseGit,
        });
      }
    }
  }

  function apply(route: Route): void {
    // Expose the active route to CSS so route-aware chrome is deliberate, not accidental: on Home the
    // editor's #toolbar still paints (it shares #app, kept visible by #368's [hidden] override), but its
    // model-action group (New/Open/Generate/Save/Check) is useless before a model exists — a stylesheet
    // rule keyed on body[data-route="home"] trims it while keeping the brand + global controls (#490).
    document.body.dataset.route = route;
    if (route === 'editor') showEditor();
    else showHome();
  }

  apply(initial);

  // Swap the mounted view whenever the route changes — via navigate() or a manual hash edit / browser
  // back-forward (the hashchange listener feeds the slice). The slice change fires on every setState,
  // so gate on the route actually differing (prev is the store's own previous state — no local mirror).
  const unsub = appStore.subscribe((s, prev) => {
    if (s.route !== prev.route) apply(s.route);
  });
  const onHash = (): void => appStore.setState({ route: routeFromHash(location.hash) });
  window.addEventListener('hashchange', onHash);

  return () => {
    unsub();
    window.removeEventListener('hashchange', onHash);
    // Clear the route flag so a teardown leaves no stale body[data-route] behind to mis-style a later
    // mount in the same document (symmetry with apply() setting it; #490).
    delete document.body.dataset.route;
    ideDispose?.();
    home?.destroy();
    disposeInstall?.();
    disposeSwUpdate?.();
  };
}

// Does an existing .gitignore LINE already cover `relPath`? Handles an exact entry and a simple
// wildcard glob (e.g. `*.koi`) — the cases #1063 calls out — not full gitignore glob syntax, which
// would be overkill for keeping a single seeded file quiet. An unanchored pattern (no `/`) matches
// the basename at any depth, same as git itself; an anchored one matches the full relative path.
function gitignoreLineCovers(pattern: string, relPath: string): boolean {
  const base = relPath.split('/').pop() ?? relPath;
  const target = pattern.includes('/') ? relPath : base;
  const re = new RegExp(`^${pattern.replace(/[.+^${}()|[\]\\]/g, '\\$&').replace(/\*/g, '.*')}$`);
  return re.test(target);
}

// Keep the model seeded by "Open anyway" (#1017) from showing up as untracked noise in `git status`:
// best-effort ensure `relPath` is covered by the cloned folder's .gitignore. Tries the CREATE path
// first — createFile rejects "already exists" for a live file on both hosts, never silently
// overwriting one — so the common case (no .gitignore yet) needs no read at all. Only when a
// .gitignore already exists does this fall back to read-then-append, and it only ever WRITES after a
// successful read: a transient/permission read failure degrades to "skip, log it" rather than
// clobbering content it never actually saw. Every failure is logged and swallowed — like the
// seed-failure handling in onOpenEmptyAnyway above, this never blocks the caller (#1063).
async function ensureGitignored(folderPath: string, relPath: string): Promise<void> {
  const platform = getPlatform();
  try {
    await platform.createFile(folderPath, '.gitignore', `${relPath}\n`);
    return; // no .gitignore existed yet — created with just this entry
  } catch {
    // most likely "already exists" — fall through to read-then-append
  }
  let existing: string;
  try {
    existing = await platform.readTextFile(`${folderPath}/.gitignore`);
  } catch (e) {
    console.error('reading the existing .gitignore for the seeded model failed:', e);
    return; // can't safely append without knowing the current content
  }
  const alreadyCovered = existing
    .split('\n')
    .map((line) => line.trim())
    .filter((line) => line.length > 0 && !line.startsWith('#'))
    .some((pattern) => gitignoreLineCovers(pattern, relPath));
  if (alreadyCovered) return;
  const next = existing.length === 0 || existing.endsWith('\n') ? `${existing}${relPath}\n` : `${existing}\n${relPath}\n`;
  try {
    await platform.writeTextFile(`${folderPath}/.gitignore`, next);
  } catch (e) {
    console.error('updating .gitignore for the seeded model failed:', e);
  }
}

window.addEventListener('DOMContentLoaded', () => bootStudio());
