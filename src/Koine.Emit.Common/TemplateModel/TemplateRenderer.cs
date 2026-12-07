using System.Collections;
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;

namespace Koine.Compiler;

/// <summary>What a <see cref="TemplateRenderer"/> run may use beyond the view model it renders.</summary>
public sealed record TemplateRenderOptions
{
    /// <summary>No partials, no type map, the template named <c>template</c>.</summary>
    public static readonly TemplateRenderOptions Default = new();

    /// <summary>The template's name, used in diagnostics (e.g. <c>aggregate.tmpl</c>).</summary>
    public string TemplateName { get; init; } = "template";

    /// <summary>
    /// The partials <c>{{ include "name" }}</c> may name, keyed by name, already loaded by the host.
    /// The renderer never reads a file: an include of anything not in this map is a diagnostic.
    /// </summary>
    public IReadOnlyDictionary<string, string> Partials { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);

    /// <summary>The Koine type name → target type spelling map the <c>type</c> filter applies.</summary>
    public IReadOnlyDictionary<string, string> TypeMap { get; init; } = new Dictionary<string, string>(StringComparer.Ordinal);
}

/// <summary>
/// The sandbox-safe template renderer behind template-pack emit targets (issue #1938, ADR 0030).
/// <para>
/// The language is interpolation (<c>{{ path | filter }}</c>), <c>{{ for x in list }}</c>,
/// <c>{{ if [not] path }}</c> / <c>{{ else }}</c>, <c>{{ end }}</c>, <c>{{ include "partial" }}</c> and
/// <c>{{# comment }}</c>. A block tag alone on its line takes the whole line with it. There is no
/// primitive that reaches outside the values handed in: the view model is converted up front into
/// strings, booleans, numbers, lists and string-keyed maps, so nothing is ever read by reflection, and
/// there is no file, process, network or clock access to switch off.
/// </para>
/// <para>
/// Every failure is a <see cref="DiagnosticCodes.TemplatePackTemplateError"/> naming the template and
/// line, never an exception; a run with any diagnostic returns an empty string, not partial output.
/// </para>
/// </summary>
public static partial class TemplateRenderer
{
    private const int MaxIncludeDepth = 16;

    /// <summary>The filters a template may apply, in alphabetical order.</summary>
    public static IReadOnlyList<string> Filters { get; } = ["camel", "kebab", "lower", "pascal", "plural", "snake", "type", "upper"];

    /// <summary>Render <paramref name="template"/> against <paramref name="viewModel"/> with no partials or type map.</summary>
    public static string Render(string template, object viewModel, out IReadOnlyList<Diagnostic> diagnostics) =>
        Render(template, viewModel, TemplateRenderOptions.Default, out diagnostics);

    /// <summary>
    /// Render <paramref name="template"/> against <paramref name="viewModel"/>, which must be a
    /// <see cref="TemplateDomainModel"/>, <see cref="TemplateContext"/>, <see cref="TemplateType"/>,
    /// <see cref="TemplateField"/> or a string-keyed map of such values, strings, booleans, numbers and lists.
    /// </summary>
    public static string Render(
        string template, object viewModel, TemplateRenderOptions options, out IReadOnlyList<Diagnostic> diagnostics)
    {
        var run = new Run(options);
        var output = new StringBuilder();
        if (run.Convert(viewModel, 1) is not IReadOnlyDictionary<string, object?> scope)
        {
            run.Error(1, "the view model must be an object (a map of names to values)");
        }
        else if (run.Parse(template, options.TemplateName) is { } nodes)
        {
            run.Execute(nodes, [scope], output, options.TemplateName, depth: 0);
        }

        diagnostics = run.Diagnostics;
        return run.Diagnostics.Count == 0 ? output.ToString() : string.Empty;
    }

    private const string Ident = "[A-Za-z_][A-Za-z0-9_]*";
    private const string PathPattern = Ident + @"(?:\." + Ident + ")*";
    private const string ExprPattern = "(?<path>" + PathPattern + @")(?:\s*\|\s*(?<filter>" + Ident + "))*";

    [GeneratedRegex("^" + ExprPattern + "$")]
    private static partial Regex OutputTag();

    [GeneratedRegex(@"^if\s+(?<not>not\s+)?" + ExprPattern + "$")]
    private static partial Regex IfTag();

