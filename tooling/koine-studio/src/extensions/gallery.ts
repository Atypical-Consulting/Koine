// The extension gallery's model (issue #1941, Stage 3 of the extension epic #1936, ADR 0020): what a
// catalogue entry is, whether this host can install it, and the installed-extension store — install,
// enable/disable, update, uninstall. Mirrors Koine.Compiler's ExtensionInstaller rules:
//   - nothing here runs an extension: installing records its validated manifest, nothing more;
//   - an extension that declares capabilities installs DISABLED until the user grants them;
//   - an update that declares a capability not yet granted never applies on its own.
// Entries are manifests the compiler's ExtensionManifestValidator already accepted (CI runs it over
// every catalogue source — ExtensionsValidationTests), so none of that validation is re-done here.
// DOM-free.
import { readJsonObject, patchJsonBlob } from '@/settings/storage';
import {
  capabilityState,
  loadExtensionGrants,
  saveExtensionGrants,
  toGrant,
  ungrantedCapabilities,
  type CapabilityDeclaration,
} from '@/extensions/capabilities';
import type { ContributedSet, ExtensionContributionSet } from '@/extensions/contributions';

/** The oldest extension API this Studio accepts — mirrors Koine.Compiler's KoineExtensionApi.MinVersion,
 *  a floor that is never raised. */
export const EXTENSION_API_MIN = '0.1.0';

/** The newest extension API this Studio speaks — mirrors Koine.Compiler's KoineExtensionApi.MaxVersion. */
export const EXTENSION_API_MAX = '0.1.0';

/** A catalogue entry: a validated koine-extension.json, as the gallery shows it before install. */
export interface GalleryEntry {
  id: string;
  name: string;
  version: string;
  apiVersion: string;
  description: string;
  license: string;
  author?: string;
  icon?: string;
  capabilities?: readonly CapabilityDeclaration[];
  /** The manifest's `contributes` object, kept verbatim. */
  contributes?: Readonly<Record<string, readonly unknown[] | undefined>>;
  /** Registry entries only (#2257): the archive's SHA-256 the index pins, checked before install. */
  sha256?: string;
  /** Registry entries only: the archive's absolute URL, under the index's own folder. */
  artifact?: string;
}

/** What the current host can run (a slice of the `Platform` port). */
export interface HostSupport {
  canHostMcp: boolean;
}

/** Whether this host can install an entry, and if not, why. */
export type Compatibility =
  | { status: 'installable' }
  | { status: 'incompatible'; requiredApi: string; reason: 'newer' | 'older' }
  | { status: 'unsupported'; kind: string };

/** The contribution kinds an entry ships, in manifest order. */
export function kindsOf(entry: GalleryEntry): string[] {
  return Object.entries(entry.contributes ?? {})
    .filter(([, list]) => (list ?? []).length > 0)
    .map(([kind]) => kind);
}

/** Compare two semver versions: numerically on `x.y.z`, then a pre-release ranks below its release.
 *  ponytail: two pre-releases of one version compare equal; full identifier precedence when it matters. */
export function compareVersions(a: string, b: string): number {
  const core = (v: string) => v.split('+')[0].split('-')[0].split('.').map((n) => Number.parseInt(n, 10) || 0);
  const [pa, pb] = [core(a), core(b)];
  for (let i = 0; i < 3; i++) {
    if ((pa[i] ?? 0) !== (pb[i] ?? 0)) return (pa[i] ?? 0) - (pb[i] ?? 0);
  }
  const pre = (v: string) => (v.split('+')[0].includes('-') ? 0 : 1);
  return pre(a) - pre(b);
}

/** An extension targeting an API outside `[EXTENSION_API_MIN, EXTENSION_API_MAX]` is incompatible — the
 *  compiler's KoineExtensionApi.IsSupported range; one shipping a kind the host cannot run (an MCP server
 *  where `canHostMcp` is false) is unsupported. Neither is installable. */
export function compatibility(entry: GalleryEntry, host: HostSupport): Compatibility {
  if (compareVersions(entry.apiVersion, EXTENSION_API_MAX) > 0) {
    return { status: 'incompatible', requiredApi: entry.apiVersion, reason: 'newer' };
  }
  if (compareVersions(entry.apiVersion, EXTENSION_API_MIN) < 0) {
    return { status: 'incompatible', requiredApi: entry.apiVersion, reason: 'older' };
  }
  if (!host.canHostMcp && kindsOf(entry).includes('mcpServers')) return { status: 'unsupported', kind: 'mcpServers' };
  return { status: 'installable' };
}

/** Does the query match the entry's id, name or description (case-insensitive)? A field that is not a
 *  string never matches: an entry recorded in storage is only checked for its id (`isInstalled`). */
export function matchesQuery(entry: GalleryEntry, query: string): boolean {
  const q = query.trim().toLowerCase();
  return q === '' || [entry.id, entry.name, entry.description].some((s) => typeof s === 'string' && s.toLowerCase().includes(q));
}

// --- the installed store -------------------------------------------------------------------------
// One record per extension id in Studio's own storage (never koine.config: these are one user's choices).

const INSTALLED_KEY = 'koine.studio.extensions';

/** One installed extension: the manifest it was installed from, and whether it is enabled. */
export interface InstalledExtension {
  entry: GalleryEntry;
  enabled: boolean;
}

