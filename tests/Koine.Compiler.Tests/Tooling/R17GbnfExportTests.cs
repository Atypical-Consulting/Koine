using System.Text;
using Antlr4.Runtime;
using Koine.Compiler.Emit.Grammar;
using Koine.Compiler.Grammar;

namespace Koine.Compiler.Tests;

/// <summary>
/// Issue #257 — the GBNF exporter. <see cref="GbnfExporter.Export"/> derives a llama.cpp GBNF
/// grammar from Koine's ANTLR grammar so a constrained decoder can be made to emit only
/// syntactically valid <c>.koi</c>.
///
/// <para><b>Task 1</b> pinned the foundation: the output is non-empty, has a <c>root</c> rule,
/// covers the core constructs, and is self-contained.</para>
///
/// <para><b>Task 2</b> is the round-trip <i>acceptance floor</i>: the exported grammar must accept
/// <em>every committed template under <c>templates/**</c></em> and reject deliberately malformed
/// input. "Accept" here is a genuine full-parse: a small, test-only recursive recogniser
/// (<see cref="GbnfMatcher"/>) interprets the exported GBNF and decides whether an input is in its
/// language. The recogniser runs over the token stream produced by a faithful mini-lexer
/// (<see cref="KoineTokenizer"/>) — exactly the lexer/parser split the real compiler uses, where
/// whitespace and comments ride hidden channels and the parser reads only the token stream. So a
/// green run means "a decoder constrained to this grammar could have produced this template", not
/// merely that the grammar mentions the right keywords.</para>
/// </summary>
public class R17GbnfExportTests
{
    [Fact]
    public void Export_returns_non_empty_grammar()
    {
        string gbnf = GbnfExporter.Export();

        gbnf.ShouldNotBeNullOrWhiteSpace();
    }

    [Fact]
    public void Export_defines_a_root_rule()
    {
        string gbnf = GbnfExporter.Export();

        gbnf.ShouldContain("root ::=");
    }

    /// <summary>
    /// Task 3 (issue #257) — the browser/desktop interop surface. Koine Studio fetches the grammar over
    /// the WASM export <c>CompilerInterop.GbnfGrammar()</c>
    /// (<c>src/Koine.Wasm/CompilerInterop.LanguageService.cs</c>), which is a verified one-line delegation
    /// to <see cref="GbnfExporter.Export"/>. That <c>browser-wasm</c> <c>Exe</c> cannot be referenced from
    /// this <c>net10.0</c> test project, so we cannot call the interop method directly; instead we pin the
    /// exact contract it forwards: the grammar is non-empty and <b>deterministic</b> (repeated calls return
    /// the identical string), which is precisely what a Studio fetch receives across calls.
    /// </summary>
    [Fact]
    public void Export_is_non_empty_and_deterministic()
    {
        string first = GbnfExporter.Export();
        string second = GbnfExporter.Export();

        first.ShouldNotBeNullOrWhiteSpace();
        second.ShouldBe(first);
    }

    [Theory]
    [InlineData("context")]
    [InlineData("value")]
    [InlineData("entity")]
    [InlineData("aggregate")]
    [InlineData("enum")]
    [InlineData("command")]
    [InlineData("event")]
    public void Export_covers_each_core_construct(string keyword)
    {
        string gbnf = GbnfExporter.Export();

        // The keyword appears as a quoted GBNF terminal (e.g. `"context"`).
        gbnf.ShouldContain($"\"{keyword}\"");
    }

    [Fact]
    public void Export_models_the_matches_regex_literal_as_a_single_token()
    {
        string gbnf = GbnfExporter.Export();

        // `matches /regex/` must be one regex literal, not two `/` division operators.
        gbnf.ShouldContain("\"matches\"");
        gbnf.ShouldContain("regex");
    }