    [GeneratedRegex(@"^for\s+(?<var>" + Ident + @")\s+in\s+(?<path>" + PathPattern + ")$")]
    private static partial Regex ForTag();

    [GeneratedRegex(@"^include\s+(?:""(?<name>[A-Za-z0-9_-]+)""|'(?<name>[A-Za-z0-9_-]+)')$")]
    private static partial Regex IncludeTag();

    [GeneratedRegex(@"[_\-\s]+")]
    private static partial Regex WordSeparators();

    private abstract record Node(int Line);

    private sealed record TextNode(string Text) : Node(0);

    private sealed record OutputNode(int Line, string Path, IReadOnlyList<string> Filters) : Node(Line);

    private sealed record IfNode(int Line, bool Negate, string Path, IReadOnlyList<string> Filters) : Node(Line)
    {
        public List<Node> Then { get; } = [];

        public List<Node>? Else { get; set; }
    }

    private sealed record ForNode(int Line, string Variable, string Path) : Node(Line)
    {
        public List<Node> Body { get; } = [];
    }

    private sealed record IncludeNode(int Line, string Name) : Node(Line);

    private enum TagKind { Output, If, Else, End, For, Include, Comment }

    private sealed record Token(string? Text, string? Tag, int Line, TagKind Kind)
    {
        public int KeepStart { get; set; }

        public int KeepEnd { get; set; } = Text?.Length ?? 0;
    }

    private sealed class Run(TemplateRenderOptions options)
    {
        private string _file = options.TemplateName;
        private readonly Dictionary<string, List<Node>?> _partials = new(StringComparer.Ordinal);

        public List<Diagnostic> Diagnostics { get; } = [];

        public void Error(int line, string message) =>
            Diagnostics.Add(new Diagnostic(
                DiagnosticSeverity.Error,
                DiagnosticCodes.TemplatePackTemplateError,
                $"{_file}:{line}: {message}",
                new SourceSpan(line, 1, _file)));

        // ---- the closed value model ------------------------------------------------------------

        public object? Convert(object? value, int line) => value switch
        {
            null => null,
            string or bool or int => value,
            TemplateDomainModel m => Map(("contexts", m.Contexts)),
            TemplateContext c => Map(
                ("name", c.Name), ("aggregates", c.Aggregates), ("entities", c.Entities),
                ("value_objects", c.ValueObjects), ("events", c.Events), ("enums", c.Enums)),
            TemplateType t => Map(
                ("name", t.Name), ("kind", t.Kind), ("doc", t.Doc), ("fields", t.Fields),
                ("identity", t.Identity), ("root", t.Root), ("values", t.Values)),
            TemplateField f => Map(
                ("name", f.Name), ("type_name", f.TypeName), ("is_optional", f.IsOptional),
                ("is_collection", f.IsCollection), ("is_derived", f.IsDerived), ("doc", f.Doc)),
            IReadOnlyDictionary<string, object?> d => d.ToDictionary(kv => kv.Key, kv => Convert(kv.Value, line), StringComparer.Ordinal),
            IEnumerable e => e.Cast<object?>().Select(x => Convert(x, line)).ToList(),
            _ => Unsupported(value, line),
        };

        private object? Unsupported(object value, int line)
        {
            Error(line, $"a value of type '{value.GetType().Name}' cannot be rendered");
            return null;
        }

        private Dictionary<string, object?> Map(params (string Key, object? Value)[] entries) =>
            entries.ToDictionary(e => e.Key, e => Convert(e.Value, 1), StringComparer.Ordinal);

        // ---- parsing ------------------------------------------------------------------------------

        public List<Node>? Parse(string template, string file)
        {
            string outer = _file;
            _file = file;
            int before = Diagnostics.Count;
            List<Node>? nodes = Build(Tokenize(template));
            _file = outer;
            return Diagnostics.Count == before ? nodes : null;
        }

