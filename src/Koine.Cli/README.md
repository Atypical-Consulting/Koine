# Koine.Cli

The `koine` command-line compiler for [Koine](https://github.com/Atypical-Consulting/Koine), a small DSL for
Domain-Driven Design. Write a bounded context's ubiquitous language once in `.koi` files and `koine` emits
idiomatic, self-contained code (C# is the most complete target).

## Install

```bash
dotnet tool install --global Koine.Cli
koine --version
```

Or run it once without installing it:

```bash
dnx Koine.Cli build domain.koi --target csharp --out ./generated
```

## Quick start

```bash
koine init my-domain            # scaffold domain.koi, koine.config and a README
koine build my-domain --target csharp --out ./generated
```

`build` takes a single `.koi` file or a directory. A directory is compiled as one model, so cross-file imports,
context maps and integration events resolve. Without `--out` it only parses and validates.

## Commands

| Command | What it does |
|---|---|
| `build <path>` | Compile a model and optionally emit code |
| `check <path> --baseline <dir>` | Flag breaking changes against a previously published model |
| `fmt <path> [--check]` | Format `.koi` source canonically (`--check` only verifies) |
| `init [dir] [--force]` | Scaffold a starter project |
| `watch <path>` | Rebuild on every `.koi` change (`--clear` clears the console first) |
| `coverage <path>` | Report which declared types a target emits; exits non-zero on gaps |
| `lsp` | Language server over stdio, for editor diagnostics |
| `mcp [--http] [--port N] [--host H]` | MCP server for AI agents, over stdio or HTTP |
| `collab-relay [--host H] [--port N] [--cert PFX] [--allowed-host H] [--allowed-origin O]` | WebSocket relay a Koine Studio browser tab collaborates through (set Studio's `collab.relayUrl` to the printed `ws(s)://…/collab` URL; a non-loopback bind needs `--cert`) |

Common `build` options: `--target` (`csharp` by default, plus `typescript`, `python`, `php`, `rust`, `glossary`,
`docs`, `asyncapi`, `openapi`), `--out`, `--glossary <file>`, `--docs <dir>`, `--config <file>`,
`--warnings-as-errors`, `--source-maps`, `--reference-only`, and for C# `--layers domain,application,infrastructure,api`.
Run `koine <command> --help` for the full list.

## Links

- Documentation: https://atypical-consulting.github.io/Koine/
- Source and issues: https://github.com/Atypical-Consulting/Koine

Licensed under Apache-2.0.
