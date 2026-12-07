import { describe, expect, it } from 'vitest';
import { COLLAB_PALETTE, resolveCollabIdentity } from '@/collab/collabIdentity';

function memoryStore(): Pick<Storage, 'getItem' | 'setItem'> {
  const m = new Map<string, string>();
  return { getItem: (k) => m.get(k) ?? null, setItem: (k, v) => void m.set(k, v) };
}

describe('resolveCollabIdentity', () => {
  it('keeps the id and colour stable across calls on the same install', () => {
    const store = memoryStore();
    const a = resolveCollabIdentity('Ada', store);
    const b = resolveCollabIdentity('Ada', store);
    expect(b.id).toBe(a.id);
    expect(b.color).toBe(a.color);
    expect(COLLAB_PALETTE).toContain(a.color);
  });

  it('falls back to a name when the setting is blank', () => {
    expect(resolveCollabIdentity('  ', memoryStore()).displayName).toBe('Anonymous');
  });

  it('still yields an identity when storage throws', () => {
    const broken = { getItem: () => { throw new Error('no'); }, setItem: () => { throw new Error('no'); } };
    expect(resolveCollabIdentity('Ada', broken).id).toBeTruthy();
  });
});
