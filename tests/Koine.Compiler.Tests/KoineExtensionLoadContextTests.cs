using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Koine.Compiler.Emit;
using Koine.Compiler.Extensions;
using Koine.Compiler.Semantics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Shouldly;
using Xunit;

namespace Koine.Compiler.Tests;

/// <summary>
/// The collectible per-extension load context (issue #1939): dependency isolation and unload for the
/// .NET plugin seams, with the contract assembly shared with the host. Real assemblies are compiled
/// with Roslyn into temp folders, one folder per "extension".
/// </summary>
public sealed class KoineExtensionLoadContextTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("koine-alc-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(_root, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A loaded assembly may still be mapped on some platforms; the temp folder is disposable.
        }
    }

    private static readonly MetadataReference[] FrameworkRefs =
    [
        .. ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p) is var f && (f.StartsWith("System.", StringComparison.Ordinal) || f is "netstandard.dll" or "mscorlib.dll"))
            .Select(p => MetadataReference.CreateFromFile(p)),
    ];

    private static string Compile(string folder, string assemblyName, string source, params string[] references)
    {
        Directory.CreateDirectory(folder);
        string path = Path.Combine(folder, assemblyName + ".dll");
        CSharpCompilation compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            [.. FrameworkRefs, .. references.Select(r => MetadataReference.CreateFromFile(r))],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Microsoft.CodeAnalysis.Emit.EmitResult result = compilation.Emit(path);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        return path;
    }

    // An extension folder holding a plugin that reports the version of the shared-name dependency it
    // was built and shipped with.
    private string ExtensionWithDependency(string extension, string depVersion)
    {
        string folder = Path.Combine(_root, extension);
        string build = Path.Combine(_root, "build-" + extension);
        string dep = Compile(build, "Koine.TestDep", $$"""
            [assembly: System.Reflection.AssemblyVersion("{{depVersion}}.0.0.0")]
            public static class Dep { public static string V => "{{depVersion}}"; }
            """);
        Directory.CreateDirectory(folder);
        File.Copy(dep, Path.Combine(folder, "Koine.TestDep.dll"));
        return Compile(folder, "Koine.TestPlugin" + extension, """
            public static class Plugin { public static string DepVersion() => Dep.V; }
            """, dep);
    }

    private static string DepVersionOf(Assembly plugin) =>
        (string)plugin.GetType("Plugin")!.GetMethod("DepVersion")!.Invoke(null, null)!;

    [Fact]
    public void TwoExtensionsCarryingDifferentVersionsOfTheSameDependencyBothLoad()
    {
        string a = ExtensionWithDependency("A", "1");
        string b = ExtensionWithDependency("B", "2");

        using var contextA = new KoineExtensionLoadContext(Path.GetDirectoryName(a)!, a);
        using var contextB = new KoineExtensionLoadContext(Path.GetDirectoryName(b)!, b);

        DepVersionOf(contextA.LoadFromAssemblyPath(a)).ShouldBe("1");
        DepVersionOf(contextB.LoadFromAssemblyPath(b)).ShouldBe("2");
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static WeakReference LoadThenDispose(string plugin)
    {
        var context = new KoineExtensionLoadContext(Path.GetDirectoryName(plugin)!, plugin);
        DepVersionOf(context.LoadFromAssemblyPath(plugin)).ShouldBe("1");
        var weak = new WeakReference(context);
        context.Dispose();
        return weak;
    }

    [Fact]
    public void DisposeUnloadsTheContext()
    {
        WeakReference weak = LoadThenDispose(ExtensionWithDependency("U", "1"));

        for (var i = 0; weak.IsAlive && i < 20; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }

        weak.IsAlive.ShouldBeFalse();
    }

    [Fact]
    public void ProvidersAndAnalyzersFromAnExtensionAreAssignableToTheHostContract()
    {
        string folder = Path.Combine(_root, "contract");
        string compiler = typeof(IEmitterProvider).Assembly.Location;
        Directory.CreateDirectory(folder);
        // The extension ships its own copy of the contract assembly; the host's must still win.
        File.Copy(compiler, Path.Combine(folder, Path.GetFileName(compiler)));
        string plugin = Compile(folder, "Koine.TestContractPlugin", """
            using Koine.Compiler.Emit;
            using Koine.Compiler.Semantics;
            public sealed class ExtProvider : IEmitterProvider
            {
                public string Target => "ext-test";
                public IEmitter Create(EmitterOptions options) => throw new System.NotSupportedException();
            }
            public sealed class ExtAnalyzer : IModelAnalyzer
            {
                public string Id => "ext.test";
                public void Analyze(AnalyzerContext context) { }
            }
            """, compiler);

        IEmitterProvider provider = EmitterLoader.Load([plugin]).ShouldHaveSingleItem();
        IModelAnalyzer analyzer = AnalyzerLoader.Load([plugin]).ShouldHaveSingleItem();

        provider.Target.ShouldBe("ext-test");
        analyzer.Id.ShouldBe("ext.test");
        AssemblyLoadContext.GetLoadContext(provider.GetType().Assembly).ShouldBeOfType<KoineExtensionLoadContext>();
        provider.GetType().GetInterfaces().ShouldContain(typeof(IEmitterProvider));
        AssemblyLoadContext.GetLoadContext(typeof(IEmitterProvider).Assembly).ShouldBe(AssemblyLoadContext.Default);
    }

    [Fact]
    public void AFileThatIsNotAnAssemblyIsSkippedNotACrash()
    {
        string bogus = Path.Combine(_root, "Koine.NotAnAssembly.dll");
        File.WriteAllText(bogus, "not a PE file");

        EmitterLoader.Load([bogus]).ShouldBeEmpty();
        AnalyzerLoader.Load([bogus]).ShouldBeEmpty();
    }
}
