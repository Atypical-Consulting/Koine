---
id: 0027
title: ACP agent commands run only with host-side consent pinned to the exact launch
status: proposed
date: 2026-12-07
tags: [studio, ai, tauri, acp, security]
links:
  - type: relates-to
    target: 0022
  - type: relates-to
    target: 0021
  - type: relates-to
    target: 0026
  - type: relates-to
    target: 0020
  - type: relates-to
    target: 0025
---

# ACP agent commands run only with host-side consent pinned to the exact launch

## Context and Problem Statement

[ADR 0022](0022-studio-hosts-coding-agents-over-acp-on-desktop.md) made Studio Desktop host coding
agents over the Agent Client Protocol, and #1972 shipped the broker. That ADR said the agent registry
is "user-extensible" and that three agents ship as defaults. It did not say **who may put a command in
the registry, or what the host checks before it runs one.** #1970 Task 7 (the registry) is where that
question becomes real, so it has to be answered first.

Today the host runs whatever the webview sends:

* `acp_start` (`tooling/koine-studio/src-tauri/src/acp.rs`) deserializes an `AgentSpec { command,
  args, env, cwd }` straight off the IPC call. `AgentSpec::validate` refuses only a blank command.
  The frontend passes the spec through unchanged (`TauriAcpTransport.start` in
  `tooling/koine-studio/src/host/tauri.ts`).
* `spawn_agent` gives the child the **whole inherited host environment** and then *adds* `spec.env`
  on top. Nothing is cleared, so every token in Studio's own environment (`GITHUB_TOKEN`,
  `AWS_*`, a shell-exported `ANTHROPIC_API_KEY`) reaches the agent. A caller-chosen `NODE_OPTIONS`
  or `LD_PRELOAD` reaches it too.
* `spec.cwd` goes straight to `Command::current_dir`. `None` inherits the host process's own
  working directory, which for a GUI-launched macOS app is typically `/`. It is not checked against
  the opened-roots registry that [ADR 0026](0026-host-side-registry-of-opened-workspace-roots.md)
  added (`src-tauri/src/roots.rs`, `roots::require_opened`), which every workspace command now
  calls. The ADR 0021 build gate does not see this parameter either: its Rust half scans
  `HOST_SOURCE = include_str!("lib.rs")` (`src-tauri/src/paths.rs`), and the spec is declared in
  `acp.rs`.
* On Windows, `program_command` routes every agent through `cmd /C <program>` so that `npx.cmd`
  resolves. Two things follow. First, Rust's fix for CVE-2024-24576 only escapes arguments when the
  spawned program is itself a batch file. Here the program is `cmd`, so `args` reach cmd's parser and
  `&`, `|`, `>` and `^` mean what cmd says they mean. Second, cmd resolves a bare program name in the
  **current directory before `PATH`**. With `cwd` set to a cloned repository, a `npx.cmd` committed
  to that repository runs instead of the real one.
* The client answers every `session/request_permission` with `cancelled`
  (`tooling/koine-studio/src/acp/client.ts`) and advertises `fs` and `terminal` as unsupported,
  pending #1970 Tasks 5, 6 and 10.

Three facts about where a spec could come from shape the answer:

1. **The webview's settings are not host-protected.** The settings blob is `localStorage`
   (`src/settings/persistence.ts`). Any script running in the webview can rewrite it. "The registry
   is only writable through Settings" is therefore a UI convention, not something the host enforces.
2. **No repository file configures Studio today.** Per-workspace overrides are four keys
   (`WORKSPACE_SCOPED_KEYS` in `src/settings/settingsStore.ts`), kept in `localStorage` under a
   workspace hash, not read from the repository. Nothing yet lets a cloned repo ship an agent
   entry. That makes this the moment to decide whether it ever may.
3. **The webview can already run commands.** `pty_start` spawns the user's login shell and
   `pty_write` sends keystrokes into it (`src-tauri/src/lib.rs`). The ADR 0021 allowlist row for
   `pty_start` calls the terminal "an unrestricted user shell by design". So a script that has taken
   over the webview can already run commands through the terminal, and no gate on `acp_start` changes
   that alone. #1973 framed the risk as XSS turning into code execution through `acp_start`. The real
   gap is narrower, and it is the one this ADR closes: **configuration-borne execution.** That means a
   registry entry, a future repo file, or tampered settings that persist and launch an agent with an
   attacker-chosen environment, with no human in the loop. It also means the host leaking its own
   ambient secrets to every agent it starts.

