// The collaboration SESSION for Koine Studio (issue #481 Task 4, Phase 2 of #259) — the object that
// composes the three pieces that shipped before it into an actual co-editing session:
//
//   * the `Platform` transport (#481 Task 1) — moves opaque CRDT updates and presence frames,
//   * the presence layer (#481 Task 2) — paints remote carets and publishes the local one,
//   * the CRDT binding (#481 Task 3) — keeps this buffer and the shared replica converged.
//
// It owns the `Y.Doc`, the session lifecycle (create / join / reconnect / leave), the participant list,
// and the one question the UI cares about most: **who owns the canonical save.**
//
// Three rules earn their own note, because each of them is a way a session can quietly go wrong:
//
//   1. **Authority is what the BROKER said, never what a client claims.** `CollabSessionInfo.authority`
//      is the only source; nothing here ever compares participant ids to decide who owns the document.
//      Identity is self-asserted and the join token is the only credential, so id-comparison would hand
//      authority to anyone who echoed the creator's id — and two participants each believing they own
//      the canonical save is a lost-write bug. Re-read on every (re)connect, never carried over.
//   2. **The token is a secret.** It grants edit access to the model. It is never logged, never put in
//      an error message, and dropped from the session state the moment the session ends.
//   3. **Nothing in here reaches the compiler.** Sessions are a Studio runtime concern; the `.koi`
//      semantic model and the emitters never learn they exist.
//
// The session never rejects. Every failure (an unknown token, a transport that won't start) resolves to
// a state with `status: 'error'` and a human-readable `error`, so a UI path can render it and no
// collaboration affordance can ever throw at the user — the same contract `CollabGate` applies to a
// host that cannot broker at all.
import * as Y from 'yjs';
import type { EditorView } from '@codemirror/view';
import { ChangeSet, Text } from '@codemirror/state';
import type { CollabParticipant, CollabPresence, CollabTransport } from '@/host/types';
import { setRemotePresence, type PresenceSource } from '@/editor/presence';
import { deltaToChanges, fromCrdt, sharedText, type CrdtBinding } from '@/editor/collab/crdtBinding';
import {
  compactReplica,
  decodeRestart,
  encodeRestart,
  shouldCompact,
  stampUpdate,
  unstampUpdate,
} from '@/editor/collab/compaction';

/**
 * The Yjs origin the session stamps on updates that arrived FROM a peer, so its own `doc.on('update')`
 * relay can tell "someone else's change, already on the wire" from "our change, needs broadcasting".
 * Without it every inbound update is immediately rebroadcast and the session floods itself.
 */
const REMOTE_ORIGIN = Symbol('koine.collab.remote');

/**
 * How many updates from a generation we have not adopted yet a peer queues (#2030). Past it the oldest
 * is dropped and the peer asks for the restart again — the re-sent frame carries the authority's
 * CURRENT replica, so whatever was dropped is in it.
 */
const MAX_FUTURE_UPDATES = 256;

/** Default for {@link CollabSessionOptions.resyncIntervalMs} (#2030). */
const DEFAULT_RESYNC_INTERVAL_MS = 1_000;

/** A Yjs update that changes nothing: the body of a peer's resync request. */
const EMPTY_UPDATE = Y.encodeStateAsUpdate(new Y.Doc());

function isEmptyUpdate(update: Uint8Array): boolean {
  return update.length === EMPTY_UPDATE.length && update.every((b, i) => b === EMPTY_UPDATE[i]);
}

/** How often the document authority checks whether the replica has outgrown its budget (#1806). */
const DEFAULT_COMPACTION_INTERVAL_MS = 30_000;

/** The single contiguous edit that turns `from` into `to` (common prefix/suffix trimmed), or null if equal. */
function minimalChange(from: string, to: string): { from: number; to: number; insert: string } | null {
  if (from === to) return null;
  let start = 0;
  const max = Math.min(from.length, to.length);
  while (start < max && from[start] === to[start]) start++;
  let endFrom = from.length;
  let endTo = to.length;
  while (endFrom > start && endTo > start && from[endFrom - 1] === to[endTo - 1]) {
    endFrom--;
    endTo--;
  }
  return { from: start, to: endFrom, insert: to.slice(start, endTo) };
}

