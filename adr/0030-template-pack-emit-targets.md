---
id: 0030
title: Template-pack emit targets render through a minimal in-house template engine
status: proposed
date: 2026-12-07
tags: [extensions, emitters, security]
links: [{type: relates-to, target: 0020}, {type: relates-to, target: 0021}]
---

# Template-pack emit targets render through a minimal in-house template engine

## Context and Problem Statement

[ADR 0020](0020-declarative-first-extension-model.md) makes Koine's extension model declarative-first,
and says the declarative tier's reach depends on the template-pack emitter (#1938). That emitter lets a
third party add an emit target (Go, SQL DDL, an in-house framework) as a `koine-extension.json`
`emitTargets` contribution plus a folder of templates, with no compiled code. It registers as an ordinary
`IEmitterProvider`, so `koine build --target <id>` and the backend-derived emit-target list treat it like
a built-in.

A template pack is third-party data, so whatever renders it runs untrusted input inside the compiler
process. The compiler runs in the CLI, in the MCP server and in the trimmed Blazor-WASM browser build.
The engine therefore has to satisfy one hard requirement and one hard constraint:

* **No ambient authority, by construction.** A template can read the view model it is handed and
  nothing else: no filesystem, no process, no network, no clock, no member access into host objects.
  Disabling a capability through configuration is weaker than not having it: a forgotten flag or a new
  built-in in a minor release reopens it.
* **It must survive the trimmed browser-wasm publish.** That means no reflection over user types and no
  dynamic code generation (`System.Linq.Expressions` compilation, `Reflection.Emit`).

The repository references no template engine today, so any third-party engine would be a new dependency
the whole repo leans on.

## Considered Options

* **Scriban.** Fast, well maintained, with a Liquid-compatible mode. Its built-in library includes
  non-deterministic functions (`date.now`), `include` reaches whatever `ITemplateLoader` the host
  installs, and .NET objects are imported through reflection with a member renamer. Each of these can
  be switched off or replaced, which makes the sandbox a configuration that has to stay correct. The
  reflection import needs trimming annotations for every type it touches.
* **Fluid (Liquid).** Liquid was designed for untrusted Shopify templates, and Fluid's member access is
  allow-listed (`MemberAccessStrategy`). It brings Parlot and other transitive packages, and its member
  accessors use reflection and compiled expressions, which is the dynamic-codegen path the wasm
  constraint rules out unless every accessor is registered by hand.
* **Handlebars.Net.** Compiles templates to expression trees and reads members by reflection, so it
  fails the wasm constraint as designed.
* **RazorLight / Razor.** Templates are C#, so a template can do anything C# can. It fails the hard
  requirement outright.
* **A minimal in-house renderer over a closed value model.** About 400 lines: `{{ path | filter }}`
  interpolation, `{{ for x in list }}`, `{{ if }}`/`{{ else }}`, `{{ include "partial" }}` from partials
  the host has already loaded, and a fixed filter set. The view model is converted up front into
  strings, booleans, lists and string-keyed dictionaries, so the renderer never reflects.

## Decision Outcome

Chosen option: **a minimal in-house renderer over a closed value model**, because it is the only option
whose sandbox is a property of the code rather than of its configuration. The renderer has no
primitive that could reach outside the values it was handed. There is nothing to disable, so there is
nothing to forget to disable.

We will:

* ship `TemplateRenderer` in `Koine.Emit.Common` with no new package reference. Its whole language is
  interpolation, `for`, `if`/`else`, `include` and the filters `camel`, `pascal`, `snake`, `kebab`,
  `plural`, `upper`, `lower` and `type` (the pack's own `typeMap`).
* render a **closed value model**: `TemplateDomainModel` (a target-agnostic projection of
  `SemanticModel`) is converted into strings, booleans, lists and dictionaries before rendering. A value
  of any other type is a diagnostic, never a reflective read.
* make an unknown name, an unknown filter, a missing partial and a syntax error a diagnostic naming the
  template and line, never an exception, and never silently empty output.
* resolve partials only from the set the emitter loaded through `ContainedPath`
  ([ADR 0021](0021-one-path-containment-primitive-per-host.md)). The renderer itself never touches the
  filesystem.

## Consequences

* Template packs cannot run code, so they stay in ADR 0020's declarative tier, and they work in every
  host the compiler runs in, the browser build included.
* The template language is deliberately small. Packs emit structure: aggregates, entities, value
  objects, events and enums. Behaviour bodies (invariant expressions, state machines, command handlers)
  need expression translation, which belongs to compiled emitters and `OperatorNeedsAnalyzer`. A v1
  pack emits a documented placeholder for them.
* We own the engine, so we own its bugs and its documentation. That cost is bounded by keeping the
  language small: any request for a new construct is weighed against the sandbox property first.
* No new dependency enters the repository, so there is no supply-chain or trimming review to repeat on
  every upgrade.
* If template packs ever need much more expressive power, the next step is the executable tier
  ([ADR 0025](0025-executable-extensions-run-as-core-wasm-behind-a-default-deny-abi.md)), not a larger
  template language.
