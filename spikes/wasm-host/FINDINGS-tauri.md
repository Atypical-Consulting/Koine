# Spike #1940, Task 1: core-module wasm in the Tauri webview and a plain browser tab

Throwaway. Measured 2026-12-06 on macOS 27 (Apple silicon), Tauri 2.13 / wry 0.58, Chrome 158,
Firefox 161.

## Probe

`tauri-probe/make-add-wasm.mjs` hand-assembles a 41-byte core module exporting `add(i32,i32)->i32`, so
no wasm toolchain is involved. `tauri-probe/dist/probe.js` does three things: it reads the
`Content-Type` the host serves, runs `WebAssembly.instantiateStreaming(fetch("./add.wasm"))`, and runs
`WebAssembly.instantiate(bytes)`. It then reports through a Tauri command (the webview) or a
`POST /report` (the browser tab). The Tauri app is built with the `custom-protocol` feature, so the page
is served from `tauri://localhost` exactly like a release Studio build and not from the Vite dev server.
The CSP variants are compile-time `TAURI_CONFIG` overrides of `app.security.csp`.

## Tauri webview (macOS WKWebView)

| CSP | Content-Type | instantiateStreaming | instantiate(bytes) |
|---|---|---|---|
| `null` (what Studio ships today) | `application/wasm` | **ok**, 1 ms | **ok** |
| `default-src 'self'; script-src 'self'` | `application/wasm` | **FAIL** `CompileError: Refused to create a WebAssembly object because 'unsafe-eval' or 'wasm-unsafe-eval' is not an allowed source of script` | **FAIL** (same) |
| `… script-src 'self' 'wasm-unsafe-eval'` | `application/wasm` | **ok**, 1 ms | **ok** |

Notes:

* Tauri's asset protocol already serves `.wasm` as `application/wasm`, so streaming compilation needs no
  MIME work.
* With a CSP set, Tauri rewrites `script-src` to add a `sha256-…` hash for its injected init script.
  It does **not** add `'wasm-unsafe-eval'`, so a hardened Studio CSP must list it explicitly.
* Windows (WebView2) and Linux (WebKitGTK) were **not run**: this spike had one macOS machine and no CI
  leg for a GUI webview. By engine family the expectation is that WebView2 behaves like the Chrome rows
  below and WebKitGTK like WKWebView above. Note that WebView2 serves from `http://tauri.localhost`, not
  `tauri://localhost`. That expectation is inference, not a measurement.

## Plain browser tab, no bundler (dependency-free `serve.mjs`, `browser-leg.sh`)

| Browser | CSP | instantiateStreaming | instantiate(bytes) |
|---|---|---|---|
| Chrome 158 headless | none | ok | ok |
| Chrome 158 headless | `script-src 'self'` | **FAIL** (CSP, needs `'unsafe-eval'`/`'wasm-unsafe-eval'`) | **FAIL** |
| Chrome 158 headless | `+ 'wasm-unsafe-eval'` | ok | ok |
| Firefox 161 headless | none | ok | ok |
| Firefox 161 headless | `script-src 'self'` | **FAIL** `blocked by CSP` | **FAIL** |
| Firefox 161 headless | `+ 'wasm-unsafe-eval'` | ok | ok |

The browser timings (2 to 400 ms) are dominated by headless start-up and are not comparable to each other.
Task 2 measures properly.

## Answer

* **Tauri leg: yes.** The identical artifact loads with streaming compilation from Studio's own asset
  protocol. Studio ships `"csp": null` today, so it works with no change. Under any real CSP the single
  required addition is `'wasm-unsafe-eval'` in `script-src`. That is the narrow, wasm-only keyword: it
  permits compiling wasm and does **not** re-enable `eval()`/`new Function`, which `'unsafe-eval'` would.
* **Browser leg: yes**, with the same artifact and the same one-keyword CSP requirement, in Chrome and
  Firefox. Safari was not run headless, but it shares WebKit with the WKWebView row.
* **Hardening cost:** the keyword lets any script that already runs in the page compile wasm. It grants
  no new *capability*: a wasm module reaches only the imports the host passes it. So it weakens a
  defence-in-depth layer, not the extension boundary. That boundary is the import object, as Task 2
  shows.
