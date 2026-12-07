using System.Text;
using Koine.Compiler.Ast;

namespace Koine.Compiler;

/// <summary>
/// The domain-service slice of <see cref="RustEmitter"/> (issue #2155, C# <c>EmitService</c>). A service whose
/// operations all have bodies is a stateless unit <c>struct</c> with <c>&amp;self</c> methods; a service with
/// any bodyless operation (a seam, the C# <c>abstract</c> member) is a <c>trait</c> — seams are the required
/// methods and the pure operations are default methods, so one implementor supplies only the seams.
/// Application use cases (<c>ServiceDecl.UseCases</c>) belong to the application layer and are not emitted here.
/// </summary>
public sealed partial class RustEmitter
{
    private void EmitServices(StringBuilder body, RustEmitContext emit, ContextNode ctx)
    {
        var typeMapper = new RustTypeMapper(emit.Index, ctx.Name, _options);
        foreach (ServiceDecl svc in ctx.Services.Where(s => s.Operations.Count > 0))
        {
            var name = RustNaming.ToPascalCase(svc.Name);
            var isTrait = svc.Operations.Any(o => o.Body is null);
            var translator = new RustExpressionTranslator(
                emit.Index, Array.Empty<Member>(), emit.EnumMemberToType, emit.EnumVariants, typeMapper, ctx.Name);

            body.Append('\n');
            WriteDoc(body, svc.Doc ?? "A stateless domain service.", string.Empty);
            if (isTrait)
            {
                body.Append("pub trait ").Append(name).Append(" {\n");
            }
            else
            {
                body.Append("#[derive(Debug, Clone, Copy, Default)]\npub struct ").Append(name).Append(";\n\n");
                body.Append("impl ").Append(name).Append(" {\n");
            }

            var first = true;
            foreach (OperationDecl op in svc.Operations)
            {
                if (!first)
                {
                    body.Append('\n');
                }

                first = false;
                WriteDoc(body, op.Doc, Indent);
                var paramList = string.Concat(op.Parameters.Select(p =>
                    ", " + RustNaming.Field(p.Name) + ": " + typeMapper.Map(p.Type)));
                var returnType = typeMapper.Map(op.ReturnType);
                var visibility = isTrait ? string.Empty : "pub ";
                var signature = $"{Indent}{visibility}fn {RustNaming.Field(op.Name)}(&self{paramList}) -> {returnType}";

                if (op.Body is null)
                {
                    body.Append(signature).Append(";\n");
                    continue;
                }

                foreach (Param p in op.Parameters)
                {
                    translator.PushLocal(p.Name, p.Type);
                }

                var expected = ExpectedEnum(op.ReturnType, emit.Index, ctx.Name);
                var value = RustExpressionTranslator.StripOuterParens(translator.TranslateOwned(op.Body, expected));
                TypeRef? bodyType = translator.InferType(op.Body);
                value = SomeWrapIfNeeded(CoerceNumericBody(UnderlyingType(op.ReturnType), bodyType, value), op.ReturnType, bodyType);
                foreach (Param p in op.Parameters)
                {
                    translator.PopLocal(p.Name);
                }

                body.Append(signature).Append(" {\n");
                body.Append(Indent).Append(Indent).Append(value).Append('\n');
                body.Append(Indent).Append("}\n");
            }

            body.Append("}\n");
        }
    }
}
