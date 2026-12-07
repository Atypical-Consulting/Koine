// @vitest-environment node
// The desktop shell's CSP (#2047, ADR 0025): wasm extensions need `'wasm-unsafe-eval'` to compile, and
// that narrow keyword is the only script-side relaxation. `'unsafe-eval'` (string eval) never ships.
import { readFileSync } from 'node:fs';
import { describe, expect, it } from 'vitest';

const conf = JSON.parse(readFileSync(new URL('../../../src-tauri/tauri.conf.json', import.meta.url), 'utf8')) as {
  app: { security: { csp: unknown } };
};

function directive(csp: string, name: string): string[] {
  const found = csp.split(';').map((d) => d.trim().split(/\s+/)).find(([n]) => n === name);
  return found ? found.slice(1) : [];
}

describe('Tauri CSP', () => {
  it('is a real policy, not null', () => {
    expect(typeof conf.app.security.csp).toBe('string');
  });

  it("lets script-src compile wasm with 'wasm-unsafe-eval' and never allows 'unsafe-eval' or inline script", () => {
    const csp = conf.app.security.csp as string;
    const scriptSrc = directive(csp, 'script-src');
    expect(scriptSrc).toContain("'wasm-unsafe-eval'");
    expect(scriptSrc).not.toContain("'unsafe-eval'");
    expect(scriptSrc).not.toContain("'unsafe-inline'");
    expect(csp).not.toContain("'unsafe-eval'");
  });

  it('keeps everything else default-deny: same-origin by default, no plugins, workers same-origin', () => {
    const csp = conf.app.security.csp as string;
    expect(directive(csp, 'default-src')).toEqual(["'self'"]);
    expect(directive(csp, 'object-src')).toEqual(["'none'"]);
    expect(directive(csp, 'worker-src')).toEqual(["'self'"]);
  });

  it('still lets the shell reach the Tauri IPC bridge', () => {
    const connectSrc = directive(conf.app.security.csp as string, 'connect-src');
    expect(connectSrc).toContain('ipc:');
    expect(connectSrc).toContain('http://ipc.localhost');
  });
});
