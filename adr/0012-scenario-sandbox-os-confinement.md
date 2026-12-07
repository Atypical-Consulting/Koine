---
id: 12
title: Scenario sandbox confinement uses each platform's native mechanism, best-effort
status: proposed
date: 2026-08-01
tags: [tooling, scenario-runner, safety]
links: [{type: relates-to, target: 11}, {type: relates-to, target: 20}, {type: relates-to, target: 25}]
---

# Scenario sandbox confinement uses each platform's native mechanism, best-effort

## Context and Problem Statement

[ADR 0011](0011-scenario-execution-sandbox.md) put scenario execution in a killable child process and
was explicit about what that did *not* buy: process isolation, a wall-clock deadline with a
process-tree kill, a scrubbed environment and a per-run temp working directory — but "no `seccomp`
filter, no macOS `sandbox_init`/`sandbox-exec` profile, no Windows Job Object, no user/namespace
confinement". It named OS-level hardening as a documented follow-up. This is that follow-up
([#1759](https://github.com/Atypical-Consulting/Koine/issues/1759)).

The trust model ADR 0011 rests on — emitted C# contains no I/O primitives *by construction*, and the
model author *is* the operator — holds for the common case and fails in two concrete ones:

1. **A model the user did not author.** Opening a shared or downloaded `.koi` and pressing "Execute
   generated code" makes the author someone other than the operator, which is precisely the case ADR
   0011 says must be revisited before it ships.
2. **An emitter bug.** "No I/O by construction" is a property of the emitter, not an enforced boundary.
   A bug — or a future feature that emits an HTTP client or a transport layer — erodes it silently,
   with nothing in the build to catch the change.

There is a third, more mundane force: a runaway allocation is the most likely real-world failure of an
executed scenario, and today it is bounded only by the wall clock, so a model can make the machine swap
for the whole budget before anything stops it.

The constraint that shapes every option below: **.NET gives no pre-exec hook.** There is no place
between fork and exec to call `setrlimit`, `sandbox_init`, or install a Landlock ruleset, and
`Process.Start` offers no `CREATE_SUSPENDED`. Whatever is chosen has to be expressible either as *the
program being launched* or as something attachable to a process that is already running.

## Considered Options

* **Per-platform native confinement, applied at spawn, degrading gracefully.** `sandbox-exec` on macOS,
  an unprivileged network namespace on Linux, a Job Object on Windows, plus a portable managed-heap
  ceiling and a `RLIMIT_CPU` ceiling on Unix.
* **Resource caps only** — memory and CPU, no filesystem or network confinement.
* **Run the child in a container.** Uniform and strong across platforms.
* **Static-analyse the emitted C# and refuse to run anything referencing I/O namespaces.**
* **Keep ADR 0011's boundary and rely on the trust model.**

## Decision Outcome

Chosen option: **per-platform native confinement, applied at spawn, degrading gracefully**, because it
is the only option that enforces the premise the trust model asserts rather than restating it, and
because each mechanism is the platform's own supported answer rather than something Koine invents.

We will:

- **Cap resources on every platform.** A managed-heap hard limit (`DOTNET_GCHeapHardLimit`) is set on
  the child — portable, enforced by the child's own runtime, and landing exactly where a runaway
  allocation in emitted code lands. A processor-time ceiling is applied through `RLIMIT_CPU` on Unix and
  a Job Object on Windows. The CPU ceiling is **derived from the wall-clock budget** (every core's worth
  of the budget, with a floor), so it is a backstop against a process the tree-kill missed rather than a
  second, tighter deadline that would kill slow-but-honest runs.
- **Confine filesystem and network where the platform has a mechanism.** macOS gets a `sandbox-exec`
  profile that denies the network and denies writes outside the per-run directory; Linux gets an
  unprivileged user + network namespace (`unshare --user --map-root-user --net`), which denies the
  network. **Reads stay unrestricted everywhere** — the child must load the .NET runtime, the shared
  framework and its own assemblies, all outside the run directory, and a read restriction tight enough
  to matter would stop the runtime starting.
- **Apply confinement by becoming it.** On Unix the child *is* the confining launcher, which `exec`s
  into the real command: the PID, the three redirected pipes and therefore ADR 0011's
  `Kill(entireProcessTree: true)` and stdio protocol all survive untouched. On Windows the Job Object is
  attached immediately after `Process.Start`.
- **Probe availability, never assume it.** Every wrapper is run once per host process against a trivial
  command and the result cached. A mechanism that is missing, refused by the kernel, or that rejects its
  own profile is dropped *before* it can turn a working scenario into a failed one.
- **Degrade honestly, and never fatally.** Anything requested that this platform cannot enforce is
  appended to the result's `notes` and reported on `ScenarioChildRun.SandboxNotes`. A scenario never
  fails *because* confinement is unavailable. This is the same truthfulness rule `mode` already follows.
- **Distinguish a cap breach from a deadline.** A child stopped at a resource ceiling gets a note naming
  that ceiling, not the timeout note — telling a user their model loops when it actually allocated sends
  them hunting the wrong bug.
- **Shut the diagnostics IPC channel** (`DOTNET_EnableDiagnostics=0`): a control surface through which
  anything on the machine could attach a profiler to the child, which the sandbox has no use for.

This **amends** ADR 0011's Consequences rather than superseding the ADR: its decision — execution runs
in a killable child process — stands unchanged, and only the "no OS-level confinement" trade-off it
recorded is now partly retired. Per `adr/README.md`'s partial-supersession rule, both ADRs carry a
`relates-to` link and ADR 0011's Consequences point here.

**Not chosen, and why.** *Resource caps only* addresses the likeliest failure but leaves the
exfiltration case entirely open, so it does not close the issue's motivation. *A container* is strong
and uniform but makes a container runtime a hard dependency of an editor feature, and image pull/start
cost dwarfs the ~1.5–2.4 s round trip measured in [#1738](https://github.com/Atypical-Consulting/Koine/pull/1738)
— unacceptable for an interactive click. *Static analysis of the emitted C#* is cheap and portable and
enforces exactly the premise the trust model rests on, but it is a denylist that reflection or
`Type.GetType` defeats: worth adding as defence in depth later, never as a substitute for OS
enforcement. *Keeping the v1 boundary* fails case 1 above and leaves nothing to catch the emitter
growing an I/O primitive.

## Consequences

**Partial supersession of [ADR 0011](0011-scenario-execution-sandbox.md).** ADR 0011's decision — scenario
execution runs in a killable child process — stands unchanged and is not superseded. What this ADR retires
is one *trade-off* it recorded: the bullet stating there is no seccomp filter, no `sandbox-exec` profile,
no Job Object and no filesystem or network denial. That bullet now carries an amendment pointing here, and
both ADRs carry a `relates-to` link, per `adr/README.md`'s partial-supersession rule. ADR 0011's status and
the rest of its content stay as they are — including its trust model, which still governs.

**Easier:**

- The premise ADR 0011 asserts is now *checked* on macOS rather than merely stated: a child that tries
  to write outside its run directory or open a socket is denied by the kernel, whatever the emitter did.
- A runaway allocation meets a ceiling instead of the machine's swap, and says so — the note names the
  limit rather than blaming the wall clock.
- A process that escapes the tree-kill still dies: `RLIMIT_CPU` is inherited by everything the child
  starts, and the Job Object's `KILL_ON_JOB_CLOSE` makes the handle a dead-man's switch if the editor
  host itself crashes.
- Confinement is testable without a hostile model. The suite drives purpose-built stub children through
  `KOINE_SCENARIO_EXEC_COMMAND` and asserts the *enforced* behaviour — a write outside the run directory
  denied, a write inside it allowed, a connection refused, a spin loop stopped by the CPU ceiling rather
  than the deadline — with the confinement-off run kept as the control.

**Harder / trade-offs accepted:**

- **Coverage is uneven, and the code says so rather than implying otherwise.** macOS gets filesystem and
  network confinement; Linux gets filesystem confinement on any kernel ≥ 5.13 (see the amendment below —
  originally this read "network only") and network confinement only where unprivileged user namespaces are
  permitted; Windows gets **filesystem confinement** through a low-integrity token (see the third
  amendment below — originally this read "Windows gets neither, because a restricted or low-integrity
  token requires `CreateProcessAsUser` and hand-plumbing all three redirected pipes", which was true of
  the cost and wrong about the conclusion: the pipes were plumbed) and **no network confinement**, which
  no mechanism the sandbox may use can give it. Each gap is a note on the run.
- **Linux's network denial is conditional, and often unavailable.** An unprivileged network namespace
  needs unprivileged user namespaces to be permitted, and several distributions restrict them — Ubuntu
  24.04's AppArmor policy blocks them by default, which is why this repo's own `ubuntu-latest` CI runner
  probes as unable and degrades to a note. So in practice a large share of Linux hosts get the resource
  ceilings and nothing else. The probe is what keeps that honest rather than fatal. **The amendment below
  records three mechanisms measured to work on exactly those hosts**, and the issue #1787 amendment
  implements two of them — so those hosts now deny the network too, and the note is left to hosts where
  no namespace can be created and the kernel predates Landlock's network rules.
- **Exit codes are not a portable diagnosis.** `ulimit -t` sets the soft *and* hard `RLIMIT_CPU`, so a
  child that blows the ceiling may be observed as signalled (`SIGXCPU`, 152) or killed outright
  (`SIGKILL`, 137) depending on the shell and kernel — macOS reports the former, Linux the latter. Both
  are read as the same event, which means a genuine external kill or an out-of-memory kill of a child
  that produced no output is attributed to the CPU ceiling too; the note says so rather than overstating.
- **CI covers one of the three platforms.** `build-and-test` runs on `ubuntu-latest` only, so the macOS
  `sandbox-exec` path and the whole Windows Job Object path ship **manually verified, not CI-verified** —
  the same blind spot that produced PR #1738's Windows-only review findings. The macOS path was verified
  by hand on macOS 26 (the full suite green, including the real pizzeria round trip under the profile);
  the Windows path has not been executed at all, and is written so that any failure in it degrades to a
  note rather than a broken run.
- **The Job Object is attached a moment after the child starts.** `Process.Start` offers no
  `CREATE_SUSPENDED`, so there is a window — runtime start-up, before any model-derived code runs — in
  which the caps are not yet in force. Closing it means replacing `Process.Start` with a hand-rolled
  `CreateProcess`, a large amount of interop for a window nothing can currently reach. (The third
  amendment below pays exactly that cost for another reason, and closes this window as a side effect on
  the confined Windows path.)
- **`sandbox-exec` is deprecated by Apple.** It remains functional and is the only mechanism a
  command-line tool launched from an editor can apply to itself without an App Sandbox entitlement. If a
  future macOS removes it, the probe fails and the run degrades to a note — noisy, but not broken.
- **Availability probes cost one trivial process launch per mechanism per host process**, cached for the
  lifetime of that process.
- **A degraded platform adds a note to every run.** Before the amendments below, every Linux result
  carried the filesystem-confinement note and every Windows result an all-or-nothing
  filesystem-and-network one; today every Windows result carries the NETWORK note alone (third
  amendment), and a Linux host with no working network mechanism (issue #1787 amendment) carries the same. That is
  deliberate: the
  alternative is a sandbox that looks stronger than it is. It does mean a caller comparing the sandbox's
  tree against another engine's must subtract `ScenarioChildRun.SandboxNotes` — which is why that list is
  reported separately rather than left to be recognised by its wording.
- **The trust model still governs.** This is defence in depth, not a containment boundary against a
  hostile actor: reads are open everywhere, Windows has no network confinement (it does now confine
  writes — third amendment below), and a degraded platform has none at all. Executing a model authored by someone other than the operator — a
  hosted playground, a CI bot running a PR's model — still needs its own review before it ships.

## Amendment — Linux write confinement, and what an AppArmor-restricted host can still do (issue #1781)

*Added 2026-08-01. The **decision** above is unchanged — confinement still uses each platform's native
mechanism, applied by making the child BE the confining launcher, still probed, still degrading to a note.
What changes is one recorded trade-off: "Linux gets network only" was true of the mechanisms considered,
not of the platform.*

**What was wrong, and why.** The original reasoning was that `landlock_restrict_self(2)` must be called by
the process being confined, between fork and exec, and .NET offers no hook there. That is correct — but it
overlooked that this ADR's own chosen shape *is* the hook: a launcher that installs a ruleset on itself and
then `execve`s the real command needs no pre-exec callback, because the process boundary is one this repo
already owns. Landlock is inherited across `execve` and can never be relaxed, so what the command inherits
is a process that may read anywhere and write only beneath its run directory. `koine sandbox-landlock`
(hidden, exactly as `scenario-exec` is) is that launcher.

**The survey.** Measured on `ubuntu-latest` — Ubuntu 24.04.4 LTS, kernel 6.17.0-1020-azure, unprivileged
(`CapEff: 0`), `kernel.apparmor_restrict_unprivileged_userns=1` — by a temporary workflow on the
implementing PR, rather than reasoned about:

| Mechanism | Unprivileged on Ubuntu 24.04 | Kernel floor | Evidence |
|---|---|---|---|
| `unshare --user --map-root-user --net` *(what shipped)* | ❌ | — | `write failed /proc/self/uid_map: Operation not permitted` |
| `unshare --net`, no `--user` | ❌ | — | `unshare failed: Operation not permitted` (wants `CAP_SYS_ADMIN`) |
| **`unshare --user --net`, no uid map** | ✅ **denies TCP** | 4.x | exit 0; probe `network=denied`, control `network=allowed` |
| `bubblewrap` | ❌ | — | not installed by default; once installed, `setting up uid map: Permission denied` |
| **Landlock filesystem (ABI v1)** | ✅ | 5.13 | kernel reports **ABI 7**; writes confined; a .NET app starts fine under it |
| **Landlock network, `CONNECT_TCP` (ABI v4)** | ✅ **denies TCP** | 6.7 | probe `network=denied`, control `network=allowed` |
| **seccomp-bpf denying `socket(2)`** | ✅ **denies TCP** | any | needs only `PR_SET_NO_NEW_PRIVS` |

**Consequences of the amendment.**

- **Linux now gets write confinement, and it is the *unconditional* half.** Landlock needs no privileges
  and no user namespace, so it works on precisely the AppArmor-restricted hosts where the network namespace
  does not — including this repo's own CI runner, where these tests now execute the enforcement for real
  rather than skipping.
- **The answer to "does a permitted network mechanism exist on those hosts" is yes — three of them.**
  Dropping `--map-root-user` is the cheapest and is measured to work; Landlock's own ABI-4 network bits
  would let one mechanism serve both halves on kernels ≥ 6.7; seccomp-bpf works everywhere. Recording the
  answer was this issue's deliverable; **choosing and implementing one is deliberately left to a follow-up**,
  because dropping the uid map leaves the child mapped to `nobody` inside the namespace and whether it can
  still write its own run directory has to be proven, not assumed. (Issue #1787 did both — see its
  amendment below.)
- **`bubblewrap` is rejected as a fallback, on evidence.** It is absent from `ubuntu-latest` and, once
  installed, fails there for the same reason `unshare --map-root-user` does. It covers no host Landlock
  does not, so a second mechanism would be maintenance for nothing.
- **The character-device allowance is mandatory, not cosmetic.** A first survey iteration without rules for
  `/dev/null` and friends made a plain `2>/dev/null` in the confined child fail with `Permission denied`.
  The ruleset grants read+write on those the way the macOS profile does.
- **`LANDLOCK_ACCESS_FS_IOCTL_DEV` (ABI v5) is deliberately left unhandled**, so device `ioctl`s stay
  unrestricted — the same allowance the macOS profile makes explicitly. `REFER` (v2) and `TRUNCATE` (v3)
  *are* handled where the ABI has them: without `REFER` the kernel denies every cross-directory rename,
  including legitimate ones inside the run directory.
- **The probe budget did not move.** Availability is decided by asking the kernel its Landlock ABI — a
  version query that builds nothing and costs microseconds — plus a check that the launcher verb resolves
  to a file. No child is spawned, so `ScenarioSandbox.MaxProbeCost` is unchanged.
- **The launcher fails loud.** If the ruleset cannot be installed it exits non-zero *without* running the
  command. Silently running unconfined would be worse than no sandbox: the result tree would carry no note,
  so the caller would be told the code was confined when it was not.
- **`TMPDIR`/`TMP`/`TEMP` now point at the run directory whenever writes are confined.** The host's scrub
  keeps the ambient temp directory, which is the run directory's *parent* — so a runtime wanting a temp
  path would write exactly where the confinement says no, and fail for a reason unrelated to the model.
- **The command override is not consulted for the launcher.** `KOINE_SCENARIO_EXEC_COMMAND` names a program
  to run the *scenario* with (in the tests, a shell stub), and a stub knows nothing about
  `sandbox-landlock`. An embedder reachable only through that override gets an honest degradation note
  instead of a wrapper pointed at a program that cannot honour it.

## Amendment — macOS and Windows join CI; the Job Object interop executes for the first time (issue #1782)

*Added 2026-08-01. The **decision** above is unchanged. What changes is the Consequences bullet "CI covers
one of the three platforms" — a targeted `sandbox-confinement` job (`.github/workflows/ci.yml`, matrix
`[macos-latest, windows-latest]`, filtered to `ScenarioSandboxTests`, additive alongside `build-and-test`)
now runs on every .NET-touching push/PR, so the macOS `sandbox-exec` path and the Windows Job Object path
are CI-verified, not just manually verified once.*

**What CI now executes, per platform.**

- **Linux (`build-and-test`, unchanged):** the whole suite, unfiltered — Landlock write confinement, the
  `unshare --user --net` network denial, and everything platform-agnostic.
- **macOS (new):** 11 of 16 `ScenarioSandboxTests` execute for real (only the 4 Linux-only Landlock tests
  and the Windows Job Object floor test skip) — `sandbox-exec` filesystem *and* network confinement,
  exercised through `RequireFilesystemConfinement`/`RequireNetworkConfinement`'s fail-don't-skip rule, so a
  regression here reddens CI rather than reading as a platform fact.
- **Windows (new, and the headline result):** skip count dropped from 10/16 (measured on an early,
  ungated scratch job) to 6/16. `WindowsJobObject.TryCreate`/`TryAssign` — the 194 lines of `kernel32`
  P/Invoke over three hand-mirrored ABI structs this ADR's Consequences called "not CI-verified" — **have
  now executed against a real Windows kernel and passed**, with no struct-layout or `LimitFlags` defect
  found. The CPU-ceiling behavioural test (a spinning child stopped by the Job Object's time limit,
  reported via `ScenarioConfinement.DescribeExit`'s `STATUS_QUOTA_EXCEEDED`/`ERROR_NOT_ENOUGH_QUOTA`
  branch as a cap breach, not a timeout) now runs for real too, via a Windows `.cmd` form of the stub
  children (`WriteStub`, invoked through `cmd.exe /q /c <stub>` — `CreateProcess` cannot launch a `.cmd`
  directly under the `UseShellExecute=false` the sandbox always uses, and `/q` suppresses cmd.exe's
  default command echo, which otherwise corrupts the child's JSON answer on stdout).
- **What remains manually verified, not CI-verified:** Windows filesystem and network confinement — this
  ADR's `WindowsJobObject` covers only the resource ceilings (memory, processor time); tracked separately
  as issue #1780. Two tests stay POSIX-only and are the ones `RequireUnixStubs()` still gates:
  `A_confined_child_cannot_open_a_network_connection` (needs bash's `/dev/tcp`) and
  `A_confined_child_may_write_inside_its_run_directory_and_nowhere_else` (its POSIX-shell write probe was
  not given a Windows form, and is moot on Windows today regardless — `RequireFilesystemConfinement`
  already skips it there until #1780 lands).

**One real (pre-existing) defect this surfaced, not fixed here.**
`A_run_that_exhausts_the_memory_ceiling_names_it_instead_of_reporting_a_generic_fault` — a test that
predates this ADR — fails on the Windows leg (3 of 4 observed CI runs at the time of writing; 10 of 12
once the whole job history was counted). Unrelated to the Job Object interop itself, which this
amendment's new floor test proves sound — tracked as issue #1791.

> **Resolved by #1791, and the root cause guessed here was wrong** — recorded because the wrong guess is
> the instructive part. This was read as "a race where only `DOTNET_GCHeapHardLimit` is recognised by
> `ScenarioSandbox.ResourceCeilingNote`", i.e. a *misclassified exception*. There was no exception at all:
> the child died of `STATUS_STACK_OVERFLOW` (`0xC00000FD`), which .NET cannot catch, so no handler ran and
> no result tree came back. The two ceilings were sized identically, but they do not measure the same
> thing — `DOTNET_GCHeapHardLimit` bounds the **managed heap**, `JOB_OBJECT_LIMIT_JOB_MEMORY` bounds
> **every committed page in the job**, thread stacks included. Setting them equal therefore did not mean
> "this much model allocation"; it meant "no further commit at all", and whichever page the child asked
> for next decided how it died — a heap commit as the catchable `OutOfMemoryException` the sandbox names,
> a stack guard page as an uncatchable process kill.
>
> **The durable rule this leaves:** the OS-level cap is the *backstop* and must never be the reporting
> path, so it is sized a documented distance ABOVE the managed-heap ceiling
> (`ScenarioConfinement.WindowsJobCommitLimitFor`) — enough to cover the runtime's own committed
> footprint. A backstop that fires before the ceiling it backs up is not a backstop. Enforcement is
> undiminished: native growth the GC cannot see still meets the job cap. Note this became *load-bearing*
> with #1780 above, which starts the child suspended and joins it to the job before its first
> instruction — so the job now charges the child's entire footprint, not just what it commits after
> `Attach`.

## Amendment — Windows confines writes with a low-integrity token; the network stays open, and says so (issue #1780)

**Status:** accepted, 2026-08-01. Amends the Consequences above; the *decision* — each platform's native
mechanism, best-effort, probed, degrading to a note — is unchanged, which is why this is an amendment
rather than a superseding ADR.

The original Consequences named Windows' missing filesystem and network confinement as the sandbox's
biggest coverage gap and gave one reason for it: a restricted or low-integrity token requires
`CreateProcessAsUser`, and therefore hand-plumbing all three redirected pipes. That cost is real, and it
has now been paid — `src/Koine.Execution/WindowsConfinedProcess.cs`.

**Both candidate mechanisms were measured on a real Windows kernel before either was chosen**, on the
`sandbox-confinement` job's `windows-latest` leg that the previous amendment added, each against an
unconfined baseline so that "denied" could never be confused with "the probe never worked":

| Probe | baseline | low-integrity token | AppContainer, no capabilities |
|---|---|---|---|
| write to `%USERPROFILE%` | allowed | **denied** | **denied** |
| write to the run directory, after labelling it | — | **allowed** | denied |
| read the koine binary's own directory | allowed | **allowed** | **denied** |
| start the .NET host (`dotnet --version`) | ✅ | ✅ | ✅ |
| connect to a loopback listener that answers | connected | **connected** | **dropped** |

**Filesystem: enforced.** A primary token duplicated from the caller's own and relabelled
`S-1-16-4096`, plus a low mandatory label on the per-run directory written through
`LABEL_SECURITY_INFORMATION` (which, unlike `SACL_SECURITY_INFORMATION` where the label physically
lives, needs no privilege). Windows' mandatory integrity control then denies the child write access to
every object the user owns while leaving reads open — the same asymmetry this ADR already committed to
on macOS and Linux, and for the same reason: the child must load the .NET shared framework from outside
its run directory. No elevation is needed at any step; lowering a copy of your own token's integrity is
a de-escalation.

**Network: NOT enforced, and reported.** Low integrity does not deny sockets. An AppContainer with no
capabilities does, and is the only unprivileged mechanism that does — but an AppContainer child cannot
read the koine binary's own directory, which is where the real child lives (a dotnet-tools directory, or
Studio's sidecar), so it would not start at all. Buying this half would mean persistently rewriting the
permissions of an install directory *outside* the run directory from an editor click, or a Windows
Filtering Platform filter, which needs administrator rights. Neither is a price an editor's Run button
should pay, so the network half is reported as unenforced on every Windows run rather than faked.

**Consequences of this amendment.**

- **The Windows degradation note splits in two.** It was one all-or-nothing sentence covering both
  confinements; a note that goes on claiming writes are unconfined after they stopped being is wrong in
  the reassuring direction, which is worse than no note. Filesystem and network are now reported
  independently, in the same voice as the Linux branch.
- **The Job Object start-up window above is closed on the confined path.** The confined child is created
  `CREATE_SUSPENDED` precisely so the caps can be attached before its first instruction. The
  `Process.Start` path — every unconfined Windows run, and every non-Windows run — keeps the documented
  race.
- **A labelling failure cancels the confinement rather than proceeding without it.** A child confined out
  of its own scratch space would fail for a reason that has nothing to do with the model, which this
  ADR's contract forbids more strongly than it asks for confinement.
- **This path is CI-executed, not manually verified.** Every assertion — the token, the three pipes, the
  run-directory label, the split note, and the real pizzeria round trip under confinement — runs on the
  `windows-latest` leg. `ScenarioSandbox.FilesystemConfinementAvailable` being false on Windows is now a
  test FAILURE rather than a skip, on the same principle as macOS: the mechanism ships with the OS.
- **`Process` cannot carry hand-plumbed pipes.** .NET populates `StandardInput`/`StandardOutput`/
  `StandardError` only from `Process.Start`, so the confined launch returns a `ScenarioChildProcess`
  carrying the process AND its streams. `ScenarioResult` and `ScenarioChildRun` are unchanged.
- **The trust model is unchanged.** Reads stay open on Windows as everywhere else, the network stays
  open there, and a host that cannot derive the token degrades to a note. Executing a model authored by
  someone other than the operator still needs its own review.

## Amendment (issue #1783): static analysis added as a defence-in-depth layer

The static-analysis option above has now been added as `Koine.Execution.EmittedCodePolicy`, and as an
**allowlist** rather than the denylist this ADR described: before the scenario runner emits or loads a
generated assembly, a Roslyn semantic-model walk resolves every bound symbol and refuses the run, as a
not-ok result naming the symbol, namespace, emitted file and line, unless it lies in the compilation itself or
in the small set of namespaces and types the emitters actually produce (collections, LINQ, `System.Text`
incl. JSON and regex, tasks, nullable-flow attributes and a short list of `System` primitives). The set was
derived by running every template and the emitter test corpus through the walk in report mode. An allowlist
fails closed: an API nobody thought of (even a harmless-looking `Environment.GetEnvironmentVariable`) is
refused, and a new emitter feature that starts producing an unlisted API reddens the every-template test.
The high-risk categories pinned by tests are the file system (`System.IO`), network (`System.Net`),
processes (`System.Diagnostics`), reflection (`System.Reflection`, `Type.GetType`, `Activator`), interop,
`Console` and `Environment`.

This is a layer **alongside** the OS confinement, never a substitute: `Type.GetType("System.IO.File")` binds
only to `System.Type` and a string, so reflection by name still defeats any source-level check. A green
analysis does not make the sandbox unnecessary.

## Amendment — Linux denies the network on AppArmor-restricted hosts (issue #1787)

*Added 2026-12-07. The **decision** is unchanged — still the platform's native mechanism, still applied by
becoming the confining launcher, still probed, still degrading to a note. What changes is the issue #1781
amendment's open question: which of the three measured network mechanisms ships.*

**The precondition, proven rather than assumed.** Without `--map-root-user` the child's uid is unmapped
inside the namespace and reads as `nobody`, while its run directory is owned by the outer uid. The child
keeps its scratch space anyway: the kernel checks permissions against the process's real uid, which an
unmapped namespace does not change. `A_namespace_without_a_uid_map_keeps_the_run_directory_writable` pins
that against the kernel on every Linux run, with an unwrapped control. Measured on a Linux 7.2 kernel
(OrbStack); `ubuntu-latest` CI runs the same test on every PR.

**The choice: a preference order, not one mechanism.** `ScenarioSandbox.ChooseLinuxNetworkDenial` takes the
first that works, probed once per host process:

| # | Mechanism | Covers | Reached when |
|---|---|---|---|
| 1 | `unshare --user --map-root-user --net` | every protocol | the host allows the uid map (what already shipped) |
| 2 | `unshare --user --net` | every protocol | the uid map is refused: Ubuntu 23.10+'s `apparmor_restrict_unprivileged_userns`, this repo's own CI runner |
| 3 | Landlock network rules, `BIND_TCP` + `CONNECT_TCP` handled and never granted (ABI v4, Linux 6.7+) | TCP only | no namespace can be created at all: `unshare` missing, user namespaces disabled, or a container whose seccomp profile refuses `unshare(2)` |
| — | none | — | the run gets the network note, as before |

- **Namespaces come before Landlock** even though Landlock spawns nothing. This departs on purpose
  from issue #1787's recommendation, which called Landlock "the strictly-better path on kernels ≥ 6.7". A namespace with no interfaces
  denies every protocol; ABI v4 hooks TCP `bind` and `connect` only, so UDP, Unix sockets and a `listen`
  on an unbound (auto-bound) socket stay open under it. Putting Landlock first would make hosts that
  already had full denial weaker, and a run that reaches it carries a note saying the denial was partial
  rather than counting as fully network-confined.
- **Landlock rides in the launcher that is already there.** One `koine sandbox-landlock` call with
  `--deny-network` (and `--run` when writes are confined too) installs both halves as one ruleset. The
  ruleset attribute goes out at sixteen bytes only when the network half is asked for, because a pre-v4
  kernel refuses the longer struct outright; a filesystem-only ruleset still goes out at eight bytes, as it
  always has. `DenyNetwork: false` never adds the option.
- **seccomp-bpf (the third measured mechanism) is not implemented.** The issue kept it for the case where
  both other options fail; they don't, and a BPF program would add interop that has to leave the child's own
  stdio alone. That stays open for a future amendment if a host turns up where neither works.
- **The probe budget moved, and says so.** The fallback namespace is a second `unshare` probe, run only when
  the first is refused, so `MaxProbesPerPlan` is now 3 and `MaxProbeCost` grew from 4 s to 6 s. Hosts where
  the first namespace works pay what they paid before. The Landlock answer is a kernel query that spawns
  nothing.
- **What was run where.** `ubuntu-latest` refuses the uid map, so `build-and-test` should pick mechanism 2
  (the issue #1781 survey measured that exact command denying TCP there), and
  `A_confined_child_cannot_open_a_network_connection` should run there instead of skipping. That half is
  confirmed by CI alone. Mechanisms 1 and 3
  were run end to end in Linux containers: one with seccomp unconfined, and one with Docker's default
  seccomp, which refuses `unshare` and so falls through to Landlock. Mechanism 2 was also run end to end by
  forcing it locally. `The_Landlock_launcher_denies_TCP_through_its_network_rules` covers the launcher on
  any kernel at ABI v4 or later. The choice itself is unit-tested on every OS with injected probes.
