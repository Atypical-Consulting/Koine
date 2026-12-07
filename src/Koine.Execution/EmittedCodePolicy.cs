using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Koine.Execution;

/// <summary>One external API reference the policy refused, with the emitted file and 1-based line it came from.</summary>
internal sealed record EmittedCodeViolation(string Symbol, string Namespace, string File, int Line);

/// <summary>
/// A static, semantic-model-based ALLOWLIST over the C# Koine emitted, checked before the scenario runner
/// executes it (issue #1783). It turns ADR 0011's assumption — "the emitter produces no I/O primitives by
/// construction" — into a checked one: the walk resolves each name to its bound symbol (no string matching on
/// <c>using</c> directives) and refuses a run that binds to any external type outside the set the emitters
/// actually produce. The set was derived by running every template and the emitter test corpus through the
/// walk in report mode. It fails closed: a new emitter feature that starts producing an unlisted API reddens
/// the template test instead of silently widening the trust boundary.
/// <para>Deliberately NOT allowed (the high-risk categories the tests pin): the file system
/// (<c>System.IO</c>), network (<c>System.Net</c>), processes (<c>System.Diagnostics</c>), reflection
/// (<c>System.Reflection</c>, <c>Type.GetType</c>, <c>Activator</c>), interop (<c>System.Runtime.InteropServices</c>),
/// <c>Console</c>, <c>Environment</c> and ASP.NET. Anything not listed is refused, including harmless-looking
/// APIs such as <c>Environment.GetEnvironmentVariable</c>.</para>
/// <para><b>This is defence in depth ALONGSIDE the OS confinement, never a substitute for it.</b>
/// <c>Type.GetType("System.IO.File")</c> binds only to <c>System.Type</c> and a string, so reflection by name
/// can still reach anything at runtime. A clean result catches emitter regressions and honest mistakes; it
/// does not make the sandbox unnecessary.</para>
/// </summary>
internal static class EmittedCodePolicy
{
    /// <summary>Starts every refusal note, so a caller can tell a policy refusal from a compile error.</summary>
    public const string RefusalPrefix = "The generated assembly was not executed: ";

    // Namespaces (matched EXACTLY, never by prefix) whose every type is permitted.
    private static readonly HashSet<string> AllowedNamespaces = new(StringComparer.Ordinal)
    {
        "System.Collections", "System.Collections.Generic", "System.Collections.ObjectModel",
        "System.Collections.Concurrent", "System.Collections.Immutable",
        "System.Linq", "System.Globalization", "System.Numerics",
        "System.Text", "System.Text.RegularExpressions", "System.Text.Json", "System.Text.Json.Serialization",
        "System.Threading.Tasks", "System.Diagnostics.CodeAnalysis",
    };

    // Namespaces that also hold dangerous types (System has Environment/Activator/Console, ...): only the listed
    // types are permitted. Derived by running every template and the emitter test corpus through References().
    private static readonly Dictionary<string, HashSet<string>> AllowedTypes = new(StringComparer.Ordinal)
    {
        ["System"] = new(StringComparer.Ordinal)
        {
            "Action", "Func", "Array", "Object", "String", "StringComparison", "StringComparer", "Char", "Boolean",
            "Byte", "Int16", "Int32", "Int64", "UInt16", "UInt32", "UInt64", "Single", "Double", "Decimal", "Math",
            "Guid", "DateTime", "DateTimeOffset", "DateOnly", "TimeOnly", "TimeSpan", "HashCode", "Nullable",
            "IComparable", "IEquatable", "IFormattable", "Enum", "ValueType", "Lazy", "Range", "Index",
            "ReadOnlySpan", "Span", "MemoryExtensions",
            "Exception", "ArgumentException", "ArgumentNullException", "ArgumentOutOfRangeException",
            "InvalidOperationException", "NotImplementedException", "NotSupportedException", "FormatException",
            "OverflowException", "DivideByZeroException",
            "Type", // bare type name only (JSON converters' signatures); any member use is refused, see IsAllowed
        },
        ["System.Threading"] = new(StringComparer.Ordinal) { "CancellationToken", "CancellationTokenSource" },
        ["System.Runtime.CompilerServices"] = new(StringComparer.Ordinal)
        {
            "MethodImplAttribute", "MethodImplOptions", "IsExternalInit", "RequiredMemberAttribute",
            "CompilerGeneratedAttribute", "CallerMemberNameAttribute",
        },
        ["System.CodeDom.Compiler"] = new(StringComparer.Ordinal) { "GeneratedCodeAttribute" },
    };

