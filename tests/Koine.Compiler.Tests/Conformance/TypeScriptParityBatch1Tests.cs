using Koine.Compiler.Diagnostics;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// TypeScript emitter parity batch 1 (epic #2099): snapshot + real-toolchain (tsc --strict / node)
/// coverage for the effort-S gaps closed together.
/// </summary>
public class TypeScriptParityBatch1Tests
{
    private const string NoToolchainNotice =
        "No TypeScript toolchain (tsc) available locally; check not run. " +
        "Install TypeScript (or set KOINE_TSC) — CI runs this for real.";

    private static CompileResult Compile(string source)
    {
        var result = new KoineCompiler().Compile(source, new TypeScriptEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result;
    }

    private static string Find(CompileResult result, string fileName) =>
        result.Files.Single(f => f.RelativePath.EndsWith(fileName, StringComparison.Ordinal)).Contents;

    private static void TypeChecks(CompileResult result)
    {
        var check = TestSupport.TypeCheckTypeScript(result.Files);
        TestSupport.RequireOrSkip(check.ToolchainAvailable, NoToolchainNotice);
        check.Ok.ShouldBeTrue(string.Join("\n", check.Errors));
    }

    // ---- #2101 AggregateRoot marker -------------------------------------------------------------

    private const string AggregateFixture = """
        context Shop {
          aggregate Cart root Cart {
            entity Cart identified by CartId {
              owner: String
            }
          }
          value Plain { n: Int }
        }
        """;

    [Fact]
    public void Aggregate_root_implements_the_AggregateRoot_marker()
    {
        var result = Compile(AggregateFixture);
        Find(result, "Cart.ts").ShouldContain("export class Cart implements AggregateRoot<CartId> {");
        Find(result, "runtime.ts").ShouldContain("export interface AggregateRoot<TId>");

        const string driver = """
            import { AggregateRoot } from './runtime';
            import { Cart } from './Shop/Cart';
            import { CartId, CartIdNew } from './Shop/value-objects/CartId';
            const c = new Cart(CartIdNew(), 'me');
            const root: AggregateRoot<CartId> = c;
            console.log('root=' + (root.id === c.id));
            """;
        var run = TestSupport.RunTypeScript(result.Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoToolchainNotice);
        run.Ok.ShouldBeTrue(run.Stdout + string.Join("\n", run.Errors));
        run.Stdout.ShouldContain("root=true");
    }

    [Fact]
    public void Model_without_an_aggregate_emits_no_AggregateRoot()
    {
        var result = Compile("context Shop { value Plain { n: Int } }");
        Find(result, "runtime.ts").ShouldNotContain("AggregateRoot");
    }

    // ---- #2112 tsc over every template ----------------------------------------------------------

    [Theory]
    [MemberData(nameof(TemplatesValidationTests.TemplateFolders), MemberType = typeof(TemplatesValidationTests))]
    public void Template_emits_typescript_that_typechecks(string folder)
    {
        var sources = Directory
            .EnumerateFiles(folder, "*.koi", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal)
            .Select(p => new SourceFile(p, File.ReadAllText(p)))
            .ToList();

        var result = new KoineCompiler().Compile(sources, new TypeScriptEmitter());
        var errors = result.Diagnostics.Where(d => d.Severity == DiagnosticSeverity.Error).ToList();
        errors.ShouldBeEmpty(string.Join("\n", errors.Select(d => $"{d.File}:{d.Line}:{d.Column}: {d.Code}: {d.Message}")));

        TypeChecks(result);
    }

    // ---- #2108 dedicated shared-kernel module ---------------------------------------------------

    [Fact]
    public void Shared_kernel_types_emit_once_into_a_dedicated_kernel_module()
    {
        var result = Compile("""
            context Sales {
              enum Currency { EUR, USD }
              value Code { text: String invariant text != "" "needs text" }
              value Price { c: Currency  code: Code }
            }
            context Shipping { value Tariff { c: Currency  code: Code } }
            contextmap { Sales <-> Shipping : shared-kernel { Currency, Code } }
            """);
        var paths = result.Files.Select(f => f.RelativePath.Replace('\\', '/')).ToList();
        paths.ShouldContain("Sales__Shipping/Kernel/enums/Currency.ts");
        paths.ShouldContain("Sales__Shipping/Kernel/value-objects/Code.ts");
        paths.ShouldNotContain("Sales/enums/Currency.ts");
        Find(result, "Tariff.ts").ShouldContain("Kernel/enums/Currency");
        Find(result, "Price.ts").ShouldContain("Kernel/enums/Currency");
        TypeChecks(result);
    }

    // ---- #2106 generic QueryHandler seam --------------------------------------------------------

    private const string QueryFixture = """
        context Shop {
          value Row { n: Int }
          aggregate Things root Thing {
            entity Thing identified by ThingId { n: Int }
          }
          readmodel RowSummary from Thing { n }
          query RowsByN(n: Int): List<RowSummary>
        }
        """;

    [Fact]
    public void Query_emits_the_generic_QueryHandler_seam_and_a_handler_alias()
    {
        var result = Compile(QueryFixture);
        Find(result, "runtime.ts").ShouldContain("export interface QueryHandler<TQuery, TResult>");
        Find(result, "RowsByN.ts").ShouldContain("export type RowsByNHandler = QueryHandler<RowsByN, readonly RowSummary[]>;");

        const string driver = """
            import type { RowsByNHandler } from './Shop/queries/RowsByN';
            const h: RowsByNHandler = { handle: async (q) => [{ n: q.n }] };
            h.handle({ n: 7 }).then(r => console.log('rows=' + r.length + r[0].n));
            """;
        var run = TestSupport.RunTypeScript(result.Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoToolchainNotice);
        run.Ok.ShouldBeTrue(run.Stdout + string.Join("\n", run.Errors));
        run.Stdout.ShouldContain("rows=17");
    }

    [Fact]
    public void Model_without_a_query_emits_no_QueryHandler()
    {
        Find(Compile("context Shop { value Plain { n: Int } }"), "runtime.ts").ShouldNotContain("QueryHandler");
    }

    // ---- #2105 @deprecated JSDoc ----------------------------------------------------------------

    [Fact]
    public void Deprecated_type_and_field_emit_the_JSDoc_deprecated_tag()
    {
        var result = Compile("""
            context Shop {
              /// A legacy amount.
              @deprecated("use Money") value LegacyMoney {
                @deprecated("use amount") old: Int
                amount: Int
              }
            }
            """);
        var vo = Find(result, "LegacyMoney.ts");
        vo.ShouldContain(" * A legacy amount.\n * @deprecated use Money\n */\nexport class LegacyMoney");
        vo.ShouldContain("/** @deprecated use amount */\n  readonly old: number;");
        TypeChecks(result);
    }

    // ---- #2104 inline spec references -----------------------------------------------------------

    private const string SpecFixture = """
        context Shop {
          value Order {
            subtotal: Int
            invariant large "an order must be large"
          }
          spec large on Order = subtotal >= 100
          spec hugeAndLarge on Order = large && subtotal >= 1000
        }
        """;

    [Fact]
    public void Spec_references_are_inlined_in_invariants_and_other_specs()
    {
        var result = Compile(SpecFixture);
        var order = Find(result, "Order.ts");
        order.ShouldContain("subtotal >= 100");
        order.ShouldNotContain("if (!large");

        const string driver = """
            import { Order } from './Shop/value-objects/Order';
            import { isHugeAndLarge } from './Shop/specifications/ShopSpecifications';
            try { new Order(5); console.log('no-throw'); } catch (e) { console.log('threw'); }
            console.log('ok=' + (new Order(1500) !== undefined) + isHugeAndLarge(new Order(1500)));
            """;
        var run = TestSupport.RunTypeScript(result.Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoToolchainNotice);
        run.Ok.ShouldBeTrue(run.Stdout + string.Join("\n", run.Errors));
        run.Stdout.ShouldContain("threw");
        run.Stdout.ShouldContain("ok=truetrue");
    }

    // ---- #2100 defensive copy of collection arguments -------------------------------------------

    private const string CollectionsFixture = """
        context Shop {
          value Basket {
            items: List<String>
            tags:  Set<String>
            notes: Map<String, Int>
            extra: List<String>?
          }
        }
        """;

    [Fact]
    public Task Collection_value_object_defensively_copies_its_arguments()
    {
        var result = Compile(CollectionsFixture);
        return Snapshot.Match(TestSupport.Render(result.Files), "Snapshots");
    }

    [Fact]
    public void Mutating_the_callers_collection_does_not_change_the_instance()
    {
        var result = Compile(CollectionsFixture);

        const string driver = """
            import { Basket } from './Shop/value-objects/Basket';
            const items = ['a'];
            const tags = new Set(['t']);
            const notes = new Map([['n', 1]]);
            const b = new Basket(items, tags, notes);
            items.push('b'); tags.add('u'); notes.set('m', 2);
            console.log('copy=' + b.items.length + b.tags.size + b.notes.size);
            """;

        var run = TestSupport.RunTypeScript(result.Files, driver);
        TestSupport.RequireOrSkip(run.ToolchainAvailable, NoToolchainNotice);
        run.Ok.ShouldBeTrue(run.Stdout + string.Join("\n", run.Errors));
        run.Stdout.ShouldContain("copy=111");
        TypeChecks(result);
    }
}