    [Fact]
    public void Export_defines_every_rule_it_references()
    {
        string gbnf = GbnfExporter.Export();

        // Collect the defined rule names (left-hand sides of `name ::=`) and every
        // referenced rule name, then prove the grammar is self-contained.
        var defined = new HashSet<string>();
        var referenced = new List<string>();

        foreach (string rawLine in gbnf.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#'))
            {
                continue;
            }

            int arrow = line.IndexOf("::=", StringComparison.Ordinal);
            string body = line;
            if (arrow >= 0)
            {
                string name = line[..arrow].Trim();
                if (name.Length > 0)
                {
                    defined.Add(name);
                }

                body = line[(arrow + 3)..];
            }

            // A rule reference is a bare identifier token, not inside a "..." string
            // terminal and not a [..] char class. Strip those out, then scan words.
            referenced.AddRange(RuleReferences(body));
        }

        foreach (string name in referenced)
        {
            defined.ShouldContain(name, $"rule '{name}' is referenced but never defined");
        }
    }

    // -------------------------------------------------------------------------
    // Issue #449 — the drift guard: every grammar keyword must reach the export.
    // -------------------------------------------------------------------------

    /// <summary>
    /// The operator/punctuation/trivia tokens the GBNF models <i>structurally</i> — by position in a
    /// rule body — rather than as a keyword the export must surface. They are intentionally exempt from
    /// the keyword-coverage guard in <see cref="Export_surfaces_every_grammar_keyword_in_the_lexer"/>:
    /// adding a token here is a conscious, documented decision, never a silent omission. Read against the
    /// lexer's <b>real</b> vocabulary (<see cref="KoineLexer.DefaultVocabulary"/>), so the keyword set is
    /// never a hand-maintained third copy.
    /// </summary>
    private static readonly HashSet<string> StructurallyHandledTokens = new(StringComparer.Ordinal)
    {
        "{", "}", "(", ")", ",", ":", ".", // braces, parens, separators
        "=>",                              // lambda arrow
        "??",                             // null-coalescing operator
        "?",                              // optional-type marker (`type-ref` suffix)
        "@",                              // annotation prefix
        "=",                              // assignment / binding
        "==", "!=", "<=", ">=", "<", ">", // comparison operators
        "->", "<->",                      // state/init transition and bidirectional-relation arrows
        "+", "-", "*", "/",               // arithmetic operators
        "&&", "||", "!",                  // boolean operators
    };

    /// <summary>
    /// The drift guard (issue #449). <see cref="GbnfExporter"/> hand-transcribes the ANTLR grammar into
    /// its <c>Rules</c> table, so a keyword added to <c>KoineLexer.g4</c> without a covering rule/terminal
    /// would <em>silently</em> vanish from the export — the grammar-constrained decoder would keep emitting
    /// the old surface, with no failing test. This asserts every keyword literal declared in the lexer's
    /// real token vocabulary appears as a quoted GBNF terminal (minus the documented
    /// <see cref="StructurallyHandledTokens"/> allow-list), so the export can no longer lag the language
    /// unnoticed.
    /// </summary>
    [Fact]
    public void Export_surfaces_every_grammar_keyword_in_the_lexer()
    {
        string gbnf = GbnfExporter.Export();

        // The lexer's real, generated token vocabulary — never a hand-maintained keyword copy.
        var vocabulary = (Vocabulary)KoineLexer.DefaultVocabulary;
        List<string> missing = KeywordsMissingFromExport(vocabulary, gbnf, StructurallyHandledTokens);

        missing.ShouldBeEmpty(
            "these keyword literal(s) are declared in KoineLexer.g4 but never surface in the GBNF export — "
            + "add a covering rule/terminal to GbnfExporter.Rules, or (if deliberately unconstrained) add the "
            + $"token to StructurallyHandledTokens with a comment: {string.Join(", ", missing)}");
    }

