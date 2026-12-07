using Koine.Cli;
using Koine.Compiler.Extensions;
using Shouldly;
using Xunit;

namespace Koine.Compiler.Tests;

/// <summary><c>koine ext search|install|uninstall|enable|disable|update|list</c> (issue #1941).</summary>
[Collection(CliConsoleCollection.Name)]
public sealed class ExtCommandTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("koine-ext-cmd-").FullName;

    public void Dispose() => Directory.Delete(_work, recursive: true);

    private string Root => Path.Combine(_work, "installed");

    private (int Code, string Out, string Err) Run(params string[] args)
    {
        TextWriter prevOut = Console.Out, prevErr = Console.Error;
        var sout = new StringWriter();
        var serr = new StringWriter();
        try
        {
            Console.SetOut(sout);
            Console.SetError(serr);
            return (Program.Run([.. args, "--root", Root]), sout.ToString(), serr.ToString());
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }
    }

    private string Package(string id, string capabilities = "[]")
    {
        string dir = Path.Combine(_work, "src", id);
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ExtensionManifest.FileName), $$"""
            {"id":"{{id}}","name":"{{id}} name","version":"1.0.0","apiVersion":"0.1.0","description":"d","license":"MIT","capabilities":{{capabilities}}}
            """);
        return dir;
    }

    [Fact]
    public void ListPrintsInstalledExtensionsWithTheirEnabledState()
    {
        Run("ext", "list").Out.ShouldContain("no extensions installed.");
        Run("ext", "install", Package("alpha")).Code.ShouldBe(0);
        Run("ext", "install", Package("beta")).Code.ShouldBe(0);
        Run("ext", "disable", "beta").Code.ShouldBe(0);

        (int code, string stdout, _) = Run("ext", "list");

        code.ShouldBe(0);
        stdout.ShouldContain("alpha 1.0.0 enabled");
        stdout.ShouldContain("beta 1.0.0 disabled");
    }

    [Fact]
    public void DevInstallRegistersALocalFolderWithoutCopyingIt()
    {
        string pkg = Package("alpha");

        (int code, string stdout, _) = Run("ext", "install", "--dev", pkg);

        code.ShouldBe(0);
        stdout.ShouldContain($"(dev: {Path.GetFullPath(pkg)})");
        Directory.Exists(Path.Combine(Root, "alpha")).ShouldBeFalse();
    }

    [Fact]
    public void InstallPrintsDeclaredCapabilitiesAndStaysDisabledWithoutConsent()
    {
        string pkg = Package("alpha", """[{"kind":"net:fetch","hosts":["api.acme.dev"]}]""");

        (int code, string stdout, _) = Run("ext", "install", pkg);

        code.ShouldBe(0);
        stdout.ShouldContain("alpha 1.0.0 disabled");
        stdout.ShouldContain("fetch from: api.acme.dev");
        stdout.ShouldContain("koine ext enable alpha --yes");
        Run("ext", "enable", "alpha").Code.ShouldBe(1);
        Run("ext", "enable", "alpha", "--yes").Out.ShouldContain("alpha 1.0.0 enabled");
    }

    [Fact]
    public void SearchListsCatalogueEntriesWithCapabilitiesBeforeInstall()
    {
        Package("alpha", """[{"kind":"fs:read","paths":["docs"]}]""");

        (int code, string stdout, _) = Run("ext", "search", "alpha", "--from", Path.Combine(_work, "src"));

        code.ShouldBe(0);
        stdout.ShouldContain("alpha 1.0.0 - alpha name");
        stdout.ShouldContain("read files: docs");
        Run("ext", "search").Code.ShouldBe(1); // no --from: no catalogue yet
    }

    [Fact]
    public void UninstallRemovesItAndAnUnknownIdFails()
    {
        Run("ext", "install", Package("alpha"));

        Run("ext", "uninstall", "alpha").Out.ShouldContain("uninstalled: alpha");
        (int code, _, string stderr) = Run("ext", "uninstall", "alpha");
        code.ShouldBe(1);
        stderr.ShouldContain("not installed");
    }

    [Fact]
    public void UpdateRefusesACapabilityEscalationUntilYes()
    {
        Run("ext", "install", Package("alpha"));
        string v2 = Path.Combine(_work, "v2", "alpha");
        Directory.CreateDirectory(v2);
        File.WriteAllText(Path.Combine(v2, ExtensionManifest.FileName), """
            {"id":"alpha","name":"A","version":"2.0.0","apiVersion":"0.1.0","description":"d","license":"MIT",
             "capabilities":[{"kind":"net:fetch","hosts":["api.acme.dev"]}]}
            """);

        (int code, _, string stderr) = Run("ext", "update", "alpha", v2);
        code.ShouldBe(1);
        stderr.ShouldContain("nothing changed");

        (code, string stdout, _) = Run("ext", "update", "alpha", v2, "--yes");
        code.ShouldBe(0);
        stdout.ShouldContain("updated: alpha 2.0.0 enabled");
        Run("ext", "update", "alpha", v2).Out.ShouldContain("already up to date");
    }

    [Fact]
    public void InstallWithYesInstallsEnabledAndDevRefusesSha256()
    {
        string pkg = Package("alpha", """[{"kind":"net:fetch","hosts":["api.acme.dev"]}]""");

        Run("ext", "install", pkg, "--yes").Out.ShouldContain("alpha 1.0.0 enabled");
        (int code, _, string stderr) = Run("ext", "install", "--dev", Package("beta"), "--sha256", "00");
        code.ShouldBe(1);
        stderr.ShouldContain("--dev registers a folder in place");
    }
}
