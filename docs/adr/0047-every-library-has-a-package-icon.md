---
id: 47
title: Every library has a package icon
status: accepted
date: 2026-12-13
deciders:
- Philippe Matray
tags:
- subject:packaging
---

# Every library has a package icon

## Context and Problem Statement

nuget.org shows a package without an icon with a grey placeholder, next to packages that look maintained.

## Decision Outcome

Every library project sets `PackageIcon` to an image packed with the package.

```virgil
scope:
  stack: dotnet
  kind: [library, tool]
checks:
  - id: package-icon
    msbuild-property: { name: PackageIcon, projects: packable }
```

## Consequences

- Only projects that ship as a NuGet package are judged: library projects and dotnet tools (`projects: packable`). The scope keeps the decision to .NET repositories whose kind is library or tool.
- The image must also be packed (`<None Include="icon.png" Pack="true" PackagePath="\" />`); the check reads only the property.
- `PackageIconUrl` is deprecated by NuGet and does not satisfy the check.
