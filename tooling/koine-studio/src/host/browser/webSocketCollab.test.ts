// Issue #1810: the browser's WebSocket `CollabTransport`, driven through the `CollabTransport` interface
// over a fake socket that records what was sent and lets each test play the relay. The relay side of the
// wire is `koine collab-relay` (src/Koine.Cli/Collab), pinned by CollabRelayHostTests on the .NET side.
import { describe, it, expect, vi } from 'vitest';
import type { CollabParticipant } from '@/host/types';
import {
  WebSocketCollabTransport,
  parseWebSocketJoinToken,
  parseWebSocketRelayUrl,
} from '@/host/browser/webSocketCollab';

const RELAY = 'wss://relay.example/collab';
const SECRET = '0123456789abcdef0123456789abcdef';
const ADA: CollabParticipant = { id: 'ada', displayName: 'Ada', color: '#336699' };
const BOB: CollabParticipant = { id: 'bob', displayName: 'Bob', color: 'teal' };

/** Plays the relay: records sent frames, opens, pushes server frames, drops the connection. */
class FakeSocket {
  readyState = 0;
  readonly sent: Record<string, unknown>[] = [];
  closedByClient = false;
  onopen: ((e: unknown) => void) | null = null;
  onmessage: ((e: { data: unknown }) => void) | null = null;
  onclose: ((e: unknown) => void) | null = null;
  constructor(readonly url: string) {}
  send(data: string): void {
    this.sent.push(JSON.parse(data) as Record<string, unknown>);
  }
  close(): void {
    if (this.readyState === 3) return;
    this.closedByClient = true;
    this.readyState = 3;
    this.onclose?.({}); // a real socket fires close after close(); fire it eagerly to prove it is ignored
  }
  open(): void {
    this.readyState = 1;
    this.onopen?.({});
  }
  push(frame: unknown): void {
    this.onmessage?.({ data: typeof frame === 'string' ? frame : JSON.stringify(frame) });
  }
  drop(): void {
    this.readyState = 3;
    this.onclose?.({});
  }
}

function harness() {
  const sockets: FakeSocket[] = [];
  let relay = RELAY;
  const transport = new WebSocketCollabTransport(() => relay, (url) => {
    const s = new FakeSocket(url);
    sockets.push(s);
    return s as unknown as WebSocket;
  });
  const got = {
    updates: [] as number[][],
    restarts: [] as number[][],
    presence: [] as unknown[],
    joins: [] as string[],
    leaves: [] as string[],
  };
  transport.onUpdate((u) => got.updates.push([...u]));
  transport.onRestart((f) => got.restarts.push([...f]));
  transport.onPresence((p) => got.presence.push(p));
  transport.onPeerJoin((p) => got.joins.push(p.id));
  transport.onPeerLeave((id) => got.leaves.push(id));
  const last = (): FakeSocket => sockets[sockets.length - 1];
  const setRelay = (url: string): void => {
    relay = url;
  };
  return { transport, sockets, got, last, setRelay };
}

/** Start a session and answer it as the relay would. */
async function admit(h: ReturnType<typeof harness>, mode: 'create' | 'join', authority: boolean) {
  const started = h.transport.start(
    mode === 'create' ? { mode, identity: ADA } : { mode, token: `${RELAY}#${SECRET}`, identity: BOB },
  );
  const socket = h.last();
  socket.open();
  socket.push({
    type: 'admitted',
    sessionId: 'session-1',
    authority,
    self: mode === 'create' ? ADA : BOB,
    ...(mode === 'create' ? { secret: SECRET } : {}),
  });
  return { info: await started, socket };
}

