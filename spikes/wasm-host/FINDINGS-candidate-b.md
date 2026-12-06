# Spike #1940, Task 3: candidate B, a JS VM compiled to wasm (QuickJS via quickjs-emscripten)

Throwaway. Measured 2026-12-07, macOS 27 on Apple silicon.

## What was built

* **Analyzer.** `candidate-b/analyzer.ts` ports the same `koine.unique-type-names` analyzer, this time
  **authored in TypeScript**. Types are stripped with Node's built-in `module.stripTypeScriptTypes`, so
  no `tsc` or bundler is involved. The guest reaches exactly one host function, `koine.log`, which the
  host injects.
* **Runtime.** `quickjs-emscripten` 0.32.0, the `RELEASE_SYNC` variant, last published 2026-02-16. Per
  the dispatch constraint it was installed **outside the repo** (no `package.json` or lockfile change).
  The browser leg loads it with no bundler through an inline import map (`candidate-b/web`).
* **Correctness.** Output is byte-identical to the real C# validator on the tricky, pizzeria and x100
  views.

## Isolation: verified

* Inside the guest, `typeof fetch`, `document`, `XMLHttpRequest`, `require`, `process` and
  `WebAssembly` are all `"undefined"`. This holds in Node, Chrome, Firefox and Tauri/WKWebView.
* **Runaway guest:** `for(;;){}` was stopped *in-thread* by `setInterruptHandler(shouldInterruptAfterDeadline(+200 ms))`
  after 236 ms. Candidate A has no in-thread equivalent: it needs a Worker plus `terminate()`.
* **Memory:** `setMemoryLimit(16 MiB)` turned an unbounded allocation loop into a catchable
  `out of memory` inside the guest, and the host survived.
* The structural point from Figma holds. Guest objects are QuickJS heap values reached only through
  handles, so there is no shared prototype chain to confuse. The cost of that is visible below.

## Measurements (same views and machine as candidate A)

Artifact: the guest is **1,372 bytes** of JS after type stripping. The VM is **503,134 bytes** of
wasm (release-sync variant), plus about 2 MB of JS glue in `node_modules` across the core and FFI
packages. The VM is paid once per host, not per extension.

| Host | VM module load (once) | Extension cold start (new context + eval) | Pizzeria per call | x100 per call |
|---|---|---|---|---|
| Node 24 | 42 ms | 2.75 ms (mean of 20: 0.84 ms) | 105.7 µs | 15.5 ms |
| Chrome 158 headless | 12 ms | 2.3 ms | 89 µs | 9.5 ms |
| Firefox 161 headless | 206 ms | 1 ms ¹ | 414 µs | 66 ms |
| Tauri, macOS WKWebView | 36 ms | 3 ms ¹ | 72 µs | 7.7 ms |

¹ Coarse timer, as in candidate A.

So per call, B is roughly **3 to 20x slower than A** on the same analyzer: an interpreter with no JIT
against compiled wasm. The VM load adds 12 to 200 ms once per session. For a once-per-compile analyzer
on a realistic model this stays under a frame at pizzeria size. At x100 size it is a visible hitch
(8 to 66 ms) and needs a Worker.

## What owning the VM entails

* A ~0.5 MB wasm blob and a JS FFI layer whose correctness is load-bearing for the sandbox. This
  prototype hit one handle leak during development, which aborts the whole runtime. Manual handle
  disposal is the main day-to-day hazard.
* QuickJS is ES2023-ish, not V8: authors get no DOM and no Node APIs, and the interpreter is
  performance-limited. Hot analyzers will feel it.
* Upstream health: quickjs-emscripten is actively published, but it is effectively one maintainer.
  Vendoring the release-sync variant (one `.wasm` plus three ESM files) is practical if it becomes
  load-bearing.
* CSP: the VM is itself wasm, so B needs the same `'wasm-unsafe-eval'` as A. It does **not** need
  `'unsafe-eval'`: guest JS is interpreted inside the VM, never handed to the page's `eval`.
* The browser leg needs an import map or a bundle step. Studio's Vite build would bundle it naturally.
  The spike used an inline import map, which a strict `script-src` would have to hash.

## Verdict for the comparison

Best author ergonomics (TypeScript, the language of the Studio frontend). It reaches the same hosts as
A, and its runaway and memory containment is in-thread and better than A's. It pays a 3 to 20x per-call
penalty, 0.5 MB, and the ownership of an embedded interpreter.
