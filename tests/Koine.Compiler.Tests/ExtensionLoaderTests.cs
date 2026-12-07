using Koine.Cli;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Extensions;
using Shouldly;
using Xunit;

namespace Koine.Compiler.Tests;

/// <summary>Extension discovery (issue #1937): one <see cref="LoadedExtension"/> per folder, never a throw.</summary>
public sealed class ExtensionLoaderTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("koine-exts-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    internal static void WriteExtension(string root, string folder, string id, string? rawManifest = null)
    {
        string dir = Path.Combine(root, folder);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ExtensionManifest.FileName), rawManifest ?? $$"""
            {"id":"{{id}}","name":"N","version":"1.0.0","apiVersion":"0.1.0","description":"d","license":"MIT"}
            """);
    }

    [Fact]
    public void DiscoversEveryFolderAndOnlyTheMismatchedOneCarriesDiagnostics()
    {
        WriteExtension(_root, "acme-dark", "acme-dark");
        WriteExtension(_root, "zeta", "not-zeta");

        IReadOnlyList<LoadedExtension> found = ExtensionLoader.Discover(_root);

        found.Select(e => Path.GetFileName(e.FolderPath)).ShouldBe(["acme-dark", "zeta"]);
        found[0].Diagnostics.ShouldBeEmpty();
        found[0].Manifest!.Id.ShouldBe("acme-dark");
        found[1].Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(DiagnosticCodes.ExtensionIdMismatch);
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{"id":"broken"}""")]   // missing required fields
    [InlineData("null")]
    public void MalformedManifestIsADiagnosticNotAnException(string raw)
    {
        WriteExtension(_root, "broken", "broken", raw);

        LoadedExtension ext = ExtensionLoader.Discover(_root).ShouldHaveSingleItem();

        ext.Manifest.ShouldBeNull();
        ext.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(DiagnosticCodes.ExtensionManifestMalformed);
    }

    [Fact]
    public void FolderWithoutAManifestIsReported()
    {
        Directory.CreateDirectory(Path.Combine(_root, "empty"));

        ExtensionLoader.Discover(_root).ShouldHaveSingleItem().Diagnostics
            .ShouldHaveSingleItem().Message.ShouldContain("no koine-extension.json");
    }

    [Fact]
    public void HiddenFoldersAreNotExtensions()
    {
        Directory.CreateDirectory(Path.Combine(_root, ".git"));
        WriteExtension(_root, "acme-dark", "acme-dark");

        ExtensionLoader.Discover(_root).ShouldHaveSingleItem().Manifest!.Id.ShouldBe("acme-dark");
    }

    [Fact]
    public void MissingRootYieldsNothing() =>
        ExtensionLoader.Discover(Path.Combine(_root, "nope")).ShouldBeEmpty();
}

/// <summary><c>koine ext validate</c>: prints diagnostics and exits non-zero on any error.</summary>
[Collection(CliConsoleCollection.Name)]
public sealed class CliExtValidateTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("koine-ext-cli-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static (int Code, string Out, string Err) Run(params string[] args)
    {
        TextWriter prevOut = Console.Out, prevErr = Console.Error;
        var sout = new StringWriter();
        var serr = new StringWriter();
        try
        {
            Console.SetOut(sout);
            Console.SetError(serr);
            return (Program.Run(args), sout.ToString(), serr.ToString());
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }
    }

    [Fact]
    public void ValidExtensionFolderExitsZero()
    {
        ExtensionLoaderTests.WriteExtension(_root, "acme-dark", "acme-dark");

        (int code, string stdout, _) = Run("ext", "validate", Path.Combine(_root, "acme-dark"));

        code.ShouldBe(0);
        stdout.ShouldContain("acme-dark");
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/koine-extension.json")]
    public void ExtensionFolderWithTrailingSeparatorOrTheManifestFileItselfExitsZero(string suffix)
    {
        ExtensionLoaderTests.WriteExtension(_root, "acme-dark", "acme-dark");

        Run("ext", "validate", Path.Combine(_root, "acme-dark") + suffix).Code.ShouldBe(0);
    }

    [Fact]
    public void MissingOrEmptyRootExitsOne()
    {
        (int code, _, string stderr) = Run("ext", "validate", Path.Combine(_root, "nope"));

        code.ShouldBe(1);
        stderr.ShouldContain("no extensions found");
    }

    [Fact]
    public void RootWithAnInvalidExtensionExitsOneAndPrintsTheCode()
    {
        ExtensionLoaderTests.WriteExtension(_root, "acme-dark", "acme-dark");
        ExtensionLoaderTests.WriteExtension(_root, "zeta", "not-zeta");

        (int code, _, string stderr) = Run("ext", "validate", _root);

        code.ShouldBe(1);
        stderr.ShouldContain("KOI5001");
    }
}
