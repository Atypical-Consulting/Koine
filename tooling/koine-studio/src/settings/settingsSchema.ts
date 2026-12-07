// DOM-free. Owns the Draft 2020-12 schema for the editable settings.json document plus the
// serialization helpers. The secret aiApiKey is NEVER declared, serialized, or accepted here:
// the schema is additionalProperties:false and the parser re-injects the live in-memory key.
import Ajv2020, { type ErrorObject } from 'ajv/dist/2020';
import { isEmitTarget } from '@/shared/emitTargets';
import { DEFAULT_SETTINGS, WORKSPACE_SCOPED_KEYS, type Settings } from './persistence';
import { withContributions } from '@/extensions/contributions';

// --- the field map: the single source of truth (#750) ------------------------
// One declarative table maps each runtime `Settings` key to its VS Code-style namespaced
// position in the editable JSON document (`group.docKey`). The serializer, the parser, the
// nested JSON Schema, and the parity test all DERIVE from this table, so the three-way drift
// the old code risked (Settings type vs schema vs serializer) is structurally impossible and a
// new setting is one row. The runtime type stays FLAT — only the *document* the user edits is
// grouped — so no localStorage migration and no churn to the ~63 `settings.<field>` read sites.
//
// The secret `aiApiKey` is deliberately absent here (as in the schema and document); the parser
// re-injects the live in-memory key. A later switch to dotted-flat keys ("editor.fontSize") is a
// one-function change to the serializer, since the map already carries the group + key.

/** The VS Code-style namespaces the settings document groups its fields under. */
export type SettingsGroup =
  | 'appearance'
  | 'editor'
  | 'ai'
  | 'mcp'
  | 'preview'
  | 'lsp'
  | 'account'
  | 'terminal'
  | 'collab';

/** One row of the field map: a runtime key placed at `group.docKey` in the JSON document. */
export interface FieldDef {
  runtimeKey: Exclude<keyof Settings, 'aiApiKey'>;
  group: SettingsGroup;
  docKey: string;
}

/**
 * Every non-secret `Settings` key, in document order. Most doc keys match the runtime key; the
 * few that differ (e.g. runtime `enableMinimap` → doc `editor.minimap`, `aiProvider` → `ai.provider`)
 * are the renames that live ONLY in the document — the runtime field names never change.
 */
const BUILT_IN_SETTINGS_FIELDS: readonly FieldDef[] = [
  { runtimeKey: 'theme', group: 'appearance', docKey: 'theme' },
  { runtimeKey: 'accent', group: 'appearance', docKey: 'accent' },
  { runtimeKey: 'reduceMotion', group: 'appearance', docKey: 'reduceMotion' },
  { runtimeKey: 'fontFamily', group: 'appearance', docKey: 'fontFamily' },
  { runtimeKey: 'fontSize', group: 'editor', docKey: 'fontSize' },
  { runtimeKey: 'lineHeight', group: 'editor', docKey: 'lineHeight' },
  { runtimeKey: 'wordWrap', group: 'editor', docKey: 'wordWrap' },
  { runtimeKey: 'tabSize', group: 'editor', docKey: 'tabSize' },
  { runtimeKey: 'formatOnSave', group: 'editor', docKey: 'formatOnSave' },
  { runtimeKey: 'autoSave', group: 'editor', docKey: 'autoSave' },
  { runtimeKey: 'enableMinimap', group: 'editor', docKey: 'minimap' },
  { runtimeKey: 'defaultCanvasZoom', group: 'editor', docKey: 'defaultCanvasZoom' },
  { runtimeKey: 'aiProvider', group: 'ai', docKey: 'provider' },
  { runtimeKey: 'aiBaseUrl', group: 'ai', docKey: 'baseUrl' },
  { runtimeKey: 'aiModel', group: 'ai', docKey: 'model' },
  { runtimeKey: 'aiModelOpenai', group: 'ai', docKey: 'modelOpenai' },
  { runtimeKey: 'aiAgenticTools', group: 'ai', docKey: 'agenticTools' },
  { runtimeKey: 'aiInlineCompletions', group: 'ai', docKey: 'inlineCompletions' },
  { runtimeKey: 'aiConstrainGrammar', group: 'ai', docKey: 'constrainGrammar' },
  { runtimeKey: 'aiTemperature', group: 'ai', docKey: 'temperature' },
  { runtimeKey: 'acpAgent', group: 'ai', docKey: 'agent' },
  { runtimeKey: 'acpCustomAgents', group: 'ai', docKey: 'customAgents' },
  { runtimeKey: 'mcpEnabled', group: 'mcp', docKey: 'enabled' },
  { runtimeKey: 'mcpPort', group: 'mcp', docKey: 'port' },
  { runtimeKey: 'mcpClient', group: 'mcp', docKey: 'client' },
  { runtimeKey: 'previewTarget', group: 'preview', docKey: 'target' },
  { runtimeKey: 'lspTrace', group: 'lsp', docKey: 'trace' },
  { runtimeKey: 'displayName', group: 'account', docKey: 'displayName' },
  { runtimeKey: 'terminalShellArgs', group: 'terminal', docKey: 'shellArgs' },
  { runtimeKey: 'collabBindAddress', group: 'collab', docKey: 'bindAddress' },
  { runtimeKey: 'collabRelayUrl', group: 'collab', docKey: 'relayUrl' },
  { runtimeKey: 'startupView', group: 'appearance', docKey: 'startupView' },
];

