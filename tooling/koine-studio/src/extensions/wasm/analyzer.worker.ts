// Runs ONE analyzer guest (a core wasm module) off the main thread (#2047, ADR 0025). Core wasm has no
// in-thread interrupt, so this Worker is the containment for time and memory: the loader terminates it
// at a deadline, and a runaway or out-of-memory guest dies alone instead of freezing Studio.
//
// The loader has already refused any module importing outside the koine:host ABI (abi.ts) before this
// Worker exists. The import object below is the whole grant; it never stubs an unknown import, so an
// ungranted import would also fail here, at link time, rather than trap later.
//
// Deliberately import-free: the same file runs as a browser module Worker and, under Vitest, as a Node
// worker_thread (type-stripped), so it may use only syntax both accept.
//
// Protocol: in `{ type: 'init', module }` then `{ type: 'analyze', view }`; out `{ type: 'ready' }`,
// `{ type: 'result', output }`, `{ type: 'log', message }` and `{ type: 'error', message }`.

interface GuestExports {
  memory: WebAssembly.Memory;
  input(len: number): number;
  analyze(len: number): number;
  output(): number;
}

type Inbound = { type: 'init'; module: WebAssembly.Module } | { type: 'analyze'; view: string };

let guest: GuestExports | undefined;
const decoder = new TextDecoder();
const encoder = new TextEncoder();
const read = (ptr: number, len: number): string => (guest ? decoder.decode(new Uint8Array(guest.memory.buffer, ptr, len)) : '');
const post = (msg: unknown): void => (self as unknown as { postMessage(m: unknown): void }).postMessage(msg);

async function init(module: WebAssembly.Module): Promise<void> {
  // A log from the module's start function runs before its memory is reachable; it is dropped.
  const log = (ptr: number, len: number): void => {
    if (guest) post({ type: 'log', message: read(ptr, len) });
  };
  const host = { 'koine:host': { log } };
  const exports = (await WebAssembly.instantiate(module, host)).exports;
  for (const name of ['input', 'analyze', 'output']) {
    if (typeof exports[name] !== 'function') throw new Error(`guest does not export the ABI function '${name}'`);
  }
  if (!(exports.memory instanceof WebAssembly.Memory)) throw new Error("guest does not export its 'memory'");
  guest = exports as unknown as GuestExports;
}

function analyze(view: string): string {
  if (!guest) throw new Error('guest not initialised');
  const bytes = encoder.encode(view);
  const ptr = guest.input(bytes.length);
  new Uint8Array(guest.memory.buffer, ptr, bytes.length).set(bytes);
  const outLen = guest.analyze(bytes.length);
  return read(guest.output(), outLen);
}

self.onmessage = async (e: MessageEvent<Inbound>) => {
  const msg = e.data;
  try {
    if (msg.type === 'init') {
      await init(msg.module);
      post({ type: 'ready' });
    } else {
      post({ type: 'result', output: analyze(msg.view) });
    }
  } catch (err) {
    post({ type: 'error', message: err instanceof Error ? err.message : String(err) });
  }
};