    /// <summary>
    /// Proves the guard actually bites (it is not vacuously green): a synthetic vocabulary carrying a
    /// keyword the export never defines must be reported as missing. Uses a fake
    /// <see cref="Vocabulary"/> rather than mutating the real grammar, so the negative proof is permanent
    /// and self-contained.
    /// </summary>
    [Fact]
    public void Drift_guard_flags_a_keyword_absent_from_the_export()
    {
        // Token type 1 is a keyword no GBNF rule surfaces; token 2 is an allow-listed operator.
        var fakeVocabulary = new Vocabulary(
            [null, "'frobnicate'", "'+'"],
            [null, "FROBNICATE", "PLUS"]);

        List<string> missing = KeywordsMissingFromExport(fakeVocabulary, GbnfExporter.Export(), StructurallyHandledTokens);

        // The fake keyword is flagged; the allow-listed operator is not — exactly the guard's contract.
        missing.ShouldBe(["frobnicate"]);
    }

    /// <summary>
    /// The keyword literals from <paramref name="vocabulary"/> that the exported <paramref name="gbnf"/>
    /// fails to surface as a quoted terminal and that are not deliberately <paramref name="allowList"/>ed.
    /// An empty result means the export is in sync with the grammar's keyword set.
    /// </summary>
    private static List<string> KeywordsMissingFromExport(Vocabulary vocabulary, string gbnf, ISet<string> allowList)
    {
        var missing = new List<string>();

        for (int tokenType = 1; tokenType <= vocabulary.getMaxTokenType(); tokenType++)
        {
            string? literalName = vocabulary.GetLiteralName(tokenType);
            if (literalName is null)
            {
                // Tokens with no single fixed literal in the vocabulary — Identifier,
                // IntLiteral/DecimalLiteral/StringLiteral, Regex, WS/trivia, EOF, and the
                // BoolLiteral 'true'|'false' alternation: there is no one literal to assert
                // against here, so they are skipped (true/false are still surfaced by the `bool`
                // rule). A future *keyword* added as an alternation token would likewise carry a
                // null literal and escape this guard; single-literal keywords — the common form,
                // and the one the motivating regression takes — are what it protects.
                continue;
            }

            string literal = Unquote(literalName);
            if (allowList.Contains(literal))
            {
                continue; // structural token, modelled positionally — see StructurallyHandledTokens
            }

            // The export surfaces a keyword as a quoted GBNF terminal, e.g. `"context"`.
            if (!gbnf.Contains($"\"{literal}\"", StringComparison.Ordinal))
            {
                missing.Add(literal);
            }
        }

        return missing;
    }

    /// <summary>Strips the surrounding single quotes ANTLR wraps around a literal token name
    /// (<c>'context'</c> → <c>context</c>); returns the input unchanged when it is not so quoted.</summary>
    private static string Unquote(string literalName) =>
        literalName.Length >= 2 && literalName[0] == '\'' && literalName[^1] == '\''
            ? literalName[1..^1]
            : literalName;

    // -------------------------------------------------------------------------
    // Task 2 — the acceptance floor: accept every template, reject malformed input.
    // -------------------------------------------------------------------------

    /// <summary>
    /// Every committed <c>.koi</c> under the repository's <c>templates/</c> directory, discovered at
    /// runtime (never hardcoded) by walking up to the repo root — returned as xUnit theory data so a
    /// failure names the exact template that the grammar cannot yet accept.
    /// </summary>
    public static IEnumerable<object[]> TemplateKoiFiles()
    {
        string templates = TestSupport.RepoPath("templates");
        foreach (string path in Directory
            .EnumerateFiles(templates, "*.koi", SearchOption.AllDirectories)
            .OrderBy(p => p, StringComparer.Ordinal))
        {
            // A repo-relative label keeps the theory case name stable/readable across machines.
            yield return [Path.GetRelativePath(templates, path).Replace('\\', '/')];
        }
    }

    [Theory]
    [MemberData(nameof(TemplateKoiFiles))]
    public void Exported_grammar_accepts_every_template(string relativePath)
    {
        string gbnf = GbnfExporter.Export();
        string source = File.ReadAllText(Path.Combine(TestSupport.RepoPath("templates"), relativePath));

        GbnfMatcher.Accepts(gbnf, source)
            .ShouldBeTrue($"the exported GBNF must accept template templates/{relativePath}");
    }

