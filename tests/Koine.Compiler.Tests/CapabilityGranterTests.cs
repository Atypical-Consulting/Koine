using Koine.Compiler.Diagnostics;
using Koine.Compiler.Extensions;
using Shouldly;
using Xunit;

namespace Koine.Compiler.Tests;

/// <summary>
/// The Stage 1 capability contract (issue #1939): every kind is deny-by-default, grants are scoped
/// per extension, and nothing can express "grant everything".
/// </summary>
public sealed class CapabilityGranterTests
{
    private static readonly ExtensionCapabilityDeclaration ReadModels =
        new() { Kind = "fs:read", Paths = ["models/**/*.koi"], Description = "reads your models" };

    private static ExtensionManifest Manifest(string id, params ExtensionCapabilityDeclaration[] caps) => new()
    {
        Id = id,
        Name = id,
        Version = "1.0.0",
        ApiVersion = "0.1.0",
        Description = "d",
        License = "MIT",
        Capabilities = caps,
    };

    private static readonly ExtensionManifest ManifestA = Manifest("ext-a", ReadModels);
    private static readonly ExtensionManifest ManifestB = Manifest("ext-b", ReadModels);

    private static IReadOnlyDictionary<string, IReadOnlyList<ExtensionCapability>> GrantsFor(string extensionId) =>
        new Dictionary<string, IReadOnlyList<ExtensionCapability>>
        {
            [extensionId] = [new ExtensionCapability.FsRead(["models/**/*.koi"])],
        };

    [Fact]
    public void AManifestDeclaringNothingRunsWithNoSpecialAccess()
    {
        CapabilityDecision decision = CapabilityGranter.Evaluate(Manifest("plain"), []);

        decision.State.ShouldBe(CapabilityState.NoSpecialAccess);
        decision.Ungranted.ShouldBeEmpty();
    }

    [Fact]
    public void DeclaredButUngrantedCapabilitiesNeedApprovalListingExactlyTheUngrantedOnes()
    {
        ExtensionManifest manifest = Manifest(
            "mixed",
            ReadModels,
            new() { Kind = "net:fetch", Hosts = ["schemas.example.com"] },
            new() { Kind = "process:exec", Command = "node", Args = ["server.js"] });

        CapabilityDecision decision = CapabilityGranter.Evaluate(manifest, [new ExtensionCapability.FsRead(["models/**/*.koi"])]);

        decision.State.ShouldBe(CapabilityState.NeedsApproval);
        decision.Ungranted.ShouldBe(
        [
            new ExtensionCapability.NetFetch(["schemas.example.com"]),
            new ExtensionCapability.ProcessExec("node", ["server.js"]),
        ]);
    }

    [Fact]
    public void EveryDeclaredCapabilityGrantedIsGranted()
    {
        CapabilityGranter.Evaluate(ManifestA, [new ExtensionCapability.FsRead(["models/**/*.koi"])])
            .State.ShouldBe(CapabilityState.Granted);
    }

    [Fact]
    public void GrantsAreScopedPerExtensionNotGlobal()
    {
        CapabilityDecision a = CapabilityGranter.Evaluate(ManifestA, GrantsFor("ext-a"));
        CapabilityDecision b = CapabilityGranter.Evaluate(ManifestB, GrantsFor("ext-a"));

        a.State.ShouldBe(CapabilityState.Granted);
        b.State.ShouldBe(CapabilityState.NeedsApproval);
    }

    [Fact]
    public void AGrantWithANarrowerOrDifferentScopeDoesNotCoverTheDeclaration()
    {
        CapabilityGranter.Evaluate(ManifestA, [new ExtensionCapability.FsRead(["models/a.koi"])])
            .State.ShouldBe(CapabilityState.NeedsApproval);
        CapabilityGranter.Evaluate(ManifestA, [new ExtensionCapability.FsWrite(["models/**/*.koi"])])
            .State.ShouldBe(CapabilityState.NeedsApproval);
    }

