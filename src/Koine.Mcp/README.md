# Koine.Mcp

A [Model Context Protocol](https://modelcontextprotocol.io) server for
[Koine](https://github.com/Atypical-Consulting/Koine), the DSL for Domain-Driven Design. It lets an AI agent
validate, compile and format `.koi` models and read the language reference, so the agent can author a
complete domain.

## Install

```bash
dotnet tool install --global Koine.Mcp
```

This installs the `koine-mcp` command. The same server is also available as `koine mcp` in
[`Koine.Cli`](https://www.nuget.org/packages/Koine.Cli).

## Run it

**stdio** (default), for an editor or agent that spawns the server as a child process:

```bash
koine-mcp
```

Example client entry:

```json
{ "mcpServers": { "koine": { "command": "koine-mcp" } } }
```

**HTTP** (Streamable HTTP/SSE), for any client that connects by URL:

```bash
koine-mcp --http --port 5080
```

`--host` sets the bind address (default `127.0.0.1`, loopback only) and `--port` the port (default: an
OS-assigned one).

## Tools

| Tool | Purpose |
|---|---|
| `koine_validate` | Parse and validate `.koi` files; returns diagnostics |
| `koine_compile` | Compile to a target (`csharp`, `typescript`, `python`, `php`, `rust`, `java`, `kotlin`, `glossary`, `docs`, `asyncapi`, `openapi`) |
| `koine_format` | Format `.koi` source canonically |
| `koine_coverage` | Report which declared types a target emits |
| `koine_reference` | The language reference, optionally narrowed to a topic |
| `koine_examples` | Example models; omit the name to list them |

## Links

- Documentation: https://atypical-consulting.github.io/Koine/
- Source and issues: https://github.com/Atypical-Consulting/Koine

Licensed under Apache-2.0.
