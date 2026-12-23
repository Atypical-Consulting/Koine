---
id: 0023
title: Build on the .NET 11 SDK (projects stay net10.0; Koine.Wasm is net11.0)
status: superseded
date: 2026-12-06
tags: [ci, dotnet, wasm]
---

# Build on the .NET 11 SDK (projects stay net10.0; Koine.Wasm is net11.0)

> **Superseded** by the portfolio decision [docs/adr/0001](../docs/adr/0001-target-net-11.md): every project
> targets `net11.0`, and the published libraries `net10.0;net11.0`. CI still builds on the .NET 11 SDK.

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
`setup-dotnet-wasm` composite defaults to `11.0.x` (GA) and installs `wasm-tools` and
`wasm-experimental`. The in-browser `Koine.Wasm` (and its test project) target `net11.0` everywhere,
because the net10.0 browser-wasm build fails on the .NET 11 SDK (issue #1987); it is declared
self-contained so the trimmer accepts it. No repo-root `global.json` is added, so local SDKs are not pinned.

### Consequences

* Good, because CI is independent of which SDK the runner image defaults to and Roslyn 5.6 loads.
* Good, because the solution's target frameworks (and consumers) do not move.
* Bad, because contributors need the .NET 11 SDK to build.
* Bad, because the wasm bundle runs on a different runtime than the net10.0 libraries it embeds.
