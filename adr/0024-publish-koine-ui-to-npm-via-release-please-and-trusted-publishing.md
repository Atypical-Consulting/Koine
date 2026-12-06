---
id: 0024
title: Publish @atypical/koine-ui to npm via release-please and Trusted Publishing
status: proposed
date: 2026-12-07
tags: [ci, release, npm]
links: [{type: relates-to, target: 0002}]
---

# Publish @atypical/koine-ui to npm via release-please and Trusted Publishing

## Context and Problem Statement

`@atypical/koine-ui` (#905) is only consumed through the npm workspace; CI proves it packs but nothing
publishes it (#943).

## Considered Options

* release-please tracks `tooling/koine-ui` as a second package; a gated job publishes it with npm Trusted Publishing (OIDC).
* Manual `workflow_dispatch` publish.
* A second release tool (semantic-release / Changesets).
* Publish to GitHub Packages with `GITHUB_TOKEN` (the original `publishConfig`), or to npmjs.org with a long-lived `NPM_TOKEN`.

## Decision Outcome

Chosen option: release-please second package, because it reuses the Conventional Commits flow of
ADR 0002 with no new tool. We will publish to npmjs.org with Trusted Publishing and provenance
(`id-token: write`, no stored token), and `publishConfig` now targets npmjs.org instead of GitHub Packages.
The tag is `koine-ui-vX.Y.Z`, distinct from the repo-wide `vX.Y.Z`. The root `package-lock.json`
workspace version is bumped via release-please `extra-files`, so the lockfile drift guard stays green.

## Consequences

The publish job's step is `continue-on-error` so an unconfigured npm side never fails a release; a
maintainer must do the one-time npm setup (create the `@atypical` scope/package, register this repo's
`release-please.yml` as a trusted publisher) and re-run the job. Only commits touching
`tooling/koine-ui/` bump the package.
