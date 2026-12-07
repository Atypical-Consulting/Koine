---
title: "Capabilities and versioning"
description: "The extension contract: default-deny, per-extension capabilities with three UI states, an apiVersion floor that is never raised, and what in-process .NET plugins are (trusted code)."
---

:::note
This is **Stage 1** of Koine's extension system ([#1939](https://github.com/Atypical-Consulting/Koine/issues/1939)).
The manifest is described in [Authoring an extension](/Koine/extensions/authoring/). This page covers
the contract around it: what an extension may reach, how a user decides, and how an extension keeps
working across Koine releases.
:::

## Capabilities

An extension declares what it needs to reach in its manifest's `capabilities` array. There are five
kinds, and each one is scoped:

| Kind | Scoped by | Needed for |
|---|---|---|
| `fs:read` | `paths`: globs relative to the workspace | reading model or config files |
| `fs:write` | `paths`: globs relative to the workspace | writing generated output |
| `net:fetch` | `hosts`: a host allowlist | fetching a schema or a template pack |
| `process:exec` | `command` and `args` | launching an MCP server |
| `settings:write` | `keyPrefixes` | an extension that manages its own settings |

```json
"capabilities": [
  { "kind": "process:exec", "command": "npx", "args": ["-y", "@acme/mcp"], "description": "Launches the Acme MCP server." },
  { "kind": "net:fetch", "hosts": ["schemas.acme.dev"], "description": "Downloads the Acme schema catalogue." }
]
```

### Deny by default

- **Every kind is denied until it is granted.** An extension that declares nothing gets nothing.
- **A grant covers one declaration exactly**: the same kind and the same scope. Granting
  `fs:read` on `models/a.koi` does not grant `fs:read` on `models/**/*.koi`.
- **Grants are per extension.** Approving a capability for one extension grants nothing to any other,
  even one that declares the identical capability.
- **"Grant everything" cannot be expressed.** There is no wildcard capability, and the validator
  refuses a wildcard scope such as `*`, `**` or `/**` (`KOI5012`). A scope must also be present and
  non-empty, and a kind may only carry its own scope fields (`hosts` on an `fs:read` is an error).

Studio stores grants in its own settings, keyed by extension id. They are never written to
`koine.config`: that is a project file, and it would carry one person's trust decisions into everyone's
checkout.

### The three states

Each extension is in exactly one of three states, and each state maps to one presentation:

| Manifest | What you see |
|---|---|
| declares no capabilities | **Runs with no special access.** Enabled, no prompt. |
| declares capabilities, all granted | Enabled. The detail page lists what it can reach. |
| declares capabilities, some not granted | **Needs your approval.** It should stay disabled until you grant the access it asks for. |

The `description` on each capability is the author's explanation of why the extension needs it. It is
written by the extension author, not by Koine, so Studio shows it as plain text (never as Markdown or
HTML) and labels it as the author's words.

## `apiVersion`: a floor that is never raised

Every manifest names the extension API it was written against. The host accepts a range:

```text
oldest supported (floor)   0.1.0   constant, never raised
newest supported (ceiling) 0.1.0   moves up as the contract grows
```

An extension loads only when `floor <= apiVersion <= ceiling` (pre-release and build suffixes are
ignored, so `0.1.0-beta.1` counts as `0.1.0`).

- **Above the ceiling**: the extension was written for a newer Koine. It is reported with `KOI5013`,
  naming both the version it needs and the range this Koine supports, and it does not load. It is
  never half-loaded.
- **The floor never moves.** This is the guarantee: an extension that works today keeps working on
  every later Koine, so nothing published has to be republished when the contract grows. Only new
  extensions that use a newer API are gated. Koine copies this from Zed's extension host, whose lower
  bound is a constant while its upper bound changes per release.

A test in the compiler fails if the floor changes, so raising it has to be a deliberate decision.

## In-process .NET plugins are trusted code

The analyzers and emitters named in `koine.config` (`analyzers` / `emitters`) are .NET assemblies that
run inside the Koine process. Each plugin folder is loaded into its own **collectible
`AssemblyLoadContext`**, which gives two things:

- **Dependency isolation.** A plugin's own dependencies are resolved from its folder, so two plugins
  can ship different versions of a library that Koine itself does not ship. Anything Koine does ship
  (the framework, `Koine.Compiler` and its own dependencies) always binds to Koine's copy: sharing the
  contract assembly is what makes a plugin's `IModelAnalyzer` or `IEmitterProvider` usable at all.
- **A path to unload.** A host that holds the context can dispose it so the plugin's assemblies can be
  collected. The `koine.config` seams do not do this today: their plugins stay loaded until the process
  exits. Unload is best-effort in any case, because a plugin that leaves a static reference or a
  running thread behind keeps itself loaded.

That is all it gives. **The load context is not a security or resource boundary**, and Koine does not
confine in-process plugins in any other way:

- A plugin runs with the full authority of the Koine process. It can read and write any file the
  process can, open network connections and start processes. Capabilities do not apply to it.
- Nothing bounds its CPU or memory.
- If it throws, Koine catches the exception and skips that plugin. If it **never returns**, nothing
  stops it. .NET cannot abort a running managed thread, so a plugin stuck in a loop hangs the compile
  and, through the language server, the editor session
  ([ADR 0011](https://github.com/Atypical-Consulting/Koine/blob/main/adr/0011-scenario-execution-sandbox.md)).

Only load .NET plugins you trust, as you would any other code you run. Confining untrusted plugin code
is the job of the executable extension tier
([ADR 0025](https://github.com/Atypical-Consulting/Koine/blob/main/adr/0025-executable-extensions-run-as-core-wasm-behind-a-default-deny-abi.md)),
not of the load context.