    [Fact]
    public void CapabilitiesCompareByValueIncludingTheirScopeLists()
    {
        new ExtensionCapability.SettingsWrite(["acme."]).ShouldBe(new ExtensionCapability.SettingsWrite(["acme."]));
        new ExtensionCapability.ProcessExec("node", ["a"]).ShouldNotBe(new ExtensionCapability.ProcessExec("node", ["b"]));
    }

    [Theory]
    [InlineData("fs:read", """["models/**/*.koi"]""")]
    [InlineData("net:fetch", """["schemas.acme.dev", "*.acme.dev"]""")]
    public void ANamedScopeIsAccepted(string kind, string scope)
    {
        string[] values = System.Text.Json.JsonSerializer.Deserialize<string[]>(scope)!;
        ExtensionCapabilityDeclaration declaration = kind == "fs:read"
            ? new() { Kind = kind, Paths = values }
            : new() { Kind = kind, Hosts = values };

        ExtensionCapability.FromDeclaration(declaration, out string? problem).ShouldNotBeNull(problem);
    }

    [Fact]
    public void ADeclarationThatCannotBeTypedIsNeverTreatedAsNoAccess()
    {
        // fs:read with no paths is not a valid capability (KOI5012); it must still fail closed.
        ExtensionManifest manifest = Manifest("broken", new ExtensionCapabilityDeclaration { Kind = "fs:read" });

        CapabilityGranter.Evaluate(manifest, []).State.ShouldBe(CapabilityState.NeedsApproval);
    }

    [Theory]
    [InlineData("""{"kind":"fs:read"}""", "requires 'paths'")]
    [InlineData("""{"kind":"net:fetch","hosts":["*"]}""", "wildcard")]
    [InlineData("""{"kind":"fs:write","paths":["**"]}""", "wildcard")]
    [InlineData("""{"kind":"process:exec","command":"node","paths":["x"]}""", "'paths' does not apply")]
    [InlineData("""{"kind":"settings:write","keyPrefixes":["*"]}""", "wildcard")]
    [InlineData("""{"kind":"fs:read","paths":["/**"]}""", "wildcard")]
    [InlineData("""{"kind":"fs:read","paths":["*.*"]}""", "wildcard")]
    [InlineData("""{"kind":"fs:read","paths":["* *"]}""", "wildcard")]
    [InlineData("""{"kind":"process:exec","command":"  "}""", "requires 'command'")]
    [InlineData("""{"kind":"net:fetch"}""", "requires 'hosts'")]
    [InlineData("""{"kind":"fs:read","paths":["../secrets/**"]}""", "not relative to the workspace")]
    [InlineData("""{"kind":"fs:write","paths":["/etc/**"]}""", "not relative to the workspace")]
    [InlineData("""{"kind":"fs:read","paths":["~/.ssh/**"]}""", "not relative to the workspace")]
    [InlineData("""{"kind":"fs:read","paths":["C:/Users/**"]}""", "not relative to the workspace")]
    [InlineData("""{"kind":"net:fetch","hosts":["*.com"]}""", "wildcard")]
    [InlineData("""{"kind":"net:fetch","hosts":["a*.acme.dev"]}""", "wildcard")]
    public void AnUnscopedOrWildcardCapabilityIsADiagnostic(string capability, string expected)
    {
        string root = Directory.CreateTempSubdirectory("koine-caps-").FullName;
        try
        {
            ExtensionLoaderTests.WriteExtension(root, "caps", "caps", $$"""
                {"id":"caps","name":"N","version":"1.0.0","apiVersion":"0.1.0","description":"d","license":"MIT",
                 "capabilities":[{{capability}}]}
                """);

            Diagnostic diag = ExtensionLoader.Load(Path.Combine(root, "caps")).Diagnostics.ShouldHaveSingleItem();

            diag.Code.ShouldBe(DiagnosticCodes.ExtensionCapabilityInvalidScope);
            diag.Message.ShouldContain(expected);
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }
}