/**
 * The field map: the built-in rows above, then any enabled extension's contributed settings
 * (issue #1937). Every consumer below derives from this table. Stage 0 installs no extension, so it
 * equals the built-ins; giving a contributed row its leaf schema is the Stage 3 loader's job (#1941).
 */
export const SETTINGS_FIELDS: readonly FieldDef[] = withContributions('settings', BUILT_IN_SETTINGS_FIELDS);

// --- per-field leaf schemas -------------------------------------------------
// One leaf schema per runtime key, carrying its type/enum/bounds (mirroring the editor input bounds
// in persistence.ts and the enum rosters AccentName/McpClientId/lspTrace/aiProvider) plus a
// VS Code-style `title`/`description` — the seed for JSON-editor hovers/IntelliSense (surfacing them
// in the editor UI is a follow-up). Both the nested document schema and the legacy flat schema are
// built from these, keyed by runtime key, so they can never drift from the field map.
type LeafSchema = Record<string, unknown>;

const LEAF_SCHEMAS: Record<FieldDef['runtimeKey'], LeafSchema> = {
  theme: { type: 'string', enum: ['dark', 'light'], title: 'Theme', description: 'Studio color theme.' },
  accent: {
    type: 'string',
    enum: ['blue', 'teal', 'violet', 'amber'],
    title: 'Accent',
    description: 'Accent hue applied over the active theme.',
  },
  reduceMotion: { type: 'boolean', title: 'Reduce motion', description: 'Collapse UI animations and transitions.' },
  fontFamily: {
    type: 'string',
    title: 'Editor font',
    description: 'Editor font stack (CSS font-family). Empty uses the theme default.',
  },
  fontSize: { type: 'number', minimum: 10, maximum: 22, title: 'Font size', description: 'Editor text size in pixels.' },
  lineHeight: {
    type: 'number',
    minimum: 1.2,
    maximum: 2.4,
    title: 'Line height',
    description: 'Editor line height as a multiple of the font size.',
  },
  wordWrap: { type: 'boolean', title: 'Word wrap', description: 'Soft-wrap long editor lines.' },
  tabSize: { type: 'integer', minimum: 1, maximum: 8, title: 'Tab size', description: 'Indent width in spaces.' },
  formatOnSave: { type: 'boolean', title: 'Format on save', description: 'Run the formatter when a file is saved.' },
  autoSave: { type: 'boolean', title: 'Auto save', description: 'Persist dirty buffers automatically after a short idle.' },
  enableMinimap: { type: 'boolean', title: 'Minimap', description: 'Show the editor minimap (document overview).' },
  defaultCanvasZoom: {
    // `number`, not `integer`: the Visual control and the load-time clamp keep a finite value as-is (like
    // fontSize/lineHeight/temperature), so the JSON editor must accept the same — an `integer` schema would
    // reject a fractional zoom the number control could persist (#762). The readout rounds for display.
    type: 'number',
    minimum: 10,
    maximum: 800,
    title: 'Default canvas zoom',
    description: 'Initial zoom (%) for a freshly-opened domain diagram canvas.',
  },
  aiProvider: {
    type: 'string',
    enum: ['anthropic', 'openai'],
    title: 'Provider',
    description: 'Which AI backend the assistant uses.',
  },
  aiBaseUrl: { type: 'string', title: 'Base URL', description: 'Base URL for the OpenAI-compatible provider.' },
  aiModel: { type: 'string', title: 'Model (Anthropic)', description: 'Anthropic model id.' },
  aiModelOpenai: { type: 'string', title: 'Model (OpenAI)', description: 'OpenAI-compatible model id.' },
  aiAgenticTools: {
    type: 'boolean',
    title: 'Agentic tools',
    description: 'Advertise the Koine compiler tools to the OpenAI-compatible model.',
  },
  aiInlineCompletions: {
    type: 'boolean',
    title: 'Inline completions',
    description: 'LLM ghost-text completions in the editor.',
  },
  aiConstrainGrammar: {
    type: 'boolean',
    title: 'Constrain grammar',
    description: 'Guarantee the assistant generated .koi parses.',
  },
  aiTemperature: {
    type: 'number',
    minimum: 0,
    maximum: 2,
    title: 'Temperature',
    description: 'Assistant sampling temperature (0..2). Lower is more deterministic.',
  },
  acpAgent: {
    type: 'string',
    minLength: 1,
    title: 'Coding agent',
    description: 'Id of the ACP coding agent the desktop assistant launches: claude-code, codex, goose-local, or a custom agent id.',
  },
  acpCustomAgents: {
    type: 'array',
    items: {
      type: 'object',
      additionalProperties: false,
      required: ['id', 'command'],
      properties: {
        id: { type: 'string', minLength: 1 },
        label: { type: 'string' },
        command: { type: 'string', minLength: 1 },
        args: { type: 'array', items: { type: 'string' } },
        env: {
          type: 'array',
          items: {
            type: 'object',
            additionalProperties: false,
            required: ['name', 'value'],
            properties: { name: { type: 'string', minLength: 1 }, value: { type: 'string' } },
          },
        },
      },
    },
    title: 'Custom coding agents',
    description:
      'Extra ACP agents for the desktop assistant: { id, label, command, args, env: [{ name, value }] }. The first launch of each asks for your consent in a native dialog. A value whose name looks like a credential (KEY, TOKEN, SECRET, PASS, …) is moved to the encrypted secret store on save and shown blank here; leave it blank to keep it, remove the row to delete it.',
  },
  mcpEnabled: { type: 'boolean', title: 'Enable MCP', description: 'Enable the local MCP server (desktop sidecar).' },
  mcpPort: {
    type: 'integer',
    minimum: 0,
    maximum: 65535,
    title: 'Port',
    description: 'Fixed loopback port for the MCP server (0 = pick automatically). Default 56463.',
  },
  mcpClient: {
    type: 'string',
    enum: ['claude-desktop', 'lm-studio', 'cursor', 'vscode', 'generic'],
    title: 'MCP client',
    description: 'Which client the MCP setup recipe targets.',
  },
  previewTarget: { type: 'string', title: 'Preview target', description: 'The language the emitted-code preview renders.' },
  lspTrace: {
    type: 'string',
    enum: ['off', 'messages', 'verbose'],
    title: 'LSP trace',
    description: 'Language-server trace verbosity.',
  },
  displayName: {
    type: 'string',
    title: 'Display name',
    description: 'Name attributed to review comments authored from Studio.',
  },
  terminalShellArgs: {
    type: 'array',
    // `minLength: 1` rejects a blank token in the JSON editor (a blank arg makes the shell exit on spawn,
    // #467); the load path drops blanks too (coerceShellArgs), so what applies == what survives a reload.
    items: { type: 'string', minLength: 1 },
    title: 'Terminal shell args',
    description: 'Arguments for the integrated terminal shell (desktop). Empty uses the default login shell (["-l"]).',
  },
  collabBindAddress: {
    type: 'string',
    title: 'Collaboration bind address',
    description:
      'Address the desktop collaboration broker listens on and advertises in the join token. Loopback (127.0.0.1) keeps the session on this machine; set your LAN address to invite others. Traffic is always encrypted, so widening this costs reach, not privacy — but the join token is still a bearer credential: anyone you send it to can edit the model.',
  },
  collabRelayUrl: {
    type: 'string',
    title: 'Collaboration relay',
    description:
      'Optional relay to broker collaboration sessions through instead of this machine. Desktop: host:port/<public-key> — the key is what your session pins so nobody can answer in the relay’s place. Browser: a WebSocket relay URL such as wss://relay.example/collab (run one with `koine collab-relay`; plain ws:// only to this machine) — it is what lets a browser tab collaborate at all. A relay reads the session in the clear, so it is a machine you have to trust. Blank hosts the session locally (desktop only).',
  },
  startupView: {
    type: 'string',
    enum: ['home', 'lastWorkspace'],
    title: 'On startup',
    description: 'Which view to open on a cold start: home screen (default) or last workspace (auto-resume).',
  },
};

