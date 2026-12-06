// Extension contributions (issue #1937, Stage 0 of the extension epic #1936, ADR 0020). Studio's
// registries — settings, the ⌘K palette, themes, MCP servers, export presets — are no longer closed
// literals: each one is `built-ins + contributions`, merged here. Contributions are pure data
// (koine-extension.json, validated by Koine.Compiler's ExtensionManifestValidator — one
// implementation, never re-done in TypeScript) and strictly additive: an extension cannot remove or
// override a built-in. DOM-free.
import type { FieldDef } from '@/settings/settingsSchema';
import type { CatalogEntry } from '@/launcher/catalog';

/** A colour theme a registry can offer (built-ins: dark, light). Must satisfy ADR 0004's Concept-Colors contract. */
export interface ThemeDef {
  id: string;
  label: string;
}

/** An editor snippet file for one language. */
export interface SnippetDef {
  language: string;
  path: string;
}

/** An MCP server Studio knows how to launch: `command` + `args` (the shape Zed uses for context servers). */
export interface McpServerDef {
  id: string;
  label: string;
  command: string;
  args: readonly string[];
}

/** A named option bundle over one of the existing diagram export formats. */
export interface ExportPreset {
  id: string;
  label: string;
  format: 'svg' | 'png' | 'plantuml';
  options?: Readonly<Record<string, unknown>>;
}

/** A diagnostic severity profile: `KOIxxxx` → severity, applied like koine.config's `[diagnostics]`. */
export interface SeverityProfile {
  id: string;
  label: string;
  rules: Readonly<Record<string, 'none' | 'hidden' | 'info' | 'warning' | 'error'>>;
}

/** Every registry an extension can contribute to, one list each. */
export interface ExtensionContributionSet {
  settings: readonly FieldDef[];
  /** Palette entries; a contributed entry's `cmdId` is the EXISTING command it runs (`runs` in the manifest). */
  commands: readonly CatalogEntry[];
  themes: readonly ThemeDef[];
  snippets: readonly SnippetDef[];
  mcpServers: readonly McpServerDef[];
  exportPresets: readonly ExportPreset[];
  severityProfiles: readonly SeverityProfile[];
}

/** One installed extension's contributions, and whether the user has it enabled. */
export interface ContributedSet {
  extensionId: string;
  enabled: boolean;
  contributes: Partial<ExtensionContributionSet>;
}

/** The empty set — the base each registry spreads its built-ins over. */
export const NO_CONTRIBUTIONS: ExtensionContributionSet = {
  settings: [],
  commands: [],
  themes: [],
  snippets: [],
  mcpServers: [],
  exportPresets: [],
  severityProfiles: [],
};

const KINDS = Object.keys(NO_CONTRIBUTIONS) as (keyof ExtensionContributionSet)[];

/**
 * Merge enabled extensions' contributions into the built-ins: built-ins first, in their own order,
 * then each enabled extension's entries in extension-id order (deterministic whatever the install
 * order). Disabled extensions contribute nothing. Never mutates its inputs.
 */
export function mergeContributions(
  builtIns: ExtensionContributionSet,
  contributed: readonly ContributedSet[],
): ExtensionContributionSet {
  const enabled = contributed
    .filter((c) => c.enabled)
    .sort((a, b) => (a.extensionId < b.extensionId ? -1 : a.extensionId > b.extensionId ? 1 : 0));
  const merged = { ...builtIns };
  for (const kind of KINDS) {
    (merged as Record<string, readonly unknown[]>)[kind] = [
      ...builtIns[kind],
      ...enabled.flatMap((c): readonly unknown[] => c.contributes[kind] ?? []),
    ];
  }
  return merged;
}

// ponytail: nothing installs an extension yet — install/enable and the gallery are Stage 3 (#1941).
// This is the seam they fill; until then every registry below resolves to exactly its built-ins.
const installed: ContributedSet[] = [];

/** The installed extensions' contribution sets (always empty in Stage 0). */
export function installedContributions(): readonly ContributedSet[] {
  return installed;
}

/** One registry's built-ins plus every enabled extension's contributions of that kind. */
export function withContributions<K extends keyof ExtensionContributionSet>(
  kind: K,
  builtIns: ExtensionContributionSet[K],
): ExtensionContributionSet[K] {
  return mergeContributions({ ...NO_CONTRIBUTIONS, [kind]: builtIns }, installed)[kind];
}
