using System.Text;
using Koine.Compiler.Ast;

namespace Koine.Compiler;

/// <summary>
/// The events/CQRS slice of <see cref="RustEmitter"/>. A Koine <c>event</c> (and cross-boundary
/// <c>integration event</c>) emits as a plain data struct with public fields plus a <c>new</c>
/// constructor — events carry no invariants, so public fields are the idiomatic shape. All of a
/// context's events are additionally collected into a single <c>DomainEvent</c> enum (one variant per
/// event) so a handler can hold a <c>Vec&lt;DomainEvent&gt;</c> and <c>match</c> them exhaustively.
/// <para>
/// Smart enums (Task 4) already emit as data-free Rust <c>enum</c>s whose associated-data accessors are
/// exhaustive <c>match</c>es with no <c>_</c> catch-all, so adding a variant is a downstream compile
/// error — the idiomatic <c>Match</c>/<c>Switch</c>/<c>Try*</c> shape. Event <c>emit</c> wiring,
/// factories, queries, and read models are a later phase (this is the tactical core).
/// </para>
/// </summary>
public sealed partial class RustEmitter
{
    private void EmitEvent(StringBuilder body, RustEmitContext emit, string context, string name, string? doc, IReadOnlyList<Member> members, string? deprecated = null)
    {
        var typeMapper = new RustTypeMapper(emit.Index, context, _options);
        var typeName = RustNaming.ToPascalCase(name);

        // A derived member is a computed method, never a stored field (#1899) -- a stored snapshot could
        // go stale against its inputs and breaks the positional `new(..)` the entity slice emits.
        var allMembers = members;
        var memberNames = new HashSet<string>(members.Select(m => m.Name), StringComparer.Ordinal);
        var derived = members.Where(m => MemberAnalysis.IsDerived(m, memberNames)).ToList();
        members = members.Where(m => !MemberAnalysis.IsDerived(m, memberNames)).ToList();

        WriteDoc(body, doc, string.Empty);
        WriteDeprecated(body, deprecated, string.Empty);
        body.Append("#[derive(Debug, Clone, PartialEq)]\n");
        body.Append("pub struct ").Append(typeName).Append(" {\n");
        foreach (Member m in members)
        {
            WriteDoc(body, m.Doc, Indent);
            body.Append(Indent).Append("pub ").Append(RustNaming.Field(m.Name)).Append(": ").Append(typeMapper.Map(m.Type)).Append(",\n");
        }
        body.Append("}\n\n");

        var ctorParams = string.Join(", ", members.Select(m => RustNaming.Field(m.Name) + ": " + typeMapper.Map(m.Type)));
        body.Append("impl ").Append(typeName).Append(" {\n");
        body.Append(Indent).Append("pub fn new(").Append(ctorParams).Append(") -> Self {\n");
        body.Append(Indent).Append(Indent).Append(typeName).Append(" {\n");
        foreach (Member m in members)
        {
            body.Append(Indent).Append(Indent).Append(Indent).Append(RustNaming.Field(m.Name)).Append(",\n");
        }
        body.Append(Indent).Append(Indent).Append("}\n");
        body.Append(Indent).Append("}\n");
        if (derived.Count > 0)
        {
            var translator = new RustExpressionTranslator(emit.Index, allMembers, emit.EnumMemberToType, emit.EnumVariants, typeMapper, context);
            foreach (Member m in derived)
            {
                body.Append('\n');
                WriteDerived(body, m, translator, typeMapper);
            }
        }

        body.Append("}\n");
    }

    /// <summary>
    /// Emits the context-wide <c>DomainEvent</c> enum collecting every event/integration-event of the
    /// context as a variant, so a handler can hold and exhaustively <c>match</c> a
    /// <c>Vec&lt;DomainEvent&gt;</c>. Emits nothing when the context declares no events.
    /// </summary>
    private void EmitDomainEventEnum(StringBuilder body, ContextNode ctx)
    {
        var events = ctx.AllTypeDecls()
            .Where(t => t is EventDecl or IntegrationEventDecl)
            .Select(t => RustNaming.ToPascalCase(t.Name))
            .Distinct(StringComparer.Ordinal)
            .OrderBy(n => n, StringComparer.Ordinal)
            .ToList();
        if (events.Count == 0)
        {
            return;
        }

        body.Append('\n');
        body.Append("/// Every domain event this context can raise — a `Vec`-friendly, exhaustively matchable enum.\n");
        body.Append("#[derive(Debug, Clone, PartialEq)]\n");
        body.Append("pub enum DomainEvent {\n");
        foreach (var ev in events)
        {
            body.Append(Indent).Append(ev).Append('(').Append(ev).Append("),\n");
        }
        body.Append("}\n");
    }