describe('relay URL and join-token policy', () => {
  it('accepts wss anywhere and ws only on loopback', () => {
    expect(parseWebSocketRelayUrl(RELAY)?.toString()).toBe(RELAY);
    expect(parseWebSocketRelayUrl('ws://127.0.0.1:7420/collab')).not.toBeNull();
    expect(parseWebSocketRelayUrl('ws://localhost:7420/collab')).not.toBeNull();
    expect(parseWebSocketRelayUrl('ws://example.com/collab')).toBeNull();
    expect(parseWebSocketRelayUrl('wss://user:pw@relay.example/collab')).toBeNull();
    expect(parseWebSocketRelayUrl(`${RELAY}#frag`)).toBeNull();
    expect(parseWebSocketRelayUrl('relay.example:4321/abcdef')).toBeNull();
    expect(parseWebSocketRelayUrl('')).toBeNull();
  });

  it('splits a token into the URL to dial and a 32-hex secret', () => {
    expect(parseWebSocketJoinToken(`${RELAY}#${SECRET}`)).toEqual({ url: new URL(RELAY), secret: SECRET });
    expect(parseWebSocketJoinToken(`${RELAY}#short`)).toBeNull();
    expect(parseWebSocketJoinToken(`ws://example.com/collab#${SECRET}`)).toBeNull();
    expect(parseWebSocketJoinToken(`koine-collab://host:1/${SECRET}/key`)).toBeNull();
  });
});