        private List<Token> Tokenize(string src)
        {
            var tokens = new List<Token>();
            int pos = 0, line = 1;
            while (pos < src.Length)
            {
                int open = src.IndexOf("{{", pos, StringComparison.Ordinal);
                if (open < 0)
                {
                    tokens.Add(new Token(src[pos..], null, line, TagKind.Output));
                    break;
                }

                if (open > pos)
                {
                    tokens.Add(new Token(src[pos..open], null, line, TagKind.Output));
                    line += Count(src, pos, open);
                }

                int close = src.IndexOf("}}", open + 2, StringComparison.Ordinal);
                if (close < 0)
                {
                    Error(line, "'{{' is never closed with '}}'");
                    return tokens;
                }

                string tag = src[(open + 2)..close].Trim();
                tokens.Add(new Token(null, tag, line, KindOf(tag)));
                line += Count(src, open, close);
                pos = close + 2;
            }

            TrimStandaloneLines(tokens);
            return tokens;
        }

        private static int Count(string s, int from, int to)
        {
            int n = 0;
            for (int i = from; i < to; i++)
            {
                if (s[i] == '\n')
                {
                    n++;
                }
            }

            return n;
        }

        private static TagKind KindOf(string tag) =>
            tag.StartsWith('#') ? TagKind.Comment
            : tag == "else" ? TagKind.Else
            : tag == "end" ? TagKind.End
            : tag.StartsWith("if ", StringComparison.Ordinal) ? TagKind.If
            : tag.StartsWith("for ", StringComparison.Ordinal) ? TagKind.For
            : tag.StartsWith("include ", StringComparison.Ordinal) ? TagKind.Include
            : TagKind.Output;

        // A non-output tag alone on its line (only whitespace around it) removes the whole line, so a
        // template can be laid out readably without leaking blank lines into the output. Decided on
        // the original text, applied as keep-ranges, so adjacent standalone tags compose.
        private static void TrimStandaloneLines(List<Token> tokens)
        {
            for (int i = 0; i < tokens.Count; i++)
            {
                if (tokens[i].Tag is null || tokens[i].Kind == TagKind.Output)
                {
                    continue;
                }

                Token? prev = i > 0 ? tokens[i - 1] : null;
                Token? next = i + 1 < tokens.Count ? tokens[i + 1] : null;
                if (prev is { Tag: not null } || next is { Tag: not null })
                {
                    continue;
                }

                string before = prev?.Text ?? "";
                int lastNl = before.LastIndexOf('\n');
                bool startsLine = (lastNl >= 0 || i == 1 || prev is null) && string.IsNullOrWhiteSpace(before[(lastNl + 1)..]);
                string after = next?.Text ?? "";
                int firstNl = after.IndexOf('\n');
                bool endsLine = (firstNl >= 0 || i + 2 >= tokens.Count)
                    && string.IsNullOrWhiteSpace(firstNl >= 0 ? after[..firstNl] : after);
                if (!startsLine || !endsLine)
                {
                    continue;
                }

                if (prev is not null)
                {
                    prev.KeepEnd = Math.Min(prev.KeepEnd, lastNl + 1);
                }

                if (next is not null)
                {
                    next.KeepStart = Math.Max(next.KeepStart, firstNl >= 0 ? firstNl + 1 : after.Length);
                }
            }
        }

