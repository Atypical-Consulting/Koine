using System.Text.Json;
using System.Text.Json.Serialization;

namespace Koine.Compiler.Extensions;

/// <summary>
/// A parsed <c>koine-extension.json</c> manifest (issue #1937, Stage 0 of the extension epic #1936,
/// ADR 0020). Pure data: an extension contributes declarative things (themes, snippets, templates,
/// palette commands, settings, MCP servers, export presets, severity profiles); the one executable
/// kind, <c>analyzers</c>, ships sandboxed core wasm behind the <c>koine:host</c> ABI (ADR 0025).
/// The shape is published as <c>extensions/koine-extension.schema.json</c>; the rules that a schema
/// cannot express (id equals folder, path containment, namespacing, …) live in
/// <see cref="ExtensionManifestValidator"/>.
/// </summary>
/// <remarks>
/// A tooling concept, deliberately outside <c>Ast/</c>: the semantic model stays target- and
/// host-agnostic. <see cref="ApiVersion"/> is negotiated by <see cref="KoineExtensionApi"/> and
/// <see cref="Capabilities"/> are granted per extension by <see cref="CapabilityGranter"/> (Stage 1, #1939).
/// Defaults live in the getters (<c>field ?? []</c>), not in initializers: on net10.0 the JSON source
/// generator assigns <see langword="null"/> to an absent init-only property, overwriting an initializer.
/// </remarks>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExtensionManifest
{
    /// <summary>The file name a manifest is read from inside its extension folder.</summary>
    public const string FileName = "koine-extension.json";

    /// <summary>The optional <c>$schema</c> URL, for editor completion; not interpreted.</summary>
    [JsonPropertyName("$schema")] public string? Schema { get; init; }

    /// <summary>Stable id, <c>^[a-z0-9][a-z0-9-]*$</c>; must equal the extension's folder name.</summary>
    [JsonPropertyName("id")] public required string Id { get; init; }

    /// <summary>Human-readable display name.</summary>
    [JsonPropertyName("name")] public required string Name { get; init; }

    /// <summary>The extension's own semver version.</summary>
    [JsonPropertyName("version")] public required string Version { get; init; }

    /// <summary>The semver extension-API version this manifest targets, negotiated by <see cref="KoineExtensionApi"/>.</summary>
    [JsonPropertyName("apiVersion")] public required string ApiVersion { get; init; }

    /// <summary>One paragraph describing what the extension contributes.</summary>
    [JsonPropertyName("description")] public required string Description { get; init; }

    /// <summary>SPDX license identifier.</summary>
    [JsonPropertyName("license")] public required string License { get; init; }

    /// <summary>Optional author or publisher name.</summary>
    [JsonPropertyName("author")] public string? Author { get; init; }

    /// <summary>Optional source repository URL.</summary>
    [JsonPropertyName("repository")] public string? Repository { get; init; }

    /// <summary>Optional icon (an emoji or a path inside the extension folder).</summary>
    [JsonPropertyName("icon")] public string? Icon { get; init; }

    /// <summary>Free-form discovery tags.</summary>
    [JsonPropertyName("tags")] public IReadOnlyList<string> Tags { get => field ?? []; init; }

    /// <summary>What the extension asks to reach: deny-by-default, granted per extension by <see cref="CapabilityGranter"/>.</summary>
    [JsonPropertyName("capabilities")] public IReadOnlyList<ExtensionCapabilityDeclaration> Capabilities { get => field ?? []; init; }

    /// <summary>The declarative contributions, one list per registry.</summary>
    [JsonPropertyName("contributes")] public ExtensionContributions Contributes { get => field ??= new(); init; }

    private static readonly ExtensionJson Json = new(new JsonSerializerOptions
    {
        RespectNullableAnnotations = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    });

    /// <summary>
    /// Parse a manifest. Throws <see cref="JsonException"/> on malformed JSON, a missing required
    /// field, or a <c>null</c> where a value is required — callers that must never crash
    /// (<see cref="ExtensionLoader"/>) turn that into a diagnostic.
    /// </summary>
    public static ExtensionManifest Parse(string json)
    {
        ExtensionManifest manifest = JsonSerializer.Deserialize(json, Json.ExtensionManifest)
            ?? throw new JsonException("The manifest is the JSON literal null.");

        // RespectNullableAnnotations does not reach collection ELEMENTS, so `"themes": [null]` would
        // otherwise parse into a list holding null and crash whatever reads it.
        ExtensionContributions c = manifest.Contributes;
        RejectNulls("tags", manifest.Tags);
        RejectNulls("capabilities", manifest.Capabilities);
        RejectNulls("contributes.themes", c.Themes);
        RejectNulls("contributes.snippets", c.Snippets);
        RejectNulls("contributes.templates", c.Templates);
        RejectNulls("contributes.commands", c.Commands);
        RejectNulls("contributes.settings", c.Settings);
        RejectNulls("contributes.mcpServers", c.McpServers);
        RejectNulls("contributes.exportPresets", c.ExportPresets);
        RejectNulls("contributes.severityProfiles", c.SeverityProfiles);
        RejectNulls("contributes.emitTargets", c.EmitTargets);
        RejectNulls("contributes.analyzers", c.Analyzers);
        foreach (ExtensionCapabilityDeclaration cap in manifest.Capabilities)
        {
            RejectNulls("capabilities[].paths", cap.Paths);
            RejectNulls("capabilities[].hosts", cap.Hosts);
            RejectNulls("capabilities[].args", cap.Args);
            RejectNulls("capabilities[].keyPrefixes", cap.KeyPrefixes);
        }

        foreach (McpServerContribution server in c.McpServers)
        {
            RejectNulls("contributes.mcpServers[].args", server.Args);
        }

        foreach (SettingContribution setting in c.Settings)
        {
            RejectNulls("contributes.settings[].enum", setting.Enum);
        }

        foreach (SeverityProfileContribution profile in c.SeverityProfiles)
        {
            RejectNulls("contributes.severityProfiles[].rules", profile.Rules.Values);
        }

        foreach (EmitTargetContribution target in c.EmitTargets)
        {
            RejectNulls("contributes.emitTargets[].layout", target.Layout.Values);
            RejectNulls("contributes.emitTargets[].typeMap", target.TypeMap.Values);
        }

        return manifest;
    }

    private static void RejectNulls<T>(string where, IEnumerable<T?>? items)
    {
        if (items is not null && items.Any(item => item is null))
        {
            throw new JsonException($"'{where}' holds a null element.");
        }
    }
}