    /// <summary>
    /// Emits a read model (R12.3) as a flat projection struct plus a <c>from_&lt;source&gt;</c> associated
    /// function that projects a borrowed source aggregate/entity into it. A direct field copies the
    /// like-named source member through its accessor (owned: a String via <c>to_string</c>, another value
    /// via <c>clone</c>, a Copy scalar/enum verbatim); a derived field projects its expression over the source.
    /// </summary>
    private void EmitReadModel(StringBuilder body, RustEmitContext emit, ReadModelDecl rm, string context)
    {
        var typeMapper = new RustTypeMapper(emit.Index, context, _options);
        var name = RustNaming.ToPascalCase(rm.Name);
        // The source may be owned by another bounded context (the validator resolves it locally then
        // globally), so qualify it as `crate::<module>::<Source>` when foreign.
        var sourceName = typeMapper.QualifyTypeName(rm.SourceType);
        IReadOnlyList<Member> sourceMembers = ReadModelSourceMembers(context, rm.SourceType, emit.Index);
        var byName = new Dictionary<string, Member>(StringComparer.Ordinal);
        foreach (Member m in sourceMembers)
        {
            byName.TryAdd(m.Name, m);
        }

        // A DIRECT field's type is declared on the SOURCE type, which may live in a different bounded
        // context than this read model (R12.3 cross-context projection). Classifying/mapping it against
        // THIS read model's own context would resolve a bare reference against a same-named-but-
        // differently-kinded sibling type declared locally here instead of the source's own declaration
        // — so direct fields pass the SOURCE's own owning context as `typeMapper`'s `referencingContext`
        // override (#1638). This does NOT change which module the mapped type qualifies INTO (still
        // `typeMapper`'s own `context` — the file actually being written) — only which context a bare
        // reference resolves AGAINST. A derived field's own declared type (`f.Type`, below) IS this read
        // model's own, so it keeps the default (no override).
        var sourceContext = emit.Index.ResolveOwner(rm.SourceType, context).Owner ?? context;

        // A derived field projects an expression over the borrowed `src`, every member through its accessor.
        var translator = new RustExpressionTranslator(
            emit.Index, sourceMembers, emit.EnumMemberToType, emit.EnumVariants, typeMapper, context,
            memberReceiver: "src", membersAsAccessors: true);

        var fields = new List<(string Field, string RustType, string Rhs)>();
        foreach (ReadModelField f in rm.Fields)
        {
            string rhs;
            TypeRef fieldType;
            string? fieldReferencingContext;
            if (f.Projection is null)
            {
                // Direct: copy the like-named source member through its accessor, owned for storage.
                fieldType = byName.TryGetValue(f.Name, out Member? sm) ? sm.Type : new TypeRef("String");
                fieldReferencingContext = sourceContext;
                rhs = OwnAccess("src." + RustNaming.Field(f.Name) + "()", fieldType, typeMapper, fieldReferencingContext);
            }
            else
            {
                fieldType = f.Type!;
                fieldReferencingContext = null;
                var expectedEnum = emit.Index.Classify(context, fieldType.Name) == TypeKind.Enum ? fieldType.Name : null;
                var rendered = RustExpressionTranslator.StripOuterParens(translator.Translate(f.Projection, expectedEnum));
                var bodyType = translator.InferType(f.Projection);
                rhs = OwnDerived(rendered, fieldType, bodyType, typeMapper);
            }

            fields.Add((RustNaming.Field(f.Name), typeMapper.Map(fieldType, fieldReferencingContext), rhs));
        }

        WriteDoc(body, rm.Doc, string.Empty);
        WriteDeprecated(body, rm.Deprecated, string.Empty);
        body.Append("#[derive(Debug, Clone, PartialEq)]\n");
        body.Append("pub struct ").Append(name).Append(" {\n");
        foreach (var f in fields)
        {
            body.Append(Indent).Append("pub ").Append(f.Field).Append(": ").Append(f.RustType).Append(",\n");
        }

        body.Append("}\n\n");

        body.Append("impl ").Append(name).Append(" {\n");
        body.Append(Indent).Append("/// Projects a `").Append(sourceName).Append("` into a `").Append(name).Append("`.\n");
        body.Append(Indent).Append("pub fn from_").Append(RustNaming.ToSnakeCase(rm.SourceType))
            .Append("(src: &").Append(sourceName).Append(") -> Self {\n");
        body.Append(Indent).Append(Indent).Append("Self {\n");
        foreach (var f in fields)
        {
            body.Append(Indent).Append(Indent).Append(Indent).Append(f.Field).Append(": ").Append(f.Rhs).Append(",\n");
        }

        body.Append(Indent).Append(Indent).Append("}\n");
        body.Append(Indent).Append("}\n");
        body.Append("}\n");
    }

