---
id: 0030
title: Replace Verify with an in-house text-snapshot helper
status: accepted
date: 2026-12-07
deciders: [phmatray]
tags: [testing, dependencies]
---

# Replace Verify with an in-house text-snapshot helper

## Context and Problem Statement

`tests/Koine.Compiler.Tests` used `Verify.XunitV3` for 86 snapshot assertions. Verify 33 fails the
build (analyzer SC021) unless the consumer declares a sponsorship, which blocks Renovate PR #1997.
Koine uses almost none of Verify's surface: every call compares a string (or a two-property object
rendered to text) with a `<Class>.<Method>.verified.txt` file; there are no scrubbers, no
`VerifierSettings` and no module initializer.

## Considered Options

* Keep Verify pinned at 31.x and ignore the update.
* Declare the sponsorship and move to Verify 33.
* Replace it with a small in-house helper that keeps the same file layout.

## Decision Outcome

Chosen option: "in-house helper", because the needed behavior is about 60 lines and keeping the
file layout means all 86 existing `.verified.txt` files stay byte-for-byte unchanged.

We will use `Snapshot.Match(text, directory)` (`tests/Koine.Compiler.Tests/Snapshot.cs`). It resolves
`<dir next to the test source>/<Class>.<Method>.verified.txt`, compares after normalising CRLF to LF
and ignoring a UTF-8 BOM, writes `<...>.received.txt` and fails with a diff on mismatch or a missing
file, and overwrites the verified file when `KOINE_ACCEPT_SNAPSHOTS=1`.

## Consequences

No snapshot dependency and no sponsorship gate. Accepting a snapshot changes from Verify's tooling to
the environment variable. Features Verify offered but Koine does not use (scrubbers, object
serialisation, parameterised names, a diff-tool launcher) are gone; a future need for them is a reason
to extend the helper or revisit this decision.
