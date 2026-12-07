// Pure helpers for the assistant's staged-workspace validation (issue #474) and the shared Koine primer.
// The result FORMATTERS are pure functions over the Koine.Wasm / MCP JSON shapes so both hosts emit ONE
// `ok:` diagnostics contract and they can be unit-tested; the display-path index labels the per-turn
// edit session's files (#472). (The raw-LLM tool loop these used to serve went in #2229 — the ACP agent
// brings its own tools.)
import type { EditSession } from '@/ai/editSession';

// --- Koine.Wasm JSON shapes (camelCase, see src/Koine.Wasm/CompilerInterop.LanguageService.cs) -----

interface WPosition {
  line: number;
  character: number;
}
interface WRange {
  start: WPosition;
  end: WPosition;
}
/** LSP diagnostic: severity 1=Error 2=Warning 3=Info 4=Hint; lines are 0-based. */
export interface WDiagnostic {
  range: WRange;
  severity: number;
  code?: string | null;
  message: string;
}
/** One `{uri, diagnostics}` bucket as returned by DiagnoseWorkspace. */
export interface WFileDiagnostics {
  uri: string;
  diagnostics: WDiagnostic[];
}
const SEVERITY = ['', 'error', 'warning', 'info', 'hint'] as const;

/** One diagnostic as a `- [error] line:col message` line (1-based, like the editor gutter). */
function diagLine(d: WDiagnostic): string {
  const sev = SEVERITY[d.severity] ?? 'info';
  const line = d.range.start.line + 1;
  const col = d.range.start.character + 1;
  return `- [${sev}] ${line}:${col} ${d.message}`;
}

/** Summarize a DiagnoseWorkspace result for the model: an ok flag plus the diagnostic list. */
export function formatValidate(buckets: WFileDiagnostics[]): string {
  const all = buckets.flatMap((b) => b.diagnostics ?? []);
  if (!all.length) return 'ok: true — no diagnostics. The model compiles.';
  const errors = all.filter((d) => d.severity === 1).length;
  const warnings = all.filter((d) => d.severity === 2).length;
  return `ok: false — ${errors} error(s), ${warnings} warning(s):\n${all.map(diagLine).join('\n')}`;
}

// --- desktop (MCP) koine_validate normalization (issue #445) -----------------
// The browser host runs koine_validate in-WASM and formats it with formatValidate (above). The Tauri
// DESKTOP host instead proxies koine_validate to the `koine mcp --http` sidecar, which returns the MCP
// ValidateTool JSON payload ({ ok, errorCount, warningCount, diagnostics[] }, see src/Koine.Mcp/Models.cs)
// — a DIFFERENT shape. The desktop host normalizes the payload back to the browser `ok:` string here,
// keeping ONE validation contract rather than teaching every reader two formats.

/** One MCP `DiagnosticInfo` (Koine.Mcp/Models.cs): a STRING severity and an ALREADY-1-based line/column.
 *  Only severity/message/line/column are read here; the rest of the payload's fields are modelled as
 *  optional so a full DiagnosticInfo passes the type checker without being needed. */
export interface McpDiagnostic {
  severity: string;
  message: string;
  line: number;
  column: number;
  code?: string;
  file?: string | null;
  endLine?: number;
  endColumn?: number;
}

/** The MCP `koine_validate` result payload (Koine.Mcp `ValidationResult`). */
export interface McpValidationResult {
  ok: boolean;
  errorCount: number;
  warningCount: number;
  diagnostics: McpDiagnostic[];
}

/** One MCP diagnostic as a `- [severity] line:col message` line. Unlike {@link diagLine}, the severity
 *  is already a string and the line/column are already 1-based, so neither is remapped. */
function mcpDiagLine(d: McpDiagnostic): string {
  return `- [${d.severity}] ${d.line}:${d.column} ${d.message}`;
}

