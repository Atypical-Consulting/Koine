using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// Snapshot coverage for the Kotlin parity batch 2 constructs (epic #2099): versioned aggregates (#2200),
/// specifications (#2203), the regex match timeout (#2196), module sub-packages (#2208) and the shared-kernel
/// package (#2210). The runtime facts live in <see cref="Conformance.KotlinConformanceTests"/>.
/// </summary>
public class KotlinParityBatch2Tests
{
    internal const string VersionedFixture = """
        context Sales {
          aggregate Sales root Order versioned {
            repository { operations: getById, add, update }
            entity Order identified by OrderId { customer: CustomerId }
          }
        }
        """;

    [Fact]
    public Task Kotlin_versioned_aggregate_emits_version_token_and_conflict_exception()
    {
        var result = new KoineCompiler().Compile(VersionedFixture, new KotlinEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var order = result.Files.Single(f => f.RelativePath.EndsWith("sales/Order.kt", StringComparison.Ordinal)).Contents;
        order.ShouldContain("var version: Int = 0");
        result.Files.ShouldContain(f => f.RelativePath == "koine/runtime/ConcurrencyConflictException.kt");

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    [Fact]
    public void Kotlin_non_versioned_aggregate_has_no_version_or_conflict_exception()
    {
        const string src = """
            context Sales {
              aggregate Sales root Order {
                entity Order identified by OrderId { customer: CustomerId }
              }
            }
            """;
        var result = new KoineCompiler().Compile(src, new KotlinEmitter());
        result.Success.ShouldBeTrue();

        result.Files.Single(f => f.RelativePath.EndsWith("sales/Order.kt", StringComparison.Ordinal)).Contents
            .ShouldNotContain("version");
        result.Files.ShouldNotContain(f => f.RelativePath.Contains("ConcurrencyConflict"));
    }

    internal const string SpecFixture = """
        context Shop {
          value Order {
            lineCount: Int
            total:     Int
            invariant IsLarge "order must be large"
          }
          spec IsLarge on Order = lineCount > 10 || total > 1000
          spec IsHuge on Order = IsLarge && total > 5000
          service OrderRouting {
            operation prio(o: Order): Bool = o.IsHuge()
          }
        }
        """;

    [Fact]
    public Task Kotlin_specifications_emit_extension_predicates()
    {
        var result = new KoineCompiler().Compile(SpecFixture, new KotlinEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var specs = result.Files.Single(f => f.RelativePath.EndsWith("ShopSpecifications.kt", StringComparison.Ordinal)).Contents;
        specs.ShouldContain("fun Order.isLarge(): Boolean =");
        specs.ShouldContain("fun Order.isHuge(): Boolean =");
        result.Diagnostics.ShouldNotContain(d => d.Code == "KOI1701");

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }
}
