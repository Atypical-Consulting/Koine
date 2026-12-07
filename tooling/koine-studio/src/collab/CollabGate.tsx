// The capability gate for Koine Studio's real-time collaboration UI (issue #481, Phase 2 of #259).
//
// Every collaboration affordance renders THROUGH this component, so exactly one place in the UI reads
// `Platform.canCollaborate` — the same discipline `terminalPanel` applies to `canRunShell`. A host that
// cannot broker a session gets a calm explanation of why and what would change it; it never gets a
// thrown error, and never a control that would fail if clicked.
//
// The gate itself owns no session state. Hand it a `session` and it renders the start/join/leave panel
// (#481 Task 4); `renderSession` stays available for a caller that wants to supply its own UI, and a
// capable host given neither still gets the interim note below rather than an empty box.
import { render, type ComponentChildren } from 'preact';
import type { Platform } from '@/host/types';
import { CollabSessionPanel } from '@/collab/SessionPanel';
import type { CollabSession } from '@/editor/collab/session';
import { ExternalLink } from '@/shared/ExternalLink';
import { DOWNLOADS_URL, INSTALL_GUIDE_URL } from '@/shared/colophon';

/**
 * Why a host can't collaborate, in the user's terms — and what to do about it. A browser tab cannot
 * broker a session itself, so it needs either a WebSocket relay (`koine collab-relay`, #1810) named in
 * the `collab.relayUrl` setting, or the desktop shell, which brokers the session on its own.
 */
const PLACEHOLDER_TEXT =
  'Live collaboration needs a host that can broker a session, which a browser tab cannot do on its own. ' +
  'Set collab.relayUrl to a wss:// relay (run one with `koine collab-relay`), or open this workspace in ' +
  'the Koine Studio desktop app — it brokers the session itself.';

/** Shown to a broker-capable host that was handed neither a session nor a custom `renderSession`. */
const NOT_WIRED_TEXT = 'This host can broker a session. Session controls are not wired up yet.';

export interface CollabGateOptions {
  /** The element to render into. */
  parent: Element;
  /** The host platform — the gate reads `canCollaborate` and nothing else. */
  platform: Platform;
  /** The session to drive the start/join/leave panel from, on a broker-capable host. */
  session?: CollabSession;
  /** A custom session UI, overriding the built-in panel. Takes precedence over `session`. */
  renderSession?: () => ComponentChildren;
}

/** Handle returned by {@link createCollabGate}. */
export interface CollabGate {
  /** Unmount the gate, leaving `parent` empty. */
  dispose: () => void;
}

function sessionUi(session?: CollabSession, renderSession?: () => ComponentChildren): ComponentChildren {
  if (renderSession) return renderSession();
  if (session) return <CollabSessionPanel session={session} />;
  return <p class="koi-collab-note">{NOT_WIRED_TEXT}</p>;
}

function CollabGateView({ platform, session, renderSession }: Omit<CollabGateOptions, 'parent'>) {
  if (!platform.canCollaborate) {
    return (
      <div class="koi-collab koi-collab-placeholder">
        <p class="koi-collab-placeholder-text">{PLACEHOLDER_TEXT}</p>
        <div class="koi-collab-placeholder-actions">
          <ExternalLink class="koi-collab-dl" href={DOWNLOADS_URL} platform={platform}>
            Download Koine Studio
          </ExternalLink>
          <ExternalLink class="koi-collab-dl-alt" href={INSTALL_GUIDE_URL} platform={platform}>
            Installation guide
          </ExternalLink>
        </div>
      </div>
    );
  }
  return <div class="koi-collab">{sessionUi(session, renderSession)}</div>;
}

/**
 * Mount the collaboration affordance inside `parent`. On a host that {@link Platform.canCollaborate} it
 * renders `renderSession()`; otherwise it renders the graceful desktop-only/relay placeholder.
 */
export function createCollabGate(opts: CollabGateOptions): CollabGate {
  render(
    <CollabGateView platform={opts.platform} session={opts.session} renderSession={opts.renderSession} />,
    opts.parent,
  );
  return {
    dispose() {
      render(null, opts.parent);
    },
  };
}
