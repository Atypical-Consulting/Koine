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
import { createLifecycleGuard } from '@/shared/lifecycleGuard';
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
  /** A guest's `koine:host/log` message. */
  log?(source: string, analyzerId: string, message: string): void;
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
      // Error-recovery nodes and still-unnamed declarations are not part of the model yet.
      if (child.isMissing || child.isError) continue;
      const at = `${child.span.line}\t${child.span.column}`;
      if (child.name == null) {
        // An unnamed declaration gets no record, but its named children still do.
      } else if (TYPE_DECLS.has(child.kind)) types.push(`T\t${child.name}\t${child.kind.slice(0, -'Decl'.length)}\t${at}`);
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
    const [code, l, c, ...rest] = line.replace(/\r$/, '').split('\t');
    if (!code || rest.length === 0 || !/^\d+$/.test(l) || !/^\d+$/.test(c)) return [];
    const at = { line: Math.max(Number(l) - 1, 0), character: Math.max(Number(c) - 1, 0) };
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
        const onLog = (message: string): void => sink.log?.(source, def.id, message);
        live.set(def.id, await loadAnalyzer(bytes, { deadlineMs: host.deadlineMs ?? DEFAULT_ANALYZER_DEADLINE_MS, spawn: host.spawn, onLog }));
      } catch (err) {
        sink.skip(source, def.id, reasonOf(err));
      }
    }
  }

  const life = createLifecycleGuard();
  return {
    async run(tree) {
      const view = modelView(tree);
      const diagnostics: LspDiagnostic[] = [];
      for (const [id, handle] of [...live]) {
        try {
          diagnostics.push(...toDiagnostics(await handle.analyze(view), source));
        } catch (err) {
          if (life.isDisposed()) return; // disposed mid-run: publish nothing for a removed extension
          // A timed-out or failed guest is dead; drop it rather than retry it on every compile.
          handle.dispose();
          live.delete(id);
          sink.skip(source, id, reasonOf(err));
        }
      }
      if (!life.isDisposed()) sink.publish(source, diagnostics);
    },
    dispose() {
      life.dispose();
      live.forEach((h) => h.dispose());
      live.clear();
    }
  };
}