// --- per-field UI copy accessor (#765) --------------------------------------
// The settings.json editor surfaces each field's `title`/`description` as a hover tooltip and as
// completion detail. Both read this DOM-free accessor, derived from the field map + leaf schemas
// (keyed by the document path `group.docKey`, matching the JSON pointer the editor resolves at the
// cursor) so the editor never has to know the schema's nested shape and the copy can't drift from the
// field map. The secret `aiApiKey` has no field-map row, so it is structurally absent here — no
// hover/completion copy can ever leak it.

/** A field's human-readable title + description, surfaced in the settings.json editor's hover/completion. */
export interface SettingsFieldMeta {
  readonly title: string;
  readonly description: string;
}

/** `${group}.${docKey}` → {@link SettingsFieldMeta}, derived from {@link SETTINGS_FIELDS} + the leaf schemas. */
export const SETTINGS_FIELD_META: Readonly<Record<string, SettingsFieldMeta>> = (() => {
  const out: Record<string, SettingsFieldMeta> = {};
  for (const f of SETTINGS_FIELDS) {
    const leaf = LEAF_SCHEMAS[f.runtimeKey];
    out[`${f.group}.${f.docKey}`] = {
      title: typeof leaf.title === 'string' ? leaf.title : '',
      description: typeof leaf.description === 'string' ? leaf.description : '',
    };
  }
  return out;
})();

