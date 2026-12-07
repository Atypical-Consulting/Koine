using System.Text;
using System.Text.RegularExpressions;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// Reference-only emit and source maps for the PHP backend (#2145): the analogues of the C# emitter's
/// <c>RefOnly</c> declaration-only output and <c>#line</c> source maps, ported from the Python backend.
/// </summary>
public sealed partial class PhpEmitter
{
    /// <summary>The fixed runtime module keeps its real bodies under reference-only emit (as in C#).</summary>
    private static bool IsRuntimeModule(string path) => path == PhpRuntime.FileName;

    // A method/function declaration line: optional modifiers, `function`, a name. Docblock lines start
    // with `*` and so never match.
    private static readonly Regex FunctionHeader = new(
        @"^(?<indent>\s*)(?:(?:public|protected|private|static|final|abstract)\s+)*function\s+(?<name>\w+)\s*\(",
        RegexOptions.Compiled);

    // The generator's two private event buffers: once every accessor/raise body is stubbed nothing reads them,
    // and phpstan max reports an unused private property.
    private static readonly Regex EventBuffer = new(
        @"^\s*private array \$(?:domainEvents|integrationEvents) = \[\];$", RegexOptions.Compiled);

    private static readonly Regex PrivateMember = new(@"^\s*private\s", RegexOptions.Compiled);

    /// <summary>Drops the docblock lines already written for a declaration that is being removed.</summary>
    private static void TrimTrailingDocblock(StringBuilder sb)
    {
        while (sb.Length > 0 && sb[^1] == '\n')
        {
            var end = sb.Length - 1;
            var start = end;
            while (start > 0 && sb[start - 1] != '\n')
            {
                start--;
            }

            var last = sb.ToString(start, end - start).TrimStart();
            if (!last.StartsWith("/**", StringComparison.Ordinal) && !last.StartsWith('*'))
            {
                return;
            }

            sb.Length = start;
        }
    }

    private static void StubAllBodies(List<EmittedFile> files)
    {
        for (var i = 0; i < files.Count; i++)
        {
            if (files[i].RelativePath.EndsWith(".php", StringComparison.Ordinal) && !IsRuntimeModule(files[i].RelativePath))
            {
                files[i] = files[i] with { Contents = StubBodies(files[i].Contents) };
            }
        }
    }

    /// <summary>
    /// Reference-only (<see cref="PhpEmitterOptions.ReferenceOnly"/>): every generated file keeps its
    /// declarations (classes, properties, signatures, docblocks) but each method body becomes
    /// <c>throw new \LogicException('reference-only')</c> - the PHP counterpart of C#'s <c>throw null</c>
    /// stubs, and still <c>phpstan --level max</c>-clean, so a consumer can type-check against the contract
    /// without the implementation. Private helpers (the invariant re-check) and the private event buffers are dropped, since every caller is stubbed and phpstan max would flag them unused. Abstract/interface seams (no body) and constructors are left untouched: a
    /// constructor body only assigns the (possibly <c>readonly</c>) properties, which the declaration needs.
    /// The generator's own layout is relied on: a body closes at the first line that is exactly the
    /// declaration's indent plus <c>}</c>.
    /// </summary>
    internal static string StubBodies(string source)
    {
        var lines = source.Split('\n');
        var sb = new StringBuilder();
        var i = 0;
        while (i < lines.Length)
        {
            var line = lines[i];
            if (EventBuffer.IsMatch(line))
            {
                TrimTrailingDocblock(sb);
                i += i + 1 < lines.Length && lines[i + 1].Length == 0 ? 2 : 1;
                continue;
            }

            var m = FunctionHeader.Match(line);
            if (!m.Success || m.Groups["name"].Value == "__construct")
            {
                sb.Append(line);
                if (i < lines.Length - 1)
                {
                    sb.Append('\n');
                }

                i++;
                continue;
            }

            var indent = m.Groups["indent"].Value;

            // The (possibly multi-line) signature ends at the line that opens the body (`{`) or, for an
            // abstract/interface seam, terminates with `;`.
            var headerEnd = i;
            while (headerEnd < lines.Length
                   && !lines[headerEnd].TrimEnd().EndsWith('{')
                   && !lines[headerEnd].TrimEnd().EndsWith(';'))
            {
                headerEnd++;
            }

            if (headerEnd >= lines.Length || lines[headerEnd].TrimEnd().EndsWith(';'))
            {
                sb.Append(line);
                sb.Append('\n');
                i++;
                continue;
            }

            var close = headerEnd + 1;
            while (close < lines.Length && lines[close] != indent + "}")
            {
                close++;
            }

            if (close >= lines.Length)
            {
                sb.Append(line).Append('\n');
                i++;
                continue;
            }

            // A private helper is not part of the contract and, with every caller stubbed, would be unused
            // (phpstan max): drop it with its docblock and trailing blank line.
            if (PrivateMember.IsMatch(line))
            {
                TrimTrailingDocblock(sb);
                i = close + 1;
                if (i < lines.Length && lines[i].Length == 0)
                {
                    i++;
                }

                continue;
            }

            for (var j = i; j <= headerEnd; j++)
            {
                sb.Append(lines[j]).Append('\n');
            }

            sb.Append(indent).Append("    throw new \\LogicException('reference-only');\n");
            sb.Append(lines[close]);
            if (close < lines.Length - 1)
            {
                sb.Append('\n');
            }

            i = close + 1;
        }

        return sb.ToString();
    }

    /// <summary>
    /// Source maps (<see cref="PhpEmitterOptions.EmitSourceMaps"/>): for each per-type file, stamps one
    /// declaration-granularity <see cref="SourceMapSegment"/> (the declaration body back to the type's
    /// <c>.koi</c> origin) onto its <see cref="EmittedFile"/> and appends a Source Map v3 sidecar
    /// <c>&lt;File&gt;.php.map</c>, plus a trailing <c>// sourceMappingURL=</c> pointer. Mirrors the Python backend.
    /// </summary>
    private static void AttachSourceMaps(List<EmittedFile> files, IReadOnlyList<(int Index, SourceSpan Span, string Context)> pending)
    {
        foreach (var (index, span, context) in pending)
        {
            EmittedFile file = files[index];
            var lines = file.Contents.Split('\n');

            // The declaration starts after the banner/namespace/use block.
            var start = Array.FindIndex(lines, l =>
                l.Length > 0 && !l.StartsWith("<?php", StringComparison.Ordinal) && !l.StartsWith("//", StringComparison.Ordinal)
                && !l.StartsWith("declare(", StringComparison.Ordinal) && !l.StartsWith("namespace ", StringComparison.Ordinal)
                && !l.StartsWith("use ", StringComparison.Ordinal));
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
                Contents = file.Contents.TrimEnd('\n') + "\n// sourceMappingURL=" + moduleName + ".map\n",
                SourceMap = new[] { segment },
            };
            files.Add(new EmittedFile(file.RelativePath + ".map", SourceMapV3.Build(moduleName, sourceFile, new[] { mapping })));
        }
    }
}