        private List<Node>? Build(List<Token> tokens)
        {
            var root = new List<Node>();
            var stack = new Stack<(Node Owner, List<Node> Into)>();
            List<Node> into = root;
            foreach (Token t in tokens)
            {
                if (t.Text is { } text)
                {
                    if (t.KeepEnd > t.KeepStart)
                    {
                        into.Add(new TextNode(text[t.KeepStart..t.KeepEnd]));
                    }

                    continue;
                }

                string tag = t.Tag!;
                switch (t.Kind)
                {
                    case TagKind.Comment:
                        break;
                    case TagKind.Output when OutputTag().Match(tag) is { Success: true } m:
                        if (FiltersOf(m, t.Line) is { } filters)
                        {
                            into.Add(new OutputNode(t.Line, m.Groups["path"].Value, filters));
                        }

                        break;
                    case TagKind.If when IfTag().Match(tag) is { Success: true } m:
                        var ifNode = new IfNode(t.Line, m.Groups["not"].Success, m.Groups["path"].Value, FiltersOf(m, t.Line) ?? []);
                        into.Add(ifNode);
                        stack.Push((ifNode, into));
                        into = ifNode.Then;
                        break;
                    case TagKind.For when ForTag().Match(tag) is { Success: true } m:
                        var forNode = new ForNode(t.Line, m.Groups["var"].Value, m.Groups["path"].Value);
                        into.Add(forNode);
                        stack.Push((forNode, into));
                        into = forNode.Body;
                        break;
                    case TagKind.Include when IncludeTag().Match(tag) is { Success: true } m:
                        into.Add(new IncludeNode(t.Line, m.Groups["name"].Value));
                        break;
                    case TagKind.Else:
                        if (stack.Count > 0 && stack.Peek().Owner is IfNode { Else: null } open)
                        {
                            open.Else = [];
                            into = open.Else;
                        }
                        else
                        {
                            Error(t.Line, "'{{ else }}' outside an '{{ if }}' block");
                        }

                        break;
                    case TagKind.End:
                        if (stack.Count == 0)
                        {
                            Error(t.Line, "'{{ end }}' closes no block");
                        }
                        else
                        {
                            into = stack.Pop().Into;
                        }

                        break;
                    default:
                        Error(t.Line, $"'{{{{ {tag} }}}}' is not a valid tag; expected a name with optional '| filter's, "
                            + "'for x in list', 'if [not] name', 'else', 'end', 'include \"partial\"' or a '#' comment");
                        break;
                }
            }

            foreach ((Node owner, _) in stack)
            {
                Error(owner.Line, $"this '{{{{ {(owner is IfNode ? "if" : "for")} }}}}' block is never closed with '{{{{ end }}}}'");
            }

            return root;
        }

        private IReadOnlyList<string>? FiltersOf(Match m, int line)
        {
            var filters = m.Groups["filter"].Captures.Select(c => c.Value).ToList();
            foreach (string unknown in filters.Where(f => !TemplateRenderer.Filters.Contains(f)))
            {
                Error(line, $"unknown filter '{unknown}'; available: {string.Join(", ", TemplateRenderer.Filters)}");
            }

            return filters.All(TemplateRenderer.Filters.Contains) ? filters : null;
        }

        // ---- execution ----------------------------------------------------------------------------

        public void Execute(List<Node> nodes, List<IReadOnlyDictionary<string, object?>> scopes, StringBuilder output, string file, int depth)
        {
            _file = file;
            foreach (Node node in nodes)
            {
                switch (node)
                {
                    case TextNode text:
                        output.Append(text.Text);
                        break;
                    case OutputNode o:
                        if (Evaluate(o.Path, o.Filters, scopes, o.Line, out object? value))
                        {
                            output.Append(Stringify(value, o.Path, o.Line));
                        }

                        break;
                    case IfNode i:
                        if (Evaluate(i.Path, i.Filters, scopes, i.Line, out object? cond))
                        {
                            List<Node>? branch = IsTruthy(cond) != i.Negate ? i.Then : i.Else;
                            if (branch is not null)
                            {
                                Execute(branch, scopes, output, file, depth);
                            }
                        }

                        break;
                    case ForNode f:
                        if (!Evaluate(f.Path, [], scopes, f.Line, out object? items) || items is null)
                        {
                            break;
                        }

                        if (items is not IReadOnlyList<object?> list)
                        {
                            Error(f.Line, $"'{f.Path}' is not a list, so it cannot be iterated");
                            break;
                        }

                        for (int k = 0; k < list.Count; k++)
                        {
                            var loop = new Dictionary<string, object?>(StringComparer.Ordinal)
                            {
                                ["index"] = k + 1,
                                ["first"] = k == 0,
                                ["last"] = k == list.Count - 1,
                            };
                            var frame = new Dictionary<string, object?>(StringComparer.Ordinal) { [f.Variable] = list[k], ["loop"] = loop };
                            Execute(f.Body, [.. scopes, frame], output, file, depth);
                        }

                        break;
                    case IncludeNode inc:
                        Include(inc, scopes, output, depth);
                        _file = file;
                        break;
                }

                if (Diagnostics.Count > 0)
                {
                    return;
                }
            }
        }