/**
 * Past this many logged ops a peer stops recording and falls back to the text-diff replay. The log is
 * reset on every replica swap, so it only grows this large when the authority never compacts.
 */
const MAX_LOGGED_OPS = 20_000;

/** One change to the shared text, as this peer saw it land (#2030). */
interface LoggedOp {
  /** The change, against the text just before it. */
  readonly change: ChangeSet;
  /** Its inverse, so the log can rewind the mirror to any earlier point. */
  readonly inverse: ChangeSet;
  /** Typed here (true) or received from a peer (false). */
  readonly local: boolean;
  /** Whether it created items under our client id: only those are visible in a state vector. */
  readonly inserts: boolean;
  /** Our Yjs clock before the transaction — its first inserted item's clock when `inserts`. */
  readonly clockBefore: number;
}

/** True iff `remote` has seen operations that `local` has not (per-client clock comparison). */
function isBehind(local: Y.Doc, remoteStateVector: Uint8Array): boolean {
  const mine = Y.decodeStateVector(Y.encodeStateVector(local));
  for (const [client, clock] of Y.decodeStateVector(remoteStateVector)) {
    if ((mine.get(client) ?? 0) < clock) return true;
  }
  return false;
}

/** Where a session lives out its life. `error` is terminal for the attempt, not for the object. */
export type CollabSessionStatus = 'idle' | 'connecting' | 'live' | 'left' | 'error';

/** Everything the UI renders a session from. Immutable; a new object is published on every change. */
export interface CollabSessionState {
  readonly status: CollabSessionStatus;
  /** Opaque session id, for diagnostics. Null unless live. */
  readonly sessionId: string | null;
  /** The join token to hand a second participant. A SECRET — never log it. Null unless live. */
  readonly token: string | null;
  /** True iff the BROKER admitted this participant as the session creator. */
  readonly authority: boolean;
  /**
   * Whether this participant may write the canonical `.koi` to disk. Today that is exactly
   * {@link authority} — a separate field because "who owns the save" is the question the UI asks, and
   * it is the one that must stay true if authority handoff ever lands.
   */
  readonly canSave: boolean;
  /** Everyone in the session, this participant included. */
  readonly participants: readonly CollabParticipant[];
  /** Why the last attempt failed, in the user's terms. Never contains the token. */
  readonly error: string | null;
}

export interface CollabSession {
  /** The current state. Cheap; safe to call in a render. */
  getState: () => CollabSessionState;
  /** Observe state changes. Returns the unsubscribe function. */
  subscribe: (listener: (state: CollabSessionState) => void) => () => void;
  /**
   * Open a session over this participant's buffer and become the document authority. Their buffer IS
   * the session document — it is seeded into the replica as-is.
   */
  create(): Promise<CollabSessionState>;
  /**
   * Join an existing session by token. The joiner's own buffer is DISCARDED and replaced by the
   * session's document (the spec's late-join rule: hydrate from the authoritative state, not from
   * update history) — the authority answers the join by broadcasting its full replica.
   */
  join(token: string): Promise<CollabSessionState>;
  /**
   * Re-attach after the transport dropped. Re-joins with the session's token and re-broadcasts the whole
   * local replica, so everything typed while offline merges into every peer with nothing lost. Authority
   * is re-read from the broker's answer, never carried over.
   */
  reconnect(): Promise<CollabSessionState>;
  /**
   * Leave: peers are notified, remote carets are dropped, the replica is released and the token
   * forgotten. The local buffer is left exactly as it is — leaving a session must never cost you work.
   * Idempotent.
   */
  leave(): Promise<void>;
}

/**
 * The slice of the editor a session drives. `KoineEditor` satisfies it structurally; declaring the
 * narrow port keeps the session testable and stops it reaching for editor features it has no business
 * touching.
 */
export interface CollabEditorPort {
  readonly view: EditorView;
  setPresenceEnabled(on: boolean, source?: PresenceSource): void;
  setCrdtEnabled(on: boolean, bind?: CrdtBinding): void;
}

