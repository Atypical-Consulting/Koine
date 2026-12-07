// @vitest-environment happy-dom
// Task 4 of issue #481: the SESSION — the piece that turns a transport (Task 1), a presence layer
// (Task 2) and a CRDT binding (Task 3) into "two people are editing this model together".
//
// These specs run two real sessions against the in-memory reference broker and two real editors, so
// every assertion here is end-to-end within one realm: create → join → live edits → leave. The broker is
// the executable spec the Rust sidecar has to match (#481 Task 5), which is exactly why the session is
// pinned against it rather than against a hand-rolled transport double.
import { afterEach, describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import { createKoineEditor, type KoineEditor } from '@/editor/editor';
import { createInMemoryCollabBroker } from '@/host/collabTransport';
import { presenceField } from '@/editor/presence';
import { createCollabSession, type CollabSession } from '@/editor/collab/session';
import type { CollabParticipant, CollabPresence, CollabTransport } from '@/host/types';
import { EditorSelection } from '@codemirror/state';

const ADA: CollabParticipant = { id: 'ada', displayName: 'Ada', color: '#e8637c' };
const GRACE: CollabParticipant = { id: 'grace', displayName: 'Grace', color: '#54b8a0' };
const LINUS: CollabParticipant = { id: 'linus', displayName: 'Linus', color: '#7c8fe8' };

const editors: KoineEditor[] = [];
const sessions: CollabSession[] = [];

function editor(doc: string): KoineEditor {
  const parent = document.createElement('div');
  document.body.appendChild(parent);
  const ed = createKoineEditor({ parent, doc });
  editors.push(ed);
  return ed;
}

afterEach(async () => {
  while (sessions.length) await sessions.pop()?.leave();
  while (editors.length) editors.pop()?.destroy();
  document.body.innerHTML = '';
});

/** One broker, two participants, each with their own editor and session. */
function pair(authorityDoc = 'context Sales {}\n', joinerDoc = 'scratch buffer\n') {
  const broker = createInMemoryCollabBroker();
  const host = { editor: editor(authorityDoc), transport: broker.createTransport() };
  const guest = { editor: editor(joinerDoc), transport: broker.createTransport() };
  const hostSession = createCollabSession({ transport: host.transport, identity: ADA, editor: host.editor });
  const guestSession = createCollabSession({ transport: guest.transport, identity: GRACE, editor: guest.editor });
  sessions.push(hostSession, guestSession);
  return { host, guest, hostSession, guestSession };
}

function decorationCount(ed: KoineEditor): number {
  const field = ed.view.state.field(presenceField, false);
  if (!field) return 0;
  let n = 0;
  field.between(0, Number.MAX_SAFE_INTEGER, () => {
    n++;
  });
  return n;
}

describe('createCollabSession — create', () => {
  it('starts idle, sharing nothing', () => {
    const { hostSession } = pair();
    const state = hostSession.getState();
    expect(state.status).toBe('idle');
    expect(state.token).toBeNull();
    expect(state.authority).toBe(false);
    expect(state.canSave).toBe(false);
  });

  it('opens a session, becomes the document authority, and yields a join token', async () => {
    const { hostSession } = pair();

    const state = await hostSession.create();

    expect(state.status).toBe('live');
    expect(state.sessionId).toBeTruthy();
    expect(state.token).toBeTruthy();
    expect(state.authority).toBe(true);
    expect(state.canSave).toBe(true);
    expect(state.participants).toEqual([ADA]);
  });

  it('shares the creator\'s buffer as the session document (their buffer IS the model)', async () => {
    const { host, hostSession } = pair('context Sales {}\n');

    await hostSession.create();
    host.editor.view.dispatch({ changes: { from: 0, to: 0, insert: '// hi\n' } });

    expect(hostSession.getState().status).toBe('live');
    expect(host.editor.view.state.doc.toString()).toBe('// hi\ncontext Sales {}\n');
  });

  it('notifies subscribers on every state change, and stops after unsubscribe', async () => {
    const { hostSession } = pair();
    const seen: string[] = [];
    const off = hostSession.subscribe((s) => seen.push(s.status));

    await hostSession.create();
    expect(seen).toContain('live');

    off();
    const before = seen.length;
    await hostSession.leave();
    expect(seen).toHaveLength(before);
  });
});

describe('createCollabSession — join', () => {
  it('hydrates the joiner from the authoritative document, discarding their own buffer', async () => {
    const { guest, hostSession, guestSession } = pair('context Billing {}\n', 'scratch buffer\n');
    const created = await hostSession.create();

    const state = await guestSession.join(created.token ?? '');
    await Promise.resolve();

    expect(state.status).toBe('live');
    expect(guest.editor.view.state.doc.toString()).toBe('context Billing {}\n');
  });

  it('is never the authority, and says so through canSave', async () => {
    const { hostSession, guestSession } = pair();
    const created = await hostSession.create();

    const state = await guestSession.join(created.token ?? '');

    expect(state.authority).toBe(false);
    expect(state.canSave).toBe(false);
  });

  it('does NOT grant authority to a joiner presenting the creator\'s identity', async () => {
    // Identity is self-asserted and the token is the only credential, so authority must come from the
    // broker's answer — never from comparing ids. A joiner claiming to be Ada is still just a joiner.
    const broker = createInMemoryCollabBroker();
    const host = createCollabSession({ transport: broker.createTransport(), identity: ADA, editor: editor('a\n') });
    const impostor = createCollabSession({ transport: broker.createTransport(), identity: ADA, editor: editor('b\n') });
    sessions.push(host, impostor);

    const created = await host.create();
    const state = await impostor.join(created.token ?? '');

    expect(state.authority).toBe(false);
    expect(state.canSave).toBe(false);
    expect(host.getState().canSave).toBe(true);
  });

  it('reports an unknown token as an error state rather than throwing at the UI', async () => {
    const { guest, guestSession } = pair('a\n', 'scratch buffer\n');

    const state = await guestSession.join('not-a-real-token');

    expect(state.status).toBe('error');
    expect(state.error).toBeTruthy();
    expect(state.token).toBeNull();
    // A failed join must not have touched the buffer the user was working in.
    expect(guest.editor.view.state.doc.toString()).toBe('scratch buffer\n');
  });

  it('never puts the join token into the error message (it is a secret)', async () => {
    const { guestSession } = pair();
    const state = await guestSession.join('super-secret-token');
    expect(state.error ?? '').not.toContain('super-secret-token');
  });

  it('unbinds the previous session when a second one is entered', async () => {
    // Re-entering without detaching would leave the buffer mirroring a replica nobody is in any more,
    // and pushing every keystroke into a document that has been abandoned.
    const broker = createInMemoryCollabBroker();
    const first = createCollabSession({ transport: broker.createTransport(), identity: ADA, editor: editor('first\n') });
    const mover = { editor: editor('mine\n'), transport: broker.createTransport() };
    const second = createCollabSession({ transport: broker.createTransport(), identity: LINUS, editor: editor('second\n') });
    const moverSession = createCollabSession({ transport: mover.transport, identity: GRACE, editor: mover.editor });
    sessions.push(first, second, moverSession);
    const firstToken = (await first.create()).token ?? '';
    const secondToken = (await second.create()).token ?? '';

    await moverSession.join(firstToken);
    await Promise.resolve();
    await moverSession.join(secondToken);
    await Promise.resolve();

    mover.editor.view.dispatch({ changes: { from: 0, to: 0, insert: 'x' } });

    expect(second.getState().participants.map((p) => p.id).sort()).toEqual(['grace', 'linus']);
    expect(first.getState().participants.map((p) => p.id)).toEqual(['ada']);
    expect(mover.editor.view.state.doc.toString()).toBe('xsecond\n');
  });

  it('unbinds the editor when a join FAILS from a live session', async () => {
    // The failure path releases the replica, so the binding has to go with it: a buffer still mirroring
    // a destroyed `Y.Doc` pushes every subsequent keystroke into nothing, with no visible symptom.
    const { host, hostSession } = pair('context Sales {}\n');
    await hostSession.create();

    const failed = await hostSession.join('not-a-real-token');

    expect(failed.status).toBe('error');
    expect(() => host.editor.view.dispatch({ changes: { from: 0, to: 0, insert: 'x' } })).not.toThrow();
    expect(host.editor.view.state.doc.toString()).toBe('xcontext Sales {}\n');
    // The presence layer goes too: publishing a local caret into a session we are not in is the same
    // bug wearing a different hat.
    expect(host.editor.view.state.field(presenceField, false)).toBeUndefined();
  });

  it('sees the peers already in the room', async () => {
    const { hostSession, guestSession } = pair();
    const created = await hostSession.create();

    const state = await guestSession.join(created.token ?? '');

    expect(state.participants.map((p) => p.id).sort()).toEqual(['ada', 'grace']);
    expect(hostSession.getState().participants.map((p) => p.id).sort()).toEqual(['ada', 'grace']);
  });
});

describe('createCollabSession — live editing', () => {
  it('converges edits made on BOTH sides', async () => {
    const { host, guest, hostSession, guestSession } = pair('context Sales {}\n', 'scratch\n');
    const created = await hostSession.create();
    await guestSession.join(created.token ?? '');
    await Promise.resolve();

    host.editor.view.dispatch({ changes: { from: 0, to: 0, insert: '// from Ada\n' } });
    const end = guest.editor.view.state.doc.length;
    guest.editor.view.dispatch({ changes: { from: end, to: end, insert: '// from Grace\n' } });

    expect(host.editor.view.state.doc.toString()).toBe(guest.editor.view.state.doc.toString());
    expect(host.editor.view.state.doc.toString()).toContain('// from Ada');
    expect(host.editor.view.state.doc.toString()).toContain('// from Grace');
  });

  it('paints the peer\'s caret from their presence frames', async () => {
    const { host, guest, hostSession, guestSession } = pair('context Sales {}\n', 'scratch\n');
    const created = await hostSession.create();
    await guestSession.join(created.token ?? '');
    await Promise.resolve();

    guest.editor.view.dispatch({ selection: EditorSelection.single(2, 9) });

    // A caret widget plus a selection mark for Grace's range.
    expect(decorationCount(host.editor)).toBeGreaterThan(0);
  });

  it('drops a presence frame that claims OUR OWN participant id (no caret spoofing)', async () => {
    // A frame's identity is self-asserted and the token is the only credential, so a participant who
    // holds it can address a frame as anyone — including as you. Painting that would put a caret on
    // Ada's screen labelled "Ada", sitting somewhere she is not.
    const broker = createInMemoryCollabBroker();
    const host = { editor: editor('context Sales {}\n'), transport: broker.createTransport() };
    const hostSession = createCollabSession({ transport: host.transport, identity: ADA, editor: host.editor });
    sessions.push(hostSession);
    const created = await hostSession.create();

    const impostor = broker.createTransport();
    await impostor.start({ mode: 'join', token: created.token ?? '', identity: GRACE });
    const spoof: CollabPresence = { ...ADA, participantId: ADA.id, cursor: 3, selection: [{ from: 0, to: 5 }] };
    await impostor.sendPresence(spoof);

    expect(decorationCount(host.editor)).toBe(0);

    // ...but an honestly-addressed frame from the same peer IS painted, so this is a spoof guard and
    // not a presence layer that simply never renders.
    await impostor.sendPresence({ ...GRACE, participantId: GRACE.id, cursor: 3, selection: [{ from: 0, to: 5 }] });
    expect(decorationCount(host.editor)).toBeGreaterThan(0);
    await impostor.stop();
  });
});

describe('createCollabSession — reconnect', () => {
  it('re-merges edits typed while disconnected, losing nothing', async () => {
    const { host, guest, hostSession, guestSession } = pair('shared\n', 'scratch\n');
    const created = await hostSession.create();
    await guestSession.join(created.token ?? '');
    await Promise.resolve();

    // Grace drops off the network but keeps typing. Stopping the TRANSPORT under the session is exactly
    // that: the session still believes it is live, and its sends quietly go nowhere.
    await guest.transport.stop();
    const end = guest.editor.view.state.doc.length;
    guest.editor.view.dispatch({ changes: { from: end, to: end, insert: 'typed offline\n' } });
    expect(host.editor.view.state.doc.toString()).not.toContain('typed offline');

    const state = await guestSession.reconnect();

    expect(state.status).toBe('live');
    expect(host.editor.view.state.doc.toString()).toContain('typed offline');
    expect(host.editor.view.state.doc.toString()).toBe(guest.editor.view.state.doc.toString());
  });

  it('re-reads authority from the broker instead of carrying the old flag over', async () => {
    const { guest, hostSession, guestSession } = pair();
    const created = await hostSession.create();
    await guestSession.join(created.token ?? '');

    await guest.transport.stop();
    const state = await guestSession.reconnect();

    expect(state.authority).toBe(false);
    expect(state.canSave).toBe(false);
  });

  it('reports an error rather than throwing when there is no session to reconnect to', async () => {
    const { guestSession } = pair();
    const state = await guestSession.reconnect();
    expect(state.status).toBe('error');
    expect(state.error).toBeTruthy();
  });

  it('keeps the replica and the token when the reconnect itself FAILS, so it can be retried', async () => {
    const broker = createInMemoryCollabBroker();
    const hostEd = editor('shared\n');
    const guestEd = editor('scratch\n');
    const guestTransport = broker.createTransport();
    const hostSession = createCollabSession({ transport: broker.createTransport(), identity: ADA, editor: hostEd });
    const guestSession = createCollabSession({ transport: guestTransport, identity: GRACE, editor: guestEd });
    sessions.push(hostSession, guestSession);

    const created = await hostSession.create();
    await guestSession.join(created.token ?? '');
    await Promise.resolve();

    // Grace drops off and keeps typing, then her first reconnect attempt fails outright.
    await guestTransport.stop();
    const end = guestEd.view.state.doc.length;
    guestEd.view.dispatch({ changes: { from: end, to: end, insert: 'typed offline\n' } });
    const realStart = guestTransport.start.bind(guestTransport);
    guestTransport.start = () => Promise.reject(new Error('network down'));

    const failed = await guestSession.reconnect();

    expect(failed.status).toBe('error');
    // The replica holds the offline edits and the token is the only way back in — losing either here
    // would silently throw away work that the CRDT was supposed to protect.
    expect(failed.token).toBe(created.token);

    guestTransport.start = realStart;
    const recovered = await guestSession.reconnect();

    expect(recovered.status).toBe('live');
    expect(hostEd.view.state.doc.toString()).toContain('typed offline');
  });

  it('forgets peers that left while this participant was disconnected', async () => {
    const broker = createInMemoryCollabBroker();
    const guestTransport = broker.createTransport();
    const hostSession = createCollabSession({ transport: broker.createTransport(), identity: ADA, editor: editor('a\n') });
    const guestSession = createCollabSession({ transport: guestTransport, identity: GRACE, editor: editor('b\n') });
    sessions.push(hostSession, guestSession);
    const created = await hostSession.create();

    const linusTransport = broker.createTransport();
    await linusTransport.start({ mode: 'join', token: created.token ?? '', identity: LINUS });
    await guestSession.join(created.token ?? '');
    expect(guestSession.getState().participants.map((p) => p.id).sort()).toEqual(['ada', 'grace', 'linus']);

    // Grace goes offline, and Linus leaves while she is away — so she never sees his peer-leave event.
    await guestTransport.stop();
    await linusTransport.stop();

    await guestSession.reconnect();

    // The broker replays the room on re-join, so the reconnect must trust that replay over what this
    // participant remembered — otherwise a ghost caret and a ghost name outlive the person.
    expect(guestSession.getState().participants.map((p) => p.id).sort()).toEqual(['ada', 'grace']);
  });
});

describe('createCollabSession — leave', () => {
  it('tears the session down locally: presence dropped, buffer kept, token forgotten', async () => {
    const { host, hostSession, guestSession } = pair('context Sales {}\n');
    const created = await hostSession.create();
    await guestSession.join(created.token ?? '');
    await Promise.resolve();

    await hostSession.leave();

    const state = hostSession.getState();
    expect(state.status).toBe('left');
    expect(state.token).toBeNull(); // a token is a secret: don't keep it after the session ends
    expect(state.participants).toEqual([]);
    expect(state.canSave).toBe(false);
    expect(decorationCount(host.editor)).toBe(0);
    // The document survives — leaving a session must not cost you your work.
    expect(host.editor.view.state.doc.toString()).toBe('context Sales {}\n');
  });

  it('notifies the peers, who drop the leaver from their participant list', async () => {
    const { hostSession, guestSession } = pair();
    const created = await hostSession.create();
    await guestSession.join(created.token ?? '');

    await guestSession.leave();

    expect(hostSession.getState().participants.map((p) => p.id)).toEqual(['ada']);
  });

  it('stops mirroring edits in both directions', async () => {
    const { host, guest, hostSession, guestSession } = pair('shared\n', 'scratch\n');
    const created = await hostSession.create();
    await guestSession.join(created.token ?? '');
    await Promise.resolve();

    await guestSession.leave();
    host.editor.view.dispatch({ changes: { from: 0, to: 0, insert: 'after-leave ' } });

    expect(guest.editor.view.state.doc.toString()).not.toContain('after-leave');
  });

  it('is idempotent, and safe to call on a session that never started', async () => {
    const { hostSession } = pair();
    await hostSession.leave();
    await hostSession.leave();
    expect(hostSession.getState().status).toBe('left');
  });
});

// Issue #1806: snapshot-and-restart compaction. The authority rebuilds the replica from its text and
// every participant adopts it; the gate on all of this is that no keystroke is ever lost to the swap.
describe('createCollabSession — compaction (#1806)', () => {
  const sleep = (ms: number) => new Promise((r) => setTimeout(r, ms));
  const BASE = 'context Sales { aggregate Order { } }\n'.repeat(60);

  /** Wrap a transport's restart channel so a test can count restarts and hold them back. */
  function spyRestarts(transport: CollabTransport) {
    const orig = transport.sendRestart!.bind(transport);
    const spy = { sent: 0, held: [] as Uint8Array[], hold: false, deliver: orig };
    transport.sendRestart = (frame) => {
      spy.sent++;
      if (spy.hold) {
        spy.held.push(frame);
        return Promise.resolve();
      }
      return orig(frame);
    };
    return spy;
  }

  function churn(ed: KoineEditor, cycles: number): void {
    for (let i = 0; i < cycles; i++) {
      const at = (i * 37) % ed.view.state.doc.length;
      ed.view.dispatch({ changes: { from: at, insert: 'abc' } });
      ed.view.dispatch({ changes: { from: at, to: at + 3 } });
    }
  }

  function compactingPair(hostMs = 5, guestMs = 0, resyncIntervalMs?: number) {
    const broker = createInMemoryCollabBroker();
    const host = { editor: editor(BASE), transport: broker.createTransport() };
    const guest = { editor: editor('scratch\n'), transport: broker.createTransport() };
    const hostSpy = spyRestarts(host.transport);
    const guestSpy = spyRestarts(guest.transport);
    const hostSession = createCollabSession({
      transport: host.transport,
      identity: ADA,
      editor: host.editor,
      compactionIntervalMs: hostMs,
      needsCompaction: TIGHT,
      resyncIntervalMs,
    });
    const guestSession = createCollabSession({
      transport: guest.transport,
      identity: GRACE,
      editor: guest.editor,
      compactionIntervalMs: guestMs,
      needsCompaction: TIGHT,
      resyncIntervalMs,
    });
    sessions.push(hostSession, guestSession);
    return { broker, host, guest, hostSession, guestSession, hostSpy, guestSpy };
  }

  async function live(p: ReturnType<typeof compactingPair>) {
    const created = await p.hostSession.create();
    await p.guestSession.join(created.token ?? '');
    await Promise.resolve();
    expect(p.guest.editor.view.state.doc.toString()).toBe(BASE);
  }

  /** A tight budget so a short burst crosses it (the production floor needs thousands of keystrokes). */
  const TIGHT = (doc: Y.Doc, len: number) => Y.encodeStateAsUpdate(doc).byteLength > len * 1.3;
  const text = (ed: KoineEditor) => ed.view.state.doc.toString();

  it('compacts on the authority and both buffers still converge afterwards', async () => {
    const p = compactingPair();
    await live(p);

    churn(p.host.editor, 70);
    await sleep(40);

    expect(p.hostSpy.sent).toBeGreaterThan(0);
    expect(text(p.guest.editor)).toBe(text(p.host.editor));
    // Still live in both directions on the new replica.
    p.host.editor.view.dispatch({ changes: { from: 0, insert: '// host\n' } });
    p.guest.editor.view.dispatch({ changes: { from: text(p.guest.editor).length, insert: '// guest\n' } });
    expect(text(p.guest.editor)).toBe(text(p.host.editor));
    expect(text(p.host.editor)).toContain('// host\n');
    expect(text(p.host.editor)).toContain('// guest\n');
  });

  it('only the authority compacts: a joiner whose replica crosses the budget does nothing', async () => {
    const p = compactingPair(0, 5); // authority timer off, joiner timer on
    await live(p);

    churn(p.guest.editor, 70);
    await sleep(40);

    expect(p.guestSpy.sent).toBe(0);
    expect(p.hostSpy.sent).toBe(0);
  });

  it('keeps what a peer typed while the restart was still in flight', async () => {
    const p = compactingPair();
    await live(p);
    p.hostSpy.hold = true; // the restart frame is "on the wire" and has not reached the guest

    churn(p.host.editor, 70);
    await sleep(40);
    expect(p.hostSpy.held.length).toBeGreaterThan(0);
    p.guest.editor.view.dispatch({ changes: { from: 0, insert: 'TYPED-IN-WINDOW ' } });

    p.hostSpy.hold = false;
    await p.hostSpy.deliver(p.hostSpy.held[0]);

    expect(text(p.guest.editor)).toContain('TYPED-IN-WINDOW ');
    expect(text(p.host.editor)).toBe(text(p.guest.editor));
    expect(text(p.host.editor)).toContain('TYPED-IN-WINDOW ');
  });

  /** Hold a transport's ordinary updates back (they are "on the wire"), to release them later in order. */
  function holdUpdates(transport: CollabTransport) {
    const orig = transport.send.bind(transport);
    const held: Uint8Array[] = [];
    transport.send = (update) => {
      held.push(update);
      return Promise.resolve();
    };
    return async () => {
      transport.send = orig;
      for (const update of held.splice(0)) await orig(update);
    };
  }

  it('does not duplicate a third party\'s in-window edit that reached a peer before the restart (#2030)', async () => {
    const p = compactingPair();
    await live(p);
    const linus = editor('scratch\n');
    const linusSession = createCollabSession({
      transport: p.broker.createTransport(),
      identity: LINUS,
      editor: linus,
      compactionIntervalMs: 0,
    });
    sessions.push(linusSession);
    await linusSession.join(p.hostSession.getState().token ?? '');
    expect(text(linus)).toBe(BASE);
    p.hostSpy.hold = true; // the restart is on the wire to both peers

    churn(p.host.editor, 70);
    await sleep(40);
    expect(p.hostSpy.held.length).toBeGreaterThan(0);
    // Linus types in the window: it reaches Grace (same old replica) but is stale at the authority.
    linus.view.dispatch({ changes: { from: 0, insert: 'LINUS-EDIT ' } });
    expect(text(p.guest.editor)).toContain('LINUS-EDIT ');

    p.hostSpy.hold = false;
    await p.hostSpy.deliver(p.hostSpy.held[0]);

    const count = (s: string) => s.split('LINUS-EDIT ').length - 1;
    expect(count(text(p.host.editor))).toBe(1);
    expect(text(p.guest.editor)).toBe(text(p.host.editor));
    expect(text(linus)).toBe(text(p.host.editor));
  });

  it('a peer that is behind the authority replays its own deletions too, and keeps what it had not received (#2030)', async () => {
    const p = compactingPair();
    await live(p);
    p.hostSpy.hold = true;
    const releaseHostUpdates = holdUpdates(p.host.transport); // Grace falls behind the authority

    p.host.editor.view.dispatch({ changes: { from: 0, insert: 'HOST-EDIT ' } });
    churn(p.host.editor, 70);
    await sleep(40);
    expect(p.hostSpy.held.length).toBeGreaterThan(0);
    expect(text(p.guest.editor)).not.toContain('HOST-EDIT ');
    // Grace deletes "Sales " from the first line — an edit the old insert-only replay would have lost.
    expect(text(p.guest.editor).slice(8, 14)).toBe('Sales ');
    p.guest.editor.view.dispatch({ changes: { from: 8, to: 14 } });

    p.hostSpy.hold = false;
    await p.hostSpy.deliver(p.hostSpy.held[0]);
    await releaseHostUpdates();

    expect(text(p.host.editor).startsWith('HOST-EDIT context { aggregate Order')).toBe(true);
    expect(text(p.guest.editor)).toBe(text(p.host.editor));
  });

  it('throttles the authority\'s restart re-sends to a peer typing on the retired replica (#2030)', async () => {
    const p = compactingPair();
    await live(p);
    p.hostSpy.hold = true;

    churn(p.host.editor, 70);
    await sleep(40);
    expect(p.hostSpy.sent).toBe(1); // the compaction itself
    for (let i = 0; i < 20; i++) p.guest.editor.view.dispatch({ changes: { from: 0, insert: 'x' } });

    // Twenty stale updates, one re-send — not a storm fanned out to every peer.
    expect(p.hostSpy.sent).toBe(2);
    p.hostSpy.hold = false;
    await p.hostSpy.deliver(p.hostSpy.held[1]);
    expect(text(p.guest.editor)).toBe(text(p.host.editor));
    expect(text(p.host.editor).startsWith('x'.repeat(20))).toBe(true);
  });

  it('bounds the queue of updates that overtook a missed restart, and asks for the restart again (#2030)', async () => {
    const p = compactingPair();
    await live(p);
    p.hostSpy.hold = true; // the guest never receives the compaction's restart

    churn(p.host.editor, 70);
    await sleep(40);
    expect(p.hostSpy.sent).toBe(1);
    // 300 updates on the new replica reach the guest ahead of a restart it never got.
    for (let i = 0; i < 300; i++) p.host.editor.view.dispatch({ changes: { from: 0, insert: 'h' } });

    // The guest never typed, so this re-send can only be its resync request — sent once, not per update.
    expect(p.hostSpy.sent).toBe(2);
    p.hostSpy.hold = false;
    // The worst order: the ORIGINAL restart lands first (its snapshot predates the dropped updates), then
    // the re-send, which carries the authority's current replica — so the dropped updates are not lost.
    await p.hostSpy.deliver(p.hostSpy.held[0]);
    await p.hostSpy.deliver(p.hostSpy.held[1]);
    expect(text(p.guest.editor)).toBe(text(p.host.editor));
    expect(text(p.host.editor).startsWith('h'.repeat(300))).toBe(true);
  });

  it('a quiet peer that missed the restart asks for it again after one interval (#2030)', async () => {
    const p = compactingPair(5, 0, 20);
    await live(p);
    p.hostSpy.hold = true;

    churn(p.host.editor, 70);
    await sleep(40);
    const sentAfterCompaction = p.hostSpy.sent;
    p.host.editor.view.dispatch({ changes: { from: 0, insert: 'NEW ' } }); // queued: a generation ahead
    await sleep(60);

    expect(p.hostSpy.sent).toBe(sentAfterCompaction + 1);
    p.hostSpy.hold = false;
    await p.hostSpy.deliver(p.hostSpy.held[p.hostSpy.held.length - 1]);
    expect(text(p.guest.editor)).toBe(text(p.host.editor));
    expect(text(p.host.editor).startsWith('NEW ')).toBe(true);
  });

  it('a peer that missed the restart re-hydrates on reconnect instead of diffing against a replica that never saw it', async () => {
    const p = compactingPair(5, 0, 20);
    await live(p);
    p.hostSpy.hold = true; // the guest never receives the restart frame

    churn(p.host.editor, 70);
    await sleep(40);
    p.guest.editor.view.dispatch({ changes: { from: 0, insert: 'OFFLINE-EDIT ' } });
    p.hostSpy.hold = false;

    await p.guestSession.reconnect();
    await sleep(40); // the re-send it triggers is throttled behind the one the guest never got

    expect(text(p.guest.editor)).toContain('OFFLINE-EDIT ');
    expect(text(p.host.editor)).toBe(text(p.guest.editor));
    expect(text(p.host.editor)).toContain('OFFLINE-EDIT ');
  });
});

describe('createCollabSession — the replica stays inside the session', () => {
  it('publishes no CRDT handle on its state: the buffer is the only thing anyone else reads', async () => {
    const { host, hostSession } = pair('context Sales {}\n');
    await hostSession.create();

    const values: unknown[] = Object.values({ ...hostSession.getState() });
    expect(values.some((v) => v instanceof Y.Doc || v instanceof Y.Text)).toBe(false);
    expect(host.editor.view.state.doc.toString()).toBe('context Sales {}\n');
  });
});
