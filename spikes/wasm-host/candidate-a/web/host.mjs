// Candidate A host: loads a core wasm extension behind a default-deny, namespaced import ABI.
// Plain ES module, no dependencies: the same file runs in Node, a browser tab and the Tauri webview.

/** The entire host surface an extension may import. Anything else refuses to load. */
const ABI = { "koine:host": new Set(["log"]) };

/** Refuses before instantiation if the module asks for anything outside ABI (or imports memory/tables/globals). */
export function checkImports(module) {
  for (const imp of WebAssembly.Module.imports(module)) {
    if (imp.kind !== "function" || !ABI[imp.module]?.has(imp.name)) {
      throw new Error(`extension refused: imports ${imp.kind} ${imp.module}/${imp.name}, which the host does not grant`);
    }
  }
}

/** source: a Response/Promise<Response> (streaming) or bytes. */
export async function loadExtension(source, { log = () => {} } = {}) {
  const module = source instanceof Uint8Array || source instanceof ArrayBuffer
    ? await WebAssembly.compile(source)
    : await WebAssembly.compileStreaming(source);
  checkImports(module);
  let memory;
  const text = (ptr, len) => new TextDecoder().decode(new Uint8Array(memory.buffer, ptr, len));
  const instance = await WebAssembly.instantiate(module, { "koine:host": { log: (p, l) => log(text(p, l)) } });
  memory = instance.exports.memory;
  const encoder = new TextEncoder();
  return {
    analyze(view) {
      const bytes = encoder.encode(view);
      const ptr = instance.exports.input(bytes.length);
      new Uint8Array(memory.buffer, ptr, bytes.length).set(bytes);
      const outLen = instance.exports.analyze(bytes.length);
      return text(instance.exports.output(), outLen);
    },
  };
}

/** A module that imports one ungranted function, hand-assembled: (import "env" "fetch" (func)). */
export const UNGRANTED_IMPORT_MODULE = new Uint8Array([
  0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00,
  0x01, 0x04, 0x01, 0x60, 0x00, 0x00,
  0x02, 0x0d, 0x01, 0x03, 0x65, 0x6e, 0x76, 0x05, 0x66, 0x65, 0x74, 0x63, 0x68, 0x00, 0x00,
]);

/** Runs the default-deny checks and the analyzer; returns a JSON-able report. `fetchBytes(name)` -> Uint8Array. */
export async function selfTest(fetchBytes, fetchText, now = () => performance.now()) {
  const r = {};
  // 1. Our loader refuses the ungranted import up front.
  try { await loadExtension(UNGRANTED_IMPORT_MODULE); r.loaderRefusesUngranted = "NO (loaded!)"; }
  catch (e) { r.loaderRefusesUngranted = "yes: " + e.message; }
  // 2. And the engine itself refuses to instantiate it with only the ABI object: a LinkError, not a later trap.
  try { await WebAssembly.instantiate(UNGRANTED_IMPORT_MODULE, { "koine:host": { log() {} } }); r.engineRefusesUngranted = "NO"; }
  catch (e) { r.engineRefusesUngranted = `yes: ${e.name}: ${e.message}`; }

  const wasm = await fetchBytes("analyzer.wasm");
  r.artifactBytes = wasm.byteLength;
  let t = now();
  let logged = [];
  const ext = await loadExtension(wasm, { log: (m) => logged.push(m) });
  r.coldStartMs = +(now() - t).toFixed(2);
  t = now();
  for (let i = 0; i < 20; i++) await loadExtension(wasm);
  r.coldStartMeanOf20Ms = +((now() - t) / 20).toFixed(2);

  for (const name of ["tricky", "pizzeria", "pizzeria-x100"]) {
    const view = await fetchText(`view-${name}.txt`);
    const expected = await fetchText(`expected-${name}.txt`);
    const first = ext.analyze(view);
    const n = name === "pizzeria-x100" ? 50 : 1000;
    t = now();
    for (let i = 0; i < n; i++) ext.analyze(view);
    r[name] = { parity: first === expected ? "MATCH" : "MISMATCH", usPerCall: +(((now() - t) * 1000) / n).toFixed(1), viewBytes: view.length };
  }
  r.hostLogSample = logged[0];
  return r;
}
