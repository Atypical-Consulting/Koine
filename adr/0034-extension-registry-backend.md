---
id: 0034
title: Published extensions live in a bespoke Git-hosted index served from raw.githubusercontent.com
status: proposed
date: 2026-12-07
deciders: [phmatray]
tags: [studio, extensions, security, registry, ci]
links:
  - { type: relates-to, target: 0020 }
  - { type: relates-to, target: 0025 }
  - { type: relates-to, target: 0032 }
---

# Published extensions live in a bespoke Git-hosted index served from raw.githubusercontent.com

## Context and Problem Statement

[ADR 0020](0020-declarative-first-extension-model.md) adopted Zed's packaging, including "a
pointer-index registry", and left the registry backend to #1941. #1941 (PR #2232) shipped the local
half: `IExtensionCatalogue`, a SHA-256-checked, consent-gated `ExtensionInstaller`, `koine ext` and
Studio's gallery. Every source is still on the user's disk, so nobody can discover or publish a
third-party extension (#2237).

The backend has to meet these constraints:

* The gallery shows an extension's declared capabilities and `apiVersion` **before** download (#1939).
  An index that only points at packages forces download-then-inspect.
* Studio's browser build fetches the index from another origin, so the host must send CORS headers.
* Publishing runs the client's own `ExtensionManifestValidator`, never a reimplementation.
* Koine is a small open-source project. Hosting has to be free and need no service of its own.
* Artifacts are data (a manifest and assets, and per [ADR 0025](0025-executable-extensions-run-as-core-wasm-behind-a-default-deny-abi.md)
  possibly a wasm guest that is still data to the registry). Template packs
  ([ADR 0032](0032-template-pack-emit-targets.md)) are the same kind of artifact.

The comparison, with citations and the facts that were checked live, is in
[`docs/research/extension-registry-options.md`](../docs/research/extension-registry-options.md).

## Considered Options

1. **Open VSX.** Free, CORS-enabled, signed server-side. Rejected: the artifact is a VS Code `.vsix`
   whose manifest has no place for Koine's capabilities or `apiVersion`, and review is automated only.
2. **npm.** Free, CORS-enabled, with Sigstore provenance and trusted publishing. Rejected: npm's
   package model (naming, `package.json`, dependency resolution) for a JSON document and a few assets,
   no review before publishing, and capabilities only visible after downloading the tarball.
3. **A Zed-style Git index with an upload service.** The right review shape (a PR), but Zed's index
   carries no permissions, and its artifacts sit behind a bucket and an API Koine would have to run.
4. **A bespoke Git-hosted index served from raw.githubusercontent.com.** Koine owns the entry shape.
   Review happens at PR time. Hosting is free, and `raw.githubusercontent.com` sends
   `Access-Control-Allow-Origin: *`. GitHub release assets do not, so the archives cannot live there.

## Decision Outcome

Chosen option: "A bespoke Git-hosted index served from raw.githubusercontent.com", because it is the
only option whose index can carry capabilities and `apiVersion` before download, and it costs nothing
to host while still serving the browser build.

We will:

* **Take submissions as pull requests to this repository.** An extension folder goes under
  `extensions/registry/<id>/`. The first-party examples in `extensions/examples/` are published the
  same way. Review happens on the PR, and CI runs `koine ext validate` (the client's own validator)
  on every PR that touches `extensions/examples/` or `extensions/registry/`.
* **Publish from `.github/workflows/publish-extensions.yml` on push to `dev`.** It validates each
  folder again, zips it reproducibly under a content-addressed name (`<id>-<version>-<digest prefix>.zip`),
  computes its SHA-256, and regenerates `index.json` and `artifacts/` in the registry repository
  (`Atypical-Consulting/koine-extensions` by default). A separate `publish` job, the only one with the
  OIDC and attestation permissions, attests the archives with `actions/attest-build-provenance` and
  pushes them. The index holds the latest version of
  each extension, rebuilt from scratch on every run.
* **Gate publishing on a secret.** The push to the registry repository needs
  `KOINE_EXTENSION_REGISTRY_TOKEN`. Without it the workflow still validates and packages (a dry run)
  and publishes nothing. PR runs never publish.
* **Fix the index entry shape.** An index is `{"schemaVersion": 1, "extensions": [ … ]}`. Each entry has
  `id`, `version`, `apiVersion`, `name`, `description`, `license`, `source`, `artifact` (absolute, or
  relative to the index), `sha256`, `capabilities` (the manifest's declarations, verbatim), `kinds`,
  and `contributes` (the manifest's verbatim, which Studio installs from). The client refuses an entry
  missing `apiVersion`, `capabilities` or `sha256`.
* **Verify on the client, before extraction.** `RemoteExtensionCatalogue` lists only entries whose
  `artifact` is a `.zip` or `.tar` served over https from the index's own folder (same origin, under the
  folder holding `index.json`, because `raw.githubusercontent.com` serves every repository). Studio's
  gallery refuses the same entries. `koine ext install <id>` downloads with a size cap and
  passes the entry's `sha256` to `ExtensionInstaller.Install`, which hashes the archive before
  `SafeArchiveExtractor` touches it. A mismatch writes nothing under the extensions root. Studio's
  gallery applies the same rule (#2257): it downloads the archive with the same 128 MiB cap, hashes it
  with Web Crypto (`crypto.subtle.digest`) and records nothing unless the digest matches, refusing an
  unreachable archive, a non-OK response or a mismatch with the CLI's messages.
* **Never auto-install or auto-run.** Fetching the index lists entries and nothing more. Installing
  stays an explicit user action, and the capability consent from #1941 still applies. In Studio a
  registry install always lands disabled with nothing granted; the user consents afterwards (#2257).
  An update of an installed registry extension is verified the same way and keeps the existing update
  rule: one that asks for more access applies only through **Grant access and update**, shown next to
  the capabilities it adds.

### Provenance: what the client checks, and what it does not

The publishing workflow attests every archive, so anyone can run
`gh attestation verify <archive> --repo Atypical-Consulting/Koine` and see which commit and workflow
built it. **The client does not verify attestations in v1.** Doing it in-process needs a Sigstore
verifier, which means a new dependency or a hand-rolled verifier for both .NET and the browser. Fetching
attestations from the API is also rate-limited to 60 requests an hour unauthenticated. The client's
integrity chain is:

1. the index, fetched over https from the registry the user configured;
2. an artifact under that index's own folder, which an entry cannot point elsewhere;
3. the SHA-256 the index pins, checked before extraction by the CLI and before install by Studio.

Only the publishing workflow can write that index, and only after it validated and attested the
archive. Client-side attestation verification is deferred; the next section records how it will be
added.

### Deferred: how attestation verification will be added

Nothing below ships yet. It is recorded so the follow-up does not have to re-derive it.

* **Where.** At the same point as the SHA-256 check: after the download, before
  `ExtensionInstaller.Install` in the CLI and before the gallery records anything in Studio. A failed
  verification is one more refusal with the same rule: nothing is written or enabled.
* **What is checked.** The Sigstore bundle `actions/attest-build-provenance` produces: the signing
  certificate chains to the Sigstore public-good root, the bundle carries a transparency-log inclusion
  proof, the in-toto subject digest equals the archive's SHA-256, and the certificate's workflow
  identity is `publish-extensions.yml` in `Atypical-Consulting/Koine` on `refs/heads/dev` (`refs/heads/main`
  before the default branch was renamed on 2026-12-23, docs/adr/0012).
* **How the bundle is fetched.** Not from the attestations API (60 requests an hour unauthenticated).
  The publish job writes each archive's bundle next to it (`artifacts/<archive>.sigstore.json`) and the
  index entry gains an optional `attestation` field, held to the same folder rule as `artifact`, so
  both clients fetch it from `raw.githubusercontent.com` under the existing CORS and CSP rules.
* **Trust root.** The client ships a pinned copy of Sigstore's `trusted_root.json`, refreshed with each
  release, rather than running a TUF client at install time.
* **Rollout.** `schemaVersion` stays 1 while `attestation` is optional: clients verify it when present
  and report, without refusing, when it is missing. Once every published entry carries one, a
  `schemaVersion` 2 makes it required and a missing or failing attestation is refused.
* **Dependency.** Both hosts have the primitives (.NET's `X509Chain` and ECDSA; Web Crypto's ECDSA
  verify), but bundle and certificate parsing would be hand-rolled. Adopting a Sigstore library instead
  is a repository-wide dependency and needs its own ADR.

## Consequences

* Good: the gallery and `koine ext search` show capabilities, `apiVersion` and contribution kinds
  without downloading anything. Studio's browser build reads the same index as the CLI.
* Good: no service to run. Hosting, review and takedown are a repository, a PR and a commit.
* Good: CI and the client validate with the same code, because CI runs `koine ext validate`.
* Bad: review latency is however long a maintainer takes to review a PR. There is no self-service
  publishing.
* Bad: only the latest version of each extension is installable from the registry, because the index
  is rebuilt from the folders on `dev`.
* Bad: takedown removes an extension from the index, and so from future installs, but does not
  uninstall copies already installed. A blocklist the client consults is a follow-up.
* Good: the CLI and Studio refuse the same archives. Studio downloads the archive and checks its
  SHA-256 before it records anything (#2257), so an artifact that does not match its index entry
  installs on neither client.
* Bad: Studio still installs the index's copy of `contributes` and `capabilities`, not the manifest
  inside the archive it just verified. The hash check proves the archive matches the index; it does
  not prove the index's `contributes` match the archive, so in Studio the installed content is only as
  trustworthy as the https index. Comparing the archive's `koine-extension.json` with the entry (an
  in-browser unzip) is a follow-up.
* Bad: the client trusts the registry's https origin, not a signature. Someone with write access to
  the registry repository could publish an archive the workflow never built. Client-side attestation
  verification would close that gap. It is a follow-up.
* Neutral: the registry repository has to exist, with the token scoped to it, before the first publish.
  Until then `koine ext search` reports that the index is unreachable, and Studio keeps showing its
  bundled catalogue.

### Revisit triggers

1. A dependency-free Sigstore bundle verifier becomes practical in .NET and the browser. Verify
   attestations on the client.
2. Submission volume outgrows PR review. Re-weigh a hosted registry.
3. Users need older versions installable. Keep versioned artifacts and index entries.
