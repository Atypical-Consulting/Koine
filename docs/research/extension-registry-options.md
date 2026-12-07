# Extension registry options (issue #2237)

Research behind [ADR 0034](../../adr/0034-extension-registry-backend.md). The question: where do
published Koine extensions live, so that `koine ext search`, `koine ext install <id>` and Studio's
gallery can find them, and so that the gallery shows an extension's declared capabilities and
`apiVersion` **before** anything is downloaded (#1939, #1941)?

A Koine extension is a `koine-extension.json` manifest plus a few asset files (themes, snippets,
templates), zipped. It is data, not code (ADR 0020). Executable wasm guests (ADR 0025) are also data
to the registry.

Facts were checked on 2026-12-07. "Checked" means a live request (`curl -sI -H 'Origin: …'`) rather
than documentation.

## Criteria

1. **Hosting cost.** Koine is a small open-source project, so free hosting matters.
2. **Moderation and review latency.** Who looks at a submission before users can install it, and how long it takes.
3. **Takedown.** How a bad extension is removed.
4. **Provenance and signing.** What ties an artifact to the build that produced it.
5. **CORS.** Studio's browser build fetches the index from another origin, so it needs `Access-Control-Allow-Origin`.
6. **Artifact fit.** Can the index carry Koine's metadata (capabilities, `apiVersion`, contribution kinds)?

## Open VSX

- **Publishing.** Needs an eclipse.org account, the Eclipse Publisher Agreement and a namespace
  created before the first publish. Owning the namespace takes a separate claim.
  <https://github.com/eclipse/openvsx/wiki/Publishing-Extensions>
- **Review.** No human review. Automated checks look for leaked secrets, known-bad hashes and
  typosquatted namespaces. A pre-publish scanning framework started in February 2026.
  <https://blogs.eclipse.org/post/christopher-guindon/strengthening-supply-chain-security-open-vsx>
- **Takedown.** Malicious extensions are removed on notification and their tokens are revoked. This
  comes from an incident post. No written policy was found.
  <https://blogs.eclipse.org/post/mikaël-barbero/open-vsx-security-update-october-2025>
- **Signing.** The registry signs server-side. Metadata lists `.sigzip`, `.sha256` and a public key next
  to each `.vsix` (checked). Format: <https://github.com/filiptronicek/node-ovsx-sign>.
- **CORS.** The REST API and file downloads both send `Access-Control-Allow-Origin: *` (checked).
- **Fit.** Poor. The artifact is a `.vsix` with a VS Code `package.json` and `extension.vsixmanifest`.
  Koine's capabilities and `apiVersion` would have to be smuggled into VS Code's shape.

## npm

- **Provenance.** `npm publish --provenance` signs a statement linking the package to its repository
  and build through Sigstore, and records it in a public transparency log. It runs only on cloud CI.
  <https://docs.npmjs.com/generating-provenance-statements>. Trusted publishing over OIDC needs no
  stored token: <https://docs.npmjs.com/trusted-publishers>.
- **Moderation.** None before publishing. Reported malware is removed afterwards.
  <https://docs.npmjs.com/reporting-malware-in-an-npm-package>
- **Takedown by the author.** Free within 72 hours, then heavily restricted.
  <https://docs.npmjs.com/policies/unpublish>
- **CORS.** Metadata, tarballs and the attestations endpoint all send `ACAO: *` (checked).
- **Fit.** Workable as a generic tarball, but it brings npm's naming rules, `package.json` and
  dependency model to what is a JSON document and a few assets. Searching by capability means
  downloading each package first.

## Zed's registry (Git index + submodules)

- **Submission.** A PR to `zed-industries/extensions` adds the extension's repository as a submodule
  and an `extensions.toml` entry. One extension per PR.
  <https://zed.dev/docs/extensions/publishing/publishing-guide>
- **Review latency.** First feedback usually comes within a few weeks, sometimes one to two months.
  <https://zed.dev/docs/extensions/publishing/faq>
- **Packaging.** CI packages on push to `main` and uploads to an S3 bucket behind `api.zed.dev`.
  <https://raw.githubusercontent.com/zed-industries/extensions/main/.github/workflows/ci.yml>
- **Takedown.** A manual workflow opens a removal PR.
  <https://raw.githubusercontent.com/zed-industries/extensions/main/.github/workflows/remove-extension.yml>
- **Index.** `api.zed.dev/extensions` returns id, version, description, repository, schema and wasm
  API versions and `provides` (contribution kinds). It has no permissions list. It sends `ACAO: *`
  (checked).
- **Signing.** None found.
- **Fit.** The shape is right: a reviewed Git index plus CI-built artifacts. But it needs a bespoke
  upload service and bucket, and its index carries no capabilities.

## A bespoke GitHub-hosted index

- **raw.githubusercontent.com** sends `ACAO: *` (checked). An `index.json` and the archives committed to
  a repository are fetchable from Studio's browser build.
- **Release assets do not.** Neither the `github.com/.../releases/download/...` redirect nor its
  `release-assets.githubusercontent.com` target sends CORS headers (checked). A browser page on another
  origin cannot fetch them.
- **Artifact attestations.** `actions/attest-build-provenance` signs a link between an artifact's
  digest and the repository, workflow, commit and trigger that built it (SLSA Build L2). It does not
  prove the artifact is safe. Free for public repositories.
  <https://docs.github.com/en/actions/concepts/security/artifact-attestations>
- **Verifying an attestation.** `gh attestation verify <file> --repo <owner/repo>` checks the Sigstore
  certificate's repository and workflow. By default it fetches attestations from the GitHub API, whose
  unauthenticated rate limit is 60 requests an hour (checked). Offline verification needs the bundle
  plus a trusted root. <https://cli.github.com/manual/gh_attestation_verify>
- **Moderation and takedown.** A submission is a pull request, so review happens at PR time and
  takedown is a commit that removes the entry.
- **Fit.** Koine owns the index shape, so an entry can carry capabilities, `apiVersion`, contribution
  kinds and a SHA-256 next to the artifact.

## Summary

| | Cost | Review | Takedown | Provenance | CORS | Carries capabilities |
|---|---|---|---|---|---|---|
| Open VSX | free (unstated) | automated only | on notification | server-side signature | yes | no |
| npm | free | none | restricted after 72 h | Sigstore provenance | yes | no |
| Zed-style index | bucket + upload service | PR review, weeks | removal PR | none | yes (its API) | no |
| Bespoke GitHub index | free | PR review | a commit | GitHub attestations | yes (raw) | **yes** |

Only the bespoke index lets the gallery show capabilities before download without
download-then-inspect. It also serves Studio's browser build, as long as the index and the archives are
served from `raw.githubusercontent.com` (or Pages) and not from release assets.

## Not verified

- Open VSX's hosting cost, its written takedown policy and its review latency.
- Whether Zed's `extension.toml` has gained a permissions field.
- Whether a client can verify a GitHub attestation in-process without a Sigstore library. No .NET or
  dependency-free browser verifier was evaluated, which is why ADR 0034 defers client-side attestation
  checks.
