using System.Runtime.CompilerServices;
using Koine.Compiler.Emit;
using Koine.Compiler.Extensions;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// The worked Go template pack under <c>extensions/examples/go-emitter</c> (issue #1938), snapshot-tested
/// like any built-in emitter: the snapshot diff is the review of the code the pack generates.
/// </summary>
public class TemplatePackSnapshotTests
{
    private static TemplatePackEmitterProvider GoProvider()
    {
        LoadedExtension extension = ExtensionLoader.Load(TestSupport.RepoPath("extensions/examples/go-emitter"));
        extension.Diagnostics.ShouldBeEmpty();
        var providers = TemplatePackEmitterProvider.FromExtensions(
            [extension], BuiltInEmitterProviders.All.Select(p => p.Target), out var diags);
        diags.ShouldBeEmpty();
        return providers.ShouldHaveSingleItem();
    }

    private static Task VerifyGo(string source, [CallerMemberName] string method = "")
    {
        CompileResult result = new KoineCompiler().Compile(source, GoProvider().Create(EmitterOptions.Empty));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots", method: method);
    }

    [Fact]
    public Task BillingStarterThroughTheGoPack() =>
        VerifyGo(File.ReadAllText(TestSupport.RepoPath("templates/starters/billing/billing.koi")));

    [Fact]
    public Task EventsAndDocCommentsThroughTheGoPack() =>
        VerifyGo("""
            context Shipping {
              /// A parcel's postal destination.
              value Address {
                street: String
                city:   String
                note:   String?
              }

              /// Raised when a parcel leaves the warehouse.
              event ParcelDispatched {
                parcelId:   String
                destination: Address
                weights:    List<Decimal>
                fragile:    Bool
                express:    Bool
                priority:   Bool = fragile || express
              }
            }
            """);

    [Fact]
    public void TheGoPackTargetIsListedByTheEmitterRegistryLikeABuiltIn()
    {
        var registry = new EmitterRegistry(BuiltInEmitterProviders.All, [GoProvider()]);

        registry.SupportedTargetInfos.ShouldContain(info => info.Id == "go" && info.DisplayName == "Go" && info.FileExtension == ".go");
        registry.IsSupported("go").ShouldBeTrue();
        registry.TryCreate("go", EmitterOptions.Empty, out IEmitter emitter).ShouldBeTrue();
        emitter.ShouldBeOfType<TemplatePackEmitter>();
    }
}
