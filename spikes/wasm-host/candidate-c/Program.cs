// Throwaway spike (#1940), candidate C: run a ported built-in analyzer out of process under the
// ADR 0012 confinement, and export the model view candidates A and B consume.
//
//   export <templateDir> <outDir>    write view-*.txt + expected-*.txt (also proves the port vs the real validator)
//   bench  <view.txt> [iterations]   in-process vs confined-child cold start / warm per-call
//   spin                             prove the CPU ceiling kills a non-terminating analyzer
//   serve | serve-spin               child modes (length-prefixed requests on stdin)
using System.Diagnostics;
using System.Reflection;
using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Services;

return args[0] switch
{
    "export" => Export(args[1], args[2]),
    "bench" => Bench(args[1], args.Length > 2 ? int.Parse(args[2]) : 200),
    "spin" => Spin(),
    "serve" => Serve(spin: false),
    "serve-spin" => Serve(spin: true),
    _ => 2,
};

static int Export(string templateDir, string outDir)
{
    Directory.CreateDirectory(outDir);
    List<SourceFile> files = Directory.EnumerateFiles(templateDir, "*.koi").Order(StringComparer.Ordinal)
        .Select(p => new SourceFile(p, File.ReadAllText(p))).ToList();
    var sw = Stopwatch.StartNew();
    (KoineModel? model, _) = new KoineCompiler().Parse(files);
    double parseMs = sw.Elapsed.TotalMilliseconds;
    sw.Restart();
    string view = ModelView.Serialize(model!, copies: 1);
    double serializeMs = sw.Elapsed.TotalMilliseconds;
    string big = ModelView.Serialize(model!, copies: 100);
    File.WriteAllText(Path.Combine(outDir, "view-pizzeria.txt"), view);
    File.WriteAllText(Path.Combine(outDir, "view-pizzeria-x100.txt"), big);
    File.WriteAllText(Path.Combine(outDir, "expected-pizzeria.txt"), UniqueTypeNames.Analyze(view));
    File.WriteAllText(Path.Combine(outDir, "expected-pizzeria-x100.txt"), UniqueTypeNames.Analyze(big));
    Console.WriteLine($"pizzeria: contexts={model!.Contexts.Count} viewBytes={Encoding.UTF8.GetByteCount(view)} " +
        $"x100Bytes={Encoding.UTF8.GetByteCount(big)} parseMs={parseMs:F1} serializeMs={serializeMs:F2}");

    // Parity: the port must agree with the REAL built-in validator, on the real model and on one
    // that trips every branch (reserved name, duplicate type, aggregate exemption, service collision).
    const string tricky = """
        context A {
          value Money { amount: Decimal }
          value Money { amount: Decimal }
          value String { v: Int }
          aggregate Money root Order {
            entity Order identified by OrderId { n: Int }
          }
          service Money { operation zero(): Int = 0 }
        }
        context B { value Money { amount: Decimal } }
        """;
    foreach ((string name, KoineModel m) in new[] { ("pizzeria", model!), ("tricky", new KoineCompiler().Parse(tricky).Model!) })
    {
        string real = RealValidator(m);
        string port = UniqueTypeNames.Analyze(ModelView.Serialize(m, 1));
        Console.WriteLine($"parity[{name}]: {(real == port ? "MATCH" : "MISMATCH")} ({real.Split('\n', StringSplitOptions.RemoveEmptyEntries).Length} diagnostics)");
        if (real != port) { Console.WriteLine("real:\n" + real + "port:\n" + port); return 1; }
        if (name == "tricky")
        {
            File.WriteAllText(Path.Combine(outDir, "view-tricky.txt"), ModelView.Serialize(m, 1));
        }

        if (name == "tricky")
        {
            File.WriteAllText(Path.Combine(outDir, "expected-tricky.txt"), port);
        }
    }

    return 0;
}

