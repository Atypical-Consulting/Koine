using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The anti-corruption-layer slice of <see cref="KotlinEmitter"/> (R14.2, Phase 2 / issue #1104) — the
/// Kotlin port of <c>JavaEmitter.Acl.cs</c>. For each context-map relation of kind
/// <see cref="ContextRelationKind.AntiCorruptionLayer"/> carrying an <c>acl { … }</c> mapping block, one
/// <c>&lt;Up&gt;To&lt;Down&gt;Translator</c> interface lands in the <b>downstream</b> context's package (the side
/// defending its model), with one <c>fun translate&lt;Upstream&gt;To&lt;Local&gt;(source: …)</c> per mapping.
/// </summary>
public sealed partial class KotlinEmitter
{
    /// <summary>
    /// Emits every ACL translator the context map declares. Any other relation kind, or an ACL relation
    /// without a mapping block, contributes nothing.
    /// </summary>
    private void EmitAclTranslators(KotlinEmitContext emit, KoineModel model, List<EmittedFile> files)
    {
        if (model.ContextMap is not { } map)
        {
            return;
        }

        foreach (ContextRelation r in map.Relations)
        {
            if (r.Kind == ContextRelationKind.AntiCorruptionLayer && r.AclMappings.Count > 0)
            {
                files.Add(EmitAclTranslator(emit, r));
            }
        }
    }

    /// <summary>
    /// Emits one relation's translator. Each mapped type is resolved against the context it was DECLARED in
    /// (an explicit <see cref="TypeRef.Qualifier"/>), so a same-named downstream type never stands in for the
    /// upstream one, and the method name carries both ends so two mappings sharing a downstream type
    /// (legal — only a repeated upstream type is KOI1408) never collide.
    /// </summary>
    private EmittedFile EmitAclTranslator(KotlinEmitContext emit, ContextRelation r)
    {
        var typeMapper = new KotlinTypeMapper(emit.Index, r.Downstream, PackageFor);
        var iface = $"{KotlinNaming.ToTypeName(r.Upstream)}To{KotlinNaming.ToTypeName(r.Downstream)}Translator";

        var sb = new StringBuilder();
        WriteKdoc(
            sb,
            $"Anti-corruption translator from upstream context {r.Upstream} into {r.Downstream}. "
            + "Implement it so this context only ever sees its own types.",
            string.Empty);
        sb.Append("interface ").Append(iface).Append(" {\n");

        var first = true;
        foreach (AclMapping m in r.AclMappings)
        {
            if (!first)
            {
                sb.Append('\n');
            }

            first = false;
            var upstreamType = typeMapper.QualifyTypeName(new TypeRef(m.UpstreamType, Qualifier: m.UpstreamContext));
            var localType = typeMapper.QualifyTypeName(new TypeRef(m.LocalType, Qualifier: m.LocalContext));
            var method = KotlinNaming.ToMemberName(
                "translate" + KotlinNaming.ToTypeName(m.UpstreamType) + "To" + KotlinNaming.ToTypeName(m.LocalType));

            WriteKdoc(sb, $"Translates the upstream {m.UpstreamType} into the local {m.LocalType}.", Indent);
            sb.Append(Indent).Append("fun ").Append(method).Append("(source: ").Append(upstreamType).Append("): ")
              .Append(localType).Append('\n');
        }

        sb.Append("}\n");
        return TypeFile(r.Downstream, iface, sb.ToString());
    }
}
