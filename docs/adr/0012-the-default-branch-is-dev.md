---
id: 12
title: The default branch is dev
status: accepted
date: 2026-12-08
deciders:
- Philippe Matray
tags:
- subject:github
---

# The default branch is dev

## Context and Problem Statement

Work lands on `dev` in every repository, and tooling, workflows and badges are written against it. A repository whose default branch has another name does not run them as intended.

## Decision Outcome

The default branch of every live repository is `dev`. An empty repository is not judged.

```virgil
checks:
  - builtin: default-branch
    argument: dev
```

## Consequences

- Renaming the branch is done in the repository settings; Virgil never writes a setting.
- Ported from repo-audit, where it was an optional rule.
