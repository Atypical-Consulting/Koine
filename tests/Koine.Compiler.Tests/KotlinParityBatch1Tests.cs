namespace Koine.Compiler.Tests;

/// <summary>Kotlin parity batch 1 (epic #2099): small emitter gaps closed against the C# reference.</summary>
public class KotlinParityBatch1Tests
{
    internal static IReadOnlyList<EmittedFile> Emit(string source, KotlinEmitter? emitter = null)
    {
        var result = new KoineCompiler().Compile(source, emitter ?? new KotlinEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    internal static string Src(IReadOnlyList<EmittedFile> files, string suffix) =>
        files.Single(f => f.RelativePath.EndsWith(suffix, StringComparison.Ordinal)).Contents;

    [Fact]
    public void Enum_exposes_fromValue_by_declaration_index()
    {
        var e = Src(Emit("context C { enum Status { Open Closed } }"), "Status.kt");
        e.ShouldContain("fun fromValue(value: Int): Status");
        e.ShouldContain("entries.getOrNull(value)");
        e.ShouldContain("fun tryFromValue(value: Int): Status?");
    }

    [Fact]
    public void Runtime_range_rejects_start_after_end()
    {
        var rt = Src(Emit("context C { value V { r: Range<Int> } }"), "koine/runtime/Runtime.kt");
        rt.ShouldContain("if (start > end) throw DomainException(\"range start must not exceed end\")");
    }
}
