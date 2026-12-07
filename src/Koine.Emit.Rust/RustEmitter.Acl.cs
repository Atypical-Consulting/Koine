using System.Text;
using Koine.Compiler.Ast;

namespace Koine.Compiler;

/// <summary>
/// The anti-corruption-layer slice of <see cref="RustEmitter"/> (R14.2, issue #2168), the Rust analogue
/// of the C# <c>EmitAclTranslator</c>: each context-map relation of kind
/// <see cref="ContextRelationKind.AntiCorruptionLayer"/> carrying an <c>acl { ... }</c> block emits one
/// <c>&lt;Up&gt;To&lt;Down&gt;Translator</c> trait into the DOWNSTREAM context's module, with one
/// <c>translate_&lt;upstream&gt;_to_&lt;local&gt;</c> method per mapping. Rust has no overloading, so every
/// method name carries both type names. Upstream types are named by their <c>crate::</c> path.
/// </summary>
public sealed partial class RustEmitter
{
    private void EmitAclTranslators(StringBuilder body, RustEmitContext emit, ContextNode ctx, ContextMapNode? map)
    {
        if (map is null)
        {
            return;
        }

        var typeMapper = new RustTypeMapper(emit.Index, ctx.Name, _options);
        foreach (ContextRelation r in map.Relations)
        {
            if (r.Kind != ContextRelationKind.AntiCorruptionLayer || r.AclMappings.Count == 0
                || !string.Equals(r.Downstream, ctx.Name, StringComparison.Ordinal))
            {
                continue;
            }

            body.Append('\n');
            body.Append("/// Anti-corruption translator from upstream context `").Append(r.Upstream)
                .Append("` into `").Append(r.Downstream).Append("`.\n");
            body.Append("pub trait ").Append(RustNaming.ToPascalCase(r.Upstream)).Append("To")
                .Append(RustNaming.ToPascalCase(r.Downstream)).Append("Translator {\n");
            var first = true;
            foreach (AclMapping m in r.AclMappings)
            {
                if (!first)
                {
                    body.Append('\n');
                }
                first = false;
                body.Append(Indent).Append("fn translate_").Append(RustNaming.ToSnakeCase(m.UpstreamType))
                    .Append("_to_").Append(RustNaming.ToSnakeCase(m.LocalType))
                    .Append("(&self, source: &").Append(typeMapper.QualifyTypeName(m.UpstreamType, m.UpstreamContext))
                    .Append(") -> ").Append(typeMapper.QualifyTypeName(m.LocalType, m.LocalContext)).Append(";\n");
            }
            body.Append("}\n");
        }
    }
}
