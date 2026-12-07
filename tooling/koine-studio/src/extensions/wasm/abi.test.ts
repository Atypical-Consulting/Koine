import { describe, expect, it } from 'vitest';
import { ABI_VERSION, checkImports, ExtensionRefusedError } from './abi';
import { moduleImporting } from './__fixtures__/modules';

const compile = (bytes: Uint8Array<ArrayBuffer>) => new WebAssembly.Module(bytes);

function refusal(bytes: Uint8Array<ArrayBuffer>): ExtensionRefusedError {
  try {
    checkImports(compile(bytes));
  } catch (e) {
    if (e instanceof ExtensionRefusedError) return e;
    throw e;
  }
  throw new Error('expected checkImports to refuse the module');
}

describe('koine:host ABI v1', () => {
  it('is version 1', () => {
    expect(ABI_VERSION).toBe(1);
  });

  it('refuses a module importing an ungranted function and names it', () => {
    const e = refusal(moduleImporting([{ module: 'env', name: 'fetch', kind: 'function' }]));
    expect(e.importName).toBe('env/fetch');
    expect(e.message).toContain('env/fetch');
  });

  it('accepts a module importing only koine:host/log', () => {
    expect(() => checkImports(compile(moduleImporting([{ module: 'koine:host', name: 'log', kind: 'function' }])))).not.toThrow();
  });

  it('accepts a module importing nothing', () => {
    expect(() => checkImports(compile(moduleImporting([])))).not.toThrow();
  });

  it('refuses an imported memory, even inside the koine:host namespace', () => {
    const e = refusal(moduleImporting([{ module: 'koine:host', name: 'memory', kind: 'memory' }]));
    expect(e.importName).toBe('koine:host/memory');
  });

  it('refuses a granted name in the wrong namespace', () => {
    expect(refusal(moduleImporting([{ module: 'env', name: 'log', kind: 'function' }])).importName).toBe('env/log');
  });

  it('names the first ungranted import when several are present', () => {
    const e = refusal(moduleImporting([
      { module: 'koine:host', name: 'log', kind: 'function' },
      { module: 'wasi_snapshot_preview1', name: 'fd_write', kind: 'function' }
    ]));
    expect(e.importName).toBe('wasi_snapshot_preview1/fd_write');
  });
});