There is one more fact about ACP itself. **An agent is a full process with the user's authority.** A
coding agent reads and writes files and runs commands with its own tools. `session/request_permission`
is the agent asking politely before it does so. It is not a boundary. Studio's own client methods
(`fs/*`, `terminal/*`) only cover what the agent chooses to route through Studio. So the decision that
matters is the one made **before** the process starts. After that, Studio is a reviewer of the work
the agent hands it, not a jailer. ADR 0011 and ADR 0012 sandbox emitted scenario code. That tool does
not fit here: a sandbox tight enough to matter would stop the agent from doing its job.

## Considered Options

* **A — Registry-id only.** `acp_start` takes an entry id, and the host resolves the spec from the
  registry. The webview can no longer name a program in the call.
* **B — Host-side consent, pinned to a fingerprint of the exact launch.** Before spawning, the Rust
  host checks a fingerprint of the canonical launch against a pin store that only the host writes.
  If no pin matches, the host shows a native dialog naming the exact command line. Any change to the
  launch means a new prompt.
* **C — Allowlist by resolved executable path.** The host spawns only executables on a fixed list.
* **D — Explicit acceptance.** The user configures their agent the way they configure their shell,
  and that is the whole boundary. Record it and add no guard.
* **E — Sandbox the agent child** with the OS confinement ADR 0012 uses for scenarios.

**A — Registry-id only.**
* Good: the call itself can no longer carry an arbitrary command line.
* Bad: the registry lives in webview-writable `localStorage`, so a compromised webview edits the
  entry and then passes its id. That only moves the attack.
* Bad: moving the registry into the host to fix that duplicates the settings store and its
  migrations in Rust, for a guard that still never involves the user.

**B — Host-side consent, pinned.**
* Good: it survives a compromised webview. The dialog and the pin store are both on the host side,
  so the webview cannot answer one or write the other.
* Good: the user sees the exact command line once and is never asked again until it changes. A
  changed `args`, environment, executable or workspace root is a different fingerprint and a new
  prompt.
* Good: it is the same boundary whatever the source (built-in, typed, registry, repository). The host
  cannot verify where a spec came from anyway, because the webview says so, and B does not need it to.
* Bad: it is an extra prompt the first time, and again after a default agent is upgraded to a new
  version or an API key is rotated.
* Bad: a user who clicks "Allow" without reading has been given information, not protection. The
  dialog's layout has to make reading easy (see the Decision Outcome).

**C — Allowlist by resolved executable path.**
* Good: simple to check, and refusal is the default.
* Bad: two of the three defaults ADR 0022 ships (point 5) run as `npx`, so the allowlist would
  contain `npx`, and that says nothing about which package runs.
* Bad: every new agent needs a code change. That contradicts ADR 0022's "adding an agent becomes a
  configuration row".

**D — Explicit acceptance.**
* Good: costs nothing, and it is honest that an agent the user chose runs with the user's authority.
* Bad: it leaves a registry entry, a future repo file or tampered settings free to run on their own.
  Configuration-borne execution is exactly what an editor must not allow, which is why VS Code has
  Workspace Trust.
* Bad: it keeps the ambient-secret leak, because it gives no reason to scrub the environment.

**E — Sandbox the agent child.**
* Good: it would be a real boundary against a malicious agent.
* Bad: a coding agent's job is to read and write the workspace and run builds. Any confinement
  tight enough to matter breaks it.
* Bad: ADR 0012's confinement is best-effort per platform even for a known child. An arbitrary
  third-party agent and its own subprocesses (npm, git, compilers) are far harder to confine.

## Decision Outcome

Chosen option: **"B — host-side consent, pinned to a fingerprint of the exact launch"**, together with
the confinement rules below. It is the only option that puts a person in front of every first launch
in a place the webview cannot fake. It also keeps ADR 0022's "an agent is a configuration row". A, C
and D each fail one of those two tests, and E fails the agent's purpose. As
[ADR 0021](0021-one-path-containment-primitive-per-host.md) did for paths, we fix the mechanism once,
in the host, rather than at each call site.

### 1. Who may register an agent command

