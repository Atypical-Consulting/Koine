// @vitest-environment node
import { readFileSync } from 'node:fs';
import { afterEach, describe, expect, it } from 'vitest';
import type { LspDiagnostic, SyntaxTreeNode } from '@/lsp/protocol';
import { ABI_VERSION } from './abi';
import {
  modelView,
  registerAnalyzerContributions,
  type AnalyzerExtensionManifest,
  type AnalyzerRegistration
} from './analyzerContribution';
import { loopForeverGuest, moduleImporting } from './__fixtures__/modules';
import { nodeWorkerSpawner } from './__fixtures__/nodeWorker';

const fixture = (name: string) => new URL(`./__fixtures__/${name}`, import.meta.url);
const text = (name: string) => readFileSync(fixture(name), 'utf8').replace(/\r\n/g, '\n');
// The real SyntaxTreeProvider output (koine/syntaxTree) for the spike's every-branch model.
const trickyTree = JSON.parse(text('syntax-tree-tricky.json')) as SyntaxTreeNode;

const modules: Record<string, Uint8Array<ArrayBuffer>> = {
  'unique-type-names.wasm': new Uint8Array(readFileSync(fixture('unique-type-names.wasm'))),
  'spin.wasm': loopForeverGuest(),
  'fetch.wasm': moduleImporting([{ module: 'env', name: 'fetch', kind: 'function' }])
};

function recordingSink() {
  const published: { source: string; diagnostics: LspDiagnostic[] }[] = [];
  const skipped: { source: string; analyzerId: string; reason: string }[] = [];
  return {
    published,
    skipped,
    logs: [] as string[],
    publish: (source: string, diagnostics: LspDiagnostic[]) => published.push({ source, diagnostics }),
    log(source: string, analyzerId: string, message: string) {
      this.logs.push(`${source}/${analyzerId}: ${message}`);
    },
    skip: (source: string, analyzerId: string, reason: string) => skipped.push({ source, analyzerId, reason })
  };
}

const registrations: AnalyzerRegistration[] = [];
async function register(manifest: AnalyzerExtensionManifest, sink: ReturnType<typeof recordingSink>, deadlineMs = 5000) {
  const r = await registerAnalyzerContributions(manifest, sink, {
    readModule: (path) => Promise.resolve(modules[path]),
    grants: [],
    deadlineMs,
    spawn: nodeWorkerSpawner()
  });
  registrations.push(r);
  return r;
}
afterEach(() => registrations.splice(0).forEach((r) => r.dispose()));

const manifest = (analyzers: AnalyzerExtensionManifest['contributes']['analyzers'], extra: Partial<AnalyzerExtensionManifest> = {}): AnalyzerExtensionManifest =>
  ({ id: 'acme-rules', contributes: { analyzers }, ...extra });

/** Exactly one analyzer skipped, by id, with a reason mentioning `fragment`. */
function expectOneSkip(sink: ReturnType<typeof recordingSink>, analyzerId: string, fragment: string): void {
  expect(sink.skipped.map(({ source, analyzerId: id }) => [source, id])).toEqual([['acme-rules', analyzerId]]);
  expect(sink.skipped[0].reason).toContain(fragment);
}

describe('modelView', () => {
  it('produces the view the C# side pins (WasmAnalyzerFixtureTests) from the compiler syntax tree', () => {
    expect(modelView(trickyTree)).toBe(text('view-tricky.txt'));
  });

  it('leaves out error-recovery nodes and unnamed declarations, but keeps their named children', () => {
    const span = { file: null, line: 1, column: 1, endLine: 1, endColumn: 1, offset: 0, length: 0 };
    const node = (kind: string, name: string | null, children: SyntaxTreeNode[] = [], flags = {}): SyntaxTreeNode =>
      ({ kind, name, span, isMissing: false, isError: false, leaf: null, children, ...flags });
    const tree = node('KoineModel', null, [node('ContextNode', 'A', [
      node('ValueObjectDecl', null),
      node('ValueObjectDecl', 'Broken', [], { isError: true }),
      node('AggregateDecl', null, [node('EntityDecl', 'Order')])
    ])]);
    expect(modelView(tree)).toBe('C\tA\nT\tOrder\tEntity\t1\t1\n');
  });
});

describe('registerAnalyzerContributions', () => {
  it('surfaces an abi-1 analyzer as diagnostics tagged with the extension id', async () => {
    const sink = recordingSink();
    const r = await register(manifest([{ id: 'unique-names', path: 'unique-type-names.wasm', abi: ABI_VERSION }]), sink);
    await r.run(trickyTree);

    expect(sink.skipped).toEqual([]);
    expect(sink.logs).toEqual(['acme-rules/unique-names: unique-type-names: 3 diagnostic(s)']);
    expect(sink.published).toHaveLength(1);
    const { source, diagnostics } = sink.published[0];
    expect(source).toBe('acme-rules');
    expect(diagnostics.every((d) => d.source === 'acme-rules')).toBe(true);
    expect(diagnostics.map((d) => [d.code, d.range.start.line + 1, d.range.start.character + 1, d.message])).toEqual(
      text('expected-tricky.txt').trimEnd().split('\n').map((l) => {
        const [code, line, col, message] = l.split('\t');
        return [code, Number(line), Number(col), message];
      })
    );
  });

  it('skips an analyzer built for another ABI with a reported reason, and still loads the rest', async () => {
    const sink = recordingSink();
    const r = await register(manifest([
      { id: 'future', path: 'unique-type-names.wasm', abi: 2 },
      { id: 'unique-names', path: 'unique-type-names.wasm', abi: 1 }
    ]), sink);
    expectOneSkip(sink, 'future', 'ABI v2');
    await r.run(trickyTree);
    expect(sink.published[0].diagnostics).toHaveLength(3);
  });

  it('skips a module that imports outside koine:host, naming the import', async () => {
    const sink = recordingSink();
    await register(manifest([{ id: 'exfil', path: 'fetch.wasm', abi: 1 }]), sink);
    expectOneSkip(sink, 'exfil', 'env/fetch');
  });

  it('loads nothing from an extension whose declared capabilities are not granted (default-deny)', async () => {
    const sink = recordingSink();
    const r = await register(manifest([{ id: 'unique-names', path: 'unique-type-names.wasm', abi: 1 }], {
      capabilities: [{ kind: 'net:fetch', hosts: ['acme.example'] }]
    }), sink);
    expectOneSkip(sink, 'unique-names', 'net:fetch');
    await r.run(trickyTree);
    expect(sink.published).toEqual([{ source: 'acme-rules', diagnostics: [] }]);
  });

  it('drops an analyzer that blows its deadline and reports why', async () => {
    const sink = recordingSink();
    const r = await register(manifest([{ id: 'spin', path: 'spin.wasm', abi: 1 }]), sink, 300);
    await r.run(trickyTree);
    expectOneSkip(sink, 'spin', '300 ms');
    expect(sink.published).toEqual([{ source: 'acme-rules', diagnostics: [] }]);
  });
});
