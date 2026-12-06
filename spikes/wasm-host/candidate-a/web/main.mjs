// Page entry (external, so a strict script-src 'self' CSP still runs it).
import { selfTest } from "./host.mjs";

let report;
try {
  report = await selfTest(
    async (n) => new Uint8Array(await (await fetch(n)).arrayBuffer()),
    async (n) => (await fetch(n)).text(),
  );
} catch (e) {
  report = { error: `${e.name}: ${e.message}` };
}
report.ua = navigator.userAgent;
report.origin = location.origin;
const text = JSON.stringify(report);
document.body.textContent = text;
if (window.__TAURI__) await window.__TAURI__.core.invoke("report", { text });
else fetch("/report", { method: "POST", body: text });