/** Look up a field's title/description by its document group + key (e.g. `'editor'`, `'tabSize'`).
 *  Returns `undefined` for an unknown group/key so the editor's hover/completion degrade silently. */
export function settingsFieldMeta(group: string, docKey: string): SettingsFieldMeta | undefined {
  return SETTINGS_FIELD_META[`${group}.${docKey}`];
}

const SCHEMA_DIALECT = 'https://json-schema.org/draft/2020-12/schema';

/** Build the nested, namespaced document schema from the field map: one object per group, each
 *  `additionalProperties:false`, leaves carrying their leaf schema. Root is `additionalProperties:false`. */
function buildNestedSchema() {
  const groups: Record<string, { type: 'object'; additionalProperties: false; properties: Record<string, LeafSchema> }> = {};
  for (const f of SETTINGS_FIELDS) {
    (groups[f.group] ??= { type: 'object', additionalProperties: false, properties: {} }).properties[f.docKey] =
      LEAF_SCHEMAS[f.runtimeKey];
  }
  return { $schema: SCHEMA_DIALECT, type: 'object', additionalProperties: false, properties: groups };
}

/**
 * Build a flat Draft 2020-12 JSON schema from an explicit key list. Every key must be a
 * `FieldDef['runtimeKey']` so TypeScript rejects unknown or non-existent settings keys at author
 * time. The result is `additionalProperties:false`, so any key not in `keys` is rejected by AJV.
 *
 * Callers:
 * - `LEGACY_FLAT_SCHEMA` — every runtime key in `SETTINGS_FIELDS` order.
 * - `WORKSPACE_SETTINGS_JSON_SCHEMA` — only the four `WORKSPACE_SCOPED_KEYS`.
 */
