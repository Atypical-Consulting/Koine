---
title: "Template-pack emit targets"
description: "Add an output language to Koine with a manifest entry and a folder of templates: the view model, the template language and its filters, layout patterns, and the safety rules."
---

A template pack adds an emit target to Koine (Go, SQL DDL, Swift, your in-house framework's
boilerplate) without writing C#. You declare the target in a `koine-extension.json`
[`emitTargets`](/Koine/extensions/authoring/) entry and put one template per DDD stereotype in a folder.
Koine resolves the model exactly as it does for a built-in emitter and renders each template against a
read-only view of it.

The result is registered as an ordinary emitter provider, so `koine build --target go` works like a
built-in target and the compiler's emitter registry lists it next to the built-ins.

:::caution
Today a pack is loaded by `koine build` (and `koine coverage`) from `koine.config`'s `emitters` key.
The language server, the MCP server and the browser build do not read that key yet, so a pack's target
does not show up in Studio's emit-target list.
:::

:::note
v1 emits **structure**: aggregates, entities, value objects, events and enums, with their fields,
types, cardinality and doc comments. It does not emit **behaviour bodies**, meaning invariant
expressions, state-machine transitions and command handlers. Translating an expression into another
language's operators is the hard, target-specific part, and that is what the compiled emitters and
`OperatorNeedsAnalyzer` exist for. A pack emits a `TODO` placeholder for behaviour instead.
:::

## The manifest entry

```json
"contributes": {
  "emitTargets": [{
    "target": "go",
    "displayName": "Go",
    "fileExtension": ".go",
    "templates": "./templates/go",
    "layout": { "event": "{{ context | snake }}/{{ name | snake }}_event.go" },
    "typeMap": { "String": "string", "Int": "int", "Decimal": "float64", "Bool": "bool", "Instant": "time.Time" }
  }]
}
```

