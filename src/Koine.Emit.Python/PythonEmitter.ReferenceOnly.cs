using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// Reference-only emit and source maps for the Python backend (#2125): the analogues of the C#
/// emitter's <c>RefOnly</c> declaration-only output and <c>#line</c> source maps.
/// </summary>
public sealed partial class PythonEmitter
{
    /// <summary>The fixed runtime modules keep their real bodies under reference-only emit (as in C#).</summary>
    private static bool IsRuntimeModule(string path) =>
        path is PyRuntime.FileName or PyRuntime.InfrastructureFileName;

    /// <summary>
    /// Reference-only (<see cref="PythonEmitterOptions.ReferenceOnly"/>): every generated module keeps its
    /// declarations (classes, fields, signatures, docstrings) but each function body becomes
    /// <c>raise NotImplementedError</c> — the Python counterpart of C#'s <c>throw null</c> stubs. The result
    /// stays importable and <c>mypy --strict</c>-clean, so a consumer can type-check against the contract
    /// without the implementation. A body that is already trivial (<c>...</c>, <c>pass</c>, an abstract
    /// seam) is left untouched.
    /// </summary>
    private static void StubAllBodies(List<EmittedFile> files)
    {
        for (var i = 0; i < files.Count; i++)
        {
            if (files[i].RelativePath.EndsWith(".py", StringComparison.Ordinal) && !IsRuntimeModule(files[i].RelativePath))
            {
                files[i] = files[i] with { Contents = StubBodies(files[i].Contents) };
            }
        }
    }

    internal static string StubBodies(string source)
    {
        var lines = source.Split('\n');
        var sb = new StringBuilder();
        var i = 0;
        var inDoc = false; // inside a triple-quoted string (a docstring line may start with `def `)
        while (i < lines.Length)
        {
            var line = lines[i];
            var trimmed = line.TrimStart();
            var indent = line.Length - trimmed.Length;
            var wasInDoc = inDoc;
            if ((line.Split("\"\"\"").Length - 1) % 2 == 1)
            {
                inDoc = !inDoc;
            }

            if (wasInDoc || !trimmed.StartsWith("def ", StringComparison.Ordinal) && !trimmed.StartsWith("async def ", StringComparison.Ordinal))
            {
                sb.Append(line);
                if (i < lines.Length - 1)
                {
                    sb.Append('\n');
                }

                i++;
                continue;
            }

            // The (possibly multi-line) signature: up to the line that closes every bracket and ends in `:`.
            var depth = 0;
            var headerEnd = i;
            for (; headerEnd < lines.Length; headerEnd++)
            {
                foreach (var ch in lines[headerEnd])
                {
                    depth += ch is '(' or '[' or '{' ? 1 : ch is ')' or ']' or '}' ? -1 : 0;
                }

                if (depth <= 0 && lines[headerEnd].TrimEnd().EndsWith(':'))
                {
                    break;
                }
            }

            if (headerEnd >= lines.Length)
            {
                // Not a real signature (e.g. prose in a string): keep the line verbatim.
                sb.Append(line).Append('\n');
                i++;
                continue;
            }

            // The body: following lines indented deeper than the `def`, blank lines included.
            var last = headerEnd;
            for (var j = headerEnd + 1; j < lines.Length; j++)
            {
                if (lines[j].Trim().Length == 0)
                {
                    continue;
                }

                if (lines[j].Length - lines[j].TrimStart().Length <= indent)
                {
                    break;
                }

                last = j;
            }

            for (var j = i; j <= headerEnd; j++)
            {
                sb.Append(lines[j]).Append('\n');
            }

            var body = lines[(headerEnd + 1)..(last + 1)];
            var trivial = body.Select(b => b.Trim()).Where(b => b.Length > 0).ToList();
            if (trivial.Count == 1 && trivial[0] is "..." or "pass" or "raise NotImplementedError")
            {
                foreach (var b in body)
                {
                    sb.Append(b).Append('\n');
                }
            }
            else
            {
                var pad = new string(' ', indent + 4);
                var k = 0;
                if (body.Length > 0 && body[0].TrimStart().StartsWith("\"\"\"", StringComparison.Ordinal))
                {
                    // Keep the docstring: through the line holding the closing delimiter.
                    var single = body[0].TrimStart().IndexOf("\"\"\"", 3, StringComparison.Ordinal) >= 0;
                    sb.Append(body[0]).Append('\n');
                    k = 1;
                    while (!single && k < body.Length)
                    {
                        var closes = body[k].Contains("\"\"\"", StringComparison.Ordinal);
                        sb.Append(body[k]).Append('\n');
                        k++;
                        if (closes)
                        {
                            break;
                        }
                    }
                }

                sb.Append(pad).Append("raise NotImplementedError\n");
            }

            i = last + 1;
            // `last` is the final non-blank body line; the blank lines after it are emitted by the loop.
        }

        return sb.ToString();
    }

    /// <summary>
    /// Source maps (<see cref="PythonEmitterOptions.EmitSourceMaps"/>): for each per-type module, stamps one
    /// declaration-granularity <see cref="SourceMapSegment"/> (the module body back to the type's
    /// <c>.koi</c> origin) onto its <see cref="EmittedFile"/> and appends a Source Map v3 sidecar
    /// <c>&lt;module&gt;.py.map</c>, plus a trailing <c># sourceMappingURL=</c> pointer. Mirrors the
    /// TypeScript backend.
    /// </summary>
    private static void AttachSourceMaps(List<EmittedFile> files, IReadOnlyList<(int Index, SourceSpan Span, string Context)> pending)
    {
        foreach (var (index, span, context) in pending)
        {
            EmittedFile file = files[index];
            var lines = file.Contents.Split('\n');

            // The body starts after the banner/import block: the first line that is not blank, a comment,
            // or an import.
            var start = Array.FindIndex(lines, l =>
                l.Length > 0 && !l.StartsWith('#') && !l.StartsWith("from ", StringComparison.Ordinal)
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
            var moduleName = file.RelativePath[(file.RelativePath.LastIndexOf('/') + 1)..];
            var segment = new SourceMapSegment(start + 1, end + 1, sourceFile, span);
            var mapping = new SourceMapV3.Mapping(
                start + 1, GeneratedColumn: 0, SourceLine: Math.Max(0, span.Line - 1), SourceColumn: Math.Max(0, span.Column - 1));

            files[index] = file with
            {
                Contents = file.Contents.TrimEnd('\n') + "\n# sourceMappingURL=" + moduleName + ".map\n",
                SourceMap = new[] { segment },
            };
            files.Add(new EmittedFile(file.RelativePath + ".map", SourceMapV3.Build(moduleName, sourceFile, new[] { mapping })));
        }
    }
}