| Source | May it register? | May it run without a prompt? |
|---|---|---|
| **Built-in default** (compiled into Studio) | Yes, as a seed in the user's registry | No. The first launch prompts like any other. |
| **User-typed** in Settings | Yes | No. The first launch prompts. |
| **Remote registry entry** | Only when the user picks "Add". It is then copied into the user's registry with its provenance. | No, never. The first launch prompts and shows the provenance. |
| **Repository file** (for example a future `.koine/agents.json`) | Not read in v1. If added later, only as a suggestion the user imports, same as a registry entry. | No, never. Opening a folder never launches, imports or registers an agent. |

We will:

* Treat **every** source as untrusted until the host has a matching pin. The host cannot tell the
  sources apart: the registry lives in webview-writable `localStorage`, and any "source" field is
  whatever the webview sends. So the source is **never an input to a host decision**. The dialog may
  show it, labelled as the caller's claim. Any rule in the table that depends on the source (for
  example the import refusals in rules 3 and 5) is frontend hygiene that keeps an honest UI honest.
  It is not a boundary. The boundary is the host dialog, which shows and flags the same things
  whatever the label claims.
* Never read agent entries from the workspace in v1, and add no workspace-scoped agent setting to
  `WORKSPACE_SCOPED_KEYS`. A later change that adds a repository agent file needs its own ADR. That
  ADR must keep "import is an explicit user act, and the import goes through the consent dialog".
* Ship the built-in defaults with **version-pinned** package names (`npx
  @zed-industries/claude-code-acp@<version>`, not a floating name). Without a version, a pin approves
  whatever npm serves on the day of the launch. With one, upgrading Studio changes the fingerprint
  and prompts again, which is the honest signal.

### 2. How consent is captured and pinned

We will:

* Compute a **launch fingerprint** in the Rust host from a canonical encoding of:
  * `command`;
  * the absolute executable path the host resolved `command` to (rule 3), which is the path that
    actually runs. A shadowing binary earlier on `PATH` therefore prompts again;
  * `args` in order;
  * every `env` entry's name **and value**, in the order given. Order is kept because the list may
    repeat a name and the last one wins, so a reordering can change what the agent sees;
  * the canonical workspace root used as `cwd`. A pin covers **one agent in one workspace**, so
    approving an agent in one repository does not let it start silently in another. That is the
    same unit VS Code's Workspace Trust uses.

  The fingerprint is a **keyed digest** (HMAC-SHA-256) of that encoding, never the encoding itself.
  The key is a random per-install secret the host generates with `getrandom`, already a dependency,
  and keeps outside the pin file. A plain hash would let anyone who copies the pin file test guesses
  at a low-entropy secret env value offline. Storing the encoding itself would make the pin store a
  second plaintext copy of those secrets. The executable's *content* is deliberately left out:
  hashing it would prompt again on every `brew upgrade`, and for `npx` it would hash the launcher,
  not the agent.
* Keep pins in a host-owned file under the app config directory (Tauri's `app_config_dir()`, for
  example `acp-consent.json`). **No IPC command writes a pin.** A read-only listing for Settings and a
  revoke command that only deletes pins are allowed, because deleting a pin can only remove authority.
* In `acp_start`, before spawning: look up the fingerprint. If no pin matches, show a **native
  dialog from the host** through `rfd`, the dialog library `tauri-plugin-dialog` wraps (the plugin's
  wrapper reports a closed three-button dialog as a click on its third button, so it cannot make Deny
  both the default and the close answer). The dialog offers **Deny** (the default button), **Allow
  once** and **Always allow**; closing it denies. Only "Always allow" writes the pin. A denial refuses the spawn with an error that names the reason. The webview
  never learns how to skip the prompt, because no input it can send affects it.