    [Fact]
    public void Exported_grammar_accepts_comma_separated_members()
    {
        // Mirrors the ANTLR `member` rule's optional trailing comma (#1839).
        GbnfMatcher.Accepts(GbnfExporter.Export(), "context C {\n  event X { a: Int, b: Int = 1, c: Int }\n}\n")
            .ShouldBeTrue("the exported GBNF must accept comma-separated members");
    }

    [Fact]
    public void Exported_grammar_rejects_a_foreign_token()
    {
        string gbnf = GbnfExporter.Export();
        string good = File.ReadAllText(TestSupport.RepoPath("templates/starters/billing/billing.koi"));

        // Control: the unmutated template is accepted (so the rejection below is meaningful,
        // not a matcher that rejects everything).
        GbnfMatcher.Accepts(gbnf, good)
            .ShouldBeTrue("sanity: the unmutated billing template must be accepted");

        // Mutation: inject a stray `;` — a token the Koine lexer never produces and the GBNF
        // never defines. Structural coverage of keywords alone would miss this; a real parse
        // cannot consume it, so the whole input falls out of the language. Anchored on the type
        // name alone (not the `name:` gap before it, issue #1842): that gap is column-aligned to
        // its sibling members and its exact width is a formatting detail the mutation must not
        // depend on.
        string garbage = good.Replace("Decimal\n", "Decimal;\n");
        garbage.ShouldNotBe(good, "the mutation must actually change the source");

        GbnfMatcher.Accepts(gbnf, garbage)
            .ShouldBeFalse("a foreign ';' token must make the input unparseable by the exported GBNF");
    }

    [Fact]
    public void Exported_grammar_rejects_structurally_broken_koine()
    {
        string gbnf = GbnfExporter.Export();

        // Control: a minimal, well-formed context is accepted.
        const string wellFormed = "context Billing { value Money { amount: Decimal } }";
        GbnfMatcher.Accepts(gbnf, wellFormed)
            .ShouldBeTrue("sanity: a minimal well-formed context must be accepted");

        // Mutation: a typo'd construct keyword (`context` -> `kontext`) lexes to a bare identifier
        // where the grammar's `root` demands a `context`/`contextmap` keyword, so the program no
        // longer derives from `root`.
        const string typoKeyword = "kontext Billing { value Money { amount: Decimal } }";
        GbnfMatcher.Accepts(gbnf, typoKeyword)
            .ShouldBeFalse("a program that does not start with a construct keyword must be rejected");

        // Mutation: an unbalanced brace cannot consume the whole token stream from `root`.
        const string unbalanced = "context Billing { value Money { amount: Decimal }";
        GbnfMatcher.Accepts(gbnf, unbalanced)
            .ShouldBeFalse("an unbalanced/truncated program must be rejected");
    }

    /// <summary>
    /// The recogniser interprets the GBNF by recursive descent, and the exported grammar is recursive
    /// (<c>primary ::= … | "(" ws expression ws ")"</c>), so input nested arbitrarily deep would recurse
    /// once per nesting level. Without a bound that is an unrecoverable
    /// <see cref="StackOverflowException"/> — it aborts the whole test host instead of rejecting the
    /// input. A test recogniser must reject pathological input cleanly, so <see cref="GbnfMatcher"/> caps
    /// its recursion depth and returns <em>no-match</em> once the bound is exceeded.
    /// </summary>
    [Fact]
    public void Exported_grammar_rejects_pathologically_deep_input_instead_of_overflowing()
    {
        string gbnf = GbnfExporter.Export();

        // A member default value whose expression is tens of thousands of nested parentheses: every
        // token is valid, so the matcher reaches the recursive `primary` paren rule and would recurse
        // once per level. Far past anything a real `templates/**` model nests.
        const int depth = 50_000;
        string deeplyNested =
            "context C { value V { x: Int = " +
            new string('(', depth) + "1" + new string(')', depth) +
            " } }";

        // Must terminate with a clean reject (the depth guard fired), never a StackOverflow crash.
        GbnfMatcher.Accepts(gbnf, deeplyNested)
            .ShouldBeFalse("input nested past the matcher's depth bound must be rejected, not overflow the stack");
    }

