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

    public void Dispose()
    {
        Koine.Cli.Commands.ExtRegistrySettings.Handler = null;
        Directory.Delete(_work, recursive: true);
    }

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
    }

    [Fact]
    public void TheRootDefaultsToTheEnvironmentThenToTheUserProfile()
    {
        string? saved = Environment.GetEnvironmentVariable("KOINE_EXTENSIONS_DIR");
        try
        {
            Environment.SetEnvironmentVariable("KOINE_EXTENSIONS_DIR", null);
            new Koine.Cli.Commands.ExtRootSettings().ResolveRoot().ShouldBe(
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".koine", "extensions"));

            Environment.SetEnvironmentVariable("KOINE_EXTENSIONS_DIR", _work);
            new Koine.Cli.Commands.ExtRootSettings().ResolveRoot().ShouldBe(_work);
            new Koine.Cli.Commands.ExtRootSettings { Root = Root }.ResolveRoot().ShouldBe(Root); // --root wins
        }
        finally
        {
            Environment.SetEnvironmentVariable("KOINE_EXTENSIONS_DIR", saved);
        }
    }

    // --- the registry index (issue #2237) ---------------------------------------------------------

    private const string Index = RemoteExtensionCatalogueTests.IndexUrl;

    /// <summary>Zip <see cref="Package"/>'s folder; the bytes the registry serves.</summary>
    private byte[] Zip(string id, string capabilities = "[]")
    {
        string zip = Path.Combine(_work, id + ".zip");
        System.IO.Compression.ZipFile.CreateFromDirectory(Package(id, capabilities), zip);
        return File.ReadAllBytes(zip);
    }

    /// <summary>Serve an index of one entry for <paramref name="id"/>, and <paramref name="archive"/> at its artifact URL.</summary>
    private static StubHttpHandler Registry(string id, byte[] archive, string? sha256 = null, string artifact = "https://registry.test/artifacts/a.zip", string apiVersion = "0.1.0", bool artifactMissing = false)
    {
        string sha = sha256 ?? Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(archive));
        string index = $$"""
            {"schemaVersion":1,"extensions":[{"id":"{{id}}","version":"1.0.0","apiVersion":"{{apiVersion}}","name":"{{id}} name",
             "description":"from the registry","license":"MIT","artifact":"{{artifact}}","sha256":"{{sha}}",
             "capabilities":[{"kind":"fs:read","paths":["docs"]}],"kinds":[]}]}
            """;
        var handler = new StubHttpHandler(new()
        {
            [Index] = () => StubHttpHandler.Ok(index),
            ["https://registry.test/artifacts/a.zip"] = () => artifactMissing ? new HttpResponseMessage(System.Net.HttpStatusCode.NotFound) : StubHttpHandler.Ok(archive),
        });
        Koine.Cli.Commands.ExtRegistrySettings.Handler = handler;
        return handler;
    }

    [Fact]
    public void SearchWithoutFromListsTheRegistryIndex()
    {
        Registry("remote-one", []);

        (int code, string stdout, _) = Run("ext", "search", "remote", "--index", Index);

        code.ShouldBe(0);
        stdout.ShouldContain("remote-one 1.0.0 - remote-one name");
        stdout.ShouldContain("read files: docs");
        stdout.ShouldContain("install: koine ext install remote-one");
    }

    [Fact]
    public void SearchReadsTheIndexFromTheEnvironmentWhenNoOptionIsGiven()
    {
        Registry("env-one", []);
        Environment.SetEnvironmentVariable("KOINE_EXTENSION_INDEX", Index);
        try
        {
            Run("ext", "search").Out.ShouldContain("env-one 1.0.0");
        }
        finally
        {
            Environment.SetEnvironmentVariable("KOINE_EXTENSION_INDEX", null);
        }
    }

    [Fact]
    public void AnUnreachableIndexFailsTheSearchWithADiagnostic()
    {
        Koine.Cli.Commands.ExtRegistrySettings.Handler = new StubHttpHandler([]);

        (int code, string stdout, string stderr) = Run("ext", "search", "--index", Index);

        code.ShouldBe(1);
        (stdout + stderr).ShouldContain("HTTP 404");
    }

    [Fact]
    public void InstallByIdDownloadsVerifiesAndInstallsFromTheRegistry()
    {
        Registry("remote-one", Zip("remote-one", """[{"kind":"fs:read","paths":["docs"]}]"""));

        (int code, string stdout, string stderr) = Run("ext", "install", "remote-one", "--index", Index);

        stderr.ShouldBeEmpty();
        code.ShouldBe(0);
        stdout.ShouldContain("installed: remote-one 1.0.0 disabled"); // declares a capability: consent still applies
        stdout.ShouldContain("verified against the registry index");
        Directory.Exists(Path.Combine(Root, "remote-one")).ShouldBeTrue();
    }

    [Fact]
    public void ATamperedRegistryArchiveIsRefusedAndTheRootIsUnchanged()
    {
        Registry("remote-one", Zip("remote-one"), sha256: new string('0', 64));

        (int code, _, string stderr) = Run("ext", "install", "remote-one", "--index", Index);

        code.ShouldBe(1);
        stderr.ShouldContain("Integrity check failed");
        Directory.Exists(Path.Combine(Root, "remote-one")).ShouldBeFalse();
        File.Exists(Path.Combine(Root, ExtensionInstaller.StateFileName)).ShouldBeFalse();
    }

    [Fact]
    public void ABareIdAlwaysMeansTheRegistryEvenWhenAFolderOfThatNameExists()
    {
        StubHttpHandler handler = Registry("remote-one", Zip("remote-one"));
        string cwd = Environment.CurrentDirectory;
        Environment.CurrentDirectory = Path.Combine(_work, "src"); // holds a local folder named remote-one
        try
        {
            Run("ext", "install", "remote-one", "--index", Index).Out.ShouldContain("verified against the registry index");
        }
        finally
        {
            Environment.CurrentDirectory = cwd;
        }

        handler.Requested.ShouldContain("https://registry.test/artifacts/a.zip");
    }

    [Fact]
    public void InstallByIdRefusesSha256AndReportsAnArtifactThatCannotBeDownloaded()
    {
        Registry("remote-one", [], artifactMissing: true);

        (int code, _, string stderr) = Run("ext", "install", "remote-one", "--sha256", new string('0', 64), "--index", Index);
        code.ShouldBe(1);
        stderr.ShouldContain("--sha256 verifies a local archive");

        (code, _, stderr) = Run("ext", "install", "remote-one", "--index", Index);
        code.ShouldBe(1);
        stderr.ShouldContain("HTTP 404");
        Directory.Exists(Path.Combine(Root, "remote-one")).ShouldBeFalse();
    }

    [Fact]
    public void AnIndexUrlThatIsNotAbsoluteIsRefused()
    {
        (int code, _, string stderr) = Run("ext", "search", "--index", "registry/index.json");

        code.ShouldBe(1);
        stderr.ShouldContain("not an absolute index URL");
    }

    [Fact]
    public void AnEntryForANewerExtensionApiIsMarkedInSearchAndNeverDownloaded()
    {
        StubHttpHandler handler = Registry("future-one", Zip("future-one"), apiVersion: "9.0.0");

        Run("ext", "search", "--index", Index).Out.ShouldContain("incompatible: targets extension API 9.0.0");
        (int code, _, string stderr) = Run("ext", "install", "future-one", "--index", Index);

        code.ShouldBe(1);
        stderr.ShouldContain("nothing was downloaded");
        handler.Requested.ShouldNotContain("https://registry.test/artifacts/a.zip");
    }

    [Fact]
    public void AnArtifactOffTheRegistrysOriginIsNeverDownloaded()
    {
        StubHttpHandler handler = Registry("remote-one", Zip("remote-one"), artifact: "https://elsewhere.test/a.zip");

        (int code, string stdout, string stderr) = Run("ext", "install", "remote-one", "--index", Index);

        code.ShouldBe(1);
        stderr.ShouldContain("no registry extension 'remote-one'");
        (stdout + stderr).ShouldContain("origin");
        handler.Requested.ShouldBe([Index]);
        Directory.Exists(Path.Combine(Root, "remote-one")).ShouldBeFalse();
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
