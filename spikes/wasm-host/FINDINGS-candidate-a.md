# Spike #1940, Task 2: candidate A, core-module wasm behind a default-deny import ABI

Throwaway. Measured 2026-12-07, macOS 27 on Apple silicon.

## What was built

* **Analyzer.** `candidate-a/guest` is a Rust port of the built-in `koine.unique-type-names` analyzer
  (`SemanticValidator.ValidateUniqueTypeNames`, KOI0908 reserved name and KOI0102 duplicate type or
  service). It is a `cdylib` for `wasm32-unknown-unknown` with **zero crates**.
* **ABI.** The module imports one function, `koine:host/log(ptr,len)`. It exports `memory`,
  `input(len)->ptr`, `analyze(len)->out_len` and `output()->ptr`. The model crosses as the same
  line-oriented view every candidate consumes (`C`/`T`/`S` lines). Candidate C's `SpikeHost export`
  writes it from the real compiler.
* **Host.** `candidate-a/web/host.mjs` is about 40 lines and has no dependencies. It runs unchanged in
  Node, a browser tab and the Tauri webview. It reads `WebAssembly.Module.imports()` and refuses any
  import that is not a function in the granted `koine:host` namespace, before instantiating anything.
* **Correctness.** Output is byte-identical to the real C# validator (via candidate C's parity check) on
  the pizzeria template and on a model that trips every branch: a reserved name, a duplicate, the
  aggregate exemption and a service collision.

## Default-deny: verified

| Check | Node 24 | Chrome 158 | Firefox 161 | Tauri / WKWebView |
|---|---|---|---|---|
| Loader refuses a module importing `env/fetch` | refused | refused | refused | refused |
| Engine refuses to instantiate it with only the ABI object | `TypeError` at instantiate | `TypeError` at instantiate | `TypeError` at instantiate | `TypeError` at instantiate |

Instantiation fails; nothing traps later. Core wasm already behaves this way in every engine: an
unsatisfied import is a link-time failure. The only way to get "trap later" is for a host to opt into
stubbing unknown imports, which this host does not do. The import list is static and inspectable
before instantiation, so the granted surface is auditable as data.

## Measurements (one analyzer, same artifact everywhere)

Artifact: **25,769 bytes** (`opt-level="z"`, LTO, stripped). The pizzeria view is 1,691 bytes and
x100 is 161,972 bytes, the same template replicated 100 times per context so that it yields 5,600+
diagnostics.

| Host | Cold start (compile + instantiate, first) | Mean of 20 re-loads | Pizzeria per call | x100 per call |
|---|---|---|---|---|
| Node 24 (V8) | 11.9 ms | 1.07 ms | 40.7 µs | 10.0 ms |
| Chrome 158 headless | 0.4 ms | 0.18 ms | 11.6 µs | 1.4 ms |
| Firefox 161 headless | 1 ms ¹ | 0.6 ms ¹ | 10 µs ¹ | 3.3 ms |
| Tauri, macOS WKWebView | 1 ms ¹ | 3.1 ms ¹ | 9 µs ¹ | 1.2 ms |

¹ Firefox and WebKit clamp `performance.now()` to 1 ms or coarser, so the small figures are
upper-bound estimates. Per-call figures include copying the view into linear memory and decoding the
diagnostics back. That copy is the realistic boundary cost.

## Extism JS SDK: not needed, and not recommended as a load-bearing dependency

* npm `@extism/extism` `latest` is still **`2.0.0-rc13`**. The package was last modified 2025-05-14, and
  `extism/js-sdk` was last pushed 2025-05-14. It is not archived and has 9 open issues. Its unpacked size
  is 2.1 MB, with no runtime dependencies.
* **What it would buy:** Extism's own guest ABI (the `extism:host/env` kernel: alloc, input, output,
  vars, config, HTTP) plus its multi-language PDKs.
* **What this spike shows:** the property that made Extism attractive, default-deny imports, is a
  property of the WebAssembly JS API itself. The ~40-line host above enforces it with less surface. It
  has no HTTP host function to misconfigure and no kernel module to audit.
* **If adopted anyway:** pin exactly (no caret on a release candidate) and vendor the ESM build into the
  repo so a compromised republish cannot land via `npm ci`. Budget for owning it: an RC with no commits
  for 18 months is effectively unmaintained, and for a security-relevant dependency that means Koine
  absorbs every fix itself.
* Per the dispatch constraint, no `package.json` or lockfile was touched. The prototype needs no npm
  package at all.

## Costs and open questions

* **Authoring ergonomics are the weak point.** A hand-rolled ABI means authors hand-manage pointers or
  Koine ships a small guest SDK per language. Rust was painless here. TypeScript authors would need a
  compile-to-wasm path such as AssemblyScript or Javy, which is a toolchain decision this spike did not
  make.
* No component-model typing, so the view format and the export names *are* the contract and need
  versioning (ADR 0020 already requires a versioned host contract).
* Runaway guests: a wasm `loop` on the main thread freezes the UI. Production must run extensions in a
  Worker and terminate it on a deadline. That is the browser equivalent of candidate C's CPU ceiling,
  and it was not built here.
