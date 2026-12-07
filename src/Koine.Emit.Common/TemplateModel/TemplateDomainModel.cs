using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The read-only, target-agnostic view of a model that a template-pack emit target renders (issue
/// #1938, ADR 0030). It is a projection of <see cref="SemanticModel"/>: it describes the domain
/// (names, types, cardinality, doc comments, the DDD stereotype), never a target's conventions. Naming
/// conventions are template filters (<c>snake</c>, <c>pascal</c>, …), not properties here.
/// <para>
/// This is the public contract template authors program against. v1 covers structure only:
/// aggregates, entities, value objects, events and enums. Behaviour bodies are out of scope.
/// </para>
/// </summary>
public sealed record TemplateDomainModel(IReadOnlyList<TemplateContext> Contexts)
{
    /// <summary>
    /// Project <paramref name="semantic"/> into the view model. Ordering follows declaration order,
    /// so the same model always yields the same view (no hash-ordered iteration).
    /// </summary>
    public static TemplateDomainModel Project(SemanticModel semantic) =>
        new([.. semantic.Model.Contexts.Select(ProjectContext)]);

    private static TemplateContext ProjectContext(ContextNode context)
    {
        List<TemplateType> aggregates = [], entities = [], valueObjects = [], events = [], enums = [];

        void Visit(TypeDecl decl, string? rootName)
        {
            switch (decl)
            {
                case AggregateDecl agg:
                    EntityDecl? root = agg.Types.OfType<EntityDecl>().FirstOrDefault(e => e.Name == agg.RootName);
                    aggregates.Add(new TemplateType(
                        agg.Name, DddKind.Aggregate, agg.Doc ?? root?.Doc, root is null ? [] : Fields(root.Members))
                    {
                        Root = agg.RootName,
                        Identity = root?.IdentityName,
                    });
                    foreach (TypeDecl inner in agg.Types)
                    {
                        Visit(inner, agg.RootName);
                    }

                    break;
                case EntityDecl entity when entity.Name != rootName:
                    entities.Add(new TemplateType(entity.Name, DddKind.Entity, entity.Doc, Fields(entity.Members))
                    {
                        Identity = entity.IdentityName,
                    });
                    break;
                case ValueObjectDecl vo:
                    valueObjects.Add(new TemplateType(vo.Name, DddKind.Value, vo.Doc, Fields(vo.Members)));
                    break;
                case EventDecl ev:
                    events.Add(new TemplateType(ev.Name, DddKind.Event, ev.Doc, Fields(ev.Members)));
                    break;
                case EnumDecl en:
                    enums.Add(new TemplateType(en.Name, DddKind.Enum, en.Doc, []) { Values = en.MemberNames });
                    break;
            }
        }

        foreach (TypeDecl decl in context.Types)
        {
            Visit(decl, rootName: null);
        }

        return new TemplateContext(context.Name, aggregates, entities, valueObjects, events, enums);
    }

    private static IReadOnlyList<TemplateField> Fields(IReadOnlyList<Member> members) =>
        [.. members.Select(m => new TemplateField(
            m.Name,
            IsCollection(m.Type) ? Spell(m.Type.Element!) : Spell(m.Type),
            m.Type.IsOptional,
            IsCollection(m.Type),
            m.Doc)
        {
            IsDerived = MemberAnalysis.IsDerived(m, members.Select(x => x.Name)),
        })];

    // Only a list or a set is a collection; a map or a `Range<T>` keeps its full spelling.
    private static bool IsCollection(TypeRef type) =>
        type.Element is not null && type.Name is ModelIndex.ListTypeName or ModelIndex.SetTypeName;

    // The Koine spelling of a type: `Money`, `Map<String, Int>`. Optionality is reported separately.
    private static string Spell(TypeRef type) =>
        (type.Qualifier is { } q ? q + "." : "") + type.Name
        + (type.Element is null ? "" : "<" + Spell(type.Element) + (type.Value is null ? "" : ", " + Spell(type.Value)) + ">");
}

/// <summary>One bounded context's types, grouped by DDD stereotype, each list in declaration order.</summary>
public sealed record TemplateContext(
    string Name,
    IReadOnlyList<TemplateType> Aggregates,
    IReadOnlyList<TemplateType> Entities,
    IReadOnlyList<TemplateType> ValueObjects,
    IReadOnlyList<TemplateType> Events,
    IReadOnlyList<TemplateType> Enums);

/// <summary>
/// One domain type. <see cref="Kind"/> is the DDD stereotype slug stamped on
/// <see cref="EmittedFile.Kind"/>: <c>aggregate</c>, <c>entity</c>, <c>value</c>, <c>event</c> or
/// <c>enum</c>. An aggregate's <see cref="Fields"/> are its root entity's members.
/// </summary>
public sealed record TemplateType(string Name, string Kind, string? Doc, IReadOnlyList<TemplateField> Fields)
{
    /// <summary>The identity type of an entity or aggregate root (e.g. <c>OrderId</c>); otherwise null.</summary>
    public string? Identity { get; init; }

    /// <summary>The root entity's name, for an aggregate; otherwise null.</summary>
    public string? Root { get; init; }

    /// <summary>An enum's member names, in declaration order; empty for every other kind.</summary>
    public IReadOnlyList<string> Values { get; init; } = [];
}

/// <summary>
/// One field. <see cref="TypeName"/> is the Koine type spelling; for a collection it is the
/// element type and <see cref="IsCollection"/> is true. A map or a range is not a collection here and
/// keeps its full spelling (<c>Map&lt;K, V&gt;</c>, <c>Range&lt;Instant&gt;</c>).
/// </summary>
public sealed record TemplateField(string Name, string TypeName, bool IsOptional, bool IsCollection, string? Doc)
{
    /// <summary>True when the field is computed from other fields rather than stored.</summary>
    public bool IsDerived { get; init; }
}
