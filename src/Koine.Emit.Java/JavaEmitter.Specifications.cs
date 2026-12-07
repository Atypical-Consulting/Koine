using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The specification slice of <see cref="JavaEmitter"/> (R10.1, issue #2183): a context's reusable
/// <c>spec</c> predicates become static boolean methods on one <c>final class &lt;Context&gt;Specifications</c>
/// (the Java analogue of the C# extension-method class and the PHP static class). A spec call in an
/// expression (<c>order.isLarge()</c>) lowers to <c>&lt;Ctx&gt;Specifications.isLarge(order)</c>; a bare spec
/// reference inside another spec inlines its body.
/// </summary>
public sealed partial class JavaEmitter
{
    /// <summary>The <c>is&lt;Subject&gt;</c> predicate name, de-doubling a leading <c>Is</c> (<c>IsFreeOrder</c> -> <c>isFreeOrder</c>).</summary>
    internal static string SpecPredicateName(string specName)
    {
        var pascal = JavaNaming.Type(specName);
        var subject = pascal.Length > 2 && pascal[0] == 'I' && pascal[1] == 's' && char.IsUpper(pascal[2])
            ? pascal[2..]
            : pascal;
        return "is" + subject;
    }

    private EmittedFile EmitSpecifications(JavaEmitContext emit, string context, IReadOnlyList<SpecDecl> specs)
    {
        var typeMapper = new JavaTypeMapper(emit.Index, context, PackageFor);
        var className = JavaNaming.Type(context) + "Specifications";

        var sb = new StringBuilder();
        WriteJavadoc(sb, "Reusable boolean predicates for the " + context + " bounded context.", string.Empty);
        sb.Append("public final class ").Append(className).Append(" {\n");
        sb.Append(Indent).Append("private ").Append(className).Append("() {}\n");

        foreach (SpecDecl spec in specs)
        {
            sb.Append('\n');
            WriteJavadoc(sb, spec.Doc, Indent);

            IReadOnlyList<Member> members = SpecTargetMembers(context, spec.TargetType, emit.Index);
            var bodies = emit.Index.SpecsFor(spec.TargetType).ToDictionary(s => s.Key, s => s.Value.Condition);
            var translator = new JavaExpressionTranslator(
                emit.Index, members, typeMapper, context: context,
                memberReceiver: "target", membersAsAccessors: true, specBodies: bodies);
            var body = translator.Translate(spec.Condition, JavaExpressionTranslator.NameMode.Property);

            sb.Append(Indent).Append("public static boolean ").Append(SpecPredicateName(spec.Name))
              .Append('(').Append(typeMapper.Map(new TypeRef(spec.TargetType))).Append(" target) {\n");
            sb.Append(Indent).Append(Indent).Append("return ").Append(body).Append(";\n");
            sb.Append(Indent).Append("}\n");
        }

        sb.Append("}\n");
        return TypeFile(context, className, sb.ToString());
    }

    /// <summary>Members in scope for a spec on <paramref name="targetType"/>; an entity gains a synthetic <c>id</c>.</summary>
    private static IReadOnlyList<Member> SpecTargetMembers(string context, string targetType, ModelIndex index)
    {
        if (!index.TryGetDeclIn(context, targetType, out TypeDecl? decl) && !index.TryGetDecl(targetType, out decl))
        {
            return Array.Empty<Member>();
        }

        return decl switch
        {
            ValueObjectDecl v => v.Members,
            EntityDecl e => e.Members.Any(m => string.Equals(m.Name, "id", StringComparison.OrdinalIgnoreCase))
                ? e.Members
                : e.Members.Append(new Member("id", new TypeRef(e.IdentityName), null)).ToList(),
            _ => Array.Empty<Member>(),
        };
    }
}
