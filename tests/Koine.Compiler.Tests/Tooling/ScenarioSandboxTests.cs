using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using Koine.Compiler.Ast;
using Koine.Compiler.Semantics.Scenarios;
using Koine.Compiler.Services;
using Koine.Execution;

namespace Koine.Compiler.Tests;

/// <summary>
/// The scenario-execution SANDBOX (#236, ADR 0011): executed mode never runs the model's emitted C#
/// inside the editor backend. <see cref="ScenarioExecutionHost"/> spawns the hidden
/// <c>koine scenario-exec</c> child, streams the request over stdio, and enforces a wall-clock deadline
/// it can actually meet — because a runaway managed thread cannot be aborted in-process, only a process
/// can be killed.
///
/// <para>Three properties are pinned here: the child returns EXACTLY the tree the in-process
/// <see cref="ScenarioExecutor"/> returns (so the sandbox is invisible to the contract), a child that
/// outlives its deadline is killed and reported as a not-ok result with a timeout note, and the per-run
/// temp directory is gone afterwards even on the kill path.</para>
/// </summary>
[Collection(ScenarioSandboxCollection.Name)]
public class ScenarioSandboxTests
{
    /// <summary>A generous budget for the honest round-trip: the child parses, emits, Roslyn-compiles and
    /// runs the whole pizzeria model in a cold process.</summary>
    private static readonly TimeSpan RoundTripBudget = TimeSpan.FromMinutes(2);

    /// <summary>A deadline no child can meet: starting a .NET process and compiling the pizzeria model
    /// takes seconds, so the watchdog path is deterministic rather than timing-sensitive.</summary>
    private static readonly TimeSpan ImpossibleBudget = TimeSpan.FromMilliseconds(250);

    // ------------------------------------------------------------------------
    // Fixture: the pizzeria template's sources (the request carries SOURCE, so the
    // child owns parsing, emitting and compiling too — the host runs none of it).
    // ------------------------------------------------------------------------

    private static readonly Lazy<IReadOnlyList<SourceFile>> Pizzeria = new(LoadPizzeria);

    private static IReadOnlyList<SourceFile> LoadPizzeria() =>
        Directory
            .EnumerateFiles(PizzeriaFolder(), "*.koi", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => new SourceFile(p, File.ReadAllText(p)))
            .ToList();