        private void Include(IncludeNode inc, List<IReadOnlyDictionary<string, object?>> scopes, StringBuilder output, int depth)
        {
            string partialFile = $"_{inc.Name}.tmpl";
            if (depth >= MaxIncludeDepth)
            {
                Error(inc.Line, $"includes nest deeper than {MaxIncludeDepth} levels (is '{inc.Name}' including itself?)");
                return;
            }

            if (!_partials.TryGetValue(inc.Name, out List<Node>? body))
            {
                body = options.Partials.TryGetValue(inc.Name, out string? source) ? Parse(source, partialFile) : null;
                if (source is null)
                {
                    Error(inc.Line, $"no partial named '{inc.Name}' (a partial is a '_{inc.Name}.tmpl' file in the pack)");
                }

                _partials[inc.Name] = body;
            }

            if (body is not null)
            {
                Execute(body, scopes, output, partialFile, depth + 1);
            }
        }

        private bool Evaluate(string path, IReadOnlyList<string> filters, List<IReadOnlyDictionary<string, object?>> scopes, int line, out object? value)
        {
            string[] segments = path.Split('.');
            value = null;
            IReadOnlyDictionary<string, object?>? owner = null;
            for (int s = scopes.Count - 1; s >= 0; s--)
            {
                if (scopes[s].ContainsKey(segments[0]))
                {
                    owner = scopes[s];
                    break;
                }
            }

            if (owner is null)
            {
                Error(line, $"unknown name '{segments[0]}'");
                return false;
            }

            value = owner[segments[0]];
            for (int s = 1; s < segments.Length; s++)
            {
                if (value is not IReadOnlyDictionary<string, object?> map || !map.TryGetValue(segments[s], out value))
                {
                    Error(line, $"'{string.Join('.', segments[..s])}' has no member '{segments[s]}'");
                    return false;
                }
            }

            foreach (string filter in filters)
            {
                if (value is null)
                {
                    break;
                }

                if (value is not string text)
                {
                    Error(line, $"filter '{filter}' applies to text, but '{path}' is not text");
                    return false;
                }

                value = ApplyFilter(filter, text);
            }

            return true;
        }

        private string ApplyFilter(string filter, string text)
        {
            List<string> words = [.. WordSeparators().Split(text).Where(w => w.Length > 0).SelectMany(w => IdentifierWords.Split(w, splitAfterDigit: false))];
            return filter switch
            {
                "camel" => string.Concat(words.Select((w, i) => i == 0 ? w.ToLowerInvariant() : Capitalize(w))),
                "pascal" => string.Concat(words.Select(Capitalize)),
                "snake" => string.Join('_', words.Select(w => w.ToLowerInvariant())),
                "kebab" => string.Join('-', words.Select(w => w.ToLowerInvariant())),
                "upper" => text.ToUpperInvariant(),
                "lower" => text.ToLowerInvariant(),
                "plural" => Pluralize(text),
                "type" => options.TypeMap.TryGetValue(text, out string? mapped) ? mapped : text,
                _ => text,
            };
        }

        private static string Capitalize(string word) =>
            word.Length == 0 ? word : char.ToUpperInvariant(word[0]) + word[1..].ToLowerInvariant();

        // The same small English rule the compiled emitters use (Order → Orders, Category → Categories).
        private static string Pluralize(string name)
        {
            if (name.Length == 0)
            {
                return name;
            }

            if (name.EndsWith('s') || name.EndsWith('x') || name.EndsWith('z')
                || name.EndsWith("ch", StringComparison.Ordinal) || name.EndsWith("sh", StringComparison.Ordinal))
            {
                return name + "es";
            }

            return name.Length >= 2 && char.ToLowerInvariant(name[^1]) == 'y' && !"aeiou".Contains(char.ToLowerInvariant(name[^2]))
                ? name[..^1] + "ies"
                : name + "s";
        }

        private string Stringify(object? value, string path, int line)
        {
            switch (value)
            {
                case null:
                    return "";
                case string s:
                    return s;
                case bool b:
                    return b ? "true" : "false";
                case int n:
                    return n.ToString(CultureInfo.InvariantCulture);
                default:
                    Error(line, $"'{path}' is a list or an object and cannot be written out; iterate it with 'for' or name one of its members");
                    return "";
            }
        }

        private static bool IsTruthy(object? value) => value switch
        {
            null => false,
            bool b => b,
            string s => s.Length > 0,
            IReadOnlyList<object?> l => l.Count > 0,
            _ => true,
        };
    }
}
