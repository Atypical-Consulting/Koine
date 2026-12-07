using System.Text.Json;
using Koine.Compiler.Extensions;
using Shouldly;
using Xunit;

namespace Koine.Compiler.Tests;

/// <summary>
/// The <c>koine-extension.json</c> manifest model (issue #1937, Stage 0 of the extension epic #1936):
/// parsing defaults, required fields, and that unknown <c>contributes</c> keys survive parsing so the
/// validator can reject them by name.
/// </summary>
public class ExtensionManifestTests
{
    [Fact]
    public void MinimalManifestDeserializesWithEmptyContributions()
    {
        const string json = """
        {"id":"acme-dark","name":"Acme Dark","version":"1.0.0","apiVersion":"0.1.0",
         "description":"d","license":"MIT"}
        """;

        ExtensionManifest m = ExtensionManifest.Parse(json);

        m.Id.ShouldBe("acme-dark");
        m.Tags.ShouldBeEmpty();
        m.Capabilities.ShouldBeEmpty();
        m.Contributes.Themes.ShouldBeEmpty();
        m.Contributes.Snippets.ShouldBeEmpty();
        m.Contributes.Templates.ShouldBeEmpty();
        m.Contributes.Commands.ShouldBeEmpty();
        m.Contributes.Settings.ShouldBeEmpty();
        m.Contributes.McpServers.ShouldBeEmpty();
        m.Contributes.ExportPresets.ShouldBeEmpty();
        m.Contributes.SeverityProfiles.ShouldBeEmpty();
        m.Contributes.UnrecognizedKeys.ShouldBeEmpty();
    }

    [Fact]
    public void FullManifestParsesEveryContributionKind()
    {
        const string json = """
        {
          "id": "acme-dark", "name": "Acme Dark", "version": "1.2.0", "apiVersion": "0.1.0",
          "description": "d", "license": "MIT", "author": "Acme", "tags": ["theme"],
          "capabilities": [{ "kind": "process:exec", "command": "npx", "args": ["-y", "@acme/mcp"], "description": "runs the Acme MCP server" }],
          "contributes": {
            "themes": [{ "id": "acme-dark", "label": "Acme Dark", "path": "./themes/acme-dark.json" }],
            "snippets": [{ "language": "koine", "path": "./snippets/aggregates.json" }],
            "templates": [{ "path": "./templates/subscriptions" }],
            "commands": [{ "id": "acme-dark.check", "title": "Acme: Check", "group": "action", "runs": "check", "args": { "strict": true } }],
            "settings": [{ "key": "acme-dark.compactMode", "type": "boolean", "default": false, "label": "Compact mode", "group": "appearance" }],
            "mcpServers": [{ "id": "acme-mcp", "label": "Acme MCP", "command": "npx", "args": ["-y", "@acme/mcp"] }],
            "exportPresets": [{ "id": "acme-svg", "label": "Acme SVG", "format": "svg", "options": { "scale": 2 } }],
            "severityProfiles": [{ "id": "acme-strict", "label": "Acme strict", "rules": { "KOI1203": "error" } }]
          }
        }
        """;

        ExtensionManifest m = ExtensionManifest.Parse(json);

        m.Author.ShouldBe("Acme");
        m.Capabilities.ShouldHaveSingleItem().Kind.ShouldBe("process:exec");
        m.Capabilities[0].Args.ShouldBe(["-y", "@acme/mcp"]);
        m.Contributes.Themes.ShouldHaveSingleItem().Path.ShouldBe("./themes/acme-dark.json");
        m.Contributes.Commands.ShouldHaveSingleItem().Runs.ShouldBe("check");
        m.Contributes.Commands[0].Args!.Value.GetProperty("strict").GetBoolean().ShouldBeTrue();
        m.Contributes.Settings.ShouldHaveSingleItem().Default!.Value.ValueKind.ShouldBe(JsonValueKind.False);
        m.Contributes.McpServers.ShouldHaveSingleItem().Args.ShouldBe(["-y", "@acme/mcp"]);
        m.Contributes.ExportPresets.ShouldHaveSingleItem().Format.ShouldBe("svg");
        m.Contributes.SeverityProfiles.ShouldHaveSingleItem().Rules["KOI1203"].ShouldBe("error");
    }

    [Fact]
    public void UnknownContributesKeysAreKeptForTheValidator()
    {
        const string json = """
        {"id":"x","name":"X","version":"1.0.0","apiVersion":"0.1.0","description":"d","license":"MIT",
         "contributes":{"emitters":[{"id":"a"}]}}
        """;

        ExtensionManifest.Parse(json).Contributes.UnrecognizedKeys.ShouldBe(["emitters"]);
    }

    [Theory]
    [InlineData("""{"id":"x","name":"X","version":"1.0.0","apiVersion":"0.1.0","description":"d","license":"MIT","contribute":{}}""")]
    [InlineData("""{"id":"x","name":"X","version":"1.0.0","apiVersion":"0.1.0","description":"d","license":"MIT","contributes":{"themes":[{"id":"t","lable":"T","path":"t.json"}]}}""")]
    public void UnknownPropertiesOutsideContributesAreRejected(string json) =>
        Should.Throw<JsonException>(() => ExtensionManifest.Parse(json));

    [Theory]
    [InlineData("""{"id":"x","name":"X","version":"1.0.0","apiVersion":"0.1.0","description":"d","license":"MIT","contributes":{"themes":[null]}}""")]
    [InlineData("""{"id":"x","name":"X","version":"1.0.0","apiVersion":"0.1.0","description":"d","license":"MIT","capabilities":[null]}""")]
    [InlineData("""{"id":"x","name":"X","version":"1.0.0","apiVersion":"0.1.0","description":"d","license":"MIT","tags":[null]}""")]
    [InlineData("""{"id":"x","name":"X","version":"1.0.0","apiVersion":"0.1.0","description":"d","license":"MIT","contributes":{"analyzers":[null]}}""")]
    public void NullElementsAreRejected(string json) =>
        Should.Throw<JsonException>(() => ExtensionManifest.Parse(json));

    [Fact]
    public void SchemaPropertyIsAccepted() =>
        ExtensionManifest.Parse("""{"$schema":"https://koine.dev/extensions/koine-extension.schema.json","id":"x","name":"X","version":"1.0.0","apiVersion":"0.1.0","description":"d","license":"MIT"}""")
            .Schema.ShouldNotBeNull();

    [Fact]
    public void MissingRequiredFieldThrowsJsonException()
    {
        const string json = """{"id":"x","name":"X","version":"1.0.0","description":"d","license":"MIT"}""";

        Should.Throw<JsonException>(() => ExtensionManifest.Parse(json));
    }
}