// The built-in validator is internal; reflection keeps the spike from touching src/.
static string RealValidator(KoineModel model)
{
    MethodInfo validate = typeof(KoineCompiler).Assembly.GetType("Koine.Compiler.Semantics.SemanticValidator")!
        .GetMethod("ValidateUniqueTypeNames", BindingFlags.Static | BindingFlags.NonPublic)!;
    var sink = new List<Diagnostic>();
    validate.Invoke(null, [model, sink]);
    return string.Concat(sink.Select(d => $"{d.Code}\t{d.Line}\t{d.Column}\t{d.Message}\n"));
}

static int Bench(string viewPath, int iterations)
{
    string view = File.ReadAllText(viewPath);
    byte[] payload = Encoding.UTF8.GetBytes(view);
    string expected = UniqueTypeNames.Analyze(view);

    var sw = Stopwatch.StartNew();
    for (int i = 0; i < iterations; i++)
    {
        UniqueTypeNames.Analyze(view);
    }

    Console.WriteLine($"in-process: {sw.Elapsed.TotalMilliseconds * 1000 / iterations:F1} us/call");

    sw.Restart();
    using (Child cold = Child.Start("serve", cpuSeconds: 30))
    {
        string first = cold.Call(payload);
        Console.WriteLine($"confined child cold start + first call: {sw.Elapsed.TotalMilliseconds:F0} ms (result {(first == expected ? "MATCH" : "MISMATCH")})");
        Console.WriteLine($"confinement degradations: {(cold.Degradations.Count == 0 ? "none" : string.Join(" | ", cold.Degradations))}");
        cold.Call(payload); // warm the JIT for the steady-state loop below
        sw.Restart();
        for (int i = 0; i < iterations; i++)
        {
            cold.Call(payload);
        }

        Console.WriteLine($"confined child warm: {sw.Elapsed.TotalMilliseconds * 1000 / iterations:F1} us/call over {iterations} calls ({payload.Length} bytes in)");
    }

    return 0;
}

static int Spin()
{
    var sw = Stopwatch.StartNew();
    using Child child = Child.Start("serve-spin", cpuSeconds: 2);
    child.Send(Encoding.UTF8.GetBytes("C\tA\n"));
    bool exited = child.Process.WaitForExit(30_000);
    if (!exited) { child.Process.Kill(true); Console.WriteLine("spin: NOT stopped by the CPU ceiling within 30s"); return 1; }
    Console.WriteLine($"spin: child stopped after {sw.Elapsed.TotalSeconds:F1}s wall, exit code {child.Process.ExitCode} " +
        $"({(child.Process.ExitCode is 152 or 137 ? "SIGXCPU/SIGKILL from RLIMIT_CPU" : "unexpected")})");
    return 0;
}

static int Serve(bool spin)
{
    Stream stdin = Console.OpenStandardInput(), stdout = Console.OpenStandardOutput();
    while (Frame.Read(stdin) is { } request)
    {
        if (spin)
        {
            long n = 0; while (true)
            {
                n++;
            }
        }
        Frame.Write(stdout, Encoding.UTF8.GetBytes(UniqueTypeNames.Analyze(Encoding.UTF8.GetString(request))));
    }

    return 0;
}

/// <summary>The serialized model view every candidate consumes: one line per context, type and service.</summary>
internal static class ModelView
{
    public static string Serialize(KoineModel model, int copies)
    {
        var sb = new StringBuilder();
        foreach (ContextNode ctx in model.Contexts)
        {
            sb.Append("C\t").Append(ctx.Name).Append('\n');
            for (int c = 0; c < copies; c++)
            {
                foreach (TypeDecl t in ctx.AllTypeDecls())
                {
                    string kind = t.GetType().Name.Replace("Decl", string.Empty, StringComparison.Ordinal);
                    sb.Append($"T\t{t.Name}\t{kind}\t{t.Span.Line}\t{t.Span.Column}\n");
                }

                foreach (ServiceDecl s in ctx.Services)
                {
                    sb.Append($"S\t{s.Name}\t{s.Span.Line}\t{s.Span.Column}\n");
                }
            }
        }

        return sb.ToString();
    }
}

/// <summary>Port of SemanticValidator.ValidateUniqueTypeNames (KOI0908 / KOI0102) over the view.</summary>
internal static class UniqueTypeNames
{
    private static readonly HashSet<string> Reserved = ["List", "Set", "Map", "Range", "String", "Int", "Decimal", "Bool", "Instant"];

