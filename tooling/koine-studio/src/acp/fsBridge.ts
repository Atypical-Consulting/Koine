// The ACP `fs/*` client methods over Studio's change-set staging (#2123 Task 2, ADR 0022 + ADR 0027).
//
// An agent's `fs/write_text_file` never writes: it STAGES into the turn's {@link EditSession}, so the
// existing ChangeSetPanel review/apply gate still owns every disk write. `fs/read_text_file` answers
// from that session first (an agent reads back its own staged write, and an open buffer's unsaved
// text), else from the host's `readTextFile` — which the desktop host gates to opened roots itself
// (`roots::resolve_file_arg`).
//
// Containment here is the front-end half, reusing the edit tools' primitive rather than a new one: an
// absolute path must sit under an opened root, and what is left must pass `assertSafeRelPath` (no
// `..`, no absolute or drive path). A path that fails either is refused with an error the agent sees.
import type { ReadTextFileRequest, WriteTextFileRequest } from '@agentclientprotocol/sdk';
import type { WorkspaceFilesSnapshot } from '@/ai/aiPanel';
import { assertSafeRelPath, newFileKeyInRoot, type EditSession } from '@/ai/editSession';

export interface FsBridgeDeps {
  /** The opened workspace root tokens (absolute paths on the desktop). */
  roots: readonly string[];
  /** The turn's send-time workspace snapshot the session was seeded from. */
  snapshot: WorkspaceFilesSnapshot;
  /** The turn's staging area. */
  session: EditSession;
  /** The host read for a file no buffer holds (`Platform.readTextFile`). */
  readFile: (path: string) => Promise<string>;
}

export interface FsBridge {
  read(params: ReadTextFileRequest): Promise<string>;
  /** Stage the write; rejects (to the agent) on a refused path or a non-`.koi` file. */
  write(params: WriteTextFileRequest): Promise<void>;
}

const slashes = (p: string): string => p.replace(/\\/g, '/').replace(/\/+$/, '');

export function createFsBridge(deps: FsBridgeDeps): FsBridge {
  const { snapshot, session } = deps;

  /** The root holding `path` and the session key addressing it (an open buffer's, or a new file's). */
  function locate(path: string): string {
    const p = slashes(path);
    // The LONGEST containing root wins, so a nested root is not shadowed by its parent.
    const root = [...deps.roots]
      .filter((r) => p.startsWith(`${slashes(r)}/`))
      .sort((a, b) => slashes(b).length - slashes(a).length)[0];
    if (root === undefined) throw new Error(`Refused: ${path} is outside the opened workspace.`);
    const rel = p
      .slice(slashes(root).length + 1)
      .split('/')
      .filter((s) => s !== '' && s !== '.')
      .join('/');
    assertSafeRelPath(rel);
    const key = Object.keys(snapshot.files).find(
      (k) => snapshot.displayPath[k] === rel && (snapshot.rootOf?.[k] ?? root) === root,
    );
    return key ?? newFileKeyInRoot(root, rel);
  }

  return {
    async read({ path, line, limit }) {
      const key = locate(path);
      const text = session.read(key) ?? (await deps.readFile(path));
      if (!line && !limit) return text;
      const start = Math.max((line ?? 1) - 1, 0);
      return text
        .split('\n')
        .slice(start, limit ? start + limit : undefined)
        .join('\n');
    },
    async write({ path, content }) {
      const key = locate(path);
      // A path no buffer holds is staged as a NEW file, and applying a new file refuses to overwrite
      // one already on disk — so refuse here, while the agent can still be told why, rather than
      // let the review offer an Apply that is bound to fail. (Folder-open loads every `.koi` as a
      // buffer, so this is a file created outside Studio since.)
      if (session.isNew(key) && session.read(key) === null) {
        const onDisk = await deps.readFile(path).then(
          () => true,
          () => false,
        );
        if (onDisk) throw new Error(`Refused: ${path} exists but is not loaded in Studio — reopen the folder, then retry.`);
      }
      session.stage(key, content);
    },
  };
}
