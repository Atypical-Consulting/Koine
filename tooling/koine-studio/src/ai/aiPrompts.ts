// The Assistant's pure prompt builders (#990): the explain prompt and the context types the panel
// consumes. Stateless — no DOM, no store, no host services. (The raw-LLM system/repair prompts went with
// the raw chat path in #2229: the agent reads the workspace itself.)

/**
 * The compiled domain structure (contexts/aggregates/relations + glossary coverage), so reviews and
 * answers see the real shape of the model, not just the current file. Built best-effort from the LSP.
 */
export interface DomainIndex {
  contexts: string[]; // bounded-context names
  aggregates: { name: string; root: string }[]; // aggregate → its root entity
  relations: { upstream: string; downstream: string; kind: string }[];
  glossaryCoverage: { documented: number; total: number };
}

/** A snapshot of what's on screen, read when a quick action or Explain builds its prompt. */
export interface AssistantContext {
  fileName: string;
  source: string;
  diagnostics: { line: number; col: number; severity: 'error' | 'warning'; message: string }[];
}

/**
 * Build the "Explain this construct" prompt: an EXPLANATORY (never generative) ask aimed at a domain
 * expert who doesn't code. Explains the selected construct when `selectionText` is non-blank, else the
 * whole `fileSource` — the wording adapts so a selection vs whole-model scope reads naturally.
 */
export function buildExplainPrompt(selectionText: string | null, fileSource: string): string {
  const sel = selectionText?.trim() ? selectionText : null;
  const code = sel ?? fileSource;
  const scope = sel
    ? 'Explain this selected Koine construct'
    : 'Explain this Koine model';
  return [
    `${scope} in PLAIN LANGUAGE, for a domain expert who doesn't code. Describe what it`,
    'represents in the domain, the business rules/invariants it enforces, and how the pieces relate —',
    'in terms a non-programmer understands.',
    '',
    'This is explanation only: do NOT output code, and do NOT propose or write a revised model. No',
    'code blocks, no Koine syntax in your answer — prose only.',
    '',
    '```koine',
    code,
    '```',
  ].join('\n');
}
