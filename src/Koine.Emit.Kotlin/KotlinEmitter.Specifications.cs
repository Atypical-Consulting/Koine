using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>The specification slice of <see cref="KotlinEmitter"/> (R10.1, issue #2203).</summary>
public sealed partial class KotlinEmitter
{
    /// <summary>The members in scope for a spec on <paramref name="typeName"/> (an entity adds a synthetic <c>id</c>), resolved in <paramref name="context"/>.</summary>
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

    /// <summary>
    /// Emits a context's reusable specifications as boolean <b>extension functions</b> in
    /// <c>&lt;Context&gt;Specifications.kt</c>. Each predicate extends its target type (so it reads as
    /// <c>order.isLarge()</c>); spec-to-spec references inline (R10.1), like the C# reference.
    /// </summary>
    private EmittedFile EmitSpecifications(KotlinEmitContext emit, string context, IReadOnlyList<SpecDecl> specs)
    {
        var typeMapper = new KotlinTypeMapper(emit.Index, context, PackageFor);
        var sb = new StringBuilder();
        var first = true;
        foreach (SpecDecl spec in specs)
        {
            if (!first)
            {
                sb.Append('\n');
            }

            first = false;
            var translator = new KotlinExpressionTranslator(
                emit.Index, SpecTargetMembers(spec.TargetType, emit.Index, context), typeMapper, context,
                memberReceiver: "this", emit.EnumMemberToType, ownerType: spec.TargetType);
            WriteKdoc(sb, spec.Doc, string.Empty);
            sb.Append("fun ").Append(typeMapper.QualifyTypeName(new TypeRef(spec.TargetType))).Append('.')
              .Append(KotlinNaming.ToMemberName(spec.Name)).Append("(): Boolean =\n")
              .Append(Indent).Append(translator.Translate(spec.Condition, KotlinExpressionTranslator.NameMode.Property)).Append('\n');
        }

        return TypeFile(context, KotlinNaming.ToTypeName(context) + "Specifications", sb.ToString());
    }
}
