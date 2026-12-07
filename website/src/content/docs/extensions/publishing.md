---
title: "Publishing an extension"
description: "Publish a Koine extension to the registry: the authoring loop, the pull request that submits it, the CI gate that validates and packages it, the index entry format, and how provenance and integrity are checked."
---

Koine's extension registry is a JSON index plus one archive per extension, served from a Git repository
([ADR 0034](https://github.com/Atypical-Consulting/Koine/blob/main/adr/0034-extension-registry-backend.md)).
You submit an extension as a pull request. Once a maintainer merges it, CI validates it with the same
validator the client runs, packages it and publishes it. After that, `koine ext search` and Studio's
gallery list it, along with what it asks for.

## 1. Author it locally

Write the manifest described in [Authoring an extension](/Koine/extensions/authoring/), then register
your working folder in place:

```bash
koine ext validate ./my-extension        # the validator CI runs
koine ext install --dev ./my-extension   # edits show up on the next load; no copy
koine ext list
```

`--dev` never copies your folder, and `koine ext uninstall` only unregisters it. Iterate until
`koine ext validate` reports `ok`.

## 2. Submit a pull request

Add your extension folder as `extensions/registry/<id>/` in
[Atypical-Consulting/Koine](https://github.com/Atypical-Consulting/Koine), named exactly like the
manifest's `id`, with `koine-extension.json` at its root. One extension per folder. An `id` that is
already published (including the bundled examples in `extensions/examples/`) is refused. To ship a new
version, raise `version` in your folder's manifest.

Review happens on the pull request. A maintainer reads the manifest. Above all they read the
**capabilities** it declares, because those are what users are asked to approve.

## 3. The CI gate

`.github/workflows/publish-extensions.yml` runs on every pull request, and every push to `main`, that
touches `extensions/examples/` or `extensions/registry/`. It:

1. builds the CLI and runs **`koine ext validate`** over every submission. This is the client's own
   `ExtensionManifestValidator`, never a separate reimplementation. One invalid manifest fails the job;
2. zips each extension folder reproducibly (manifest at the archive root, pinned timestamps, fixed file
   order), computes its SHA-256 and names the archive `<id>-<version>-<digest prefix>.zip`, so an
   unchanged extension republishes the same file;
3. writes the registry index, holding the latest version of each extension;
4. on `main` only, and only when the `KOINE_EXTENSION_REGISTRY_TOKEN` secret is set, a separate `publish`
   job (the only one holding the attestation permissions) attests each archive with GitHub artifact
   attestations and pushes the index and archives to the registry repository.

Without the secret (pull requests, forks, a repository that has not set it up) the run is a **dry run**.
It validates and packages, and publishes nothing. You can run the same dry run locally:

```bash
dotnet build src/Koine.Cli -c Release
KOINE="dotnet run --project src/Koine.Cli -c Release --no-build --" scripts/ci/package-extensions.sh out
```

## The index entry format

The registry serves `index.json`:

```json
{
  "schemaVersion": 1,
  "extensions": [
    {
      "id": "acme-dark", "version": "1.2.0", "apiVersion": "0.1.0",
      "name": "Acme Dark", "description": "…", "license": "MIT",
      "source": "https://github.com/acme/koine-acme-dark",
      "artifact": "artifacts/acme-dark-1.2.0-59d5186fc29f.zip",
      "sha256": "<64 hex digits>",
      "capabilities": [{ "kind": "net:fetch", "hosts": ["api.acme.dev"] }],
      "kinds": ["themes"],
      "contributes": { "themes": [ … ] }
    }
  ]
}
```

| Field | Meaning |
|---|---|
| `id`, `version`, `apiVersion`, `name`, `description`, `license` | Copied from the manifest. |
| `source` | The manifest's `repository`, if any. |
| `artifact` | The `.zip` or `.tar` archive, relative to the index (or absolute). It must be served over https from the index's own folder: same origin, under the folder holding `index.json`. |
| `sha256` | The archive's SHA-256, checked before extraction. |
| `capabilities` | The manifest's capability declarations, verbatim, so they show before download. |
| `kinds` | The contribution kinds it ships. |
| `contributes` | The manifest's `contributes`, verbatim. Studio installs from it. |

The CLI and Studio refuse the same entries: one that is missing `apiVersion`, `capabilities` or
`sha256`, has an invalid id, a non-semver `apiVersion` or a malformed capability, repeats an id already
listed, or whose `artifact` points outside the registry's folder. A refused entry is reported, and the
rest of the index still lists. An entry whose `apiVersion` this Koine cannot load is listed but marked
incompatible, and `koine ext install` refuses it before downloading anything.

## Provenance and integrity

The registry is an index plus archives that only the publishing workflow writes, after it validated
them. Installing from it is checked in three steps:

- **The index** is fetched over https from the registry you configured (`--index` or
  `KOINE_EXTENSION_INDEX`; the default is Koine's).
- **The archive** must come from that same origin and the folder that holds the index. An entry cannot
  point an install anywhere else, not even at another repository on the same host.
- **The SHA-256** the index pins is checked before a single byte is extracted. A mismatch is refused,
  and nothing is written under your extensions folder.

Each published archive also carries a GitHub artifact attestation recording the commit and workflow
that built it. Verify one yourself with:

```bash
gh attestation verify acme-dark-1.2.0.zip --repo Atypical-Consulting/Koine
```

Hash verification applies on both the CLI and Studio. `koine ext install` checks the SHA-256 before
extracting the archive. Studio's gallery downloads the archive and checks the same SHA-256 before it
installs anything, and refuses an unreachable archive, one over 128 MiB or a mismatch with the message
the CLI prints. In Studio a registry extension then lands disabled until you consent to its access.

The CLI and Studio do not verify attestations yet. That needs a Sigstore verifier on both hosts.
ADR 0034 records how it will be added.

Installing from the registry never runs anything, and the capability consent from
[Installing and managing extensions](/Koine/extensions/using/) still applies. An extension that
declares capabilities installs disabled until you approve them.

## Takedown

Removing an extension's folder and merging that pull request removes it from the next published index,
so nobody can install it from then on. Copies already installed stay installed until their users
uninstall them.
