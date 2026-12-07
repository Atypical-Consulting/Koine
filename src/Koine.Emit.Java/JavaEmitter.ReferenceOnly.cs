using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// Reference-only emit and source maps for the Java backend (#2194): the analogues of the C# emitter's
/// <c>RefOnly</c> declaration-only output and <c>#line</c> source maps.
/// </summary>
public sealed partial class JavaEmitter
{
    private const string StubStatement = "throw new UnsupportedOperationException(\"reference-only\");";

    /// <summary>The fixed runtime files keep their real bodies under reference-only emit (as in C#).</summary>
    private static bool IsRuntimeFile(string path) =>
        path.StartsWith(JavaRuntime.Package.Replace('.', '/') + "/", StringComparison.Ordinal);

    /// <summary>
    /// Reference-only (<see cref="JavaEmitterOptions.ReferenceOnly"/>): every generated type keeps its
    /// declarations (records, fields, signatures, Javadoc) but each method, constructor and compact
    /// constructor body becomes <c>throw new UnsupportedOperationException("reference-only")</c> — the Java
    /// counterpart of C#'s <c>throw null</c> stubs. The result still compiles, so a consumer can build
    /// against the contract without the implementation. Abstract/interface members have no body and are
    /// untouched; the shared <c>koine.runtime</c> files keep their real bodies. The output is for compiling
    /// against, not running: like C#'s stubs, a stubbed enum constructor makes the enum fail to initialize.
    /// </summary>
    private static void StubAllBodies(List<EmittedFile> files)
    {
        for (var i = 0; i < files.Count; i++)
        {
            if (files[i].RelativePath.EndsWith(".java", StringComparison.Ordinal) && !IsRuntimeFile(files[i].RelativePath))
            {
                files[i] = files[i] with { Contents = StubBodies(files[i].Contents) };
            }
        }
    }

