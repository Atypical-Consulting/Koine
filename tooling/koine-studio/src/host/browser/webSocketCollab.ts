// The browser host's `CollabTransport` (issue #1810, ADR 0028): a co-editing session carried over the
// tab's native `WebSocket` to a relay — `koine collab-relay`, or anything speaking the same dialect.
//
// A sandboxed tab cannot open the TCP socket the desktop broker speaks (ADR 0016), so this is the
// additive host implementation that ADR anticipated. It mirrors `TauriCollabTransport` (src/host/tauri.ts)
// in shape and `collab.rs`'s client half (`handshake`, `is_deliverable`, `read_loop`) in rules:
//
//   * one JSON object per WebSocket text message, with `collab.rs`'s `type` tags and camelCase fields;
//     the opaque byte payloads (`update`, `frame`) are base64 strings on this dialect;
//   * authority is re-asserted HERE, not believed: only a connection that asked to CREATE may be the
//     authority, whatever a hostile relay answers to a join;
//   * every inbound frame is validated before a handler sees it — identity bounds, colour syntax,
//     selection extents, base64 — because the relay is only as trustworthy as whoever runs it;
//   * the join token is the relay URL with the 128-bit secret in its FRAGMENT
//     (`wss://relay.example/collab#<secret>`). A fragment never leaves the browser in an HTTP request, so
//     the secret travels only inside the socket, in the `join` frame. It is never put in an error message.
//
// Transport encryption is the relay URL's: `wss://` (TLS) always, plain `ws://` only to this machine.
import type {
  CollabParticipant,
  CollabPresence,
  CollabSessionInfo,
  CollabSessionRequest,
  CollabTransport,
} from '@/host/types';

/** Same bounds as `collab.rs` / `koine collab-relay`. */
const MAX_FIELD = 64;
const MAX_RANGES = 64;
const MAX_FRAME_CHARS = 8 * 1024 * 1024;
const ADMIT_TIMEOUT_MS = 10_000;
const SECRET = /^[0-9a-f]{32}$/;
// `WebSocket.OPEN`, spelled out so this module needs no global at import time.
const OPEN = 1;

/** Opens the socket; injectable so tests can drive the transport without a network. */
export type OpenSocket = (url: string) => WebSocket;

const isLoopbackHostname = (host: string): boolean =>
  host === 'localhost' || host === '[::1]' || /^127\.\d{1,3}\.\d{1,3}\.\d{1,3}$/.test(host);

/**
 * A relay URL the browser may dial, or null: `wss://` always, `ws://` only to a loopback host (plaintext
 * never crosses a network), and never with credentials or a fragment.
 */
export function parseWebSocketRelayUrl(raw: string): URL | null {
  let url: URL;
  try {
    url = new URL(raw.trim());
  } catch {
    return null;
  }
  if (url.username || url.password || url.hash) return null;
  if (url.protocol === 'wss:') return url;
  return url.protocol === 'ws:' && isLoopbackHostname(url.hostname) ? url : null;
}

/** Split a join token (`<relay url>#<32 hex secret>`) into the URL to dial and the secret, or null. */
export function parseWebSocketJoinToken(token: string): { url: URL; secret: string } | null {
  let url: URL;
  try {
    url = new URL(token.trim());
  } catch {
    return null;
  }
  const secret = url.hash.slice(1);
  if (!SECRET.test(secret)) return null;
  url.hash = '';
  const relay = parseWebSocketRelayUrl(url.toString());
  return relay ? { url: relay, secret } : null;
}

// --- inbound validation (mirrors `validate_identity` / `is_deliverable` in collab.rs) ---------------

const isRecord = (v: unknown): v is Record<string, unknown> => typeof v === 'object' && v !== null;

const okField = (v: unknown): v is string =>
  typeof v === 'string' && v.length > 0 && v.length <= MAX_FIELD && !/[\u0000-\u001f\u007f-\u009f]/.test(v);

/** A colour lands in a `style` attribute: hex or a bare keyword, nothing that can end the declaration. */
const isSafeColor = (c: string): boolean =>
  /^#(?:[0-9a-fA-F]{3,4}|[0-9a-fA-F]{6}|[0-9a-fA-F]{8})$/.test(c) || /^[a-zA-Z]{1,32}$/.test(c);

