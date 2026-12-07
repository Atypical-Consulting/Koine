using System.Net;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Extensions;
using Shouldly;
using Xunit;

namespace Koine.Compiler.Tests;

/// <summary>Serves canned responses by absolute URL; any other URL is a 404. Records nothing it was not asked.</summary>
internal sealed class StubHttpHandler(Dictionary<string, Func<HttpResponseMessage>> routes) : HttpMessageHandler
{
    public List<string> Requested { get; } = [];

    public static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK) { Content = new StringContent(body) };

    public static HttpResponseMessage Ok(byte[] body) => new(HttpStatusCode.OK) { Content = new ByteArrayContent(body) };

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        string url = request.RequestUri!.AbsoluteUri;
        Requested.Add(url);
        return Task.FromResult(routes.TryGetValue(url, out Func<HttpResponseMessage>? respond) ? respond() : new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}

/// <summary>The registry-index source behind <see cref="IExtensionCatalogue"/> (issue #2237, ADR 0034).</summary>
public sealed class RemoteExtensionCatalogueTests
{
    internal const string IndexUrl = "https://registry.test/index.json";
    internal const string Sha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

    internal static string Entry(string id, string extra = "", string artifact = "artifacts/x.zip") => $$"""
        {"id":"{{id}}","version":"1.2.0","apiVersion":"0.1.0","name":"{{id}} name","description":"desc {{id}}","license":"MIT",
         "source":"https://github.com/acme/{{id}}","artifact":"{{artifact}}","sha256":"{{Sha}}",
         "capabilities":[{"kind":"net:fetch","hosts":["api.acme.test"]}],"kinds":["themes"]{{extra}}}
        """;

    private static RemoteExtensionCatalogue Catalogue(string? index, out StubHttpHandler handler)
    {
        handler = new StubHttpHandler(index is null ? [] : new() { [IndexUrl] = () => StubHttpHandler.Ok(index) });
        return new RemoteExtensionCatalogue(new HttpClient(handler), new Uri(IndexUrl));
    }

    [Fact]
    public async Task ParsesEntriesWithCapabilitiesApiVersionAndSha256()
    {
        RemoteExtensionCatalogue catalogue = Catalogue($$"""{"schemaVersion":1,"extensions":[{{Entry("acme-dark")}}]}""", out _);

        IReadOnlyList<CatalogueEntry> entries = await catalogue.SearchAsync("", TestContext.Current.CancellationToken);

        CatalogueEntry e = entries.ShouldHaveSingleItem();
        e.Id.ShouldBe("acme-dark");
        e.Version.ShouldBe("1.2.0");
        e.ApiVersion.ShouldBe("0.1.0");
        e.Sha256.ShouldBe(Sha);
        e.Kinds.ShouldBe(["themes"]);
        e.SourceUrl.ShouldBe("https://github.com/acme/acme-dark");
        e.ArtifactUrl.ShouldBe("https://registry.test/artifacts/x.zip"); // resolved against the index
        e.Capabilities.ShouldHaveSingleItem().ShouldBeOfType<ExtensionCapability.NetFetch>();
        catalogue.Diagnostics.ShouldBeEmpty();
    }

    [Fact]
    public async Task SearchMatchesIdNameOrDescriptionAndGetFindsById()
    {
        RemoteExtensionCatalogue catalogue = Catalogue($$"""{"extensions":[{{Entry("acme-dark")}},{{Entry("beta-snips")}}]}""", out StubHttpHandler handler);
        CancellationToken ct = TestContext.Current.CancellationToken;

        (await catalogue.SearchAsync("DESC BETA", ct)).ShouldHaveSingleItem().Id.ShouldBe("beta-snips");
        (await catalogue.GetAsync("acme-dark", ct)).ShouldNotBeNull();
        (await catalogue.GetAsync("missing", ct)).ShouldBeNull();
        handler.Requested.Count.ShouldBe(1); // the index is fetched once
    }

    [Theory]
    [InlineData("capabilities")]
    [InlineData("apiVersion")]
    [InlineData("sha256")]
    public async Task RejectsAnEntryMissingARequiredFieldWithADiagnostic(string field)
    {
        string without = Entry("bad-one").Replace(field switch
        {
            "capabilities" => "\"capabilities\":[{\"kind\":\"net:fetch\",\"hosts\":[\"api.acme.test\"]}],",
            "apiVersion" => "\"apiVersion\":\"0.1.0\",",
            _ => $"\"sha256\":\"{Sha}\",",
        }, "");
        RemoteExtensionCatalogue catalogue = Catalogue($$"""{"extensions":[{{without}},{{Entry("good-one")}}]}""", out _);

        IReadOnlyList<CatalogueEntry> entries = await catalogue.SearchAsync("", TestContext.Current.CancellationToken);

        entries.ShouldHaveSingleItem().Id.ShouldBe("good-one");
        Diagnostic d = catalogue.Diagnostics.ShouldHaveSingleItem();
        d.Code.ShouldBe(DiagnosticCodes.ExtensionManifestMalformed);
        d.Message.ShouldContain("'bad-one'");
        d.Message.ShouldContain(field);
    }

    [Theory]
    [InlineData("https://elsewhere.test/x.zip")]
    [InlineData("http://registry.test/x.zip")]
    public async Task RejectsAnArtifactOffTheRegistrysHttpsOrigin(string artifact)
    {
        RemoteExtensionCatalogue catalogue = Catalogue($$"""{"extensions":[{{Entry("off-origin", artifact: artifact)}}]}""", out _);

        (await catalogue.SearchAsync("", TestContext.Current.CancellationToken)).ShouldBeEmpty();
        catalogue.Diagnostics.ShouldHaveSingleItem().Message.ShouldContain("origin");
    }