    /// <summary>A record's compact canonical constructor: <c>[modifier] TypeName {</c>.</summary>
    private static readonly System.Text.RegularExpressions.Regex CompactConstructor =
        new(@"^(?:(?:public|protected|private)\s+)?[A-Z]\w*\s*\{$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex PlainGetter =
        new(@"^return this\.\w+;$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly string[] TypeKeywords = { "class ", "record ", "enum ", "interface ", "@interface " };

    /// <summary>
    /// Replaces the body of every method/constructor with <see cref="StubStatement"/>. The generated source is
    /// uniformly indented, so a member is a (possibly wrapped) header line ending in <c>{</c> whose body runs
    /// to the next line holding only <c>}</c> at the header's own indentation. Type declarations are
    /// descended into; field initializers (<c>= …{</c>, lambdas) and static initializers are left alone.
    /// </summary>
    internal static string StubBodies(string source)
    {
        var lines = source.Split('\n');
        var sb = new StringBuilder(source.Length);
        var i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            var indent = line.Length - trimmed.Length;
            if (indent == 0 || !IsMemberHeaderStart(trimmed))
            {
                sb.Append(line);
                if (i < lines.Length - 1)
                {
                    sb.Append('\n');
                }

                i++;
                continue;
            }

            // The header: through the first line that balances its parentheses and ends in `{`.
            var depth = 0;
            var headerEnd = i;
            for (; headerEnd < lines.Length; headerEnd++)
            {
                foreach (var ch in lines[headerEnd])
                {
                    depth += ch == '(' ? 1 : ch == ')' ? -1 : 0;
                }

                if (depth <= 0)
                {
                    break;
                }
            }

            if (headerEnd >= lines.Length || !lines[headerEnd].TrimEnd().EndsWith('{') || IsNotAMethodHeader(lines, i, headerEnd))
            {
                sb.Append(line).Append('\n');
                i++;
                continue;
            }

            var closer = new string(' ', indent) + "}";
            var close = headerEnd + 1;
            while (close < lines.Length && lines[close].TrimEnd() != closer)
            {
                close++;
            }

            if (close >= lines.Length)
            {
                sb.Append(line).Append('\n');
                i++;
                continue;
            }

            for (var j = i; j <= headerEnd; j++)
            {
                sb.Append(lines[j]).Append('\n');
            }

            // A plain field getter (`return this.x;`) is part of the declaration surface, not behaviour.
            if (close == headerEnd + 2 && PlainGetter.IsMatch(lines[headerEnd + 1].Trim()))
            {
                sb.Append(lines[headerEnd + 1]).Append('\n');
            }
            else
            {
                sb.Append(new string(' ', indent + 4)).Append(StubStatement).Append('\n');
            }

            sb.Append(lines[close]);
            if (close < lines.Length - 1)
            {
                sb.Append('\n');
            }

            i = close + 1;
        }

        return sb.ToString();
    }

    /// <summary>A member header starts with a modifier, a return type or a name — never a statement, comment, annotation or closer.</summary>
    private static bool IsMemberHeaderStart(string trimmed) =>
        trimmed.Length > 0
        && (char.IsLetter(trimmed[0]) || trimmed[0] == '<')
        && !trimmed.StartsWith("return ", StringComparison.Ordinal)
        && !trimmed.StartsWith("throw ", StringComparison.Ordinal)
        && !trimmed.StartsWith("else", StringComparison.Ordinal)
        && !trimmed.StartsWith("static {", StringComparison.Ordinal);

    private static bool IsNotAMethodHeader(string[] lines, int start, int end)
    {
        var header = string.Join(" ", lines[start..(end + 1)]);
        var beforeParen = header.Contains('(') ? header[..header.IndexOf('(')] : header;
        return TypeKeywords.Any(k => beforeParen.Contains(k, StringComparison.Ordinal)
                                     || beforeParen.StartsWith(k, StringComparison.Ordinal))
               || header.Contains('=') && header.IndexOf('=') < (header.Contains('(') ? header.IndexOf('(') : int.MaxValue)
               || header.Contains("->", StringComparison.Ordinal)
               || !header.Contains('(') && !CompactConstructor.IsMatch(header.Trim())
               || IsControlFlow(header.TrimStart());
    }

    private static bool IsControlFlow(string header) =>
        header.StartsWith("if ", StringComparison.Ordinal) || header.StartsWith("if(", StringComparison.Ordinal)
        || header.StartsWith("for ", StringComparison.Ordinal) || header.StartsWith("while ", StringComparison.Ordinal)
        || header.StartsWith("switch ", StringComparison.Ordinal) || header.StartsWith("try ", StringComparison.Ordinal)
        || header.StartsWith("catch ", StringComparison.Ordinal) || header.StartsWith("synchronized ", StringComparison.Ordinal);

    /// <summary>
    /// Source maps (<see cref="JavaEmitterOptions.EmitSourceMaps"/>): for each generated type file, stamps one
    /// declaration-granularity <see cref="SourceMapSegment"/> (the type body back to its <c>.koi</c> origin)
    /// onto its <see cref="EmittedFile"/> and appends a Source Map v3 sidecar <c>&lt;Type&gt;.java.map</c>, plus a
    /// trailing <c>//# sourceMappingURL=</c> pointer. Mirrors the TypeScript/Python backends.
    /// </summary>
    private static void AttachSourceMaps(List<EmittedFile> files, IReadOnlyList<(int Index, SourceSpan Span, string Context)> pending)
    {
        foreach (var (index, span, context) in pending)
        {
            EmittedFile file = files[index];
            var lines = file.Contents.Split('\n');

            // The body starts after the banner/package/import block.
            var start = Array.FindIndex(lines, l =>
                l.Length > 0 && !l.StartsWith("//", StringComparison.Ordinal) && !l.StartsWith("package ", StringComparison.Ordinal)
                && !l.StartsWith("import ", StringComparison.Ordinal));
            if (start < 0)
            {
                continue;
            }

            var end = lines.Length - 1;
            while (end > start && lines[end].Length == 0)
            {
                end--;
            }

            var sourceFile = (span.File ?? context).Replace('\\', '/');
            var fileName = file.RelativePath[(file.RelativePath.LastIndexOf('/') + 1)..];
            var segment = new SourceMapSegment(start + 1, end + 1, sourceFile, span);
            var mapping = new SourceMapV3.Mapping(
                start + 1, GeneratedColumn: 0, SourceLine: Math.Max(0, span.Line - 1), SourceColumn: Math.Max(0, span.Column - 1));

            files[index] = file with
            {
                Contents = file.Contents.TrimEnd('\n') + "\n//# sourceMappingURL=" + fileName + ".map\n",
                SourceMap = new[] { segment },
            };
            files.Add(new EmittedFile(file.RelativePath + ".map", SourceMapV3.Build(fileName, sourceFile, new[] { mapping })));
        }
    }
}