* Lay the dialog out for reading, not for clicking:
  * The full command line comes first, exactly as it will run, with the resolved executable path.
  * The working directory comes next.
  * Then the env entries. Values whose names look like credentials (`*KEY*`, `*TOKEN*`, `*SECRET*`,
    `*PASS*`, `*PWD*`, `*PAT*`, `*AUTH*`, `*CREDENTIAL*`) are masked to their last four characters.
    So is the userinfo part of any URL-shaped value (`postgres://user:pass@…`).
  * **Code-loading variables are never masked, and are flagged.** These are variables that change
    which code runs or where a package runner fetches it from:
    * loader and interpreter hooks: `NODE_OPTIONS`, `NODE_PATH`, `LD_PRELOAD`, `LD_LIBRARY_PATH`,
      `DYLD_*`, `PYTHONPATH`, `PYTHONHOME`, `PYTHONSTARTUP`, `RUBYOPT`, `PERL5OPT`, `BASH_ENV`,
      `JAVA_TOOL_OPTIONS`, `DOTNET_STARTUP_HOOKS`, `PATH`;
    * package index and registry overrides: `npm_config_*` / `NPM_CONFIG_*`, `PIP_INDEX_URL`,
      `PIP_EXTRA_INDEX_URL`, `UV_INDEX_URL`, `UV_EXTRA_INDEX_URL`, `UV_DEFAULT_INDEX`.

    The second group matters because a pinned `npx pkg@1.2.3` with `npm_config_registry` pointing
    elsewhere fetches whatever that registry serves under that version (see rule 5).
  * The entry's label and claimed source are shown second, marked as the caller's own words, because
    the label is exactly the text an attacker would write.
* Keep secret env values in the existing encrypted secret store (`src/ai/secrets.ts`, behind
  `src/settings/secrets.ts`), never in the plaintext settings blob. That is the rule `aiApiKey`
  already follows. For a custom agent's `env`, see the 2026-12-07 amendment below.

### 3. What the agent process may touch

We will:

* **Confine `cwd` to an opened root that the host has verified.** `cwd` is required. A missing `cwd`
  is refused, and the host's own directory is never used as a fallback. `acp_start` passes it to
  `roots::require_opened` (ADR 0026, `src-tauri/src/roots.rs`), the same check every workspace
  command already makes. It never calls `register_opened`, which *adds* a root. A root the caller
  only claims is refused. Studio passes the same root as ACP's `session/new` `cwd`. This is about
  where the agent starts and where relative paths resolve. It is **not** containment: the agent can
  still `cd ..`, as option E concedes.
* **Resolve the executable in the host, never in the workspace.** The host resolves `command` to an
  absolute path itself, searching the scrubbed `PATH` (and `PATHEXT` on Windows), and **never the
  working directory**. It then spawns that absolute path. That path is what the fingerprint
  records, so what the user approved is what runs. On Windows a `.cmd`/`.bat` target still needs
  `cmd /C`, so the host passes it the absolute path and sets `NoDefaultCurrentDirectoryInExePath=1`
  for the child. Without this, a cloned repository could commit an `npx.cmd` and have it run under
  an existing pin, which would break rule 1's promise that opening a folder never launches anything.
* **Scrub the environment.** Call `env_clear()`, then pass through only what an agent needs to run:
  * on all platforms: `PATH`, `HOME`, `USER`, `LOGNAME`, `SHELL`, `TMPDIR`/`TEMP`/`TMP`, `LANG`,
    `LC_*`, `TERM`;
  * on Windows: `SystemRoot`, `SystemDrive`, `ComSpec`, `PATHEXT`, `USERPROFILE`, `APPDATA`,
    `LOCALAPPDATA`, `ProgramData`, `ProgramFiles*`, `WINDIR`, `NUMBER_OF_PROCESSORS`,
    `PROCESSOR_ARCHITECTURE`.

  Then add the entry's own `env`, which the consent pin covers. Nothing else from Studio's process
  environment reaches the agent. An agent that needs a credential gets it because the user put it in
  that entry and approved it, not because Studio happened to inherit it. The agent can still read
  `~/.aws/credentials` from disk. Scrubbing stops Studio's *ambient* authority leaking. It is not a
  sandbox.
* **Flag code-loading variables in every entry, whatever its claimed source.** The host flags the
  rule 2 list in the dialog for every spec. The frontend's registry import additionally refuses
  registry and repository entries that set them. As rule 1 says, that refusal is hygiene: a
  compromised webview can relabel an entry, and the host dialog is what still catches it.
* **Refuse cmd metacharacters on Windows.** Whenever a launch goes through `cmd /C` (a `.cmd`/`.bat`
  target), refuse any `command` or `arg` containing `&`, `|`, `<`, `>`, `^`, `%` or a newline,
  before spawning.
* **Bring `acp.rs` under the ADR 0021 build gate.** Extend the scan, or add an allowlist row that
  names `AgentSpec.cwd` and its root check, so that the next path parameter in that file cannot
  arrive unnoticed.

