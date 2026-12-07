using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The repository + unit-of-work slice of the opt-in PHP Infrastructure layer (<c>--layers infrastructure</c>, #2139):
/// concrete realizations of the <c>&lt;Root&gt;Repository</c> and <c>&lt;Context&gt;UnitOfWork</c> contracts the domain
/// layer already emits, the PHP port of <c>CSharpEmitter.Infrastructure.Repositories.cs</c> by way of the dependency-light
/// TypeScript/Java design. Each <c>InMemory&lt;Root&gt;Repository</c> persists through an injectable
/// <c>\Koine\Runtime\AggregateStore</c> (the runtime's zero-dependency <c>InMemoryStore</c> by default, keyed on the root's
/// id) and realizes every declarative finder as an in-memory query; the context's <c>UnitOfWork</c> defaults each
/// repository to its in-memory one. No ORM: a team swaps in a persistent store to productionize.
/// </summary>
public sealed partial class PhpEmitter
{
    /// <summary>A context gets the transactional outbox (#2140) when it publishes integration events and has infrastructure.</summary>
    private static bool UsesOutbox(ContextNode ctx) =>
        ctx.Publishes.Count > 0 && ctx.Types.OfType<AggregateDecl>().Any(a => a.RootEntity() is not null);

    /// <summary>
    /// Emits <c>InMemory&lt;Root&gt;Repository implements &lt;Root&gt;Repository</c>: <c>get</c>, <c>save</c> (add),
    /// <c>update</c> and <c>remove</c> as the repository configures them, and each finder as an in-memory query. A
    /// versioned root (whose entity carries <c>$version</c>) remembers the version it loaded or saved each aggregate at,
    /// so a stale <c>update</c>/<c>remove</c> throws <c>ConcurrencyConflictException</c> without the caller passing one.
    /// </summary>
    private EmittedFile EmitRepositoryImpl(string context, AggregateDecl agg, PhpTypeMapper typeMapper)
    {
        EntityDecl root = agg.RootEntity()!;
        var rootName = PhpNaming.ClassName(root.Name);
        var idType = PhpNaming.ClassName(root.IdentityName);
        var className = "InMemory" + rootName + "Repository";
        IReadOnlyList<string> ops = agg.Repository?.Operations ?? DefaultRepositoryOps;
        IReadOnlyList<FinderDecl> finders = agg.Repository?.Finders ?? Array.Empty<FinderDecl>();
        var rootProps = root.Members.Select(m => Prop(m.Name)).Append("id").ToHashSet(StringComparer.Ordinal);
        // The entity declares `$version` only when no domain member already takes the name (PhpEmitter.Entities).
        var versioned = agg.IsVersioned && !rootProps.Contains("version");
        var store = $"\\Koine\\Runtime\\AggregateStore<{idType}, {rootName}>";
        var i2 = Indent + Indent;

        var sb = new StringBuilder();
        WriteDoc(sb, $"Repository for the {rootName} aggregate root over an injectable AggregateStore; the default "
            + "in-memory store makes it runnable in tests, a persistent one backs it with a real datastore.", "");
        sb.Append("final class ").Append(className).Append(" implements ").Append(rootName).Append("Repository\n{\n");
        sb.Append(Indent).Append("/** @var ").Append(store).Append(" */\n");
        sb.Append(Indent).Append("private readonly \\Koine\\Runtime\\AggregateStore $store;\n");
        if (versioned)
        {
            sb.Append('\n');
            sb.Append(Indent).Append("/** @var \\WeakMap<").Append(rootName).Append(", int> the version each aggregate had when this repository loaded or saved it */\n");
            sb.Append(Indent).Append("private \\WeakMap $loadedVersions;\n");
        }

        sb.Append('\n');
        sb.Append(Indent).Append("/** @param ").Append(store).Append("|null $store */\n");
        sb.Append(Indent).Append("public function __construct(?\\Koine\\Runtime\\AggregateStore $store = null)\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(i2).Append("$this->store = $store ?? new \\Koine\\Runtime\\InMemoryStore(static fn (").Append(rootName)
          .Append(" $aggregate): ").Append(idType).Append(" => $aggregate->id);\n");
        if (versioned)
        {
            sb.Append(i2).Append("$this->loadedVersions = new \\WeakMap();\n");
        }

        sb.Append(Indent).Append("}\n");

        if (ops.Contains("getById"))
        {
            sb.Append('\n');
            sb.Append(Indent).Append("public function get(").Append(idType).Append(" $id): ?").Append(rootName).Append('\n');
            sb.Append(Indent).Append("{\n");
            if (versioned)
            {
                sb.Append(i2).Append("$found = $this->store->get($id);\n\n");
                sb.Append(i2).Append("return $found === null ? null : $this->track($found);\n");
            }
            else
            {
                sb.Append(i2).Append("return $this->store->get($id);\n");
            }

            sb.Append(Indent).Append("}\n");
        }

        foreach (var op in new[] { "add", "update", "remove" })
        {
            if (!ops.Contains(op))
            {
                continue;
            }

            sb.Append('\n');
            sb.Append(Indent).Append("public function ").Append(op == "add" ? "save" : PhpNaming.EscapeIdentifier(op))
              .Append('(').Append(rootName).Append(" $aggregate): void\n");
            sb.Append(Indent).Append("{\n");
            if (versioned && op != "add")
            {
                // Optimistic concurrency: the stored aggregate must still be at the version this repository last saw.
                sb.Append(i2).Append("$this->store->get($aggregate->id)?->assertVersion($this->loadedVersions[$aggregate] ?? $aggregate->version);\n");
                if (op == "update")
                {
                    sb.Append(i2).Append("$aggregate->version++;\n");
                    sb.Append(i2).Append("$this->store->update($this->track($aggregate));\n");
                }
                else
                {
                    sb.Append(i2).Append("$this->store->remove($aggregate);\n");
                    sb.Append(i2).Append("unset($this->loadedVersions[$aggregate]);\n");
                }
            }
            else
            {
                sb.Append(i2).Append("$this->store->").Append(op).Append('(')
                  .Append(versioned ? "$this->track($aggregate)" : "$aggregate").Append(");\n");
            }

            sb.Append(Indent).Append("}\n");
        }

        foreach (FinderDecl finder in finders)
        {
            WriteFinderImpl(sb, rootName, finder, rootProps, typeMapper, context, versioned);
        }

        if (versioned)
        {
            sb.Append('\n');
            sb.Append(Indent).Append("private function track(").Append(rootName).Append(" $aggregate): ").Append(rootName).Append('\n');
            sb.Append(Indent).Append("{\n");
            sb.Append(i2).Append("$this->loadedVersions[$aggregate] = $aggregate->version;\n\n");
            sb.Append(i2).Append("return $aggregate;\n");
            sb.Append(Indent).Append("}\n");
        }

        sb.Append("}\n");
        var hints = ImportHints(context, finders.SelectMany(f => f.Parameters), root: root);
        return new EmittedFile(
            PathFor(context, KindFolder.Infrastructure, className),
            Assemble(context, KindFolder.Infrastructure, sb.ToString(), className, hints));
    }

    /// <summary>
    /// Writes a declarative finder as an in-memory query: every parameter named like a root property filters on it
    /// (<c>==</c>, so value objects compare by value); a list finder returns the matches, a single finder the first. A
    /// parameter matching no property stays in the signature for the consumer to wire (the query ignores it), as in C#.
    /// </summary>
    private static void WriteFinderImpl(StringBuilder sb, string rootName, FinderDecl finder, ISet<string> rootProps,
        PhpTypeMapper typeMapper, string context, bool versioned)
    {
        var i2 = Indent + Indent;
        var isList = finder.ResultType.Name == ModelIndex.ListTypeName;
        var predicate = string.Join(" && ", finder.Parameters
            .Select(p => Prop(p.Name))
            .Where(rootProps.Contains)
            .Select(p => $"$entity->{p} == ${p}"));

        sb.Append('\n');
        WriteMethodDoc(sb, Indent, typeMapper, finder.Parameters.Select(p => (Prop(p.Name), p.Type)).ToList(),
            finder.ResultType, null, context);
        sb.Append(Indent).Append("public function ").Append(PhpNaming.EscapeIdentifier(PhpNaming.MethodName(finder.Name))).Append('(')
          .Append(string.Join(", ", finder.Parameters.Select(p => typeMapper.Map(p.Type, context) + " $" + Prop(p.Name))))
          .Append("): ").Append(isList ? "array" : "?" + rootName).Append('\n');
        sb.Append(Indent).Append("{\n");
        if (isList)
        {
            var matches = predicate.Length == 0
                ? "$this->store->all()"
                : $"array_values(array_filter($this->store->all(), static fn ({rootName} $entity): bool => {predicate}))";
            sb.Append(i2).Append("return ").Append(versioned
                ? $"array_map(fn ({rootName} $entity): {rootName} => $this->track($entity), {matches})"
                : matches).Append(";\n");
        }
        else if (predicate.Length == 0)
        {
            if (versioned)
            {
                sb.Append(i2).Append("$entity = $this->store->all()[0] ?? null;\n\n");
                sb.Append(i2).Append("return $entity === null ? null : $this->track($entity);\n");
            }
            else
            {
                sb.Append(i2).Append("return $this->store->all()[0] ?? null;\n");
            }
        }
        else
        {
            sb.Append(i2).Append("foreach ($this->store->all() as $entity) {\n");
            sb.Append(i2).Append(Indent).Append("if (").Append(predicate).Append(") {\n");
            sb.Append(i2).Append(Indent).Append(Indent).Append(versioned ? "return $this->track($entity);\n" : "return $entity;\n");
            sb.Append(i2).Append(Indent).Append("}\n");
            sb.Append(i2).Append("}\n\n");
            sb.Append(i2).Append("return null;\n");
        }

        sb.Append(Indent).Append("}\n");
    }

    /// <summary>
    /// Emits the context's concrete <c>UnitOfWork implements &lt;Context&gt;UnitOfWork</c>: one injectable repository per
    /// aggregate root (defaulting to its in-memory one) behind the contract's accessors, and <c>commit()</c>. A publishing
    /// context's unit of work also takes the outbox: <c>enqueue()</c> buffers an integration event and <c>commit()</c> writes
    /// each buffered event as an <c>OutboxMessage</c> in the same step (the transactional-outbox enqueue seam, #2140).
    /// </summary>
    private EmittedFile EmitUnitOfWorkImpl(string context, IReadOnlyList<AggregateDecl> aggregates, bool outbox)
    {
        const string className = "UnitOfWork";
        var i2 = Indent + Indent;
        var repos = aggregates
            .Select(a => (Root: PhpNaming.ClassName(a.RootName), Accessor: PhpNaming.MethodName(PluralizeName(a.RootName))))
            .ToList();

        var sb = new StringBuilder();
        WriteDoc(sb, $"Unit of work over the {context} context's aggregate repositories"
            + (outbox ? " and its transactional outbox." : "."), "");
        sb.Append("final class ").Append(className).Append(" implements ").Append(UnitOfWorkName(context)).Append("\n{\n");
        if (outbox)
        {
            sb.Append(Indent).Append("/** @var list<\\Koine\\Runtime\\IntegrationEvent> */\n");
            sb.Append(Indent).Append("private array $pending = [];\n\n");
        }

        sb.Append(Indent).Append("public function __construct(\n");
        foreach (var (root, accessor) in repos)
        {
            sb.Append(i2).Append("private readonly ").Append(root).Append("Repository $").Append(accessor)
              .Append(" = new InMemory").Append(root).Append("Repository(),\n");
        }

        if (outbox)
        {
            sb.Append(i2).Append("public readonly \\Koine\\Runtime\\OutboxStore $outbox = new \\Koine\\Runtime\\InMemoryOutboxStore(),\n");
        }

        sb.Append(Indent).Append(") {\n").Append(Indent).Append("}\n");

        foreach (var (root, accessor) in repos)
        {
            sb.Append('\n');
            sb.Append(Indent).Append("public function ").Append(accessor).Append("(): ").Append(root).Append("Repository\n");
            sb.Append(Indent).Append("{\n");
            sb.Append(i2).Append("return $this->").Append(accessor).Append(";\n");
            sb.Append(Indent).Append("}\n");
        }

        if (outbox)
        {
            sb.Append('\n');
            sb.Append(Indent).Append("/** Buffers an integration event; the next commit() writes it to the outbox. */\n");
            sb.Append(Indent).Append("public function enqueue(\\Koine\\Runtime\\IntegrationEvent $integrationEvent): void\n");
            sb.Append(Indent).Append("{\n");
            sb.Append(i2).Append("$this->pending[] = $integrationEvent;\n");
            sb.Append(Indent).Append("}\n");
        }

        sb.Append('\n');
        sb.Append(Indent).Append("public function commit(): void\n");
        sb.Append(Indent).Append("{\n");
        if (outbox)
        {
            sb.Append(i2).Append("foreach ($this->pending as $integrationEvent) {\n");
            sb.Append(i2).Append(Indent).Append("$this->outbox->add(\\Koine\\Runtime\\OutboxMessage::from($integrationEvent));\n");
            sb.Append(i2).Append("}\n");
            sb.Append(i2).Append("$this->pending = [];\n");
        }
        else
        {
            sb.Append(i2).Append("// The repositories write through to their stores: nothing is buffered here.\n");
        }

        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");
        return InfraFile(context, className, sb.ToString());
    }
}
