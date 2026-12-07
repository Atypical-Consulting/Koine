---
id: 0020
title: Declarative-first extension model for Koine Studio
status: proposed
date: 2026-08-04
deciders: [phmatray]
tags: [studio, extensions, security, plugins]
links:
  - { type: relates-to, target: 0011 }
  - { type: relates-to, target: 0012 }
  - { type: relates-to, target: 0004 }
  - { type: relates-to, target: 0025 }
  - { type: relates-to, target: 0034 }
---

# Declarative-first extension model for Koine Studio

## Context and Problem Statement

Koine Studio has no extension system. The compiler seams from #69 shipped but are invisible to users
and unisolated, and the extension epic (#1936) needs a runtime decision. The obvious answer is to copy
Zed: WebAssembly Component Model extensions, a pointer-index registry, a versioned host contract. That
answer is blocked by facts that are external, time-sensitive and invisible from inside this repository:

* **No .NET Component Model host.** `wasmtime-dotnet` exposes no Component Model hosting API, only an
  inert `Config.WithComponentModel(bool)` toggle. PR #360 was closed unmerged on 2026-06-12 and issue
  #324 has been open since 2024-07-09.
* **No browser story.** The Component Model is a Phase 1 proposal with zero engine support, and `jco`
  transpiles ahead of time, so a gallery in a browser tab cannot ingest an unseen third-party component
  at runtime. Separately, `componentize-dotnet` cannot build on macOS (no `runtime.osx-arm64` package),
  which is this project's primary development platform.
* **No IDE ecosystem ships a hard runtime sandbox.** VS Code states that "the extension host has the
  same permissions as VS Code itself".
* **Zed's capability model is default-allow and global.** Its grants are wildcard by default, and its
  real boundary produced two CVEs (CVE-2026-27800 and CVE-2026-27976).

The code will show a JSON manifest and no wasm runtime. Nothing in the code explains that this was
chosen over wasm rather than as a stepping stone toward it, which is why it is recorded here.

## Considered Options

1. **Faithful Zed copy (Component Model wasm).** Appeal: a proven design with a known packaging and
   registry shape. Disqualified: no .NET host, no browser execution, no macOS build toolchain (above).
2. **Core-module wasm hosted in .NET.** Appeal: wasmtime-dotnet supports core modules today.
   Disqualified: it forgoes the typed interface contract the Component Model gives, still has no browser
   path for unseen modules, and leaves the capability model for us to invent.
3. **Component-model wasm in the Rust Tauri host.** Appeal: Rust's wasmtime hosts components.
   Disqualified: desktop only, so the browser tab and the CLI would need a different extension system.
4. **Out-of-process .NET plugins on the ADR 0012 harness.** Appeal: the confinement already exists.
   Disqualified as the first tier: desktop and CLI only, and the harness was built for scenario
   execution, not a plugin protocol.
5. **Declarative-first, executable tier deferred to a spike.** Appeal: hosts no untrusted code and works
   identically in the webview, the browser tab and the CLI. Cost: a smaller extension surface.

## Decision Outcome

Chosen option: "Declarative-first, executable tier deferred to a spike", because it is the only option
that works on every host today and does not depend on external facts we cannot influence.

We will:

* ship a declarative tier that hosts no untrusted code and works identically in the Tauri webview, the
  browser tab and the CLI;
* adopt Zed's packaging: two tiers, a versioned contract with a never-raised floor, precompiled
  artifacts and a pointer-index registry;
* reject Zed's capability model in favour of default-deny, per-extension capabilities, modelled on
  VS Code's `capabilities.untrustedWorkspaces`;
* defer the executable tier to the spike in #1940, which updates this ADR with its outcome rather than
  superseding it. The declarative-first decision stands whatever the spike finds.

This ADR records the decision, not the design. The specs live in #1937 to #1942. The template engine
(#1938) and the registry backend (#1941) are decided separately. The registry backend is recorded in
[ADR 0034](0034-extension-registry-backend.md): a bespoke Git-hosted index served from
`raw.githubusercontent.com`.

## Consequences

* No third-party analyzers, custom panels or diagram renderers until the spike resolves.
* No plugin UI or custom-view API at all, matching Zed's two-year position.
* In-process .NET extensions remain **trusted code**. [ADR 0011](0011-scenario-execution-sandbox.md)
  rejected a collectible `AssemblyLoadContext` as *isolation*; the collectible context introduced by
  #1939 is for dependency isolation and unload, not isolation. The two are compatible only because this
  is written down. ADR 0011 and [ADR 0012](0012-scenario-sandbox-os-confinement.md) are related to, not
  superseded by, this decision (compare ADR 0008 and ADR 0002).
* Themes must satisfy [ADR 0004](0004-concept-colors-single-palette-and-lsp-kind-modifiers.md)'s
  Concept-Colors contract, so the theme contribution is constrained by an existing decision.
* The declarative tier's reach depends on the template-pack emitter (#1938) succeeding. If it does not,
  the tier is meaningfully smaller and the spike becomes more urgent.
* Path containment (#1942) is required regardless of runtime and is not deferred with the executable tier.

### Outcome of the #1940 spike (2026-12-07)

The spike returned a viable substrate (revisit trigger 4). Executable extensions run as **core-module
WebAssembly behind a Koine-owned, default-deny import ABI**, loaded by a small first-party host with
no Extism dependency. One artifact loaded unchanged in the Tauri webview, Chrome and Firefox. The
measurements, the comparison with a JS-VM-in-wasm and with out-of-process .NET, and the rationale are
recorded in [ADR 0025](0025-executable-extensions-run-as-core-wasm-behind-a-default-deny-abi.md). The
implementation is #2047. The declarative-first decision above is unchanged. ADR 0025 extends it and
supersedes neither this ADR nor ADR 0011/0012. It does overturn one argument above. Option 2 said
core-module wasm had "no browser path for unseen modules", and a JS-hosted loader has one. ADR 0025
explains which of option 2's costs it accepts.

### Revisit triggers

This decision is contingent on external facts. Reopen it if any of these becomes true:

1. `wasmtime-dotnet` ships Component Model hosting (#324).
2. `componentize-dotnet` gains macOS / `osx-arm64` support.
3. The Component Model reaches meaningful browser engine support.
4. The #1940 spike returns a viable substrate.
