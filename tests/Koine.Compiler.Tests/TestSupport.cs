using System.Collections;
using System.Diagnostics;
using System.Net.Http;
using System.Reflection;
using System.Runtime.Loader;
using System.Text;
using System.Text.RegularExpressions;
using Koine.Compiler.Emit;
using Koine.Execution;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;

namespace Koine.Compiler.Tests;

/// <summary>Shared fixtures and a Roslyn-based compiler for emitter meta-tests.</summary>
public static class TestSupport
{
    /// <summary>The §4.2 acceptance fixture, copied next to the test assembly.</summary>
    public static string BillingFixture =>
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "billing.koi"));

    /// <summary>
    /// Resolves a path relative to the repository root (the directory holding <c>Koine.slnx</c>),
    /// found by walking up from the test assembly's location — never a hardcoded absolute path or a
    /// CWD assumption, so it runs the same from any working directory or build layout.
    /// </summary>
    public static string RepoPath(string relative)
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Koine.slnx")))
            {
                return Path.Combine(dir.FullName, relative);
            }
        }

        throw new DirectoryNotFoundException(
            $"could not locate the repo root (a directory containing Koine.slnx) walking up from {AppContext.BaseDirectory}");
    }

    /// <summary>Reads a generated smart-enum member (a public static readonly field) by name.</summary>
    public static object EnumValue(Type enumType, string name) =>
        enumType.GetField(name, BindingFlags.Public | BindingFlags.Static)!.GetValue(null)!;

    /// <summary>
    /// Yields each framed JSON-RPC message body from a raw <c>Content-Length</c>-framed LSP session
    /// transcript. Shared by the LSP wire tests so the framing logic lives in one place (issue #304).
    /// </summary>
    public static IEnumerable<string> JsonRpcFrames(string transcript)
    {
        var i = 0;
        while (true)
        {
            var marker = transcript.IndexOf("Content-Length: ", i, StringComparison.Ordinal);
            if (marker < 0)
            {
                yield break;
            }

            var numStart = marker + "Content-Length: ".Length;
            var numEnd = transcript.IndexOf("\r\n", numStart, StringComparison.Ordinal);
            var len = int.Parse(transcript.Substring(numStart, numEnd - numStart));
            var bodyStart = transcript.IndexOf("\r\n\r\n", numEnd, StringComparison.Ordinal) + 4;
            yield return transcript.Substring(bodyStart, len);
            i = bodyStart + len;
        }
    }

    /// <summary>Concatenates emitted files (path + contents), ordered by path, for snapshots.</summary>
    public static string Render(IEnumerable<EmittedFile> files)
    {
        var sb = new StringBuilder();
        foreach (var f in files.OrderBy(f => f.RelativePath, StringComparer.Ordinal))
        {
            sb.Append("// ==== ").Append(f.RelativePath).Append(" ====\n");
            sb.Append(f.Contents);
            if (!f.Contents.EndsWith('\n'))
            {
                sb.Append('\n');
            }

            sb.Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>
    /// Compiles emitted C# in-memory with Roslyn against the running framework's
    /// reference set. Returns the loaded assembly on success, or the error list.
    /// <para>When <paramref name="runRegexGenerator"/> is set, the in-box
    /// <c>System.Text.RegularExpressions.Generator</c> source generator is run over the compilation first,
    /// so a <c>[GeneratedRegex]</c> partial method gets its implementing body (issue #795) — without it the
    /// declaration-only partial method fails the compile, which is exactly what proves the generator ran.
    /// The generator is a no-op for code that contains no <c>[GeneratedRegex]</c>, so callers that don't
    /// need it leave it off and stay byte-identical to before.</para>
    /// </summary>
    /// <remarks>
    /// The machinery itself now lives in <see cref="GeneratedAssemblyCompiler"/> (the product-side
    /// <c>Koine.Execution</c> assembly, issue #236) so the scenario runner and the meta-tests share one
    /// harness; this stays as the suite's spelling of it — same signature, same default load context
    /// (<see cref="AssemblyLoadContext.Default"/>), so every existing meta-test is unaffected.
    /// </remarks>
    public static (Assembly? Assembly, IReadOnlyList<string> Errors) Compile(
        IEnumerable<EmittedFile> files, bool runRegexGenerator = false) =>
        GeneratedAssemblyCompiler.Compile(
            files as IReadOnlyList<EmittedFile> ?? files.ToList(), runRegexGenerator);

    /// <summary>
    /// A compiled-and-loaded generated model wired to a fresh SQLite in-memory database, so an emitter
    /// meta-test can prove the EF Core Infrastructure layer (issue #128) actually MATERIALIZES — insert
    /// a row then query it back — not merely that it compiles (which the Roslyn <see cref="Compile"/>
    /// harness already proves). The in-memory database lives only as long as the single shared
    /// connection stays open, so every <see cref="NewContext"/> sees the same store; the harness owns
    /// that connection and closes it on <see cref="Dispose"/>.
    /// </summary>
    public sealed class EfRoundTripHarness : IDisposable
    {
        private readonly SqliteConnection _connection;
        private bool _schemaCreated;

        /// <summary>The loaded assembly the emitted infrastructure compiled into.</summary>
        public Assembly Assembly { get; }

        /// <summary>The generated <c>DbContext</c> type this harness builds contexts for.</summary>
        public Type ContextType { get; }

        private EfRoundTripHarness(Assembly assembly, Type contextType, SqliteConnection connection)
        {
            Assembly = assembly;
            ContextType = contextType;
            _connection = connection;
        }

        /// <summary>
        /// Compiles the emitted files, loads the assembly, and opens a SQLite in-memory connection bound
        /// to the generated <c>DbContext</c> named <paramref name="dbContextTypeName"/>. Throws with the
        /// compiler errors when emission does not compile, so a broken emit fails loudly here rather than
        /// surfacing as a confusing reflection error later.
        /// </summary>
        public static EfRoundTripHarness Create(IEnumerable<EmittedFile> files, string dbContextTypeName)
        {
            var (assembly, errors) = Compile(files);
            if (assembly is null)
            {
                throw new InvalidOperationException(
                    "the generated infrastructure did not compile:\n" + string.Join("\n", errors));
            }

            var contextType = assembly.GetTypes().Single(t => t.Name == dbContextTypeName);
            var connection = new SqliteConnection("DataSource=:memory:");
            connection.Open();
            return new EfRoundTripHarness(assembly, contextType, connection);
        }

        /// <summary>The single generated type with the given simple name (namespace-agnostic).</summary>
        public Type Type(string simpleName) => Assembly.GetTypes().Single(t => t.Name == simpleName);

        /// <summary>
        /// A fresh <see cref="DbContext"/> over the shared in-memory connection. The first call creates
        /// the schema (<c>EnsureCreated</c>); later calls reuse it, so a write context and a read context
        /// see the same database — exactly the insert-then-query shape a round-trip test needs.
        /// </summary>
        public DbContext NewContext()
        {
            var builderType = typeof(DbContextOptionsBuilder<>).MakeGenericType(ContextType);
            var builder = (DbContextOptionsBuilder)Activator.CreateInstance(builderType)!;
            builder.UseSqlite(_connection);
            // DbContextOptionsBuilder<TContext> shadows the base Options with `new` (it returns the
            // strongly-typed DbContextOptions<TContext> the generated ctor needs), so resolve the
            // DECLARED property to avoid an ambiguous match against the base's Options.
            var options = builderType
                .GetProperty("Options", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!
                .GetValue(builder)!;
            var context = (DbContext)Activator.CreateInstance(ContextType, options)!;
            if (!_schemaCreated)
            {
                context.Database.EnsureCreated();
                _schemaCreated = true;
            }

            return context;
        }

        /// <summary>Every persisted entity of <paramref name="entityType"/>, materialized from the store.</summary>
        public static IReadOnlyList<object> Query(DbContext context, Type entityType)
        {
            var set = typeof(DbContext)
                .GetMethods()
                .Single(m => m.Name == nameof(DbContext.Set) && m.IsGenericMethodDefinition && m.GetParameters().Length == 0)
                .MakeGenericMethod(entityType)
                .Invoke(context, null)!;
            return ((IEnumerable)set).Cast<object>().ToList();
        }

        public void Dispose() => _connection.Dispose();
    }

    /// <summary>
    /// Compiles <paramref name="files"/> together with a caller-supplied C# <paramref name="driverSource"/>
    /// (the same driver-script shape as <see cref="RunPython"/>/<see cref="RunTypeScript"/>) and boots the
    /// driver's <c>ApiHostDriver.Build()</c> factory — expected to return a <see cref="WebApplication"/>
    /// wired with <c>UseTestServer()</c> — so an emitter meta-test can prove the emitted <c>api</c> layer's
    /// Minimal-API endpoints work over a real, in-process HTTP request/response cycle (issue #1591), not
    /// merely that they Roslyn-compile (<see cref="Compile"/>). The driver has to be compiled ALONGSIDE the
    /// emitted files (as one more syntax tree), rather than referenced from this project, because it needs
    /// direct source-level access to per-model generated types (<c>IUnitOfWork</c>, the aggregate, its
    /// repository) that exist only inside that one dynamic compilation. Throws with the compiler errors when
    /// the combined source does not compile, mirroring <see cref="EfRoundTripHarness.Create"/>.
    /// </summary>
    public static ApiHostHarness RunApi(IEnumerable<EmittedFile> files, string driverSource)
    {
        var allFiles = files.Append(new EmittedFile("__ApiHostDriver.cs", driverSource)).ToList();
        var (assembly, errors) = Compile(allFiles);
        if (assembly is null)
        {
            throw new InvalidOperationException(
                "the generated api host did not compile:\n" + string.Join("\n", errors));
        }

        var driverType = assembly.GetTypes().Single(t => t.Name == "ApiHostDriver");
        var buildMethod = driverType.GetMethod("Build", BindingFlags.Public | BindingFlags.Static)
            ?? throw new InvalidOperationException("ApiHostDriver has no public static Build() method");
        var app = (WebApplication)buildMethod.Invoke(null, null)!;
        return new ApiHostHarness(app);
    }

    /// <summary>
    /// An in-process ASP.NET Core Minimal-API host booted over emitted <c>api</c>-layer C# via
    /// <see cref="RunApi"/>, exposing an <see cref="HttpClient"/> wired directly to the in-process test
    /// server so a meta-test can issue real HTTP requests. Disposing stops the host.
    /// </summary>
    public sealed class ApiHostHarness : IDisposable
    {
        private readonly WebApplication _app;

        /// <summary>An <see cref="HttpClient"/> talking to the in-process test server.</summary>
        public HttpClient Client { get; }

        internal ApiHostHarness(WebApplication app)
        {
            _app = app;
            Client = app.GetTestClient();
        }

        public void Dispose()
        {
            Client.Dispose();
            _app.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }

    /// <summary>The env var that opts conformance suites into REQUIRING every target toolchain.</summary>
    internal const string RequireConformanceEnvVar = "KOINE_REQUIRE_CONFORMANCE";

    /// <summary>
    /// Parses a <see cref="RequireConformanceEnvVar"/> value: truthy = <c>1</c> or <c>true</c>
    /// (case-insensitive); anything else, including <c>null</c>/empty, is <c>false</c>. Pure (takes the
    /// value rather than reading the environment) so the branch logic can be unit-tested without mutating
    /// the process-wide environment — which would otherwise risk leaking into a parallel conformance suite.
    /// </summary>
    internal static bool ParseRequireConformance(string? value) =>
        value is { Length: > 0 } v && (v == "1" || v.Equals("true", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// Whether the conformance suites must REQUIRE every target toolchain to be present, reading
    /// <see cref="RequireConformanceEnvVar"/> live (see <see cref="ParseRequireConformance"/>). CI sets
    /// this so a missing toolchain is a hard failure rather than a silent skip; locally it is unset so the
    /// suite stays green without foreign toolchains.
    /// </summary>
    public static bool RequireConformance =>
        ParseRequireConformance(Environment.GetEnvironmentVariable(RequireConformanceEnvVar));

    /// <summary>
    /// The single decision point every conformance suite funnels its "is the target toolchain present?"
    /// check through, so no target can silently no-op. Delegates to
    /// <see cref="RequireOrSkip(bool, string, bool)"/> with the live <see cref="RequireConformance"/> flag.
    /// </summary>
    public static void RequireOrSkip(bool toolchainAvailable, string notice) =>
        RequireOrSkip(toolchainAvailable, notice, RequireConformance);

    /// <summary>
    /// Three-way decision, with <paramref name="requireConformance"/> supplied explicitly so the branch
    /// logic is unit-testable without touching the process environment:
    /// <list type="bullet">
    /// <item><description><paramref name="toolchainAvailable"/> is <c>true</c> → returns, letting the
    /// caller run its real type-check assertion.</description></item>
    /// <item><description>absent and <paramref name="requireConformance"/> is set → <see cref="Assert.Fail"/>
    /// with <paramref name="notice"/>, turning a missing toolchain into a red test (CI's contract).</description></item>
    /// <item><description>absent and the flag is off → <see cref="Assert.Skip"/> with
    /// <paramref name="notice"/>, surfacing the gap as xUnit <c>Skipped</c> rather than a false Passed.</description></item>
    /// </list>
    /// </summary>
    internal static void RequireOrSkip(bool toolchainAvailable, string notice, bool requireConformance)
    {
        if (toolchainAvailable)
        {
            return;
        }

        if (requireConformance)
        {
            Assert.Fail(notice);
        }
        else
        {
            Assert.Skip(notice);
        }
    }

    /// <summary>
    /// Result of a TypeScript type-check run. <see cref="ToolchainAvailable"/> is false when
    /// no <c>tsc</c> could be located locally — callers should SKIP (not fail) in that case so
    /// <c>dotnet test</c> stays green without a Node/TypeScript toolchain. When the toolchain IS
    /// available, <see cref="Ok"/> reflects whether <c>tsc --noEmit --strict</c> reported errors.
    /// </summary>
    public readonly record struct TypeScriptCheck(bool ToolchainAvailable, bool Ok, IReadOnlyList<string> Errors)
    {
        /// <summary>A skipped result: no toolchain present, so nothing was verified.</summary>
        public static TypeScriptCheck Skipped { get; } =
            new(ToolchainAvailable: false, Ok: false, Errors: Array.Empty<string>());
    }

    /// <summary>
    /// Writes the emitted <c>.ts</c> files to a fresh temp directory and type-checks them with
    /// <c>tsc --noEmit --strict</c> (the same role the Roslyn <see cref="Compile"/> harness plays
    /// for C#). When no <c>tsc</c> is found the result is <see cref="TypeScriptCheck.Skipped"/>
    /// (<see cref="TypeScriptCheck.ToolchainAvailable"/> == false) so the suite stays green without
    /// a TypeScript toolchain — it NEVER silently passes a real error and NEVER fails merely because
    /// <c>tsc</c> is missing. CI is expected to have the toolchain and therefore actually run the check.
    /// </summary>
    public static TypeScriptCheck TypeCheckTypeScript(IEnumerable<EmittedFile> files)
    {
        if (ResolveTsc() is not { } tsc)
        {
            return TypeScriptCheck.Skipped;
        }

        // Materialize once: the source is enumerated several times below (write loop, tsconfig
        // probe, file-list build), so guard against re-enumerating a lazy IEnumerable.
        var fileList = files.ToList();

        string root = Path.Combine(Path.GetTempPath(), "koine-tsc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (EmittedFile f in fileList)
            {
                string path = Path.Combine(root, f.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, f.Contents);
            }

            var arguments = new List<string>(tsc.Arguments);

            // When the emitter shipped a tsconfig.json, type-check via `tsc -p .` so the test
            // validates EXACTLY the configuration users get (target/lib/strict all live there).
            // Otherwise (hand-authored fixtures with no tsconfig) pass the flags + file list.
            var hasTsconfig = fileList.Any(f => string.Equals(f.RelativePath, "tsconfig.json", StringComparison.OrdinalIgnoreCase));
            if (hasTsconfig)
            {
                arguments.Add("-p");
                arguments.Add(".");
            }
            else
            {
                arguments.Add("--noEmit");
                arguments.Add("--strict");
                arguments.Add("--target");
                arguments.Add("ES2022");
                arguments.Add("--module");
                arguments.Add("ESNext");
                arguments.Add("--moduleResolution");
                arguments.Add("bundler");
                arguments.AddRange(fileList
                    .Where(f => f.RelativePath.EndsWith(".ts", StringComparison.OrdinalIgnoreCase))
                    .Select(f => f.RelativePath));
            }

            if (RunProcess(tsc.FileName, arguments, workingDirectory: root) is not { } run)
            {
                // The resolved tsc refused to launch (e.g. a broken shebang). Treat as no toolchain.
                return TypeScriptCheck.Skipped;
            }

            if (run.ExitCode == 0)
            {
                return new TypeScriptCheck(ToolchainAvailable: true, Ok: true, Array.Empty<string>());
            }

            var errors = (run.StdOut + run.StdErr)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            return new TypeScriptCheck(ToolchainAvailable: true, Ok: false, errors);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>
    /// Result of transpiling emitted TypeScript with <c>tsc</c> and executing it with <c>node</c>
    /// against a caller-supplied driver script. <see cref="ToolchainAvailable"/> is false when no
    /// Node/<c>tsc</c> toolchain could be located; <see cref="Ok"/> reflects whether the transpile and
    /// the node run both exited zero. <see cref="Stdout"/> carries the driver's captured output for the
    /// caller to assert against.
    /// </summary>
    public readonly record struct NodeRun(bool ToolchainAvailable, bool Ok, string Stdout, IReadOnlyList<string> Errors)
    {
        /// <summary>A skipped result: no toolchain present, so nothing was executed.</summary>
        public static NodeRun Skipped { get; } =
            new(ToolchainAvailable: false, Ok: false, Stdout: string.Empty, Errors: Array.Empty<string>());
    }

    /// <summary>
    /// Writes the emitted TypeScript to a fresh temp directory alongside a caller-supplied
    /// <paramref name="driver"/> script (saved as <c>__driver.ts</c>), transpiles everything with
    /// <c>tsc</c>, and executes the result with <c>node</c> — the TypeScript analogue of
    /// <see cref="RunPython"/>, for runtime hazards a type-check alone can't see (e.g. whether a
    /// rounding rule actually evaluates to the expected number, not just that it type-checks). The
    /// emitted code uses ESM with extensionless relative imports, so the temp directory is marked as an
    /// ESM package with a resolve hook that appends <c>.js</c> for Node to load the transpiled output
    /// as-is. When no Node/<c>tsc</c> toolchain is found the result is <see cref="NodeRun.Skipped"/> so
    /// the suite stays green without one; CI installs the toolchain and runs this for real.
    /// </summary>
    public static NodeRun RunTypeScript(IEnumerable<EmittedFile> files, string driver)
    {
        if (ResolveTsc() is not { } tsc || ResolveNode() is not { } node)
        {
            return NodeRun.Skipped;
        }

        var fileList = files.ToList();
        string root = Path.Combine(Path.GetTempPath(), "koine-tsrun-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (EmittedFile f in fileList)
            {
                // Transpile by passing .ts files explicitly rather than via the emitter's shipped
                // tsconfig.json (a present-but-unused tsconfig makes tsc error with TS5112).
                if (string.Equals(f.RelativePath, "tsconfig.json", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string path = Path.Combine(root, f.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, f.Contents);
            }

            File.WriteAllText(Path.Combine(root, "package.json"), "{ \"type\": \"module\" }\n");
            File.WriteAllText(Path.Combine(root, "__loader.mjs"), EsmExtensionLoader);
            File.WriteAllText(Path.Combine(root, "__register.mjs"),
                "import { register } from 'node:module';\nregister('./__loader.mjs', import.meta.url);\n");
            File.WriteAllText(Path.Combine(root, "__driver.ts"), driver);

            var tscArgs = new List<string>(tsc.Arguments)
            {
                "--target", "ES2022", "--module", "ESNext", "--moduleResolution", "bundler",
                "--strict", "--skipLibCheck",
            };
            tscArgs.AddRange(Directory.GetFiles(root, "*.ts", SearchOption.AllDirectories)
                .Select(ts => Path.GetRelativePath(root, ts)));

            if (RunProcess(tsc.FileName, tscArgs, root) is not { } tscRun)
            {
                return NodeRun.Skipped;
            }
            if (tscRun.ExitCode != 0)
            {
                var tscErrors = (tscRun.StdOut + tscRun.StdErr)
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                return new NodeRun(ToolchainAvailable: true, Ok: false, Stdout: string.Empty, Errors: tscErrors);
            }

            var nodeArgs = new List<string>(node.Arguments) { "--import", "./__register.mjs", "__driver.js" };
            if (RunProcess(node.FileName, nodeArgs, root) is not { } nodeRun)
            {
                return NodeRun.Skipped;
            }
            if (nodeRun.ExitCode != 0)
            {
                var nodeErrors = (nodeRun.StdOut + nodeRun.StdErr)
                    .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToList();
                return new NodeRun(ToolchainAvailable: true, Ok: false, Stdout: nodeRun.StdOut, Errors: nodeErrors);
            }

            return new NodeRun(ToolchainAvailable: true, Ok: true, Stdout: nodeRun.StdOut, Errors: Array.Empty<string>());
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>
    /// An ESM resolve hook that appends <c>.js</c> to extensionless relative specifiers, so Node can
    /// load the transpiled emitter output (whose imports are extensionless, e.g.
    /// <c>'./value-objects/Money'</c>) without rewriting the generated code.
    /// </summary>
    private const string EsmExtensionLoader = """
        export async function resolve(specifier, context, nextResolve) {
          if ((specifier.startsWith('./') || specifier.startsWith('../')) && !/\.[mc]?js$/.test(specifier)) {
            try { return await nextResolve(specifier + '.js', context); } catch { /* fall through */ }
          }
          return nextResolve(specifier, context);
        }
        """;

    /// <summary>
    /// Locates a usable <c>node</c>: an explicit <c>KOINE_NODE</c> override (always wins), otherwise a
    /// direct <c>node</c> on PATH. Returns <c>null</c> when neither works so the caller can skip.
    /// </summary>
    internal static ToolInvocation? ResolveNode()
    {
        if (Environment.GetEnvironmentVariable("KOINE_NODE") is { Length: > 0 } overrideNode)
        {
            return new ToolInvocation(overrideNode, Array.Empty<string>());
        }

        return OnPath("node") is { } node ? new ToolInvocation(node, Array.Empty<string>()) : null;
    }

    /// <summary>
    /// Result of a Python type-check run. <see cref="ToolchainAvailable"/> is false when no
    /// <c>mypy</c> could be located locally — callers should SKIP (not fail) in that case so
    /// <c>dotnet test</c> stays green without a mypy toolchain. When the toolchain IS available,
    /// <see cref="Ok"/> reflects whether <c>mypy</c> reported errors.
    /// </summary>
    public readonly record struct PythonCheck(bool ToolchainAvailable, bool Ok, IReadOnlyList<string> Errors)
    {
        /// <summary>A skipped result: no toolchain present, so nothing was verified.</summary>
        public static PythonCheck Skipped { get; } =
            new(ToolchainAvailable: false, Ok: false, Errors: Array.Empty<string>());
    }

    /// <summary>
    /// Writes the emitted Python files to a fresh temp directory and type-checks them with
    /// <c>mypy</c> (the same role the Roslyn <see cref="Compile"/> harness plays for C#). When an
    /// emitted <c>mypy.ini</c> is present the check runs <c>mypy --config-file mypy.ini .</c> so it
    /// validates EXACTLY the configuration users get; otherwise it runs <c>mypy --strict .</c>
    /// (the analogue of the TypeScript <c>tsc -p .</c> vs explicit-flags split). When no <c>mypy</c>
    /// is found the result is <see cref="PythonCheck.Skipped"/> (<see cref="PythonCheck.ToolchainAvailable"/>
    /// == false) so the suite stays green without a Python toolchain — it NEVER silently passes a real
    /// error and NEVER fails merely because <c>mypy</c> is missing. CI is expected to have the toolchain
    /// and therefore actually run the check.
    /// </summary>
    public static PythonCheck TypeCheckPython(IEnumerable<EmittedFile> files)
    {
        var fileList = files.ToList();
        if (ResolveMypy() is not { } mypy)
        {
            return PythonCheck.Skipped;
        }

        string root = Path.Combine(Path.GetTempPath(), "koine-mypy-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (EmittedFile f in fileList)
            {
                string path = Path.Combine(root, f.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, f.Contents);
            }

            var args = new List<string>(mypy.Arguments);

            // When the emitter shipped a mypy.ini, type-check via `--config-file mypy.ini .` so the
            // test validates EXACTLY the configuration users get (strict flags / python_version live
            // there). Otherwise (hand-authored fixtures with no config) pass `--strict .`.
            bool hasConfig = fileList.Any(f => string.Equals(f.RelativePath, "mypy.ini", StringComparison.OrdinalIgnoreCase));
            if (hasConfig)
            {
                args.Add("--config-file");
                args.Add("mypy.ini");
                args.Add(".");
            }
            else
            {
                args.Add("--strict");
                args.Add(".");
            }

            if (RunProcess(mypy.FileName, args, root) is not { } run)
            {
                // The resolved mypy refused to launch (e.g. a broken shebang). Treat as no toolchain.
                return PythonCheck.Skipped;
            }

            if (run.ExitCode == 0)
            {
                return new PythonCheck(ToolchainAvailable: true, Ok: true, Array.Empty<string>());
            }

            var errors = (run.StdOut + run.StdErr)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            return new PythonCheck(ToolchainAvailable: true, Ok: false, errors);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>
    /// Parses every emitted <c>.py</c> file with <c>ast.parse</c> via a resolved Python interpreter —
    /// an always-on syntax gate that catches malformed emission even without a type-checker. When no
    /// interpreter is found the result is <see cref="PythonCheck.Skipped"/> so the suite stays green.
    /// The resolver prefers a versioned <c>python3.11+</c> over bare <c>python3</c> because the system
    /// <c>python3</c> may be 3.9, which cannot parse <c>match</c> statements (3.11+ syntax).
    /// </summary>
    public static PythonCheck SyntaxCheckPython(IEnumerable<EmittedFile> files)
    {
        var fileList = files.ToList();
        if (ResolvePython() is not { } python)
        {
            return PythonCheck.Skipped;
        }

        string root = Path.Combine(Path.GetTempPath(), "koine-pyast-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var pyFiles = new List<string>();
            foreach (EmittedFile f in fileList)
            {
                string path = Path.Combine(root, f.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, f.Contents);
                if (f.RelativePath.EndsWith(".py", StringComparison.OrdinalIgnoreCase))
                {
                    pyFiles.Add(path);
                }
            }

            if (pyFiles.Count == 0)
            {
                // Nothing to parse — vacuously OK (a toolchain was found).
                return new PythonCheck(ToolchainAvailable: true, Ok: true, Array.Empty<string>());
            }

            // One invocation that reads + ast.parse()s every path, reporting the first failure.
            const string script =
                "import ast, sys\n" +
                "for p in sys.argv[1:]:\n" +
                "    with open(p, 'r', encoding='utf-8') as fh:\n" +
                "        src = fh.read()\n" +
                "    try:\n" +
                "        ast.parse(src, filename=p)\n" +
                "    except SyntaxError as e:\n" +
                "        print(f'{p}: {e}', file=sys.stderr)\n" +
                "        sys.exit(1)\n";

            var args = new List<string>(python.Arguments) { "-c", script };
            args.AddRange(pyFiles);

            if (RunProcess(python.FileName, args, root) is not { } run)
            {
                return PythonCheck.Skipped;
            }

            if (run.ExitCode == 0)
            {
                return new PythonCheck(ToolchainAvailable: true, Ok: true, Array.Empty<string>());
            }

            var errors = (run.StdOut + run.StdErr)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            return new PythonCheck(ToolchainAvailable: true, Ok: false, errors);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>
    /// Writes the emitted Python files to a fresh temp directory and EXECUTES <paramref name="driver"/>
    /// against them — the Python analogue of the Roslyn run-the-emitted-code meta-test, for runtime
    /// hazards that <c>mypy</c>/<c>ast.parse</c> can't see (e.g. a frozen dataclass that type-checks
    /// fine but throws <c>TypeError: unhashable type: 'dict'</c> when hashed). The driver runs as a
    /// script in the package root, so it imports the emitted modules directly. When no interpreter is
    /// found the result is <see cref="PythonCheck.Skipped"/> so the suite stays green without a Python
    /// toolchain; when one IS present a non-zero exit (an uncaught exception) yields <c>Ok == false</c>
    /// with stdout/stderr captured.
    /// </summary>
    public static PythonCheck RunPython(IEnumerable<EmittedFile> files, string driver)
    {
        var fileList = files.ToList();
        if (ResolvePython() is not { } python)
        {
            return PythonCheck.Skipped;
        }

        string root = Path.Combine(Path.GetTempPath(), "koine-pyrun-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (EmittedFile f in fileList)
            {
                string path = Path.Combine(root, f.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, f.Contents);
            }

            string driverPath = Path.Combine(root, "_koine_driver.py");
            File.WriteAllText(driverPath, driver);

            var args = new List<string>(python.Arguments) { driverPath };
            if (RunProcess(python.FileName, args, root) is not { } run)
            {
                return PythonCheck.Skipped;
            }

            if (run.ExitCode == 0)
            {
                return new PythonCheck(ToolchainAvailable: true, Ok: true, Array.Empty<string>());
            }

            var errors = (run.StdOut + run.StdErr)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            return new PythonCheck(ToolchainAvailable: true, Ok: false, errors);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>How to invoke a tool: a program plus leading arguments (e.g. <c>python -m mypy</c>).</summary>
    internal readonly record struct ToolInvocation(string FileName, IReadOnlyList<string> Arguments);

    /// <summary>
    /// Locates a usable <c>mypy</c>: an explicit <c>KOINE_MYPY</c> override (always wins), a direct
    /// <c>mypy</c> on PATH, or <c>&lt;python&gt; -m mypy</c> via a resolved interpreter. Returns
    /// <c>null</c> when none works so the caller can skip. Each candidate launch is probed in a
    /// try/catch: a candidate whose process refuses to start (e.g. a <c>mypy</c> on PATH with a
    /// shebang pointing at a removed interpreter) is skipped and the next candidate is tried.
    /// </summary>
    internal static ToolInvocation? ResolveMypy()
    {
        if (Environment.GetEnvironmentVariable("KOINE_MYPY") is { Length: > 0 } overrideMypy)
        {
            return new ToolInvocation(overrideMypy, Array.Empty<string>());
        }

        if (OnPath("mypy") is { } direct && CanRun(direct, ["--version"]))
        {
            return new ToolInvocation(direct, Array.Empty<string>());
        }

        if (ResolvePython() is { } python && CanRun(python.FileName, [.. python.Arguments, "-m", "mypy", "--version"]))
        {
            return new ToolInvocation(python.FileName, [.. python.Arguments, "-m", "mypy"]);
        }

        return null;
    }

    /// <summary>
    /// Locates a usable Python interpreter, preferring versioned 3.11+ binaries over bare
    /// <c>python3</c> (which may be 3.9 and cannot parse <c>match</c> / PEP&#160;604 unions). Order:
    /// <c>KOINE_PYTHON</c> override → <c>python3.13</c> → <c>python3.12</c> → <c>python3.11</c> →
    /// <c>python3</c> → <c>python</c>. Returns <c>null</c> when none launches. Each candidate is
    /// probed via <see cref="CanRun"/> so a broken binary is skipped rather than crashing.
    /// </summary>
    internal static ToolInvocation? ResolvePython()
    {
        if (Environment.GetEnvironmentVariable("KOINE_PYTHON") is { Length: > 0 } overridePython)
        {
            return new ToolInvocation(overridePython, Array.Empty<string>());
        }

        foreach (string name in new[] { "python3.13", "python3.12", "python3.11", "python3", "python" })
        {
            if (OnPath(name) is { } found && CanRun(found, ["--version"]))
            {
                return new ToolInvocation(found, Array.Empty<string>());
            }
        }

        return null;
    }

    /// <summary>Captured result of a child process: exit code plus full stdout/stderr.</summary>
    /// <remarks><c>internal</c> (not <c>private</c>) purely so the same-assembly deadlock regression
    /// test can read the captured streams; it is not part of any public contract.</remarks>
    internal readonly record struct ProcessRun(int ExitCode, string StdOut, string StdErr);

    /// <summary>
    /// Runs a process to completion in <paramref name="workingDirectory"/>, capturing its exit code,
    /// stdout, and stderr. Returns <c>null</c> when the process fails to even start (e.g. a broken
    /// shebang) so callers can fall through to the next candidate instead of crashing.
    /// </summary>
    /// <remarks>
    /// stdout and stderr are drained <em>concurrently</em> — both <see cref="StreamReader.ReadToEndAsync()"/>
    /// tasks are started before either is awaited — rather than one-stream-to-EOF-then-the-other. Reading
    /// them sequentially is the classic <see cref="Process"/> redirection deadlock: if the child fills the
    /// OS pipe buffer of the stream being read <em>second</em> while the parent is still blocked draining
    /// the first, neither side can make progress and <see cref="Process.WaitForExit()"/> is never reached.
    /// <c>internal</c> (not <c>private</c>) only so the same-assembly regression test can exercise it.
    /// </remarks>
    internal static ProcessRun? RunProcess(
        string fileName,
        IReadOnlyList<string> args,
        string? workingDirectory = null,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = fileName,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            if (workingDirectory is not null)
            {
                psi.WorkingDirectory = workingDirectory;
            }

            if (environment is not null)
            {
                foreach (var (key, value) in environment)
                {
                    psi.Environment[key] = value;
                }
            }

            foreach (string a in args)
            {
                psi.ArgumentList.Add(a);
            }

            using var proc = Process.Start(psi);
            if (proc is null)
            {
                return null;
            }

            // Drain both pipes concurrently — see the remarks above: reading one stream to EOF before
            // touching the other deadlocks the moment the child fills the second stream's pipe buffer.
            Task<string> stdoutTask = proc.StandardOutput.ReadToEndAsync();
            Task<string> stderrTask = proc.StandardError.ReadToEndAsync();
            Task.WaitAll(stdoutTask, stderrTask);
            proc.WaitForExit();
            return new ProcessRun(proc.ExitCode, stdoutTask.Result, stderrTask.Result);
        }
        catch
        {
            return null;
        }
    }

    // -------------------------------------------------------------------------
    // PHP conformance harness (mirrors the Python harness above exactly)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Result of a PHP toolchain run. <see cref="ToolchainAvailable"/> is false when no
    /// <c>phpstan</c> (or <c>php</c>) could be located locally — callers should SKIP (not fail)
    /// in that case so <c>dotnet test</c> stays green without a PHP toolchain. When the toolchain
    /// IS available, <see cref="Ok"/> reflects whether the tool reported errors.
    /// </summary>
    public readonly record struct PhpCheck(bool ToolchainAvailable, bool Ok, IReadOnlyList<string> Errors)
    {
        /// <summary>A skipped result: no toolchain present, so nothing was verified.</summary>
        public static PhpCheck Skipped { get; } =
            new(ToolchainAvailable: false, Ok: false, Errors: Array.Empty<string>());
    }

    /// <summary>
    /// Writes the emitted PHP files to a fresh temp directory and analyses them with
    /// <c>phpstan analyse --level max --no-progress --error-format=raw</c>. When no
    /// <c>phpstan</c> is found the result is <see cref="PhpCheck.Skipped"/> so the suite stays
    /// green without a PHP toolchain — it NEVER silently passes a real error and NEVER fails
    /// merely because <c>phpstan</c> is missing.
    /// </summary>
    public static PhpCheck TypeCheckPhp(IEnumerable<EmittedFile> files)
    {
        var fileList = files.ToList();
        if (ResolvePhpStan() is not { } phpstan)
        {
            return PhpCheck.Skipped;
        }

        string root = Path.Combine(Path.GetTempPath(), "koine-phpstan-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (EmittedFile f in fileList)
            {
                string path = Path.Combine(root, f.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, f.Contents);
            }

            var args = new List<string>(phpstan.Arguments)
            {
                "analyse",
                "--level", "max",
                "--no-progress",
                "--error-format=raw",
                root,
            };

            if (RunProcess(phpstan.FileName, args, root) is not { } run)
            {
                // phpstan refused to launch; treat as no toolchain.
                return PhpCheck.Skipped;
            }

            if (run.ExitCode == 0)
            {
                return new PhpCheck(ToolchainAvailable: true, Ok: true, Array.Empty<string>());
            }

            var errors = (run.StdOut + run.StdErr)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            return new PhpCheck(ToolchainAvailable: true, Ok: false, errors);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>
    /// Runs <c>php -l</c> on every emitted <c>.php</c> file — an always-on syntax gate that
    /// catches malformed emission even without PHPStan. When no interpreter is found the result
    /// is <see cref="PhpCheck.Skipped"/> so the suite stays green.
    /// </summary>
    public static PhpCheck SyntaxCheckPhp(IEnumerable<EmittedFile> files)
    {
        var fileList = files.ToList();
        if (ResolvePhp() is not { } php)
        {
            return PhpCheck.Skipped;
        }

        string root = Path.Combine(Path.GetTempPath(), "koine-php-lint-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var phpFiles = new List<string>();
            foreach (EmittedFile f in fileList)
            {
                string path = Path.Combine(root, f.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, f.Contents);
                if (f.RelativePath.EndsWith(".php", StringComparison.OrdinalIgnoreCase))
                {
                    phpFiles.Add(path);
                }
            }

            if (phpFiles.Count == 0)
            {
                // Nothing to lint — vacuously OK (a toolchain was found).
                return new PhpCheck(ToolchainAvailable: true, Ok: true, Array.Empty<string>());
            }

            var allErrors = new List<string>();
            foreach (string phpFile in phpFiles)
            {
                var args = new List<string>(php.Arguments) { "-l", phpFile };
                if (RunProcess(php.FileName, args, root) is not { } run)
                {
                    return PhpCheck.Skipped;
                }

                if (run.ExitCode != 0)
                {
                    var fileErrors = (run.StdOut + run.StdErr)
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                        .ToList();
                    allErrors.AddRange(fileErrors);
                }
            }

            return allErrors.Count == 0
                ? new PhpCheck(ToolchainAvailable: true, Ok: true, Array.Empty<string>())
                : new PhpCheck(ToolchainAvailable: true, Ok: false, allErrors);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>
    /// Writes the emitted PHP files to a fresh temp directory and EXECUTES <paramref name="driver"/>
    /// against them with <c>php</c> — the PHP analogue of <see cref="RunPython"/>, for runtime hazards
    /// a type-check/lint alone can't see (e.g. a bare <c>/</c> that type-checks as producing an
    /// <c>int</c>-declared return but throws a <c>TypeError</c> at call time because PHP's <c>/</c>
    /// silently promotes to <c>float</c> on an inexact division). The driver is expected to assert its
    /// own expectations (e.g. via <c>assert()</c> or by throwing) so a wrong value surfaces as a non-zero
    /// exit, mirroring how <see cref="RunPython"/> driver scripts use a bare Python <c>assert</c>. When no
    /// <c>php</c> interpreter is found the result is <see cref="PhpCheck.Skipped"/> so the suite stays
    /// green without a PHP toolchain; CI installs one and runs this for real.
    /// </summary>
    public static PhpCheck RunPhp(IEnumerable<EmittedFile> files, string driver)
    {
        var fileList = files.ToList();
        if (ResolvePhp() is not { } php)
        {
            return PhpCheck.Skipped;
        }

        string root = Path.Combine(Path.GetTempPath(), "koine-phprun-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            foreach (EmittedFile f in fileList)
            {
                string path = Path.Combine(root, f.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, f.Contents);
            }

            string driverPath = Path.Combine(root, "__driver.php");
            File.WriteAllText(driverPath, driver);

            var args = new List<string>(php.Arguments) { driverPath };
            if (RunProcess(php.FileName, args, root) is not { } run)
            {
                return PhpCheck.Skipped;
            }

            if (run.ExitCode == 0)
            {
                return new PhpCheck(ToolchainAvailable: true, Ok: true, Array.Empty<string>());
            }

            var errors = (run.StdOut + run.StdErr)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            return new PhpCheck(ToolchainAvailable: true, Ok: false, errors);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>
    /// Locates a usable <c>phpstan</c>: an explicit <c>KOINE_PHPSTAN</c> override (always wins),
    /// a direct <c>phpstan</c> on PATH, or <c>vendor/bin/phpstan</c> resolved from the repo root.
    /// Returns <c>null</c> when none works so the caller can skip.
    /// </summary>
    internal static ToolInvocation? ResolvePhpStan()
    {
        if (Environment.GetEnvironmentVariable("KOINE_PHPSTAN") is { Length: > 0 } overridePhpStan)
        {
            return new ToolInvocation(overridePhpStan, Array.Empty<string>());
        }

        if (OnPath("phpstan") is { } direct && CanRun(direct, ["--version"]))
        {
            return new ToolInvocation(direct, Array.Empty<string>());
        }

        // vendor/bin/phpstan — walk up to the repo root (contains .git) and try there.
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (!Directory.Exists(Path.Combine(dir.FullName, ".git")) &&
                !File.Exists(Path.Combine(dir.FullName, ".git")))
            {
                continue;
            }

            string candidate = Path.Combine(dir.FullName, "vendor", "bin", "phpstan");
            if (File.Exists(candidate) && CanRun(candidate, ["--version"]))
            {
                return new ToolInvocation(candidate, Array.Empty<string>());
            }

            break; // found repo root but no vendor phpstan
        }

        return null;
    }

    /// <summary>
    /// Locates a usable <c>php</c> interpreter. Order: <c>KOINE_PHP</c> override → <c>php</c> on
    /// PATH. Returns <c>null</c> when none launches.
    /// </summary>
    internal static ToolInvocation? ResolvePhp()
    {
        if (Environment.GetEnvironmentVariable("KOINE_PHP") is { Length: > 0 } overridePhp)
        {
            return new ToolInvocation(overridePhp, Array.Empty<string>());
        }

        if (OnPath("php") is { } found && CanRun(found, ["--version"]))
        {
            return new ToolInvocation(found, Array.Empty<string>());
        }

        return null;
    }

    // -------------------------------------------------------------------------
    // Rust conformance harness (the cargo analogue of the Roslyn Compile harness)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Result of a Rust compile run. <see cref="ToolchainAvailable"/> is false when no usable
    /// <c>cargo</c> could be located OR when <c>cargo</c> is present but cannot reach the crate
    /// registry to fetch dependencies (an offline runner) — in both cases callers SKIP (not fail) so
    /// <c>dotnet test</c> stays green without a working Rust toolchain. When the toolchain IS usable,
    /// <see cref="Ok"/> reflects whether <c>cargo check</c> reported errors.
    /// </summary>
    public readonly record struct RustCheck(bool ToolchainAvailable, bool Ok, IReadOnlyList<string> Errors)
    {
        /// <summary>A skipped result: no usable toolchain present, so nothing was verified.</summary>
        public static RustCheck Skipped { get; } =
            new(ToolchainAvailable: false, Ok: false, Errors: Array.Empty<string>());
    }

    /// <summary>
    /// Writes the emitted Rust files to a fresh temp crate and compiles them with
    /// <c>cargo check</c> — the same role the Roslyn <see cref="Compile"/> harness plays for C#. When
    /// the emitted files include a <c>Cargo.toml</c> it is used as-is (validating EXACTLY the manifest
    /// users get); otherwise a minimal dependency-free manifest is synthesized and the emitted modules
    /// are placed under <c>src/</c> with a generated <c>lib.rs</c> that declares them (the analogue of
    /// the mypy <c>--config-file</c> vs <c>--strict</c> split).
    /// <para>
    /// When no <c>cargo</c> is found — or <c>cargo</c> is present but the run fails because crate
    /// dependencies cannot be fetched on an offline runner — the result is
    /// <see cref="RustCheck.Skipped"/> so the suite stays green. It NEVER silently passes a real
    /// compile error and NEVER fails merely because the toolchain is missing/offline. CI is expected
    /// to provide a networked Rust toolchain and therefore actually run the check.
    /// </para>
    /// </summary>
    public static RustCheck CompileRust(IEnumerable<EmittedFile> files) => RunCargo(files, "check");

    /// <summary>
    /// Compiles the emitted crate together with <paramref name="integrationTest"/> — a hand-written
    /// Rust integration test placed at <c>tests/koine_conformance.rs</c> — and RUNS it with
    /// <c>cargo test</c>. Where <see cref="CompileRust"/> proves the emitted code type-checks, this
    /// proves it <em>behaves</em>: the only way to assert that a generated operator actually enforces a
    /// declared <c>invariant</c> at runtime rather than silently producing an invalid value (#1270).
    /// <para>
    /// The emitted crate is named <c>koine-domain</c>, so the integration test imports from
    /// <c>koine_domain::&lt;context_module&gt;</c>. Toolchain absence funnels through
    /// <see cref="RustCheck.Skipped"/> exactly as it does for <see cref="CompileRust"/>.
    /// </para>
    /// </summary>
    public static RustCheck RunRust(IEnumerable<EmittedFile> files, string integrationTest) =>
        RunCargo(
            files.Append(new EmittedFile("tests/koine_conformance.rs", integrationTest)),
            "test");

    /// <summary>Shared plumbing for <see cref="CompileRust"/> and <see cref="RunRust"/>.</summary>
    private static RustCheck RunCargo(IEnumerable<EmittedFile> files, string subcommand)
    {
        var fileList = files.ToList();
        if (ResolveCargo() is not { } cargo)
        {
            return RustCheck.Skipped;
        }

        string root = Path.Combine(Path.GetTempPath(), "koine-cargo-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            bool hasManifest = fileList.Any(f => string.Equals(f.RelativePath, "Cargo.toml", StringComparison.Ordinal));
            foreach (EmittedFile f in fileList)
            {
                string path = Path.Combine(root, f.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, f.Contents);
            }

            if (!hasManifest)
            {
                // Hand-authored fixture with no manifest: synthesize a minimal, dependency-free crate.
                File.WriteAllText(Path.Combine(root, "Cargo.toml"), MinimalCargoToml);
            }

            // Every manifest at this point declares a FIXED package name ("koine-domain" or
            // "koine-fixture"), and the target dir below is shared across every concurrently-running
            // Rust test. Cargo's own build-unit fingerprinting collides across concurrent processes
            // that share a (package name, version, target dir) triple even when each has a genuinely
            // distinct source tree — confirmed by a standalone stress harness (#1777): a source that
            // fails `cargo check` in isolation reported a false exit 0 when run concurrently against a
            // same-named sibling. Uniquifying the package name per invocation eliminates the collision.
            UniquifyCargoPackageName(Path.Combine(root, "Cargo.toml"));

            // Reuse one shared target dir across runs so the (potentially many) dependency builds
            // compile once, not per test — a big speed-up that keeps the harness deterministic.
            string targetDir = CargoTargetDir.Value;
            var env = new Dictionary<string, string> { ["CARGO_TARGET_DIR"] = targetDir };

            var args = new List<string>(cargo.Arguments) { subcommand, "--quiet" };
            if (RunProcess(cargo.FileName, args, root, env) is not { } run)
            {
                return RustCheck.Skipped;
            }

            if (run.ExitCode == 0)
            {
                return new RustCheck(ToolchainAvailable: true, Ok: true, Array.Empty<string>());
            }

            // An offline runner cannot fetch crates.io dependencies; that is an environment limitation,
            // not a defect in the emitted code, so report it as a skip (toolchain unusable) rather than
            // a failure — exactly how an absent toolchain is treated.
            //
            // Never skip on a run that actually got as far as EXECUTING a test binary, though: once
            // `test result:` is printed the toolchain has demonstrably worked, so a non-zero exit is a
            // real assertion failure in the emitted code. Without this guard a genuine `cargo test`
            // regression whose output happens to mention a marker (cargo prints "Blocking waiting for
            // file lock on package cache" whenever a sibling run holds the lock) would be silently
            // downgraded to a skip — a false green.
            string output = run.StdOut + run.StdErr;
            if (!RanTestBinary(output) && IsCargoFetchFailure(output))
            {
                return RustCheck.Skipped;
            }

            var errors = output
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            return new RustCheck(ToolchainAvailable: true, Ok: false, errors);
        }
        finally
        {
            // The package name is unique per run, so its artifacts are never reused: drop them so the
            // shared target dir stays bounded (#2261). Best-effort.
            try
            {
                if (UniquePackageName(root) is { } pkg)
                {
                    RunProcess(cargo.FileName,
                        new List<string>(cargo.Arguments) { "clean", "--quiet", "-p", pkg },
                        root, new Dictionary<string, string> { ["CARGO_TARGET_DIR"] = CargoTargetDir.Value });
                }
            }
            catch { /* best-effort */ }
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    private static string? UniquePackageName(string root)
    {
        string manifest = Path.Combine(root, "Cargo.toml");
        if (!File.Exists(manifest))
        {
            return null;
        }

        Match m = Regex.Match(File.ReadAllText(manifest), "(?m)^name\\s*=\\s*\"([^\"]+)\"\\s*$");
        return m.Success ? m.Groups[1].Value : null;
    }

    private const long CargoTargetMaxBytes = 5L * 1024 * 1024 * 1024;

    /// <summary>
    /// Shared cargo target dir: <c>KOINE_CARGO_TARGET_DIR</c> or <c>$TMPDIR/koine-cargo-target</c>. Wiped
    /// once per test process if it already exceeds 5 GiB (it once grew to 79 GiB and filled the disk, #2261).
    /// </summary>
    private static readonly Lazy<string> CargoTargetDir = new(() =>
    {
        string dir = Environment.GetEnvironmentVariable("KOINE_CARGO_TARGET_DIR") is { Length: > 0 } o
            ? o
            : Path.Combine(Path.GetTempPath(), "koine-cargo-target");
        try
        {
            if (Directory.Exists(dir)
                && new DirectoryInfo(dir).EnumerateFiles("*", SearchOption.AllDirectories).Sum(f => f.Length) > CargoTargetMaxBytes)
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch { /* best-effort */ }
        return dir;
    });

    /// <summary>A minimal dependency-free <c>Cargo.toml</c> for a hand-authored Rust fixture.</summary>
    private const string MinimalCargoToml =
        "[package]\n" +
        "name = \"koine-fixture\"\n" +
        "version = \"0.0.0\"\n" +
        "edition = \"2021\"\n" +
        "\n" +
        "[lib]\n" +
        "path = \"src/lib.rs\"\n";

    /// <summary>
    /// Rewrites a written <c>Cargo.toml</c>'s <c>[package] name</c> to a run-unique value, so
    /// concurrent <c>RunCargo</c> invocations sharing one <c>CARGO_TARGET_DIR</c> never collide on
    /// Cargo's own build-unit fingerprinting (see the call site). The crate's Rust-visible module name
    /// must stay stable, though — <see cref="RunRust"/>'s hand-written integration tests import via a
    /// fixed <c>use koine_domain::...</c> path — so this pins an explicit <c>[lib] name</c> to what
    /// Cargo would otherwise have derived by default from the <em>original</em> package name (hyphens
    /// replaced with underscores) before uniquifying it. A no-op if the manifest has no recognizable
    /// <c>[package] name</c> line.
    /// </summary>
    private static void UniquifyCargoPackageName(string manifestPath)
    {
        string manifest = File.ReadAllText(manifestPath);
        Match nameMatch = Regex.Match(manifest, "(?m)^name\\s*=\\s*\"([^\"]+)\"\\s*$");
        if (!nameMatch.Success)
        {
            return;
        }

        string originalName = nameMatch.Groups[1].Value;
        string libCrateName = originalName.Replace('-', '_');
        string uniqueName = $"{originalName}-{Guid.NewGuid():N}";

        manifest = string.Concat(
            manifest.AsSpan(0, nameMatch.Index),
            $"name = \"{uniqueName}\"",
            manifest.AsSpan(nameMatch.Index + nameMatch.Length));
        manifest = Regex.Replace(manifest, @"(?m)^\[lib\]$", $"[lib]\nname = \"{libCrateName}\"");

        File.WriteAllText(manifestPath, manifest);
    }

    /// <summary>
    /// True when a <c>cargo test</c> run actually executed a test binary (libtest prints
    /// <c>test result:</c> per binary). Such a run proves the toolchain is usable, so its exit code is
    /// a real verdict on the emitted code and must never be reinterpreted as a toolchain skip.
    /// Always false for <c>cargo check</c>, which runs no tests.
    /// </summary>
    private static bool RanTestBinary(string output) =>
        output.Contains("test result:", StringComparison.Ordinal);

    /// <summary>
    /// True when a failed <c>cargo</c> run reflects an inability to reach the crate registry / fetch
    /// dependencies (an offline runner), as opposed to a genuine compile error in the emitted code.
    /// </summary>
    private static bool IsCargoFetchFailure(string output)
    {
        string[] markers =
        {
            "failed to download",
            "failed to get ",
            "failed to fetch",
            "failed to load source",
            "no matching package",
            "Couldn't resolve host",
            "could not connect",
            "Network failure",
            "error sending request",
            "failed to query replaced source",
            "spurious network error",
            "Blocking waiting for file lock on package cache",
            "the registry index",
            "offline",
        };
        foreach (string marker in markers)
        {
            if (output.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Locates a usable <c>cargo</c>: an explicit <c>KOINE_CARGO</c> override (always wins) or a
    /// direct <c>cargo</c> on PATH. Returns <c>null</c> when none launches so the caller can skip.
    /// </summary>
    internal static ToolInvocation? ResolveCargo()
    {
        if (Environment.GetEnvironmentVariable("KOINE_CARGO") is { Length: > 0 } overrideCargo)
        {
            return new ToolInvocation(overrideCargo, Array.Empty<string>());
        }

        if (OnPath("cargo") is { } found && CanRun(found, ["--version"]))
        {
            return new ToolInvocation(found, Array.Empty<string>());
        }

        return null;
    }

    // -------------------------------------------------------------------------

    // -------------------------------------------------------------------------
    // Java conformance harness (the javac analogue of the Roslyn Compile harness)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Result of a Java compile run. <see cref="ToolchainAvailable"/> is false when no <c>javac</c> could
    /// be located OR when the located <c>javac</c> is older than JDK 17 (the emitted <c>record</c>s and
    /// sealed types require Java 17) — in both cases callers SKIP (not fail) so <c>dotnet test</c> stays
    /// green without a modern JDK. When the toolchain IS usable, <see cref="Ok"/> reflects whether
    /// <c>javac --release 17</c> reported errors.
    /// </summary>
    public readonly record struct JavaCheck(bool ToolchainAvailable, bool Ok, IReadOnlyList<string> Errors, string Output = "")
    {
        /// <summary>A skipped result: no usable JDK 17+ toolchain present, so nothing was verified.</summary>
        public static JavaCheck Skipped { get; } =
            new(ToolchainAvailable: false, Ok: false, Errors: Array.Empty<string>());
    }

    /// <summary>
    /// Writes the emitted <c>.java</c> files to a fresh temp source tree — each at its own
    /// <see cref="EmittedFile.RelativePath"/>, so a context's package directory holds its sealed
    /// <c>DomainEvent</c> interface next to the event records it <c>permits</c> — and compiles them with
    /// <c>javac --release 17</c>, the same role the Roslyn <see cref="Compile"/> harness plays for C#.
    /// <para>
    /// The emitted code targets Java 17 (records, sealed types), so the located <c>javac</c> must be JDK
    /// 17 or newer: the resolver runs <c>javac -version</c> and PARSES the major version, treating a JDK
    /// older than 17 as an ABSENT toolchain (<see cref="JavaCheck.Skipped"/>) rather than failing the
    /// compile with a spurious "records/sealed are a preview feature" error. (Notably, an older JDK's
    /// <c>javac --release 17</c> is itself an error — <c>--release</c> only accepts values up to that
    /// JDK's own version — so gating on the parsed <c>-version</c> is the correct pre-check.) When no
    /// <c>javac</c> is found — or the found one is too old — the result is <see cref="JavaCheck.Skipped"/>
    /// so the suite stays green. It NEVER silently passes a real compile error and NEVER fails merely
    /// because the toolchain is missing/old. CI is expected to install a JDK 17+ and run this for real.
    /// </para>
    /// </summary>
    public static JavaCheck CompileJava(IReadOnlyList<EmittedFile> files, string? mainClass = null)
    {
        if (ResolveJavac() is not { } javac || JavacMajorVersion(javac) is not { } major || major < 17)
        {
            return JavaCheck.Skipped;
        }

        string root = Path.Combine(Path.GetTempPath(), "koine-javac-" + Guid.NewGuid().ToString("N"));
        string classesDir = Path.Combine(root, "classes");
        Directory.CreateDirectory(classesDir);
        try
        {
            var sources = new List<string>();
            foreach (EmittedFile f in files)
            {
                // Preserve each file's RelativePath so package directories are reproduced: javac resolves
                // a sealed interface and its permitted records only when they share a package directory.
                string path = Path.Combine(root, f.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, f.Contents);
                if (f.RelativePath.EndsWith(".java", StringComparison.OrdinalIgnoreCase))
                {
                    sources.Add(path);
                }
            }

            if (sources.Count == 0)
            {
                // Nothing to compile — vacuously OK (a JDK 17+ toolchain was found).
                return new JavaCheck(ToolchainAvailable: true, Ok: true, Array.Empty<string>());
            }

            // One javac invocation over every source file, so cross-file references (the sealed
            // DomainEvent + its permitted event records, an entity + its branded id record) resolve
            // together; classes land under an isolated output dir that is wiped with the temp tree.
            var args = new List<string>(javac.Arguments) { "--release", "17", "-d", classesDir };
            args.AddRange(sources);

            if (RunProcess(javac.FileName, args, root) is not { } run)
            {
                // javac refused to launch (e.g. a broken JAVA_HOME); treat as no toolchain.
                return JavaCheck.Skipped;
            }

            if (run.ExitCode == 0 && mainClass is not null)
            {
                // Behavioural check: RUN the compiled `mainClass` (a default-package driver passed in
                // `files`). A non-zero exit (an uncaught exception / failed check) fails the result.
                if (OnPath("java") is not { } java || RunProcess(java, ["-cp", classesDir, mainClass], root) is not { } exec)
                {
                    return JavaCheck.Skipped;
                }

                run = exec;
            }

            if (run.ExitCode == 0)
            {
                return new JavaCheck(ToolchainAvailable: true, Ok: true, Array.Empty<string>(), run.StdOut);
            }

            var errors = (run.StdOut + run.StdErr)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            return new JavaCheck(ToolchainAvailable: true, Ok: false, errors);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>
    /// Compiles the emitted tree plus a default-package <paramref name="driverSource"/> (a class named
    /// <paramref name="mainClass"/>) and RUNS it, so the emitted Java is executed, not just type-checked
    /// (issue #2195). A failing driver (non-zero exit) yields <c>Ok == false</c>; its stdout is in
    /// <see cref="JavaCheck.Output"/>. Callers funnel the result through <see cref="RequireOrSkip(bool, string)"/>.
    /// </summary>
    public static JavaCheck RunJava(IReadOnlyList<EmittedFile> files, string driverSource, string mainClass = "Driver") =>
        CompileJava([.. files, new EmittedFile(mainClass + ".java", driverSource)], mainClass);

    /// <summary>
    /// Locates a usable <c>javac</c>: an explicit <c>KOINE_JAVAC</c> override (always wins) or a direct
    /// <c>javac</c> on PATH. Returns <c>null</c> when none is found so the caller can skip. The JDK
    /// version gate is applied separately (<see cref="JavacMajorVersion"/>), so the override is honored
    /// even when it is not on PATH — its version is still parsed and checked.
    /// </summary>
    private static ToolInvocation? ResolveJavac()
    {
        if (Environment.GetEnvironmentVariable("KOINE_JAVAC") is { Length: > 0 } overrideJavac)
        {
            return new ToolInvocation(overrideJavac, Array.Empty<string>());
        }

        return OnPath("javac") is { } found ? new ToolInvocation(found, Array.Empty<string>()) : null;
    }

    /// <summary>
    /// Runs <c>&lt;javac&gt; -version</c> and returns the parsed major version (see
    /// <see cref="ParseJavacMajorVersion"/>), or <c>null</c> when the binary refuses to launch or its
    /// banner does not parse. <c>javac -version</c> historically printed to stderr (JDK 8) and later to
    /// stdout (JDK 9+), so both streams are scanned.
    /// </summary>
    private static int? JavacMajorVersion(ToolInvocation javac)
    {
        var args = new List<string>(javac.Arguments) { "-version" };
        return RunProcess(javac.FileName, args) is { } run
            ? ParseJavacMajorVersion(run.StdOut + "\n" + run.StdErr)
            : null;
    }

    /// <summary>
    /// Parses the major version from a <c>javac -version</c> banner: <c>"javac 17.0.9"</c> → 17,
    /// <c>"javac 21"</c> → 21, and the legacy <c>"javac 1.8.0_302"</c> → 8. Returns <c>null</c> when no
    /// <c>javac &lt;version&gt;</c> token is present. Pure (takes the banner text rather than launching a
    /// process) so the JDK-version gate is unit-testable without a JDK installed — the same
    /// value-not-environment shape as <see cref="ParseRequireConformance"/>.
    /// </summary>
    internal static int? ParseJavacMajorVersion(string versionOutput)
    {
        Match m = Regex.Match(versionOutput, @"javac\s+(\d+)(?:\.(\d+))?");
        if (!m.Success)
        {
            return null;
        }

        int first = int.Parse(m.Groups[1].Value);
        // Legacy "1.N" scheme (JDK ≤ 8): the real feature version is the SECOND component (1.8 → 8).
        return first == 1 && m.Groups[2].Success ? int.Parse(m.Groups[2].Value) : first;
    }

    // -------------------------------------------------------------------------

    // -------------------------------------------------------------------------
    // Kotlin conformance harness (the kotlinc analogue of the Roslyn Compile harness)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Result of a Kotlin compile run. <see cref="ToolchainAvailable"/> is false when no <c>kotlinc</c> could
    /// be located — callers SKIP (not fail) so <c>dotnet test</c> stays green without a Kotlin toolchain. When
    /// the toolchain IS usable, <see cref="Ok"/> reflects whether <c>kotlinc</c> reported errors.
    /// </summary>
    public readonly record struct KotlinCheck(bool ToolchainAvailable, bool Ok, IReadOnlyList<string> Errors, string Output = "")
    {
        /// <summary>A skipped result: no usable <c>kotlinc</c> toolchain present, so nothing was verified.</summary>
        public static KotlinCheck Skipped { get; } =
            new(ToolchainAvailable: false, Ok: false, Errors: Array.Empty<string>());
    }

    /// <summary>
    /// Writes the emitted <c>.kt</c> files to a fresh temp source tree — each at its own
    /// <see cref="EmittedFile.RelativePath"/>, so a context's package directory holds its sealed
    /// <c>DomainEvent</c> interface next to the event data classes that implement it — and type-checks them by
    /// compiling with <c>kotlinc</c> to a throwaway jar, the same role the Roslyn <see cref="Compile"/> harness
    /// plays for C#.
    /// <para>
    /// <c>kotlinc</c> is resolved from a <c>KOINE_KOTLINC</c> override or PATH; when none is found the result is
    /// <see cref="KotlinCheck.Skipped"/> so the suite stays green. It NEVER silently passes a real compile error
    /// and NEVER fails merely because the toolchain is missing. CI is expected to install <c>kotlinc</c> and run
    /// this for real.
    /// </para>
    /// </summary>
    public static KotlinCheck CompileKotlin(IReadOnlyList<EmittedFile> files) => CompileKotlin(files, mainClass: null);

    /// <summary>
    /// Compiles the emitted tree (plus a driver <c>.kt</c> the test appends to <paramref name="files"/>) with
    /// <c>kotlinc -include-runtime</c> and EXECUTES <paramref name="mainClass"/> with <c>java -cp</c> — the
    /// Kotlin analogue of the Roslyn compile-and-reflect harness (issue #2218). The driver's stdout lands in
    /// <see cref="KotlinCheck.Output"/>; a non-zero exit from the JVM is reported as a failure with stderr.
    /// Skipped (not failed) when <c>kotlinc</c> or <c>java</c> is absent.
    /// </summary>
    public static KotlinCheck RunKotlin(IReadOnlyList<EmittedFile> files, string mainClass) =>
        CompileKotlin(files, mainClass);

    private static KotlinCheck CompileKotlin(IReadOnlyList<EmittedFile> files, string? mainClass)
    {
        if (ResolveKotlinc() is not { } kotlinc)
        {
            return KotlinCheck.Skipped;
        }

        string root = Path.Combine(Path.GetTempPath(), "koine-kotlinc-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var sources = new List<string>();
            foreach (EmittedFile f in files)
            {
                // Preserve each file's RelativePath so package directories are reproduced (a sealed interface
                // and its implementers must share a package). kotlinc resolves cross-file references by
                // compiling every source together, so the physical layout only needs to be self-consistent.
                string path = Path.Combine(root, f.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, f.Contents);
                if (f.RelativePath.EndsWith(".kt", StringComparison.OrdinalIgnoreCase))
                {
                    sources.Add(path);
                }
            }

            if (sources.Count == 0)
            {
                // Nothing to compile — vacuously OK (a kotlinc toolchain was found).
                return new KotlinCheck(ToolchainAvailable: true, Ok: true, Array.Empty<string>());
            }

            // One kotlinc invocation over every source file, so cross-file references (the sealed DomainEvent
            // + its implementing event data classes, an entity + its branded id value class) resolve together;
            // classes land in a throwaway jar that is wiped with the temp tree.
            var args = new List<string>(kotlinc.Arguments) { "-d", Path.Combine(root, "out.jar") };
            if (mainClass is not null)
            {
                args.Add("-include-runtime");
            }

            args.AddRange(sources);

            if (RunProcess(kotlinc.FileName, args, root) is not { } run)
            {
                // kotlinc refused to launch (e.g. a broken JAVA_HOME); treat as no toolchain.
                return KotlinCheck.Skipped;
            }

            if (run.ExitCode == 0 && mainClass is not null)
            {
                if (OnPath("java") is not { } java)
                {
                    return KotlinCheck.Skipped;
                }

                if (RunProcess(java, new List<string> { "-cp", Path.Combine(root, "out.jar"), mainClass }, root) is not { } exec)
                {
                    return KotlinCheck.Skipped;
                }

                return exec.ExitCode == 0
                    ? new KotlinCheck(ToolchainAvailable: true, Ok: true, Array.Empty<string>(), exec.StdOut)
                    : new KotlinCheck(ToolchainAvailable: true, Ok: false, new List<string> { (exec.StdOut + exec.StdErr).Trim() }, exec.StdOut);
            }

            if (run.ExitCode == 0)
            {
                return new KotlinCheck(ToolchainAvailable: true, Ok: true, Array.Empty<string>());
            }

            // kotlinc reports warnings and errors on stderr; keep only the lines flagged as errors so a
            // benign warning never fails the gate.
            var errors = (run.StdOut + run.StdErr)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(l => l.Contains("error:", StringComparison.OrdinalIgnoreCase))
                .ToList();
            return new KotlinCheck(ToolchainAvailable: true, Ok: false, errors.Count > 0 ? errors : new List<string> { run.StdErr.Trim() });
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>
    /// Locates a usable <c>kotlinc</c>: an explicit <c>KOINE_KOTLINC</c> override (always wins) or a
    /// <c>kotlinc</c> on PATH. Returns <c>null</c> when none is found so the caller can skip.
    /// </summary>
    private static ToolInvocation? ResolveKotlinc()
    {
        if (Environment.GetEnvironmentVariable("KOINE_KOTLINC") is { Length: > 0 } overrideKotlinc)
        {
            return new ToolInvocation(overrideKotlinc, Array.Empty<string>());
        }

        return OnPath("kotlinc") is { } found ? new ToolInvocation(found, Array.Empty<string>()) : null;
    }

    // -------------------------------------------------------------------------
    // OpenAPI conformance harness (issue #126; mirrors the external-toolchain harnesses above)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Result of an OpenAPI document-validation run. <see cref="ToolchainAvailable"/> is false when
    /// validation is not opted into (the <c>KOINE_OPENAPI_VALIDATE</c> env var is unset) OR no validator
    /// could be located — callers SKIP (not fail) in that case so <c>dotnet test</c> stays green without
    /// a validator. When the toolchain IS usable, <see cref="Ok"/> reflects whether the validator
    /// accepted every emitted <c>openapi.yaml</c>.
    /// </summary>
    public readonly record struct OpenApiCheck(bool ToolchainAvailable, bool Ok, IReadOnlyList<string> Errors)
    {
        /// <summary>A skipped result: validation not enabled / no validator present, so nothing was verified.</summary>
        public static OpenApiCheck Skipped { get; } =
            new(ToolchainAvailable: false, Ok: false, Errors: Array.Empty<string>());
    }

    /// <summary>
    /// Validates every emitted <c>openapi.yaml</c> with a real OpenAPI validator — the document-spec
    /// analogue of the Roslyn <see cref="Compile"/> harness. Validation is OPT-IN: it only runs when
    /// <c>KOINE_OPENAPI_VALIDATE</c> is set, because most dev/CI machines carry no OpenAPI validator and
    /// the emitted YAML is otherwise snapshot-tested. When enabled, the validator is resolved from
    /// <c>KOINE_OPENAPI_VALIDATOR</c> (an explicit command, optionally with leading args) or a known tool
    /// on PATH (<c>openapi-spec-validator</c>, <c>swagger-cli validate</c>, <c>redocly lint</c>). Absent
    /// any of that, the result is <see cref="OpenApiCheck.Skipped"/> so the suite stays green — it NEVER
    /// silently passes a real validation error and NEVER fails merely because no validator is present.
    /// </summary>
    public static OpenApiCheck ValidateOpenApi(IEnumerable<EmittedFile> files)
    {
        if (Environment.GetEnvironmentVariable("KOINE_OPENAPI_VALIDATE") is not { Length: > 0 })
        {
            return OpenApiCheck.Skipped;
        }

        if (ResolveOpenApiValidator() is not { } validator)
        {
            return OpenApiCheck.Skipped;
        }

        var fileList = files.ToList();
        string root = Path.Combine(Path.GetTempPath(), "koine-openapi-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var specs = new List<string>();
            foreach (EmittedFile f in fileList)
            {
                string path = Path.Combine(root, f.RelativePath);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                File.WriteAllText(path, f.Contents);
                if (f.RelativePath.EndsWith("openapi.yaml", StringComparison.OrdinalIgnoreCase))
                {
                    specs.Add(path);
                }
            }

            if (specs.Count == 0)
            {
                // Nothing to validate — vacuously OK (a validator was found).
                return new OpenApiCheck(ToolchainAvailable: true, Ok: true, Array.Empty<string>());
            }

            var errors = new List<string>();
            foreach (string spec in specs)
            {
                var args = new List<string>(validator.Arguments) { spec };
                if (RunProcess(validator.FileName, args, root) is not { } run)
                {
                    // The validator refused to launch; treat as no toolchain.
                    return OpenApiCheck.Skipped;
                }

                if (run.ExitCode != 0)
                {
                    errors.AddRange((run.StdOut + run.StdErr)
                        .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
                }
            }

            return errors.Count == 0
                ? new OpenApiCheck(ToolchainAvailable: true, Ok: true, Array.Empty<string>())
                : new OpenApiCheck(ToolchainAvailable: true, Ok: false, errors);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }

    /// <summary>
    /// Locates a usable OpenAPI validator. Order: <c>KOINE_OPENAPI_VALIDATOR</c> override (a command,
    /// optionally with leading args) → <c>openapi-spec-validator</c> → <c>swagger-cli validate</c> →
    /// <c>redocly lint</c>. Returns <c>null</c> when none works so the caller can skip.
    /// </summary>
    private static ToolInvocation? ResolveOpenApiValidator()
    {
        if (Environment.GetEnvironmentVariable("KOINE_OPENAPI_VALIDATOR") is { Length: > 0 } overrideValidator)
        {
            string[] parts = overrideValidator.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            // A whitespace-only override splits to nothing; fall through to PATH discovery rather than
            // indexing into an empty array (the harness must skip, never crash).
            if (parts.Length > 0)
            {
                return new ToolInvocation(parts[0], parts.Skip(1).ToArray());
            }
        }

        if (OnPath("openapi-spec-validator") is { } ospec && CanRun(ospec, ["--help"]))
        {
            return new ToolInvocation(ospec, Array.Empty<string>());
        }

        if (OnPath("swagger-cli") is { } swagger && CanRun(swagger, ["--version"]))
        {
            return new ToolInvocation(swagger, ["validate"]);
        }

        if (OnPath("redocly") is { } redocly && CanRun(redocly, ["--version"]))
        {
            // Redocly's recommended ruleset fails on Koine's intentionally server-less, scheme-less
            // documents; the repo-root redocly.yaml turns off just those style rules.
            string config = RepoPath("redocly.yaml");
            return new ToolInvocation(redocly, File.Exists(config) ? ["lint", "--config", config] : ["lint"]);
        }

        return null;
    }

    /// <summary>How to invoke <c>tsc</c>: a program plus leading arguments (e.g. <c>npx tsc</c>).</summary>
    internal readonly record struct TscInvocation(string FileName, IReadOnlyList<string> Arguments);

    /// <summary>
    /// Locates a usable <c>tsc</c>: an explicit <c>KOINE_TSC</c> override, a direct <c>tsc</c> on
    /// PATH, or <c>npx --no-install tsc</c> when a local TypeScript install is present. Returns
    /// <c>null</c> when none is available so the caller can skip.
    /// </summary>
    internal static TscInvocation? ResolveTsc()
    {
        if (Environment.GetEnvironmentVariable("KOINE_TSC") is { Length: > 0 } overrideTsc)
        {
            return new TscInvocation(overrideTsc, Array.Empty<string>());
        }

        if (OnPath("tsc") is { } direct)
        {
            return new TscInvocation(direct, Array.Empty<string>());
        }

        // Probe the repo-local TypeScript install (tooling/koine-textmate/node_modules)
        // so the TS type-check tests run for real on a developer machine that has run
        // `npm install` there, even when nothing is on PATH and KOINE_TSC is unset.
        if (RepoLocalTsc() is { } repoTsc)
        {
            return new TscInvocation(repoTsc, Array.Empty<string>());
        }

        // npx --no-install only succeeds if TypeScript is already installed locally; probe it.
        if (OnPath("npx") is { } npx && CanRun(npx, ["--no-install", "tsc", "--version"]))
        {
            return new TscInvocation(npx, ["--no-install", "tsc"]);
        }

        return null;
    }

    /// <summary>
    /// Resolves the repo-local <c>tsc</c> at
    /// <c>tooling/koine-textmate/node_modules/.bin/tsc</c> by walking up from the test
    /// assembly's directory to the repo root (the directory containing <c>.git</c>).
    /// Returns <c>null</c> when the repo root or the install cannot be found.
    /// </summary>
    private static string? RepoLocalTsc()
    {
        string[] relatives =
        [
            Path.Combine("node_modules", ".bin", "tsc"),
            Path.Combine("tooling", "koine-textmate", "node_modules", ".bin", "tsc"),
        ];
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (!Directory.Exists(Path.Combine(dir.FullName, ".git")) &&
                !File.Exists(Path.Combine(dir.FullName, ".git")))
            {
                continue;
            }

            return relatives.Select(r => Path.Combine(dir.FullName, r)).FirstOrDefault(File.Exists);
        }

        return null;
    }

    private static string? OnPath(string command)
    {
        string[] names = OperatingSystem.IsWindows() ? [command + ".cmd", command + ".exe", command] : [command];
        string[] dirs = (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
        foreach (string dir in dirs)
        {
            foreach (string name in names)
            {
                string candidate = Path.Combine(dir, name);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private static bool CanRun(string fileName, string[] args) => RunProcess(fileName, args) is { ExitCode: 0 };

    /// <summary>Result of validating an AsyncAPI document with the external CLI.</summary>
    public readonly record struct AsyncApiCheck(bool ToolchainAvailable, bool Ok, IReadOnlyList<string> Errors);

    /// <summary>
    /// Validates <paramref name="yaml"/> with the AsyncAPI CLI (<c>asyncapi validate</c>), resolved
    /// from a <c>KOINE_ASYNCAPI_CLI</c> override or an <c>asyncapi</c> on PATH. The document is written
    /// to a temp file the CLI reads. Returns <c>ToolchainAvailable: false</c> when no CLI is found, so
    /// the caller can mark the conformance INCONCLUSIVE rather than fail.
    /// </summary>
    public static AsyncApiCheck ValidateAsyncApi(string yaml)
    {
        string? cli = Environment.GetEnvironmentVariable("KOINE_ASYNCAPI_CLI") is { Length: > 0 } overrideCli
            ? overrideCli
            : OnPath("asyncapi");
        if (cli is null || !CanRun(cli, ["--version"]))
        {
            return new AsyncApiCheck(ToolchainAvailable: false, Ok: false, Array.Empty<string>());
        }

        string root = Path.Combine(Path.GetTempPath(), "koine-asyncapi-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            string file = Path.Combine(root, "asyncapi.yaml");
            File.WriteAllText(file, yaml);

            ProcessRun? run = RunProcess(cli, ["validate", file], workingDirectory: root);
            if (run is not { } result)
            {
                return new AsyncApiCheck(ToolchainAvailable: false, Ok: false, Array.Empty<string>());
            }

            if (result.ExitCode == 0)
            {
                return new AsyncApiCheck(ToolchainAvailable: true, Ok: true, Array.Empty<string>());
            }

            var errors = (result.StdErr + "\n" + result.StdOut)
                .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToList();
            return new AsyncApiCheck(ToolchainAvailable: true, Ok: false, errors);
        }
        finally
        {
            try { Directory.Delete(root, recursive: true); } catch { /* best-effort cleanup */ }
        }
    }
}
