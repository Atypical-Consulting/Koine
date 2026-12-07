using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Emitter-parity batch 4 for Java (epic #2099): <c>module</c> sub-packages (#2189). Each snapshot is paired
/// with a real-toolchain fact (<c>javac --release 17</c>, and a run where behaviour is asserted) funneled through
/// <see cref="TestSupport.RequireOrSkip"/>.
/// </summary>
public class JavaParityBatch4Tests
{
    private const string NoToolchain = "No usable JDK 17+ toolchain (javac >= 17) available; javac not run.";

    private static IReadOnlyList<EmittedFile> Emit(string source, IEmitter emitter)
    {
        var result = new KoineCompiler().Compile(source, emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static IEmitter Create(EmitterOptions options) => new JavaEmitterProvider().Create(options);

    // ---- #2189 module sub-packages --------------------------------------------------------------

    private const string ModuleModel = """
        context Kitchen {
          enum Heat { Low, High }
          value Ticket { heat: Heat }
          module Line {
            enum Station { Grill, Fry }
            value Order { station: Station  note: String }
            aggregate Crew root Cook {
              repository { operations: getById, add }
              event CookMoved { cookId: CookId  to: Station }
              entity Cook identified by CookId {
                station: Station = Grill
                command move(to: Station) {
                  emit CookMoved(cookId: id, to: to)
                  station -> to
                }
              }
            }
          }
          entity Chef identified by ChefId { favourite: Order  heat: Heat = High }
        }
        context Service {
          import Kitchen.{ Order }
          value Slip { order: Order }
        }
        """;

    [Fact]
    public Task Module_types_emit_into_sub_packages()
    {
        var files = Emit(ModuleModel, new JavaEmitter());
        var paths = files.Select(f => f.RelativePath).ToList();
        paths.ShouldContain("koine/generated/kitchen/line/Order.java");
        paths.ShouldContain("koine/generated/kitchen/line/Cook.java");
        paths.ShouldContain("koine/generated/kitchen/line/CookRepository.java");
        paths.ShouldContain("koine/generated/kitchen/Ticket.java");
        // Events stay beside the context's sealed DomainEvent.
        paths.ShouldContain("koine/generated/kitchen/CookMoved.java");
        paths.ShouldNotContain("koine/generated/kitchen/Order.java");

        var order = files.Single(f => f.RelativePath == "koine/generated/kitchen/line/Order.java").Contents;
        order.ShouldContain("package koine.generated.kitchen.line;");
        order.ShouldContain("import koine.generated.kitchen.*;");

        // A foreign context qualifies the module type with its sub-package.
        files.Single(f => f.RelativePath == "koine/generated/service/Slip.java").Contents
            .ShouldContain("koine.generated.kitchen.line.Order order");

        return Snapshot.Match(
            TestSupport.Render(files.Where(f => f.RelativePath.StartsWith("koine/generated/", StringComparison.Ordinal))),
            "Snapshots");
    }

    [Fact]
    public void Module_free_model_output_is_unchanged_by_the_module_pass()
    {
        // No module → no import lines anywhere (byte-identical to the pre-#2189 output).
        var files = Emit("context Shop { value Money { amount: Decimal } entity Cart identified by CartId { total: Money } }", new JavaEmitter());
        files.ShouldAllBe(f => !f.Contents.Contains("\nimport ", StringComparison.Ordinal));
    }

    [Fact]
    public void Emitted_module_sub_packages_compile_and_run()
    {
        const string driver = """
            import koine.generated.kitchen.*;
            import koine.generated.kitchen.line.*;

            public class Driver {
                public static void main(String[] args) {
                    Cook cook = new Cook(CookId.generate());
                    cook.move(Station.Fry);
                    System.out.println("COOK " + cook.station());
                    Chef chef = new Chef(ChefId.generate(), new Order(Station.Grill, "well done"));
                    System.out.println("CHEF " + chef.heat() + " " + chef.favourite().note());
                    var slip = new koine.generated.service.Slip(new Order(Station.Fry, "x"));
                    System.out.println("SLIP " + slip.order().station());
                }
            }
            """;
        var r = TestSupport.RunJava(Emit(ModuleModel, new JavaEmitter()), driver);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchain);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
        r.Output.ShouldContain("COOK Fry");
        r.Output.ShouldContain("CHEF High well done");
        r.Output.ShouldContain("SLIP Fry");
    }

    [Fact]
    public void Module_sub_packages_compile_under_the_layer_first_layout_with_infrastructure()
    {
        var files = Emit(ModuleModel, Create(EmitterOptions.Empty with { Layout = "layerFirst", Layers = "domain,infrastructure", EmitArchTest = true }));
        files.Select(f => f.RelativePath).ShouldContain("koine/generated/domain/kitchen/line/Cook.java");
        var r = TestSupport.CompileJava(files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchain);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }
}
