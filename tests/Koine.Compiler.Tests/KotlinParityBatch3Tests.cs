using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// Snapshot coverage for the Kotlin parity batch 3 constructs (epic #2099): the layer-first layout with its
/// architecture test (#2216) and reference-only emit with source maps (#2217). Runtime facts live in
/// <see cref="Conformance.KotlinConformanceTests"/>.
/// </summary>
public class KotlinParityBatch3Tests
{
    internal static IEmitter Emitter(EmitterOptions options) =>
        new KotlinEmitterProvider().Create(options);

    internal static readonly EmitterOptions LayerFirst =
        EmitterOptions.Empty with { Layout = "layerFirst", EmitArchTest = true };

    internal static readonly EmitterOptions RefOnlyMaps =
        EmitterOptions.Empty with { ReferenceOnly = true, EmitSourceMaps = true };

    [Fact]
    public Task Kotlin_layer_first_layout_homes_domain_types_under_a_domain_package_with_an_arch_test()
    {
        var result = new KoineCompiler().Compile(KotlinParityBatch2Tests.SpecFixture, Emitter(LayerFirst));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        result.Files.ShouldContain(f => f.RelativePath == "koine/generated/domain/shop/Order.kt");
        result.Files.ShouldNotContain(f => f.RelativePath == "koine/generated/shop/Order.kt");
        result.Files.ShouldContain(f => f.RelativePath == "tests/LayerBoundaryTest.kt");
        result.Files.ShouldContain(f => f.RelativePath == "koine/runtime/Runtime.kt");

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    [Fact]
    public void Kotlin_default_layout_is_unchanged_and_emits_no_arch_test()
    {
        var plain = new KoineCompiler().Compile(KotlinParityBatch2Tests.SpecFixture, new KotlinEmitter());
        var viaProvider = new KoineCompiler().Compile(KotlinParityBatch2Tests.SpecFixture, Emitter(EmitterOptions.Empty));
        TestSupport.Render(viaProvider.Files).ShouldBe(TestSupport.Render(plain.Files));
        plain.Files.ShouldNotContain(f => f.RelativePath.StartsWith("tests/", StringComparison.Ordinal));
        plain.Files.ShouldContain(f => f.RelativePath == "koine/generated/shop/Order.kt");
    }

    [Fact]
    public void Kotlin_arch_test_requires_the_layer_first_layout()
    {
        var result = new KoineCompiler().Compile(
            KotlinParityBatch2Tests.SpecFixture, Emitter(EmitterOptions.Empty with { EmitArchTest = true }));
        result.Files.ShouldNotContain(f => f.RelativePath == "tests/LayerBoundaryTest.kt");
    }

    [Fact]
    public Task Kotlin_reference_only_stubs_bodies_and_source_maps_point_back_to_the_koi()
    {
        var result = new KoineCompiler().Compile(KotlinParityBatch2Tests.SpecFixture, Emitter(RefOnlyMaps));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var specs = result.Files.Single(f => f.RelativePath.EndsWith("ShopSpecifications.kt", StringComparison.Ordinal)).Contents;
        specs.ShouldContain("fun Order.isLarge(): Boolean = TODO(\"reference-only\")");
        specs.ShouldNotContain("lineCount > 10");

        var order = result.Files.Single(f => f.RelativePath.EndsWith("shop/Order.kt", StringComparison.Ordinal));
        order.Contents.ShouldNotContain("require(");
        order.Contents.ShouldContain("// sourceMappingURL=Order.kt.map");
        order.SourceMap.ShouldNotBeNull().ShouldNotBeEmpty();
        result.Files.ShouldContain(f => f.RelativePath == "koine/generated/shop/Order.kt.map");

        // The runtime support keeps its real bodies.
        result.Files.Single(f => f.RelativePath == "koine/runtime/Runtime.kt").Contents.ShouldNotContain("reference-only");

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    [Fact]
    public void Kotlin_source_map_of_an_entity_lands_on_the_entity_file_not_its_generated_id()
    {
        const string src = """
            context Sales {
              entity Customer identified by CustomerId { name: String }
            }
            """;
        var result = new KoineCompiler().Compile(src, Emitter(EmitterOptions.Empty with { EmitSourceMaps = true }));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        result.Files.Single(f => f.RelativePath == "koine/generated/sales/Customer.kt").SourceMap.ShouldNotBeNull();
        result.Files.Single(f => f.RelativePath == "koine/generated/sales/CustomerId.kt").SourceMap.ShouldBeNull();
        result.Files.ShouldContain(f => f.RelativePath == "koine/generated/sales/Customer.kt.map");
    }

    [Fact]
    public void Kotlin_reference_only_and_source_maps_are_off_by_default()
    {
        var result = new KoineCompiler().Compile(KotlinParityBatch2Tests.SpecFixture, new KotlinEmitter());
        result.Files.ShouldNotContain(f => f.RelativePath.EndsWith(".map", StringComparison.Ordinal));
        result.Files.ShouldAllBe(f => !f.Contents.Contains("reference-only", StringComparison.Ordinal));
    }

    [Fact]
    public void Kotlin_stub_bodies_cover_block_expression_and_getter_forms()
    {
        const string src = """
            package p

            interface Seam {
                fun bodiless(a: Int): String
            }

            fun interface Handler {
                fun handle(a: Int): String
            }

            class C(val a: Int) {
                init {
                    require(a > 0) { "bad {" }
                }
                val twice: Int get() = a * 2
                fun block(x: Int = 1): Int {
                    if (x > 0) { return x }
                    return 0
                }
                override fun equals(other: Any?): Boolean =
                    this === other ||
                        (other is C && a == other.a)
                fun one(): Int = a + 1
            }
            """;
        var stubbed = KotlinEmitter.StubBodies(src);
        stubbed.ShouldContain("fun bodiless(a: Int): String\n");
        stubbed.ShouldContain("fun handle(a: Int): String\n");
        stubbed.ShouldContain("val twice: Int get() = TODO(\"reference-only\")");
        stubbed.ShouldContain("fun block(x: Int = 1): Int {\n        TODO(\"reference-only\")\n    }");
        stubbed.ShouldContain("fun equals(other: Any?): Boolean = TODO(\"reference-only\")\n    fun one(): Int = TODO(\"reference-only\")");
        stubbed.ShouldNotContain("require(");
        stubbed.ShouldNotContain("return");
    }
}
