using System.Text;
using Koine.Compiler.Ast;

namespace Koine.Compiler;

/// <summary>
/// The domain-service slice of <see cref="RustEmitter"/> (issue #2155, C# <c>EmitService</c>). A service whose
/// operations all have bodies is a stateless unit <c>struct</c> with <c>&amp;self</c> methods; a service with
/// any bodyless operation (a seam, the C# <c>abstract</c> member) is a <c>trait</c> — seams are the required
/// methods and the pure operations are default methods, so one implementor supplies only the seams.
/// Application use cases (<c>ServiceDecl.UseCases</c>, #2159, C# <c>EmitApplicationService</c>) become a
/// trait with one <c>async fn</c> per use case returning <c>Result&lt;T, DomainError&gt;</c>.
/// </summary>
public sealed partial class RustEmitter
{
    private void EmitServices(StringBuilder body, RustEmitContext emit, ContextNode ctx)
    {
        var typeMapper = new RustTypeMapper(emit.Index, ctx.Name, _options);
        foreach (ServiceDecl svc in ctx.Services.Where(s => s.UseCases.Count > 0))
        {
            // A service with operations already owns the bare name (struct/trait), so its use cases get a suffix.
            var useCaseTrait = RustNaming.ToPascalCase(svc.Name) + (svc.Operations.Count > 0 ? "UseCases" : string.Empty);
            body.Append('\n');
            WriteDoc(body, svc.Doc ?? $"Application-service boundary for the {svc.Name} use cases.", string.Empty);
            // Native `async fn` in a public trait: callers pick the executor, so the auto-trait lint is noise.
            body.Append("#[allow(async_fn_in_trait)]\npub trait ").Append(useCaseTrait).Append(" {\n");
            var firstUc = true;
            foreach (UseCaseDecl uc in svc.UseCases)
            {
                if (!firstUc)
                {
                    body.Append('\n');
                }

                firstUc = false;
                WriteDoc(body, uc.Doc, Indent);
                var ucParams = string.Concat(uc.Parameters.Select(p =>
                    ", " + RustNaming.Field(p.Name) + ": " + typeMapper.Map(p.Type)));
                var ok = uc.ReturnType is null ? "()" : typeMapper.Map(uc.ReturnType);
                body.Append(Indent).Append("async fn ").Append(RustNaming.Field(uc.Name))
                    .Append("(&self").Append(ucParams).Append(") -> Result<").Append(ok).Append(", DomainError>;\n");
            }

            body.Append("}\n");
        }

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
