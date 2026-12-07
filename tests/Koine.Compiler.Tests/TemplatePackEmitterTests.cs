using Koine.Compiler.Diagnostics;
using Koine.Compiler.Emit;
using Koine.Compiler.Extensions;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>Template-pack emit targets as ordinary <see cref="IEmitterProvider"/>s (issue #1938).</summary>
public sealed class TemplatePackEmitterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "koine-1938-" + Guid.NewGuid().ToString("N"));

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static string BillingSource => File.ReadAllText(TestSupport.RepoPath("templates/starters/billing/billing.koi"));

    /// <summary>Write a minimal pack under <c>_root/&lt;id&gt;</c> and return its folder.</summary>
    private string WritePack(
        string id = "mini-pack",
        string target = "mini",
        string layout = """{ "aggregate": "{{ context | kebab }}/{{ name | snake }}.mini" }""",
        string aggregateTemplate = "aggregate {{ name }} root {{ root }}\n{{ for f in fields }}\n- {{ f.name | snake }}: {{ f.type_name | type }}\n{{ end }}")
    {
        string folder = Path.Combine(_root, id);
        Directory.CreateDirectory(Path.Combine(folder, "templates"));
        File.WriteAllText(Path.Combine(folder, ExtensionManifest.FileName), $$"""
            {
              "id": "{{id}}", "name": "Mini", "version": "1.0.0", "apiVersion": "0.1.0",
              "description": "A test pack.", "license": "MIT",
              "contributes": {
                "emitTargets": [{
                  "target": "{{target}}", "displayName": "Mini", "fileExtension": ".mini",
                  "templates": "./templates", "layout": {{layout}}, "typeMap": { "Int": "integer" }
                }]
              }
            }
            """);
        File.WriteAllText(Path.Combine(folder, "templates", "aggregate.tmpl"), aggregateTemplate);
        File.WriteAllText(Path.Combine(folder, "templates", "enum.tmpl"), "{{ include \"header\" }}enum {{ name }}: {{ for v in values }}{{ v }}{{ if not loop.last }}, {{ end }}{{ end }}\n");
        File.WriteAllText(Path.Combine(folder, "templates", "_header.tmpl"), "// {{ context }}\n");
        return folder;
    }

    private static IReadOnlyList<TemplatePackEmitterProvider> Providers(string folder, out IReadOnlyList<Diagnostic> diags, params string[] reserved)
    {
        LoadedExtension extension = ExtensionLoader.Load(folder);
        extension.Diagnostics.ShouldBeEmpty();
        return TemplatePackEmitterProvider.FromExtensions([extension], reserved, out diags);
    }

    private static IEmitter Emitter(string folder) =>
        Providers(folder, out _).ShouldHaveSingleItem().Create(EmitterOptions.Empty);

    [Fact]
    public void EmitsOneFilePerTypeAtTheLayoutPathWithRenderedContent()
    {
        TemplatePackEmitterProvider provider = Providers(WritePack(), out var diags).ShouldHaveSingleItem();
        diags.ShouldBeEmpty();
        provider.Target.ShouldBe("mini");
        provider.DisplayName.ShouldBe("Mini");
        provider.FileExtension.ShouldBe(".mini");
        provider.IsEmitTarget.ShouldBeTrue();

        CompileResult result = new KoineCompiler().Compile(BillingSource, provider.Create(EmitterOptions.Empty));

        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics));
        result.Files.Select(f => f.RelativePath).ShouldBe(["billing/sales.mini", "billing/currency.mini", "billing/order_status.mini"]);
        EmittedFile sales = result.Files[0];
        sales.Kind.ShouldBe("aggregate");
        sales.Contents.ShouldBe("aggregate Sales root Order\n- customer: CustomerId\n- lines: OrderLine\n- status: OrderStatus\n");
        result.Files[1].Contents.ShouldBe("// Billing\nenum Currency: EUR, USD, GBP\n");
    }

    [Fact]
    public void CacheDiscriminatorChangesWhenATemplateFileChanges()
    {
        string folder = WritePack();
        string before = Emitter(folder).CacheDiscriminator;
        Emitter(folder).CacheDiscriminator.ShouldBe(before);

        File.AppendAllText(Path.Combine(folder, "templates", "_header.tmpl"), "// edited\n");

        string after = Emitter(folder).CacheDiscriminator;
        after.ShouldNotBe(before);
        after.ShouldStartWith(typeof(TemplatePackEmitter).FullName + ":mini-pack:mini:");
    }

    [Fact]
    public void ATargetCollidingWithABuiltInOrAnotherPackIsRefused()
    {
        Providers(WritePack(target: "csharp"), out var builtIn, "csharp", "typescript").ShouldBeEmpty();
        builtIn.ShouldHaveSingleItem().Code.ShouldBe(DiagnosticCodes.ExtensionEmitTargetCollision);

        LoadedExtension a = ExtensionLoader.Load(WritePack(id: "pack-a", target: "go"));
        LoadedExtension b = ExtensionLoader.Load(WritePack(id: "pack-b", target: "go"));
        TemplatePackEmitterProvider.FromExtensions([a, b], ["csharp"], out var twice).ShouldHaveSingleItem();
        twice.ShouldHaveSingleItem().Message.ShouldContain("pack-b");
    }

    [Theory]
    [InlineData("../../{{ name }}.mini")]
    [InlineData("/tmp/{{ name }}.mini")]
    [InlineData("{{ name }}.mini")]
    [InlineData("a/./{{ name }}.mini")]
    [InlineData("billing/same.mini")]
    public void ALayoutPathOutsideTheOutputDirectoryIsADiagnosticNotAWrite(string pattern)
    {
        string folder = WritePack(layout: $$"""{ "aggregate": "{{pattern}}", "enum": "{{pattern}}" }""");

        CompileResult result = new KoineCompiler().Compile(BillingSource, Emitter(folder));

        result.Files.ShouldBeEmpty();
        result.Diagnostics.ShouldContain(d => d.Code == DiagnosticCodes.TemplatePackOutputPathEscapes);
    }

    [Fact]
    public void ATemplateErrorIsACompileDiagnosticNamingTheTemplateAndLine()
    {
        string folder = WritePack(aggregateTemplate: "ok\n{{ name | shout }}\n");

        CompileResult result = new KoineCompiler().Compile(BillingSource, Emitter(folder));

        result.Success.ShouldBeFalse();
        result.Files.ShouldBeEmpty();
        Diagnostic diag = result.Diagnostics.ShouldHaveSingleItem();
        diag.Code.ShouldBe(DiagnosticCodes.TemplatePackTemplateError);
        diag.Message.ShouldStartWith("aggregate.tmpl:2:");
    }

    [Fact]
    public void ATemplatesFolderEscapingTheExtensionIsRejectedByTheManifestValidator()
    {
        string folder = WritePack();
        string manifest = Path.Combine(folder, ExtensionManifest.FileName);
        File.WriteAllText(manifest, File.ReadAllText(manifest).Replace("./templates", "../../etc", StringComparison.Ordinal));

        LoadedExtension extension = ExtensionLoader.Load(folder);

        extension.Diagnostics.ShouldContain(d => d.Code == DiagnosticCodes.ExtensionPathEscapes);
        TemplatePackEmitterProvider.FromExtensions([extension], [], out _).ShouldBeEmpty();
    }

    [Fact]
    public void AFailedEmitIsNotCachedSoARecompileReportsItAgain()
    {
        IEmitter emitter = Emitter(WritePack(aggregateTemplate: "{{ name | shout }}"));
        var compiler = new KoineCompiler();

        compiler.Compile(BillingSource, emitter).Success.ShouldBeFalse();
        CompileResult again = compiler.Compile(BillingSource, emitter);

        again.Success.ShouldBeFalse();
        again.Diagnostics.ShouldContain(d => d.Code == DiagnosticCodes.TemplatePackTemplateError);
    }

    [Fact]
    public void ABrokenSharedPartialIsReportedOnceNotOncePerType()
    {
        string folder = WritePack();
        File.WriteAllText(Path.Combine(folder, "templates", "_header.tmpl"), "{{ nope }}");

        CompileResult result = new KoineCompiler().Compile(BillingSource, Emitter(folder));

        result.Diagnostics.ShouldHaveSingleItem().Message.ShouldStartWith("_header.tmpl:1:");
    }
}
