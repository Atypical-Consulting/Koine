// Who this participant is in a collaboration session (#1809): a stable per-install id, a caret colour
// from a small palette (derived from the id so it is the same every session), and the configured
// Settings "Display name". Pure apart from the storage handle, which is injectable for tests.
import type { CollabParticipant } from '@/host/types';

const ID_KEY = 'koine.collab.participantId';
const FALLBACK_NAME = 'Anonymous';

/** Distinct, legible on both themes; `safePresenceColor` accepts any of these. */
export const COLLAB_PALETTE: readonly string[] = [
  '#e5484d', '#f76b15', '#ab6400', '#30a46c', '#0091ff', '#3e63dd', '#8e4ec6', '#d6409f',
];

function paletteColor(id: string): string {
  let h = 0;
  for (const ch of id) h = (h * 31 + ch.charCodeAt(0)) >>> 0;
  return COLLAB_PALETTE[h % COLLAB_PALETTE.length];
}

/** The per-install id, minted once and persisted; an unavailable store yields a fresh per-load id. */
function installId(storage: Pick<Storage, 'getItem' | 'setItem'> | undefined): string {
  try {
    const existing = storage?.getItem(ID_KEY);
    if (existing) return existing;
    const id = crypto.randomUUID();
    storage?.setItem(ID_KEY, id);
    return id;
  } catch {
    return crypto.randomUUID();
  }
}

export function resolveCollabIdentity(
  displayName: string,
  storage: Pick<Storage, 'getItem' | 'setItem'> | undefined = globalThis.localStorage,
): CollabParticipant {
  const id = installId(storage);
  return { id, displayName: displayName.trim() || FALLBACK_NAME, color: paletteColor(id) };
}
