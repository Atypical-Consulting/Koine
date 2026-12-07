using Koine.Compiler.Diagnostics;
using Koine.Compiler.Extensions;
using Shouldly;
using Xunit;

namespace Koine.Compiler.Tests;

/// <summary>The local extension catalogue (issue #1941): one entry per valid manifest, invalid ones reported.</summary>
public sealed class ExtensionCatalogueTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("koine-catalogue-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private const string AcmeManifest = """
        {"id":"acme","name":"Acme Dark","version":"1.2.0","apiVersion":"0.1.0","description":"A dark theme.","license":"MIT",
         "capabilities":[{"kind":"net:fetch","hosts":["api.acme.dev"],"description":"why"}],
         "contributes":{"themes":[{"id":"acme","label":"Acme","path":"./t.json"}]}}
        """;

    private void WriteAcme()
    {
        ExtensionLoaderTests.WriteExtension(_root, "acme", "acme", AcmeManifest);
        File.WriteAllText(Path.Combine(_root, "acme", "t.json"), "{}");
    }

    [Fact]
    public async Task ReturnsOneEntryPerValidManifestCarryingItsCapabilities()
    {
        WriteAcme();
        ExtensionLoaderTests.WriteExtension(_root, "plain", "plain");

        var catalogue = new LocalExtensionCatalogue(_root);
        IReadOnlyList<CatalogueEntry> all = await catalogue.SearchAsync("", TestContext.Current.CancellationToken);

        all.Select(e => e.Id).ShouldBe(["acme", "plain"]);
        CatalogueEntry acme = all[0];
        acme.Name.ShouldBe("Acme Dark");
        acme.Version.ShouldBe("1.2.0");
        acme.ApiVersion.ShouldBe("0.1.0");
        acme.Kinds.ShouldBe(["themes"]);
        acme.Capabilities.ShouldBe([new ExtensionCapability.NetFetch(["api.acme.dev"])]);
        acme.ArtifactUrl.ShouldBe(Path.Combine(_root, "acme"));
        catalogue.Diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public async Task OmitsAnInvalidManifestAndReportsItsDiagnostic()
    {
        WriteAcme();
        ExtensionLoaderTests.WriteExtension(_root, "broken", "broken", "{ not json");

        var catalogue = new LocalExtensionCatalogue(_root);

        (await catalogue.SearchAsync("", TestContext.Current.CancellationToken)).ShouldHaveSingleItem().Id.ShouldBe("acme");
        catalogue.Diagnostics.ShouldHaveSingleItem().Code.ShouldBe(DiagnosticCodes.ExtensionManifestMalformed);
    }

    [Fact]
    public async Task SearchMatchesIdNameOrDescriptionCaseInsensitively()
    {
        WriteAcme();
        ExtensionLoaderTests.WriteExtension(_root, "plain", "plain");
        var catalogue = new LocalExtensionCatalogue(_root);
        CancellationToken ct = TestContext.Current.CancellationToken;

        (await catalogue.SearchAsync("DARK", ct)).ShouldHaveSingleItem().Id.ShouldBe("acme");
        (await catalogue.SearchAsync("nothing-matches", ct)).ShouldBeEmpty();
        (await catalogue.GetAsync("plain", ct))!.Id.ShouldBe("plain");
        (await catalogue.GetAsync("missing", ct)).ShouldBeNull();
    }
}
