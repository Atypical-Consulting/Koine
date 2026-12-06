---
id: 0025
title: Executable Studio extensions run as core-module wasm behind a Koine-owned default-deny import ABI
status: proposed
date: 2026-12-07
deciders: [phmatray]
tags: [studio, extensions, security, plugins, wasm]
links:
  - { type: relates-to, target: 0020 }
  - { type: relates-to, target: 0011 }
  - { type: relates-to, target: 0012 }
---

# Executable Studio extensions run as core-module wasm behind a Koine-owned default-deny import ABI

## Context and Problem Statement

[ADR 0020](0020-declarative-first-extension-model.md) shipped a declarative extension tier and deferred
executable extensions (analyzers with real logic, custom panels, diagram renderers) to the spike in
#1940. That ADR had already ruled out the WebAssembly Component Model on both legs: there is no .NET
component host and no browser engine support. Three candidates survived:

* **A: core-module wasm behind a default-deny import ABI** (the Extism shape);
* **B: a JS VM compiled to wasm** (the Figma shape);
* **C: out-of-process .NET on the ADR 0012 confinement harness.**

Their deciding risks could not be settled from documentation. Would wasm load in the Tauri webview
under its custom-protocol CSP? Is a default-deny ABI workable for a real analyzer? Is the Extism JS
SDK, an npm `2.0.0-rc13` with no commits since 2025-05-14, a safe dependency? What does each candidate
cost per call?

