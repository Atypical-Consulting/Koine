using System.Text;
using Koine.Compiler.Ast;

namespace Koine.Compiler;

/// <summary>
/// The specification slice of <see cref="RustEmitter"/> (issue #2154, C# <c>EmitSpecifications</c>). Each
/// <c>spec Name on Target = cond</c> becomes one free predicate <c>pub fn name(x: &amp;Target) -&gt; bool</c>
/// in the context module. A bare spec reference inside an invariant/precondition is inlined (see
/// <see cref="RustExpressionTranslator.SpecBodies"/>); a call <c>o.IsLarge()</c> invokes the function.
/// </summary>
public sealed partial class RustEmitter
{
    /// <summary>The spec-name -&gt; body map for <paramref name="typeName"/>, for inlining bare references.</summary>
    private static IReadOnlyDictionary<string, Expr> SpecBodiesFor(string typeName, ModelIndex index) =>
        index.SpecsFor(typeName).ToDictionary(kv => kv.Key, kv => kv.Value.Condition, StringComparer.Ordinal);

    private void EmitSpecifications(StringBuilder body, RustEmitContext emit, ContextNode ctx)
    {
        List<SpecDecl> specs = ctx.Specs
            .Concat(ctx.Types.OfType<AggregateDecl>().SelectMany(a => a.Specs))
            .ToList();
        var typeMapper = new RustTypeMapper(emit.Index, ctx.Name, _options);

        foreach (SpecDecl spec in specs)
        {
            IReadOnlyList<Member> members = SpecTargetMembers(spec.TargetType, emit.Index, ctx.Name);
            var translator = new RustExpressionTranslator(
                emit.Index, members, emit.EnumMemberToType, emit.EnumVariants, typeMapper, ctx.Name, memberReceiver: "x")
            {
                SpecBodies = SpecBodiesFor(spec.TargetType, emit.Index),
            };
            var condition = RustExpressionTranslator.StripOuterParens(
                translator.Translate(spec.Condition, RustExpressionTranslator.NameMode.Property));

            body.Append('\n');
            WriteDoc(body, spec.Doc ?? $"Specification `{spec.Name}` over `{spec.TargetType}`.", string.Empty);
            body.Append("pub fn ").Append(RustNaming.SpecFunction(spec)).Append("(x: &")
                .Append(RustNaming.ToPascalCase(spec.TargetType)).Append(") -> bool {\n");
            body.Append(Indent).Append(condition).Append('\n');
            body.Append("}\n");
        }
    }

    /// <summary>The members in scope for a spec over <paramref name="typeName"/> (an entity adds its synthetic <c>id</c>).</summary>
    private static IReadOnlyList<Member> SpecTargetMembers(string typeName, ModelIndex index, string context)
    {
        if (!index.TryGetDecl(context, typeName, out TypeDecl decl))
        {
            return Array.Empty<Member>();
        }

        return decl switch
        {
            ValueObjectDecl v => v.Members,
            EntityDecl e => e.Members.Append(new Member("id", new TypeRef(e.IdentityName), null)).ToList(),
            _ => Array.Empty<Member>(),
        };
    }
}
