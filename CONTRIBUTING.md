# Contributing to Koine

Thanks for your interest in Koine! This document explains how to build the project, the conventions we
follow, and how to get a change merged. By contributing you agree that your contributions are licensed
under the project's [Apache-2.0 License](LICENSE).

## Ground rules

- Be respectful — see the [Code of Conduct](CODE_OF_CONDUCT.md).
- Open an issue before starting non-trivial work so we can align on the approach.
- Keep the pipeline layering intact (see below) — it's the invariant that keeps Koine multi-target.

## Prerequisites

- [.NET 11 SDK](https://dotnet.microsoft.com/)
- For any front-end work (Studio, `tooling/*`, the docs site / playground): Node.js 26 (see `.nvmrc`) with the npm pinned in the root `package.json` `packageManager` field (`npm@11.21.3`, the npm bundled with Node 26.14). The single root `package-lock.json` must be written with that npm: an older npm silently strips the `libc` fields. Update it from the repo root with `npx npm@11.21.3 install` (or `--package-lock-only`); CI fails on drift.

## Build & test

The solution is the modern `Koine.slnx`.

```bash
./scripts/build/build.sh   # build + test (build.ps1 / build.cmd are equivalents)
dotnet build      # build only
dotnet test       # run the full suite (~670 tests)

# Run a single test class
dotnet test --filter "FullyQualifiedName~R9ValueObjectTests"

# Try the CLI
dotnet run --project src/Koine.Cli -- build templates/starters/billing/billing.koi --target csharp --out ./generated
```

A **green build proves the domain**: the emitted C# is snapshot-tested *and* compiled/executed in-memory
with Roslyn, so a passing `dotnet test` means the generated code is correct and usable.

## Architecture: keep the pipeline layered

```
.koi source
  → ANTLR lexer/parser (Grammar/*.g4)
  → KoineModelBuilderVisitor (Parsing/) → semantic model (Ast/, target-agnostic)
  → SemanticValidator (Semantics/) → diagnostics with line/column
  → IEmitter (Emit/CSharp, Emit/TypeScript, …) → source files
```

**No target-specific (C#, TypeScript, …) concept may leak into `Ast/`.** That boundary is what lets Koine
add emitters without touching the parser or semantic model. When adding a language feature, touch the
layers in order: grammar (`.g4`) → builder visitor (`Parsing/`) → semantic model (`Ast/`) → validators
(`Semantics/`) → emitter(s) → tests.

> Don't hand-edit generated parser code under `Grammar/gen/` — edit the `.g4` files; ANTLR regenerates
> them at build time.

## Tests & snapshots

- Tests live in `tests/Koine.Compiler.Tests/`, named per release (`R1…Tests.cs` … `R17…Tests.cs`) plus
  focused suites. New features need a new `R##…Tests.cs` with **snapshot + Roslyn-compile coverage**.
- Snapshots are `.verified.txt` files compared by the in-house `Snapshot.Match` helper. When you change
  emitter output, review the `.received.txt` diff — *that diff is the review of the generated code* — and
  accept it deliberately by re-running with `KOINE_ACCEPT_SNAPSHOTS=1`. Don't blindly overwrite.
- Rust conformance tests share one cargo target dir (`$TMPDIR/koine-cargo-target`). Each run cleans its own
  crate's artifacts, and the dir is wiped at test-process start if it exceeds 5 GiB. Set
  `KOINE_CARGO_TARGET_DIR` to put it on a roomy volume (like `KOINE_CARGO`, `KOINE_TSC`, `KOINE_PHPSTAN`
  for the other toolchains).
- This project's tests use plain **xUnit asserts** (not Shouldly) — match the surrounding file.

## Commit & PR conventions

- Commits follow [Conventional Commits](https://www.conventionalcommits.org/): `feat:`, `fix:`, `docs:`,
  `chore:`, `refactor:`, `test:`, optionally scoped (`feat(r16): …`).
- One logical change per PR. Update `README.md` and the `website/` reference docs when a construct's
  emitted shape changes.
- Make sure `dotnet test` is green before opening the PR.
- Fill in the PR template and link the issue it closes.

## Release signing (Koine Studio installers)

The release workflow signs the desktop installers only when these secrets exist (repository or
organization level; check with `gh api repos/Atypical-Consulting/Koine/actions/organization-secrets`
as well as `gh secret list`). Without them the build is unchanged: ad-hoc signed on macOS, unsigned
on Windows/Linux. Names follow Tauri's signing env vars.

| Secret | What / how to obtain |
|---|---|
| `APPLE_CERTIFICATE` | Base64 of the **Developer ID Application** `.p12` (Account Holder of team `U27M99ZACQ` creates it at developer.apple.com, exports from Keychain; `base64 -i cert.p12`). |
| `APPLE_CERTIFICATE_PASSWORD` | Password chosen when exporting the `.p12`. |
| `APPLE_SIGNING_IDENTITY` | e.g. `Developer ID Application: Atypical Consulting (U27M99ZACQ)` (see `security find-identity -v -p codesigning`). |
| `APPLE_API_KEY` | App Store Connect API key ID (Users and Access > Integrations > Keys). |
| `APPLE_API_ISSUER` | Issuer ID shown on the same page. |
| `APPLE_API_KEY_CONTENT` | Full text of the downloaded `AuthKey_<id>.p8`; the workflow writes it to a file and sets `APPLE_API_KEY_PATH`. |
| `WINDOWS_CERTIFICATE` | Base64 of an Authenticode code-signing `.pfx` (from a CA, `base64 -i cert.pfx`). |
| `WINDOWS_CERTIFICATE_PASSWORD` | The `.pfx` password. |

Notarization needs all three `APPLE_API_*` secrets; without them macOS is signed but not notarized
(a warning is logged). Linux has no signing. Once notarization is verified, remove the Gatekeeper
workaround notes from the website (#1137 Task 3).

## Reporting bugs & requesting features

Use the [issue templates](https://github.com/Atypical-Consulting/Koine/issues/new/choose). For bugs,
a minimal `.koi` snippet that reproduces the problem is the single most helpful thing you can include.
