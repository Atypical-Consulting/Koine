---
title: "Installing and managing extensions"
description: "Browse, install, enable, disable, update and uninstall Koine extensions from Studio or the koine ext CLI, and what the capability disclosure means before you install."
---

:::note
This is **Stage 3** of Koine's extension system ([#1941](https://github.com/Atypical-Consulting/Koine/issues/1941),
[#2237](https://github.com/Atypical-Consulting/Koine/issues/2237)). The gallery and `koine ext search`
list the example extensions bundled with Studio and the extensions published to Koine's registry
index. To publish your own, see [Publishing an extension](/Koine/extensions/publishing/).
:::

## In Studio: Settings → Extensions

Open **Settings → Extensions**, or run **Extensions…** from the ⌘K palette. The gallery lists every
extension in the catalogue, with a search box that matches the id, the name and the description. The
catalogue is the bundled examples plus the published registry index. When the registry also lists a
bundled extension, the registry's entry wins. If the registry cannot be reached, the gallery says so and
keeps showing the bundled extensions. Fetching the index never installs anything.

Select an extension to open its detail view. The view always shows the same things, in this order:

1. **What it asks for.** The capability list comes first, above every button, so you see what an
   extension can reach before you can install it. An extension that declares nothing reads *Runs with
   no special access*. The rationale under each capability is the author's own text, labelled as
   such: Koine does not verify it.
2. **Whether this host can run it.** Two states replace the install button with a reason:
   - **Incompatible**: the extension targets a newer extension API than this Koine supports. The
     message names the version it needs. Update Koine to install it.
   - **Unsupported on this host**: it contributes something the host cannot run. An MCP server, for
     example, needs the desktop app; the browser build cannot spawn one.
3. **The actions.** An extension that declares no capabilities offers **Install**. One that declares
   any offers **Grant access and install**, or **Install disabled** if you want to install it now and
   decide later. An extension from the registry offers only **Install disabled**: Studio first
   downloads its archive and checks the SHA-256 the index pins, and installs nothing if it does not
   match. Grant its access afterwards, or turn it on if it declares none, to enable it.

Installing never runs anything. It records the extension's validated manifest and, if you granted
access, your grant for that extension alone. Grants are kept per extension in Studio's own storage,
never in `koine.config`. A project file would otherwise carry one user's trust decisions into everyone's
checkout.

## Enable, disable, uninstall

| Action | Files | Your grants | Contributions |
|---|---|---|---|
| **Disable** | kept | kept | withdrawn |
| **Enable** | kept | needed: refused until every declared capability is granted | restored |
| **Uninstall** | removed (never a dev install's folder) | removed | withdrawn |

Enabling is global, not per workspace. Disabling is authoritative for behaviour: a disabled extension
contributes nothing. The palette picks up an enable or disable at once. Themes, MCP servers and export
presets are read when Studio starts, so they change after a reload.

## Updates and capability changes

An update that declares the **same** capabilities applies straight away and keeps the extension's
enabled state, even for one you installed disabled and never approved: it stays disabled. A downgrade
is refused; uninstall first. An update that declares a capability you have **not** granted never applies by itself:
nothing changes until you approve it. In Studio the button then reads **Grant access and update**. On
the CLI, re-run with `--yes`. A silent capability escalation would defeat the whole point of asking.

## From the command line: `koine ext`

```bash
koine ext search dark                                # registry entries + the capabilities they declare
koine ext search dark --from ./extensions/examples   # the same, over a local folder of extensions
koine ext install acme-dark                          # a bare id: from the registry, then SHA-256 checked
koine ext install ./acme-dark                        # a folder
koine ext install ./acme-dark.zip --sha256 <hex>     # an archive, refused unless the digest matches
koine ext install --dev ./my-extension               # register a folder in place (authoring loop)
koine ext list                                       # installed extensions and their state
koine ext enable acme-dark --yes                     # --yes approves the declared capabilities
koine ext disable acme-dark
koine ext update acme-dark ./acme-dark-1.3.0.zip     # refused if it adds capabilities, unless --yes
koine ext uninstall acme-dark
```

Extensions install under `~/.koine/extensions` by default; `--root <dir>` or `KOINE_EXTENSIONS_DIR`
overrides it. `install`, `enable` and `update` print the declared capabilities. An extension that declares any installs
**disabled** until you approve it with `koine ext enable <id> --yes`, or pass `--yes` to `install`.

Every install runs the same validator as `koine ext validate` and CI. Archives (`.zip` or `.tar`, with
`koine-extension.json` at their root) go through Koine's safe extractor. It refuses any member that
would land outside the extension's folder, absolute paths and links. A folder holding a symbolic link
is refused too (see [Path containment](/Koine/extensions/path-containment/)). With `--sha256`, the
archive is hashed before a single byte is extracted.

`koine ext search` and `koine ext install <id>` read the registry index at
`https://raw.githubusercontent.com/Atypical-Consulting/koine-extensions/main/index.json`. `--index <url>`
or `KOINE_EXTENSION_INDEX` points them at another one. A registry install downloads the archive, capped
at 128 MiB, only from the index's own https folder. It then installs it with the SHA-256 the index
pins, so a tampered archive is refused before extraction and nothing is written under the extensions
folder. A bare id such as `acme-dark` always means the registry, even when a folder of that name sits
in the current directory: write `./acme-dark` for the folder. An entry targeting an extension API this
Koine cannot load is marked `incompatible` in `search`, and `install` refuses it before downloading.

### The authoring loop

`koine ext install --dev <folder>` registers your working folder instead of copying it, so every edit
shows up on the next load. `uninstall` only unregisters a dev install and never deletes your folder.
