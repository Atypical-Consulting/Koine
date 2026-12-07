// Extension capabilities (issue #1939, Stage 1 of the extension epic #1936, ADR 0020). Mirrors
// Koine.Compiler's CapabilityGranter: every capability is deny-by-default, a declared capability is
// granted only by an equal grant (same kind, same scope), and grants are kept PER EXTENSION — never a
// global list. The manifest itself is validated by the compiler (KOI5008/KOI5012 refuse unknown kinds,
// missing scopes and wildcards), so this module only decides the three-tier presentation state and
// persists the user's grants. DOM-free.
import { patchJsonBlob, readJsonObject } from '@/settings/storage';

/** The capability kinds the contract recognizes. */
export type CapabilityKind = 'fs:read' | 'fs:write' | 'net:fetch' | 'process:exec' | 'settings:write';

/** One entry of a manifest's `capabilities` array, as the author wrote it. */
export interface CapabilityDeclaration {
  kind: CapabilityKind;
  /** The author's rationale. UNTRUSTED text: render it as plain text, attributed to the author. */
  description?: string;
  paths?: readonly string[];
  hosts?: readonly string[];
  command?: string;
  args?: readonly string[];
  keyPrefixes?: readonly string[];
}

/** A grant the user gave one extension: a declaration's kind and exact scope, without the rationale. */
export type CapabilityGrant = Omit<CapabilityDeclaration, 'description'>;

/** The three presentation states (VS Code's `capabilities.untrustedWorkspaces` mapping). */
export type CapabilityState = 'no-access' | 'granted' | 'needs-approval';

/** The part of a manifest the capability decision reads. */
export interface CapabilityManifest {
  capabilities?: readonly CapabilityDeclaration[];
}

/** The identity a grant is matched on: kind plus every scope field, in a fixed order. A missing
 *  `args` equals `[]`, as in the C# `ProcessExec`. */
function keyOf(c: CapabilityGrant): string {
  return JSON.stringify([
    c.kind,
    c.paths ?? null,
    c.hosts ?? null,
    c.command ?? null,
    c.kind === 'process:exec' ? (c.args ?? []) : (c.args ?? null),
    c.keyPrefixes ?? null,
  ]);
}

const SCOPE_FIELDS: Record<CapabilityKind, readonly (keyof CapabilityGrant)[]> = {
  'fs:read': ['paths'],
  'fs:write': ['paths'],
  'net:fetch': ['hosts'],
  'process:exec': ['command', 'args'],
  'settings:write': ['keyPrefixes'],
};

/**
 * Could this declaration ever be granted? Fails closed like the C# `ExtensionCapability.FromDeclaration`
 * (KOI5012): its kind's own scope fields only, a required scope that names something, and no scope value
 * made only of wildcard characters. The compiler's validation is the full rule; this is the backstop
 * that keeps an unvalidated manifest from ever reading as granted.
 */
function isGrantable(c: CapabilityDeclaration): boolean {
  const own = SCOPE_FIELDS[c.kind];
  if (!own) return false;
  const all: (keyof CapabilityGrant)[] = ['paths', 'hosts', 'command', 'args', 'keyPrefixes'];
  if (all.some((f) => c[f] !== undefined && !own.includes(f))) return false;
  if (c.kind === 'process:exec') return typeof c.command === 'string' && c.command.trim() !== '';
  const scope: unknown = c[own[0]];
  return (
    Array.isArray(scope) &&
    scope.length > 0 &&
    scope.every((s: unknown) => typeof s === 'string' && !/^[*/\\.?\s]*$/.test(s))
  );
}

/** Strip the rationale: what a user grants is the kind and scope, never the author's prose. */
export function toGrant(c: CapabilityDeclaration): CapabilityGrant {
  const { description: _rationale, ...grant } = c;
  return grant;
}

/** The declared capabilities not covered by an equal grant (an ungrantable one never is), in declaration order. */
export function ungrantedCapabilities(
  manifest: CapabilityManifest,
  grants: readonly CapabilityGrant[],
): CapabilityDeclaration[] {
  const granted = new Set(grants.map(keyOf));
  return (manifest.capabilities ?? []).filter((c) => !isGrantable(c) || !granted.has(keyOf(c)));
}

/** Decide the presentation state of one extension from ITS OWN grants. */
export function capabilityState(manifest: CapabilityManifest, grants: readonly CapabilityGrant[]): CapabilityState {
  if ((manifest.capabilities ?? []).length === 0) return 'no-access';
  return ungrantedCapabilities(manifest, grants).length === 0 ? 'granted' : 'needs-approval';
}

/** A one-line, user-facing summary of what a capability reaches. */
export function describeCapability(c: CapabilityGrant): string {
  const list = (xs: readonly string[] | undefined) => (xs ?? []).join(', ');
  switch (c.kind) {
    case 'fs:read':
      return `Read files: ${list(c.paths)}`;
    case 'fs:write':
      return `Write files: ${list(c.paths)}`;
    case 'net:fetch':
      return `Fetch from: ${list(c.hosts)}`;
    case 'process:exec':
      return `Run: ${[c.command ?? '', ...(c.args ?? [])].join(' ').trim()}`;
    case 'settings:write':
      return `Change settings: ${list(c.keyPrefixes)}`;
  }
}

/** Is `value` a structurally valid grant? (Guards a hand-edited or stale persisted blob.) */
export function isCapabilityGrant(value: unknown): value is CapabilityGrant {
  if (value === null || typeof value !== 'object' || Array.isArray(value)) return false;
  const v = value as Record<string, unknown>;
  const kinds: readonly string[] = ['fs:read', 'fs:write', 'net:fetch', 'process:exec', 'settings:write'];
  const strings = (x: unknown) => x === undefined || (Array.isArray(x) && x.every((s) => typeof s === 'string'));
  return (
    typeof v.kind === 'string' &&
    kinds.includes(v.kind) &&
    strings(v.paths) &&
    strings(v.hosts) &&
    strings(v.args) &&
    strings(v.keyPrefixes) &&
    (v.command === undefined || typeof v.command === 'string')
  );
}

// --- grant persistence ---------------------------------------------------------------------------
// One grant list PER EXTENSION id, in Studio's own settings storage — never in koine.config, which is
// a project file that would carry one user's trust decisions into everyone's checkout.

const EXTENSION_GRANTS_KEY = 'koine.studio.extensionGrants';

/** Every extension's grants, keyed by extension id. Malformed entries are dropped, never trusted. */
export function loadExtensionGrants(): Record<string, CapabilityGrant[]> {
  const out: Record<string, CapabilityGrant[]> = {};
  for (const [id, grants] of Object.entries(readJsonObject(EXTENSION_GRANTS_KEY))) {
    if (Array.isArray(grants)) out[id] = grants.filter(isCapabilityGrant);
  }
  return out;
}

/** Record the grants for ONE extension; `null` revokes everything it was granted. */
export function saveExtensionGrants(extensionId: string, grants: readonly CapabilityGrant[] | null): void {
  patchJsonBlob(EXTENSION_GRANTS_KEY, extensionId, grants);
}
