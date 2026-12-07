using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Koine.Compiler.Extensions;
using Shouldly;
using Xunit;

namespace Koine.Compiler.Tests;

/// <summary>
/// CI guard for the repository <c>extensions/</c> directory (issue #1937), modelled on
/// <see cref="TemplatesValidationTests"/>: every example extension under <c>extensions/examples/</c>
/// validates with zero diagnostics and obeys <c>extensions/koine-extension.schema.json</c>'s
/// required/known-property shape, and the schema, the C# manifest model and Studio's command
/// registry cannot drift apart.
/// </summary>
public class ExtensionsValidationTests
{
    private static string RepoRoot()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Koine.slnx")))
            {
                return dir.FullName;
            }
        }

        throw new DirectoryNotFoundException(
            $"could not locate the repo root (a directory containing Koine.slnx) walking up from {AppContext.BaseDirectory}");
    }

    private static string ExamplesRoot() => Path.Combine(RepoRoot(), "extensions", "examples");

    private static JsonElement Schema()
    {
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(RepoRoot(), "extensions", "koine-extension.schema.json")));
        return doc.RootElement.Clone();
    }

    public static TheoryData<string> ExampleFolders()
    {
        var data = new TheoryData<string>();
        foreach (string dir in Directory.EnumerateDirectories(ExamplesRoot()).Order(StringComparer.Ordinal))
        {
            data.Add(dir);
        }

        return data;
    }

    [Fact]
    public void Examples_directory_contains_at_least_one_extension() =>
        Directory.EnumerateDirectories(ExamplesRoot()).ShouldNotBeEmpty();

    [Theory]
    [MemberData(nameof(ExampleFolders))]
    public void Example_extension_loads_with_zero_diagnostics(string folder)
    {
        LoadedExtension ext = ExtensionLoader.Load(folder);

        ext.Diagnostics.ShouldBeEmpty(string.Join("\n", ext.Diagnostics.Select(d => $"{d.Code}: {d.Message}")));
    }

    [Theory]
    [MemberData(nameof(ExampleFolders))]
    public void Example_manifest_matches_the_schema_shape(string folder)
    {
        JsonElement schema = Schema();
        using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, ExtensionManifest.FileName)));
        string name = Path.GetFileName(folder);

        AssertShape(doc.RootElement, schema, $"{name}");

        if (doc.RootElement.TryGetProperty("contributes", out JsonElement contributes))
        {
            JsonElement kinds = schema.GetProperty("properties").GetProperty("contributes").GetProperty("properties");
            foreach (JsonProperty kind in contributes.EnumerateObject())
            {
                kinds.TryGetProperty(kind.Name, out JsonElement kindSchema)
                    .ShouldBeTrue($"{name}: contributes.{kind.Name} is not in the schema");
                foreach (JsonElement item in kind.Value.EnumerateArray())
                {
                    AssertShape(item, kindSchema.GetProperty("items"), $"{name}: contributes.{kind.Name}[]");
                }
            }
        }
    }

    // Mirrors the schema's `required` + `additionalProperties: false` (the repo carries no JSON Schema
    // validator; TemplatesValidationTests checks template.json the same way).
    private static void AssertShape(JsonElement obj, JsonElement schema, string where)
    {
        JsonElement properties = schema.GetProperty("properties");
        foreach (JsonElement required in schema.GetProperty("required").EnumerateArray())
        {
            obj.TryGetProperty(required.GetString()!, out _).ShouldBeTrue($"{where} lacks required '{required}'");
        }

        foreach (JsonProperty property in obj.EnumerateObject())
        {
            properties.TryGetProperty(property.Name, out _)
                .ShouldBeTrue($"{where} has '{property.Name}', which the schema forbids (additionalProperties: false)");
        }
    }

    [Theory]
    [MemberData(nameof(ExampleFolders))]
    public void Every_path_an_example_references_exists(string folder)
    {
        ExtensionContributions c = ExtensionLoader.Load(folder).Manifest!.Contributes;
        foreach (string file in c.Themes.Select(t => t.Path).Concat(c.Snippets.Select(s => s.Path)))
        {
            File.Exists(Path.Combine(folder, file)).ShouldBeTrue($"{file} is missing");
        }

        foreach (TemplateContribution template in c.Templates)
        {
            string dir = Path.Combine(folder, template.Path);
            string manifest = Path.Combine(dir, "template.json");
            File.Exists(manifest).ShouldBeTrue($"{template.Path} has no template.json");
            using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
            File.Exists(Path.Combine(dir, doc.RootElement.GetProperty("entryFile").GetString()!))
                .ShouldBeTrue($"{template.Path}'s entryFile is missing");
        }
    }

    [Fact]
    public void Schema_contribution_kinds_equal_the_manifest_model() =>
        JsonNames(typeof(ExtensionContributions)).ShouldBe(
            Schema().GetProperty("properties").GetProperty("contributes").GetProperty("properties")
                .EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal),
            ignoreOrder: false);

    [Fact]
    public void Schema_top_level_properties_equal_the_manifest_model() =>
        JsonNames(typeof(ExtensionManifest)).ShouldBe(
            Schema().GetProperty("properties").EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal));

    private static IEnumerable<string> JsonNames(Type type) =>
        type.GetProperties()
            .Select(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name)
            .OfType<string>()
            .Order(StringComparer.Ordinal);

    [Fact]
    public void Reserved_contribution_kinds_are_not_declarative_kinds() =>
        ExtensionManifestValidator.ReservedContributionKeys.Intersect(JsonNames(typeof(ExtensionContributions))).ShouldBeEmpty();

    [Fact]
    public void Every_built_in_command_id_is_registered_by_Studio()
    {
        string wiring = File.ReadAllText(Path.Combine(RepoRoot(), "tooling", "koine-studio", "src", "shell", "commandWiring.ts"));
        HashSet<string> registered = [.. Regex.Matches(wiring, @"\bid: '([^']+)'").Select(m => m.Groups[1].Value)];

        ExtensionManifestValidator.BuiltInCommandIds.Except(registered).ShouldBeEmpty();
    }

    /// <summary>
    /// The schema's per-kind capability shapes (#1939) and <see cref="ExtensionCapability.FromDeclaration"/>
    /// agree: a declaration carrying exactly a branch's scope fields types, and adding a field from any
    /// other branch is refused (KOI5012). Resolves each branch's <c>$ref</c> to <c>$defs</c>.
    /// </summary>
    [Fact]
    public void TheSchemaCapabilityShapesMatchTheCompilerScopeRules()
    {
        JsonElement schema = Schema();
        JsonElement defs = schema.GetProperty("$defs");
        string[] scopeFields = ["paths", "hosts", "command", "args", "keyPrefixes"];
        var fieldsByKind = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (JsonElement branch in schema.GetProperty("properties").GetProperty("capabilities").GetProperty("items").GetProperty("oneOf").EnumerateArray())
        {
            JsonElement shape = branch.TryGetProperty("$ref", out JsonElement r)
                ? defs.GetProperty(r.GetString()!.Split('/')[^1])
                : branch;
            shape.GetProperty("additionalProperties").GetBoolean().ShouldBeFalse();
            string kind = branch.GetProperty("properties").GetProperty("kind").GetProperty("const").GetString()!;
            fieldsByKind[kind] = [.. shape.GetProperty("properties").EnumerateObject().Select(p => p.Name).Intersect(scopeFields)];
        }

        fieldsByKind.Keys.ShouldBe(ExtensionCapabilityDeclaration.KnownKinds, ignoreOrder: true);
        foreach ((string kind, HashSet<string> fields) in fieldsByKind)
        {
            ExtensionCapability.FromDeclaration(Declaration(kind, fields), out string? problem).ShouldNotBeNull($"{kind}: {problem}");
            foreach (string stray in scopeFields.Except(fields))
            {
                ExtensionCapability.FromDeclaration(Declaration(kind, [.. fields, stray]), out _).ShouldBeNull($"{kind} accepted '{stray}'");
            }
        }

        static ExtensionCapabilityDeclaration Declaration(string kind, HashSet<string> fields) => new()
        {
            Kind = kind,
            Paths = fields.Contains("paths") ? ["models/x.koi"] : null,
            Hosts = fields.Contains("hosts") ? ["schemas.acme.dev"] : null,
            Command = fields.Contains("command") ? "node" : null,
            Args = fields.Contains("args") ? ["server.js"] : null,
            KeyPrefixes = fields.Contains("keyPrefixes") ? ["acme."] : null,
        };
    }
}
