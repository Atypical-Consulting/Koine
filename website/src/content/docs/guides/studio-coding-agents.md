---
title: "Coding agents in Studio"
description: "Run a coding agent (Claude Code, Codex, Goose or your own) inside Koine Studio Desktop over the Agent Client Protocol: install, pick, approve, and what each prompt means."
---

The **Assistant** tab in Koine Studio Desktop runs a **coding agent**: a separate program such as
Claude Code, Codex or Goose that Studio starts and talks to over the
[Agent Client Protocol](https://agentclientprotocol.com) (ACP). Studio implements the protocol once,
so any ACP agent works, and it hands every agent Koine's own [MCP server](/Koine/guides/mcp-server/),
so the agent can validate, compile and format `.koi` without being taught anything.

The design is recorded in [ADR 0022](https://github.com/Atypical-Consulting/Koine/blob/main/adr/0022-studio-hosts-coding-agents-over-acp-on-desktop.md)
(ACP on desktop) and [ADR 0027](https://github.com/Atypical-Consulting/Koine/blob/main/adr/0027-acp-agent-commands-run-only-with-host-pinned-consent.md)
(consent and confinement).

## Desktop only

The assistant exists only in the desktop app. The web edition has no Assistant tab.

The reason is the transport. ACP's only stable transport is **stdio**: the editor starts the agent as
a child process and exchanges JSON-RPC messages over its standard input and output. A browser tab
cannot start a process, so it cannot host an agent. The web edition also no longer carries LLM SDKs
or stores API keys in the browser. If ACP's HTTP transport, still a draft, becomes stable, this can be
revisited.

## Install an agent

Studio ships three pre-configured entries. Picking one installs nothing: each is a command Studio runs
from your `PATH`, and you install what it needs yourself.

| Entry | Command Studio runs | What you need |
| --- | --- | --- |
| **Claude Code** (default) | `npx --yes @agentclientprotocol/claude-agent-acp@0.115.0` | Node.js (for `npx`). The first launch downloads the package. A Claude account or API key, used the way Claude Code normally authenticates. |
| **Codex** | `npx --yes @agentclientprotocol/codex-acp@2.13.0` | Node.js (for `npx`). An OpenAI account or API key, used the way Codex normally authenticates. |
| **Goose (local model via LM Studio)** | `goose acp`, with `GOOSE_PROVIDER=openai` and `OPENAI_HOST=http://localhost:1234` | The Goose CLI on `PATH`, and [LM Studio](https://lmstudio.ai) serving a model on port 1234. Nothing leaves your machine. |

A few things to know:

- **Package versions are pinned.** A floating package name would let an approval cover whatever npm
  serves on the day. When a Studio update moves a pinned version, the command changes, so Studio asks
  for consent again.
- **Studio does not pass its own environment to the agent.** The agent gets a short list of basics
  (`PATH`, `HOME`, `USER`, `SHELL`, temp dirs, locale, `TERM`, and on Windows the system variables)
  plus the `env` of its entry, nothing else. An `ANTHROPIC_API_KEY` exported in your shell does not
  reach the agent. Log in with the agent's own CLI (its credentials live in your home folder), or add
  a [custom agent](#custom-agents) that sets the key.
- **LM Studio is not an agent.** It is an inference server. Goose is the agent; it uses LM Studio as
  its model backend. Goose's own configuration picks the model.

## Pick an agent

Open **Settings → Assistant**. The section has two separate groups:

- **Coding agent** — the agent the Assistant tab runs, and the list of **approved agents**. Your own
  entries appear in the picker with a "(custom)" suffix.
- **Inline completions** — the ghost-text toggle and the endpoint it calls (provider, base URL, API
  key, model, temperature). This endpoint feeds only the editor's inline completions; the chat never
  uses it. See [Inline completions](/Koine/guides/assistant-local-llm/).

Then open a folder (**Open Folder**) and send a message in the **Assistant** tab. The agent starts on
the first message, in the opened folder, and stays running for the following turns. It is restarted
only when you pick another agent, open another folder, or the agent exits. Without an opened folder
there is nothing to start the agent in, and the panel says so.

## The prompts you will see

Two different things ask for your approval: the host's launch consent, before the agent process
starts, and the in-panel permission prompts, while it works.

### 1. Launch consent (native dialog)

Before Studio starts an agent command for the first time in a workspace, the desktop host shows a
**native dialog**. It shows:

- the full command line, with the executable path the host resolved it to;
- the working directory (the opened folder);
- the environment the entry declares. Values whose names look like credentials (`KEY`, `TOKEN`,
  `SECRET`, `PASS`, `PWD`, `PAT`, `AUTH`, `CREDENTIAL`) are masked to their last four characters.
  Variables that change which code runs or where packages come from (`NODE_OPTIONS`, `LD_PRELOAD`,
  `DYLD_*`, `PATH`, `npm_config_*`, `PIP_INDEX_URL`, …) are never masked and carry a warning;
- the entry's label and source, marked as the caller's own words.

The buttons are **Deny** (the default), **Allow once** and **Always allow**. Closing the dialog denies.

**Always allow** pins that exact launch: the command, the resolved executable, the arguments, every
env name and value, and the workspace folder. Any change, such as a new package version, a rotated
API key, a different binary earlier on `PATH` or another folder, asks again. The dialog runs in the
host process, so nothing in the web view can answer it or add an approval.

**Settings → Assistant → Approved agents** lists the launches you allowed with Always allow. Each row
shows the label, the program, the folder and a short fingerprint. **Revoke** removes the approval, and
Studio asks again at the next start. Approvals can only be added through the dialog.

### 2. Permission prompts (in the panel)

While the agent works it may ask before running a tool (ACP `session/request_permission`). Studio
shows the request in the panel with the agent's own options, verbatim. An "always allow" answer is
remembered for that tool kind **for the current session only**; it is never saved. Stopping the turn,
starting a new session or closing the panel answers any open prompt "cancelled". Studio never answers
"allow" for you.

The agent can also ask Studio to run a command in a terminal (ACP `terminal/create`). Studio asks
about **every one** of these in the panel: the command line, where it runs and which env names it
sets, with **Run** and **Deny** only. Env values stay hidden, except a variable that changes which code
runs (`NODE_OPTIONS`, `LD_PRELOAD`, `PATH`, …): it is shown with its value and marked
`(code-loading)`. This answer is never remembered, and dismissing the prompt or
stopping the turn denies it. Studio asks itself because an agent is not required to ask before it
creates a terminal.

### What the prompts do not cover

An agent is a full program running with your account's authority. It reads and writes files and runs
commands with its own tools as well as through Studio. The launch consent is the real decision; after
that, Studio reviews the work the agent routes through it. It is not a sandbox.

What Studio does control:

- **File reads** (`fs/read_text_file`) are confined to the folders you opened in Studio.
- **File writes** (`fs/write_text_file`) never touch the disk. They are staged into the turn's
  **change set**, and you review and apply them, file by file, as with any other change set.
- **Terminals** run without a shell, as described below.

## Terminals

A terminal the agent creates through Studio:

- runs the command directly, **with no shell**: no pipes, redirects or globbing. Studio's integrated
  terminal is a different, interactive thing and is not used;
- resolves the executable on the host's `PATH`, never from the workspace;
- runs in a folder you opened in Studio. A relative working directory resolves inside the agent's
  folder and cannot escape it;
- gets the same short environment as the agent, plus the variables the request sets;
- keeps at most 1 MiB of output, or less if the agent asks for less, dropping the oldest output first;
- is released when the session ends, and killed with its child processes when the agent stops or
  exits.

## Plans, slash commands and modes

These appear only when the agent offers them:

- **Plan.** An agent that shares a plan shows it as a checklist in the current turn, with each step
  marked pending, in progress or completed. Each update replaces the whole list.
- **Slash commands.** Type `/` at the start of the prompt to list the commands the agent advertised.
  Arrow keys move, **Enter** inserts the command, **Escape** closes the list.
- **Modes.** If the agent declares operating modes (for example a plan-only mode), an **Agent mode**
  selector appears beside the prompt. The selection changes once the agent confirms it.

## Conversations and resumption

Each opened folder keeps its own transcript, restored on reload.

Studio also remembers the agent's session id for each folder and agent. When the agent is restarted
(after it exited, after a reload, or when you come back to that folder and agent) and the agent
declares that it can load sessions (ACP `session/load`), Studio resumes that session. The agent replays
the conversation, and the replay replaces the transcript Studio kept, so no turn shows twice. If the
agent cannot load it, Studio starts a new session.

**Clear conversation** clears the transcript, stops the agent and forgets the session, so the next
message starts fresh.

## When the agent does not start

The turn fails with **"The agent could not start: …"** followed by the reason. Common ones:

| Message | Meaning |
| --- | --- |
| `the agent launch was denied in the consent dialog` | You chose Deny or closed the dialog. Send again to be asked again. |
| ``agent command `npx` was not found on PATH`` | The command is not on Studio's `PATH`. On macOS, an app started from the Dock or Finder may not see Homebrew or Node version-manager folders. Use an absolute path as the `command` of a custom agent. |
| `not an opened workspace folder` | The working directory is not a folder you opened in Studio. |
| `it did not answer initialize within 120s` | The command started but never spoke ACP: a wrong command, or an agent waiting for a login on its terminal. The clock starts once the agent process is running, so the time you spend in the consent dialog does not count, and 120 seconds leaves room for a first `npx --yes` download. |

If the agent exits in the middle of a turn, the turn fails with `ACP agent exited with code N` and the
next message starts it again.

## Custom agents

Add your own agents in `settings.json` (the **JSON** view of the Settings page) under `ai.customAgents`.
They are added to the three built-in entries, not instead of them:

```json
{
  "ai": {
    "agent": "my-gemini",
    "customAgents": [
      {
        "id": "my-gemini",
        "label": "Gemini CLI",
        "command": "gemini",
        "args": ["--experimental-acp"],
        "env": [{ "name": "GEMINI_API_KEY", "value": "your-key" }]
      }
    ]
  }
}
```

- `id` and `command` are required. An entry whose `id` repeats a built-in or an earlier entry is
  skipped, so use a new id even when you only want to change a built-in's environment.
- `env` is a list of `{ "name", "value" }` pairs, passed in that order.
- **Secrets are not kept in `settings.json`.** On save, a value whose name looks like a credential
  (`KEY`, `TOKEN`, `SECRET`, `PASS`, …) is moved to Studio's encrypted secret store (AES-GCM, with a
  key that cannot be exported, in the app's IndexedDB) and the entry is saved with that value
  blank. A blank credential value means "keep the stored secret". To change it, type the new value; to
  delete it, remove the row or the agent.
- The stored secret belongs to the agent's `id` and the variable's name. Renaming either one leaves the
  value blank and deletes the old stored secret, so **re-enter the value after renaming**.
- The secret is part of the launch, so the consent dialog shows it (masked), and changing it asks for
  consent again.
- Variables that change which code runs (`NODE_OPTIONS`, `LD_PRELOAD`, `PATH`, package-index
  overrides, …) are flagged in the consent dialog, never masked. Today custom agents come only from
  your own `settings.json`; there is no registry import yet. The check that will refuse an imported
  entry setting one of these variables is ready for it.

Studio never reads agent entries from a workspace: opening a folder never launches, imports or
registers an agent.

## See also

- [Inline completions](/Koine/guides/assistant-local-llm/) — the ghost-text endpoint, configured apart
  from the agent.
- [MCP server](/Koine/guides/mcp-server/) — the Koine tools every agent receives.
- [Koine Studio](/Koine/guides/koine-studio/) — the IDE itself.