function buildFlatSchema(keys: readonly FieldDef['runtimeKey'][]) {
  const properties: Record<string, LeafSchema> = {};
  for (const k of keys) properties[k] = LEAF_SCHEMAS[k];
  return { $schema: SCHEMA_DIALECT, type: 'object', additionalProperties: false as const, properties };
}

/** The nested, namespaced settings document schema (#750) — the source the JSON editor validates against. */
export const SETTINGS_JSON_SCHEMA = buildNestedSchema();

/** The pre-#750 flat schema, retained only to validate a legacy/hand-saved flat document. */
const LEGACY_FLAT_SCHEMA = buildFlatSchema(SETTINGS_FIELDS.map((f) => f.runtimeKey));

const ajv = new Ajv2020({ allErrors: true, strict: false });
const validateNested = ajv.compile(SETTINGS_JSON_SCHEMA);
const validateFlat = ajv.compile(LEGACY_FLAT_SCHEMA);

// --- workspace-scoped settings document schema (#736, #792) ------------------
// The workspace JSON document now uses the SAME grouped-key shape as the user document (#792):
// `preview.target`, `editor.formatOnSave`, `editor.wordWrap`, `lsp.trace` — a subset of the
// full user-scope groups. This makes copy-paste of fields between the two scopes work out of
// the box (no key-shape change needed). The schema is derived from SETTINGS_FIELDS restricted
// to WORKSPACE_SCOPED_KEYS, so it can never drift from the field map.
//
// The pre-#792 flat schema (runtime keys at the top level: `previewTarget`, `formatOnSave`, …)
// is retained as LEGACY_WORKSPACE_FLAT_SCHEMA so jsonDocToWorkspaceOverrides can still accept
// an old hand-saved or tool-generated document without rejecting it.

/** Set of workspace-scoped runtime keys; used to detect a legacy flat workspace document. */
const WORKSPACE_SCOPED_KEY_SET = new Set<string>(WORKSPACE_SCOPED_KEYS);

/** Build the grouped workspace schema: one object group per namespace (preview, editor, lsp),
 *  each `additionalProperties:false`, covering only the {@link WORKSPACE_SCOPED_KEYS} subset.
 *  Derived from {@link SETTINGS_FIELDS} restricted to workspace-scoped keys so it can never
 *  drift from the field map. Mirrors the user-scope nested schema shape, enabling copy-paste
 *  of fields between the two scopes without key-shape errors (#792). */
function buildWorkspaceGroupedSchema() {
  const groups: Record<string, { type: 'object'; additionalProperties: false; properties: Record<string, LeafSchema> }> = {};
  for (const f of SETTINGS_FIELDS) {
    if (!WORKSPACE_SCOPED_KEY_SET.has(f.runtimeKey)) continue;
    (groups[f.group] ??= { type: 'object', additionalProperties: false, properties: {} }).properties[f.docKey] =
      LEAF_SCHEMAS[f.runtimeKey];
  }
  return { $schema: SCHEMA_DIALECT, type: 'object', additionalProperties: false as const, properties: groups };
}

/** The Draft 2020-12 JSON schema for the workspace-level settings.json document (#792).
 *  Grouped by namespace (preview / editor / lsp) with the same `group.docKey` shape as the
 *  user-scope settings document, so fields copy-paste cleanly between scopes. Properties are
 *  the workspace-scoped subset of {@link SETTINGS_FIELDS}; `additionalProperties:false` rejects
 *  any other group or key, including non-scoped user-level settings. */
export const WORKSPACE_SETTINGS_JSON_SCHEMA = buildWorkspaceGroupedSchema();

/** Pre-#792 flat workspace schema: retained to accept a legacy flat workspace document in
 *  {@link jsonDocToWorkspaceOverrides}. Properties are the four {@link WORKSPACE_SCOPED_KEYS}
 *  (runtime key names); `additionalProperties:false` rejects other keys. */
const LEGACY_WORKSPACE_FLAT_SCHEMA = buildFlatSchema(WORKSPACE_SCOPED_KEYS as readonly FieldDef['runtimeKey'][]);