    /// <summary>Returns every reference in <paramref name="compilation"/> that binds outside the allowlist.</summary>
    public static IReadOnlyList<EmittedCodeViolation> Inspect(Compilation compilation) =>
        References(compilation)
            .Where(r => !IsAllowed(r))
            .Select(r => new EmittedCodeViolation(r.Display, r.Namespace, r.File, r.Line))
            .ToList();

    /// <summary>One external symbol reference: its namespace, top-level type name, member path and location.</summary>
    internal sealed record Reference(string Namespace, string TypeName, string Member, string Display, string File, int Line);

    /// <summary>Every external (not compilation-owned) symbol the emitted code binds to — "report" mode.</summary>
    internal static IEnumerable<Reference> References(Compilation compilation)
    {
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
                foreach (ISymbol symbol in info.Symbol is { } one ? [one] : info.CandidateSymbols)
                {
                    if (symbol is INamespaceSymbol or ITypeParameterSymbol or IErrorTypeSymbol or IDynamicTypeSymbol
                        or ILocalSymbol or IParameterSymbol or IRangeVariableSymbol or ILabelSymbol
                        || symbol.ContainingAssembly is null
                        || SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, compilation.Assembly))
                    {
                        continue;
                    }

                    ITypeSymbol? type = symbol as ITypeSymbol ?? symbol.ContainingType;
                    while (type?.ContainingType is { } outer)
                    {
                        type = outer;
                    }

                    string ns = symbol.ContainingNamespace?.ToDisplayString() ?? string.Empty;
                    string typeName = type?.OriginalDefinition.Name ?? string.Empty;
                    string member = symbol is ITypeSymbol ? string.Empty : symbol.Name;
                    string display = (type is null ? symbol : symbol is ITypeSymbol ? symbol : symbol.ContainingSymbol)
                        .OriginalDefinition.ToDisplayString()
                        + (member.Length > 0 ? "." + member : string.Empty);
                    var pos = tree.GetLineSpan(name.Span).StartLinePosition;
                    if (seen.Add((tree.FilePath, pos.Line, display)))
                    {
                        yield return new Reference(ns, typeName, member, display, tree.FilePath, pos.Line + 1);
                    }
                }
            }
        }
    }

    /// <summary>The refusal sentence for one violation, in the sandbox's established voice.</summary>
    public static string Describe(EmittedCodeViolation v) =>
        $"{RefusalPrefix}'{v.File}' line {v.Line} references {v.Symbol} (namespace {v.Namespace}), which Koine's emitter "
        + "is not expected to produce. That is a defect in the emitter, not in your model. "
        + "(This check is a defence-in-depth layer; it does not replace the OS sandbox.)";

    private static bool IsInsideNameof(SyntaxNode node) =>
        node.Ancestors().OfType<InvocationExpressionSyntax>()
            .Any(i => i.Expression is IdentifierNameSyntax { Identifier.ValueText: "nameof" });

    private static bool IsAllowed(Reference r)
    {
        // Reflection by name: System.Type may appear as a type name but no member of it may be used.
        if (r.Namespace == "System" && r.TypeName == "Type" && r.Member.Length > 0)
        {
            return false;
        }

        return AllowedNamespaces.Contains(r.Namespace)
            || (AllowedTypes.TryGetValue(r.Namespace, out var types) && types.Contains(r.TypeName));
    }
}
