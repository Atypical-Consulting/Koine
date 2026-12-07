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

    internal const string RegexFixture = """
        context Shop {
          value Sku {
            code: String
            invariant code matches /^[A-Z]{3}$/ "bad sku"
          }
          value Evil {
            raw: String
            invariant raw matches /^(.*)(.*)(.*)(.*)(.*)(.*)x$/ "bad evil"
          }
        }
        """;

    [Fact]
    public void Kotlin_regex_runtime_is_emitted_only_for_models_with_a_matches_guard_and_carries_the_budget()
    {
        var withRegex = new KoineCompiler().Compile(RegexFixture, new KotlinEmitter());
        withRegex.Files.Single(f => f.RelativePath == "koine/runtime/KoineRegex.kt").Contents
            .ShouldContain("const val DEFAULT_TIMEOUT_MS: Long = 1000L");

        var configured = new KoineCompiler().Compile(
            RegexFixture, new KotlinEmitterProvider().Create(new Koine.Compiler.Emit.EmitterOptions(new Dictionary<string, string>(), RegexMatchTimeoutMs: 250)));
        configured.Files.Single(f => f.RelativePath == "koine/runtime/KoineRegex.kt").Contents
            .ShouldContain("DEFAULT_TIMEOUT_MS: Long = 250L");

        var without = new KoineCompiler().Compile("context Shop { value Money { amount: Decimal } }", new KotlinEmitter());
        without.Files.ShouldNotContain(f => f.RelativePath.Contains("KoineRegex"));
    }


    private const string ModuleModel = """
        context Kitchen {
          enum Heat { Low, High }
          value Ticket { heat: Heat }
          module Line {
            enum Station { Grill, Fry }
            value Order { station: Station  note: String }
            entity Cook identified by CookId {
              station: Station = Grill
              command move(to: Station) { station -> to }
            }
          }
          entity Chef identified by ChefId { favourite: Order  heat: Heat = High }
        }
        context Service {
          import Kitchen.{ Order }
          value Slip { order: Order }
        }
        """;

    internal static string ModuleSource => ModuleModel;

    [Fact]
    public Task Kotlin_module_types_emit_into_sub_packages()
    {
        var result = new KoineCompiler().Compile(ModuleModel, new KotlinEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var order = result.Files.Single(f => f.RelativePath == "koine/generated/kitchen/line/Order.kt").Contents;
        order.ShouldContain("package koine.generated.kitchen.line");
        order.ShouldContain("import koine.generated.kitchen.*");
        result.Files.ShouldContain(f => f.RelativePath == "koine/generated/kitchen/line/Cook.kt");
        result.Files.ShouldContain(f => f.RelativePath == "koine/generated/kitchen/Ticket.kt");

        // A foreign context qualifies the module type with its sub-package.
        result.Files.Single(f => f.RelativePath == "koine/generated/service/Slip.kt").Contents
            .ShouldContain("val order: koine.generated.kitchen.line.Order");

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    internal const string KernelFixture = """
        context Menu {
          enum Currency { EUR, USD }
          value Price { amount: Decimal  currency: Currency }
        }
        context Ordering {
          enum Currency { EUR, USD }
          entity Order identified by OrderId {
            currency: Currency = EUR
            command settle(c: Currency) { currency -> c }
          }
        }
        contextmap { Menu <-> Ordering : shared-kernel { Currency } }
        """;

    [Fact]
    public Task Kotlin_shared_kernel_types_emit_into_a_kernel_package()
    {
        var result = new KoineCompiler().Compile(KernelFixture, new KotlinEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        result.Files.Single(f => f.RelativePath == "koine/generated/menu__ordering/kernel/Currency.kt").Contents
            .ShouldContain("package koine.generated.menu__ordering.kernel");
        // Emitted once, by the owning context only.
        result.Files.Count(f => f.RelativePath.EndsWith("/Currency.kt", StringComparison.Ordinal)).ShouldBe(1);
        result.Files.Single(f => f.RelativePath == "koine/generated/ordering/Order.kt").Contents
            .ShouldContain("var currency: koine.generated.menu__ordering.kernel.Currency");

        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }
}
