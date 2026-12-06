// Candidate B in a browser tab: QuickJS-in-wasm running the type-stripped TypeScript analyzer.
import { newQuickJSWASMModuleFromVariant } from "quickjs-emscripten-core";
import variant from "@jitl/quickjs-wasmfile-release-sync";

const r = {};
try {
  const text = async (n) => (await fetch(n)).text();
  const source = await text("analyzer.js");
  let t = performance.now();
  const QuickJS = await newQuickJSWASMModuleFromVariant(variant);
  r.vmModuleLoadMs = +(performance.now() - t).toFixed(2);

  const probe = QuickJS.newContext();
  const g = probe.unwrapResult(probe.evalCode("({fetch: typeof fetch, document: typeof document, XMLHttpRequest: typeof XMLHttpRequest})"));
  r.guestGlobals = probe.dump(g);
  g.dispose(); probe.dispose();

  const newExtension = () => {
    const vm = QuickJS.newContext();
    const koine = vm.newObject();
    const log = vm.newFunction("log", () => {});
    vm.setProp(koine, "log", log); vm.setProp(vm.global, "koine", koine);
    log.dispose(); koine.dispose();
    vm.unwrapResult(vm.evalCode(source)).dispose();
    return vm;
  };
  t = performance.now();
  const vm = newExtension();
  r.coldStartMs = +(performance.now() - t).toFixed(2);
  const fn = vm.getProp(vm.global, "analyze");
  const analyze = (view) => {
    const arg = vm.newString(view);
    const res = vm.unwrapResult(vm.callFunction(fn, vm.undefined, arg));
    arg.dispose();
    const s = vm.getString(res);
    res.dispose();
    return s;
  };
  for (const name of ["tricky", "pizzeria", "pizzeria-x100"]) {
    const view = await text(`view-${name}.txt`);
    const expected = await text(`expected-${name}.txt`);
    const first = analyze(view);
    const n = name === "pizzeria-x100" ? 20 : 500;
    t = performance.now();
    for (let i = 0; i < n; i++) analyze(view);
    r[name] = { parity: first === expected ? "MATCH" : "MISMATCH", usPerCall: +(((performance.now() - t) * 1000) / n).toFixed(1) };
  }
  fn.dispose(); vm.dispose();
} catch (e) {
  r.error = `${e.name}: ${e.message}`;
}
r.ua = navigator.userAgent;
const out = JSON.stringify(r);
document.body.textContent = out;
if (window.__TAURI__) await window.__TAURI__.core.invoke("report", { text: out });
else fetch("/report", { method: "POST", body: out });