    // -------------------------------------------------------------------------
    // Task 2 (issue #450) — the harness tokenizes exactly as the compiler does.
    // -------------------------------------------------------------------------

    /// <summary>
    /// The recogniser must consume the same token stream the compiler's parser sees, so the harness
    /// tokenises through the real <see cref="KoineLexer"/> rather than a hand-maintained parallel
    /// keyword/role/operator list (a third copy that could drift from <c>KoineLexer.g4</c> and let the
    /// GBNF tests pass against a tokenisation the compiler would never produce). This pins the two cases
    /// the lexer split exists for: a <c>matches /regex/</c> literal is one <c>regex</c> token (not two
    /// <c>/</c> operators), and a hyphenated context-map role is one token even at a maximal-munch
    /// boundary — <c>shared-kernel-x</c> is <c>shared-kernel</c> + <c>-</c> + <c>x</c>, exactly as the
    /// real lexer munches it (a parallel tokenizer that splits on every <c>-</c> gets this wrong).
    /// </summary>
    [Fact]
    public void Harness_tokenizes_constructs_exactly_as_the_real_lexer()
    {
        // `matches /regex/` → a single regex literal, never two `/` division operators.
        AssertTokens(
            "spec S on Code = c matches /[A-Z]/",
            (TokenKind.Exact, "spec"), (TokenKind.Identifier, "S"), (TokenKind.Exact, "on"),
            (TokenKind.Identifier, "Code"), (TokenKind.Exact, "="), (TokenKind.Identifier, "c"),
            (TokenKind.Exact, "matches"), (TokenKind.Regex, "/[A-Z]/"));

        // A hyphenated role keyword is one token even when a further `-` follows it — the maximal-munch
        // boundary the dedicated lexer tokens exist for.
        AssertTokens(
            "A -> B : shared-kernel-x",
            (TokenKind.Identifier, "A"), (TokenKind.Exact, "->"), (TokenKind.Identifier, "B"),
            (TokenKind.Exact, ":"), (TokenKind.Exact, "shared-kernel"), (TokenKind.Exact, "-"),
            (TokenKind.Identifier, "x"));

        // Every literal kind + keyword/identifier/punctuation classification.
        AssertTokens(
            "value V { n: Int = 42, d: Decimal = 3.14, s: String = \"hi\" }",
            (TokenKind.Exact, "value"), (TokenKind.Identifier, "V"), (TokenKind.Exact, "{"),
            (TokenKind.Identifier, "n"), (TokenKind.Exact, ":"), (TokenKind.Identifier, "Int"),
            (TokenKind.Exact, "="), (TokenKind.Int, "42"), (TokenKind.Exact, ","),
            (TokenKind.Identifier, "d"), (TokenKind.Exact, ":"), (TokenKind.Identifier, "Decimal"),
            (TokenKind.Exact, "="), (TokenKind.Decimal, "3.14"), (TokenKind.Exact, ","),
            (TokenKind.Identifier, "s"), (TokenKind.Exact, ":"), (TokenKind.Identifier, "String"),
            (TokenKind.Exact, "="), (TokenKind.String, "\"hi\""), (TokenKind.Exact, "}"));
    }

    private static void AssertTokens(string source, params (TokenKind Kind, string Text)[] expected)
    {
        List<KoineToken>? actual = KoineTokenizer.Tokenize(source);

        actual.ShouldNotBeNull();
        actual.Select(t => (t.Kind, t.Text)).ShouldBe(expected);
    }