/**
 * Map an MCP {@link McpValidationResult} to the EXACT browser {@link formatValidate} string, so either
 * host's koine_validate result reads the same. Byte-for-byte with the browser: no diagnostics ⇒
 * `ok: true — no diagnostics. The model compiles.`; otherwise the `ok: false — E error(s), W warning(s):`
 * header followed by one diagnostic line each.
 */
export function formatMcpValidate(payload: McpValidationResult): string {
  const all = payload.diagnostics ?? [];
  if (!all.length) return 'ok: true — no diagnostics. The model compiles.';
  const errors = payload.errorCount ?? 0;
  const warnings = payload.warningCount ?? 0;
  return `ok: false — ${errors} error(s), ${warnings} warning(s):\n${all.map(mcpDiagLine).join('\n')}`;
}

/**
 * Normalize a RAW desktop koine_validate result string (the MCP ValidateTool JSON the sidecar returns)
 * into the browser `ok:` contract. Fails CLOSED: non-JSON text (e.g. an `Error: …` string) or a JSON
 * value of an unexpected shape is returned unchanged, so it surfaces as-is rather than as a false
 * `ok: true`. Only the desktop host needs this; the browser host already emits the `ok:` string.
 */
export function normalizeMcpValidate(raw: string): string {
  let parsed: unknown;
  try {
    parsed = JSON.parse(raw);
  } catch {
    return raw; // not JSON → fail closed
  }
  if (
    parsed !== null &&
    typeof parsed === 'object' &&
    typeof (parsed as McpValidationResult).errorCount === 'number' &&
    Array.isArray((parsed as McpValidationResult).diagnostics)
  ) {
    return formatMcpValidate(parsed as McpValidationResult);
  }
  return raw; // unexpected shape → fail closed
}

/**
 * The bidirectional display-path ⇄ session-key index for one edit session (#472). Session keys
 * are OPAQUE (buffer uris in a multi-root workspace; relPaths in single-root/legacy sessions), so the
 * model addresses files by workspace-relative DISPLAY paths: a relPath held by exactly one key
 * displays as itself, and a relPath shared by several keys (the same path under two roots) is
 * disambiguated as `relPath@1`, `relPath@2`, … in `session.list()` order — deterministic (list order
 * is snapshot order then stage order) and reversible through `keyFor`. A suffix candidate that
 * collides with a REAL relPath (a file literally named `model.koi@1`) is skipped, so every display
 * names exactly one key. Cached per session state (issue #1135) — recomputed only when
 * `session.version()` moves (a `stage()`/`clear()` mutation), so newly-staged files are still
 * immediately addressable without paying a rebuild on every dispatch that didn't mutate the session.
 */
export interface DisplayIndex {
  /** display path → session key. */
  keyFor: Map<string, string>;
  /** session key → display path, in `session.list()` order. */
  displayFor: Map<string, string>;
  /** relPaths held by MORE than one key (a bare mention is ambiguous) → their disambiguated displays. */
  ambiguous: Map<string, string[]>;
}

// One cache entry per EditSession, keyed by its `version()` at the time the index was built. A
// session is minted fresh per turn and never survives a workspace switch (see editSession.ts), so
// the WeakMap keying isolates — and eventually GCs — a superseded turn's entry without a global cache.
const displayIndexCache = new WeakMap<EditSession, { version: number; index: DisplayIndex }>();

/** Build the {@link DisplayIndex} over the session's current keys, cached until the next mutation. */
export function buildDisplayIndex(session: EditSession): DisplayIndex {
  const cached = displayIndexCache.get(session);
  if (cached && cached.version === session.version()) {
    return cached.index;
  }
  const index = computeDisplayIndex(session);
  displayIndexCache.set(session, { version: session.version(), index });
  return index;
}

