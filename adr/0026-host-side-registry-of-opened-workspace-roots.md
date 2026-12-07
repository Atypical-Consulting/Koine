---
id: 0026
title: Studio's host verifies workspace roots against a registry of folders the user opened
status: proposed
date: 2026-12-07
tags: [security, studio]
links: [{type: relates-to, target: 0021}]
---

# Studio's host verifies workspace roots against a registry of folders the user opened

## Context and Problem Statement

Koine Studio's Tauri host contains every explorer token and relative path within a root (ADR 0021,
#1942, #1957). But until #2058 the host took the root *itself* from the webview: `create_file(folder, …)`,
`delete_entry(root, …)`, `git_discard(dir, …)` and the rest trusted the folder string they were sent. A
compromised or buggy webview that forges the root (`/`) walks past every containment check below it.
How does the host decide which folders are workspaces?

## Considered Options

* A host-side registry of folders the user actually opened, checked by every workspace and git command.
* Opaque root handles minted by the host and passed back by the webview instead of paths.
* Keep trusting the webview's root.

## Decision Outcome

Chosen option: **a host-side registry** (`tooling/koine-studio/src-tauri/src/roots.rs`). A folder
becomes a root only by a path the webview cannot forge: the native folder dialog, which the host
opens itself (`pick_folder`); the host's own workspace locations (`<documentDir>/Koine`, plus the
legacy `<appData>` roots); picks persisted from earlier sessions; and, once, on the first launch that
finds no store, the frontend's existing Recents. Every workspace command and the shared git runner
call `roots::require_opened(dir)`, which accepts the folder when it is a registered root or resolves
under one through the containment primitive's canonical-root overload (#1962), so a symlink inside a
root does not open its target. Handles were rejected because every frontend token is a path today
(identity, Recents, session restore), so the change would be far wider for the same guarantee.

### Consequences

* Good, because a forged root is refused before any filesystem access.
* Good, because the registry reuses ADR 0021's single primitive rather than adding a second
  containment check.
* Good, because the raw-path sinks `read_text_file` / `write_text_file` / `write_bytes` are bounded
  too (#2076): a path must resolve under an opened root, or be the exact path the user picked in the
  host's own native save dialog (`pick_save_path`, a one-shot grant). A file directly inside the
  host's config folder, the registry store included, is refused either way.
* Bad, because the one-time Recents adoption trusts the webview once, on the first launch after the
  upgrade.