const validateWorkspace = ajv.compile(WORKSPACE_SETTINGS_JSON_SCHEMA);
/** Validates a legacy flat workspace document (pre-#792 format with runtime keys at root). */
const validateWorkspaceFlat = ajv.compile(LEGACY_WORKSPACE_FLAT_SCHEMA);

/** Detect a legacy flat workspace doc: a non-null, non-array object with at least one
 *  workspace-scoped runtime key at the top level (e.g. `previewTarget`). The grouped doc's
 *  top-level keys are group names (`preview`, `editor`, `lsp`) — never runtime keys — so
 *  the two shapes are unambiguous; `{}` is treated as grouped (valid, empty partial). */
function isWorkspaceLegacyFlat(parsed: unknown): boolean {
  if (parsed === null || typeof parsed !== 'object' || Array.isArray(parsed)) return false;
  return Object.keys(parsed).some((k) => WORKSPACE_SCOPED_KEY_SET.has(k));
}

/**
 * Serialize a `Partial<Settings>` of workspace overrides to a pretty-printed JSON string
 * using the grouped `group.docKey` shape (#792). Only the four {@link WORKSPACE_SCOPED_KEYS}
 * are emitted, grouped by their {@link SETTINGS_FIELDS} namespace; keys not present in
 * `overrides` are omitted. An object with no scoped keys serializes to `{}`.
 */
export function workspaceOverridesToJsonDoc(overrides: Partial<Settings>): string {
  const out: Record<string, Record<string, unknown>> = {};
  for (const f of SETTINGS_FIELDS) {
    if (!WORKSPACE_SCOPED_KEY_SET.has(f.runtimeKey)) continue;
    if (!Object.prototype.hasOwnProperty.call(overrides, f.runtimeKey)) continue;
    (out[f.group] ??= {})[f.docKey] = overrides[f.runtimeKey as keyof Settings];
  }
  return JSON.stringify(out, null, 2);
}

/**
 * Parse and schema-validate a workspace settings.json document, returning either a
 * `Partial<Settings>` of only the recognized scoped keys present, or structured diagnostics.
 *
 * Accepts both the grouped `group.docKey` shape (#792) and the legacy flat runtime-key shape
 * (pre-#792), so an old hand-saved or tool-generated document is never silently broken.
 * Mirrors `jsonDocToSettings` in error-ordering and the `previewTarget`/`isEmitTarget` guard.
 */
export function jsonDocToWorkspaceOverrides(
  text: string,
): { overrides?: Partial<Settings>; errors?: Array<{ message: string; line?: number }> } {
  let parsed: unknown;
  try {
    parsed = JSON.parse(text);
  } catch (err) {
    return { errors: [{ message: (err as Error).message }] };
  }

  // Detect and handle a legacy flat workspace document (pre-#792: runtime keys at the top level).
  // A grouped document's top-level keys are group names (preview, editor, lsp) — never runtime
  // keys — so the two shapes are unambiguous (same approach as isLegacyFlat for user settings).
  if (isWorkspaceLegacyFlat(parsed)) {
    if (!validateWorkspaceFlat(parsed)) {
      const ordered = [...(validateWorkspaceFlat.errors ?? [])].sort(
        (a, b) => (a.instancePath ? 0 : 1) - (b.instancePath ? 0 : 1),
      );
      return { errors: ordered.map((e) => ({ message: formatError(e) })) };
    }
    const obj = parsed as Record<string, unknown>;
    const out: Partial<Settings> = {};
    for (const k of WORKSPACE_SCOPED_KEYS) {
      if (Object.prototype.hasOwnProperty.call(obj, k)) {
        (out as Record<string, unknown>)[k as string] = obj[k as string];
      }
    }
    if ('previewTarget' in out && !isEmitTarget(out.previewTarget)) {
      return { errors: [{ message: `previewTarget: unknown emit target "${String(out.previewTarget)}"` }] };
    }
    return { overrides: out };
  }

  // New grouped format (#792): validate with the grouped workspace schema.
  if (!validateWorkspace(parsed)) {
    return { errors: sortedValidationErrors(validateWorkspace.errors ?? []) };
  }
  // Extract recognized scoped keys from the grouped document using the SETTINGS_FIELDS table,
  // translating group.docKey → runtimeKey so the output is always flat runtime keys.
  const obj = parsed as Record<string, Record<string, unknown>>;
  const out: Partial<Settings> = {};
  for (const f of SETTINGS_FIELDS) {
    if (!WORKSPACE_SCOPED_KEY_SET.has(f.runtimeKey)) continue;
    const group = obj[f.group];
    if (group === undefined || group === null || typeof group !== 'object') continue;
    if (!Object.prototype.hasOwnProperty.call(group, f.docKey)) continue;
    (out as Record<string, unknown>)[f.runtimeKey] = group[f.docKey];
  }
  // previewTarget guard: open string in the leaf schema, so validate against the live emit-target
  // registry (same predicate coercePreviewTarget uses) via the shared helper.
  const ptErrors = rejectBadPreviewTarget(out);
  if (ptErrors) return { errors: ptErrors };
  return { overrides: out };
}

