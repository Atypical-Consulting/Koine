#!/usr/bin/env dotnet
#:package Isotope.DotNet

// The repository's build (docs/adr/0039): `dotnet run build.cs -- <targets>`, e.g. `-- test` or `-- ci`.
// CI runs this same file. No version on #:package: it comes from Directory.Packages.props (docs/adr/0042).

using Isotope;

// Isotope starts children from this process, so they inherit it: MSBuild nodes shared between git
// worktrees can deadlock (issue #1552).
Environment.SetEnvironmentVariable("MSBUILDDISABLENODEREUSE", "1");

return await new KoineBuild(args).Run();

partial class KoineBuild(string[] args) : IsotopeBuild(args)
{
    private const string Solution = "Koine.slnx";
    private const string Demo = "demo/Pizzeria.Domain/Pizzeria.Domain.csproj";

    string Configuration => Option("Release");

    // The solution includes src/Koine.Wasm: `dotnet workload install wasm-tools wasm-experimental` first.
    [Target]
    Cmd Compile() => DotNet.Build(Solution, Configuration, extra: ["-nodereuse:false"]);

    // Hand-written C#, then the canonical `.koi` formatting of templates/ (issues #101, #1842).
    [Target, After(nameof(Compile))]
    Cmd[] Format() =>
    [
        new("dotnet", "format", Solution, "--verify-no-changes", "--no-restore"),
        new("dotnet", "run", "--project", "src/Koine.Cli", "-c", Configuration, "--no-build", "--", "fmt", "templates/", "--check"),
    ];

    // --hangdump: a hung test host leaves a dump instead of eating the CI job's budget (issue #1486).
    // Set KOINE_REQUIRE_CONFORMANCE=1 to make a missing target toolchain a failure instead of a skip (issue #240).
    [Target, After(nameof(Compile)), RunsAfter(nameof(Format))]
    Cmd Test() => new("dotnet", "test", "--solution", Solution, "-c", Configuration, "--no-build",
        "--results-directory", Path.GetFullPath("TestResults"),
        "--hangdump", "--hangdump-timeout", "15m", "--hangdump-type", "Full");

    // Regenerates the pizzeria domain from its .koi files and compiles it, then checks the emitted C#'s formatting.
    [Target, After(nameof(Compile)), RunsAfter(nameof(Test))]
    Cmd[] CheckDemo() =>
    [
        DotNet.Build(Demo, Configuration, extra: ["-nodereuse:false"]),
        new("dotnet", "format", Demo, "--include-generated", "--verify-no-changes"),
    ];

    // Drives the published, trimmed bundle under Node (issue #333). The retry covers ANTLR's JVM-launch flake (#1044).
    [Target, RunsAfter(nameof(CheckDemo))]
    Cmd[] SmokeWasm() =>
    [
        new("bash", "scripts/ci/retry-antlr.sh", "dotnet", "publish", "src/Koine.Wasm", "-c", Configuration),
        new("node", "src/Koine.Wasm/smoke-test.mjs"),
    ];

    // The CLI and MCP tools, the compiler and every emitter: the packages the README advertises (issue #1185).
    [Target, RunsAfter(nameof(SmokeWasm))]
    Cmd[] Pack() =>
    [
        .. Directory.GetDirectories("src", "Koine.Emit.*").Order(StringComparer.Ordinal)
            .Concat(["src/Koine.Cli", "src/Koine.Mcp", "src/Koine.Compiler"])
            .Select(project => DotNet.Pack(project, Configuration, output: "artifacts")),
    ];

    [Target, After(nameof(Format), nameof(Test), nameof(CheckDemo), nameof(SmokeWasm))]
    void Ci() { }
}