function isInstalled(v: unknown): v is InstalledExtension {
  const r = v as InstalledExtension | null;
  return !!r && typeof r === 'object' && typeof r.enabled === 'boolean' && typeof r.entry?.id === 'string';
}

/** Every installed extension, keyed by id. Malformed records are dropped, never trusted. */
export function loadInstalled(): Record<string, InstalledExtension> {
  const out: Record<string, InstalledExtension> = {};
  for (const [id, rec] of Object.entries(readJsonObject(INSTALLED_KEY))) {
    if (isInstalled(rec) && rec.entry.id === id) out[id] = rec;
  }
  return out;
}

function save(id: string, rec: InstalledExtension | null): void {
  patchJsonBlob(INSTALLED_KEY, id, rec);
}

/** Is every capability `entry` declares granted (or does it declare none)? */
function granted(entry: GalleryEntry): boolean {
  return capabilityState(entry, loadExtensionGrants()[entry.id] ?? []) !== 'needs-approval';
}

/** Record the user's approval of everything `entry` declares. */
function grantAll(entry: GalleryEntry): void {
  saveExtensionGrants(entry.id, (entry.capabilities ?? []).map(toGrant));
}

/**
 * Install `entry`. With `grant` (the user approved the capabilities they were shown) its declared
 * capabilities are granted; without it, an extension declaring any stays disabled until approved.
 * A registry entry (it carries the index's `sha256`, #2257) always lands disabled with nothing granted:
 * the user consents afterwards, through the installed extension's capability list or its toggle.
 */
export function installExtension(entry: GalleryEntry, grant = false): InstalledExtension {
  const remote = entry.sha256 !== undefined;
  if (grant && !remote) grantAll(entry);
  const rec = { entry, enabled: !remote && granted(entry) };
  save(entry.id, rec);
  return rec;
}

/** Turn an installed extension on or off. Enabling one that still needs approval is refused (returns
 *  false) unless `grant` records the user's approval. Disabling keeps the record and the grants. */
export function setExtensionEnabled(id: string, enabled: boolean, grant = false): boolean {
  const rec = loadInstalled()[id];
  if (!rec) return false;
  if (enabled) {
    if (grant) grantAll(rec.entry);
    if (!granted(rec.entry)) return false;
  }
  save(id, { ...rec, enabled });
  return true;
}

/** What {@link updateExtension} did. */
export type UpdateOutcome = 'updated' | 'up-to-date' | 'needs-approval' | 'not-installed';

/** Does `entry` declare a capability that is neither granted nor declared by the installed version? An
 *  extension installed disabled still takes a same-capability update; it simply stays disabled. */
export function escalates(entry: GalleryEntry, installed: InstalledExtension): boolean {
  const known = [...(loadExtensionGrants()[entry.id] ?? []), ...(installed.entry.capabilities ?? []).map(toGrant)];
  return ungrantedCapabilities(entry, known).length > 0;
}

/** Replace an installed extension with `entry`'s version. A same-capability update applies; one that
 *  {@link escalates} changes nothing unless `grant` records the user's approval. */
export function updateExtension(entry: GalleryEntry, grant = false): UpdateOutcome {
  const rec = loadInstalled()[entry.id];
  if (!rec) return 'not-installed';
  if (rec.entry.version === entry.version) return 'up-to-date';
  if (grant) grantAll(entry);
  else if (escalates(entry, rec)) return 'needs-approval';
  else {
    // Keep only grants the new version still declares, so a dropped-then-re-added capability asks again.
    const declared = new Set((entry.capabilities ?? []).map((c) => JSON.stringify(toGrant(c))));
    const kept = (loadExtensionGrants()[entry.id] ?? []).filter((g) => declared.has(JSON.stringify(g)));
    saveExtensionGrants(entry.id, kept.length ? kept : null);
  }
  save(entry.id, { entry, enabled: rec.enabled });
  return 'updated';
}

/** Remove an installed extension and everything recorded for it: the record and its grants. */
export function uninstallExtension(id: string): void {
  saveExtensionGrants(id, null);
  save(id, null);
}

// --- contributions -------------------------------------------------------------------------------

type Contrib = Record<string, unknown>;
const list = (entry: GalleryEntry, kind: string) => (entry.contributes?.[kind] ?? []) as readonly Contrib[];

/** The registry-shaped contributions of one installed extension. Settings are not mapped yet: a
 *  contributed row needs its own leaf schema in settingsSchema first. */
export function toContributedSet({ entry, enabled }: InstalledExtension): ContributedSet {
  const contributes: Partial<ExtensionContributionSet> = {
    themes: list(entry, 'themes').map((t) => ({ id: String(t.id), label: String(t.label) })),
    snippets: list(entry, 'snippets').map((s) => ({ language: String(s.language), path: String(s.path) })),
    commands: list(entry, 'commands').map((c) => ({
      id: String(c.id),
      cat: 'action' as const,
      title: String(c.title),
      cmdId: String(c.runs),
    })),
    mcpServers: list(entry, 'mcpServers').map((m) => ({
      id: String(m.id),
      label: String(m.label),
      command: String(m.command),
      args: (m.args as readonly string[] | undefined) ?? [],
    })),
    exportPresets: list(entry, 'exportPresets') as unknown as ExtensionContributionSet['exportPresets'],
    severityProfiles: list(entry, 'severityProfiles') as unknown as ExtensionContributionSet['severityProfiles'],
  };
  return { extensionId: entry.id, enabled, contributes };
}
