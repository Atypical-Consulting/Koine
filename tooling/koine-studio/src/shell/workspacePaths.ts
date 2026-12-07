// workspacePaths: the PURE, store-independent token<->path helpers (isUnder / nameOf / parentTokenOf /
// isAlreadyExists / copyName) shared by workspaceMutations, workspaceBuffers and the workspace facade.
// Split out of workspaceMutations (#2072) to keep each module under its line budget.
import { basename } from '@/shared/path';

/** True if `path` is the token itself or lives under the `ancestor` directory token (any separator). */
export function isUnder(path: string, ancestor: string): boolean {
  return path === ancestor || path.startsWith(ancestor + '/') || path.startsWith(ancestor + '\\');
}

export function nameOf(token: string): string {
  return basename(token);
}

export function parentTokenOf(token: string): string | null {
  const slash = Math.max(token.lastIndexOf('/'), token.lastIndexOf('\\'));
  return slash >= 0 ? token.slice(0, slash) : null;
}

/**
 * True when a host fs op failed because the destination name is taken. The desktop (Tauri) host
 * rejects with a plain string and the browser with an Error, so match the message text (not the
 * type) — shared by handleDuplicate (retry next name) and handleMove (surface the clash).
 */
export function isAlreadyExists(e: unknown): boolean {
  return String(e instanceof Error ? e.message : e).includes('already exists');
}

/** "order.koi" → "order copy.koi" (i=1) / "order copy 2.koi" (i=2); dirs get no extension split. */
export function copyName(name: string, i: number, isFile: boolean): string {
  const suffix = i === 1 ? ' copy' : ` copy ${i}`;
  const dot = isFile ? name.lastIndexOf('.') : -1;
  if (dot > 0) return `${name.slice(0, dot)}${suffix}${name.slice(dot)}`;
  return `${name}${suffix}`;
}
