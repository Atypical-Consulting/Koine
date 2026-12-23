# Architecture Decision Records

This directory records the architecturally significant decisions made for Koine, using
[MADR 4.0](https://adr.github.io/madr/) (see [ADR 0010](0010-adopt-madr-4.0-for-architecture-decision-records.md),
which supersedes the original Nygard-format choice in [ADR 0001](0001-record-architecture-decisions.md)).
An ADR captures a decision, the context that motivated it, and its consequences — so the *why* behind
the codebase survives long after the conversation or PR that produced it.

The **portfolio** decisions, shared by every repository of the owner, are copied verbatim in
[`docs/adr/`](../docs/adr/); their numbers are the portfolio's, not this directory's.

## Index

| #    | Title                                                                                   | Status   |
|------|------------------------------------------------------------------------------------------|----------|
| [0001](0001-record-architecture-decisions.md) | Record architecture decisions                                       | Accepted |
| [0002](0002-conventional-commits-and-automated-semver.md) | Conventional Commits + automated semantic versioning via release-please | Accepted |
| [0003](0003-npm-workspace-for-front-end-packages.md) | npm workspace root for the front-end packages | Accepted |
| [0004](0004-concept-colors-single-palette-and-lsp-kind-modifiers.md) | Concept Colors — single palette + LSP kind modifiers | Proposed |
| [0005](0005-eslint-gate-for-frontend-safety-conventions.md) | ESLint flat-config gate for the front-end safety conventions | Proposed |
| [0006](0006-transport-presentation-as-opt-in-csharp-layers.md) | Transport/presentation as opt-in C# layers inside the csharp target | Proposed |
| [0007](0007-kotlin-emitter-target.md) | Kotlin emitter target | Proposed |
| [0008](0008-release-assets-in-release-please-run.md) | Release assets built inside the release-please run | Proposed |
| [0009](0009-active-context-scope-is-the-workbench-spine.md) | The active bounded-context scope is the workbench spine | Proposed |
| [0010](0010-adopt-madr-4.0-for-architecture-decision-records.md) | Adopt MADR 4.0 for architecture decision records | Proposed |
| [0011](0011-scenario-execution-sandbox.md) | Scenario execution runs in a killable child process | Proposed |
| [0012](0012-scenario-sandbox-os-confinement.md) | Scenario sandbox confinement uses each platform's native mechanism, best-effort | Proposed |
| [0013](0013-crdt-over-host-brokered-transport-for-studio-collaboration.md) | Studio real-time collaboration uses a CRDT over a host-brokered transport | Proposed |
| [0014](0014-scenario-fan-out-by-reflective-in-process-dispatch.md) | Scenario fan-out dispatches downstream reactions reflectively, inside the existing sandbox child | Proposed |
| [0015](0015-yjs-as-the-crdt-runtime-with-a-studio-owned-codemirror-binding.md) | Yjs is the CRDT runtime, with a Studio-owned CodeMirror binding | Proposed |
| [0016](0016-collaboration-broker-is-a-loopback-first-tcp-server-with-connection-bound-authority.md) | The collaboration broker is a loopback-first TCP server with connection-bound authority | Proposed |
| [0017](0017-noise-encrypted-collaboration-transport-with-a-token-pinned-broker-key.md) | Collaboration traffic is Noise-encrypted with the broker's key pinned in the join token | Proposed |
| [0018](0018-collaboration-fan-out-is-per-peer-queues-with-a-bounded-backlog.md) | Collaboration fan-out is per-peer queues with a bounded backlog | Proposed |
| [0019](0019-publish-is-a-distinct-clause-from-emit.md) | A command publishes an integration event through a distinct `publish` clause, not a widened `emit` | Proposed |
| [0020](0020-declarative-first-extension-model.md) | Declarative-first extension model for Koine Studio; executable tier deferred to a spike | Proposed |
| [0021](0021-one-path-containment-primitive-per-host.md) | One path-containment primitive per host, enforced by a build gate | Proposed |
| [0022](0022-studio-hosts-coding-agents-over-acp-on-desktop.md) | Studio hosts coding agents over ACP on desktop, and drops the assistant on web | Proposed |
| [0023](0023-build-on-the-dotnet-11-sdk.md) | Build on the .NET 11 SDK (projects stay net10.0; Koine.Wasm is net11.0) | Superseded by [docs/adr/0001](../docs/adr/0001-target-net-11.md) |
| [0024](0024-publish-koine-ui-to-npm-via-release-please-and-trusted-publishing.md) | Publish @atypical/koine-ui to npm via release-please and Trusted Publishing | Proposed |
| [0025](0025-executable-extensions-run-as-core-wasm-behind-a-default-deny-abi.md) | Executable Studio extensions run as core-module wasm behind a Koine-owned default-deny import ABI | Proposed |
| [0026](0026-host-side-registry-of-opened-workspace-roots.md) | Studio's host verifies workspace roots against a registry of folders the user opened | Proposed |
| [0027](0027-acp-agent-commands-run-only-with-host-pinned-consent.md) | ACP agent commands run only with host-side consent pinned to the exact launch | Proposed |
| [0028](0028-browser-collaboration-over-a-websocket-relay-hosted-by-the-koine-cli.md) | Browser collaboration goes through a WebSocket relay hosted by the koine CLI | Accepted |
| [0029](0029-csharp-layer-first-layout-with-per-layer-namespaces.md) | C# layerFirst layout with per-layer namespaces and an emitted reflection arch-test | Proposed |
| [0030](0030-the-integrated-terminal-spawns-only-the-host-resolved-login-shell.md) | The integrated terminal spawns only the host-resolved login shell, in an opened root, with a scrubbed environment | Proposed |
| [0031](0031-replace-verify-with-an-in-house-text-snapshot-helper.md) | Replace Verify with an in-house text-snapshot helper | Accepted |
| [0032](0032-template-pack-emit-targets.md) | Template-pack emit targets render through a minimal in-house template engine | Proposed |
| [0033](0033-emitters-declare-the-constructs-they-cannot-emit.md) | Emitters declare the constructs they cannot emit, and the compiler warns on each use | Proposed |
| [0034](0034-extension-registry-backend.md) | Published extensions live in a bespoke Git-hosted index served from raw.githubusercontent.com | Proposed |