export interface CollabSessionOptions {
  /** The transport the host brokered — one per session (`Platform.createCollabTransport`). */
  readonly transport: CollabTransport;
  /** How this participant introduces itself to its peers. */
  readonly identity: CollabParticipant;
  /** The editor whose buffer is shared. */
  readonly editor: CollabEditorPort;
  /**
   * How often (ms) the authority checks whether the replica needs compacting; `0` disables it. Only
   * transports that carry restart frames (`sendRestart`) ever compact. Default 30 s (#1806).
   */
  readonly compactionIntervalMs?: number;
  /**
   * At most one restart re-send (authority) or resync request (peer) per this many ms; one suppressed in
   * the window goes out when it ends (if the session is still live). A peer also asks for a restart it
   * has waited this long for. Default 1 s (#2030).
   */
  readonly resyncIntervalMs?: number;
  /** Decides whether the replica has outgrown its budget. Defaults to {@link shouldCompact}; tests inject a tight one. */
  readonly needsCompaction?: (doc: Y.Doc, textLength: number) => boolean;
}

const IDLE: CollabSessionState = {
  status: 'idle',
  sessionId: null,
  token: null,
  authority: false,
  canSave: false,
  participants: [],
  error: null,
};

/** A presence frame is untrusted wire data; anything malformed is dropped before it reaches the editor. */
function isRenderablePresence(frame: CollabPresence | null | undefined): frame is CollabPresence {
  return !!frame && typeof frame.participantId === 'string' && frame.participantId.length > 0;
}

