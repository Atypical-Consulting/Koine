using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The application / CQRS read side of <see cref="KotlinEmitter"/> (Phase 2, issue #1104) — the Kotlin port
/// of <c>JavaEmitter.Cqrs.cs</c>'s read-model/query half:
/// <list type="bullet">
///   <item>a <c>readmodel</c> (R12.3) as an immutable <c>data class</c> of the projected fields plus a
///   <c>companion object { fun from(src: Src) }</c> projection;</item>
///   <item>a <c>query</c> (R12.4) as a criteria <c>data class</c> (a <c>data object</c> when it has no
///   criteria — a data class needs at least one component) plus a <c>fun interface &lt;Q&gt;Handler</c>
///   specializing the shared <c>koine.runtime.QueryHandler&lt;Q, R&gt;</c> seam.</item>
/// </list>
/// </summary>
public sealed partial class KotlinEmitter
{
    /// <summary>
    /// Emits a read model: a <c>data class</c> of the projected fields plus a companion <c>from(src)</c>
    /// projection. A direct field copies the like-named source member (<c>src.field</c> — entities and value
    /// objects both expose Kotlin properties); a derived field translates its projection rooted at <c>src</c>
    /// and is reconciled against its own declared type (an Int projection into a Decimal field widens).
    /// </summary>
    private EmittedFile EmitReadModel(KotlinEmitContext emit, string context, ReadModelDecl rm)
    {
        var typeMapper = new KotlinTypeMapper(emit.Index, context, PackageFor);
        var translator = new KotlinExpressionTranslator(
            emit.Index, ReadModelSourceMembers(context, rm.SourceType, emit.Index), typeMapper,
            context: context, memberReceiver: "src", enumMemberToType: emit.EnumMemberToType);

        // The source type may live in a different bounded context (R12.3 cross-context projection): a direct
        // field's bare type name is qualified against the source's own home (#1702/#1638).
        var sourceContext = emit.Index.ResolveOwner(rm.SourceType, context).Owner ?? context;

        var name = KotlinNaming.ToTypeName(rm.Name);
        var sourceName = typeMapper.QualifyTypeName(new TypeRef(rm.SourceType, Qualifier: sourceContext));

        var fields = new List<(string Name, string Type, string Rhs)>();
        foreach (ReadModelField f in rm.Fields)
        {
            var member = KotlinNaming.ToMemberName(f.Name);
            if (f.Projection is null)
            {
                var type = emit.Index.TryGetMemberType(context, rm.SourceType, f.Name, out TypeRef t)
                    ? typeMapper.Map(QualifyAgainstSource(t, emit.Index, sourceContext, context))
                    : "Any";
                fields.Add((member, type, "src." + member));
            }
            else
            {
                var expectedEnum = emit.Index.Classify(f.Type!.Qualifier ?? context, f.Type!.Name) == TypeKind.Enum
                    ? f.Type!.Name
                    : null;
                var rhs = translator.TranslateReconciled(
                    f.Projection, KotlinExpressionTranslator.NameMode.Property, expectedEnum, f.Type!);
                fields.Add((member, typeMapper.Map(f.Type!), rhs));
            }
        }

        var sb = new StringBuilder();
        WriteKdoc(sb, rm.Doc, string.Empty);

        // A field-less read model (the grammar allows it) cannot be a `data class` — Kotlin requires at least
        // one constructor parameter — so, like a criteria-less query, it is a `data object` whose projection
        // returns the singleton.
        if (fields.Count == 0)
        {
            sb.Append("data object ").Append(name).Append(" {\n");
            WriteKdoc(sb, "Projects [" + sourceName + "] to [" + name + "].", Indent);
            sb.Append(Indent).Append("fun from(@Suppress(\"UNUSED_PARAMETER\") src: ").Append(sourceName).Append("): ")
              .Append(name).Append(" = ").Append(name).Append('\n');
            sb.Append("}\n");
            return TypeFile(context, name, sb.ToString());
        }

        sb.Append("data class ").Append(name).Append("(\n");
        foreach (var f in fields)
        {
            sb.Append(Indent).Append("val ").Append(f.Name).Append(": ").Append(f.Type).Append(",\n");
        }

        sb.Append(") {\n");
        sb.Append(Indent).Append("companion object {\n");
        WriteKdoc(sb, "Projects [" + sourceName + "] to [" + name + "].", Indent + Indent);
        sb.Append(Indent).Append(Indent).Append("fun from(src: ").Append(sourceName).Append("): ").Append(name)
          .Append(" = ").Append(name).Append("(\n");
        foreach (var f in fields)
        {
            sb.Append(Indent).Append(Indent).Append(Indent).Append(f.Rhs).Append(",\n");
        }

        sb.Append(Indent).Append(Indent).Append(")\n");
        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");

        return TypeFile(context, name, sb.ToString());
    }

    // #1725: private copy of JavaEmitter.QualifyAgainstSource (itself a port of the C# emitter's) — fold into a
    // shared Koine.Emit.Common helper when #1725 lands.
    /// <summary>
    /// Force-qualifies any bare simple name inside a read-model direct field's type to the SOURCE type's
    /// owning context, so a same-named type in the emitting context cannot shadow it. Recurses into
    /// List/Set/Map element/value types; an already-explicit qualifier is left untouched.
    /// </summary>
    private static TypeRef QualifyAgainstSource(TypeRef type, ModelIndex index, string sourceContext, string emittingContext)
    {
        TypeRef? element = type.Element is { } e ? QualifyAgainstSource(e, index, sourceContext, emittingContext) : null;
        TypeRef? value = type.Value is { } v ? QualifyAgainstSource(v, index, sourceContext, emittingContext) : null;
        TypeRef rewritten = ReferenceEquals(element, type.Element) && ReferenceEquals(value, type.Value)
            ? type
            : type with { Element = element, Value = value };

        if (rewritten.Qualifier is null
            && index.ResolveOwner(rewritten.Name, sourceContext) is { Owner: { } owner } && owner != emittingContext)
        {
            return rewritten with { Qualifier = owner };
        }

        return rewritten;
    }

    // #1725: private copy of JavaEmitter.ReadModelSourceMembers — fold into a shared helper when #1725 lands.
    /// <summary>The members a read model projects from; an entity adds its synthetic <c>id</c> unless it declares one.</summary>
    private static IReadOnlyList<Member> ReadModelSourceMembers(string context, string sourceType, ModelIndex index)
    {
        if (!index.TryGetDecl(context, sourceType, out TypeDecl decl))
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

    /// <summary>
    /// Emits a query object: a criteria <c>data class</c>, or a <c>data object</c> when it has no criteria.
    /// Its <c>&lt;Q&gt;Handler</c> seam is emitted separately by <see cref="EmitQueryHandler"/>.
    /// </summary>
    private EmittedFile EmitQuery(KotlinEmitContext emit, string context, QueryDecl q)
    {
        var typeMapper = new KotlinTypeMapper(emit.Index, context, PackageFor);
        var name = KotlinNaming.ToTypeName(q.Name);

        var sb = new StringBuilder();
        WriteKdoc(sb, q.Doc ?? $"Query returning `{typeMapper.Map(q.ResultType)}`; handled by [{name}Handler].", string.Empty);
        if (q.Criteria.Count == 0)
        {
            sb.Append("data object ").Append(name).Append('\n');
        }
        else
        {
            sb.Append("data class ").Append(name).Append("(\n");
            foreach (var p in q.Criteria)
            {
                sb.Append(Indent).Append("val ").Append(KotlinNaming.ToMemberName(p.Name)).Append(": ")
                  .Append(typeMapper.Map(p.Type)).Append(",\n");
            }

            sb.Append(")\n");
        }

        return TypeFile(context, name, sb.ToString());
    }

    /// <summary>
    /// Emits a query's <c>&lt;Q&gt;Handler</c> seam: a <c>fun interface</c> specializing the shared
    /// <c>koine.runtime.QueryHandler&lt;Q, R&gt;</c>, so the consumer implements one named contract per query
    /// (and can do so with a SAM lambda).
    /// </summary>
    private EmittedFile EmitQueryHandler(KotlinEmitContext emit, string context, QueryDecl q)
    {
        var typeMapper = new KotlinTypeMapper(emit.Index, context, PackageFor);
        var name = KotlinNaming.ToTypeName(q.Name);
        var handlerName = name + "Handler";
        var resultType = typeMapper.Map(q.ResultType);

        var sb = new StringBuilder();
        WriteKdoc(sb, "Handles [" + name + "], returning `" + resultType + "`.", string.Empty);
        sb.Append("fun interface ").Append(handlerName).Append(" : ").Append(KotlinRuntime.Package)
          .Append(".QueryHandler<").Append(name).Append(", ").Append(resultType).Append(">\n");

        return TypeFile(context, handlerName, sb.ToString());
    }

    /// <summary>True when the model declares any query object — gates the shared <c>QueryHandler</c> runtime seam.</summary>
    private static bool HasQueries(KoineModel model) =>
        model.Contexts.SelectMany(c => c.AllTypeDecls()).OfType<QueryDecl>().Any();

    /// <summary>
    /// Emits a <c>service</c> (R10.2 / R12.2) as one Kotlin <c>interface</c>, the port of the Java
    /// emitter's <c>EmitService</c>: pure domain operations first — a bodied one as a member with an
    /// expression body (<c>fun op(p: T): R = …</c>, a Kotlin interface default), a bodyless one as an
    /// abstract seam — then the application use cases as <c>suspend fun</c>s, the stdlib-only Kotlin
    /// analogue of Java's <c>CompletableFuture</c> / C#'s <c>Task</c>. Returns <c>null</c> for a service
    /// declaring neither, so no empty interface is emitted.
    /// </summary>
    private EmittedFile? EmitService(KotlinEmitContext emit, string context, ServiceDecl svc)
    {
        if (svc.Operations.Count == 0 && svc.UseCases.Count == 0)
        {
            return null;
        }

        var typeMapper = new KotlinTypeMapper(emit.Index, context, PackageFor);
        var name = KotlinNaming.ToTypeName(svc.Name);

        var sb = new StringBuilder();
        WriteKdoc(sb, svc.Doc ?? $"The {name} service boundary.", string.Empty);
        sb.Append("interface ").Append(name).Append(" {\n");

        var first = true;
        foreach (OperationDecl op in svc.Operations)
        {
            if (!first)
            {
                sb.Append('\n');
            }

            first = false;
            WriteKdoc(sb, op.Doc, Indent);
            sb.Append(Indent).Append("fun ").Append(KotlinNaming.ToMemberName(op.Name)).Append('(')
              .Append(ParamList(op.Parameters, typeMapper)).Append("): ").Append(typeMapper.Map(op.ReturnType));
            if (op.Body is null)
            {
                sb.Append('\n');
                continue;
            }

            // A service has no members of its own: the identifier scope is exactly its parameters.
            var translator = new KotlinExpressionTranslator(
                emit.Index, Array.Empty<Member>(), typeMapper, context: context, enumMemberToType: emit.EnumMemberToType);
            foreach (Param p in op.Parameters)
            {
                translator.PushLocal(p.Name, p.Type);
            }

            var expectedEnum = emit.Index.Classify(op.ReturnType.Qualifier ?? context, op.ReturnType.Name) == TypeKind.Enum
                ? op.ReturnType.Name
                : null;
            sb.Append(" = ")
              .Append(translator.TranslateReconciled(op.Body, KotlinExpressionTranslator.NameMode.Parameter, expectedEnum, op.ReturnType))
              .Append('\n');
        }

        foreach (UseCaseDecl uc in svc.UseCases)
        {
            if (!first)
            {
                sb.Append('\n');
            }

            first = false;
            WriteKdoc(sb, uc.Doc, Indent);
            sb.Append(Indent).Append("suspend fun ").Append(KotlinNaming.ToMemberName(uc.Name)).Append('(')
              .Append(ParamList(uc.Parameters, typeMapper)).Append(')');
            if (uc.ReturnType is not null)
            {
                sb.Append(": ").Append(typeMapper.Map(uc.ReturnType));
            }

            sb.Append('\n');
        }

        sb.Append("}\n");
        return TypeFile(context, name, sb.ToString());
    }

    private static string ParamList(IEnumerable<Param> parameters, KotlinTypeMapper typeMapper) =>
        string.Join(", ", parameters.Select(p => KotlinNaming.ToMemberName(p.Name) + ": " + typeMapper.Map(p.Type)));
}