function asParticipant(v: unknown): CollabParticipant | null {
  if (!isRecord(v)) return null;
  const { id, displayName, color } = v;
  return okField(id) && okField(displayName) && okField(color) && isSafeColor(color)
    ? { id, displayName, color }
    : null;
}

const isOffset = (v: unknown): v is number => typeof v === 'number' && Number.isInteger(v) && v >= 0;

function asPresence(v: unknown): CollabPresence | null {
  if (!isRecord(v)) return null;
  const who = asParticipant({ id: v.participantId, displayName: v.displayName, color: v.color });
  const { cursor, selection } = v;
  if (!who || !isOffset(cursor) || !Array.isArray(selection) || selection.length > MAX_RANGES) return null;
  const ranges: { from: number; to: number }[] = [];
  for (const r of selection as unknown[]) {
    if (!isRecord(r) || !isOffset(r.from) || !isOffset(r.to)) return null;
    ranges.push({ from: r.from, to: r.to });
  }
  return { participantId: who.id, displayName: who.displayName, color: who.color, cursor, selection: ranges };
}

function toBase64(bytes: Uint8Array): string {
  let binary = '';
  // Chunked: spreading a whole multi-megabyte update into one call would overflow the argument stack.
  for (let i = 0; i < bytes.length; i += 0x8000) binary += String.fromCharCode(...bytes.subarray(i, i + 0x8000));
  return btoa(binary);
}

function fromBase64(v: unknown): Uint8Array | null {
  if (typeof v !== 'string') return null;
  try {
    const binary = atob(v);
    const out = new Uint8Array(binary.length);
    for (let i = 0; i < binary.length; i++) out[i] = binary.charCodeAt(i);
    return out;
  } catch {
    return null;
  }
}

function parseFrame(data: unknown): Record<string, unknown> | null {
  if (typeof data !== 'string' || data.length > MAX_FRAME_CHARS) return null;
  try {
    const frame: unknown = JSON.parse(data);
    return isRecord(frame) && typeof frame.type === 'string' ? frame : null;
  } catch {
    return null;
  }
}

/** A `CollabTransport` over a WebSocket relay. One instance per session; `start` again to reconnect. */
export class WebSocketCollabTransport implements CollabTransport {
  private socket: WebSocket | null = null;
  private authority = false;
  /** Peers seen to join, so an unexpected drop can tell the UI they are gone (collab.rs `read_loop`). */
  private readonly peers = new Set<string>();
  private updateCb?: (update: Uint8Array) => void;
  private restartCb?: (frame: Uint8Array) => void;
  private presenceCb?: (presence: CollabPresence) => void;
  private joinCb?: (peer: CollabParticipant) => void;
  private leaveCb?: (participantId: string) => void;

