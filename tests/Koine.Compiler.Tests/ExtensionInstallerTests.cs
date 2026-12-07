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
    private readonly ExtensionInstaller Installer;

    private const string NetFetch = """[{"kind":"net:fetch","hosts":["api.acme.dev"],"description":"why"}]""";

    public ExtensionInstallerTests() => Installer = new ExtensionInstaller(Path.Combine(_work, "installed"));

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
        Installer.Install(Package("v1", "1.0.0")).Version.ShouldBe("1.0.0");
        Installer.GetState("acme")!.Enabled.ShouldBeTrue();
        Directory.Exists(Path.Combine(InstalledRoot, "acme")).ShouldBeTrue();

        Installer.Uninstall("acme").ShouldBeTrue();

        Directory.Exists(Path.Combine(InstalledRoot, "acme")).ShouldBeFalse();
        Installer.GetState("acme").ShouldBeNull();
        Installer.List().ShouldBeEmpty();
        Directory.EnumerateDirectories(InstalledRoot).ShouldBeEmpty(); // no staging left behind
    }

    [Fact]
    public void DisableKeepsFolderAndStateButWithdrawsContributions()
    {
        Installer.Install(Package("v1", "1.0.0")).Enabled.ShouldBeTrue();
        Installer.LoadEnabled().ShouldHaveSingleItem().Manifest!.Id.ShouldBe("acme");

        Installer.SetEnabled("acme", false).Enabled.ShouldBeFalse();

        Installer.LoadEnabled().ShouldBeEmpty();
        Directory.Exists(Path.Combine(InstalledRoot, "acme")).ShouldBeTrue();
        Installer.GetState("acme")!.Version.ShouldBe("1.0.0");
        Installer.SetEnabled("acme", true).Enabled.ShouldBeTrue();
    }

    [Fact]
    public void ADeclaredCapabilityInstallsDisabledUntilTheUserApproves()
    {
        ExtensionState state = Installer.Install(Package("v1", "1.0.0", NetFetch));

        state.Enabled.ShouldBeFalse();
        state.GrantedCapabilities.ShouldBeEmpty();
        Should.Throw<ExtensionInstallException>(() => Installer.SetEnabled("acme", true)).Message.ShouldContain("net:fetch");

        ExtensionState approved = Installer.SetEnabled("acme", true, grantCapabilities: true);
        approved.Enabled.ShouldBeTrue();
        approved.GrantedCapabilities.ShouldBe([new ExtensionCapability.NetFetch(["api.acme.dev"])]);
        new ExtensionInstaller(InstalledRoot).GetState("acme")!.GrantedCapabilities.ShouldBe(approved.GrantedCapabilities); // persisted
    }

    [Fact]
    public void UpdateWithNewCapabilitiesRequiresReapproval()
    {
        Installer.Install(Package("v1", "1.0.0"));

        UpdateOutcome outcome = Installer.Update("acme", Package("v2", "2.0.0", NetFetch));

        outcome.ShouldBe(UpdateOutcome.NeedsApproval);
        Installer.GetState("acme")!.Version.ShouldBe("1.0.0"); // unchanged
        Installer.Update("acme", Package("v2", "2.0.0", NetFetch), grantCapabilities: true).ShouldBe(UpdateOutcome.Updated);
        Installer.GetState("acme")!.Version.ShouldBe("2.0.0");
    }

    [Fact]
    public void SameCapabilityUpdateAppliesAndKeepsTheEnabledState()
    {
        Installer.Install(Package("v1", "1.0.0", NetFetch), grantCapabilities: true);
        Installer.SetEnabled("acme", false);

        Installer.Update("acme", Package("v2", "1.1.0", NetFetch)).ShouldBe(UpdateOutcome.Updated);
        Installer.Update("acme", Package("v3", "1.1.0", NetFetch)).ShouldBe(UpdateOutcome.UpToDate);

        ExtensionState state = Installer.GetState("acme")!;
        state.Version.ShouldBe("1.1.0");
        state.Enabled.ShouldBeFalse();
        state.GrantedCapabilities.ShouldHaveSingleItem();
    }

    [Fact]
    public void AnArchiveIsVerifiedAgainstItsSha256BeforeAnythingIsExtracted()
    {
        string zip = Zip(Package("v1", "1.0.0"));
        string sha = Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(zip)));

        Should.Throw<ExtensionInstallException>(() => Installer.Install(zip, expectedSha256: new string('0', 64)))
            .Message.ShouldContain("Integrity check failed");
        Installer.GetState("acme").ShouldBeNull();

        Installer.Install(zip, expectedSha256: sha.ToUpperInvariant()).Version.ShouldBe("1.0.0");
    }

    [Fact]
    public void AnArchiveMemberEscapingTheTargetIsRefusedAndNothingIsWritten()
    {
        string zip = Zip(Package("v1", "1.0.0"), extraMember: "../escaped.txt");

        Should.Throw<ExtensionInstallException>(() => Installer.Install(zip)).Message.ShouldContain("refused");

        File.Exists(Path.Combine(InstalledRoot, "escaped.txt")).ShouldBeFalse();
        File.Exists(Path.Combine(_work, "escaped.txt")).ShouldBeFalse();
        Installer.GetState("acme").ShouldBeNull();
    }

    [Fact]
    public void AFolderCarryingASymlinkIsRefused()
    {
        Assert.SkipWhen(OperatingSystem.IsWindows(), "symlink creation needs privileges on Windows");
        string pkg = Package("v1", "1.0.0");
        File.CreateSymbolicLink(Path.Combine(pkg, "secret"), "/etc/hosts");

        Should.Throw<ExtensionInstallException>(() => Installer.Install(pkg)).Message.ShouldContain("symbolic link");
        Installer.GetState("acme").ShouldBeNull();
    }

    [Fact]
    public void AnInvalidManifestIsRefusedWithItsDiagnostics()
    {
        string pkg = Package("v1", "not-semver");

        Should.Throw<ExtensionInstallException>(() => Installer.Install(pkg)).Diagnostics.ShouldNotBeEmpty();
        Installer.List().ShouldBeEmpty();
    }

    [Fact]
    public void DevInstallRegistersTheAuthorsFolderInPlace()
    {
        string pkg = Package("dev", "0.1.0");

        Installer.InstallDev(pkg).DevPath.ShouldBe(Path.GetFullPath(pkg));

        Installer.FolderOf("acme").ShouldBe(Path.GetFullPath(pkg));
        Directory.Exists(Path.Combine(InstalledRoot, "acme")).ShouldBeFalse();
        Installer.Uninstall("acme").ShouldBeTrue();
        File.Exists(Path.Combine(pkg, ExtensionManifest.FileName)).ShouldBeTrue(); // the author's files survive
    }

    [Fact]
    public void AnUnapprovedExtensionStillTakesASameCapabilityUpdateAndStaysDisabled()
    {
        Installer.Install(Package("v1", "1.0.0", NetFetch)).Enabled.ShouldBeFalse();

        Installer.Update("acme", Package("v2", "1.1.0", NetFetch)).ShouldBe(UpdateOutcome.Updated);

        ExtensionState state = Installer.GetState("acme")!;
        state.Version.ShouldBe("1.1.0");
        state.Enabled.ShouldBeFalse();
        state.GrantedCapabilities.ShouldBeEmpty();
    }

    [Fact]
    public void UpdateRefusesAForeignIdAndADevInstall()
    {
        Installer.Install(Package("v1", "1.0.0"));
        string other = Path.Combine(_work, "other", "zeta");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, ExtensionManifest.FileName), """
            {"id":"zeta","name":"Z","version":"2.0.0","apiVersion":"0.1.0","description":"d","license":"MIT"}
            """);

        Should.Throw<ExtensionInstallException>(() => Installer.Update("acme", other)).Message.ShouldContain("not 'acme'");
        Installer.GetState("acme")!.Version.ShouldBe("1.0.0");

        Installer.Uninstall("acme");
        Installer.InstallDev(Package("dev", "1.0.0"));
        Should.Throw<ExtensionInstallException>(() => Installer.Update("acme", Package("v2", "2.0.0"))).Message.ShouldContain("dev install");
    }

    [Fact]
    public void UpdateRefusesADowngrade()
    {
        Installer.Install(Package("v2", "2.0.0"));

        Should.Throw<ExtensionInstallException>(() => Installer.Update("acme", Package("v1", "1.9.0"))).Message.ShouldContain("older");
        Installer.GetState("acme")!.Version.ShouldBe("2.0.0");
    }

    [Fact]
    public void AnExtensionNamedLikeTheStagingFolderInstalls()
    {
        string dir = Path.Combine(_work, "pkg", "package");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, ExtensionManifest.FileName), """
            {"id":"package","name":"P","version":"1.0.0","apiVersion":"0.1.0","description":"d","license":"MIT"}
            """);

        Installer.Install(dir).Id.ShouldBe("package");
    }
}