    /// <summary>Locates <c>templates/pizzeria</c> by walking up to the repo root (the folder holding
    /// <c>Koine.slnx</c>), never a hardcoded path or a CWD assumption.</summary>
    private static string PizzeriaFolder()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Koine.slnx")))
            {
                return Path.Combine(dir.FullName, "templates", "pizzeria");
            }
        }

        throw new DirectoryNotFoundException(
            $"could not locate the repo root (a directory containing Koine.slnx) walking up from {AppContext.BaseDirectory}");
    }

    /// <summary>
    /// A fully DETERMINISTIC scenario: cancelling an already-<c>Cancelled</c> order. Its two
    /// <c>requires</c> pass and the emitted state machine then rejects <c>status -&gt; Cancelled</c>, so the
    /// timeline carries no clock stamp (unlike <c>place</c>, which writes <c>placedAt = now</c>) and the
    /// child's tree can be compared byte-for-byte with the in-process one.
    /// </summary>
    private static Scenario CancelACancelledOrder() =>
        new(
            Target: "Order",
            Operation: "cancel",
            Given: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal)
            {
                ["customer"] = ScenarioValue.FromString("11111111-1111-1111-1111-111111111111"),
                ["fulfillment"] = ScenarioValue.Enum("Delivery"),
                ["lines"] = ScenarioValue.ListOf(ScenarioValue.RecordOf(
                    ("pizza", ScenarioValue.FromString("MARG")),
                    ("quantity", ScenarioValue.FromInt(1)),
                    ("unitPrice", ScenarioValue.RecordOf(
                        ("amount", ScenarioValue.FromDecimal(10m)),
                        ("currency", ScenarioValue.Enum("EUR")))))),
                ["status"] = ScenarioValue.Enum("Cancelled"),
            },
            Args: new Dictionary<string, ScenarioValue>(StringComparer.Ordinal));

    // ------------------------------------------------------------------------
    // The sandbox is invisible to the contract.
    // ------------------------------------------------------------------------

    [Fact]
    public void The_child_process_returns_the_same_result_tree_as_the_in_process_executor()
    {
        IReadOnlyList<SourceFile> sources = Pizzeria.Value;
        Scenario scenario = CancelACancelledOrder();

        var (model, diagnostics) = new KoineCompiler().Parse(sources);
        diagnostics.ShouldBeEmpty();
        model.ShouldNotBeNull();
        IReadOnlyDictionary<string, string> sourcesByFile =
            sources.ToDictionary(s => s.Path, s => s.Source, StringComparer.Ordinal);
        string inProcess = ScenarioService.WriteJson(
            ScenarioService.Shape(
                ScenarioExecutor.Run(new SemanticModel(model), scenario, sourcesByFile), ScenarioService.ExecutedMode));

        ScenarioChildRun run = ScenarioExecutionHost.RunDetailed(sources, scenario, RoundTripBudget);
        string sandboxed = ScenarioService.WriteJson(WithoutSandboxNotes(run));

        // The emitted state machine really rejected the transition — proof the child EXECUTED the
        // generated code rather than falling back to an error tree or to the interpreter.
        sandboxed.ShouldContain("illegal transition of status to Cancelled");
        sandboxed.ShouldBe(inProcess);
    }

    /// <summary>
    /// The tree with exactly the notes the HOST appended subtracted (issue #1759). OS-level confinement
    /// degrades to a note on platforms that cannot provide a mechanism, so the sandbox's tree and the
    /// in-process engine's can legitimately differ by those notes and nothing else — subtracting them by
    /// identity, rather than by pattern-matching their wording, is what keeps that comparison honest.
    /// </summary>
    private static IReadOnlyDictionary<string, object?> WithoutSandboxNotes(ScenarioChildRun run)
    {
        if (run.SandboxNotes.Count == 0)
        {
            return run.Result;
        }

        var copy = new Dictionary<string, object?>(run.Result, StringComparer.Ordinal);
        object?[] notes = copy.TryGetValue("notes", out object? value) && value is object?[] array ? array : [];
        copy["notes"] = notes.Where(n => n is not string text || !run.SandboxNotes.Contains(text)).ToArray();
        return copy;
    }

    // ------------------------------------------------------------------------
    // The watchdog: a child that outlives its deadline is killed, not waited on.
    // ------------------------------------------------------------------------

    [Fact]
    public void A_child_that_outlives_its_deadline_is_killed_and_reported_as_not_ok()
    {
        IReadOnlyList<SourceFile> sources = Pizzeria.Value;
        Scenario scenario = CancelACancelledOrder();

        var elapsed = Stopwatch.StartNew();
        ScenarioChildRun run = ScenarioExecutionHost.RunDetailed(sources, scenario, ImpossibleBudget);
        elapsed.Stop();

        run.TimedOut.ShouldBeTrue(ScenarioService.WriteJson(run.Result));
        run.Result["ok"].ShouldBe(false);
        ScenarioService.WriteJson(run.Result).ShouldContain("timed out");

        // The deadline is a real deadline: the host returned in a bounded time, nowhere near the
        // seconds a full emit + compile + run would have taken.
        elapsed.Elapsed.ShouldBeLessThan(TimeSpan.FromSeconds(30));

        // The child is really gone (process tree killed and reaped), not merely abandoned.
        run.ChildProcessId.ShouldBeGreaterThan(0);
        ProcessIsGone(run.ChildProcessId).ShouldBeTrue($"process {run.ChildProcessId} outlived the kill");

        // …and the HOST is unaffected: it still runs scenarios on the same model right afterwards.
        var (model, _) = new KoineCompiler().Parse(sources);
        model.ShouldNotBeNull();
        ScenarioInterpreter.Run(new SemanticModel(model), scenario).Target.ShouldBe("Order");
    }

    // ------------------------------------------------------------------------
    // Cleanup happens on every path — including the kill path.
    // ------------------------------------------------------------------------

    [Fact]
    public void A_killed_child_leaves_no_temp_run_directory_behind()
    {
        ScenarioChildRun run = ScenarioExecutionHost.RunDetailed(
            Pizzeria.Value, CancelACancelledOrder(), ImpossibleBudget);

        run.TimedOut.ShouldBeTrue(ScenarioService.WriteJson(run.Result));
        run.RunDirectory.ShouldNotBeNullOrEmpty();
        // POLLED, like ProcessIsGone: cleanup is deliberately best-effort with a bounded retry, because
        // on Windows the run directory is the killed child's cwd and the OS holds a handle on it until
        // the process is fully reaped. Asserting once, immediately, would be asserting a guarantee the
        // code does not make — and would flake on Windows only, where CI never looks.
        DirectoryIsGone(run.RunDirectory).ShouldBeTrue(run.RunDirectory);
    }

    // ------------------------------------------------------------------------
    // OS-level confinement (#1759): resource caps on top of the v1 boundary.
    //
    // These drive a STUB child through KOINE_SCENARIO_EXEC_COMMAND rather than the real
    // `koine scenario-exec`, because the property under test is what the sandbox does TO a child that
    // misbehaves — and the emitter, by design, cannot produce a model that misbehaves in these ways.
    // ------------------------------------------------------------------------

    /// <summary>A wall-clock budget far longer than the caps under test, so a run these tests expect to be
    /// stopped by a RESOURCE ceiling can never be stopped by the deadline instead.</summary>
    private static readonly TimeSpan CapBudget = TimeSpan.FromSeconds(30);

    /// <summary>The processor-time ceiling the cap tests ask for: low enough to be reached in about a
    /// second of spinning, high enough that no start-up cost trips it.</summary>
    private static readonly TimeSpan TightCpuLimit = TimeSpan.FromSeconds(1);

    /// <summary>A model small enough that the request fits a pipe buffer — the stub children never read
    /// stdin, and the content is irrelevant to them.</summary>
    private static IReadOnlyList<SourceFile> TrivialSources() =>
        [new SourceFile("stub.koi", "context Stub {\n}\n")];

    private static Scenario TrivialScenario() =>
        new(
            "Stub",
            "stub",
            new Dictionary<string, ScenarioValue>(StringComparer.Ordinal),
            new Dictionary<string, ScenarioValue>(StringComparer.Ordinal));

    [Fact]
    public void The_child_is_started_with_the_sandboxs_managed_heap_ceiling()
    {
        // Reported through the result tree rather than a scratch file: filesystem confinement is exactly
        // what would deny the child that file, so a stub that wrote one would be testing itself.
        string stub = WriteStub(Report("heap=" + EnvRef("DOTNET_GCHeapHardLimit")));

        try
        {
            ScenarioChildRun run = RunStub(stub, ScenarioSandboxOptions.Default with { CpuLimit = null });

            run.Result["ok"].ShouldBe(true, ScenarioService.WriteJson(run.Result));

            // The ceiling reached the child THROUGH the environment scrub — the scrub clears the block
            // wholesale, so a confinement variable set before it would silently vanish.
            Probed(run).ShouldBe(
                "heap=" + ScenarioSandboxOptions.DefaultMemoryLimitBytes.ToString("X", CultureInfo.InvariantCulture));
        }
        finally
        {
            Forget(stub);
        }
    }

    /// <summary>A ceiling the real child cannot finish a compile under, but can still START under — so the
    /// run reaches the executor and fails there, which is where the ceiling has to be recognised.</summary>
    private const long ExhaustibleMemoryLimitBytes = 16L << 20;

    [Fact]
    public void A_run_that_exhausts_the_memory_ceiling_names_it_instead_of_reporting_a_generic_fault()
    {
        // The REAL child, not a stub: the ceiling surfaces as an OutOfMemoryException deep inside the
        // executor, which catches every exception around both the emit/compile step and the reflective
        // invoke — so a handler placed anywhere further out never sees it and the ceiling goes unnamed.
        ScenarioChildRun run = ScenarioExecutionHost.RunDetailed(
            Pizzeria.Value,
            CancelACancelledOrder(),
            RoundTripBudget,
            ScenarioSandboxOptions.Default with { MemoryLimitBytes = ExhaustibleMemoryLimitBytes });

        string tree = ScenarioService.WriteJson(run.Result);
        run.Result["ok"].ShouldBe(false, tree);
        run.TimedOut.ShouldBeFalse(tree);

        // Named, and named with the ceiling that was actually in force — not "OutOfMemoryException", which
        // reads as a machine problem rather than a model-derived allocation meeting its budget.
        //
        // The whole tree rides along as the custom message because Shouldly TRUNCATES the actual value it
        // prints (`…"resultingState":{},"..."`), and what it truncates away is `notes` — the only part of
        // the tree that says WHICH stage failed and how. Without it, diagnosing a failure that only
        // reproduces on another platform's CI costs a round trip just to read the message (#1791).
        tree.ShouldContain("memory ceiling of 16 MiB", customMessage: tree);
        tree.ShouldNotContain("timed out", customMessage: tree);
    }

    /// <summary>The margin that keeps the test above meaningful on Windows (issue #1791).</summary>
    /// <remarks>
    /// Asserted here rather than left to a comment because the alternative is a terrible bargain: sizing
    /// the Job Object's commit cap AT the managed-heap ceiling is a one-token edit, and the only thing
    /// that notices is a Windows-only test that still passes about one run in six — so the change reads as
    /// "a flake reappeared" for however long it takes someone to disbelieve that. This is a pure
    /// arithmetic check on the same platform-neutral translation the confinement uses, so it fails on
    /// every OS, immediately, at the edit.
    /// </remarks>
    [Fact]
    public void The_windows_job_commit_cap_stays_clear_of_the_managed_heap_ceiling()
    {
        // A .NET child hosting Roslyn commits a hundred-odd MiB that is not managed heap — runtime, JIT,
        // loader heaps, thread stacks. The cap has to clear all of it, so "merely greater" is not the
        // property worth pinning: a 1-byte margin would satisfy that and still lose the race every time.
        const long MinimumUsefulMargin = 128L << 20;

        foreach (long ceiling in new[] { ExhaustibleMemoryLimitBytes, ScenarioSandboxOptions.DefaultMemoryLimitBytes })
        {
            long? cap = ScenarioConfinement.WindowsJobCommitLimitFor(ceiling);

            cap.ShouldNotBeNull();
            (cap.Value - ceiling).ShouldBeGreaterThanOrEqualTo(
                MinimumUsefulMargin,
                $"the job commit cap for a {ScenarioConfinement.Mebibytes(ceiling)} heap ceiling must leave "
                + "room for the runtime's own committed memory, or the OS cap fires first and the child "
                + "dies of an uncatchable stack overflow instead of naming the ceiling (#1791)");
        }

        // Asking for no ceiling must not acquire one: a sandbox told to run uncapped stays uncapped.
        ScenarioConfinement.WindowsJobCommitLimitFor(null).ShouldBeNull();

        // Saturating, never wrapping — a ceiling near the top of the range must not come out as a tiny cap.
        ScenarioConfinement.WindowsJobCommitLimitFor(long.MaxValue).ShouldBe(long.MaxValue);
    }

    // ------------------------------------------------------------------------
    // Wrapper-tolerant ceiling classification (#1858): a heap-ceiling OutOfMemoryException raised
    // inside a static constructor is REQUIRED by the CLR to surface as a TypeInitializationException,
    // and a sandboxed child hosting Roslyn runs a great deal of first-touch static initialization right
    // at the ceiling — so ResourceCeilingNote has to see through that wrapper, not just match the
    // outermost exception type.
    // ------------------------------------------------------------------------

    /// <remarks>
    /// A real reproduction of the wrapper race is not something to gate a regression guard on: it costs
    /// dozens of real child processes and, even then, only fires on whichever platform/load combination
    /// happens to tip the allocator into a Roslyn static constructor (#1858 measured roughly 1 failure in
    /// 3 against the real child, and 0 in 20 on a different run of the same machine). This theory is the
    /// actual guard — it drives <see cref="ScenarioSandbox.ResourceCeilingNote"/> with synthetic
    /// exceptions shaped exactly like the wrappers the CLR is known to produce, so a future narrowing of
    /// the match (e.g. reverting to a bare <c>is OutOfMemoryException</c> check) fails loudly and
    /// instantly on every platform — the same reasoning
    /// <see cref="The_windows_job_commit_cap_stays_clear_of_the_managed_heap_ceiling"/> documents for
    /// #1791's margin.
    /// </remarks>
    [Theory]
    [InlineData("bare", true)]
    [InlineData("typeInitialization", true)]
    [InlineData("aggregate", true)]
    [InlineData("aggregateWithMixedChildren", true)]
    [InlineData("twoDeepNest", true)]
    [InlineData("noOutOfMemoryAnywhere", false)]
    public void ResourceCeilingNote_attributes_every_observed_wrapper_shape_to_the_ceiling(
        string shape, bool expectCeilingNote)
    {
        using (WithHeapCeiling(ExhaustibleMemoryLimitBytes))
        {
            string? note = ScenarioSandbox.ResourceCeilingNote(WrapperShape(shape));

            if (expectCeilingNote)
            {
                note.ShouldNotBeNull(shape);
                note.ShouldContain("memory ceiling of 16 MiB", customMessage: shape);
            }
            else
            {
                note.ShouldBeNull(shape);
            }
        }
    }

    /// <summary>One exception per wrapper shape this classifier has to see through — named by a plain
    /// string rather than passed as <see cref="TheoryAttribute"/> data directly, because
    /// <c>Exception</c> instances are not valid <see cref="InlineDataAttribute"/> arguments (they are not
    /// compile-time constants).</summary>
    private static Exception WrapperShape(string shape) => shape switch
    {
        // The bare shape ordinary allocating code raises — the ONE shape the pre-#1858 check matched.
        "bare" => new OutOfMemoryException(),

        // The shape a static constructor is REQUIRED to raise — the specific gap #1858 closes.
        "typeInitialization" => new TypeInitializationException(
            "Roslyn.Utilities.TextKeyedCache`1", new OutOfMemoryException()),

        "aggregate" => new AggregateException(new OutOfMemoryException()),

        // One ceiling breach among several unrelated faults still means the ceiling was hit.
        "aggregateWithMixedChildren" => new AggregateException(
            new InvalidOperationException("an unrelated fault"), new OutOfMemoryException()),

        // The exact chain #1858 observed against the real child: TargetInvocationException (reflective
        // invoke) wrapping TypeInitializationException (Roslyn's static ctor) wrapping the OOM.
        "twoDeepNest" => new TargetInvocationException(
            new TypeInitializationException(
                "Microsoft.CodeAnalysis.PooledObjects.ArrayBuilder`1", new OutOfMemoryException())),

        "noOutOfMemoryAnywhere" => new InvalidOperationException(
            "not a resource ceiling", new InvalidOperationException("still not one")),

        _ => throw new ArgumentOutOfRangeException(nameof(shape), shape, "unknown wrapper shape"),
    };

    [Fact]
    public void ResourceCeilingNote_does_not_spin_on_a_chain_deeper_than_the_cap()
    {
        using (WithHeapCeiling(ExhaustibleMemoryLimitBytes))
        {
            // 20 hops of wrapping puts the OOM well past the depth cap. The property under test is that
            // the walk TERMINATES and reports no ceiling, not that it is exhaustive — a chain this
            // pathological is deliberately sacrificed so a cyclic one can never spin the classifier.
            Exception failure = new OutOfMemoryException();
            for (int i = 0; i < 20; i++)
            {
                failure = new InvalidOperationException($"wrapper layer {i}", failure);
            }

            ScenarioSandbox.ResourceCeilingNote(failure).ShouldBeNull();
        }
    }

    [Fact]
    public void ResourceCeilingNote_is_null_when_no_heap_ceiling_is_configured_however_the_exception_is_shaped()
    {
        using (WithoutHeapCeiling())
        {
            ScenarioSandbox.ResourceCeilingNote(new OutOfMemoryException()).ShouldBeNull();
            ScenarioSandbox.ResourceCeilingNote(
                new TypeInitializationException("X", new OutOfMemoryException())).ShouldBeNull();
        }
    }

    /// <summary>Sets <c>DOTNET_GCHeapHardLimit</c> in THIS process for the duration of a test — the same
    /// variable the sandboxed child reads from its own environment, so <see cref="HeapCeilingNote"/>-backed
    /// assertions can run in-process without racing a real child's allocator.</summary>
    private static IDisposable WithHeapCeiling(long bytes) =>
        new HeapCeilingEnvironmentScope(bytes.ToString("X", CultureInfo.InvariantCulture));

    private static IDisposable WithoutHeapCeiling() => new HeapCeilingEnvironmentScope(null);

    private sealed class HeapCeilingEnvironmentScope : IDisposable
    {
        private readonly string? _previous;

        public HeapCeilingEnvironmentScope(string? value)
        {
            _previous = Environment.GetEnvironmentVariable(ScenarioSandbox.HeapHardLimitVariable);
            Environment.SetEnvironmentVariable(ScenarioSandbox.HeapHardLimitVariable, value);
        }

        public void Dispose() =>
            Environment.SetEnvironmentVariable(ScenarioSandbox.HeapHardLimitVariable, _previous);
    }

    [Fact]
    public void A_child_that_burns_past_the_processor_ceiling_is_reported_as_a_cap_not_a_timeout()
    {
        string stub = WriteStub(SpinLoop());
        try
        {
            ScenarioChildRun run = RunStub(stub, ScenarioSandboxOptions.Default with { CpuLimit = TightCpuLimit });
            string tree = ScenarioService.WriteJson(run.Result);

            run.Result["ok"].ShouldBe(false, tree);

            // The distinction this test exists for: the deadline never expired, so the user must not be
            // told their model loops slowly when what it did was burn processor time against a ceiling.
            // The whole tree is the failure message — which shell and kernel a platform uses decides
            // whether the child is signalled or killed outright, and the note names the exit code.
            run.TimedOut.ShouldBeFalse(tree);
            tree.ShouldContain("PROCESSOR time", customMessage: tree);
            tree.ShouldNotContain("timed out", customMessage: tree);
        }
        finally
        {
            Forget(stub);
        }
    }

    [Fact]
    public void Without_a_processor_ceiling_the_same_child_is_only_stopped_by_the_deadline()
    {
        // The control for the test above: SAME child, confinement off. If it still came back as a cap
        // breach, the cap would be proving nothing — the wall-clock deadline would be doing all the work.
        string stub = WriteStub(SpinLoop());
        try
        {
            ScenarioChildRun run = RunStub(stub, ScenarioSandboxOptions.None, TimeSpan.FromSeconds(3));
            string tree = ScenarioService.WriteJson(run.Result);

            run.TimedOut.ShouldBeTrue(tree);
            tree.ShouldContain("timed out");
            tree.ShouldNotContain("PROCESSOR time");
        }
        finally
        {
            Forget(stub);
        }
    }

    [Fact]
    public void Confinement_this_platform_cannot_provide_is_reported_in_the_tree_and_never_fails_the_run()
    {
        string stub = WriteStub(EchoResult);
        try
        {
            ScenarioChildRun run = RunStub(stub, ScenarioSandboxOptions.Default);

            // Whatever this platform could not enforce, the run still HAPPENED — that is the contract:
            // confinement never turns a working scenario into a failed one.
            run.Result["ok"].ShouldBe(true, ScenarioService.WriteJson(run.Result));

            // …and every degradation is visible to the user, not just to the caller holding the run.
            // Exactly the degradations, nothing invented: the stub reports no notes of its own, so the
            // tree's note count IS the confinement's — an over-append would fail here just as a missing
            // one would.
            object?[] notes = (object?[])run.Result["notes"]!;
            notes.Length.ShouldBe(run.SandboxNotes.Count, ScenarioService.WriteJson(run.Result));
            foreach (string degradation in run.SandboxNotes)
            {
                notes.ShouldContain(degradation);
            }
        }
        finally
        {
            Forget(stub);
        }
    }

    // ------------------------------------------------------------------------
    // OS-level confinement (#1759): filesystem and network, where the platform has a mechanism.
    // ------------------------------------------------------------------------

    [Fact]
    public void A_confined_child_may_write_inside_its_run_directory_and_nowhere_else()
    {
        RequireFilesystemConfinement();

        string outside = Path.Combine(Path.GetTempPath(), "koine-outside-" + Guid.NewGuid().ToString("N") + ".txt");
        string stub = WriteStub(WriteProbe("./inside.txt", outside)
            + Report("inside=" + EnvRef("inside") + " outside=" + EnvRef("outside")));

        try
        {
            ScenarioChildRun run = RunStub(stub, ScenarioSandboxOptions.Default);

            // The run directory is the child's scratch space and must stay writable — a confinement that
            // also broke the legitimate write would be indistinguishable from a broken sandbox.
            Probed(run).ShouldBe("inside=allowed outside=denied",
                "sandbox notes: " + string.Join(" // ", run.SandboxNotes));
            File.Exists(outside).ShouldBeFalse(outside);

            // The control: the SAME child, confinement off, gets the write it was just denied. Without
            // this the assertion above would also pass if the write had failed for some unrelated reason.
            Forget(outside);
            Probed(RunStub(stub, ScenarioSandboxOptions.None)).ShouldBe("inside=allowed outside=allowed");
        }
        finally
        {
            Forget(stub);
            Forget(outside);
        }
    }

    [Fact]
    public void A_confined_child_cannot_open_a_network_connection()
    {
        RequireUnixStubs();
        RequireNetworkConfinement();

        if (!File.Exists(BashPath))
        {
            // /bin/sh is dash on most Linuxes, and only bash speaks the /dev/tcp pseudo-device this probe
            // needs. Skipping is honest; asserting a connection succeeded would not be.
            Assert.Skip("The network probe needs " + BashPath + ".");
        }

        // A socket this test OWNS, listening on loopback. Reaching a real address would make "denied" and
        // "there is no route from this machine" the same observation; a listener we know is accepting
        // makes the control below meaningful — unconfined, the connection MUST succeed.
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        string stub = WriteStub(
            "network=allowed\n"
            + "if ! (exec 3<>/dev/tcp/127.0.0.1/" + port.ToString(CultureInfo.InvariantCulture)
            + ") 2>/dev/null; then network=denied; fi\n"
            + Report("network=${network}"),
            BashPath);

        try
        {
            Probed(RunStub(stub, ScenarioSandboxOptions.Default)).ShouldBe("network=denied");

            // The control: same child, same listener, confinement off — it connects.
            Probed(RunStub(stub, ScenarioSandboxOptions.None)).ShouldBe("network=allowed");
        }
        finally
        {
            Forget(stub);
            listener.Stop();
        }
    }

    /// <summary>
    /// Issue #1787's precondition, pinned against the kernel rather than reasoned about: a user namespace
    /// created WITHOUT <c>--map-root-user</c> leaves the child's uid unmapped inside it (it reads as the
    /// overflow uid, <c>nobody</c>), while its run directory is owned by the OUTER uid. If that cost the
    /// child its own scratch space, the uid-map-less fallback would turn a working scenario into a failed
    /// one — so this proves the write survives. (It does: the kernel checks permissions against the
    /// process's real kuid, which an unmapped namespace does not change.)
    /// </summary>
    [Fact]
    public void A_namespace_without_a_uid_map_keeps_the_run_directory_writable()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("User namespaces are a Linux mechanism; this suite is running on "
                + RuntimeInformation.OSDescription + ".");
            return;
        }

        string? unshare = ((string[])["/usr/bin/unshare", "/bin/unshare"]).FirstOrDefault(File.Exists);
        if (unshare is null)
        {
            Assert.Skip("unshare is not installed on this host.");
            return;
        }

        IReadOnlyList<string> unmapped = ScenarioSandbox.UnmappedNamespaceArguments;
        (int created, string _, string refusal) = Run(unshare, [.. unmapped, "/bin/sh", "-c", "exit 0"]);
        if (created != 0)
        {
            Assert.Skip("This host refuses even a uid-map-less user namespace (" + refusal + ").");
            return;
        }

        string runDirectory = NewDirectory("koine-unmapped-");
        string inside = Path.Combine(runDirectory, "inside.txt");
        try
        {
            // The control: unwrapped, the same write lands. Without it, "written" below would prove nothing
            // about the namespace if the directory had been unwritable to begin with.
            Capture("/bin/sh", ["-c", ": > '" + inside + "'"]);
            File.Exists(inside).ShouldBeTrue("the control write must land outside any namespace");
            Forget(inside);

            Capture(unshare, [.. unmapped, "/bin/sh", "-c", ": > '" + inside + "'"]);
            File.Exists(inside).ShouldBeTrue("a child in a uid-map-less namespace must keep its run directory "
                + "writable, or the fallback would break the scenario it exists to confine");
        }
        finally
        {
            Discard(runDirectory);
        }
    }

    // ------------------------------------------------------------------------
    // Linux network-mechanism choice (#1787), over injected probes so the fallback order is asserted on
    // every host — not only on the AppArmor-restricted ones that actually take it.
    // ------------------------------------------------------------------------

    [Theory]
    [InlineData(true, true, true, "MappedNamespace")]
    [InlineData(true, false, false, "MappedNamespace")]
    [InlineData(false, true, true, "UnmappedNamespace")]
    [InlineData(false, true, false, "UnmappedNamespace")]
    [InlineData(false, false, true, "Landlock")]
    [InlineData(false, false, false, "None")]
    public void Each_network_mechanism_is_chosen_only_when_every_one_before_it_is_refused(
        bool mapped, bool unmapped, bool landlock, string expected)
    {
        int fallbackProbes = 0;

        ScenarioSandbox.LinuxNetworkDenial chosen = ScenarioSandbox.ChooseLinuxNetworkDenial(
            () => mapped,
            () =>
            {
                fallbackProbes++;
                return unmapped;
            },
            landlock);

        chosen.ToString().ShouldBe(expected);

        // Each probe costs a child process, so the fallback must not be spawned on a host where the first
        // choice already works — that host pays exactly what it paid before #1787.
        fallbackProbes.ShouldBe(mapped ? 0 : 1);
    }

    [Theory]
    [InlineData("MappedNamespace", "--user --map-root-user --net koine scenario-exec")]
    [InlineData("UnmappedNamespace", "--user --net koine scenario-exec")]
    public void A_linux_plan_denies_the_network_through_the_namespace_shape_probing_chose(
        string mechanism, string expected)
    {
        var options = ScenarioSandboxOptions.Default with { RestrictFilesystem = false, CpuLimit = null };
        string file = "koine";
        List<string> args = ["scenario-exec"];
        var degradations = new List<string>();

        ScenarioSandbox.PlanLinux(
            ref file, args, "/run", options, degradations, landlockLauncher: null,
            Enum.Parse<ScenarioSandbox.LinuxNetworkDenial>(mechanism), unshare: "/usr/bin/unshare");

        degradations.ShouldBeEmpty("either namespace IS network confinement — reporting it missing would be a lie");
        file.ShouldBe("/usr/bin/unshare");
        string.Join(' ', args).ShouldBe(expected);
    }

    /// <summary>The wiring the pure tests above cannot see: on a real Linux host where a namespace can be
    /// created, <see cref="ScenarioSandbox.Plan"/> must actually take one — not fall through to Landlock's
    /// TCP-only rules because a probe was mis-wired.</summary>
    [Fact]
    public void A_linux_host_that_can_create_a_namespace_plans_one_rather_than_the_Landlock_fallback()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("This asserts the LINUX probe wiring; running on " + RuntimeInformation.OSDescription + ".");
            return;
        }

        string? unshare = ((string[])["/usr/bin/unshare", "/bin/unshare"]).FirstOrDefault(File.Exists);
        if (unshare is null
            || Run(unshare, [.. ScenarioSandbox.UnmappedNamespaceArguments, "/bin/sh", "-c", "exit 0"]).ExitCode != 0)
        {
            Assert.Skip("This host cannot create even a uid-map-less namespace, so Landlock is the right answer.");
            return;
        }

        string runDirectory = NewDirectory("koine-plan-");
        try
        {
            using ScenarioConfinement plan = ScenarioSandbox.Plan(
                "koine", ["scenario-exec"], runDirectory, ScenarioSandboxOptions.Default);

            plan.Arguments.ShouldContain("--net", string.Join(' ', plan.Arguments));
            plan.Arguments.ShouldNotContain(ScenarioSandbox.LandlockDenyNetworkOption);
            plan.Degradations.ShouldNotContain(ScenarioSandbox.LinuxNetworkNote);
            plan.Degradations.ShouldNotContain(ScenarioSandbox.LinuxLandlockNetworkNote);
        }
        finally
        {
            Discard(runDirectory);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void A_linux_plan_without_a_namespace_denies_the_network_through_the_one_Landlock_launcher(
        bool restrictFilesystem)
    {
        var options = ScenarioSandboxOptions.Default with { RestrictFilesystem = restrictFilesystem, CpuLimit = null };
        string file = "koine";
        List<string> args = ["scenario-exec"];
        var degradations = new List<string>();

        ScenarioSandbox.PlanLinux(
            ref file, args, "/run", options, degradations, (FileName: "/opt/koine", Arguments: ["sandbox-landlock"]),
            ScenarioSandbox.LinuxNetworkDenial.Landlock, unshare: null);

        // TCP is denied, everything else is not — and the run says exactly that, no more and no less.
        degradations.ShouldBe([ScenarioSandbox.LinuxLandlockNetworkNote]);
        file.ShouldBe("/opt/koine");
        args.ShouldBe(restrictFilesystem
            ? ["sandbox-landlock", "--run", "/run", ScenarioSandbox.LandlockDenyNetworkOption, "--", "koine", "scenario-exec"]
            : ["sandbox-landlock", ScenarioSandbox.LandlockDenyNetworkOption, "--", "koine", "scenario-exec"]);
    }

    [Fact]
    public void A_linux_plan_that_does_not_deny_the_network_never_asks_Landlock_for_network_rules()
    {
        var options = ScenarioSandboxOptions.Default with { DenyNetwork = false, CpuLimit = null };
        string file = "koine";
        List<string> args = ["scenario-exec"];
        var degradations = new List<string>();

        ScenarioSandbox.PlanLinux(
            ref file, args, "/run", options, degradations, (FileName: "/opt/koine", Arguments: ["sandbox-landlock"]),
            ScenarioSandbox.LinuxNetworkDenial.Landlock, unshare: null);

        degradations.ShouldBeEmpty();
        args.ShouldBe(["sandbox-landlock", "--run", "/run", "--", "koine", "scenario-exec"]);
    }

    [Fact]
    public void A_linux_plan_with_no_network_mechanism_runs_the_command_and_says_so()
    {
        var options = ScenarioSandboxOptions.Default with { RestrictFilesystem = false, CpuLimit = null };
        string file = "koine";
        List<string> args = ["scenario-exec"];
        var degradations = new List<string>();

        ScenarioSandbox.PlanLinux(
            ref file, args, "/run", options, degradations, landlockLauncher: null,
            ScenarioSandbox.LinuxNetworkDenial.None, unshare: "/usr/bin/unshare");

        degradations.ShouldBe([ScenarioSandbox.LinuxNetworkNote]);
        file.ShouldBe("koine");
        args.ShouldBe(["scenario-exec"]);
    }

    /// <summary>
    /// A POSIX-sh probe that tries to create <paramref name="inside"/> and <paramref name="outside"/> and
    /// leaves the verdicts in <c>$inside</c> / <c>$outside</c>.
    ///
    /// <para>Each redirection runs in a SUBSHELL on purpose. <c>:</c> is a POSIX special built-in, and a
    /// redirection error on one of those makes a conforming shell exit — which <c>dash</c>, the
    /// <c>/bin/sh</c> of most Linuxes, actually does. Written the obvious way, the very denial this probe
    /// exists to observe would kill the probe before it could report it, and the test would read a broken
    /// shell as a broken sandbox.</para>
    /// </summary>
    private static string WriteProbe(string inside, string outside) =>
        OperatingSystem.IsWindows()
            ? "@set inside=denied\r\n@set outside=denied\r\n"
              + WindowsWriteProbe("inside", inside) + WindowsWriteProbe("outside", outside)
            : "inside=denied; outside=denied\n"
              + "if ( : > '" + inside + "' ) 2>/dev/null; then inside=allowed; fi\n"
              + "if ( : > '" + outside + "' ) 2>/dev/null; then outside=allowed; fi\n";

    /// <summary>
    /// Batch that tries to create <paramref name="path"/> and leaves the verdict in
    /// <c>%<paramref name="variable"/>%</c>.
    ///
    /// <para>The verdict is read with <c>if exist</c> rather than from the redirection's exit code,
    /// because what this probe is asking is whether the FILE APPEARED — the one question with no
    /// cmd.exe parsing subtleties in it. (An earlier form chained <c>&amp;&amp;</c> onto a
    /// redirection-only command behind an <c>@</c> prefix, and reported "denied" for a write that was
    /// in fact allowed.) Echo is already off: <see cref="RunStub"/> passes cmd.exe <c>/q</c>.</para>
    ///
    /// <para><c>2>nul</c> comes FIRST so it is in force before the <c>&gt;</c> is attempted: cmd.exe
    /// applies redirections left to right, and the very "Access is denied" this probe exists to observe
    /// would otherwise land on the child's real stderr — noise on the one stream a failing run quotes
    /// back to the user.</para>
    /// </summary>
    private static string WindowsWriteProbe(string variable, string path)
    {
        string target = "\"" + path.Replace('/', '\\') + "\"";
        return "2>nul >" + target + " echo x\r\n"
            + "if exist " + target + " set " + variable + "=allowed\r\n";
    }

    /// <summary>
    /// Gates the filesystem-enforcement test. Deliberately NOT a bare skip on
    /// <see cref="ScenarioSandbox.FilesystemConfinementAvailable"/>: that is the very predicate the
    /// production path consults, so skipping on it would turn a broken probe — confinement silently lost
    /// everywhere — into a green run with a skip. On macOS, which always ships <c>sandbox-exec</c>, and on
    /// a Linux whose kernel reports a Landlock ABI, an unavailable mechanism is a REGRESSION and fails here.
    /// </summary>
    private static void RequireFilesystemConfinement()
    {
        if (OperatingSystem.IsWindows())
        {
            ScenarioSandbox.FilesystemConfinementAvailable.ShouldBeTrue(
                "every Windows lets a process derive a LOW-INTEGRITY primary token from its own without "
                + "elevation (issue #1780 measured exactly that on this runner), so filesystem confinement "
                + "being unavailable here is a regression in the sandbox, not a fact about the platform. "
                + "The probe said: " + (WindowsConfinedProcess.ProbeFailure ?? "<nothing>"));
            return;
        }

        if (OperatingSystem.IsMacOS())
        {
            ScenarioSandbox.FilesystemConfinementAvailable.ShouldBeTrue(
                "macOS ships /usr/bin/sandbox-exec, so filesystem confinement being unavailable here is a "
                + "regression in the sandbox, not a fact about the platform");
            return;
        }

        if (OperatingSystem.IsLinux())
        {
            if (LinuxLandlock.AbiVersion < 1)
            {
                Assert.Skip("This kernel reports no Landlock ABI (needs 5.13+ with Landlock enabled), so "
                    + "the degradation reported instead is asserted by "
                    + nameof(Confinement_this_platform_cannot_provide_is_reported_in_the_tree_and_never_fails_the_run)
                    + ".");
                return;
            }

            ScenarioSandbox.FilesystemConfinementAvailable.ShouldBeTrue(
                "this kernel reports Landlock ABI v" + LinuxLandlock.AbiVersion
                + ", so filesystem confinement being unavailable here is a regression in the sandbox "
                + "(most likely the launcher verb no longer resolving), not a fact about the platform");
            return;
        }

        Assert.Skip("Only macOS and Landlock-capable Linux have a filesystem confinement mechanism today; "
            + "the degradation every other platform reports instead is asserted by "
            + nameof(Confinement_this_platform_cannot_provide_is_reported_in_the_tree_and_never_fails_the_run)
            + ".");
    }

    // ------------------------------------------------------------------------
    // Linux write confinement (#1781): a Landlock ruleset installed by a launcher that execs the command.
    // ------------------------------------------------------------------------

    [Fact]
    public void The_Landlock_ABI_this_kernel_speaks_is_settled_and_costs_no_child_process()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("Landlock is a Linux mechanism; this suite is running on "
                + RuntimeInformation.OSDescription + ".");
            return;
        }

        // NOTE: nothing here may call LinuxLandlock.TryRestrict. A ruleset is irrevocable and inherited
        // across every exec, so installing one in the test process would confine the whole run — which is
        // exactly why the production path installs it in a launcher CHILD. TryRestrict is exercised for
        // real by the launcher tests below.
        int abi = LinuxLandlock.AbiVersion;
        abi.ShouldBeGreaterThanOrEqualTo(-1);
        abi.ShouldNotBe(0, "a kernel either speaks a Landlock ABI (1 or later) or none at all (-1)");
        LinuxLandlock.AbiVersion.ShouldBe(abi, "the ABI is settled once and cached for the process");
    }

    [Fact]
    public void The_Landlock_launcher_confines_writes_to_the_directory_it_was_given()
    {
        var (launcher, arguments) = RequireLandlockLauncher();

        string runDirectory = NewDirectory("koine-landlock-");
        string outside = Path.Combine(Path.GetTempPath(), "koine-outside-" + Guid.NewGuid().ToString("N") + ".txt");
        string inside = Path.Combine(runDirectory, "inside.txt");
        string probe = WriteStub(
            WriteProbe(inside, outside) + "printf 'inside=%s outside=%s' \"$inside\" \"$outside\"\n");

        try
        {
            // The control FIRST: unconfined, the same probe writes both files. Without it, "denied" below
            // would also be satisfied by a probe that never managed to write anything at all.
            Capture(probe, []).ShouldBe("inside=allowed outside=allowed");
            Forget(inside);
            Forget(outside);

            Capture(launcher, [.. arguments, "--run", runDirectory, "--", probe])
                .ShouldBe("inside=allowed outside=denied");
            File.Exists(outside).ShouldBeFalse(outside);
            File.Exists(inside).ShouldBeTrue("the run directory is the child's scratch space and must stay "
                + "writable — a confinement that broke the legitimate write would be a broken sandbox");
        }
        finally
        {
            Forget(probe);
            Forget(outside);
            Discard(runDirectory);
        }
    }

    [Fact]
    public void The_Landlock_launcher_denies_TCP_through_its_network_rules()
    {
        var (launcher, arguments) = RequireLandlockLauncher();
        // IsLinux is already guaranteed by RequireLandlockLauncher; restated for the platform analyzer.
        if (!OperatingSystem.IsLinux() || LinuxLandlock.AbiVersion < LinuxLandlock.NetworkAbi)
        {
            Assert.Skip("This kernel's Landlock ABI has no network rules (needs v4, Linux 6.7+).");
            return;
        }

        if (!File.Exists(BashPath))
        {
            Assert.Skip("The network probe needs " + BashPath + ".");
            return;
        }

        // A listener this test owns, so "denied" cannot be confused with "nothing was listening".
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;
        string probe = WriteStub(
            "network=allowed\n"
            + "if ! (exec 3<>/dev/tcp/127.0.0.1/" + port.ToString(CultureInfo.InvariantCulture)
            + ") 2>/dev/null; then network=denied; fi\n"
            + "printf 'network=%s' \"$network\"\n",
            BashPath);

        try
        {
            // The control FIRST: unconfined, the same probe connects.
            Capture(probe, []).ShouldBe("network=allowed");

            // Network rules alone (no --run): the filesystem is left alone, TCP is not.
            Capture(launcher, [.. arguments, ScenarioSandbox.LandlockDenyNetworkOption, "--", probe])
                .ShouldBe("network=denied");
        }
        finally
        {
            Forget(probe);
            listener.Stop();
        }
    }

    [Fact]
    public void The_Landlock_launcher_refuses_to_run_the_command_when_asked_to_confine_nothing()
    {
        var (launcher, arguments) = RequireLandlockLauncher();
        string marker = Path.Combine(Path.GetTempPath(), "koine-marker-" + Guid.NewGuid().ToString("N") + ".txt");
        string probe = WriteStub(": > '" + marker + "'\n");

        try
        {
            // Neither --run nor --deny-network: an empty ruleset would be an unconfined run in disguise.
            (int exitCode, string _, string error) = Run(launcher, [.. arguments, "--", probe]);

            exitCode.ShouldNotBe(0, "the launcher must not report success it did not achieve");
            error.ShouldContain(ScenarioSandbox.LandlockLauncherVerb);
            File.Exists(marker).ShouldBeFalse("the command must not have run at all");
        }
        finally
        {
            Forget(probe);
            Forget(marker);
        }
    }

    [Fact]
    public void The_Landlock_launcher_refuses_to_run_the_command_when_it_cannot_confine()
    {
        var (launcher, arguments) = RequireLandlockLauncher();

        // A run directory that does not exist: the ruleset has nowhere to allow writes, so the launcher
        // cannot honour what it was asked for.
        string missing = Path.Combine(Path.GetTempPath(), "koine-absent-" + Guid.NewGuid().ToString("N"));
        string marker = Path.Combine(Path.GetTempPath(), "koine-marker-" + Guid.NewGuid().ToString("N") + ".txt");
        string probe = WriteStub(": > '" + marker + "'\n");

        try
        {
            (int exitCode, string _, string error) =
                Run(launcher, [.. arguments, "--run", missing, "--", probe]);

            // Failing LOUD is the whole contract: a launcher that quietly exec'd the command anyway would
            // run unconfined code while the result tree said it was confined — worse than no sandbox,
            // because the notes would be a lie rather than a warning.
            exitCode.ShouldNotBe(0, "the launcher must not report success it did not achieve");
            error.ShouldContain(ScenarioSandbox.LandlockLauncherVerb);
            File.Exists(marker).ShouldBeFalse("the command must not have run at all");
        }
        finally
        {
            Forget(probe);
            Forget(marker);
        }
    }

    [Fact]
    public void The_Linux_write_confinement_is_planned_inside_the_namespaces_and_the_processor_ceiling()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("This asserts the composition of the LINUX wrappers; running on "
                + RuntimeInformation.OSDescription + ".");
            return;
        }

        if (!ScenarioSandbox.FilesystemConfinementAvailable)
        {
            Assert.Skip("This Linux host cannot install a Landlock ruleset (ABI "
                + LinuxLandlock.AbiVersion + "), so there is no launcher in the plan to order.");
            return;
        }

        string runDirectory = NewDirectory("koine-plan-");
        try
        {
            using ScenarioConfinement plan = ScenarioSandbox.Plan(
                "koine", ["scenario-exec"], runDirectory, ScenarioSandboxOptions.Default);

            plan.Degradations.ShouldNotContain(
                note => note.StartsWith("Filesystem confinement was not applied", StringComparison.Ordinal),
                "the launcher IS the mechanism this platform was said to be missing");

            IReadOnlyList<string> argv = plan.Arguments;
            int launcher = argv.ToList().IndexOf(ScenarioSandbox.LandlockLauncherVerb);
            int command = argv.ToList().IndexOf("scenario-exec");

            // The order is load-bearing, and every wrong version of it is silent: a launcher outside the
            // ulimit shell loses RLIMIT_CPU, and one outside `unshare` installs an irrevocable ruleset
            // before the namespaces that need mount and /proc writes have been created.
            plan.FileName.ShouldBe("/bin/sh", "the processor-time ceiling is the outermost wrapper");
            launcher.ShouldBeGreaterThan(-1, string.Join(' ', argv));
            launcher.ShouldBeLessThan(command, "the launcher execs INTO the real command");
            argv[argv.ToList().IndexOf("--run") + 1].ShouldBe(runDirectory);

            if (ScenarioSandbox.NetworkConfinementAvailable && !argv.Contains(ScenarioSandbox.LandlockDenyNetworkOption))
            {
                // Either namespace shape (#1787) ends in `--net`; the uid map is not what is being ordered.
                // (Where no namespace can be made, the network rides in the launcher's own ruleset instead.)
                int unshare = argv.ToList().IndexOf("--net");
                unshare.ShouldBeGreaterThan(-1, string.Join(' ', argv));
                unshare.ShouldBeLessThan(launcher,
                    "a Landlock ruleset is irrevocable, so it must be installed INSIDE the namespaces "
                    + "unshare has not created yet");
            }
        }
        finally
        {
            Discard(runDirectory);
        }
    }

    /// <summary>Gates the launcher tests on a kernel that can actually enforce a ruleset, and on the verb
    /// resolving to a real binary — skipping with the reason, never silently.</summary>
    private static (string FileName, IReadOnlyList<string> Arguments) RequireLandlockLauncher()
    {
        if (!OperatingSystem.IsLinux())
        {
            Assert.Skip("The Landlock launcher is a Linux mechanism; this suite is running on "
                + RuntimeInformation.OSDescription + ".");
        }
        else if (LinuxLandlock.AbiVersion < 1)
        {
            Assert.Skip("This kernel reports no Landlock ABI (needs 5.13+ with Landlock enabled).");
        }

        return ScenarioExecutionHost.ResolveSelfCommand(ScenarioSandbox.LandlockLauncherVerb)
            ?? throw new InvalidOperationException(
                "the koine binary under test could not be located for the launcher verb");
    }

    private static string NewDirectory(string prefix)
    {
        string directory = Path.Combine(Path.GetTempPath(), prefix + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    private static void Discard(string directory)
    {
        try
        {
            Directory.Delete(directory, recursive: true);
        }
        catch (Exception)
        {
            // A leftover temp directory is not a test failure.
        }
    }

    /// <summary>Runs a command to completion and returns its exit code and both streams.</summary>
    private static (int ExitCode, string Output, string Error) Run(string fileName, IReadOnlyList<string> arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using Process process = Process.Start(startInfo)
            ?? throw new InvalidOperationException("could not start " + fileName);
        Task<string> output = process.StandardOutput.ReadToEndAsync();
        Task<string> error = process.StandardError.ReadToEndAsync();
        process.WaitForExit((int)TimeSpan.FromSeconds(60).TotalMilliseconds);
        return (process.ExitCode, output.Result.Trim(), error.Result.Trim());
    }

    /// <summary>The stdout of a command that must have succeeded — its stderr is folded into the failure
    /// message, because a launcher that could not confine says why there and nowhere else.</summary>
    private static string Capture(string fileName, IReadOnlyList<string> arguments)
    {
        (int exitCode, string output, string error) = Run(fileName, arguments);
        exitCode.ShouldBe(0, fileName + " exited " + exitCode + ": " + error);
        return output;
    }

    /// <summary>Gates the network-enforcement test, on the same principle as
    /// <see cref="RequireFilesystemConfinement"/>. Linux keeps a real skip: an unprivileged network
    /// namespace genuinely depends on the kernel's configuration, so its absence is a platform fact.</summary>
    private static void RequireNetworkConfinement()
    {
        if (OperatingSystem.IsMacOS())
        {
            ScenarioSandbox.NetworkConfinementAvailable.ShouldBeTrue(
                "macOS ships /usr/bin/sandbox-exec, so network confinement being unavailable here is a "
                + "regression in the sandbox, not a fact about the platform");
            return;
        }

        if (!ScenarioSandbox.NetworkConfinementAvailable)
        {
            Assert.Skip("This host has no network mechanism the sandbox may use (no namespace of either "
                + "shape, and no Landlock network rules); the degradation reported instead is asserted by "
                + nameof(Confinement_this_platform_cannot_provide_is_reported_in_the_tree_and_never_fails_the_run)
                + ".");
        }
    }

    [Fact]
    public void A_plan_reports_a_degradation_for_exactly_what_this_platform_cannot_enforce()
    {
        string runDirectory = Path.Combine(Path.GetTempPath(), "koine-plan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(runDirectory);
        try
        {
            using ScenarioConfinement full = ScenarioSandbox.Plan(
                "koine", ["scenario-exec"], runDirectory, ScenarioSandboxOptions.Default);

            bool everything = ScenarioSandbox.FilesystemConfinementAvailable
                && ScenarioSandbox.NetworkConfinementAvailable;
            if (everything && full.Arguments.Contains(ScenarioSandbox.LandlockDenyNetworkOption))
            {
                // Linux's last-resort network rules cover TCP only (#1787), and the plan must say so.
                full.Degradations.ShouldBe([ScenarioSandbox.LinuxLandlockNetworkNote]);
            }
            else if (everything)
            {
                full.Degradations.ShouldBeEmpty();
            }
            else
            {
                full.Degradations.ShouldNotBeEmpty(
                    "a platform that cannot enforce everything must SAY which part it dropped");
            }

            // Nothing requested, nothing to degrade — and the command comes back untouched, which is what
            // makes "confinement off" a real state rather than a differently-worded confinement.
            using ScenarioConfinement none = ScenarioSandbox.Plan(
                "koine", ["scenario-exec"], runDirectory, ScenarioSandboxOptions.None);
            none.Degradations.ShouldBeEmpty();
            none.FileName.ShouldBe("koine");
            none.Arguments.ShouldBe(["scenario-exec"]);
            none.Environment.ShouldBeEmpty();
        }
        finally
        {
            try
            {
                Directory.Delete(runDirectory, recursive: true);
            }
            catch (Exception)
            {
                // A leftover temp directory is not a test failure.
            }
        }
    }

    // ------------------------------------------------------------------------
    // Windows Job Object (#1782): 194 lines of kernel32 P/Invoke over three hand-mirrored ABI structs
    // (field order and widths ARE the ABI) that shipped manually verified on macOS 26 but had never
    // executed against a real Windows kernel — an invisible-by-construction defect class per ADR 0012.
    // This is the floor: it asserts the interop itself works, not any behavioural ceiling (that is
    // Task 4's job, once a Windows stub child exists).
    // ------------------------------------------------------------------------

    [Fact]
    public void The_Windows_Job_Object_creates_and_confines_a_real_child_for_the_first_time_on_a_real_kernel()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("The Job Object is a Windows mechanism; this suite is running on "
                + RuntimeInformation.OSDescription + ".");
            return;
        }

        using WindowsJobObject? job = WindowsJobObject.TryCreate(
            1L << 30, TimeSpan.FromSeconds(30), out string? creationFailure);

        // A generous ceiling pair no trivial child can trip — this proves the ABI structs marshal
        // correctly and the job accepts them, not that the ceilings themselves are enforced.
        job.ShouldNotBeNull(creationFailure);
        creationFailure.ShouldBeNull();

        using Process child = Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            ArgumentList = { "/c", "exit 0" },
            UseShellExecute = false,
            CreateNoWindow = true,
        }) ?? throw new InvalidOperationException("could not start cmd.exe");

        // Assigned immediately after start, mirroring ScenarioExecutionHost.RunDetailed's own ordering
        // (confinement.Attach(child) right after Process.Start, before any wait) — the same race the
        // production path accepts (WindowsJobObject's doc comment), exercised for real rather than
        // assumed safe by never running.
        bool assigned = job.TryAssign(child, out string? assignFailure);

        child.WaitForExit((int)TimeSpan.FromSeconds(10).TotalMilliseconds);

        assigned.ShouldBeTrue(assignFailure);
        assignFailure.ShouldBeNull();
    }

    // ------------------------------------------------------------------------
    // Windows filesystem confinement (#1780): a low-integrity primary token, a low mandatory label on
    // the run directory, and a child built by hand with CreateProcessAsUser because Process.Start
    // cannot supply a token. Every assertion below runs for real on the sandbox-confinement job's
    // windows-latest leg (#1782) — this path is not shipped on reasoning about the documentation.
    // ------------------------------------------------------------------------

    [Fact]
    public void The_Windows_confined_launcher_settles_its_availability_and_labels_soft()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("The low-integrity token is a Windows mechanism; this suite is running on "
                + RuntimeInformation.OSDescription + ".");
            return;
        }

        bool available = WindowsConfinedProcess.Available;
        WindowsConfinedProcess.Available.ShouldBe(
            available, "availability is probed once and cached for the life of the process");
        available.ShouldBeTrue(
            "lowering a copy of your OWN token's integrity is a de-escalation, so it needs no privilege "
            + "and no elevation — an unavailable mechanism here is a regression, not a platform fact. "
            + "The probe said: " + (WindowsConfinedProcess.ProbeFailure ?? "<nothing>"));

        // Failing SOFT is the contract: a label that cannot be written comes back as a reason, never as
        // an exception, because the caller's next move is to degrade rather than to fail the run.
        string missing = Path.Combine(Path.GetTempPath(), "koine-absent-" + Guid.NewGuid().ToString("N"));
        WindowsConfinedProcess.TryLabelRunDirectory(missing, out string? missingFailure).ShouldBeFalse(
            "there is no directory there to label");
        missingFailure.ShouldNotBeNull("a refusal must say why, or the degradation note says nothing");

        string runDirectory = NewDirectory("koine-label-");
        try
        {
            WindowsConfinedProcess.TryLabelRunDirectory(runDirectory, out string? failure)
                .ShouldBeTrue(failure);
            failure.ShouldBeNull();
        }
        finally
        {
            Discard(runDirectory);
        }
    }

    [Fact]
    public async Task The_Windows_confined_child_round_trips_all_three_hand_plumbed_pipes()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("CreateProcessAsUser is a Windows mechanism; this suite is running on "
                + RuntimeInformation.OSDescription + ".");
            return;
        }

        // stdin -> stdout, the exact traffic ScenarioExecutionHost's protocol depends on. `sort` is the
        // shortest cmd.exe-native filter that needs no character cmd.exe would reinterpret.
        using (WindowsConfinedProcess? filter =
               WindowsConfinedProcess.TryStart(ConfinedCommand("sort"), out string? filterFailure))
        {
            filter.ShouldNotBeNull(filterFailure);
            filter.Resume();

            Task<string> output = filter.StandardOutput.ReadToEndAsync(Cancellation);
            Task<string> error = filter.StandardError.ReadToEndAsync(Cancellation);
            filter.StandardInput.Write("PIPE-OK\r\n");
            filter.StandardInput.Close();

            filter.Process.WaitForExit((int)PipeBudget.TotalMilliseconds).ShouldBeTrue(
                "a child that never exits here is the hand-plumbed-stdio deadlock: an inheritable HOST "
                + "pipe end the child holds open, so the read never sees EOF");
            (await Bounded(output)).Trim().ShouldBe("PIPE-OK");
            (await Bounded(error)).ShouldBeEmpty();
            filter.Process.ExitCode.ShouldBe(0);
        }

        // stderr and a non-zero exit code, which the host reads to tell a failed child from a silent one.
        string absent = Path.Combine(Path.GetTempPath(), "koine-absent-" + Guid.NewGuid().ToString("N"));
        using WindowsConfinedProcess? missing =
            WindowsConfinedProcess.TryStart(ConfinedCommand("type", absent), out string? missingFailure);
        missing.ShouldNotBeNull(missingFailure);
        missing.Resume();

        Task<string> missingOutput = missing.StandardOutput.ReadToEndAsync(Cancellation);
        Task<string> missingError = missing.StandardError.ReadToEndAsync(Cancellation);
        missing.StandardInput.Close();
        missing.Process.WaitForExit((int)PipeBudget.TotalMilliseconds).ShouldBeTrue();

        (await Bounded(missingError)).ShouldNotBeEmpty(
            "the child's stderr must reach the host, not the void");
        missing.Process.ExitCode.ShouldNotBe(0);
        (await Bounded(missingOutput)).ShouldBeEmpty();
    }

    [Fact]
    public void A_Windows_plan_enforces_the_writes_it_can_and_reports_the_network_it_cannot()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("This asserts the WINDOWS plan's two halves; running on "
                + RuntimeInformation.OSDescription + ".");
            return;
        }

        string runDirectory = NewDirectory("koine-plan-win-");
        try
        {
            using ScenarioConfinement plan = ScenarioSandbox.Plan(
                "koine", ["scenario-exec"], runDirectory, ScenarioSandboxOptions.Default);

            // The two halves are reported INDEPENDENTLY now. The single all-or-nothing sentence this
            // replaced would have gone on claiming the writes were unconfined after they stopped being —
            // a note that is wrong in the reassuring direction is worse than no note at all.
            plan.Degradations.ShouldNotContain(
                note => note.StartsWith("Filesystem confinement was not applied", StringComparison.Ordinal),
                "a low-integrity token IS the mechanism Windows was said to be missing");
            plan.Degradations.ShouldContain(
                note => note.StartsWith("Network confinement was not applied", StringComparison.Ordinal),
                "no mechanism the sandbox may use denies the network on Windows (issue #1780 task 1 "
                + "measured both candidates), so the run must SAY so rather than let the caps imply it");

            // Nothing asked for, nothing dropped — the network note included.
            using ScenarioConfinement none = ScenarioSandbox.Plan(
                "koine", ["scenario-exec"], runDirectory, ScenarioSandboxOptions.None);
            none.Degradations.ShouldBeEmpty();
        }
        finally
        {
            Discard(runDirectory);
        }
    }

    /// <summary>How long the confined-launch test waits for a child, and for the reads that follow it.
    /// Generous — the point is that a WEDGED pipe fails rather than hanging the whole CI job.</summary>
    private static readonly TimeSpan PipeBudget = TimeSpan.FromSeconds(30);

    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    /// <summary>Awaits <paramref name="read"/> with a deadline. A hand-plumbed pipe whose host end stayed
    /// inheritable never sees EOF, so an unbounded await here would be a hung job rather than a red
    /// test — the one failure mode this suite must not turn into silence.</summary>
    private static async Task<string> Bounded(Task<string> read) =>
        await read.WaitAsync(PipeBudget, Cancellation);

    /// <summary>A <c>cmd.exe</c> invocation for the confined-launch tests. Each argument is a SEPARATE
    /// list entry so nothing needs a quote or a caret — cmd.exe's <c>/c</c> does not read the
    /// backslash-escaped quotes the C runtime's quoting rules produce.</summary>
    private static ProcessStartInfo ConfinedCommand(params string[] arguments)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("COMSPEC")
                       ?? Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            WorkingDirectory = Path.GetTempPath(),
        };
        startInfo.ArgumentList.Add("/c");
        foreach (string argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        return startInfo;
    }

    private const string BashPath = "/bin/bash";

    /// <summary>What a probing stub reported, carried out in the result tree's <c>result</c> field — the
    /// one channel a confined child is guaranteed to have, since every file it might otherwise write to
    /// is exactly what the confinement is denying.</summary>
    private static string? Probed(ScenarioChildRun run) => run.Result["result"] as string;

    /// <summary>The POSIX-shell (or, on Windows, batch) form of a reference to environment variable
    /// <paramref name="name"/> — cmd.exe and POSIX shells spell this differently, and the JSON contract
    /// the two <see cref="Report"/> forms below produce has to embed whichever is native.</summary>
    private static string EnvRef(string name) =>
        OperatingSystem.IsWindows() ? "%" + name + "%" : "${" + name + "}";

    /// <summary>Shell (or, on Windows, batch) that prints a valid result tree carrying <paramref
    /// name="findings"/> as its result. Both forms produce byte-identical JSON shapes (issue #1782 Task
    /// 4) so the assertions that read them are shared, never duplicated per platform.</summary>
    private static string Report(string findings) =>
        OperatingSystem.IsWindows()
            ? "@echo {\"ok\":true,\"target\":\"Stub\",\"operation\":\"stub\",\"mode\":\"executed\","
              + "\"steps\":[],\"resultingState\":{},\"invariants\":[],\"result\":\"" + findings + "\",\"notes\":[]}\r\n"
            : "printf '{\"ok\":true,\"target\":\"Stub\",\"operation\":\"stub\",\"mode\":\"executed\","
              + "\"steps\":[],\"resultingState\":{},\"invariants\":[],\"result\":\"%s\",\"notes\":[]}' \""
              + findings + "\"\n";

    /// <summary>A minimal, valid result tree — everything the protocol reader needs from a stub child.
    /// Not a <c>const</c>: which form it renders as depends on the platform running it.</summary>
    private static string EchoResult =>
        OperatingSystem.IsWindows()
            ? "@echo {\"ok\":true,\"target\":\"Stub\",\"operation\":\"stub\",\"mode\":\"executed\","
              + "\"steps\":[],\"resultingState\":{},\"invariants\":[],\"result\":null,\"notes\":[]}\r\n"
            : "printf '%s' '{\"ok\":true,\"target\":\"Stub\",\"operation\":\"stub\",\"mode\":\"executed\","
              + "\"steps\":[],\"resultingState\":{},\"invariants\":[],\"result\":null,\"notes\":[]}'\n";

    /// <summary>The spinning body <see cref="A_child_that_burns_past_the_processor_ceiling_is_reported_as_a_cap_not_a_timeout"/>
    /// and its control need — a tight loop with no syscall a shell/batch interpreter could block on.</summary>
    private static string SpinLoop() =>
        OperatingSystem.IsWindows() ? ":loop\r\ngoto loop\r\n" : "while :; do :; done\n";

    /// <summary>Runs a stub child under <paramref name="options"/>, restoring the command override
    /// afterwards so no other test in this class inherits it.</summary>
    private static ScenarioChildRun RunStub(string stub, ScenarioSandboxOptions options, TimeSpan? budget = null)
    {
        string? previousCommand = Environment.GetEnvironmentVariable(ScenarioExecutionHost.CommandOverrideVariable);
        string? previousArgs = Environment.GetEnvironmentVariable(ScenarioExecutionHost.ArgumentsOverrideVariable);
        if (OperatingSystem.IsWindows())
        {
            // CreateProcess cannot launch a .cmd directly with UseShellExecute false (the sandbox always
            // spawns that way) — cmd.exe has to be the executable, with the stub as its /c argument. The
            // leading-argument override exists for exactly this "muxer plus a path" shape. /q turns off
            // command echo, which is ON by default for a batch file NOT started interactively — without
            // it, cmd.exe writes its own "<cwd>>command" line to stdout ahead of anything the stub prints,
            // and the protocol reader sees that instead of JSON.
            string comspec = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
            Environment.SetEnvironmentVariable(ScenarioExecutionHost.CommandOverrideVariable, comspec);
            Environment.SetEnvironmentVariable(ScenarioExecutionHost.ArgumentsOverrideVariable, "/q /c " + stub);
        }
        else
        {
            Environment.SetEnvironmentVariable(ScenarioExecutionHost.CommandOverrideVariable, stub);
        }

        try
        {
            return ScenarioExecutionHost.RunDetailed(
                TrivialSources(), TrivialScenario(), budget ?? CapBudget, options);
        }
        finally
        {
            Environment.SetEnvironmentVariable(ScenarioExecutionHost.CommandOverrideVariable, previousCommand);
            Environment.SetEnvironmentVariable(ScenarioExecutionHost.ArgumentsOverrideVariable, previousArgs);
        }
    }

    /// <summary>Writes an executable stub child — POSIX-sh unless a richer shell is asked for, or (on
    /// Windows) a <c>.cmd</c> invoked BY EXTENSION, never by a shebang line, which means nothing there.</summary>
    private static string WriteStub(string body, string interpreter = "/bin/sh")
    {
        if (OperatingSystem.IsWindows())
        {
            string cmdPath = Path.Combine(Path.GetTempPath(), "koine-stub-" + Guid.NewGuid().ToString("N") + ".cmd");
            File.WriteAllText(cmdPath, body);

            // RunStub carries this path through ArgumentsOverrideVariable, which — per its own documented
            // contract — splits on spaces; Path.GetTempPath() is under the user profile and a space there
            // ("C:\Users\Jane Doe\...") is ordinary, not exotic. The 8.3 short form has none, by
            // construction. A failure (8dot3 generation disabled on this volume) falls back to the long
            // path — no worse than before this existed, just not improved.
            return WindowsShortPath(cmdPath) ?? cmdPath;
        }

        string path = Path.Combine(Path.GetTempPath(), "koine-stub-" + Guid.NewGuid().ToString("N") + ".sh");
        File.WriteAllText(path, "#!" + interpreter + "\n" + body);
        File.SetUnixFileMode(
            path,
            UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        return path;
    }

    /// <summary>The 8.3 short form of <paramref name="path"/>, or <c>null</c> if it could not be resolved
    /// (8dot3 name generation disabled on the volume, or any other failure) — callers fall back to the
    /// long path in that case.</summary>
    private static string? WindowsShortPath(string path)
    {
        var buffer = new System.Text.StringBuilder(260);
        uint length = GetShortPathNameW(path, buffer, (uint)buffer.Capacity);
        return length > 0 && length < buffer.Capacity ? buffer.ToString() : null;
    }

#pragma warning disable SYSLIB1054 // no source-generated LibraryImport for this one Windows-only helper.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetShortPathNameW(string longPath, System.Text.StringBuilder shortPath, uint bufferLength);
#pragma warning restore SYSLIB1054

    /// <summary>Gates the genuinely POSIX-specific stub tests: the network probe (needs bash's
    /// <c>/dev/tcp</c> pseudo-device) and the filesystem-write probe (its POSIX-only <see
    /// cref="WriteProbe"/> body was not given a Windows form). Every OTHER stub-based behavioural
    /// assertion now has a Windows form too (issue #1782 Task 4): <see cref="WriteStub"/>, <see
    /// cref="Report"/> and <see cref="EchoResult"/> all branch on platform instead of assuming POSIX.</summary>
    private static void RequireUnixStubs()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Skip("This probe needs a POSIX shell feature (bash's /dev/tcp) with no Windows equivalent.");
        }
    }

    private static void Forget(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception)
        {
            // A leftover temp file is not a test failure.
        }
    }

    /// <summary>Polls (bounded) until <paramref name="directory"/> is gone — the host's own cleanup retries
    /// for a couple of seconds, so the assertion waits at least as long before calling it a leak.</summary>
    private static bool DirectoryIsGone(string directory)
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            if (!Directory.Exists(directory))
            {
                return true;
            }

            Thread.Sleep(100);
        }

        return false;
    }

    /// <summary>Polls (bounded) until <paramref name="pid"/> names no live process.</summary>
    private static bool ProcessIsGone(int pid)
    {
        for (int attempt = 0; attempt < 50; attempt++)
        {
            try
            {
                using Process process = Process.GetProcessById(pid);
                if (process.HasExited)
                {
                    return true;
                }
            }
            catch (ArgumentException)
            {
                return true; // no process with that id — the kill landed
            }
            catch (InvalidOperationException)
            {
                return true;
            }

            Thread.Sleep(100);
        }

        return false;
    }
}