  /**
   * @param relayUrl read on every `start`, so a relay edited in Settings is the one the next session (or
   *   reconnect) dials, while a live session keeps the socket it already has.
   */
  constructor(
    private readonly relayUrl: () => string,
    private readonly openSocket: OpenSocket = (url) => new WebSocket(url),
  ) {}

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
    // Leave any session first, so a reconnect is just `start` again and never stacks two sockets.
    // Synchronous on purpose: the new socket must exist by the time `start` returns its promise.
    this.leave();
    let url: URL | null;
    let hello: Record<string, unknown>;
    if (request.mode === 'create') {
      url = parseWebSocketRelayUrl(this.relayUrl());
      if (!url) throw new Error('The collaboration relay must be a wss:// URL (ws:// only on this machine).');
      hello = { type: 'create', identity: request.identity };
    } else {
      const parsed = parseWebSocketJoinToken(request.token ?? '');
      if (!parsed) throw new Error('That is not a valid collaboration session token for a WebSocket relay.');
      url = parsed.url;
      hello = { type: 'join', secret: parsed.secret, identity: request.identity };
    }
    const socket = this.openSocket(url.toString());
    this.socket = socket;
    return this.handshake(socket, request, url, hello);
  }

  send(update: Uint8Array): Promise<void> {
    this.post({ type: 'update', update: toBase64(update) });
    return Promise.resolve();
  }

  sendRestart(frame: Uint8Array): Promise<void> {
    // The relay drops a joiner's restart anyway; not sending it keeps a joiner from even trying.
    if (this.authority) this.post({ type: 'restart', frame: toBase64(frame) });
    return Promise.resolve();
  }

  sendPresence(presence: CollabPresence): Promise<void> {
    this.post({ type: 'presence', presence });
    return Promise.resolve();
  }

  stop(): Promise<void> {
    this.leave();
    return Promise.resolve();
  }

  private leave(): void {
    const socket = this.socket;
    // Cleared first: the close event this triggers must not read as the relay dropping us.
    this.socket = null;
    this.authority = false;
    this.peers.clear();
    if (socket) {
      try {
        if (socket.readyState === OPEN) socket.send(JSON.stringify({ type: 'leave' }));
        socket.close(1000);
      } catch {
        /* best effort — the socket may already be gone */
      }
    }
  }

  private post(frame: Record<string, unknown>): void {
    // Inert, never a throw, before admission or after `stop`.
    if (this.socket?.readyState === OPEN) this.socket.send(JSON.stringify(frame));
  }

  private handshake(
    socket: WebSocket,
    request: CollabSessionRequest,
    url: URL,
    hello: Record<string, unknown>,
  ): Promise<CollabSessionInfo> {
    return new Promise((resolve, reject) => {
      let settled = false;
      const fail = (message: string): void => {
        if (settled) return;
        settled = true;
        clearTimeout(timer);
        if (this.socket === socket) this.socket = null;
        try {
          socket.close();
        } catch {
          /* already closed */
        }
        reject(new Error(message));
      };
      const timer = setTimeout(() => fail('The collaboration relay did not answer.'), ADMIT_TIMEOUT_MS);

      socket.onopen = () => socket.send(JSON.stringify(hello));
      socket.onclose = () => fail(`Could not reach the collaboration relay at ${url.host}.`);
      socket.onmessage = (event: MessageEvent) => {
        const frame = parseFrame(event.data);
        if (frame?.type === 'rejected') {
          // The relay's own words — it is the party that knows why. Bounded, since it reaches a toast.
          fail(typeof frame.reason === 'string' ? frame.reason.slice(0, 200) : 'The collaboration relay refused.');
          return;
        }
        const self = asParticipant(frame?.self);
        if (frame?.type !== 'admitted' || typeof frame.sessionId !== 'string' || !self) {
          fail('The collaboration relay did not answer.');
          return;
        }
        let token = request.token ?? '';
        if (request.mode === 'create') {
          if (typeof frame.secret !== 'string' || !SECRET.test(frame.secret)) {
            fail('The collaboration relay admitted the session without a token.');
            return;
          }
          url.hash = frame.secret;
          token = url.toString();
        }
        settled = true;
        clearTimeout(timer);
        // We know which side of the handshake we are on: a hostile relay answering a JOIN with
        // `authority: true` would make this editor seed the shared document from its own buffer.
        this.authority = frame.authority === true && request.mode === 'create';
        this.attach(socket);
        resolve({ sessionId: frame.sessionId, token, authority: this.authority, self });
      };
    });
  }

  /** Route a live session's frames to the handlers, dropping anything that fails validation. */
  private attach(socket: WebSocket): void {
    socket.onmessage = (event: MessageEvent) => {
      if (this.socket !== socket) return; // a socket we left, or one a reconnect replaced
      const frame = parseFrame(event.data);
      switch (frame?.type) {
        case 'update': {
          const bytes = fromBase64(frame.update);
          if (bytes) this.updateCb?.(bytes);
          break;
        }
        case 'restart': {
          const bytes = fromBase64(frame.frame);
          if (bytes) this.restartCb?.(bytes);
          break;
        }
        case 'presence': {
          const presence = asPresence(frame.presence);
          if (presence) this.presenceCb?.(presence);
          break;
        }
        case 'peerJoin': {
          const peer = asParticipant(frame.peer);
          if (peer) {
            this.peers.add(peer.id);
            this.joinCb?.(peer);
          }
          break;
        }
        case 'peerLeave': {
          if (okField(frame.participantId)) {
            this.peers.delete(frame.participantId);
            this.leaveCb?.(frame.participantId);
          }
          break;
        }
        default:
          break; // unknown or malformed: dropped
      }
    };
    socket.onclose = () => {
      if (this.socket !== socket) return; // our own stop(), or a socket a reconnect replaced
      this.socket = null;
      this.authority = false;
      // The relay is gone, so every peer it was relaying is unreachable — say so rather than leaving
      // other people's carets frozen on screen.
      for (const id of [...this.peers]) this.leaveCb?.(id);
      this.peers.clear();
    };
  }
}
