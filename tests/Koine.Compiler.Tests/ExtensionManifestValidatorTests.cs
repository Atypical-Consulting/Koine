using Koine.Compiler.Diagnostics;
using Koine.Compiler.Extensions;
using Shouldly;
using Xunit;

namespace Koine.Compiler.Tests;

/// <summary>
/// The seven Stage 0 manifest rules (issue #1937) plus the capability-kind check, one test per rule,
/// each asserting the <c>KOI50xx</c> code a broken manifest is rejected with.
/// </summary>
public sealed class ExtensionManifestValidatorTests : IDisposable
{
    private static readonly IReadOnlySet<string> KnownCommands = new HashSet<string> { "check", "format" };

    // A real folder named after the extension, so path containment can canonicalize its root.
    private readonly string _root = Directory.CreateTempSubdirectory("koine-ext-").FullName;
    private readonly string _folder;

    public ExtensionManifestValidatorTests()
    {
        _folder = Path.Combine(_root, "acme-dark");
        Directory.CreateDirectory(Path.Combine(_folder, "themes"));
        Directory.CreateDirectory(Path.Combine(_folder, "templates", "subscriptions"));
        File.WriteAllText(Path.Combine(_folder, "themes", "acme-dark.json"), "{}");
        File.WriteAllText(Path.Combine(_folder, "templates", "subscriptions", "template.json"), "{}");
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static ExtensionManifest Manifest(ExtensionContributions? contributes = null, string id = "acme-dark",
        string version = "1.0.0", string apiVersion = "0.1.0", IReadOnlyList<ExtensionCapabilityDeclaration>? capabilities = null) => new()
        {
            Id = id,
            Name = "Acme Dark",
            Version = version,
            ApiVersion = apiVersion,
            Description = "d",
            License = "MIT",
            Contributes = contributes ?? new(),
            Capabilities = capabilities ?? [],
        };

    private static ExtensionManifest ManifestWithThemePath(string path) =>
        Manifest(new() { Themes = [new() { Id = "acme-dark", Label = "Acme Dark", Path = path }] });

    private IReadOnlyList<Diagnostic> Validate(ExtensionManifest m) =>
        ExtensionManifestValidator.Validate(m, _folder, KnownCommands);

    [Fact]
    public void AWellFormedManifestHasNoDiagnostics()
    {
        ExtensionManifest m = Manifest(new()
        {
            Themes = [new() { Id = "acme-dark", Label = "Acme Dark", Path = "./themes/acme-dark.json" }],
            Templates = [new() { Path = "templates/subscriptions" }],
            Commands = [new() { Id = "acme-dark.check", Title = "Acme: Check", Runs = "check" }],
            Settings = [new() { Key = "acme-dark.compactMode", Type = "boolean", Label = "Compact" }],
        }, capabilities: [new() { Kind = "net:fetch", Hosts = ["acme.example"] }]);

        Validate(m).ShouldBeEmpty();
    }

    [Theory]
    [InlineData("acme-light")]  // folder mismatch
    [InlineData("Acme-Dark")]   // not ^[a-z0-9][a-z0-9-]*$
    public void IdMustMatchThePatternAndEqualTheFolderName(string id) =>
        Validate(Manifest(id: id)).ShouldContain(d => d.Code == DiagnosticCodes.ExtensionIdMismatch);

    [Theory]
    [InlineData("1.0", "0.1.0")]
    [InlineData("1.0.0", "v0.1.0")]
    [InlineData("01.0.0", "0.1.0")]
    public void VersionAndApiVersionMustBeSemver(string version, string apiVersion) =>
        Validate(Manifest(version: version, apiVersion: apiVersion))
            .ShouldContain(d => d.Code == DiagnosticCodes.ExtensionVersionNotSemver);

    [Fact]
    public void PrereleaseAndBuildMetadataAreValidSemver() =>
        Validate(Manifest(version: "1.0.0-beta.1+sha.abc", apiVersion: "0.1.0")).ShouldBeEmpty();

    [Theory]
    [InlineData("../../etc/passwd")]
    [InlineData("themes/../../outside.json")]
    [InlineData("/etc/passwd")]
    public void PathEscapingTheExtensionFolderIsRejected(string path)
    {
        IReadOnlyList<Diagnostic> diags = Validate(ManifestWithThemePath(path));

        diags.ShouldContain(d => d.Code == "KOI5003");
    }

    [Fact]
    public void SnippetAndTemplatePathsAreContainedToo()
    {
        ExtensionManifest m = Manifest(new()
        {
            Snippets = [new() { Language = "koine", Path = "../snippets.json" }],
            Templates = [new() { Path = "../../templates" }],
        });

        Validate(m).Count(d => d.Code == DiagnosticCodes.ExtensionPathEscapes).ShouldBe(2);
    }

    [Fact]
    public void CommandRunningAnUnknownCommandIdIsRejected()
    {
        ExtensionManifest m = Manifest(new() { Commands = [new() { Id = "acme-dark.go", Title = "Go", Runs = "rm-rf" }] });

        Validate(m).ShouldContain(d => d.Code == DiagnosticCodes.ExtensionUnknownCommand && d.Message.Contains("rm-rf"));
    }

    [Theory]
    [InlineData("compactMode")]
    [InlineData("acme.compactMode")]
    [InlineData("acme-darker.compactMode")]
    public void SettingKeyMustBeNamespacedByTheExtensionId(string key)
    {
        ExtensionManifest m = Manifest(new() { Settings = [new() { Key = key, Type = "boolean", Label = "x" }] });

        Validate(m).ShouldContain(d => d.Code == DiagnosticCodes.ExtensionSettingNotNamespaced);
    }

    [Fact]
    public void ReservedExecutableContributionKeyIsRejectedAsNotYetSupported()
    {
        ExtensionManifest m = ExtensionManifest.Parse("""
            {"id":"acme-dark","name":"A","version":"1.0.0","apiVersion":"0.1.0","description":"d","license":"MIT",
             "contributes":{"emitters":[{"id":"a"}]}}
            """);

        Diagnostic d = Validate(m).ShouldHaveSingleItem();
        d.Code.ShouldBe(DiagnosticCodes.ExtensionUnsupportedContribution);
        d.Message.ShouldContain("'emitters'");
        d.Message.ShouldContain("reserved");
    }

    [Fact]
    public void AnAnalyzerContributionIsNoLongerReserved()
    {
        File.WriteAllBytes(Path.Combine(_folder, "rules.wasm"), [0x00, 0x61, 0x73, 0x6d, 0x01, 0x00, 0x00, 0x00]);
        ExtensionManifest m = ExtensionManifest.Parse("""
            {"id":"acme-dark","name":"A","version":"1.0.0","apiVersion":"0.1.0","description":"d","license":"MIT",
             "contributes":{"analyzers":[{"id":"unique-names","path":"rules.wasm","abi":1}]}}
            """);

        m.Contributes.Analyzers.ShouldHaveSingleItem().Abi.ShouldBe(AnalyzerContribution.SupportedAbi);
        Validate(m).ShouldBeEmpty();
    }

    [Fact]
    public void AnAnalyzerIsHeldToTheAbiThePathAndTheIdRules()
    {
        File.WriteAllText(Path.Combine(_folder, "rules.txt"), "");
        ExtensionManifest m = Manifest(new()
        {
            Analyzers =
            [
                new() { Id = "future", Path = "rules.wasm", Abi = 2 },
                new() { Id = "Not-Kebab", Path = "rules.txt", Abi = 1 },
                new() { Id = "escapes", Path = "../rules.wasm", Abi = 1 },
                new() { Id = "future", Path = "rules.wasm", Abi = 1 },
            ],
        });

        IReadOnlyList<Diagnostic> diags = Validate(m);
        diags.ShouldContain(d => d.Code == DiagnosticCodes.ExtensionInvalidValue && d.Message.Contains("ABI 2"));
        diags.ShouldContain(d => d.Code == DiagnosticCodes.ExtensionInvalidValue && d.Message.Contains("'rules.txt' must name a .wasm module"));
        diags.ShouldContain(d => d.Code == DiagnosticCodes.ExtensionInvalidValue && d.Message.Contains("analyzers id 'Not-Kebab'"));
        diags.ShouldContain(d => d.Code == DiagnosticCodes.ExtensionPathEscapes && d.Message.StartsWith("analyzers path '../rules.wasm'"));
        diags.ShouldContain(d => d.Code == DiagnosticCodes.ExtensionPathMissing && d.Message.StartsWith("analyzers path 'rules.wasm'"));
        diags.ShouldContain(d => d.Code == DiagnosticCodes.ExtensionDuplicateContribution && d.Message == "analyzers declares 'future' more than once.");
    }

    [Fact]
    public void UnknownContributionKeyIsRejectedByName()
    {
        ExtensionManifest m = ExtensionManifest.Parse("""
            {"id":"acme-dark","name":"A","version":"1.0.0","apiVersion":"0.1.0","description":"d","license":"MIT",
             "contributes":{"widgets":[]}}
            """);

        Diagnostic d = Validate(m).ShouldHaveSingleItem();
        d.Code.ShouldBe(DiagnosticCodes.ExtensionUnsupportedContribution);
        d.Message.ShouldContain("'widgets'");
    }

    [Fact]
    public void DuplicateContributionIdWithinOneKindIsRejected()
    {
        ExtensionManifest m = Manifest(new()
        {
            McpServers = [new() { Id = "acme-mcp", Label = "A", Command = "npx" }, new() { Id = "acme-mcp", Label = "B", Command = "npx" }],
            // The same id under a DIFFERENT kind is not a duplicate.
            ExportPresets = [new() { Id = "acme-mcp", Label = "P", Format = "svg" }],
        });

        Validate(m).ShouldHaveSingleItem().Code.ShouldBe(DiagnosticCodes.ExtensionDuplicateContribution);
    }

    [Fact]
    public void DuplicateIdsAreCaughtForEveryIdentifiedKind()
    {
        ExtensionManifest m = Manifest(new()
        {
            Themes = [new() { Id = "t", Label = "A", Path = "themes/acme-dark.json" }, new() { Id = "t", Label = "B", Path = "themes/acme-dark.json" }],
            Commands = [new() { Id = "c", Title = "A", Runs = "check" }, new() { Id = "c", Title = "B", Runs = "check" }],
            Settings = [new() { Key = "acme-dark.s", Type = "string", Label = "A" }, new() { Key = "acme-dark.s", Type = "string", Label = "B" }],
            McpServers = [new() { Id = "m", Label = "A", Command = "x" }, new() { Id = "m", Label = "B", Command = "x" }],
            ExportPresets = [new() { Id = "e", Label = "A", Format = "svg" }, new() { Id = "e", Label = "B", Format = "svg" }],
            SeverityProfiles = [new() { Id = "p", Label = "A" }, new() { Id = "p", Label = "B" }],
        });

        Validate(m).Where(d => d.Code == DiagnosticCodes.ExtensionDuplicateContribution)
            .Select(d => d.Message.Split(' ')[0])
            .ShouldBe(["themes", "commands", "settings", "mcpServers", "exportPresets", "severityProfiles"]);
    }

    [Fact]
    public void PathThatStaysInsideButNamesNothingIsMissing()
    {
        ExtensionManifest m = Manifest(new()
        {
            Themes = [new() { Id = "t", Label = "T", Path = "themes/nope.json" }],
            Snippets = [new() { Language = "koine", Path = "." }],
            Templates = [new() { Path = "themes" }, new() { Path = "." }],
        });

        Validate(m).Count(d => d.Code == DiagnosticCodes.ExtensionPathMissing).ShouldBe(4);
    }

    [Fact]
    public void PathShapedIconIsContainedButAnEmojiIsNot()
    {
        Validate(Manifest() with { Icon = "🌒" }).ShouldBeEmpty();
        Validate(Manifest() with { Icon = "../icon.png" }).ShouldContain(d => d.Code == DiagnosticCodes.ExtensionPathEscapes);
    }

    [Fact]
    public void SchemaValuesAreCheckedAtRuntime()
    {
        ExtensionManifest m = Manifest(new()
        {
            Themes = [new() { Id = "Not Kebab", Label = "T", Path = "themes/acme-dark.json" }],
            Settings = [new() { Key = "acme-dark.x", Type = "banana", Label = " " }],
            ExportPresets = [new() { Id = "gif", Label = "G", Format = "gif", Options = System.Text.Json.JsonDocument.Parse("[]").RootElement }],
            SeverityProfiles = [new() { Id = "p", Label = "P", Rules = new Dictionary<string, string> { ["FOO"] = "fatal" } }],
        });

        Validate(m).Count(d => d.Code == DiagnosticCodes.ExtensionInvalidValue).ShouldBe(6);
    }

    [Theory]
    [InlineData("/")]
    [InlineData("/.")]
    public void FolderNameIsReadFromTheFullPath(string suffix)
    {
        IReadOnlyList<Diagnostic> diags = ExtensionManifestValidator.Validate(Manifest(), _folder + suffix, KnownCommands);

        diags.ShouldBeEmpty();
    }

    [Fact]
    public void UnknownCapabilityKindIsRejected() =>
        Validate(Manifest(capabilities: [new() { Kind = "shell:anything" }]))
            .ShouldHaveSingleItem().Code.ShouldBe(DiagnosticCodes.ExtensionUnknownCapability);

    [Fact]
    public void DiagnosticsPointAtTheManifestFile() =>
        Validate(Manifest(id: "nope")).ShouldAllBe(d => d.Span.File == Path.Combine(_folder, ExtensionManifest.FileName));

    [Theory]
    [InlineData("go", "templates", "fileExtension", DiagnosticCodes.ExtensionInvalidValue)]
    [InlineData(".go", "templates", "service", DiagnosticCodes.ExtensionInvalidValue)]
    [InlineData(".go", "themes/acme-dark.json", "aggregate", DiagnosticCodes.ExtensionPathMissing)]
    [InlineData(".go", "../outside", "aggregate", DiagnosticCodes.ExtensionPathEscapes)]
    public void EmitTargetValuesOutsideTheSchemaAreRejected(string fileExtension, string templates, string layoutKey, string code)
    {
        var target = new EmitTargetContribution
        {
            Target = "go",
            DisplayName = "Go",
            FileExtension = fileExtension,
            Templates = templates,
            Layout = new Dictionary<string, string> { [layoutKey] = "{{ context }}/{{ name }}.go" },
        };

        Validate(Manifest(new() { EmitTargets = [target] })).ShouldContain(d => d.Code == code);
    }

    [Fact]
    public void AWellFormedEmitTargetHasNoDiagnostics() =>
        Validate(Manifest(new()
        {
            EmitTargets = [new() { Target = "go", DisplayName = "Go", FileExtension = ".go", Templates = "templates" }],
        })).ShouldBeEmpty();
}
