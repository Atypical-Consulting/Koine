---
id: 0023
title: Build on the .NET 11 SDK (projects stay net10.0; Pages ships net11.0 wasm)
status: proposed
date: 2026-12-06
tags: [ci, dotnet, wasm]
---

# Build on the .NET 11 SDK (projects stay net10.0; Pages ships net11.0 wasm)

## Context and Problem Statement

The runner image now ships SDK 11.0.100 while CI installed a 10.x SDK and, with no `global.json`, the
`dotnet` host picked SDK 11 against workloads installed for SDK 10 (NETSDK1147, issue #1981). Pinning
CI to 10.x is not an option either: `Koine.Compiler.SourceGen` references
`Microsoft.CodeAnalysis.CSharp` 5.6.0, whose Roslyn host needs a newer compiler than 10.0.115, so the
generated `KoineSyntaxVisitor` is missing and the build fails (CS0246). The maintainer's machine
already has only SDK 11.

## Considered Options

* Pin every job to the installed 10.x SDK with a `global.json`.
* Build every job on the .NET 11 SDK; projects keep targeting net10.0.
* Also retarget everything to net11.0.

## Decision Outcome

Chosen: "build every job on the .NET 11 SDK; projects keep targeting net10.0". The shared
`setup-dotnet-wasm` composite defaults to `11.0.x` (GA) and installs `wasm-tools`, `wasm-tools-net10`
and `wasm-experimental`, so net10.0 and net11.0 browser-wasm builds both work. Only the GitHub Pages
deploy opts the in-browser `Koine.Wasm` into `net11.0`, through the `KoineWasmTargetFramework`
property (default `net10.0`). No repo-root `global.json` is added, so local SDKs are not pinned.

### Consequences

* Good, because CI is independent of which SDK the runner image defaults to and Roslyn 5.6 loads.
* Good, because the solution's target frameworks (and consumers) do not move.
* Bad, because contributors need the .NET 11 SDK to build.
* Bad, because the Pages wasm bundle runs on a different runtime than the net10.0 test builds.