    public static string Analyze(string view)
    {
        var sb = new StringBuilder();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (string line in view.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string[] f = line.Split('\t');
            switch (f[0])
            {
                case "C": seen.Clear(); break;
                case "T":
                    if (Reserved.Contains(f[1]))
                    {
                        sb.Append($"KOI0908\t{f[3]}\t{f[4]}\t'{f[1]}' is a reserved built-in type name and cannot name a type\n");
                    }

                    if (f[2] != "Aggregate" && !seen.Add(f[1]))
                    {
                        sb.Append($"KOI0102\t{f[3]}\t{f[4]}\tduplicate type '{f[1]}'\n");
                    }

                    break;
                case "S":
                    if (!seen.Add(f[1]))
                    {
                        sb.Append($"KOI0102\t{f[2]}\t{f[3]}\tservice '{f[1]}' collides with a type or service of the same name\n");
                    }

                    break;
            }
        }

        return sb.ToString();
    }
}

internal static class Frame
{
    public static byte[]? Read(Stream s)
    {
        byte[] len = new byte[4];
        if (s.ReadAtLeast(len, 4, throwOnEndOfStream: false) < 4)
        {
            return null;
        }

        byte[] body = new byte[BitConverter.ToInt32(len)];
        s.ReadExactly(body);
        return body;
    }

    public static void Write(Stream s, byte[] body)
    {
        s.Write(BitConverter.GetBytes(body.Length));
        s.Write(body);
        s.Flush();
    }
}

/// <summary>A child process started under ScenarioSandbox.Plan, the ADR 0012 confinement, via reflection.</summary>
internal sealed class Child : IDisposable
{
    public required Process Process { get; init; }
    public required IReadOnlyList<string> Degradations { get; init; }
    public required string RunDir { get; init; }

    public static Child Start(string mode, int cpuSeconds)
    {
        Assembly exec = Assembly.Load("Koine.Execution");
        Type optionsType = exec.GetType("Koine.Execution.ScenarioSandboxOptions")!;
        object options = Activator.CreateInstance(optionsType, nonPublic: true)!;
        optionsType.GetProperty("CpuLimit")!.SetValue(options, (TimeSpan?)TimeSpan.FromSeconds(cpuSeconds));
        string runDir = Directory.CreateTempSubdirectory("koine-spike-").FullName;
        object plan = exec.GetType("Koine.Execution.ScenarioSandbox")!.GetMethod("Plan", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)!
            .Invoke(null, [Environment.ProcessPath!, new List<string> { mode }, runDir, options])!;
        Type planType = plan.GetType();
        var psi = new ProcessStartInfo((string)planType.GetProperty("FileName")!.GetValue(plan)!)
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            WorkingDirectory = runDir,
        };
        foreach (string a in (IReadOnlyList<string>)planType.GetProperty("Arguments")!.GetValue(plan)!)
        {
            psi.ArgumentList.Add(a);
        }

        foreach ((string k, string v) in (IReadOnlyDictionary<string, string>)planType.GetProperty("Environment")!.GetValue(plan)!)
        {
            psi.Environment[k] = v;
        }

        Process p = Process.Start(psi)!;
        planType.GetMethod("Attach")!.Invoke(plan, [p]);
        return new Child { Process = p, RunDir = runDir, Degradations = [.. (IReadOnlyList<string>)planType.GetProperty("Degradations")!.GetValue(plan)!] };
    }

    public void Send(byte[] payload) => Frame.Write(Process.StandardInput.BaseStream, payload);

    public string Call(byte[] payload)
    {
        Send(payload);
        return Encoding.UTF8.GetString(Frame.Read(Process.StandardOutput.BaseStream) ?? throw new IOException("child closed"));
    }

    public void Dispose()
    {
        try { Process.StandardInput.Close(); Process.WaitForExit(5_000); } catch (IOException) { }
        if (!Process.HasExited)
        {
            Process.Kill(true);
        }

        Process.Dispose();
        Directory.Delete(RunDir, recursive: true);
    }
}
