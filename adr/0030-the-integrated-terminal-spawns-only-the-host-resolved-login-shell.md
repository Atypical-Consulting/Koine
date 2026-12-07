---
id: 0030
title: The integrated terminal spawns only the host-resolved login shell, in an opened root, with a scrubbed environment
status: proposed
date: 2026-12-07
tags: [studio, security, tauri]
links: [{type: relates-to, target: 0026}, {type: relates-to, target: 0027}]
---

# The integrated terminal spawns only the host-resolved login shell, in an opened root, with a scrubbed environment

## Context and Problem Statement

Studio's desktop host brokers the integrated terminal through two Tauri commands: `pty_start`
spawns a shell into a PTY, and `pty_write` sends keystrokes into it (`src-tauri/src/lib.rs`).
`pty_start` took a `cwd` and a `shell_args` list from the webview and used both verbatim. So a
script that had taken over the webview could start the shell as `zsh -c '<anything>'`, or with a
script path or an `--rcfile`, in any directory, and the shell inherited Studio's whole environment
(`GITHUB_TOKEN`, `LD_PRELOAD`, `BASH_ENV`, …). That bypasses both the opened-roots registry of
[ADR 0026](0026-host-side-registry-of-opened-workspace-roots.md) and the consent and environment
rules [ADR 0027](0027-acp-agent-commands-run-only-with-host-pinned-consent.md) sets for agent
launches. ADR 0027 named the gap itself: closing XSS-to-execution "needs its own decision about the
terminal broker" (issue #2082).

## Considered Options

* **A. Bound what `pty_start` accepts from the webview.** The host resolves the program, the args
  are an allowlist of startup flags, the `cwd` goes through `roots::require_opened`, and the
  environment is scrubbed with ADR 0027's pass-through list.
* **B. A host-side consent prompt for every terminal start.** The user clicks through a native
  dialog each time the panel opens a shell.
* **C. Leave it as an unrestricted user shell by design** (the previous stance).

## Decision Outcome

Chosen option: **A**, because it removes the launch-time vector (choosing *what* runs, *where*, and
*with which ambient secrets*) without adding friction to the terminal's everyday use.

We will:

* resolve the shell in the host only: `$SHELL` (absolute paths only, so it never resolves against
  the workspace), then the password-database login shell, then `/bin/sh`; `cmd` on Windows. No IPC
  parameter names an executable;
* accept only the flags in `ALLOWED_SHELL_ARGS` (`-l`, `--login`, `-i`, `--interactive`, `-il`,
  `-li`, `--noprofile`, `--norc`) in the `terminal.shellArgs` override (#467), and refuse the start
  on anything else;
* check a given `cwd` with `roots::require_opened`. With no `cwd` the shell starts in the user's home;
* clear the child's environment and pass through ADR 0027's list, through the shared
  `env_scrub::scrub_env` helper that agent launches (#1970) use too, plus a short terminal-only
  list (`TERMINAL_EXTRA_ENV`) an interactive session needs and a login profile seldom re-exports:
  `SSH_AUTH_SOCK`, the display/session-bus variables, `COLORTERM`, and Windows' user, profile and
  PowerShell module variables. None of them loads code or carries a secret value.

## Consequences

* Good: a compromised webview can no longer launch a one-shot hidden command through `pty_start`, a
  shell in a folder the user never opened, or a child carrying Studio's ambient credentials or
  code-loading variables.
* Good: one scrub helper for every webview-requested spawn, so the terminal and agents cannot drift.
* Bad: a `terminal.shellArgs` value outside the allowlist that used to work (`-o vi`,
  `--rcfile …`) now fails with "failed to start shell"; the settings hint lists the accepted flags.
* Bad, accepted: the terminal keeps `SSH_AUTH_SOCK`, so a script typing into an open terminal can
  use the user's ssh-agent. It could do that through `pty_write` anyway, and dropping it breaks
  `git push` over ssh for everyone.
* Bad, accepted: once the terminal is open, `pty_write` still types into a real interactive shell.
  That is what a terminal is. A script that controls the webview can type commands into it, so this
  decision narrows XSS-to-execution rather than closing it. Closing it would need option B per
  keystroke batch, which defeats the terminal. The webview's CSP and the extension model remain the
  defence against getting script into the webview in the first place.
* Neutral: a login shell still sources the user's profile, so variables the user sets there come
  back. Scrubbing only stops Studio's *own* environment leaking; it is not a sandbox.
