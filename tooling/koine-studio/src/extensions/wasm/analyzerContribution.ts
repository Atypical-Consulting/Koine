// The `analyzers` contribution kind (#2047, ADR 0025): an extension's core wasm analyzers, loaded
// behind the koine:host ABI and run over the open model. Results come back as ordinary LSP-shaped
// diagnostics whose `source` is the extension id, so they render like the built-in ones.
//
// Capabilities are enforced at the import ABI. ABI v1 grants `koine:host/log` and nothing else, so no
// capability unlocks a host function: a granted `net:fetch` still reaches no network from a guest.
// And default-deny holds one level up as well: an extension whose declared capabilities are not all
// granted loads none of its analyzers.

import type { WorkerLike } from '@/host/browser/workerClient';
import type { LspDiagnostic, SyntaxTreeNode } from '@/lsp/protocol';
import { ungrantedCapabilities, type CapabilityDeclaration, type CapabilityGrant } from '../capabilities';
import { ABI_VERSION } from './abi';
import { loadAnalyzer, type AnalyzerHandle } from './loader';

/** One `contributes.analyzers` entry of koine-extension.json (validated in C#: KOI5003/5010/5011). */
export interface AnalyzerDef {
  id: string;
  path: string;
  abi: number;
}

/** The part of a manifest this kind reads. */
export interface AnalyzerExtensionManifest {
  id: string;
  capabilities?: readonly CapabilityDeclaration[];
  contributes: { analyzers?: readonly AnalyzerDef[] };
}

export interface AnalyzerDiagnosticsSink {
  /** The extension's diagnostics for the model just analyzed (replaces its previous set). */
  publish(source: string, diagnostics: LspDiagnostic[]): void;
  /** An analyzer that will not run, and why (wrong ABI, refused import, ungranted capability, timeout). */
  skip(source: string, analyzerId: string, reason: string): void;
}

export interface AnalyzerHost {
  /** Reads a module named by an analyzer's `path`, relative to the extension folder. */
  readModule(path: string): Promise<Uint8Array<ArrayBuffer>>;
  /** The user's grants to THIS extension. */
  grants: readonly CapabilityGrant[];
  deadlineMs?: number;
  spawn?: () => WorkerLike;
}

export interface AnalyzerRegistration {
  /** Runs every live analyzer over the model and publishes the extension's diagnostics once. */
  run(tree: SyntaxTreeNode): Promise<void>;
  dispose(): void;
}

/** A once-per-compile analyzer gets this long per call before its Worker is terminated. */
export const DEFAULT_ANALYZER_DEADLINE_MS = 2000;

const TYPE_DECLS = new Set([
  'ValueObjectDecl', 'EntityDecl', 'AggregateDecl', 'EnumDecl', 'EventDecl', 'IntegrationEventDecl', 'ReadModelDecl', 'QueryDecl'
]);

/**
 * The ABI's model view (see abi.ts) from a `koine/syntaxTree` result: per context, every type
 * declaration in source order (aggregate-nested ones included), then its services. Node kinds are
 * the compiler's AST type names, so `Kind` is that name without `Decl`, as the C# side writes it.
 */
export function modelView(tree: SyntaxTreeNode): string {
  const lines: string[] = [];
  const visit = (node: SyntaxTreeNode, types: string[], services: string[]): void => {
    for (const child of node.children) {
      const at = `${child.span.line}\t${child.span.column}`;
      if (TYPE_DECLS.has(child.kind)) types.push(`T\t${child.name}\t${child.kind.slice(0, -'Decl'.length)}\t${at}`);
      else if (child.kind === 'ServiceDecl') services.push(`S\t${child.name}\t${at}`);
      visit(child, types, services);
    }
  };
  const contexts = (node: SyntaxTreeNode): void => {
    for (const child of node.children) {
      if (child.kind !== 'ContextNode') {
        contexts(child);
        continue;
      }
      const types: string[] = [];
      const services: string[] = [];
      visit(child, types, services);
      lines.push(`C\t${child.name}`, ...types, ...services);
    }
  };
  contexts(tree);
  return lines.map((l) => l + '\n').join('');
}

/** `code\tline\tcol\tmessage` lines (1-based) to LSP diagnostics (0-based), tagged with `source`. */
function toDiagnostics(output: string, source: string): LspDiagnostic[] {
  return output.split('\n').flatMap((line) => {
    const [code, l, c, ...rest] = line.split('\t');
    const ln = Number(l) - 1;
    const col = Number(c) - 1;
    if (!code || rest.length === 0 || !Number.isInteger(ln) || !Number.isInteger(col)) return [];
    const at = { line: Math.max(ln, 0), character: Math.max(col, 0) };
    // ABI v1 carries no severity; an extension's findings surface as warnings.
    return [{ range: { start: at, end: at }, severity: 2 as const, code, message: rest.join('\t'), source }];
  });
}

const reasonOf = (err: unknown): string => (err instanceof Error ? err.message : String(err));

export async function registerAnalyzerContributions(
  manifest: AnalyzerExtensionManifest,
  sink: AnalyzerDiagnosticsSink,
  host: AnalyzerHost
): Promise<AnalyzerRegistration> {
  const source = manifest.id;
  const defs = manifest.contributes.analyzers ?? [];
  const live = new Map<string, AnalyzerHandle>();

  const ungranted = ungrantedCapabilities(manifest, host.grants);
  if (ungranted.length > 0) {
    const reason = `extension capabilities not granted: ${ungranted.map((c) => c.kind).join(', ')}`;
    defs.forEach((d) => sink.skip(source, d.id, reason));
  } else {
    for (const def of defs) {
      if (def.abi !== ABI_VERSION) {
        sink.skip(source, def.id, `targets koine:host ABI v${def.abi}; this Studio implements ABI v${ABI_VERSION}`);
        continue;
      }
      try {
        const bytes = await host.readModule(def.path);
        live.set(def.id, await loadAnalyzer(bytes, { deadlineMs: host.deadlineMs ?? DEFAULT_ANALYZER_DEADLINE_MS, spawn: host.spawn }));
      } catch (err) {
        sink.skip(source, def.id, reasonOf(err));
      }
    }
  }

  return {
    async run(tree) {
      const view = modelView(tree);
      const diagnostics: LspDiagnostic[] = [];
      for (const [id, handle] of [...live]) {
        try {
          diagnostics.push(...toDiagnostics(await handle.analyze(view), source));
        } catch (err) {
          // A timed-out or failed guest is dead; drop it rather than retry it on every compile.
          handle.dispose();
          live.delete(id);
          sink.skip(source, id, reasonOf(err));
        }
      }
      sink.publish(source, diagnostics);
    },
    dispose() {
      live.forEach((h) => h.dispose());
      live.clear();
    }
  };
}
