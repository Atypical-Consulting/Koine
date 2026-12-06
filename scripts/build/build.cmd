@echo off
REM Build and test Koine.
REM This script lives in scripts\build\; run from the repo root so dotnet picks
REM up the solution.
REM setlocal confines `set` below to this script's own execution — without it, `set` modifies the
REM CALLING cmd.exe session directly (a well-known batch gotcha: a .cmd run by typing its name, or via
REM `call`, executes IN the current session, not a child process), leaking MSBUILDDISABLENODEREUSE=1
REM into the caller's shell for the rest of that session.
setlocal
REM MSBuild's persistent build nodes are keyed by a pipe name derived from the toolset install,
REM not by working directory — so concurrent `dotnet build`/`dotnet test` runs from DIFFERENT git
REM worktrees on the same machine (routine for parallel agents) can share a node and deadlock on
REM it forever (issue #1552). Disable reuse for both invocations.
set MSBUILDDISABLENODEREUSE=1
pushd "%~dp0..\.."
dotnet build -nodereuse:false %* || (popd & exit /b 1)
REM --no-build: the build above already produced every test app, so the test phase starts no MSBuild node
REM at all (issue #1552's cross-worktree hang lived there; the old `-m:1` cap is moot without a build).
REM `dotnet test` runs on Microsoft.Testing.Platform (global.json, xunit v4), which passes unknown flags to
REM the test apps instead of MSBuild, so `-nodereuse:false`/`-m:1` can no longer be given to it anyway.
dotnet test --no-build || (popd & exit /b 1)
popd
