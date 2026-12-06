// Issue #1806 Task 2: the pure half of compaction — when to compact, and what a compacted replica is.
import { describe, expect, it } from 'vitest';
import * as Y from 'yjs';
import { sharedText } from '@/editor/collab/crdtBinding';
import {
  COMPACT_FLOOR_BYTES,
  compactReplica,
  decodeRestart,
  encodeRestart,
  shouldCompact,
  stampUpdate,
  unstampUpdate,
} from '@/editor/collab/compaction';

/** A replica whose visible text is `base` but whose history holds `cycles` insert/delete rounds. */
function churned(base: string, cycles: number): Y.Doc {
  const doc = new Y.Doc();
  const text = sharedText(doc);
  text.insert(0, base);
  for (let i = 0; i < cycles; i++) {
    const at = (i * 37) % base.length;
    text.insert(at, 'abc');
    text.delete(at, 3);
  }
  return doc;
}

const BASE = 'context Sales { aggregate Order { } }\n'.repeat(60);

describe('shouldCompact', () => {
  it('is false for a fresh replica', () => {
    const doc = new Y.Doc();
    sharedText(doc).insert(0, BASE);
    expect(shouldCompact(doc, BASE.length)).toBe(false);
  });

  it('is true once tombstones push the encoding past the budget', () => {
    const doc = churned(BASE, 3000);
    expect(Y.encodeStateAsUpdate(doc).byteLength).toBeGreaterThan(COMPACT_FLOOR_BYTES);
    expect(shouldCompact(doc, sharedText(doc).length)).toBe(true);
  });
});

describe('compactReplica', () => {
  it('keeps the text and is strictly smaller', () => {
    const doc = churned(BASE, 3000);
    const fresh = compactReplica(doc);
    expect(sharedText(fresh).toJSON()).toBe(BASE);
    expect(Y.encodeStateAsUpdate(fresh).byteLength).toBeLessThan(Y.encodeStateAsUpdate(doc).byteLength);
    expect(shouldCompact(fresh, BASE.length)).toBe(false);
  });
});

describe('framing', () => {
  it('round-trips a restart frame and rejects a malformed one', () => {
    const frame = { epoch: 7, oldStateVector: Uint8Array.from([1, 2, 3]), snapshot: Uint8Array.from([9, 8]) };
    const decoded = decodeRestart(encodeRestart(frame));
    expect(decoded?.epoch).toBe(7);
    expect([...decoded!.oldStateVector]).toEqual([1, 2, 3]);
    expect([...decoded!.snapshot]).toEqual([9, 8]);
    expect(decodeRestart(Uint8Array.from([1, 0, 0, 0, 99]))).toBeNull();
  });

  it('round-trips a stamped update', () => {
    const out = unstampUpdate(stampUpdate(3, Uint8Array.from([5, 6])));
    expect(out?.epoch).toBe(3);
    expect([...out!.update]).toEqual([5, 6]);
  });
});
