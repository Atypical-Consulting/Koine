// Candidate B: the same analyzer, authored in TypeScript, inside QuickJS-in-wasm (quickjs-emscripten).
// The dependency lives OUTSIDE the repo on purpose (no package.json change). Usage:
//   node bench-node.mjs <dir-with-node_modules/quickjs-emscripten> <model-dir>
import { readFile } from "node:fs/promises";
import { stripTypeScriptTypes } from "node:module";
import { createRequire } from "node:module";
import { join } from "node:path";
import { performance } from "node:perf_hooks";

const [qjsDir, modelDir] = process.argv.slice(2);
const require = createRequire(join(qjsDir, "package.json"));
const { newQuickJSWASMModule, RELEASE_SYNC, shouldInterruptAfterDeadline } = require("quickjs-emscripten");

const source = stripTypeScriptTypes(await readFile(new URL("./analyzer.ts", import.meta.url), "utf8"));
const r = { guestSourceBytes: source.length };

let t = performance.now();
const QuickJS = await newQuickJSWASMModule(RELEASE_SYNC);
r.vmModuleLoadMs = +(performance.now() - t).toFixed(2);

const logged = [];
function newExtension() {
  const vm = QuickJS.newContext();
  const koine = vm.newObject();
  const log = vm.newFunction("log", (h) => { logged.push(vm.getString(h)); });
  vm.setProp(koine, "log", log);
  vm.setProp(vm.global, "koine", koine);
  log.dispose(); koine.dispose();
  vm.unwrapResult(vm.evalCode(source)).dispose();
  const fn = vm.getProp(vm.global, "analyze");
  return {
    vm,
    analyze(view) {
      const arg = vm.newString(view);
      const res = vm.unwrapResult(vm.callFunction(fn, vm.undefined, arg));
      arg.dispose();
      const s = vm.getString(res);
      res.dispose();
      return s;
    },
    dispose() { fn.dispose(); vm.dispose(); },
  };
}

// 1. The guest sees no host APIs.
{
  const vm = QuickJS.newContext();
  const h = vm.unwrapResult(vm.evalCode(
    "({fetch: typeof fetch, document: typeof document, XMLHttpRequest: typeof XMLHttpRequest, require: typeof require, process: typeof process, WebAssembly: typeof WebAssembly})"));
  r.guestGlobals = vm.dump(h);
  h.dispose();
  vm.dispose();
}

// 2. Cold start: fresh context + evaluate the extension.
t = performance.now();
const ext = newExtension();
r.coldStartMs = +(performance.now() - t).toFixed(2);
t = performance.now();
for (let i = 0; i < 20; i++) newExtension().dispose();
r.coldStartMeanOf20Ms = +((performance.now() - t) / 20).toFixed(2);

// 3. Per call, parity against the C# validator's output.
for (const name of ["tricky", "pizzeria", "pizzeria-x100"]) {
  const view = await readFile(join(modelDir, `view-${name}.txt`), "utf8");
  const expected = await readFile(join(modelDir, `expected-${name}.txt`), "utf8");
  const first = ext.analyze(view);
  const n = name === "pizzeria-x100" ? 20 : 1000;
  t = performance.now();
  for (let i = 0; i < n; i++) ext.analyze(view);
  r[name] = { parity: first === expected ? "MATCH" : "MISMATCH", usPerCall: +(((performance.now() - t) * 1000) / n).toFixed(1) };
}
r.hostLogSample = logged[0];

// 4. A runaway guest is stopped in-thread by the interrupt handler; memory is capped per runtime.
{
  const rt = QuickJS.newRuntime();
  rt.setMemoryLimit(16 * 1024 * 1024);
  rt.setInterruptHandler(shouldInterruptAfterDeadline(Date.now() + 200));
  const vm = rt.newContext();
  t = performance.now();
  const res = vm.evalCode("for(;;){}");
  r.spinStopped = `${res.error ? vm.dump(res.error).message ?? "error" : "NOT stopped"} after ${(performance.now() - t).toFixed(0)} ms`;
  res.error?.dispose();
  const big = vm.evalCode("let a=[]; for(;;) a.push(new Array(1e5).fill(1))");
  r.memoryCapped = big.error ? String(vm.dump(big.error).message ?? vm.dump(big.error)) : "NOT capped";
  big.error?.dispose();
  vm.dispose(); rt.dispose();
}
ext.dispose();
console.log(JSON.stringify(r, null, 2));