export function createCollabSession({
  transport,
  identity,
  editor,
  compactionIntervalMs = DEFAULT_COMPACTION_INTERVAL_MS,
  needsCompaction = shouldCompact,
  resyncIntervalMs = DEFAULT_RESYNC_INTERVAL_MS,
}: CollabSessionOptions): CollabSession {
  let state: CollabSessionState = IDLE;
  const listeners = new Set<(state: CollabSessionState) => void>();
  /** Peers only — `identity` is added when the participant list is published. */
  const peers = new Map<string, CollabParticipant>();
  /** The latest frame per peer. Presence is a snapshot, so a newer frame simply replaces the last. */
  const presence = new Map<string, CollabPresence>();
  let doc: Y.Doc | null = null;
  let handlersAttached = false;
  /**
   * The replica generation (#1806). Every update is stamped with it, so an update written against a
   * replica that has since been compacted is recognised and dropped instead of being applied to a
   * replica it was never part of. Null on a joiner until the first frame tells it which one is current.
   */
  let epoch: number | null = null;
  /**
   * The authority's last restart, minus its snapshot: re-sent to a peer that missed it, with the CURRENT
   * replica as the snapshot so nothing that landed since is lost to the late peer.
   */
  let lastRestart: { epoch: number; oldStateVector: Uint8Array } | null = null;
  /** When the last re-send / resync request went out, and the one waiting for the window to end. */
  let lastResyncAt = -Infinity;
  let resyncTimer: ReturnType<typeof setTimeout> | null = null;
  /** Updates stamped with a generation we have not adopted yet (they overtook the restart frame). */
  let futureUpdates: Uint8Array[] = [];
  /**
   * A peer's per-replica op log (#2030) and the text it leads to. At a restart the authority's old state
   * vector says which of our ops it had acknowledged; the log is what lets us replay exactly the rest.
   * Null while not recording (the authority never replays) or after it overflowed.
   */
  let opLog: LoggedOp[] | null = null;
  let mirror: Text = Text.empty;
  let compactTimer: ReturnType<typeof setInterval> | null = null;

  function publish(patch: Partial<CollabSessionState>): CollabSessionState {
    state = { ...state, ...patch };
    // Copy first: a listener that unsubscribes (or subscribes) while being notified must not mutate the
    // set mid-iteration.
    for (const listener of [...listeners]) listener(state);
    return state;
  }

  function participantList(): readonly CollabParticipant[] {
    return [identity, ...peers.values()];
  }

  function paintPresence(): void {
    setRemotePresence(editor.view, [...presence.values()]);
  }

  /** Broadcast the entire replica. How a late joiner is hydrated, and how a reconnect re-merges. */
  function broadcastFullState(): void {
    if (!doc) return;
    void transport.send(stampUpdate(epoch ?? 0, Y.encodeStateAsUpdate(doc)));
  }

  /** Register the transport handlers once — they outlive an individual connection, exactly as the
   *  transport contract promises ("the `on*` handlers stay registered so a reconnect can `start` again"). */
  function attachHandlers(): void {
    if (handlersAttached) return;
    handlersAttached = true;

    transport.onUpdate((bytes) => receiveUpdate(bytes));
    transport.onRestart?.((frame) => adoptRestart(frame));

    transport.onPresence((frame) => {
      if (!isRenderablePresence(frame)) return;
      // A peer holding the token can address a frame as anyone — including as us. Rendering that would
      // put a caret labelled with our own name somewhere we are not, so our id is ours alone.
      if (frame.participantId === identity.id) return;
      presence.set(frame.participantId, frame);
      paintPresence();
    });

    transport.onPeerJoin((peer) => {
      if (!peer || typeof peer.id !== 'string') return;
      peers.set(peer.id, peer);
      // The authority answers a join with the whole document: that is what makes a late joiner hydrate
      // from the authoritative state rather than from a replay of update history. Only the authority
      // does it, so N participants don't each send a full copy for every arrival.
      if (state.authority) broadcastFullState();
      publish({ participants: participantList() });
    });

    transport.onPeerLeave((participantId) => {
      peers.delete(participantId);
      // Their caret goes with them — presence carries no authority and must never outlive its owner.
      if (presence.delete(participantId)) paintPresence();
      publish({ participants: participantList() });
    });
  }

  /** Start a fresh replica and relay every locally-originated update onto the wire. */
  function openReplica(): Y.Doc {
    doc?.destroy();
    epoch = null;
    lastRestart = null;
    futureUpdates = [];
    cancelResync();
    return bindReplica(new Y.Doc());
  }

  /** Make `fresh` the session's replica and relay its locally-originated updates onto the wire. */
  function bindReplica(fresh: Y.Doc): Y.Doc {
    fresh.on('update', (update: Uint8Array, origin: unknown) => {
      // What we just received from a peer is already on the wire; re-sending it is the session-level
      // echo loop (the binding guards the editor-level one).
      if (origin === REMOTE_ORIGIN) return;
      void transport.send(stampUpdate(epoch ?? 0, update));
    });
    const text = sharedText(fresh);
    mirror = Text.of(text.toJSON().split('\n'));
    opLog = transport.onRestart ? [] : null;
    text.observe((event) => logOp(fresh, event));
    doc = fresh;
    return fresh;
  }

  /** Record one change to the shared text in the op log (peers only: the authority never replays). */
  function logOp(owner: Y.Doc, event: Y.YTextEvent): void {
    if (!opLog || owner !== doc || state.authority) return;
    const specs = deltaToChanges(event.delta, mirror.length);
    if (!specs || opLog.length >= MAX_LOGGED_OPS) {
      opLog = null; // the log can no longer be trusted; adoptRestart falls back to the text diff
      return;
    }
    const change = ChangeSet.of(specs, mirror.length);
    const { transaction } = event;
    const clockBefore = transaction.beforeState.get(owner.clientID) ?? 0;
    opLog.push({
      change,
      inverse: change.invert(mirror),
      local: transaction.origin !== REMOTE_ORIGIN,
      inserts: (transaction.afterState.get(owner.clientID) ?? 0) > clockBefore,
      clockBefore,
    });
    mirror = change.apply(mirror);
  }

  /**
   * Our own ops the authority had NOT acknowledged when it snapshotted (#2030), rebased past every peer's
   * op so they apply last: `mine` applies to `base`, which is the buffer with exactly those ops taken out.
   * The ack point is the authority's old state-vector entry for our client id. Ops travel in order, so
   * the authority holding any insert of ours means it held every op we sent before it; a trailing
   * delete-only op is treated as un-acked, which is harmless — re-deleting gone text maps to nothing.
   * Null when there is no usable log.
   */
  function unackedOwnOps(oldStateVector: Uint8Array): { base: Text; mine: ChangeSet } | null {
    if (!opLog || !doc) return null;
    const acked = Y.decodeStateVector(oldStateVector).get(doc.clientID) ?? 0;
    let first = 0;
    opLog.forEach((op, i) => {
      if (op.local && op.inserts && op.clockBefore < acked) first = i + 1;
    });
    let base = mirror;
    for (let i = opLog.length - 1; i >= first; i--) base = opLog[i].inverse.apply(base);
    let mine = ChangeSet.empty(base.length);
    for (const op of opLog.slice(first)) {
      if (op.local) {
        mine = mine.compose(op.change);
      } else {
        // A peer's op landed on top of ours: move it underneath, and ours over it.
        const theirs = op.change.map(mine.invert(base));
        mine = mine.map(theirs);
        base = theirs.apply(base);
      }
    }
    return { base, mine };
  }

  /** An inbound update: apply it iff it belongs to the replica generation we are on. */
  function receiveUpdate(bytes: Uint8Array): void {
    const stamped = unstampUpdate(bytes);
    if (!doc || !stamped) return;
    // A peer's resync request carries nothing; a joiner must not learn a (retired) generation from it.
    if (epoch === null && isEmptyUpdate(stamped.update)) return;
    epoch ??= stamped.epoch; // a joiner learns the current generation from the authority's full state
    if (stamped.epoch === epoch) {
      Y.applyUpdate(doc, stamped.update, REMOTE_ORIGIN);
    } else if (((stamped.epoch - epoch) & 0xff) < 128) {
      futureUpdates.push(bytes); // overtook the restart frame; replayed once we adopt that generation
      if (futureUpdates.length > MAX_FUTURE_UPDATES) {
        // The restart frame is not coming on its own. Drop the oldest and ask for it again now: the
        // re-sent frame carries the authority's current replica, so what was dropped is in it.
        futureUpdates.shift();
        resyncSoon();
      } else if (futureUpdates.length === 1) {
        // Usually the restart frame is just behind; if it still has not come one interval from now, ask.
        resyncSoon(resyncIntervalMs);
      }
    } else if (state.authority && lastRestart) {
      // A peer still on a retired replica (it was offline across the swap). Hand it the restart so it
      // adopts the snapshot and re-applies what it typed, rather than diffing against a replica that
      // never saw its history. Throttled: the frame fans out to every peer, and a peer typing on the old
      // replica sends one stale update per keystroke.
      resyncSoon();
    }
  }

  /**
   * The throttled resync: the authority re-sends its restart (with the CURRENT replica as the snapshot),
   * a peer still waiting on one asks for it with an empty update stamped with its retired generation —
   * any stale update makes the authority re-send, and an empty one changes nothing for anyone else.
   */
  function resyncSoon(minDelay = 0): void {
    const wait = Math.max(minDelay, lastResyncAt + resyncIntervalMs - Date.now());
    if (wait <= 0) resync();
    else resyncTimer ??= setTimeout(resync, wait);
  }

  function resync(): void {
    resyncTimer = null;
    // ponytail: a resync due while the connection is down is dropped, not deferred; the next stale
    // update (or the reconnect's own full-state broadcast) triggers it again.
    if (!doc || state.status !== 'live') return;
    lastResyncAt = Date.now();
    if (state.authority && lastRestart) {
      void transport.sendRestart?.(encodeRestart({ ...lastRestart, snapshot: Y.encodeStateAsUpdate(doc) }));
    } else if (!state.authority && epoch !== null && futureUpdates.length > 0) {
      void transport.send(stampUpdate(epoch, EMPTY_UPDATE));
    }
  }

  function cancelResync(): void {
    if (resyncTimer !== null) clearTimeout(resyncTimer);
    resyncTimer = null;
  }

  /** Swap the editor onto `next` (a replica of generation `nextEpoch`), keeping the editor's cursor. */
  function swapReplica(next: Y.Doc, nextEpoch: number, hydrate: 'editor' | 'crdt'): void {
    editor.setCrdtEnabled(false);
    doc?.destroy();
    epoch = nextEpoch;
    bindReplica(next);
    editor.setCrdtEnabled(true, { text: sharedText(next), hydrate });
  }

  /** A peer received the authority's restart: adopt the compacted replica without losing local typing. */
  function adoptRestart(bytes: Uint8Array): void {
    const frame = decodeRestart(bytes);
    if (!frame || !doc || state.authority) return;
    if (epoch === frame.epoch) {
      // A re-send of the generation we are already on: its snapshot is the authority's CURRENT state of
      // this same replica, so merging it fills in any update we dropped from a full queue (idempotent).
      Y.applyUpdate(doc, frame.snapshot, REMOTE_ORIGIN);
      return;
    }
    // Only ever move FORWARD: a delayed or re-sent older restart must not roll a newer replica back.
    if (epoch !== null && ((frame.epoch - epoch) & 0xff) >= 128) return;
    const fresh = new Y.Doc();
    Y.applyUpdate(fresh, frame.snapshot, REMOTE_ORIGIN);
    const snapshotText = sharedText(fresh).toJSON();
    const view = editor.view;
    const buffer = view.state.doc.toString();

    // Whatever we typed that the authority had not acknowledged lives only in the retired replica, so it
    // is re-applied as text — OUR ops only (#2030): a third party's in-window edit is theirs to replay,
    // and replaying it here too would duplicate it. Rebased onto the snapshot through the diff between
    // "the buffer without our un-acked ops" and the snapshot, which also covers ops the authority had and
    // we had not received. A joiner that has not hydrated yet holds a scratch buffer and replays nothing.
    // The ack point is keyed by our client id on the replica the authority just retired, so the log only
    // applies when that is the replica we are on — a peer that missed two compactions takes the text diff.
    const own = epoch !== null && frame.epoch === ((epoch + 1) & 0xff) ? unackedOwnOps(frame.oldStateVector) : null;
    let replay: ChangeSet | { from: number; to: number; insert: string } | null = null;
    if (own) {
      const toSnap = minimalChange(own.base.toString(), snapshotText);
      replay = own.mine.empty ? null : own.mine.map(ChangeSet.of(toSnap ? [toSnap] : [], own.base.length));
    } else if (epoch !== null) {
      // No op log (it overflowed): fall back to the text diff. A peer that is also missing ops the
      // authority had seen cannot tell its own typing from what it has not received, so it replays only
      // a PURE insertion and otherwise adopts the snapshot as-is.
      replay = minimalChange(snapshotText, buffer);
      if (replay && isBehind(doc, frame.oldStateVector)) replay = replay.from === replay.to && replay.insert ? replay : null;
    }

    swapReplica(fresh, frame.epoch, 'crdt');
    // Buffer -> snapshot in one dispatch (annotated so the binding does not echo it), then the replay
    // as an ordinary edit so it flows into the new replica and out to every peer.
    const toSnapshot = minimalChange(buffer, snapshotText);
    if (toSnapshot) view.dispatch({ changes: toSnapshot, annotations: fromCrdt.of(true) });
    if (replay) view.dispatch({ changes: replay });

    const queued = futureUpdates;
    futureUpdates = [];
    for (const update of queued) receiveUpdate(update);
  }

  /** The authority's compaction: rebuild the replica from its text and tell every peer to do the same. */
  function compactIfNeeded(): void {
    if (!state.authority || state.status !== 'live' || !doc || !transport.sendRestart) return;
    if (!needsCompaction(doc, sharedText(doc).length)) return;
    const old = doc;
    const next = compactReplica(old);
    const nextEpoch = ((epoch ?? 0) + 1) & 0xff;
    const restart = { epoch: nextEpoch, oldStateVector: Y.encodeStateVector(old) };
    const frame = encodeRestart({ ...restart, snapshot: Y.encodeStateAsUpdate(next) });
    // Synchronous, so nothing is applied in between: updates written against the old replica carry the
    // old stamp from here on and are dropped, and their senders re-apply them when they adopt.
    swapReplica(next, nextEpoch, 'editor');
    lastRestart = restart;
    void transport.sendRestart(frame);
  }

  function startCompaction(): void {
    stopCompaction();
    if (compactionIntervalMs > 0 && state.authority && transport.sendRestart) {
      compactTimer = setInterval(compactIfNeeded, compactionIntervalMs);
    }
  }

  function stopCompaction(): void {
    if (compactTimer !== null) clearInterval(compactTimer);
    compactTimer = null;
  }

  /** Bind the editor to the replica and start publishing this participant's presence. */
  function attachEditor(authority: boolean): void {
    if (!doc) return;
    if (authority) epoch = 0;
    editor.setCrdtEnabled(true, { text: sharedText(doc), hydrate: authority ? 'editor' : 'crdt' });
    editor.setPresenceEnabled(true, {
      publish: (local) => {
        void transport.sendPresence({
          participantId: identity.id,
          displayName: identity.displayName,
          color: identity.color,
          cursor: local.cursor,
          selection: local.selection,
        });
      },
    });
  }

  /** Unbind the editor and drop every remote caret. Shared by `leave` and by re-entering a session. */
  function detachEditor(): void {
    presence.clear();
    paintPresence(); // repaint (to nothing) while the layer is still attached to receive it
    editor.setPresenceEnabled(false);
    editor.setCrdtEnabled(false);
    peers.clear();
  }

  /**
   * Report a failed attempt. `keepSession` is the difference between "this session is over" and "this
   * connection dropped": a failed RECONNECT must keep the replica and the token, because the replica
   * holds everything typed while offline and the token is the only way back in.
   */
  function fail(message: string, keepSession = false): CollabSessionState {
    return keepSession
      ? publish({ status: 'error', error: message })
      : publish({ status: 'error', error: message, sessionId: null, token: null, authority: false, canSave: false });
  }

  /** The shared body of create/join/reconnect: connect, then reflect the broker's answer. */
  async function connect(
    request: { mode: 'create' | 'join'; token?: string },
    reuseReplica: boolean,
  ): Promise<CollabSessionState> {
    attachHandlers();
    if (!reuseReplica) {
      // Entering a session always starts from a clean editor: re-binding without detaching would leave
      // the buffer mirroring the replica we are about to discard.
      detachEditor();
      openReplica();
    } else {
      // A reconnect re-enters the same room, and the broker replays its membership — so drop what we
      // remember rather than keeping peers who left while we were away.
      peers.clear();
      presence.clear();
      paintPresence();
    }
    publish({ status: 'connecting', error: null, participants: participantList() });
    try {
      const info = await transport.start({ mode: request.mode, token: request.token, identity });
      const next = publish({
        status: 'live',
        sessionId: info.sessionId,
        token: info.token,
        // Straight from the broker. Never inferred, never carried over from a previous connection.
        authority: info.authority,
        canSave: info.authority,
        participants: participantList(),
        error: null,
      });
      // A reconnect keeps its binding and pushes the whole replica, so anything typed while the
      // transport was down merges into every peer; a fresh session binds the editor instead.
      if (reuseReplica) broadcastFullState();
      else attachEditor(info.authority);
      startCompaction();
      return next;
    } catch (err) {
      // The message may name the token on some transports, so it is never surfaced verbatim.
      void err;
      if (reuseReplica) {
        return fail('Lost the connection to this session. Try reconnecting.', true);
      }
      detachEditor();
      doc?.destroy();
      doc = null;
      stopCompaction();
      return fail(
        request.mode === 'create'
          ? 'Could not open a collaboration session on this host.'
          : 'Could not join that session — the invitation may have expired.',
      );
    }
  }

  return {
    getState: () => state,

    subscribe(listener) {
      listeners.add(listener);
      return () => listeners.delete(listener);
    },

    create() {
      return connect({ mode: 'create' }, false);
    },

    join(token: string) {
      if (!token) return Promise.resolve(fail('Paste the invitation you were given to join a session.'));
      return connect({ mode: 'join', token }, false);
    },

    async reconnect() {
      // Reconnecting needs both the replica (the offline edits live in it) and the token; without either
      // there is nothing to rejoin, and re-`create`ing would silently mint a DIFFERENT session.
      if (!doc || !state.token) {
        return fail('There is no session to reconnect to — start or join one first.');
      }
      return connect({ mode: 'join', token: state.token }, true);
    },

    async leave() {
      stopCompaction();
      cancelResync();
      detachEditor();
      await transport.stop();
      doc?.destroy();
      doc = null;
      publish({
        status: 'left',
        sessionId: null,
        token: null, // the token is a secret; it does not outlive the session
        authority: false,
        canSave: false,
        participants: [],
        error: null,
      });
    },
  };
}
