using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Rust emitter parity batch 4 (epic #2099): <c>module</c> sub-modules (#2165), application services
/// (#2159), the layer-first layout and its architecture test (#2174), and reference-only output with
/// source maps (#2175). Each fact pins the emitted Rust text and runs it through <c>cargo</c> where the
/// toolchain is present.
/// </summary>
public class RustParityBatch4Tests
{
    private const string NoToolchainNotice =
        "No usable Rust toolchain (cargo, networked) available; compile not run.";

    private static IReadOnlyList<Koine.Compiler.Emit.EmittedFile> Emit(string src, Koine.Compiler.Emit.EmitterOptions? options = null)
    {
        var emitter = options is null ? new RustEmitter() : new RustEmitterProvider().Create(options);
        var result = new KoineCompiler().Compile(src, emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static string File(IEnumerable<Koine.Compiler.Emit.EmittedFile> files, string path) =>
        files.Single(f => f.RelativePath == path).Contents;

    private static void RunOrSkip(IEnumerable<Koine.Compiler.Emit.EmittedFile> files, string integrationTest)
    {
        var r = TestSupport.RunRust(files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    // ---- #2165 module sub-modules ----

    private const string ModuleModel = """
        context Kitchen {
          enum Station { Grill, Oven }
          module Line {
            value Ticket {
              station: Station
              items: Int
              invariant items > 0
            }
            module Prep {
              aggregate Orders root Order {
                entity Order identified by OrderId {
                  ticket: Ticket
                  command bump() { requires ticket.items > 0 }
                }
              }
            }
          }
        }
        """;

    [Fact]
    public Task Modules_nest_as_pub_mod_blocks_that_the_context_re_exports()
    {
        var files = Emit(ModuleModel);
        var kitchen = File(files, "src/kitchen.rs");
        kitchen.ShouldContain("pub mod line {");
        kitchen.ShouldContain("    pub mod prep {");
        kitchen.ShouldContain("pub use line::*;");
        return Snapshot.Match(TestSupport.Render(files), "Snapshots");
    }

    [Fact]
    public void Nested_modules_compile_and_reach_each_other_by_bare_name()
    {
        RunOrSkip(Emit(ModuleModel),
            """
            use koine_domain::kitchen::*;

            #[test]
            fn module_types_resolve_through_the_context_and_their_module_path() {
                let ticket = Ticket::new(Station::Oven, 2).unwrap();
                assert!(Ticket::new(Station::Grill, 0).is_err());
                let mut order = Order::new(OrderId::new("o-1".to_string()), ticket).unwrap();
                order.bump().unwrap();
                let _same: koine_domain::kitchen::line::Ticket = Ticket::new(Station::Grill, 1).unwrap();
                let _deep: koine_domain::kitchen::line::prep::Order = order;
            }
            """);
    }

    [Fact]
    public void A_model_without_modules_emits_no_pub_mod()
    {
        File(Emit("context Sales { value Money { amount: Int } }"), "src/sales.rs").ShouldNotContain("pub mod ");
    }
}