### 4. ACP permission requests and how they map to user prompts

These rules hold because the agent already has full process authority (see Context). They are about
reviewing work and stopping Studio's own authority leaking. They are not a boundary against the agent.

| ACP request | What Studio does | Prompt |
|---|---|---|
| `session/request_permission` | Shows the agent's options verbatim, with their kind (`allow_once`, `allow_always`, `reject_once`, `reject_always`), in the #1970 Task 5 prompt. `allow_always` is remembered **for that session only**. It is never persisted and never written to the host pin store. Closing the panel, cancelling the turn or the session ending resolves an open prompt as `cancelled`. Studio never answers "allow" on its own. | Yes, every time unless the session already holds an allow-always answer for that tool kind |
| `fs/read_text_file` | Reads only inside the session's verified root, resolved through `contained_path` against that root. A path outside it gets a JSON-RPC error. It must go through a root-plus-relative command, never `read_text_file`, which is the uncontained, dialog-chosen path in the ADR 0021 allowlist. | No |
| `fs/write_text_file` | **Never writes.** It stages into the per-turn `EditSession`, and the `ChangeSetPanel` Apply is the user's decision, as ADR 0022 decided. A path outside the root is refused before staging. It must never go through `write_text_file`. | Yes, through the change-set review |
| `terminal/create` and the other `terminal/*` methods | Runs the requested command with no shell. It does **not** go through `pty_start`, which spawns the user's interactive login shell (bounded by [ADR 0030](0030-the-integrated-terminal-spawns-only-the-host-resolved-login-shell.md)), and it does not go through `program_command`. It uses the agent's own rule 3 launch path: host-side absolute resolution that never searches the workspace, the scrubbed environment, the Windows metacharacter refusal for a `.cmd` target, and a `cwd` that `roots::require_opened` accepts. A relative `cwd` resolves under the agent's root through `contained_path`. Output is bounded (1 MiB, or the request's `outputByteLimit` if smaller) and truncated from the start. The command runs in its own process group, so a kill reaches its children (Unix). Terminals are released when the session ends, and the host kills and releases them all when the agent stops or exits. Terminals are never pinned. | Yes, every `terminal/create` (amended 2026-12-07, see below): the full command line, its working directory and the names of any env it sets (a code-loading variable with its value, flagged), with **Run** and **Deny** only. Never remembered; anything but Run refuses. |

### 5. How a registry entry is verified, and the threat model

The threats for a remote registry:

* **T1:** the registry lists a malicious or typosquatted agent.
* **T2:** the registry host is compromised, or someone intercepts the fetch.
* **T3:** an agent's upstream package is compromised after it was listed.
* **T4:** a compromised webview passes off its own entry as a registry entry.

A signature on registry entries addresses only T2. It proves that the registry operator listed the
entry, and the operator listing it is exactly what T1 and T3 are not about. Koine runs no signing
infrastructure of its own to anchor such a signature.

We will, in v1:

* Fetch the registry over HTTPS only, from one URL set in Settings. Its entries are **suggestions**.
  Nothing is installed, registered or run until the user picks "Add", and the add still goes through
  rule 2's dialog, which shows the registry URL as the claimed provenance. That covers T4: whatever
  the webview claims about the source, the host dialog shows the real command line, the resolved
  executable, the environment with code-loading variables flagged, and the workspace.
* **Verify no signature**, and say so in the dialog ("listed by <registry>, not verified").
* Refuse to import a registry entry whose package runner (`npx`, `uvx`, `bunx`, `pnpm dlx`) names a
  package **without an exact version**, or that sets a package index or registry override (rule 2).
  npm and PyPI do not let a published version be republished. So a pinned version fetched from the
  default index bounds T3 to what the user approved, and an upgrade is a new fingerprint and a new
  prompt. Like every import rule, this is frontend hygiene (rule 1). The host dialog flags an index
  override whatever the entry claims to be.
* Revisit this when the registry publishes signed entries or build provenance (for example
  Sigstore attestations). At that point, verify them as defence in depth on top of consent, never
  instead of it.

### Where it is implemented

