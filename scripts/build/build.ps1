#!/usr/bin/env pwsh
# Build and test Koine.
$ErrorActionPreference = "Stop"
# This script lives in scripts/build/; run from the repo root so dotnet picks
# up the solution. Push/Pop (in a finally) so the caller's working directory is
# restored on exit — a bare Set-Location would leak into the caller's session.
Push-Location (Join-Path $PSScriptRoot "../..")
# $env: assignments are process-scoped, not script-scoped — unlike an ordinary PowerShell variable,
# setting one here would otherwise leak into and persist in the CALLER's session (the same class of
# leak Push-Location/Pop-Location above guards against for the working directory). Save/restore it
# the same way.
$originalNodeReuse = $env:MSBUILDDISABLENODEREUSE
try {
    # MSBuild's persistent build nodes are keyed by a pipe name derived from the toolset install,
    # not by working directory — so concurrent `dotnet build`/`dotnet test` runs from DIFFERENT git
    # worktrees on the same machine (routine for parallel agents) can share a node and deadlock on
    # it forever (issue #1552). Disable reuse for both invocations.
    $env:MSBUILDDISABLENODEREUSE = "1"
    dotnet build -nodereuse:false @args
    # --no-build: the build above already produced every test app, so the test phase starts no MSBuild node
    # at all (issue #1552's cross-worktree hang lived there; the old `-m:1` cap is moot without a build).
    # `dotnet test` runs on Microsoft.Testing.Platform (global.json, xunit v4), which passes unknown flags to
    # the test apps instead of MSBuild, so `-nodereuse:false`/`-m:1` can no longer be given to it anyway.
    dotnet test --no-build
} finally {
    if ($null -eq $originalNodeReuse) {
        Remove-Item Env:\MSBUILDDISABLENODEREUSE -ErrorAction SilentlyContinue
    } else {
        $env:MSBUILDDISABLENODEREUSE = $originalNodeReuse
    }
    Pop-Location
}
