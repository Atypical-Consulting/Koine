// Snapshot-and-restart COMPACTION for a long collaboration session (issue #1806, ADR 0015's deferred
// consequence). A Yjs replica keeps a tombstone for every deleted character, so its encoded size only
// ever grows; a late joiner hydrates from that whole encoding. The cheap, correct cure for a text CRDT
// is not to prune a live replica (unsafe: a peer holding an older state vector could diverge) but to
// build a FRESH replica from the current text and re-hydrate every participant from it.
//
// This module is the pure half: when to compact, how to build the fresh replica, and the wire codec for
// the "replica restarted" frame. The coordination (authority-only trigger, atomic peer adopt, no lost
// edits) lives in `session.ts`. Like the rest of collab, none of this reaches the `.koi` semantic model.
import * as Y from 'yjs';
import { sharedText } from '@/editor/collab/crdtBinding';

/** Never compact a replica smaller than this — a short pairing session has nothing worth reclaiming. */
export const COMPACT_FLOOR_BYTES = 16 * 1024;

/** Compact once the encoded replica exceeds this many bytes per visible character (a fresh one is ~1). */
export const COMPACT_RATIO = 4;

/** True once the encoded replica has outgrown the budget for a document of `textLength` characters. */
export function shouldCompact(doc: Y.Doc, textLength: number): boolean {
  const budget = Math.max(COMPACT_FLOOR_BYTES, textLength * COMPACT_RATIO);
  return Y.encodeStateAsUpdate(doc).byteLength > budget;
}

/** A fresh replica seeded from `doc`'s current text: same content, every tombstone gone. */
export function compactReplica(doc: Y.Doc): Y.Doc {
  const fresh = new Y.Doc();
  const text = sharedText(doc).toJSON();
  if (text.length > 0) sharedText(fresh).insert(0, text);
  return fresh;
}

/** What a "replica restarted" frame carries. */
export interface RestartFrame {
  /** The generation of the new replica. Updates are stamped with it so stale ones can be told apart. */
  readonly epoch: number;
  /** The authority's state vector for the OLD replica, so a peer can tell what the authority had seen. */
  readonly oldStateVector: Uint8Array;
  /** `Y.encodeStateAsUpdate` of the fresh replica. */
  readonly snapshot: Uint8Array;
}

/** Layout: `[epoch u8][svLength u32 BE][state vector][snapshot]`. */
export function encodeRestart(frame: RestartFrame): Uint8Array {
  const out = new Uint8Array(5 + frame.oldStateVector.length + frame.snapshot.length);
  out[0] = frame.epoch & 0xff;
  new DataView(out.buffer).setUint32(1, frame.oldStateVector.length);
  out.set(frame.oldStateVector, 5);
  out.set(frame.snapshot, 5 + frame.oldStateVector.length);
  return out;
}

/** Inverse of {@link encodeRestart}; `null` for a malformed frame (it is untrusted wire data). */
export function decodeRestart(bytes: Uint8Array): RestartFrame | null {
  if (bytes.length < 5) return null;
  const svLength = new DataView(bytes.buffer, bytes.byteOffset, bytes.byteLength).getUint32(1);
  if (5 + svLength > bytes.length) return null;
  return {
    epoch: bytes[0],
    oldStateVector: bytes.slice(5, 5 + svLength),
    snapshot: bytes.slice(5 + svLength),
  };
}

/** Stamp an ordinary update with the replica generation it belongs to. */
export function stampUpdate(epoch: number, update: Uint8Array): Uint8Array {
  const out = new Uint8Array(1 + update.length);
  out[0] = epoch & 0xff;
  out.set(update, 1);
  return out;
}

/** Split a stamped update into its generation and the Yjs payload; `null` if empty. */
export function unstampUpdate(bytes: Uint8Array): { epoch: number; update: Uint8Array } | null {
  return bytes.length < 1 ? null : { epoch: bytes[0], update: bytes.subarray(1) };
}