/// <summary>
/// One entry of a manifest's <c>capabilities</c> array: the raw declaration. Stage 0 checks only that
/// <see cref="Kind"/> is one of <see cref="KnownKinds"/>; <see cref="ExtensionCapability.FromDeclaration"/>
/// types it (KOI5012) and <see cref="CapabilityGranter"/> decides whether it is granted (#1939).
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExtensionCapabilityDeclaration
{
    /// <summary>The capability kinds the contract recognizes (the #1939 taxonomy).</summary>
    public static readonly IReadOnlySet<string> KnownKinds =
        new HashSet<string>(StringComparer.Ordinal) { "fs:read", "fs:write", "net:fetch", "process:exec", "settings:write" };

    /// <summary>One of <see cref="KnownKinds"/>.</summary>
    [JsonPropertyName("kind")] public required string Kind { get; init; }

    /// <summary>The author's rationale. Untrusted text: render it as plain text, attributed to the author.</summary>
    [JsonPropertyName("description")] public string? Description { get; init; }

    /// <summary>Path globs, relative to the workspace (<c>fs:read</c>/<c>fs:write</c>).</summary>
    [JsonPropertyName("paths")] public IReadOnlyList<string>? Paths { get; init; }

    /// <summary>Host allowlist (<c>net:fetch</c>).</summary>
    [JsonPropertyName("hosts")] public IReadOnlyList<string>? Hosts { get; init; }

    /// <summary>The command to launch (<c>process:exec</c>).</summary>
    [JsonPropertyName("command")] public string? Command { get; init; }

    /// <summary>The command's arguments (<c>process:exec</c>).</summary>
    [JsonPropertyName("args")] public IReadOnlyList<string>? Args { get; init; }

    /// <summary>Settings key prefixes the extension may write (<c>settings:write</c>).</summary>
    [JsonPropertyName("keyPrefixes")] public IReadOnlyList<string>? KeyPrefixes { get; init; }
}

