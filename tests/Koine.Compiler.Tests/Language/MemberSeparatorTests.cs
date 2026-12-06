using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Formatting;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// Issue #1839 — type members may be separated by whitespace or optional commas, like enum members
/// (<c>enumDecl</c>). Every case asserts a CLEAN parse (no diagnostics), not just a non-null model:
/// before the fix ANTLR recovered from the comma by single-token deletion, so both members still
/// landed in the AST and only the KOI0001 diagnostic betrayed the broken parse.
/// </summary>
public class MemberSeparatorTests
{
    private static ContextNode Parse(string source)
    {
        (KoineModel? model, IReadOnlyList<Diagnostic> diagnostics) = new KoineCompiler().Parse(source);
        diagnostics.ShouldBeEmpty(string.Join("\n", diagnostics.Select(d => d.ToString())));
        return model!.Contexts.Single();
    }

    private static IReadOnlyList<Member> MembersOf(string body, string name) =>
        Parse($"context C {{ value T {{ x: Int }}\n{body} }}")
            .AllTypeDecls().Where(t => t.Name == name).Select(t => t switch
            {
                EventDecl e => e.Members,
                IntegrationEventDecl e => e.Members,
                ValueObjectDecl v => v.Members,
                _ => throw new InvalidOperationException(t.GetType().Name),
            }).Single();

    [Fact]
    public void Integration_event_accepts_comma_separated_members() =>
        MembersOf("integration event X { a: T, b: Int }", "X").Select(m => m.Name).ShouldBe(["a", "b"]);

    [Fact]
    public void Event_accepts_comma_separated_members() =>
        MembersOf("event X { a: T, b: Int }", "X").Select(m => m.Name).ShouldBe(["a", "b"]);

    [Fact]
    public void Value_accepts_comma_separated_members_and_a_trailing_comma() =>
        MembersOf("value V { a: Int, b: Int, }", "V").Select(m => m.Name).ShouldBe(["a", "b"]);

    [Fact]
    public void Mixed_separators_are_accepted() =>
        MembersOf("event X { a: T, b: Int\n c: Int }", "X").Select(m => m.Name).ShouldBe(["a", "b", "c"]);

    [Fact]
    public void Generic_argument_comma_is_not_a_member_separator() =>
        MembersOf("value V { m: Map<String, Int>, n: Int }", "V").Select(m => m.Name).ShouldBe(["m", "n"]);

    [Fact]
    public void Default_value_expression_followed_by_a_comma_parses_cleanly() =>
        MembersOf("value V { a: Int = 1 + 2, b: Int }", "V").Select(m => m.Name).ShouldBe(["a", "b"]);

    [Fact]
    public void Entity_accepts_comma_separated_members_before_an_invariant()
    {
        ContextNode ctx = Parse("context C { entity E identified by Id { a: Int, b: Int, invariant a > 0 } }");
        ctx.AllEntities().Single().Members.Select(m => m.Name).ShouldBe(["a", "b"]);
    }

    [Fact]
    public void Annotation_after_a_comma_binds_to_the_following_member()
    {
        IReadOnlyList<Member> members = MembersOf("event X { a: T, @since(2) b: Int }", "X");
        members[0].Since.ShouldBeNull();
        members[1].Since.ShouldBe(2);
    }

    [Fact]
    public void Doubled_comma_stays_a_syntax_error()
    {
        (_, IReadOnlyList<Diagnostic> diagnostics) =
            new KoineCompiler().Parse("context C { event X { a: Int,, b: Int } }");
        diagnostics.ShouldNotBeEmpty();
    }

    [Fact]
    public void Formatter_keeps_the_comma_spelling_idempotently_and_the_output_still_parses_clean()
    {
        // The formatter is a token-stream reprinter that preserves line breaks (like enum commas),
        // so it does not rewrite commas away; it must stay idempotent and never corrupt the model.
        KoineFormatter fmt = new();
        string once = fmt.Format("context C { event X { a: Int, b: Int } }").Text;
        fmt.Format(once).Text.ShouldBe(once);
        Parse(once);
    }
}