/** Runtime keys, used to detect a legacy flat document by its top-level keys (which are runtime keys,
 *  whereas a grouped document's top-level keys are group names — the two sets never overlap). */
const RUNTIME_KEYS = new Set<string>(SETTINGS_FIELDS.map((f) => f.runtimeKey));

/** group → (docKey → runtimeKey), for flattening a validated grouped document back to the flat runtime shape. */
const DOC_TO_RUNTIME: Record<string, Record<string, FieldDef['runtimeKey']>> = (() => {
  const out: Record<string, Record<string, FieldDef['runtimeKey']>> = {};
  for (const f of SETTINGS_FIELDS) (out[f.group] ??= {})[f.docKey] = f.runtimeKey;
  return out;
})();

/**
 * Pretty, grouped settings.json with the secret stripped — what the JSON editor renders. Builds
 * `{ [group]: { [docKey]: value } }` from {@link SETTINGS_FIELDS}, so the document is namespaced
 * (appearance / editor / ai / mcp / preview / lsp / account) while the runtime object stays flat.
 */
export function settingsToJsonDoc(s: Settings): string {
  const out: Record<string, Record<string, unknown>> = {};
  for (const f of SETTINGS_FIELDS) {
    (out[f.group] ??= {})[f.docKey] = s[f.runtimeKey];
  }
  return JSON.stringify(out, null, 2);
}

