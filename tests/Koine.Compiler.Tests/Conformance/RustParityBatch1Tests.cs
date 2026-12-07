using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Rust emitter parity batch 1 (epic #2099): each fact pins the emitted Rust text and, where the
/// feature has observable behaviour, runs it for real through <c>cargo test</c>.
/// </summary>
public class RustParityBatch1Tests
{
    private const string NoToolchainNotice =
        "No usable Rust toolchain (cargo, networked) available; compile not run.";

    private static IReadOnlyList<Koine.Compiler.Emit.EmittedFile> Emit(string src)
    {
        var result = new KoineCompiler().Compile(src, new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static string Join(IEnumerable<Koine.Compiler.Emit.EmittedFile> files) =>
        string.Join("\n", files.Select(f => f.Contents));

    private static void RunOrSkip(IEnumerable<Koine.Compiler.Emit.EmittedFile> files, string integrationTest)
    {
        var r = TestSupport.RunRust(files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    private static void CheckOrSkip(IEnumerable<Koine.Compiler.Emit.EmittedFile> files)
    {
        var r = TestSupport.CompileRust(files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    // ---- #2148 smart enum ALL / name() / value() ----

    private const string EnumModel = """
        context Shop {
          enum OrderStatus { Draft, Placed, Shipped }
        }
        """;

    [Fact]
    public Task Enum_emits_all_name_and_value()
    {
        var files = Emit(EnumModel);
        var rust = Join(files);
        rust.ShouldContain("pub const ALL: [OrderStatus; 3] = [Self::Draft, Self::Placed, Self::Shipped];");
        rust.ShouldContain("pub fn name(&self) -> &'static str");
        rust.ShouldContain("pub fn value(&self) -> i64");
        return Snapshot.Match(TestSupport.Render(files), "Snapshots");
    }

    [Fact]
    public void Enum_all_name_and_value_behave()
    {
        RunOrSkip(Emit(EnumModel),
            """
            use koine_domain::shop::OrderStatus;

            #[test]
            fn enum_surface() {
                assert_eq!(OrderStatus::ALL.len(), 3);
                assert_eq!(OrderStatus::Placed.name(), "Placed");
                assert_eq!(OrderStatus::Shipped.value(), 2);
                assert_eq!(OrderStatus::from_value(OrderStatus::Draft.value()), Some(OrderStatus::Draft));
            }
            """);
    }
}
