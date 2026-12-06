// Runs the same checks in the Tauri webview and in a plain browser tab, then reports.
const result = { origin: location.origin, ua: navigator.userAgent };
async function attempt(name, fn) {
  try { result[name] = await fn(); } catch (e) { result[name] = "FAIL " + (e && e.name) + ": " + (e && e.message); }
}
await attempt("contentType", async () => (await fetch("./add.wasm")).headers.get("content-type"));
await attempt("instantiateStreaming", async () => {
  const t0 = performance.now();
  const { instance } = await WebAssembly.instantiateStreaming(fetch("./add.wasm"), {});
  return "ok add(2,3)=" + instance.exports.add(2, 3) + " in " + (performance.now() - t0).toFixed(2) + "ms";
});
await attempt("instantiateFromBytes", async () => {
  const buf = await (await fetch("./add.wasm")).arrayBuffer();
  const { instance } = await WebAssembly.instantiate(buf, {});
  return "ok add(40,2)=" + instance.exports.add(40, 2);
});
const text = JSON.stringify(result);
document.getElementById("out").textContent = text;
if (window.__TAURI__) await window.__TAURI__.core.invoke("report", { text });
else fetch("/report", { method: "POST", body: text }).catch(() => {});