## When to write one

See `CLAUDE.md`'s "Architecture decisions (ADRs)" section for the enforcement rule. Short version:
significant, hard-to-reverse decisions get an ADR (a new emitter target, a change to the compiler
pipeline layering, a new cross-cutting validator, CI/release process changes, a dependency the whole
repo will lean on). Routine bug fixes and refactors that don't change a decision already on record
don't need one.

## Adding a new ADR

1. Copy [`template.md`](template.md) to `NNNN-short-title.md`, using the next sequential 4-digit
   number (zero-padded) and a kebab-case title.
2. Fill in the frontmatter (`id`, `title`, `date`; `status` starts at `proposed`) and the body:
   **Context and Problem Statement**, **Considered Options**, **Decision Outcome**, and
   **Consequences**. `deciders` / `tags` / `links` are optional frontmatter fields — add them where
   they're known.
3. Add a row to the index table above.
4. Once the PR merges, flip `status` to `accepted` (or `rejected` if the PR closes without merging).
5. If a later decision reverses an earlier one, don't edit the old ADR's Decision Outcome — add a new
   ADR, mark the old one's `status: superseded`, and record the relationship with a `links` entry
   (`type: superseded-by`) on the old ADR and (`type: supersedes`) on the new one. If only *part* of
   an earlier decision is reversed, the earlier ADR's status and content can stay as they are; instead
   add a `links` entry of `type: relates-to` on both ADRs and state the partial-supersession explicitly
   in the new ADR's Consequences (see [ADR 0008](0008-release-assets-in-release-please-run.md) for an
   example against [ADR 0002](0002-conventional-commits-and-automated-semver.md)).
