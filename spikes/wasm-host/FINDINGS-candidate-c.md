# Spike #1940, Task 4: candidate C, out-of-process .NET on the ADR 0012 harness

Throwaway. Measured 2026-12-07, macOS 27 on Apple silicon, .NET 10 Release build.

## What was built

`candidate-c/SpikeHost` is a console app referencing `Koine.Compiler` and `Koine.Execution`. It is not
in `Koine.slnx`, and `src/` is untouched: the internal harness is reached by reflection.

* `export` compiles `templates/pizzeria` with the real compiler and writes the model view every
  candidate consumes. It also proves the C# port against the **real** internal
  `SemanticValidator.ValidateUniqueTypeNames`: `MATCH` on pizzeria (0 diagnostics) and on a model that
  trips every branch (3 diagnostics).
* `bench` starts a child through **`ScenarioSandbox.Plan`**, the same planner the scenario runner uses.
  On macOS that means `DOTNET_GCHeapHardLimit` (1 GiB default), a `/bin/sh` wrapper running
  `ulimit -t`, and `sandbox-exec` denying network and every write outside the run directory. The
  harness reported **no degradations**, so every requested confinement was applied. The view travels
  as a length-prefixed frame on stdin and the diagnostics come back on stdout.
* `spin` sends one request to a child whose analyzer never returns.

## Measurements

| | Pizzeria (1,691 B view) | x100 (161,972 B view) |
|---|---|---|
| In-process port (baseline, no isolation) | 23 µs/call | 3.7 ms/call |
| Confined child: cold start + first call | **154 ms** | 203 ms |
| Confined child: warm, per call over a persistent pipe | **294 µs** | 5.6 ms |
| Serializing the model to the view (host side) | 1.3 ms (after warm-up; first call 30 to 120 ms, JIT) | n/a |
| Artifact | the analyzer is an ordinary .NET assembly; the child is the .NET runtime itself (no extra download on desktop, where `koine` already ships as a sidecar) | |

Per-call IPC overhead is about 0.3 ms plus roughly 12 ns per byte of view. That is affordable for a
batch, once-per-compile analyzer, which is the granularity ADR 0020's executable kinds have.

## What the harness actually stops (Step 3)

`spin` with a 2 s CPU ceiling: the child was **killed with exit code 152 (SIGXCPU from `RLIMIT_CPU`)
after 5.6 s of wall time**. Most of the gap is child start-up and the soft-limit delivery interval. This
is the failure mode an in-process `try`/`catch` around `IModelAnalyzer.Analyze` cannot handle: a
non-terminating loop never throws. `AnalyzerLoader`'s current isolation stops exceptions, not hangs.

## Limits

* **It cannot serve the browser host at all.** There is no process to spawn from a browser tab or from
  the wasm Pages build. In the Tauri desktop app it works only via the Rust side spawning the CLI
  sidecar, not from the webview.
* Authors must write .NET. That matches the audience of #69 ("organization-specific DDD lint rules") but
  shuts out the TypeScript audience Studio's frontend speaks.
* Windows confinement uses the Job Object plus the low-integrity token path (ADR 0012, #1780). Linux
  uses `unshare --net` plus Landlock. Neither was re-run here. ADR 0012's CI matrix already covers the
  harness on all three OSes.
* The harness was built for scenario runs, so a plugin protocol (framing, versioning, a long-lived
  child pool) would be new code, as ADR 0020 noted.