    [Theory]
    [InlineData("https://registry.test/attacker/evil.zip")] // same host, another repository's folder
    [InlineData("artifacts/x")] // not a .zip or .tar
    public async Task RejectsAnArtifactOutsideTheIndexsFolderOrNotAnArchive(string artifact)
    {
        const string nested = "https://registry.test/acme/registry/index.json";
        string index = $$"""{"extensions":[{{Entry("elsewhere", artifact: artifact)}}]}""";
        var handler = new StubHttpHandler(new() { [nested] = () => StubHttpHandler.Ok(index) });
        var catalogue = new RemoteExtensionCatalogue(new HttpClient(handler), new Uri(nested));

        (await catalogue.SearchAsync("", TestContext.Current.CancellationToken)).ShouldBeEmpty();
        catalogue.Diagnostics.ShouldHaveSingleItem().Message.ShouldContain("registry's own folder");
    }

    [Fact]
    public async Task ARepeatedIdIsReportedAndTheFirstEntryWins()
    {
        string second = Entry("twice").Replace("1.2.0", "9.9.9");
        RemoteExtensionCatalogue catalogue = Catalogue($$"""{"extensions":[{{Entry("twice")}},{{second}}]}""", out _);

        (await catalogue.SearchAsync("", TestContext.Current.CancellationToken)).ShouldHaveSingleItem().Version.ShouldBe("1.2.0");
        catalogue.Diagnostics.ShouldHaveSingleItem().Message.ShouldContain("already listed");
    }

    [Fact]
    public async Task AnIndexLargerThanTheCapWithoutContentLengthIsADiagnostic()
    {
        var handler = new StubHttpHandler(new()
        {
            [IndexUrl] = () =>
            {
                var content = new StreamContent(new MemoryStream(new byte[RemoteExtensionCatalogue.MaxIndexBytes + 1]));
                content.Headers.ContentLength = null; // chunked: only the running count can stop it
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            },
        });
        var catalogue = new RemoteExtensionCatalogue(new HttpClient(handler), new Uri(IndexUrl));

        (await catalogue.SearchAsync("", TestContext.Current.CancellationToken)).ShouldBeEmpty();
        catalogue.Diagnostics.ShouldHaveSingleItem().Message.ShouldContain("limit");
    }

    [Fact]
    public async Task RejectsAnEntryWhoseCapabilityDoesNotType()
    {
        string entry = Entry("wild").Replace("[\"api.acme.test\"]", "[\"api.acme.test\"],\"paths\":[\"x\"]");
        RemoteExtensionCatalogue catalogue = Catalogue($$"""{"extensions":[{{entry}}]}""", out _);

        (await catalogue.SearchAsync("", TestContext.Current.CancellationToken)).ShouldBeEmpty();
        catalogue.Diagnostics.ShouldHaveSingleItem().Message.ShouldContain("capability");
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("[]")]
    [InlineData("{\"extensions\":{}}")]
    [InlineData("null")]
    [InlineData("{\"extensions\":[42, null, \"x\"]}")]
    public async Task AMalformedIndexIsADiagnosticNeverAThrow(string index)
    {
        RemoteExtensionCatalogue catalogue = Catalogue(index, out _);

        (await catalogue.SearchAsync("", TestContext.Current.CancellationToken)).ShouldBeEmpty();
        catalogue.Diagnostics.ShouldNotBeEmpty();
        catalogue.Diagnostics.ShouldAllBe(d => d.Code == DiagnosticCodes.ExtensionManifestMalformed);
    }

    [Fact]
    public async Task AnUnreachableIndexIsADiagnostic()
    {
        RemoteExtensionCatalogue catalogue = Catalogue(null, out _);

        (await catalogue.SearchAsync("", TestContext.Current.CancellationToken)).ShouldBeEmpty();
        catalogue.Diagnostics.ShouldHaveSingleItem().Message.ShouldContain("HTTP 404");
    }

    [Fact]
    public async Task AnIndexNotServedOverHttpsIsRefusedWithoutAFetch()
    {
        var handler = new StubHttpHandler([]);
        var catalogue = new RemoteExtensionCatalogue(new HttpClient(handler), new Uri("http://registry.test/index.json"));

        (await catalogue.SearchAsync("", TestContext.Current.CancellationToken)).ShouldBeEmpty();
        catalogue.Diagnostics.ShouldHaveSingleItem().Message.ShouldContain("https");
        handler.Requested.ShouldBeEmpty();
    }

    [Fact]
    public async Task DownloadRefusesAnArtifactLargerThanTheCap()
    {
        var handler = new StubHttpHandler(new()
        {
            ["https://registry.test/big.zip"] = () =>
            {
                HttpResponseMessage r = StubHttpHandler.Ok([1, 2, 3]);
                r.Content.Headers.ContentLength = SafeArchiveExtractor.DefaultMaxArchiveBytes + 1;
                return r;
            },
        });
        var catalogue = new RemoteExtensionCatalogue(new HttpClient(handler), new Uri(IndexUrl));
        CatalogueEntry entry = new("big", "1.0.0", "0.1.0", "Big", "", "", [], [], "https://registry.test/big.zip", null, Sha);
        using var sink = new MemoryStream();

        await Should.ThrowAsync<ExtensionInstallException>(() => catalogue.DownloadAsync(entry, sink, TestContext.Current.CancellationToken));
        sink.Length.ShouldBe(0);
    }
}