    /// <summary>
    /// Owns a direct accessor result: a String via <c>to_string</c>, another non-Copy value via
    /// <c>clone</c>, a Copy value verbatim. <paramref name="referencingContext"/> overrides
    /// <paramref name="typeMapper"/>'s resolution frame for a bare <paramref name="type"/> declared in a
    /// different context than the mapper's own — see <see cref="RustTypeMapper.Map"/>'s doc (#1638).
    /// </summary>
    private static string OwnAccess(string access, TypeRef type, RustTypeMapper typeMapper, string? referencingContext = null) =>
        typeMapper.IsCopy(type, referencingContext) ? access
        : type is { Name: "String", IsOptional: false } ? access + ".to_string()"
        : access + ".clone()";

    /// <summary>
    /// Owns a derived projection expression (wrapped so the suffix binds the whole expression). When the
    /// projection's own inferred <paramref name="bodyType"/> is itself optional (e.g. a bare reference to
    /// another optional-declared source member), its accessor already returns a reference to an
    /// <c>Option&lt;...&gt;</c> regardless of the underlying type's Copy-ness, so it's always owned via
    /// <c>.clone()</c> — <c>.to_string()</c> would not type-check against <c>&amp;Option&lt;String&gt;</c>.
    /// When the body's own underlying numeric type is itself mismatched against the field's underlying
    /// declared type, <see cref="OptionBodyNumericCoercionMap"/>'s <c>.map(...)</c> suffix is appended
    /// after the clone (#1495, mirroring <c>WriteDerived</c>'s bare-body branch, #1487) —
    /// <see cref="NumericCoercionWrap"/>'s bare call-wrap form can never apply here since
    /// <paramref name="bodyType"/> is already known optional by this branch's own condition. Otherwise,
    /// when <paramref name="bodyType"/>'s inferred numeric type
    /// differs from the field's underlying declared type, the rendered expression is wrapped via
    /// <see cref="NumericCoercionWrap"/> (#961's <c>WriteDerived</c> precedent) — the wrapped value is
    /// always a <c>Copy</c> primitive, so this takes precedence over the String/Copy/clone ownership
    /// decisions below (#1378, the read-model dual of #961's gap). Composed directly here, mirroring
    /// <see cref="CoercedDefaultValue"/> and <see cref="WriteDerived"/>'s bare-body branch rather than
    /// routed through the <see cref="CoerceNumericBody"/> dispatcher (#1491): that dispatcher also probes
    /// <see cref="OptionBodyNumericCoercionMap"/>, which requires an optional <paramref name="bodyType"/> —
    /// already excluded by the branch above — so it could never fire at this call site.
    /// Otherwise, a non-optional String body (a bare accessor returning <c>&amp;str</c>, a <c>.trim()</c>
    /// chain, a concatenation, ...) is owned via <c>.to_string()</c> — safe whether the rendered
    /// expression is a borrowed <c>&amp;str</c> or an already-owned <c>String</c> (#1332's
    /// <c>WriteDerived</c> fix, generalized here to <c>OwnDerived</c>, its read-model dual, beyond just
    /// the <c>.trim()</c> shape since a read-model projection's body isn't restricted to it). Any other
    /// non-Copy body is <c>.clone()</c>d out of its accessor reference. Gated on <paramref name="bodyType"/>
    /// (falling back to the field's underlying, non-optional declared type via the shared
    /// <see cref="UnderlyingType"/> helper (#1350) when inference can't determine it) — not
    /// <paramref name="type"/> directly, which would misclassify an optional-declared field whose body is
    /// a non-optional bare String. <c>Some(...)</c>-wraps the owned result when <paramref name="type"/> is
    /// optional and <paramref name="bodyType"/> is non-optional — mirroring <see cref="SomeWrapIfNeeded"/>
    /// (#1329) — so an always-present projected value still reaches the declared
    /// <c>Option&lt;...&gt;</c> accessor shape.
    /// </summary>
    private static string OwnDerived(string rendered, TypeRef type, TypeRef? bodyType, RustTypeMapper typeMapper)
    {
        var underlyingType = UnderlyingType(type);

        string owned;
        if (bodyType is { IsOptional: true })
        {
            owned = "(" + rendered + ").clone()";
            if (OptionBodyNumericCoercionMap(underlyingType, bodyType) is { } mapWrap)
            {
                owned += $".map({mapWrap})";
            }
        }
        else if (NumericCoercionWrap(underlyingType, bodyType) is { } wrap)
        {
            owned = $"{wrap}({rendered})";
        }
        else if (typeMapper.IsCopy(underlyingType))
        {
            owned = rendered;
        }
        else
        {
            var isString = (bodyType ?? underlyingType) is { Name: "String" };
            owned = isString ? "(" + rendered + ").to_string()" : "(" + rendered + ").clone()";
        }

        return SomeWrapIfNeeded(owned, type, bodyType);
    }

