// Which opened root owns a token, by path components (#2058). Split out of workspaceController.ts
// (#2079) to keep that facade under its line budget.

/** A path's components, either separator, empty segments dropped — so a trailing or doubled separator
 *  spells the same path (the host's `token_rel` compares `Path` components the same way, #2058). */
function pathSegments(path: string): string[] {
  return path.split(/[\\/]+/).filter((segment) => segment.length > 0);
}

/**
 * The root in `roots` that `token` IS, or lives under, compared by path COMPONENTS (#2058) — never a
 * string prefix, which a root spelled with a trailing separator, or a sibling that merely shares a
 * prefix (`/ws2` vs `/ws`), would defeat. When several roots match (a nested root), the deepest wins so
 * a token under the inner root resolves to it. Undefined when no root owns the token.
 */
export function rootOfTokenIn(roots: readonly string[], token: string): string | undefined {
  const tokenSegments = pathSegments(token);
  let best: string | undefined;
  let bestDepth = -1;
  for (const root of roots) {
    const rootSegments = pathSegments(root);
    const owns =
      rootSegments.length <= tokenSegments.length && rootSegments.every((segment, i) => segment === tokenSegments[i]);
    if (owns && rootSegments.length > bestDepth) {
      best = root;
      bestDepth = rootSegments.length;
    }
  }
  return best;
}

/** `token`'s forward-slashed path relative to its owning root in `roots` ('' for the root itself), or
 *  the token unchanged when no root owns it. */
export function relOfTokenIn(roots: readonly string[], token: string): string {
  const root = rootOfTokenIn(roots, token);
  if (root === undefined) return token;
  return pathSegments(token).slice(pathSegments(root).length).join('/');
}