/// <summary>
/// A manifest's <c>contributes</c> object: one list per Studio registry, every list empty by default.
/// Keys the contract does not define are collected in <see cref="UnrecognizedKeys"/> rather than
/// ignored, so the validator can reject them by name (the executable kinds are reserved, not absent).
/// </summary>
public sealed record ExtensionContributions
{
    /// <summary>Colour themes (must satisfy ADR 0004's Concept-Colors contract).</summary>
    [JsonPropertyName("themes")] public IReadOnlyList<ThemeContribution> Themes { get => field ?? []; init; }

    /// <summary>Editor snippet files, per language.</summary>
    [JsonPropertyName("snippets")] public IReadOnlyList<SnippetContribution> Snippets { get => field ?? []; init; }

    /// <summary>Template folders, each holding an unmodified <c>template.json</c>.</summary>
    [JsonPropertyName("templates")] public IReadOnlyList<TemplateContribution> Templates { get => field ?? []; init; }

    /// <summary>Palette entries that run an existing command with arguments.</summary>
    [JsonPropertyName("commands")] public IReadOnlyList<CommandContribution> Commands { get => field ?? []; init; }

    /// <summary>Settings, namespaced by the extension id.</summary>
    [JsonPropertyName("settings")] public IReadOnlyList<SettingContribution> Settings { get => field ?? []; init; }

    /// <summary>MCP servers (command + args).</summary>
    [JsonPropertyName("mcpServers")] public IReadOnlyList<McpServerContribution> McpServers { get => field ?? []; init; }

    /// <summary>Named option bundles over the existing diagram export formats.</summary>
    [JsonPropertyName("exportPresets")] public IReadOnlyList<ExportPresetContribution> ExportPresets { get => field ?? []; init; }

    /// <summary>Diagnostic severity profiles (<c>KOIxxxx</c> → severity).</summary>
    [JsonPropertyName("severityProfiles")] public IReadOnlyList<SeverityProfileContribution> SeverityProfiles { get => field ?? []; init; }

    /// <summary>Template-pack emit targets: a new output language as templates, no code (issue #1938).</summary>
    [JsonPropertyName("emitTargets")] public IReadOnlyList<EmitTargetContribution> EmitTargets { get => field ?? []; init; }

    [JsonExtensionData]
    [JsonInclude]
    internal Dictionary<string, JsonElement>? Unrecognized { get; set; }

    /// <summary>The <c>contributes</c> keys the contract does not define, in document order.</summary>
    [JsonIgnore]
    public IReadOnlyList<string> UnrecognizedKeys => Unrecognized is null ? [] : [.. Unrecognized.Keys];

    /// <summary>
    /// Executable analyzers: core wasm modules run behind the <c>koine:host</c> import ABI (ADR 0025,
    /// #2047). A Studio-only diagnostic source; the CLI does not run them.
    /// </summary>
    [JsonPropertyName("analyzers")] public IReadOnlyList<AnalyzerContribution> Analyzers { get => field ?? []; init; }
}

