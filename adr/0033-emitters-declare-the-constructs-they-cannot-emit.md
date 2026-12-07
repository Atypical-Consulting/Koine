---
id: 0033
title: Emitters declare the constructs they cannot emit, and the compiler warns on each use
status: proposed
date: 2026-12-07
deciders: [phmatray]
tags: [emit-core, diagnostics, targets]
links:
  - { type: relates-to, target: 0007 }
---

# Emitters declare the constructs they cannot emit, and the compiler warns on each use

## Context and Problem Statement

Koine compiles one model to seven code targets, and only C# emits every construct. The target
feature matrix (`website/src/content/docs/reference/target-feature-matrix.md`, PR #2220) found that
no other target rejects what it cannot emit: a `versioned` aggregate, a `spec`, a `states` block or
an unsupported `--layers` value simply disappears from the TypeScript, Python, PHP, Rust, Java or
Kotlin output, with no diagnostic (issue #2221). The output still compiles, so a green build says
nothing about whether the model's invariants or concurrency survived.

The compiler needs to know, per target, which constructs are missing. Where should that knowledge
live, and what should the user see? It has to stay target-agnostic in `Koine.Compiler` (the emit
contracts `IEmitter`/`IEmitterProvider` are the only seam, CLAUDE.md), and it has to change in the
same pull request that closes each gap, because dozens of parity issues (epic #2099) will flip
cells one by one.

## Considered Options

* A declaration on the emitter contract: `IEmitter.UnsupportedConstructs`, a set of target-agnostic
  `EmitConstruct` values each backend keeps in its own `<Target>Emitter.Capabilities.cs`.
* A central table in `Koine.Compiler` keyed by target name (like `KoineCompiler.TargetsFor`).
* Derive the set from each emitter's switch over AST kinds.
* Make each emitter raise its own diagnostics while emitting.

## Decision Outcome

Chosen option: "a declaration on the emitter contract", because it keeps the knowledge with the code
that has the gap, needs no target name in the compiler, and costs each backend one small file.

We will:

* add `EmitConstruct` (in `Koine.Compiler.Emit`): one value per Koine construct or opt-in emit option
  a target may lack (versioned aggregates, state machines, specifications, domain services, use cases,
  policies, subscribers, ACL translators, the `application`/`infrastructure`/`api`/`realtime` layers,
  the `layerFirst` layout, reference-only output, source maps). The values name Koine concepts, never
  target-language ones;
* add `IEmitter.UnsupportedConstructs`, a default interface member returning the empty set, so the C#
  reference, the doc emitters and every external provider are unaffected;
* have `KoineCompiler`, before emitting, walk the model (and the `EmitterOptions` the build asked
  for) and report one `KOI1701` **warning** per occurrence of a declared construct, with the
  declaration's source span (option-driven ones have no span);
* offer strict mode through the existing severity machinery: `koine build --strict-target` forces
  `KOI1701` to `error`, and `diagnostics.KOI1701 = error` in `koine.config` does the same;
* lock each declaration to the matrix page with a test that parses the page: a construct is declared
  for a target exactly when its matrix cell is ❌. A gap PR therefore flips the cell and deletes the
  declaration line together, or the suite fails.

Deriving the set from the emitters' switches was rejected: a gap is an *absence*, so there is no arm
to derive it from, and several gaps (layers, layout) are option handling, not AST dispatch. A central
table would put target knowledge back into the compiler and drift from the backends. Emitter-raised
diagnostics would need a new diagnostics channel on `Emit`, and would run after the emit cache, so a
cached build would lose its warnings.

## Consequences

* Good: a user targeting, say, Rust now sees what the build left out, where it is in the source, and
  can make the build fail on it.
* Good: each parity PR stays local: delete one line in `<Target>Emitter.Capabilities.cs`, flip one
  matrix cell.
* Neutral: `🟡` partial cells are not declared, so a partly supported construct still emits without a
  warning; the matrix stays the place to read what is missing in a partial cell.
* Neutral: an external emitter that declares nothing is trusted to emit everything.
* Bad: the declaration is hand-kept. The matrix-lock test is what stops it from drifting, so the
  matrix page becomes load-bearing: a cell change must come with the code change.
* Bad: option-driven warnings need the `EmitterOptions`, so only callers that pass them (the CLI's
  `build`/`watch`) report requested-but-unsupported options; the LSP, MCP and WASM hosts report the
  model constructs only.