| Field | Meaning |
|---|---|
| `target` | The `--target` id, in kebab-case. It must not collide with a built-in target, an emitter plugin or another pack (`KOI5050`, reported when the build loads the pack). A pack adds a target. It never replaces one. |
| `displayName` | The name shown in the IDE, e.g. `Go`. |
| `fileExtension` | The emitted extension, with its dot, e.g. `.go`. |
| `templates` | The template folder. It must stay inside the extension folder (`KOI5003`) and exist (`KOI5011`). |
| `layout` | Optional. An output path pattern per stereotype. See [Layout](#layout). |
| `typeMap` | Optional. Maps Koine type names to the target's spelling, applied by the `type` filter. |

## Templates

The template folder holds one file per stereotype it renders. A missing file means that stereotype
emits nothing. A folder with none of them is an error.

| File | Rendered once per |
|---|---|
| `aggregate.tmpl` | aggregate |
| `entity.tmpl` | entity that is not an aggregate root |
| `value-object.tmpl` | value object |
| `event.tmpl` | domain event |
| `enum.tmpl` | enum |
| `_<name>.tmpl` | nothing on its own. A partial, pulled in with `{{ include "<name>" }}` |

## The view model

Each template runs with these names in scope. The aggregate's fields are its root entity's members.

| Name | Value |
|---|---|
| `name` | The type's name, e.g. `OrderLine`. For an aggregate, the aggregate's name (`Sales`). |
| `kind` | The DDD stereotype slug: `aggregate`, `entity`, `value`, `event` or `enum`. |
| `doc` | The type's `///` doc comment, or empty. |
| `context` | The bounded context's name, e.g. `Billing`. |
| `root` | An aggregate's root entity name (`Order`); empty otherwise. |
| `identity` | The identity type of an entity or aggregate root (`OrderId`); empty otherwise. |
| `values` | An enum's member names, in declaration order. |
| `fields` | The type's fields, in declaration order. Each has the members below. |

| Field member | Value |
|---|---|
| `name` | The field name, e.g. `unitPrice`. |
| `type_name` | The Koine type, e.g. `Money`. For a collection, the **element** type. |
| `is_collection` | `true` for a list or set. A map is not a collection and keeps its full spelling (`Map<K, V>`). |
| `is_optional` | `true` for `T?`. |
| `is_derived` | `true` when the field is computed from other fields (`subtotal: Money = unitPrice * quantity`). |
| `doc` | The field's doc comment, or empty. |

Inside `{{ for x in list }}`, `loop.index` (from 1), `loop.first` and `loop.last` are also in scope.

The same model is available in C# as `TemplateDomainModel.Project(semanticModel)` in `Koine.Emit.Common`.

## The template language

| Syntax | Effect |
|---|---|
| `{{ name }}` | Writes a value. |
| `{{ name \| snake \| plural }}` | Writes a value through filters, left to right. |
| `{{ for f in fields }} … {{ end }}` | Repeats the block for each item. |
| `{{ if f.is_optional }} … {{ else }} … {{ end }}` | Renders a branch. `null`, `false`, empty text and an empty list are false. |
| `{{ if not loop.last }}, {{ end }}` | Negated condition. |
| `{{ include "header" }}` | Renders the partial `_header.tmpl` with the current scope. |
| `{{# a comment }}` | Renders nothing. |

A block tag (`for`, `if`, `else`, `end`, `include`, a comment) alone on its line removes the whole
line, so you can lay templates out readably without leaking blank lines.

### Filters

| Filter | `OrderLine` becomes |
|---|---|
| `pascal` | `OrderLine` |
| `camel` | `orderLine` |
| `snake` | `order_line` |
| `kebab` | `order-line` |
| `plural` | `OrderLines` (an English rule: `Category` → `Categories`, `Box` → `Boxes`) |
| `upper` | `ORDERLINE` |
| `lower` | `orderline` |
| `type` | the manifest's `typeMap` entry for the value, or the value unchanged |

## Layout

`layout` maps a stereotype (`aggregate`, `entity`, `value-object`, `event`, `enum`) to an output path
pattern, rendered with the same language and scope as the template. A stereotype with no entry uses
`{{ context | snake }}/{{ name | snake }}` plus `fileExtension`.

## Rules

- **Sandboxed by construction.** A template can read the view model and nothing else. There is no
  file, process, network or clock access, and no member access into host objects: the view model is
  converted to plain text, booleans, numbers, lists and maps before rendering. That is also why the renderer
  works in the browser build of Koine. The choice of an in-house engine is recorded in
  [ADR 0032](https://github.com/Atypical-Consulting/Koine/blob/main/adr/0032-template-pack-emit-targets.md).
- **Paths stay inside the output directory.** A rendered layout path that is absolute, climbs with
  `..`, has an empty or `.` segment, holds a backslash or colon, or has no folder is rejected with
  `KOI5052`, and so is a path two types render to. Nothing is written.
- **Deterministic.** The same model and the same pack produce byte-identical output: types are
  rendered in declaration order and nothing reads a clock or a random source. Editing any template,
  partial, layout or type-map entry changes the emitter's cache key, so the next build re-emits.
- **Errors are diagnostics.** A syntax error, an unknown name, filter or partial, iterating something
  that is not a list, or writing a list as text is `KOI5051`, reported as `<template>:<line>: …`. A
  build with such an error writes no files.

## Using a pack

Point the `emitters` key of `koine.config` at the extension folder. An entry that is a folder holding a
`koine-extension.json` is loaded as a template pack; any other entry is still an emitter assembly path.

```ini
emitters = ./extensions/go-emitter
```

```bash
koine build ./model --target go --out ./generated
```

Check the manifest with `koine ext validate ./extensions/go-emitter` while you write it. Template errors
and target collisions surface when you build.

## A worked example

[`extensions/examples/go-emitter`](https://github.com/Atypical-Consulting/Koine/tree/main/extensions/examples/go-emitter)
emits Go structs, ID types, enum constants and derived-field method stubs for every stereotype. Its
output for the billing starter is snapshot-tested in the Koine test suite, like the built-in emitters.
It is an example, not a finished Go backend: run `gofmt` over its output, and declare the identity types
a model only references (such as `ProductId`) yourself.

## Diagnostics

| Code | Rule |
|---|---|
| `KOI5050` | An `emitTargets` `target` is already served by a built-in target, an emitter plugin or another pack. |
| `KOI5051` | A template failed to parse or render. The message names the template and line. |
| `KOI5052` | A layout rendered an output path that would not land inside the output directory, or that another type already renders to. |
