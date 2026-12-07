// In-browser validation of the assistant's staged workspace against the already-resident Koine.Wasm
// runtime — the browser half of Platform.validateStagedWorkspace (the desktop half proxies to the
// `koine mcp --http` sidecar instead, src/host/tauri.ts). The pure formatters live in assistantTools.
import { formatValidate, stagedWorkspaceFiles, type WFileDiagnostics } from '@/ai/assistantTools';
import type { EditSession } from '@/ai/editSession';
import { loadWasmApi } from '@/host/browser/wasm';

/** The `[{uri,text}]` envelope for the WHOLE staged workspace (every key the session knows, reading
 *  through to staged-or-initial bodies). Each entry is labelled `file:///<display>` via the shared
 *  {@link stagedWorkspaceFiles} derivation (#472) — the disambiguated display path, never the opaque
 *  key. Bare relPaths would DUPLICATE when two roots hold the same path, and DiagnoseWorkspace throws
 *  on a duplicate uri (its Uri-keyed ToDictionary), failing the validation. */
function workspaceEnvelope(session: EditSession): string {
  return JSON.stringify(stagedWorkspaceFiles(session).map((f) => ({ uri: `file:///${f.display}`, text: f.text })));
}

/**
 * Validate the WHOLE staged workspace by running the resident WASM compiler's `DiagnoseWorkspace` over
 * the staged set, formatted as the `ok:` diagnostics string. Called ONCE at end of an agentic turn
 * (issue #474) rather than after every staged write, so a multi-file refactor pays a single
 * whole-model compile (O(N)) instead of one per write (≈O(M×N)).
 */
export async function validateStagedWorkspace(session: EditSession): Promise<string> {
  return formatValidate(
    JSON.parse(await (await loadWasmApi()).DiagnoseWorkspace(workspaceEnvelope(session))) as WFileDiagnostics[],
  );
}
