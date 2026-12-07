using System.Text;
using Koine.Compiler.Ast;

namespace Koine.Compiler;

/// <summary>
/// The aggregate/repository slice of <see cref="RustEmitter"/>. An aggregate's nested types are emitted
/// flat into the context module (handled by the dispatcher); this slice adds the aggregate root's
/// persistence-ignorant repository <c>trait</c> — the idiomatic Rust seam a hand-written adapter
/// implements. The trait exposes the fundamental <c>get</c> lookup keyed on the root's branded ID, the
/// configured mutating operations (default add→<c>save</c>/update/remove), and any declarative finders
/// (a list finder returns <c>Vec&lt;Root&gt;</c>, a single finder <c>Option&lt;Root&gt;</c>).
/// </summary>
public sealed partial class RustEmitter
{
    /// <summary>The mutating + query operations a repository exposes when none are listed.</summary>
    private static readonly IReadOnlyList<string> DefaultRepositoryOps =
        new[] { "getById", "add", "update", "remove" };

    private void EmitAggregateExtras(RustEmitContext emit, StringBuilder body, AggregateDecl agg, string context)
    {
        EntityDecl? root = agg.RootEntity();
        if (root is null)
        {
            return;
        }

        var typeMapper = new RustTypeMapper(emit.Index, context, _options);
        var rootName = RustNaming.ToPascalCase(root.Name);
        var idType = RustNaming.ToPascalCase(root.IdentityName);
        IReadOnlyList<string> ops = agg.Repository?.Operations ?? DefaultRepositoryOps;
        IReadOnlyList<FinderDecl> finders = agg.Repository?.Finders ?? Array.Empty<FinderDecl>();

        body.Append('\n');
        body.Append("impl crate::koine_runtime::AggregateRoot for ").Append(rootName).Append(" {\n");
        body.Append(Indent).Append("type Id = ").Append(idType).Append(";\n");
        body.Append(Indent).Append("fn id(&self) -> &").Append(idType).Append(" {\n");
        body.Append(Indent).Append(Indent).Append(rootName).Append("::id(self)\n");
        body.Append(Indent).Append("}\n");
        body.Append("}\n");

        body.Append('\n');
        body.Append("/// Persistence-ignorant repository contract for the `").Append(rootName).Append("` aggregate root.\n");
        body.Append("pub trait ").Append(rootName).Append("Repository {\n");

        var first = true;
        void Gap()
        {
            if (!first)
            {
                body.Append('\n');
            }
            first = false;
        }

        if (ops.Contains("getById"))
        {
            Gap();
            body.Append(Indent).Append("/// Loads the aggregate by its identity, if present.\n");
            body.Append(Indent).Append("fn get(&self, id: &").Append(idType).Append(") -> Option<").Append(rootName).Append(">;\n");
        }

        if (ops.Contains("add"))
        {
            Gap();
            body.Append(Indent).Append("/// Persists a new aggregate.\n");
            body.Append(Indent).Append("fn save(&mut self, aggregate: ").Append(rootName).Append(");\n");
        }

        if (ops.Contains("update"))
        {
            Gap();
            if (agg.IsVersioned)
            {
                body.Append(Indent).Append("/// Persists changes, enforcing the aggregate's expected version: an adapter calls\n");
                body.Append(Indent).Append("/// `stored.check_version(expected_version)?` and returns `DomainError::ConcurrencyConflict` on a stale write.\n");
                body.Append(Indent).Append("fn update(&mut self, aggregate: ").Append(rootName)
                    .Append(", expected_version: u64) -> Result<(), DomainError>;\n");
            }
            else
            {
                body.Append(Indent).Append("/// Persists changes to an existing aggregate.\n");
                body.Append(Indent).Append("fn update(&mut self, aggregate: ").Append(rootName).Append(");\n");
            }
        }

        if (ops.Contains("remove"))
        {
            Gap();
            if (agg.IsVersioned)
            {
                body.Append(Indent).Append("/// Removes the aggregate with the given identity, enforcing its expected version.\n");
                body.Append(Indent).Append("fn remove(&mut self, id: &").Append(idType)
                    .Append(", expected_version: u64) -> Result<(), DomainError>;\n");
            }
            else
            {
                body.Append(Indent).Append("/// Removes the aggregate with the given identity.\n");
                body.Append(Indent).Append("fn remove(&mut self, id: &").Append(idType).Append(");\n");
            }
        }

        foreach (FinderDecl finder in finders)
        {
            Gap();
            var isList = finder.ResultType.Name == ModelIndex.ListTypeName;
            var ret = isList ? $"Vec<{rootName}>" : $"Option<{rootName}>";
            var method = RustNaming.Field(finder.Name);
            var paramList = string.Join(", ", finder.Parameters.Select(p =>
                RustNaming.Field(p.Name) + ": " + RepoParamType(p.Type, typeMapper)));
            var sep = paramList.Length > 0 ? ", " : string.Empty;
            body.Append(Indent).Append("fn ").Append(method).Append("(&self").Append(sep).Append(paramList)
                .Append(") -> ").Append(ret).Append(";\n");
        }

        body.Append("}\n");
    }

    /// <summary>
    /// Emits the per-context <c>UnitOfWork</c> trait (C# <c>IUnitOfWork</c>): the transactional boundary
    /// over this context's aggregate repositories. One associated repository type + accessor per
    /// aggregate root, and a <c>commit</c> that persists the work as one unit. Skipped when the
    /// context has no aggregate with a resolvable root.
    /// </summary>
    private static void EmitUnitOfWork(StringBuilder body, ContextNode ctx)
    {
        List<string> roots = ctx.Types.OfType<AggregateDecl>()
            .Select(a => a.RootEntity())
            .OfType<EntityDecl>()
            .Select(r => RustNaming.ToPascalCase(r.Name))
            .Distinct(StringComparer.Ordinal)
            .ToList();
        if (roots.Count == 0)
        {
            return;
        }

        body.Append('\n');
        body.Append("/// Transactional boundary over this context's aggregate repositories.\n");
        body.Append("pub trait UnitOfWork {\n");
        foreach (var root in roots)
        {
            body.Append(Indent).Append("type ").Append(root).Append("Repo: ").Append(root).Append("Repository;\n");
        }

        foreach (var root in roots)
        {
            body.Append('\n');
            body.Append(Indent).Append("/// The `").Append(root).Append("` repository taking part in this unit of work.\n");
            body.Append(Indent).Append("fn ").Append(RustNaming.ToSnakeCase(root)).Append("_repository(&mut self) -> &mut Self::")
                .Append(root).Append("Repo;\n");
        }

        body.Append('\n');
        body.Append(Indent).Append("/// Persists every pending change as one unit.\n");
        body.Append(Indent).Append("fn commit(&mut self) -> Result<(), DomainError>;\n");
        body.Append("}\n");
    }

    /// <summary>A finder parameter type: by value for Copy types, by shared reference otherwise.</summary>
    private static string RepoParamType(TypeRef type, RustTypeMapper typeMapper) =>
        typeMapper.IsCopy(type) ? typeMapper.Map(type) : "&" + typeMapper.Map(type);
}