The spike answered with throwaway prototypes and measurements. The prototypes and their per-task
`FINDINGS-*.md` files are deliberately absent from `main`. They live in PR #2032's commits:
[`3994ccc4` `spikes/wasm-host/`](https://github.com/Atypical-Consulting/Koine/tree/3994ccc4/spikes/wasm-host)
holds all of them, also reachable as `refs/pull/2032/head~1`. The individual tasks are in
`cd413bb5` (Tauri probe), `9ccd837d` (A), `5426a99e` (B) and `3994ccc4` (C). All three candidates ran
the **same** built-in analyzer, `koine.unique-type-names` (KOI0908 and KOI0102), over the **same**
serialized model view of the six-context `pizzeria` template, plus a 100x replica of it. The C# port
was proven against the real internal validator, and every port's output was byte-identical to it.

### Measurements (macOS 27 on Apple silicon, 2026-12-07)

| | A: core wasm | B: QuickJS-in-wasm | C: out-of-process .NET |
|---|---|---|---|
| Hosts reached | Tauri/WKWebView, Chrome 158, Firefox 161, Node 24: **one artifact** | Same four (needs an import map or bundle step) | Desktop and CLI only; **no browser** |
| Cold start | 0.2 to 1 ms first load in browsers (WKWebView: 3.1 ms mean of 20 re-loads), 1.1 ms Node | VM load 12 to 206 ms once, then 1 to 3 ms per extension | **154 ms** (spawn + first call) |
| Per call, pizzeria | **9 to 12 µs** browser, 41 µs Node | 72 to 414 µs | 294 µs (in-process baseline 23 µs) |
| Per call, x100 | 1.2 to 3.3 ms browser, 10 ms Node | 7.7 to 66 ms | 5.6 ms |
| Artifact | **25.7 KB** guest, zero dependencies | 1.4 KB guest + **503 KB** VM wasm + ~2 MB JS glue | .NET assembly; the runtime ships with the CLI sidecar |
| Confinement | Import object only (default-deny, link-time); time and memory need a Worker | No host globals; in-thread interrupt (`for(;;)` stopped at 236 ms); per-runtime memory cap | OS level: heap cap, `RLIMIT_CPU` (runaway killed, exit 152), `sandbox-exec` no network and no writes |
| Author language | Anything targeting wasm (Rust was trivial); TS needs a toolchain | **TypeScript**, Studio's own language | .NET only |
| Maintenance | ~40-line first-party host; the ABI is ours to version | Own an embedded interpreter and its handle-based FFI | Plugin protocol on top of the harness; no browser story |

Firefox and WebKit clamp `performance.now()` to 1 ms or coarser, so their sub-millisecond figures are
upper-bound estimates. Each per-call figure includes copying the view into the guest and decoding the
diagnostics back.

### Exit criteria, answered

1. **Tauri leg: yes.** A 41-byte core module loads with `WebAssembly.instantiateStreaming` from
   `tauri://localhost`. Tauri's asset protocol serves `.wasm` as `application/wasm`. Studio ships
   `"csp": null`, so it works today. Under a real CSP (`script-src 'self'`) WebKit refuses with
   `CompileError … 'unsafe-eval' or 'wasm-unsafe-eval' is not an allowed source`, and adding the
   narrow `'wasm-unsafe-eval'` alone fixes it. Tauri hashes its own init script into `script-src` but
   does not add that keyword. Measured on macOS only. Windows (WebView2, Chromium, served from
   `http://tauri.localhost`) and Linux (WebKitGTK) are expected by engine family to match the Chrome
   and WKWebView rows, but they were **not run**.
2. **Browser leg: yes.** The identical artifact loads with no bundler in Chrome and Firefox, under the
   same one-keyword CSP requirement.
3. **ABI: workable.** The analyzer port needs one import, `koine:host/log`, and four exports. An
   unsatisfied import is a `TypeError`/`LinkError` **at instantiation** in V8, SpiderMonkey and
   JavaScriptCore, never a later trap. A host that inspects `WebAssembly.Module.imports()` refuses
   ungranted modules before running anything. The boundary cost (copying the view into linear memory
   and decoding diagnostics back) is about 10 µs at realistic size.
4. **Comparison:** see the table. B buys TypeScript authoring and in-thread runaway control at a per-call cost
   of about 7x in Chrome and WKWebView, from 1.5x (Node, x100) up to 41x (Firefox, pizzeria), plus
   the ownership of a VM. C buys the strongest OS confinement but cannot serve
   the browser host at all.

**Extism JS SDK:** not needed. The property that made it attractive, default-deny imports, belongs to
the WebAssembly JS API itself, and a ~40-line first-party host enforces it with less surface: no HTTP
host function and no kernel module. Pinning a stale RC as a security-relevant dependency would make
Koine its de-facto maintainer. If it were ever adopted, it would need an exact pin (no caret on a
release candidate) and a vendored copy of its ESM build, so that a republished package could not
arrive through `npm ci`. Candidate B carries a similar exposure: quickjs-emscripten 0.32.0 is
actively published but has effectively one maintainer.

## Considered Options

1. **A: core-module wasm behind a Koine-owned default-deny import ABI**, with no Extism dependency.
2. **A via the Extism JS SDK.**
3. **B: QuickJS (or another JS VM) compiled to wasm.**
4. **C: out-of-process .NET plugins on the ADR 0012 harness.**
5. **Neither yet**: keep the declarative tier only and revisit later.

## Decision Outcome

Chosen option: "A: core-module wasm behind a Koine-owned default-deny import ABI", because it is the
only candidate that runs **one artifact on every Studio host**. It was also the fastest candidate in every
browser host and the smallest artifact. (C was faster than A's Node run on the 100x model: 5.6 ms
against 10 ms.) Its capability boundary is a static, inspectable import list rather than code Koine has
to trust.

We will:

* define a versioned `koine:host` ABI (v1: one import, `log`). Every further host function is an
  explicit, audited, versioned addition, and the host never auto-stubs an unknown import;
* load extensions with a small first-party, dependency-free loader that refuses any module importing
  outside the ABI **before** instantiation;
* run guests in a dedicated Worker the host terminates at a deadline. Core wasm has no in-thread
  interrupt, and the main thread must never be the containment for time or memory;
* when Studio adopts a real CSP, add `'wasm-unsafe-eval'` to `script-src` and never `'unsafe-eval'`;
* not take the Extism JS SDK as a dependency;
* implement the frontend half in #2047, starting with the analyzer kind the #1939 manifest reserves.

ADR 0020's declarative-first decision stands unchanged, and so do ADR 0011/0012. This ADR fills in
ADR 0020's deferred executable tier. In-process .NET analyzers loaded by `AnalyzerLoader` (#69)
remain **trusted code**, as ADR 0020 records.

**It does partially reverse one piece of ADR 0020's reasoning.** ADR 0020 disqualified its option 2,
core-module wasm, *hosted in .NET*, on three grounds:

* **"No browser path for unseen modules."** The spike disproves this for a JS host. The browser
  compiles an unseen core module at runtime from bytes.
* **"Leaves the capability model for us to invent."** This cost is accepted on purpose. The model is
  one versioned import list, deliberately small, and the host enforces it at link time.
* **"Forgoes the typed interface contract."** This cost is accepted as well, for lack of any browser
  Component Model. It is the first item under the revisit triggers below.

The disqualification of a .NET-hosted wasm runtime as the *first* tier stands. Where the two records
differ on core-module wasm in a JS host, this ADR's measurements govern.

## Consequences

* Good: one extension artifact serves the Tauri webview and the browser tab. The capability surface
  is data (the import list), so review and gallery tooling can display exactly what an extension can
  reach.
* Good: no new third-party runtime dependency. The host is small enough to audit in one sitting.
* Bad: the ABI is hand-rolled and untyped, with pointers, lengths and a line-oriented view. Koine owns
  its versioning and should ship a small guest SDK per supported language. ADR 0020's never-raised
  contract floor applies to it.
* Bad: TypeScript authors have no first-class path yet. A JS-to-wasm toolchain (for example Javy,
  which embeds QuickJS *inside* the guest module) could deliver candidate B's ergonomics as an
  ABI-conforming artifact later. That is unmeasured here.
* Bad: the CLI and the .NET compiler cannot run these modules yet. A .NET host for core modules is an
  open question: wasmtime-dotnet core-module hosting (a native dependency) versus routing through the
  ADR 0012 harness. It must be measured before analyzers can run in `koine build`. Until then a wasm
  analyzer is a Studio-only diagnostic source.
* Neutral: candidate C is not wasted. The ADR 0012 harness proved it can stop a non-terminating .NET
  analyzer (exit 152 at the CPU ceiling), which in-process isolation cannot. It remains the fallback if
  a CLI-side wasm host proves untenable.
* Unverified: the Windows and Linux webviews. #2047's CSP task smoke-tests a packaged build.

### Revisit triggers

1. The Component Model gains browser engine support, or wasmtime-dotnet ships component hosting
   (#324). A typed WIT contract could then replace the hand-rolled ABI.
2. A measured .NET core-module host turns out untenable for the CLI. Re-weigh candidate C for the
   desktop and CLI legs.
3. Demand for TypeScript-authored extensions outgrows a guest toolchain. Re-measure candidate B.