    /// <summary>The members a read model projects from (an entity adds the synthetic <c>id</c> unless it declares its own).</summary>
    private static IReadOnlyList<Member> ReadModelSourceMembers(string context, string sourceType, ModelIndex index)
    {
        if (!index.TryGetDeclIn(context, sourceType, out TypeDecl decl) && !index.TryGetDecl(sourceType, out decl))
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

    /// <summary>
    /// Emits a query object (R12.4) as a DTO struct carrying its typed criteria plus a <c>new</c>
    /// constructor. The result type lives in the doc comment; dispatch is the application layer's concern.
    /// </summary>
    private void EmitQuery(StringBuilder body, RustEmitContext emit, QueryDecl q, string context)
    {
        var typeMapper = new RustTypeMapper(emit.Index, context, _options);
        var name = RustNaming.ToPascalCase(q.Name);
        var resultType = typeMapper.Map(q.ResultType);

        WriteDoc(body, q.Doc ?? $"Query criteria returning `{resultType}`.", string.Empty);
        WriteDeprecated(body, q.Deprecated, string.Empty);
        body.Append("#[derive(Debug, Clone, PartialEq)]\n");
        body.Append("pub struct ").Append(name).Append(" {\n");
        foreach (Param p in q.Criteria)
        {
            body.Append(Indent).Append("pub ").Append(RustNaming.Field(p.Name)).Append(": ").Append(typeMapper.Map(p.Type)).Append(",\n");
        }

        body.Append("}\n\n");

        var ctorParams = string.Join(", ", q.Criteria.Select(p => RustNaming.Field(p.Name) + ": " + typeMapper.Map(p.Type)));
        body.Append("impl ").Append(name).Append(" {\n");
        body.Append(Indent).Append("pub fn new(").Append(ctorParams).Append(") -> Self {\n");
        body.Append(Indent).Append(Indent).Append("Self {\n");
        foreach (Param p in q.Criteria)
        {
            body.Append(Indent).Append(Indent).Append(Indent).Append(RustNaming.Field(p.Name)).Append(",\n");
        }

        body.Append(Indent).Append(Indent).Append("}\n");
        body.Append(Indent).Append("}\n");
        body.Append("}\n");

        // The handler seam: `<Query>Handler` is any `QueryHandler<Query>` whose output is the declared
        // result type (the C# `IQueryHandler<TQuery, TResult>`), so an adapter implements one runtime trait
        // and gets a named, result-typed bound for free via the blanket impl.
        var handlerBound = $"crate::koine_runtime::QueryHandler<{name}, Output = {resultType}>";
        body.Append('\n');
        body.Append("/// Handler seam for `").Append(name).Append("`: implement `QueryHandler<").Append(name).Append(">` with `Output = ")
            .Append(resultType).Append("`.\n");
        body.Append("pub trait ").Append(name).Append("Handler: ").Append(handlerBound).Append(" {}\n");
        body.Append("impl<T: ").Append(handlerBound).Append("> ").Append(name).Append("Handler for T {}\n");
    }
}
