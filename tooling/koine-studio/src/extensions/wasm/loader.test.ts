// @vitest-environment node
import { readFileSync } from 'node:fs';
import { afterEach, describe, expect, it } from 'vitest';
import { ExtensionRefusedError } from './abi';
import { ExtensionTimeoutError, loadAnalyzer, type AnalyzerHandle } from './loader';
import { loopForeverGuest, moduleImporting } from './__fixtures__/modules';
import { nodeWorkerSpawner } from './__fixtures__/nodeWorker';

const fixture = (name: string) => new URL(`./__fixtures__/${name}`, import.meta.url);
const analyzerBytes = () => new Uint8Array(readFileSync(fixture('unique-type-names.wasm')));
// CRLF-normalised: a Windows checkout may convert the committed LF view fixtures.
const text = (name: string) => readFileSync(fixture(name), 'utf8').replace(/\r\n/g, '\n');

const handles: AnalyzerHandle[] = [];
const load = async (bytes: Uint8Array<ArrayBuffer>, deadlineMs = 5000, onLog?: (m: string) => void) => {
  const handle = await loadAnalyzer(bytes, { deadlineMs, onLog, spawn: nodeWorkerSpawner() });
  handles.push(handle);
  return handle;
};
afterEach(() => handles.splice(0).forEach((h) => h.dispose()));

describe('loadAnalyzer', () => {
  it('runs the unique-type-names fixture to the same diagnostics as the C# validator', async () => {
    const logs: string[] = [];
    const analyzer = await load(analyzerBytes(), 5000, (m) => logs.push(m));
    const output = await analyzer.analyze(text('view-tricky.txt'));
    expect(output).toBe(text('expected-tricky.txt'));
    expect(output.trimEnd().split('\n')).toHaveLength(3);
    expect(logs).toEqual(['unique-type-names: 3 diagnostic(s)']);
    expect(await analyzer.analyze(text('view-pizzeria.txt'))).toBe('');
  });

  it('terminates a guest that never returns at its deadline, and a fresh load still works', async () => {
    const deadlineMs = 300;
    const spinner = await load(loopForeverGuest(), deadlineMs);
    const started = Date.now();
    await expect(spinner.analyze('C\tA\n')).rejects.toBeInstanceOf(ExtensionTimeoutError);
    expect(Date.now() - started).toBeLessThan(deadlineMs + 500);
    await expect(spinner.analyze('C\tA\n')).rejects.toThrow(/terminated/);

    const fresh = await load(analyzerBytes());
    expect(await fresh.analyze(text('view-tricky.txt'))).toBe(text('expected-tricky.txt'));
  });

  it('settles an in-flight call at once when the analyzer is disposed', async () => {
    const spinner = await load(loopForeverGuest(), 10_000);
    const call = spinner.analyze('C\tA\n');
    setTimeout(() => spinner.dispose(), 50);
    const started = Date.now();
    await expect(call).rejects.toThrow(/terminated/);
    expect(Date.now() - started).toBeLessThan(2000);
  });

  it('refuses a module importing outside the ABI without ever spawning a Worker', async () => {
    const log = { spawned: 0 };
    const refused = loadAnalyzer(moduleImporting([{ module: 'env', name: 'fetch', kind: 'function' }]), {
      deadlineMs: 1000,
      spawn: nodeWorkerSpawner(log)
    });
    await expect(refused).rejects.toBeInstanceOf(ExtensionRefusedError);
    await expect(refused).rejects.toThrow(/env\/fetch/);
    expect(log.spawned).toBe(0);
  });

  it('rejects a module that does not export the ABI functions', async () => {
    await expect(load(moduleImporting([]))).rejects.toThrow(/does not export/);
  });
});