All of this goes in the Rust host, which is the side that is not compromised in this model. The
frontend is the untrusted side. #1970 Task 7 implements rules 1 to 3 in `acp.rs`, on top of the
ADR 0026 registry that is already on `main`. It should be tested through `acp_start`'s own decision
function. A spec with no matching pin is refused unless the host dialog approves it. A spec whose
`args`, `env`, resolved executable or workspace root changed after pinning is refused again. A
`cwd` that `roots::require_opened` rejects is refused before any dialog. Tasks 5, 6 and 10 implement
rule 4. `acp_start` becomes non-blocking for the IPC thread, so that the native dialog does not wait
on the thread that drives the window.

## Consequences

**Easier.**

* A new agent is still a configuration row. The trust question is answered once, in one dialog,
  whatever the source.
* A cloned repository, a remote registry or a tampered settings blob cannot start a process on its
  own.
* Studio's own environment stops leaking into third-party agents. That is a surface removed, not
  mitigated.
* The pin store gives Settings an honest "agents you have approved" list with a revoke button.

**Harder, and accepted.**

* The first launch of every agent in every workspace prompts. So does the first launch after a
  default agent's version bump, after an API key rotation, or after a `PATH` change that resolves to
  a different binary.
* An agent that relied on an inherited variable (a corporate proxy's `HTTPS_PROXY`, a custom
  `NODE_EXTRA_CA_CERTS`) now needs it declared in its entry. That is friction, and it is the price of
  "declared and approved, never inherited".
* Windows users cannot pass cmd metacharacters to an agent that launches through a `.cmd` shim.
* `acp_start` has to stop being a synchronous command, because of the dialog.

**Not solved here, and named so that nobody reads more into this ADR than it gives.**

* A script that takes over the Studio webview can still run commands through `pty_start` plus
  `pty_write`. This ADR closes configuration-borne launches and ambient-secret leaks. It does not
  close XSS-to-execution, which needs its own decision about the terminal broker.
* A user who approves a malicious command has approved it. Consent gives the user information. It
  is not a sandbox, and option E records why there is none.
* Registry entries are unsigned in v1. The dialog says so.

## Amendments

**2026-12-07, amended with #2229 (status left `proposed` for the owner to decide).** Rules 1 to 3 shipped as written (#1970). Rule 4 and the
secret-storage line in rule 2 were settled while implementing them, and the text above is updated to
match:

* **Rule 4, `terminal/create` now has its own prompt.** The first draft relied on the agent's own
  `session/request_permission` for the tool call. ACP does not require an agent to ask before it calls
  `terminal/create`, so that prompt cannot be relied on. Studio shows a prompt per create
  (`src/acp/client.ts`): the command line, where it runs and which env names it sets, with Run and
  Deny. Env values stay hidden except a code-loading variable's, which is shown and flagged, as the
  consent dialog does (rule 2). No allow-always option is offered, so the session's allow-always memory never answers it, and
  a dismissed prompt, a cancelled turn or a missing handler refuses the create before the host is
  asked. The host side (`acp_terminal_*` in `src-tauri/src/acp.rs`, `prepare_terminal`) applies the
  rule 3 checks, bounds output to 1 MiB or the requested `outputByteLimit`, truncating from the start,
  starts each command in its own process group so a kill reaches its descendants on Unix, and kills
  and releases every terminal of an agent when that agent stops or exits. The frontend also releases
  them at session end (`src/acp/terminalBridge.ts`).
* **Rule 2, custom-agent env secrets.** `ai.customAgents[].env` is part of the plaintext settings blob
  and is shown in `settings.json`. On save, a value whose name looks like a credential (the rule 2
  marker list) moves into the encrypted secret store (AES-GCM with a non-extractable key in
  IndexedDB, `src/ai/secrets.ts`), keyed by agent id and variable name, and the persisted entry keeps
  the value blank. A blank credential value means "use the stored secret"; removing the row or the
  agent deletes it (`src/acp/agentEnvSecrets.ts`). The value is merged back only into the launch
  spec, so it is still part of the fingerprint and a rotated secret prompts again. The key is the
  agent id plus the variable name, so renaming either drops the stored value: the user re-enters it.
* **Rules 3 and 5, import refusal.** No registry import exists yet: custom agents come only from the
  user's own `settings.json`, and the host dialog flags any code-loading variable they set. The
  validator the import will use is ready: `importAgentEntry` (`src/acp/registry.ts`) refuses an entry
  that sets a code-loading variable, using a TypeScript copy of the host's list. As rule 1 says, that
  refusal is hygiene; the host dialog still flags those variables for every launch.