function computeDisplayIndex(session: EditSession): DisplayIndex {
  const keys = session.list();
  const rels = keys.map((k) => session.relPathOf(k));
  const counts = new Map<string, number>();
  for (const rel of rels) counts.set(rel, (counts.get(rel) ?? 0) + 1);
  const keyFor = new Map<string, string>();
  const displayFor = new Map<string, string>();
  const ambiguous = new Map<string, string[]>();
  keys.forEach((key, i) => {
    const rel = rels[i];
    let display = rel;
    if ((counts.get(rel) ?? 0) > 1) {
      // Colliding relPath: index-stable `@n` markers, skipping a name already assigned or one that is
      // itself a real relPath in this workspace.
      for (let n = 1; ; n++) {
        display = `${rel}@${n}`;
        if (!keyFor.has(display) && !counts.has(display)) break;
      }
      ambiguous.set(rel, [...(ambiguous.get(rel) ?? []), display]);
    } else {
      // A unique relPath displays as itself; the (pathological) case where an earlier suffix already
      // took the name falls back to the same marker scheme.
      for (let n = 1; keyFor.has(display); n++) display = `${rel}@${n}`;
    }
    keyFor.set(display, key);
    displayFor.set(key, display);
  });
  return { keyFor, displayFor, ambiguous };
}

/** One staged-workspace validation entry: the disambiguated display path plus the current
 *  (staged-or-initial) body. See {@link stagedWorkspaceFiles}. */
export interface StagedWorkspaceFile {
  display: string;
  text: string;
}

/**
 * Enumerate the session's files for the once-per-turn staged-workspace validation (issue #474),
 * labelled by the SAME disambiguated display paths the change-set review uses ({@link buildDisplayIndex}) —
 * the ONE derivation both hosts' envelopes consume (#472). Unique by construction: labelling two
 * roots' same-named files by their bare relPath would send duplicate uris/paths, which the compiler's
 * DiagnoseWorkspace rejects (its Uri-keyed ToDictionary throws), turning EVERY multi-root staged
 * validation into a "(validation failed)" diagnostic. Diagnostics also come back named with the same
 * labels the model and the change-set review use.
 */
export function stagedWorkspaceFiles(session: EditSession): StagedWorkspaceFile[] {
  const { displayFor } = buildDisplayIndex(session);
  return session.list().map((key) => ({
    display: displayFor.get(key) ?? session.relPathOf(key),
    text: session.read(key) ?? '',
  }));
}

// --- shared assistant primer -------------------------------------------------
// A concise Koine primer so the model emits valid `.koi`. Mirrors README's construct table. It lives
// here (a pure, DOM-free module) so the inline (ghost-text) completion client can prime the model
// without pulling in the panel's Preact/DOM dependencies.
export const KOINE_PRIMER = `You are an expert assistant embedded in Koine Studio, the IDE for **Koine** — a
domain-specific language for Domain-Driven Design. A Koine model compiles to idiomatic C#/TypeScript.

Koine essentials:
- A model is one or more \`context Name { ... }\` bounded contexts.
- \`value Name { field: Type  invariant <expr> "message" }\` — immutable value objects with invariants.
- \`enum Name { A, B, C }\` — closed sets.
- \`entity Name identified by NameId { field: Type ... }\` — entities with identity.
- \`aggregate Name root RootEntity { ...nested value/enum/entity... }\` — consistency boundaries.
- Inside an entity: \`command Verb(...) requires <guard>\`, \`create ...\`, \`emit Event(...)\`,
  and \`states EnumType { A -> B  B -> C }\` state machines.
- \`event Name { field: Type }\` and \`integration event Name { ... }\` (cross-context).
- \`spec Name on Type = <bool expr>\`, \`service Name { operation ...  usecase ... }\`, \`policy ...\`.
- \`repository\`, \`readmodel\`, \`query\` for the application/CQRS layer.
- \`contextmap { Upstream -> Downstream : conformist | shared-kernel { T } | anti-corruption-layer ... }\`.
- Primitive types: String, Int, Decimal, Bool, Instant. Collections: List<T>, Set<T>, Map<K,V>, Range.
- Defaults: \`status: OrderStatus = Draft\`. Computed: \`subtotal: Money = unitPrice * quantity\`.

When you write or revise a model, output the COMPLETE model in a single \`\`\`koine fenced code block so the
user can apply it in one click. Keep prose tight and DDD-focused.`;
