using System.IO.Compression;
using System.Security.Cryptography;
using Koine.Compiler.Extensions;
using Shouldly;
using Xunit;

namespace Koine.Compiler.Tests;

/// <summary>Install / uninstall / enable / disable / update (issue #1941): consent-gated, integrity-checked, never runs anything.</summary>
public sealed class ExtensionInstallerTests : IDisposable
{
    private readonly string _work = Directory.CreateTempSubdirectory("koine-installer-").FullName;
    private readonly ExtensionInstaller _installer;

    private const string NetFetch = """[{"kind":"net:fetch","hosts":["api.acme.dev"],"description":"why"}]""";

    public ExtensionInstallerTests() => _installer = new ExtensionInstaller(Path.Combine(_work, "installed"));

    public void Dispose() => Directory.Delete(_work, recursive: true);

    private string InstalledRoot => Path.Combine(_work, "installed");

    /// <summary>Write an "acme" package folder under <c>&lt;work&gt;/&lt;tag&gt;/acme</c> and return its path.</summary>
    private string Package(string tag, string version, string capabilities = "[]")
    {
        string dir = Path.Combine(_work, tag, "acme");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ExtensionManifest.FileName), $$"""
            {"id":"acme","name":"Acme","version":"{{version}}","apiVersion":"0.1.0","description":"d","license":"MIT","capabilities":{{capabilities}}}
            """);
        return dir;
    }

    private string Zip(string folder, string name = "acme.zip", string? extraMember = null)
    {
        string path = Path.Combine(_work, name);
        using ZipArchive zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (string file in Directory.EnumerateFiles(folder))
        {
            zip.CreateEntryFromFile(file, Path.GetFileName(file));
        }

        if (extraMember is not null)
        {
            using StreamWriter w = new(zip.CreateEntry(extraMember).Open());
            w.Write("x");
        }

        return path;
    }

    [Fact]
    public void InstallThenUninstallLeavesNoFolderAndNoState()
    {
        _installer.Install(Package("v1", "1.0.0")).Version.ShouldBe("1.0.0");
        _installer.GetState("acme")!.Enabled.ShouldBeTrue();
        Directory.Exists(Path.Combine(InstalledRoot, "acme")).ShouldBeTrue();

        _installer.Uninstall("acme").ShouldBeTrue();

        Directory.Exists(Path.Combine(InstalledRoot, "acme")).ShouldBeFalse();
        _installer.GetState("acme").ShouldBeNull();
        _installer.List().ShouldBeEmpty();
        Directory.EnumerateDirectories(InstalledRoot).ShouldBeEmpty(); // no staging left behind
    }

    [Fact]
    public void DisableKeepsFolderAndStateButWithdrawsContributions()
    {
        _installer.Install(Package("v1", "1.0.0")).Enabled.ShouldBeTrue();
        _installer.LoadEnabled().ShouldHaveSingleItem().Manifest!.Id.ShouldBe("acme");

        _installer.SetEnabled("acme", false).Enabled.ShouldBeFalse();

        _installer.LoadEnabled().ShouldBeEmpty();
        Directory.Exists(Path.Combine(InstalledRoot, "acme")).ShouldBeTrue();
        _installer.GetState("acme")!.Version.ShouldBe("1.0.0");
        _installer.SetEnabled("acme", true).Enabled.ShouldBeTrue();
    }

    [Fact]
    public void ADeclaredCapabilityInstallsDisabledUntilTheUserApproves()
    {
        ExtensionState state = _installer.Install(Package("v1", "1.0.0", NetFetch));

        state.Enabled.ShouldBeFalse();
        state.GrantedCapabilities.ShouldBeEmpty();
        Should.Throw<ExtensionInstallException>(() => _installer.SetEnabled("acme", true)).Message.ShouldContain("net:fetch");

        ExtensionState approved = _installer.SetEnabled("acme", true, grantCapabilities: true);
        approved.Enabled.ShouldBeTrue();
        approved.GrantedCapabilities.ShouldBe([new ExtensionCapability.NetFetch(["api.acme.dev"])]);
        new ExtensionInstaller(InstalledRoot).GetState("acme")!.GrantedCapabilities.ShouldBe(approved.GrantedCapabilities); // persisted
    }

    [Fact]
    public void UpdateWithNewCapabilitiesRequiresReapproval()
    {
        _installer.Install(Package("v1", "1.0.0"));

        UpdateOutcome outcome = _installer.Update("acme", Package("v2", "2.0.0", NetFetch));

        outcome.ShouldBe(UpdateOutcome.NeedsApproval);
        _installer.GetState("acme")!.Version.ShouldBe("1.0.0"); // unchanged
        _installer.Update("acme", Package("v2", "2.0.0", NetFetch), grantCapabilities: true).ShouldBe(UpdateOutcome.Updated);
        _installer.GetState("acme")!.Version.ShouldBe("2.0.0");
    }

    [Fact]
    public void SameCapabilityUpdateAppliesAndKeepsTheEnabledState()
    {
        _installer.Install(Package("v1", "1.0.0", NetFetch), grantCapabilities: true);
        _installer.SetEnabled("acme", false);

        _installer.Update("acme", Package("v2", "1.1.0", NetFetch)).ShouldBe(UpdateOutcome.Updated);
        _installer.Update("acme", Package("v3", "1.1.0", NetFetch)).ShouldBe(UpdateOutcome.UpToDate);

        ExtensionState state = _installer.GetState("acme")!;
        state.Version.ShouldBe("1.1.0");
        state.Enabled.ShouldBeFalse();
        state.GrantedCapabilities.ShouldHaveSingleItem();
    }

    [Fact]
    public void AnArchiveIsVerifiedAgainstItsSha256BeforeAnythingIsExtracted()
    {
        string zip = Zip(Package("v1", "1.0.0"));
        string sha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(zip)));

        Should.Throw<ExtensionInstallException>(() => _installer.Install(zip, expectedSha256: new string('0', 64)))
            .Message.ShouldContain("Integrity check failed");
        _installer.GetState("acme").ShouldBeNull();

        _installer.Install(zip, expectedSha256: sha.ToUpperInvariant()).Version.ShouldBe("1.0.0");
    }

    [Fact]
    public void AnArchiveMemberEscapingTheTargetIsRefusedAndNothingIsWritten()
    {
        string zip = Zip(Package("v1", "1.0.0"), extraMember: "../escaped.txt");

        Should.Throw<ExtensionInstallException>(() => _installer.Install(zip)).Message.ShouldContain("refused");

        File.Exists(Path.Combine(InstalledRoot, "escaped.txt")).ShouldBeFalse();
        File.Exists(Path.Combine(_work, "escaped.txt")).ShouldBeFalse();
        _installer.GetState("acme").ShouldBeNull();
    }

    [Fact]
    public void AFolderCarryingASymlinkIsRefused()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "symlink creation needs privileges on Windows");
        string pkg = Package("v1", "1.0.0");
        File.CreateSymbolicLink(Path.Combine(pkg, "secret"), "/etc/hosts");

        Should.Throw<ExtensionInstallException>(() => _installer.Install(pkg)).Message.ShouldContain("symbolic link");
        _installer.GetState("acme").ShouldBeNull();
    }

    [Fact]
    public void AnInvalidManifestIsRefusedWithItsDiagnostics()
    {
        string pkg = Package("v1", "not-semver");

        Should.Throw<ExtensionInstallException>(() => _installer.Install(pkg)).Diagnostics.ShouldNotBeEmpty();
        _installer.List().ShouldBeEmpty();
    }

    [Fact]
    public void DevInstallRegistersTheAuthorsFolderInPlace()
    {
        string pkg = Package("dev", "0.1.0");

        _installer.InstallDev(pkg).DevPath.ShouldBe(Path.GetFullPath(pkg));

        _installer.FolderOf("acme").ShouldBe(Path.GetFullPath(pkg));
        Directory.Exists(Path.Combine(InstalledRoot, "acme")).ShouldBeFalse();
        _installer.Uninstall("acme").ShouldBeTrue();
        File.Exists(Path.Combine(pkg, ExtensionManifest.FileName)).ShouldBeTrue(); // the author's files survive
    }

    [Fact]
    public void AnUnapprovedExtensionStillTakesASameCapabilityUpdateAndStaysDisabled()
    {
        _installer.Install(Package("v1", "1.0.0", NetFetch)).Enabled.ShouldBeFalse();

        _installer.Update("acme", Package("v2", "1.1.0", NetFetch)).ShouldBe(UpdateOutcome.Updated);

        ExtensionState state = _installer.GetState("acme")!;
        state.Version.ShouldBe("1.1.0");
        state.Enabled.ShouldBeFalse();
        state.GrantedCapabilities.ShouldBeEmpty();
    }

    [Fact]
    public void UpdateRefusesAForeignIdAndADevInstall()
    {
        _installer.Install(Package("v1", "1.0.0"));
        string other = Path.Combine(_work, "other", "zeta");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, ExtensionManifest.FileName), """
            {"id":"zeta","name":"Z","version":"2.0.0","apiVersion":"0.1.0","description":"d","license":"MIT"}
            """);

        Should.Throw<ExtensionInstallException>(() => _installer.Update("acme", other)).Message.ShouldContain("not 'acme'");
        _installer.GetState("acme")!.Version.ShouldBe("1.0.0");

        _installer.Uninstall("acme");
        _installer.InstallDev(Package("dev", "1.0.0"));
        Should.Throw<ExtensionInstallException>(() => _installer.Update("acme", Package("v2", "2.0.0"))).Message.ShouldContain("dev install");
    }

    [Fact]
    public void UpdateRefusesADowngrade()
    {
        _installer.Install(Package("v2", "2.0.0"));

        Should.Throw<ExtensionInstallException>(() => _installer.Update("acme", Package("v1", "1.9.0"))).Message.ShouldContain("older");
        _installer.GetState("acme")!.Version.ShouldBe("2.0.0");
    }

    [Fact]
    public void AnExtensionNamedLikeTheStagingFolderInstalls()
    {
        string dir = Path.Combine(_work, "pkg", "package");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ExtensionManifest.FileName), """
            {"id":"package","name":"P","version":"1.0.0","apiVersion":"0.1.0","description":"d","license":"MIT"}
            """);

        _installer.Install(dir).Id.ShouldBe("package");
    }

    [Fact]
    public void UpdateRefusesAPreReleaseOfTheInstalledVersionAndIgnoresBuildMetadata()
    {
        _installer.Install(Package("v1", "1.0.0"));

        Should.Throw<ExtensionInstallException>(() => _installer.Update("acme", Package("rc", "1.0.0-rc.1"))).Message.ShouldContain("older");
        _installer.Update("acme", Package("build", "1.0.0+b7")).ShouldBe(UpdateOutcome.UpToDate);
    }

    [Fact]
    public void LoadEnabledSkipsADevInstallThatGainedAnUngrantedCapability()
    {
        string pkg = Package("dev", "1.0.0");
        _installer.InstallDev(pkg);
        _installer.LoadEnabled().Count.ShouldBe(1);

        Package("dev", "1.0.0", NetFetch);

        _installer.LoadEnabled().ShouldBeEmpty();
    }
}