/// <summary>
/// An executable analyzer (ADR 0025): <see cref="Path"/> names a core wasm module inside the extension
/// folder, and <see cref="Abi"/> the <c>koine:host</c> ABI version it was built against.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record AnalyzerContribution
{
    /// <summary>The <c>koine:host</c> ABI version this Koine implements (Studio's <c>ABI_VERSION</c>).</summary>
    public const int SupportedAbi = 1;

    /// <summary>Analyzer id, unique within the manifest.</summary>
    [JsonPropertyName("id")] public required string Id { get; init; }

    /// <summary>Relative path to the analyzer's <c>.wasm</c> module.</summary>
    [JsonPropertyName("path")] public required string Path { get; init; }

    /// <summary>The <c>koine:host</c> ABI version the module targets; must be <see cref="SupportedAbi"/>.</summary>
    [JsonPropertyName("abi")] public required int Abi { get; init; }
}

/// <summary>A colour theme: <see cref="Path"/> names a token file inside the extension folder.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ThemeContribution
{
    /// <summary>Theme id, unique within the manifest.</summary>
    [JsonPropertyName("id")] public required string Id { get; init; }

    /// <summary>Display label.</summary>
    [JsonPropertyName("label")] public required string Label { get; init; }

    /// <summary>Relative path to the theme's token file.</summary>
    [JsonPropertyName("path")] public required string Path { get; init; }
}

/// <summary>An editor snippet file for one language.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SnippetContribution
{
    /// <summary>The editor language the snippets apply to (e.g. <c>koine</c>).</summary>
    [JsonPropertyName("language")] public required string Language { get; init; }

    /// <summary>Relative path to the snippet file.</summary>
    [JsonPropertyName("path")] public required string Path { get; init; }
}

/// <summary>A project template: <see cref="Path"/> names a folder holding an unmodified <c>template.json</c>.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record TemplateContribution
{
    /// <summary>Relative path to the template folder.</summary>
    [JsonPropertyName("path")] public required string Path { get; init; }
}

/// <summary>
/// A palette entry. It carries no code: <see cref="Runs"/> names an <b>existing</b> command id and
/// <see cref="Args"/> is a JSON object handed to it — the boundary that keeps this tier declarative.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CommandContribution
{
    /// <summary>Entry id, unique within the manifest.</summary>
    [JsonPropertyName("id")] public required string Id { get; init; }

    /// <summary>Palette title.</summary>
    [JsonPropertyName("title")] public required string Title { get; init; }

    /// <summary>Optional palette group.</summary>
    [JsonPropertyName("group")] public string? Group { get; init; }

    /// <summary>The existing command id this entry runs.</summary>
    [JsonPropertyName("runs")] public required string Runs { get; init; }

    /// <summary>Optional arguments object.</summary>
    [JsonPropertyName("args")] public JsonElement? Args { get; init; }
}

/// <summary>A setting; <see cref="Key"/> must be prefixed with the extension id.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SettingContribution
{
    /// <summary>The setting key, <c>&lt;extension-id&gt;.&lt;name&gt;</c>.</summary>
    [JsonPropertyName("key")] public required string Key { get; init; }

    /// <summary>The value type: <c>boolean</c>, <c>number</c>, <c>string</c> or <c>enum</c>.</summary>
    [JsonPropertyName("type")] public required string Type { get; init; }

    /// <summary>The default value.</summary>
    [JsonPropertyName("default")] public JsonElement? Default { get; init; }

    /// <summary>Settings UI label.</summary>
    [JsonPropertyName("label")] public required string Label { get; init; }

    /// <summary>Optional settings group to show it under.</summary>
    [JsonPropertyName("group")] public string? Group { get; init; }

    /// <summary>Optional longer description.</summary>
    [JsonPropertyName("description")] public string? Description { get; init; }

    /// <summary>The allowed values when <see cref="Type"/> is <c>enum</c>.</summary>
    [JsonPropertyName("enum")] public IReadOnlyList<string>? Enum { get; init; }
}

