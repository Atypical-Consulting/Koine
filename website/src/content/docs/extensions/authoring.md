---
title: "Authoring a declarative extension"
description: "The koine-extension.json manifest: what a declarative Koine extension can contribute, the rules it is validated against, and the KOI5001–KOI5013 and KOI5050–KOI5052 diagnostics."
---

:::note
This is **Stage 0** of Koine's extension system ([#1936](https://github.com/Atypical-Consulting/Koine/issues/1936)).
You can write and validate an extension today, and Studio's registries already merge contributions,
but there is no gallery or install flow yet. That arrives with the registry
([#1941](https://github.com/Atypical-Consulting/Koine/issues/1941)).
:::

A Koine extension is a **folder of data**: a `koine-extension.json` manifest plus the files it points
at. It contributes declarative things, such as themes, snippets, starter templates, palette commands,
settings, MCP servers, export presets and diagnostic severity profiles. It never contains code, so the
same extension loads the same way in the desktop app, the browser tab and the `koine` CLI.
[ADR 0020](https://github.com/Atypical-Consulting/Koine/blob/main/adr/0020-declarative-first-extension-model.md)
records why this tier comes first.

## The manifest

The manifest sits at the root of the extension folder. Its shape is published as
[`extensions/koine-extension.schema.json`](https://github.com/Atypical-Consulting/Koine/blob/main/extensions/koine-extension.schema.json);
point `$schema` at it to get editor completion.

```json
{
  "$schema": "https://koine.dev/extensions/koine-extension.schema.json",
  "id": "acme-dark",
  "name": "Acme Dark",
  "version": "1.2.0",
  "apiVersion": "0.1.0",
  "description": "A dark theme tuned for long modelling sessions.",
  "license": "MIT",
  "author": "Acme",
  "capabilities": [],
  "contributes": {}
}
```

| Field | Required | Meaning |
|---|---|---|
| `id` | yes | Lowercase kebab-case (`^[a-z0-9][a-z0-9-]*$`). **Must equal the folder name.** |
| `name` | yes | Display name. |
| `version` | yes | The extension's own semantic version. |
| `apiVersion` | yes | The semver extension-API version the manifest targets. Use `0.1.0`. |
| `description` | yes | One paragraph. |
| `license` | yes | An SPDX identifier. |
| `author`, `repository`, `icon`, `tags` | no | Gallery metadata. |
| `capabilities` | no | What the extension asks to reach (see [Capabilities](#capabilities)). Defaults to `[]`. |
| `contributes` | no | The contributions, one key per kind. Defaults to `{}`. |

Every object in the manifest is closed (`additionalProperties: false`). A key the schema does not list
is an error, not something Koine quietly ignores.

## Contribution kinds

Each `contributes` key adds entries to one Studio registry. Contributions are **additive only**: an
extension cannot remove or override a built-in. Entries from several extensions follow the built-ins,
ordered by extension id.

### `themes`

```json
"themes": [{ "id": "acme-dark", "label": "Acme Dark", "path": "./themes/acme-dark.json" }]
```

`path` names the theme's token file inside the extension folder. A theme must satisfy the
Concept-Colors contract of
[ADR 0004](https://github.com/Atypical-Consulting/Koine/blob/main/adr/0004-concept-colors-single-palette-and-lsp-kind-modifiers.md).

### `snippets`

```json
"snippets": [{ "language": "koine", "path": "./snippets/aggregates.json" }]
```

Editor snippets for one language, in the familiar `prefix` / `body` / `description` file format.

### `templates`

```json
"templates": [{ "path": "./templates/subscriptions" }]
```

`path` names a folder that holds an **unmodified** [`template.json`](/Koine/reference/templates/) and
its `.koi` files, exactly like a folder under the repository's `templates/`.

### `commands`

```json
"commands": [{ "id": "acme-dark.check", "title": "Acme: Check the model", "runs": "check", "args": {} }]
```

A ⌘K palette entry. It carries no code: `runs` names an **existing** Studio command (`check`,
`format`, `toggle-theme`, `export-diagram-svg`, …). That boundary keeps the tier declarative. The
entry inherits the gating of the command it runs, so it is hidden or disabled whenever that command
is. `args` must be a JSON object. The contract reserves it for commands that take arguments, but no
built-in command does yet, so Studio does not pass it on today.

### `settings`

```json
"settings": [
  { "key": "acme-dark.compactMode", "type": "boolean", "default": false, "label": "Compact mode", "group": "appearance" }
]
```

`type` is `boolean`, `number`, `string` or `enum` (with an `enum` list). Every key **must start with
the extension id and a dot**, so two extensions can never collide on a setting.

### `mcpServers`

```json
"mcpServers": [{ "id": "acme-mcp", "label": "Acme MCP", "command": "npx", "args": ["-y", "@acme/mcp"] }]
```

An MCP server Studio can launch, described as a command and its arguments. Pair it with a
`process:exec` capability that names the same command.

### `exportPresets`

```json
"exportPresets": [{ "id": "acme-png", "label": "Acme PNG (3x)", "format": "png", "options": { "scale": 3 } }]
```

A named option bundle over one of the existing diagram export formats: `svg`, `png` or `plantuml`.

### `severityProfiles`

```json
"severityProfiles": [{ "id": "acme-strict", "label": "Acme strict", "rules": { "KOI1203": "error" } }]
```

Maps diagnostic codes to `none`, `hidden`, `info`, `warning` or `error`, the same values as the
`[diagnostics]` section of `koine.config`.

### `emitTargets`

```json
"emitTargets": [{ "target": "go", "displayName": "Go", "fileExtension": ".go", "templates": "./templates/go" }]
```

A new output language, written as a folder of templates instead of C#. Koine registers it like a
built-in emit target, so `koine build --target go` emits through it. The view model,
the template language, layout patterns and the safety rules are in
[Template-pack emit targets](/Koine/extensions/template-pack-emitters/).

### `analyzers` (executable)

```json
"analyzers": [{ "id": "unique-names", "path": "analyzers/unique-names.wasm", "abi": 1 }]
```

An analyzer is a **core WebAssembly module** that Koine Studio runs over the open model
([ADR 0025](https://github.com/Atypical-Consulting/Koine/blob/main/adr/0025-executable-extensions-run-as-core-wasm-behind-a-default-deny-abi.md)).
It is the only executable kind, and it is sandboxed by construction:

- **Default-deny imports.** The module may import only what the `koine:host` ABI grants. ABI v1
  grants exactly one function, `koine:host/log(ptr, len)`. A module that imports anything else
  (a WASI function, `env/fetch`, an imported memory) is refused **before it is instantiated**, and
  the error names the import. No declared or granted capability unlocks a host function in v1.
- **A deadline.** Each guest runs in its own Worker. A call that does not return within the deadline
  terminates the Worker, so a runaway analyzer cannot freeze Studio.
- **`abi` must be `1`.** A module built for another ABI version is rejected (`KOI5010`) and skipped
  by Studio with the reason shown.

The guest exports `memory`, `input(len) -> ptr`, `analyze(len) -> outLen` and `output() -> ptr`.
Studio writes a UTF-8 model view into `input`'s buffer, one tab-separated record per line
(`C <context>`, `T <type> <Kind> <line> <col>`, `S <service> <line> <col>`), calls `analyze`, and
reads back `outLen` bytes of `code<TAB>line<TAB>col<TAB>message` lines. Those become warnings whose
source is your extension id. Analyzers are a Studio-only diagnostic source (`koine build` does not run
them), and Studio starts running them once it can install extensions (the gallery, #1941); until then
`koine ext validate` checks the contribution.

### Reserved: executable kinds

`emitters`, `panels`, `diagramRenderers` and `languageServers` are **reserved** for the executable
tier. They are **not supported yet**. A manifest that uses one of these keys fails validation with
`KOI5006` and a message that says the kind is reserved. You get a clear error instead of an extension
that silently does nothing.

## Capabilities

```json
"capabilities": [
  { "kind": "process:exec", "command": "npx", "args": ["-y", "@acme/mcp"], "description": "Launches the Acme MCP server." }
]
```

| Kind | Scoped by |
|---|---|
| `fs:read`, `fs:write` | `paths`: globs relative to the workspace |
| `net:fetch` | `hosts`: a host allowlist |
| `process:exec` | `command` and `args` |
| `settings:write` | `keyPrefixes` |

Every capability is deny-by-default and granted per extension. Each kind takes only its own scope
fields, the scope must name something, and a wildcard such as `*` or `**` is refused (`KOI5012`).
`description` is shown to the user as plain text, attributed to you. How grants work, the three states
an extension can be in, and the `apiVersion` floor are described in
[Capabilities and versioning](/Koine/extensions/capabilities/).

## Validation

Run the validator on one extension folder (or its `koine-extension.json`), or on a folder of
extension folders. Hidden folders such as `.git` are skipped:

```bash
koine ext validate ./acme-dark
koine ext validate ./my-extensions
```

It prints each problem as `file:line:column: error KOI50xx: message` and exits `1` if there is any
error, or if it finds no extension at all. These are the rules:

| Code | Rule |
|---|---|
| `KOI5001` | `id` must be lowercase kebab-case and equal the folder name. |
| `KOI5002` | `version` and `apiVersion` must be valid semantic versions. |
| `KOI5003` | Every `path` (and a path-shaped `icon`) must resolve **inside** the extension folder. `..` traversal, absolute paths and symlinks that lead out are rejected, through the same [containment primitive](/Koine/extensions/path-containment/) the rest of Koine uses. |
| `KOI5004` | A command's `runs` must name an existing command. |
| `KOI5005` | A setting's `key` must be prefixed with `<id>.`. |
| `KOI5006` | A `contributes` key must be one of the ten kinds above. A reserved executable kind is reported as reserved; any other key is reported by name as not a contribution kind. |
| `KOI5007` | Two contributions of the same kind cannot share an `id` (or a setting `key`). |
| `KOI5008` | A capability's `kind` must be one of the five kinds above. |
| `KOI5009` | The folder must hold a readable `koine-extension.json` that parses, has every required field, has no property the schema does not list, and has no `null` array element. |
| `KOI5010` | Values must obey the schema: no blank required strings, kebab-case contribution ids, a setting `type` and an export `format` from their lists, severity rules of the form `KOIxxxx` → `none`…`error`, and `args`/`options` that are objects. |
| `KOI5011` | A contained `path` must name something: a file for themes and snippets, a folder holding a `template.json` for templates, a folder for an emit target's `templates`. |
| `KOI5012` | A capability must name what it reaches: its scope is present and non-empty, it carries no field that belongs to another kind, and no scope value is a wildcard. |
| `KOI5013` | `apiVersion` must lie between the oldest extension API this Koine supports (`0.1.0`, never raised) and the newest. A newer one reports that the extension requires a newer Koine. |
| `KOI5050`–`KOI5052` | Template-pack emit targets: a target that collides with another, a template that fails, a layout path outside the output directory. See [Template-pack emit targets](/Koine/extensions/template-pack-emitters/#diagnostics). |

## A complete example

[`extensions/examples/acme-dark`](https://github.com/Atypical-Consulting/Koine/tree/main/extensions/examples/acme-dark)
uses every contribution kind and the asset files they reference. CI validates it on every build, along
with the schema itself. A good way to start is to copy that folder, rename it, and change the `id`
to match.