function formatError(e: ErrorObject): string {
  const where = e.instancePath
    ? e.instancePath.replace(/^\//, '')
    : (e.params as { additionalProperty?: string }).additionalProperty ?? '';
  return where ? `${where}: ${e.message}` : (e.message ?? 'invalid value');
}

/**
 * Sort AJV errors so field-specific errors (instancePath set) surface before structural root errors
 * (additionalProperties, whose instancePath is empty) and format them into diagnostic objects. This
 * ordering is shared by `jsonDocToSettings` and `jsonDocToWorkspaceOverrides`; extracting it here
 * guarantees the two converters can never drift.
 */
function sortedValidationErrors(ajvErrors: ErrorObject[]): Array<{ message: string; line?: number }> {
  return [...ajvErrors]
    .sort((a, b) => (a.instancePath ? 0 : 1) - (b.instancePath ? 0 : 1))
    .map((e) => ({ message: formatError(e) }));
}

/**
 * Reject a validated partial settings object whose `previewTarget` is not in the live emit-target
 * registry. Returns a one-item diagnostics array when the value is invalid, `null` when it's absent
 * or valid. Shared by `jsonDocToSettings` and `jsonDocToWorkspaceOverrides` so the message text is
 * guaranteed identical across both paths and the predicate (`isEmitTarget`) is applied once.
 */
function rejectBadPreviewTarget(out: Partial<Settings>): Array<{ message: string }> | null {
  if ('previewTarget' in out && !isEmitTarget(out.previewTarget)) {
    return [{ message: `previewTarget: unknown emit target "${String(out.previewTarget)}"` }];
  }
  return null;
}

/** Detect a legacy FLAT document: a plain object with at least one top-level key that is a runtime
 *  key. A grouped document's top-level keys are group names (which are never runtime keys), so the
 *  two shapes are unambiguous; `{}` is treated as grouped (a valid, empty partial). */
function isLegacyFlat(parsed: unknown): boolean {
  if (parsed === null || typeof parsed !== 'object' || Array.isArray(parsed)) return false;
  return Object.keys(parsed).some((k) => RUNTIME_KEYS.has(k));
}

/** Flatten a validated document to a Partial<Settings> of ONLY the keys it actually carries, so
 *  omitted fields fall back to `current` on merge (the "merge onto current" semantics). */
function flattenDoc(parsed: unknown, flat: boolean): Partial<Settings> {
  const out: Record<string, unknown> = {};
  if (flat) {
    const o = parsed as Record<string, unknown>;
    for (const f of SETTINGS_FIELDS) {
      if (Object.prototype.hasOwnProperty.call(o, f.runtimeKey)) out[f.runtimeKey] = o[f.runtimeKey];
    }
  } else {
    const o = parsed as Record<string, Record<string, unknown>>;
    for (const [group, leaves] of Object.entries(o)) {
      const map = DOC_TO_RUNTIME[group];
      if (!map || leaves === null || typeof leaves !== 'object') continue;
      for (const [docKey, value] of Object.entries(leaves)) {
        const runtimeKey = map[docKey];
        if (runtimeKey) out[runtimeKey] = value;
      }
    }
  }
  return out;
}

/**
 * Parse + schema-validate an edited document — accepting the grouped (#750) shape OR a legacy flat
 * document — and flatten it back to the runtime `Settings` shape. On success returns settings with the
 * secret re-injected from `current` (the JSON never carries it). On failure returns diagnostics only.
 */
export function jsonDocToSettings(
  text: string,
  current: Settings,
): { settings?: Settings; errors?: Array<{ message: string; line?: number }> } {
  let parsed: unknown;
  try {
    parsed = JSON.parse(text);
  } catch (err) {
    return { errors: [{ message: (err as Error).message }] };
  }
  const flat = isLegacyFlat(parsed);
  const validate = flat ? validateFlat : validateNested;
  if (!validate(parsed)) {
    // Surface field-specific errors (a bad enum/range on `theme`, `fontSize`, …) before structural
    // root errors (additionalProperties), so the first diagnostic points at the offending field.
    return { errors: sortedValidationErrors(validate.errors ?? []) };
  }
  const doc = flattenDoc(parsed, flat);
  // previewTarget and aiBaseUrl are deliberately open `string`s in the schema (a dynamic, backend-seeded
  // target must validate), so the schema gate alone lets through values loadSettings() would later drop —
  // the live↔reload divergence (#734). Re-apply the load path's accept-set here so what applies == what survives.
  //
  // previewTarget: VALIDATE against the LIVE EMIT_TARGETS via the shared helper (same predicate
  // coercePreviewTarget uses). An out-of-registry target is a typo or a removed target; reject it with
  // a diagnostic rather than applying a value that the next reload silently snaps back to csharp.
  const ptErrors = rejectBadPreviewTarget(doc);
  if (ptErrors) return { errors: ptErrors };
  // Re-inject the live secret so a JSON edit can never clear or overwrite the encrypted key.
  const next: Settings = { ...current, ...doc, aiApiKey: current.aiApiKey };
  // aiBaseUrl: COERCE empty → default, exactly as loadSettings() does on read (`.length > 0`, no trim),
  // so a blank URL applies live as the same default a reload would restore.
  if (typeof next.aiBaseUrl !== 'string' || next.aiBaseUrl.length === 0) {
    next.aiBaseUrl = DEFAULT_SETTINGS.aiBaseUrl;
  }
  // aiModel: COERCE empty → default, exactly as loadSettings() does on read (`.length > 0`),
  // so a blank model id applies live as the same default a reload would restore (#744, #734 follow-up).
  if (typeof next.aiModel !== 'string' || next.aiModel.length === 0) {
    next.aiModel = DEFAULT_SETTINGS.aiModel;
  }
  return { settings: next };
}
