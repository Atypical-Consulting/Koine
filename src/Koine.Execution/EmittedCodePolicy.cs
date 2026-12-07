using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Koine.Execution;

/// <summary>One external API reference the policy refused, with the emitted file and 1-based line it came from.</summary>
internal sealed record EmittedCodeViolation(string Symbol, string Namespace, string File, int Line);

/// <summary>
/// A static, semantic-model-based deny-list over the C# Koine emitted, checked before the scenario runner
/// executes it (issue #1783). It turns ADR 0011's assumption — "the emitter produces no I/O primitives by
/// construction" — into a checked one: the walk resolves each name to its bound symbol (no string matching on
/// <c>using</c> directives) and refuses a run that binds to the file system, network, process, reflection or
/// interop APIs listed below.
/// <para><b>This is defence in depth ALONGSIDE the OS confinement, never a substitute for it.</b> It is a
/// deny-list: <c>Type.GetType("System.IO.File")</c> binds only to <c>System.Type</c> and a string, so
/// reflection by name can still reach anything at runtime. A clean result catches emitter regressions and
/// honest mistakes; it does not make the sandbox unnecessary.</para>
/// </summary>
internal static class EmittedCodePolicy
{
    /// <summary>Starts every refusal note, so a caller can tell a policy refusal from a compile error.</summary>
    public const string RefusalPrefix = "The generated assembly was not executed: ";

    // Matched as the namespace itself or any nested namespace.
    private static readonly string[] DeniedNamespaces =
    [
        "System.IO",                       // file system, pipes, memory-mapped files
        "System.Net",                      // sockets, HTTP, mail
        "System.Diagnostics",              // Process and friends
        "System.Reflection",               // Assembly/MethodInfo/Emit
        "System.Runtime.InteropServices",  // P/Invoke, marshalling
        "System.Runtime.Loader",           // AssemblyLoadContext
        "System.Security",
        "System.Data",
        "System.Management",
        "System.Xml",
        "System.Formats",
        "System.Runtime.Serialization",
        "Microsoft.Win32",
        "Microsoft.AspNetCore",
        "Microsoft.CodeAnalysis",
    ];

    // Individual types (or members, as Type.Member) living in otherwise-permitted namespaces.
    private static readonly HashSet<string> DeniedTypes = new(StringComparer.Ordinal)
    {
        "System.Console",
        "System.Environment",
        "System.Activator",
        "System.AppDomain",
        "System.Type.GetType",
        "System.Threading.Thread",
        "System.Threading.ThreadPool",
    };

    /// <summary>Returns every reference in <paramref name="compilation"/> that binds to a denied API.</summary>
    public static IReadOnlyList<EmittedCodeViolation> Inspect(Compilation compilation)
    {
        var found = new List<EmittedCodeViolation>();
        var seen = new HashSet<(string, int, string)>();

        foreach (SyntaxTree tree in compilation.SyntaxTrees)
        {
            SemanticModel model = compilation.GetSemanticModel(tree);
            foreach (SimpleNameSyntax name in tree.GetRoot().DescendantNodes().OfType<SimpleNameSyntax>())
            {
                // cref/doc references and nameof() never execute anything.
                if (name.IsPartOfStructuredTrivia() || IsInsideNameof(name))
                {
                    continue;
                }

                SymbolInfo info = model.GetSymbolInfo(name);
                ISymbol? symbol = info.Symbol ?? info.CandidateSymbols.FirstOrDefault();
                if (symbol is null or INamespaceSymbol
                    || SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, compilation.Assembly))
                {
                    continue;
                }

                if (Denied(symbol) is not { } offender)
                {
                    continue;
                }

                var pos = tree.GetLineSpan(name.Span).StartLinePosition;
                string ns = offender.ContainingNamespace?.ToDisplayString() ?? string.Empty;
                string display = offender.OriginalDefinition.ToDisplayString();
                if (seen.Add((tree.FilePath, pos.Line, display)))
                {
                    found.Add(new EmittedCodeViolation(display, ns, tree.FilePath, pos.Line + 1));
                }
            }
        }

        return found;
    }

    /// <summary>The refusal sentence for one violation, in the sandbox's established voice.</summary>
    public static string Describe(EmittedCodeViolation v) =>
        $"{RefusalPrefix}'{v.File}' line {v.Line} references {v.Symbol} (namespace {v.Namespace}), which Koine's emitter "
        + "is not expected to produce. That is a defect in the emitter, not in your model. "
        + "(This check is a defence-in-depth layer; it does not replace the OS sandbox.)";

    private static bool IsInsideNameof(SyntaxNode node) =>
        node.Ancestors().OfType<InvocationExpressionSyntax>()
            .Any(i => i.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" });

    // "System.Type.GetType" / "System.Console": namespace + type + member names, no generics or parameters.
    private static string QualifiedName(ISymbol s) =>
        s.ContainingSymbol is { } c and not INamespaceSymbol { IsGlobalNamespace: true }
            ? $"{(c is INamespaceSymbol ns ? ns.ToDisplayString() : QualifiedName(c))}.{s.Name}"
            : s.Name;

    // Returns the symbol (or its containing type) that triggered the refusal, or null when allowed.
    private static ISymbol? Denied(ISymbol symbol)
    {
        for (ISymbol? s = symbol; s is not null and not INamespaceSymbol; s = s.ContainingSymbol)
        {
            if (DeniedTypes.Contains(QualifiedName(s)))
            {
                return s;
            }
        }

        string ns = symbol.ContainingNamespace?.ToDisplayString() ?? string.Empty;
        // Nullable-flow attributes (NotNullWhen, ...) the emitter legitimately emits; pure metadata.
        if (ns == "System.Diagnostics.CodeAnalysis")
        {
            return null;
        }

        foreach (string denied in DeniedNamespaces)
        {
            if (ns == denied || ns.StartsWith(denied + ".", StringComparison.Ordinal))
            {
                return symbol;
            }
        }

        return null;
    }
}