/// <summary>An MCP server, launched as <see cref="Command"/> with <see cref="Args"/>.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record McpServerContribution
{
    /// <summary>Server id, unique within the manifest.</summary>
    [JsonPropertyName("id")] public required string Id { get; init; }

    /// <summary>Display label.</summary>
    [JsonPropertyName("label")] public required string Label { get; init; }

    /// <summary>The executable to launch.</summary>
    [JsonPropertyName("command")] public required string Command { get; init; }

    /// <summary>Its arguments.</summary>
    [JsonPropertyName("args")] public IReadOnlyList<string> Args { get => field ?? []; init; }
}

/// <summary>A named option bundle over an existing diagram export format.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ExportPresetContribution
{
    /// <summary>Preset id, unique within the manifest.</summary>
    [JsonPropertyName("id")] public required string Id { get; init; }

    /// <summary>Display label.</summary>
    [JsonPropertyName("label")] public required string Label { get; init; }

    /// <summary>The existing format: <c>svg</c>, <c>png</c> or <c>plantuml</c>.</summary>
    [JsonPropertyName("format")] public required string Format { get; init; }

    /// <summary>Optional format options object.</summary>
    [JsonPropertyName("options")] public JsonElement? Options { get; init; }
}

/// <summary>A diagnostic severity profile, applied like <c>koine.config</c>'s <c>[diagnostics]</c> section.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SeverityProfileContribution
{
    /// <summary>Profile id, unique within the manifest.</summary>
    [JsonPropertyName("id")] public required string Id { get; init; }

    /// <summary>Display label.</summary>
    [JsonPropertyName("label")] public required string Label { get; init; }

    /// <summary><c>KOIxxxx</c> → <c>none</c>|<c>hidden</c>|<c>info</c>|<c>warning</c>|<c>error</c>.</summary>
    [JsonPropertyName("rules")] public IReadOnlyDictionary<string, string> Rules { get => field ?? new Dictionary<string, string>(); init; }
}

/// <summary>
/// A template-pack emit target (issue #1938, ADR 0032): an output language contributed as a folder of
/// templates rendered over the target-agnostic view model, with no compiled code. The host registers it
/// as an ordinary emitter provider, so <c>koine build --target</c> sees it like a built-in.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record EmitTargetContribution
{
    /// <summary>The target id (<c>--target</c>), kebab-case; it may not collide with a built-in or another pack.</summary>
    [JsonPropertyName("target")] public required string Target { get; init; }

    /// <summary>The human-facing name, e.g. <c>Go</c>.</summary>
    [JsonPropertyName("displayName")] public required string DisplayName { get; init; }

    /// <summary>The file extension the target emits, with its dot, e.g. <c>.go</c>.</summary>
    [JsonPropertyName("fileExtension")] public required string FileExtension { get; init; }

    /// <summary>The template folder, inside the extension folder.</summary>
    [JsonPropertyName("templates")] public required string Templates { get; init; }

    /// <summary>
    /// Output path patterns keyed by template stereotype (<c>aggregate</c>, <c>entity</c>,
    /// <c>value-object</c>, <c>event</c>, <c>enum</c>), rendered with the same engine as the templates.
    /// A stereotype with no entry uses <c>{{ context | snake }}/{{ name | snake }}</c> plus the file extension.
    /// </summary>
    [JsonPropertyName("layout")] public IReadOnlyDictionary<string, string> Layout { get => field ?? new Dictionary<string, string>(); init; }

    /// <summary>Koine type name to target type spelling, applied by the <c>type</c> template filter.</summary>
    [JsonPropertyName("typeMap")] public IReadOnlyDictionary<string, string> TypeMap { get => field ?? new Dictionary<string, string>(); init; }
}

/// <summary>Source-generated JSON for the extension types: reflection-free, so it survives trimming and Native AOT.</summary>
[JsonSerializable(typeof(ExtensionManifest))]
[JsonSerializable(typeof(ExtensionCapabilityDeclaration))]
[JsonSerializable(typeof(Dictionary<string, ExtensionInstaller.Entry>))]
internal sealed partial class ExtensionJson : JsonSerializerContext;