describe('WebSocketCollabTransport', () => {
  it('creates a session as the authority and composes the token from the relay URL and secret', async () => {
    const h = harness();
    const { info, socket } = await admit(h, 'create', true);

    expect(socket.url).toBe(RELAY);
    expect(socket.sent[0]).toEqual({ type: 'create', identity: ADA });
    expect(info).toEqual({ sessionId: 'session-1', token: `${RELAY}#${SECRET}`, authority: true, self: ADA });
  });

  it('joins by dialling the token URL without its fragment and never believes a claimed authority', async () => {
    const h = harness();
    const { info, socket } = await admit(h, 'join', true);

    expect(socket.url).toBe(RELAY);
    expect(socket.sent[0]).toEqual({ type: 'join', secret: SECRET, identity: BOB });
    expect(info.authority).toBe(false);
    expect(info.token).toBe(`${RELAY}#${SECRET}`);
  });

  it('rejects with the relay reason on rejected, and never names the token', async () => {
    const h = harness();
    const started = h.transport.start({ mode: 'join', token: `${RELAY}#${SECRET}`, identity: BOB });
    h.last().open();
    h.last().push({ type: 'rejected', reason: 'unknown or expired collaboration session token' });

    await expect(started).rejects.toThrow('unknown or expired collaboration session token');
    // A token that carries the secret but is refused must not echo it back.
    await expect(
      h.transport.start({ mode: 'join', token: `ws://example.com/collab#${SECRET}`, identity: BOB }),
    ).rejects.not.toThrow(SECRET);
  });

  it('rejects a create whose relay URL is not a WebSocket relay', async () => {
    const t = new WebSocketCollabTransport(() => 'host:4321/key', () => {
      throw new Error('must not dial');
    });
    await expect(t.start({ mode: 'create', identity: ADA })).rejects.toThrow(/wss:\/\//);
  });

  it('rejects when the relay hangs up before admitting', async () => {
    const h = harness();
    const started = h.transport.start({ mode: 'create', identity: ADA });
    h.last().drop();
    await expect(started).rejects.toThrow(/Could not reach the collaboration relay at relay\.example/);
  });

  it('rejects a create admitted without a valid secret', async () => {
    const h = harness();
    const started = h.transport.start({ mode: 'create', identity: ADA });
    h.last().open();
    h.last().push({ type: 'admitted', sessionId: 's', authority: true, self: ADA });
    await expect(started).rejects.toThrow(/without a token/);
  });

  it('dials the relay configured at start time, not at construction', async () => {
    const h = harness();
    h.setRelay('wss://other.example/collab');
    const { info, socket } = await admit(h, 'create', true);
    expect(socket.url).toBe('wss://other.example/collab');
    expect(info.token).toBe(`wss://other.example/collab#${SECRET}`);
  });

  it('times out an admission that never comes', async () => {
    vi.useFakeTimers();
    try {
      const h = harness();
      const started = h.transport.start({ mode: 'create', identity: ADA });
      h.last().open();
      const assertion = expect(started).rejects.toThrow('did not answer');
      await vi.advanceTimersByTimeAsync(10_000);
      await assertion;
    } finally {
      vi.useRealTimers();
    }
  });

  it('delivers decoded updates, restarts, presence and peer events', async () => {
    const h = harness();
    const { socket } = await admit(h, 'join', false);

    socket.push({ type: 'peerJoin', peer: ADA });
    socket.push({ type: 'update', update: 'AQID' });
    socket.push({ type: 'restart', frame: 'CQ==' });
    socket.push({
      type: 'presence',
      presence: { participantId: 'ada', displayName: 'Ada', color: '#336699', cursor: 3, selection: [{ from: 1, to: 2 }] },
    });
    socket.push({ type: 'peerLeave', participantId: 'ada' });

    expect(h.got.joins).toEqual(['ada']);
    expect(h.got.updates).toEqual([[1, 2, 3]]);
    expect(h.got.restarts).toEqual([[9]]);
    expect(h.got.presence).toHaveLength(1);
    expect(h.got.leaves).toEqual(['ada']);
  });

  it('drops frames that fail validation', async () => {
    const h = harness();
    const { socket } = await admit(h, 'join', false);

    socket.push({ type: 'peerJoin', peer: { id: 'x', displayName: 'X', color: 'red;background:url(evil)' } });
    socket.push({ type: 'peerJoin', peer: { id: 'x'.repeat(65), displayName: 'X', color: 'red' } });
    socket.push({
      type: 'presence',
      presence: {
        participantId: 'ada',
        displayName: 'Ada',
        color: 'red',
        cursor: 0,
        selection: Array.from({ length: 65 }, (_, i) => ({ from: i, to: i + 1 })),
      },
    });
    socket.push({ type: 'update', update: '%%% not base64' });
    socket.push({ type: 'teleport' });
    socket.push('not json');

    expect(h.got).toEqual({ updates: [], restarts: [], presence: [], joins: [], leaves: [] });
  });

  it('sends base64 updates and presence, and a restart only as the authority', async () => {
    const joiner = harness();
    const { socket: joinSocket } = await admit(joiner, 'join', false);
    const presence = { participantId: 'bob', displayName: 'Bob', color: 'teal', cursor: 2, selection: [{ from: 0, to: 2 }] };
    await joiner.transport.send(Uint8Array.of(1, 2, 3));
    await joiner.transport.sendRestart(Uint8Array.of(9));
    await joiner.transport.sendPresence(presence);
    expect(joinSocket.sent.slice(1)).toEqual([
      { type: 'update', update: 'AQID' },
      { type: 'presence', presence },
    ]);

    const creator = harness();
    const { socket } = await admit(creator, 'create', true);
    await creator.transport.sendRestart(Uint8Array.of(9));
    expect(socket.sent.at(-1)).toEqual({ type: 'restart', frame: 'CQ==' });
  });

  it('reconnects by start-ing again: the old socket closes and the registered handlers hear the new one', async () => {
    const h = harness();
    const first = await admit(h, 'join', false);
    const second = await admit(h, 'join', false);

    expect(first.socket.closedByClient).toBe(true);
    expect(first.socket.sent.at(-1)).toEqual({ type: 'leave' });
    second.socket.push({ type: 'update', update: 'AQ==' });
    first.socket.push({ type: 'update', update: 'Ag==' }); // a stale socket's frames go nowhere
    expect(h.got.updates).toEqual([[1]]);
    expect(h.got.leaves).toEqual([]);
  });

  it('reports every known peer gone when the relay drops the connection', async () => {
    const h = harness();
    const { socket } = await admit(h, 'join', false);
    socket.push({ type: 'peerJoin', peer: ADA });
    socket.push({ type: 'peerJoin', peer: { id: 'cy', displayName: 'Cy', color: 'red' } });

    socket.drop();

    expect(h.got.leaves).toEqual(['ada', 'cy']);
    await h.transport.send(Uint8Array.of(1)); // inert, never a throw
    expect(socket.sent).toHaveLength(1);
  });

  it('stop() leaves quietly: no synthesized peer-leave, later sends are inert, and it is idempotent', async () => {
    const h = harness();
    const { socket } = await admit(h, 'join', false);
    socket.push({ type: 'peerJoin', peer: ADA });

    await h.transport.stop();
    await h.transport.stop();
    await h.transport.send(Uint8Array.of(1));
    await h.transport.sendPresence({ participantId: 'bob', displayName: 'Bob', color: 'teal', cursor: 0, selection: [] });

    expect(socket.sent.slice(1)).toEqual([{ type: 'leave' }]);
    expect(h.got.leaves).toEqual([]);
  });
});
