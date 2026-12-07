using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

public sealed partial class PythonEmitter
{
    // ----------------------------------------------------------------------
    // Specifications (R10.1, #2113) — a module of boolean predicate functions.
    // ----------------------------------------------------------------------

    /// <summary>
    /// Emits a context's reusable specifications as one <c>&lt;context&gt;/specifications.py</c>
    /// module of module-level predicates: <c>def is_&lt;name&gt;(target: &lt;Type&gt;) -&gt; bool</c>
    /// evaluating the spec's condition over the target's members. Mirrors the C# emitter's per-context
    /// <c>&lt;Context&gt;Specifications</c> class; a spec reference inside a type's invariant or
    /// derived member is inlined (see <see cref="SpecBodiesFor"/>), exactly as C#/TypeScript do.
    /// </summary>
    private EmittedFile EmitSpecifications(
        PyEmitContext emit, IReadOnlyList<SpecDecl> specs, string ns, PythonTypeMapper typeMapper)
    {
        ModelIndex index = emit.Index;
        var context = ContextOf(ns);
        var sb = new StringBuilder();

        var first = true;
        foreach (SpecDecl spec in specs)
        {
            if (!first)
            {
                sb.Append("\n\n");
            }

            first = false;
            sb.Append("def is_").Append(PythonNaming.ToSnakeCase(SpecPredicateSubject(PythonNaming.ToPascalCase(spec.Name))))
              .Append("(target: ").Append(PythonNaming.ToPascalCase(spec.TargetType)).Append(") -> bool:\n");
            WriteDoc(sb, spec.Doc, Indent);

            var translator = new PythonExpressionTranslator(
                index, SpecTargetMembers(context, spec.TargetType, index), emit.EnumMemberToType, typeMapper, context,
                memberReceiver: "target", regexMatchTimeoutMs: _options.RegexMatchTimeoutMs,
                specBodies: SpecBodiesFor(spec.TargetType, index));
            sb.Append(Indent).Append("return ").Append(translator.Translate(spec.Condition, PythonExpressionTranslator.NameMode.Property)).Append('\n');
        }

        return new EmittedFile(
            PathFor(ns, KindFolder.Root, "specifications"),
            Assemble(emit, ns, sb.ToString(), "specifications"));
    }

    /// <summary>The spec name -&gt; body map for a target type (for inlining references).</summary>
    private static IReadOnlyDictionary<string, Expr> SpecBodiesFor(string typeName, ModelIndex index) =>
        index.SpecsFor(typeName).ToDictionary(kv => kv.Key, kv => kv.Value.Condition, StringComparer.Ordinal);

    /// <summary>
    /// The PascalCase spec subject with a redundant leading <c>Is</c> word stripped so the predicate
    /// name doesn't double (<c>IsFreeOrder</c> becomes <c>is_free_order</c>, not <c>is_is_free_order</c>);
    /// <c>Island</c> is left intact. Mirrors the TypeScript/PHP emitters.
    /// </summary>
    private static string SpecPredicateSubject(string pascalName) =>
        pascalName.Length > 2 && pascalName[0] == 'I' && pascalName[1] == 's' && char.IsUpper(pascalName[2])
            ? pascalName[2..]
            : pascalName;

    /// <summary>
    /// The members in scope for a spec on <paramref name="targetType"/>: entities add a synthetic
    /// <c>id</c> member (unless declared), as in the C#/TypeScript emitters.
    /// </summary>
    private static IReadOnlyList<Member> SpecTargetMembers(string context, string targetType, ModelIndex index)
    {
        if (!index.TryGetDeclIn(context, targetType, out TypeDecl decl) && !index.TryGetDecl(targetType, out decl))
        {
            return Array.Empty<Member>();
        }

        return decl switch
        {
            ValueObjectDecl v => v.Members,
            EntityDecl e => e.Members.Any(m => string.Equals(m.Name, "id", StringComparison.OrdinalIgnoreCase))
                ? e.Members
                : e.Members.Append(new Member("id", new TypeRef(e.IdentityName), null)).ToList(),
            _ => Array.Empty<Member>()
        };
    }
}
