using Koine.Compiler.Diagnostics;
using Koine.Compiler.Extensions;
using Shouldly;
using Xunit;

namespace Koine.Compiler.Tests;

/// <summary>
/// <c>apiVersion</c> negotiation (issue #1939): the host accepts <c>[MinVersion, MaxVersion]</c>, the
/// floor is a constant that is never raised, and only the ceiling moves with releases.
/// </summary>
public sealed class ExtensionApiVersionTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("koine-api-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    [Fact]
    public void TheCompatibilityFloorIsNeverRaised()
    {
        // Raising this is a breaking change for every published extension.
        // See #1936: the floor is a constant; only the ceiling moves.
        KoineExtensionApi.MinVersion.ShouldBe(new Version(0, 1, 0));
    }

    [Fact]
    public void TheCeilingIsAtOrAboveTheFloor() =>
        KoineExtensionApi.MaxVersion.ShouldBeGreaterThanOrEqualTo(KoineExtensionApi.MinVersion);

    [Fact]
    public void TheWholeRangeIsSupportedAndNothingOutsideIt()
    {
        KoineExtensionApi.IsSupported(KoineExtensionApi.MinVersion).ShouldBeTrue();
        KoineExtensionApi.IsSupported(KoineExtensionApi.MaxVersion).ShouldBeTrue();
        Version max = KoineExtensionApi.MaxVersion;
        KoineExtensionApi.IsSupported(new Version(max.Major, max.Minor, max.Build + 1)).ShouldBeFalse();
        KoineExtensionApi.IsSupported(new Version(0, 0, 9)).ShouldBeFalse();
    }

    [Fact]
    public void AnApiVersionAboveTheCeilingIsADiagnosticNamingBothVersions()
    {
        ExtensionLoaderTests.WriteExtension(_root, "future", "future", """
            {"id":"future","name":"N","version":"1.0.0","apiVersion":"99.0.0","description":"d","license":"MIT"}
            """);

        Diagnostic diag = ExtensionLoader.Discover(_root).ShouldHaveSingleItem().Diagnostics.ShouldHaveSingleItem();

        diag.Code.ShouldBe(DiagnosticCodes.ExtensionApiVersionUnsupported);
        diag.Message.ShouldContain("99.0.0");
        diag.Message.ShouldContain(KoineExtensionApi.MaxVersion.ToString(3));
        diag.Message.ShouldContain("newer Koine");
    }

    [Fact]
    public void AnApiVersionBelowTheFloorSaysItIsOlderNotThatKoineIsTooOld()
    {
        ExtensionLoaderTests.WriteExtension(_root, "old", "old", """
            {"id":"old","name":"N","version":"1.0.0","apiVersion":"0.0.9","description":"d","license":"MIT"}
            """);

        Diagnostic diag = ExtensionLoader.Discover(_root).ShouldHaveSingleItem().Diagnostics.ShouldHaveSingleItem();

        diag.Code.ShouldBe(DiagnosticCodes.ExtensionApiVersionUnsupported);
        diag.Message.ShouldContain("older");
        diag.Message.ShouldNotContain("newer Koine");
    }

    [Fact]
    public void ASemverApiVersionTooLargeToCompareFailsClosed()
    {
        ExtensionLoaderTests.WriteExtension(_root, "huge", "huge", """
            {"id":"huge","name":"N","version":"1.0.0","apiVersion":"0.1.99999999999","description":"d","license":"MIT"}
            """);

        ExtensionLoader.Discover(_root).ShouldHaveSingleItem().Diagnostics.ShouldHaveSingleItem()
            .Code.ShouldBe(DiagnosticCodes.ExtensionApiVersionUnsupported);
    }

    [Fact]
    public void ABadExtensionVersionDoesNotHideTheApiVersionNegotiation()
    {
        ExtensionLoaderTests.WriteExtension(_root, "both", "both", """
            {"id":"both","name":"N","version":"1.0","apiVersion":"99.0.0","description":"d","license":"MIT"}
            """);

        ExtensionLoader.Discover(_root).ShouldHaveSingleItem().Diagnostics.Select(d => d.Code)
            .ShouldBe([DiagnosticCodes.ExtensionVersionNotSemver, DiagnosticCodes.ExtensionApiVersionUnsupported]);
    }

    [Fact]
    public void APrereleaseOfASupportedVersionIsSupported()
    {
        ExtensionLoaderTests.WriteExtension(_root, "pre", "pre", """
            {"id":"pre","name":"N","version":"1.0.0","apiVersion":"0.1.0-beta.1","description":"d","license":"MIT"}
            """);

        ExtensionLoader.Discover(_root).ShouldHaveSingleItem().Diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public void ANonSemverApiVersionIsReportedOnceAsNotSemverNotAlsoAsUnsupported()
    {
        ExtensionLoaderTests.WriteExtension(_root, "junk", "junk", """
            {"id":"junk","name":"N","version":"1.0.0","apiVersion":"latest","description":"d","license":"MIT"}
            """);

        ExtensionLoader.Discover(_root).ShouldHaveSingleItem().Diagnostics.ShouldHaveSingleItem()
            .Code.ShouldBe(DiagnosticCodes.ExtensionVersionNotSemver);
    }
}
