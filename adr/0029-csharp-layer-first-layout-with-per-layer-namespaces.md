---
id: 0029
title: C# layerFirst layout with per-layer namespaces and an emitted reflection arch-test
status: proposed
date: 2026-12-07
deciders: [phmatray]
tags: [emit-cs, layout, architecture]
links:
  - { type: relates-to, target: 0006 }
---

# C# layerFirst layout with per-layer namespaces and an emitted reflection arch-test

## Context and Problem Statement

`layout` was an inert forward key. `koine.config` parsed `targets.<t>.layout` and the CLI forwarded
it into the neutral `EmitterOptions`, but `CSharpEmitterProvider` dropped it, so the C# target always
emitted its context-first, file-per-type tree. The opt-in Application, Infrastructure and Api layers
already sat in their own per-context subfolders. They all emitted into the **base context namespace**,
though, so no namespace boundary existed that a test or an assembly split could check against.

[ADR-0006](0006-transport-presentation-as-opt-in-csharp-layers.md) §5 records the direction: layer
folders by default, an opt-in assembly split, and an optional emitted architecture test. It names one
mechanism for the split: lift the "opt-in layers always imply `domain`" rule so a layer can emit
standalone. Issue #1040 (roadmap W5) implements §5. This ADR records how, and why it uses a lighter
mechanism for the split.

## Considered Options

* **Folder-only `layerFirst`.** Rework `PathFor` and keep the shared namespace.
* **`layerFirst` = layer folders + per-layer namespace segments, a split by folder glob, and an
  opt-in reflection arch-test.**
* **The above plus a "don't-imply-domain" flag**, so a single layer can emit standalone into its own
  `--out` tree.

## Decision Outcome

Chosen option: "`layerFirst` = layer folders + per-layer namespace segments, a split by folder glob,
and an opt-in reflection arch-test", because it delivers everything ADR-0006 §5 asks for while
changing only the `PathFor` chokepoint and the namespace header the layer partials write.

We will:

* Add `--layout filePerType|layerFirst` (config `targets.csharp.layout`). `filePerType` stays the
  default and is byte-identical to the historical output.
* Under `layerFirst`, emit `Domain/<ctx>/…`, `Application/<ctx>/…`, `Infrastructure/<ctx>/…` and
  `Api/<ctx>/…` (and `Realtime/<ctx>/…` for the SignalR layer). The outer layers declare `<ctx>.Application`, `<ctx>.Infrastructure`, `<ctx>.Api` and `<ctx>.Realtime`;
  the Domain keeps `<ctx>`. Runtime support stays at `Koine/Runtime/`.
* Realize the assembly split by pointing one consumer csproj glob at each layer folder (Domain also
  takes `Koine/Runtime/**`). We do **not** add the standalone-layer flag. One `layerFirst` run already
  yields every layer's files separately, and the flag would need new ownership rules for the
  `Koine.Runtime` support types: two standalone runs would otherwise emit duplicate runtime types and
  break the consuming assembly. This refines ADR-0006 §5's mechanism; it does not change its decision.
* Add `--emit-arch-test` (config `targets.csharp.archTest`), valid only with `layerFirst`. It emits
  `Tests/LayerBoundaryTests.cs`, a BCL + xUnit test that references xUnit by fully qualified name.
  The test fails if any Domain-namespace type's API surface references an outer-layer namespace.

## Consequences

* A layered tree and an assembly split are available without Koine emitting any csproj, in line with
  the package policy.
* Enforcement covers API surface only. Base types, interfaces, fields, properties, constructor and
  method signatures, attributes and generic arguments are checked; method bodies are not. A Roslyn
  analyzer or an IL-reading check stays the heavier upgrade path if body-level enforcement is needed.
* Under `layerFirst`, a context that declares a type named `Application`, `Infrastructure` or `Api`
  collides with the new namespace segment. This is a documented limitation and cannot occur under the
  default layout.
* A consumer who really needs each layer in a separate `--out` tree can still ask for the standalone
  flag later. It would be additive to this decision.