    // -------------------------------------------------------------------------
    // Issue #448 — character-level engine: req_ws guards word-to-word boundaries.
    // -------------------------------------------------------------------------

    /// <summary>
    /// Proves the GBNF cannot satisfy a word-to-word boundary with zero whitespace.
    /// <para>
    /// The token-based <see cref="GbnfMatcher"/> is whitespace-blind by construction:
    /// <c>ws</c> is always mapped to the empty sequence because the tokeniser already
    /// stripped whitespace.  A constrained decoder, however, operates character-by-character —
    /// so with <c>ws ::= [ \t\r\n]*</c> (zero-or-more) it can legally emit <c>contextFoo</c>
    /// as keyword "context" + empty ws + identifier "Foo".  The real lexer tokenises that as
    /// the single identifier <c>contextFoo</c>, which then fails to parse.
    /// </para>
    /// <para>
    /// This test uses <see cref="GbnfCharMatcher"/> — a character-level recogniser that does
    /// NOT pre-tokenise — so the zero-whitespace merge is observable.  The test is <em>red</em>
    /// against the original <c>ws = *</c> grammar (the character-level engine accepts the merge)
    /// and turns <em>green</em> once <see cref="GbnfExporter"/> uses <c>req_ws</c> at every
    /// word-to-word boundary (Task 2 of issue #448).
    /// </para>
    /// </summary>
    [Fact]
    public void CharLevel_rejects_keyword_ident_merge_at_word_boundary()
    {
        string gbnf = GbnfExporter.Export();

        // A deliberately token-merged variant: "context" immediately followed by "Foo" with
        // no whitespace between them.  The real lexer would produce a single identifier
        // "contextFoo" and the parser would fail; the GBNF must therefore reject this string.
        const string merged = "contextFoo { value Money { amount: Decimal } }";
        GbnfCharMatcher.Accepts(gbnf, merged)
            .ShouldBeFalse(
                "the GBNF must NOT accept \"contextFoo\" — the missing space makes it one " +
                "identifier that the Koine parser cannot consume as a context declaration");

        // Sanity: the correctly spaced form must still be accepted after the fix.
        const string spaced = "context Foo { value Money { amount: Decimal } }";
        GbnfCharMatcher.Accepts(gbnf, spaced)
            .ShouldBeTrue("\"context Foo { ... }\" is valid Koine and must still be accepted");
    }

    /// <summary>
    /// Verifies that the character-level GBNF engine itself is not vacuously green by confirming
    /// that it correctly rejects a string the grammar has never had a rule for (a bare `{`).
    /// </summary>
    [Fact]
    public void CharLevel_engine_rejects_foreign_input()
    {
        string gbnf = GbnfExporter.Export();

        GbnfCharMatcher.Accepts(gbnf, "{ garbage }")
            .ShouldBeFalse("a bare brace is not a valid Koine program and must be rejected");
    }

    private static IEnumerable<string> RuleReferences(string body)
    {
        var stripped = new StringBuilder();
        bool inString = false;
        bool inClass = false;
        for (int i = 0; i < body.Length; i++)
        {
            char c = body[i];
            if (inString)
            {
                if (c == '"')
                {
                    inString = false;
                }

                continue;
            }

            if (inClass)
            {
                if (c == ']')
                {
                    inClass = false;
                }

                continue;
            }

            switch (c)
            {
                case '"':
                    inString = true;
                    break;
                case '[':
                    inClass = true;
                    break;
                default:
                    stripped.Append(c);
                    break;
            }
        }

        foreach (string token in stripped.ToString()
                     .Split(new[] { ' ', '\t', '(', ')', '|', '*', '+', '?' }, StringSplitOptions.RemoveEmptyEntries))
        {
            // A rule name is a lowercase identifier (GBNF rule names use [a-z-]).
            if (token.Length > 0 && char.IsLetter(token[0]) && token.All(ch => char.IsLetterOrDigit(ch) || ch == '-'))
            {
                yield return token;
            }
        }
    }
}
