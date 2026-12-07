using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The entity slice of <see cref="PhpEmitter"/>. A Koine <c>entity</c> emits as a PHP 8.1
/// <c>class</c> (mutable — later tasks' commands reassign properties) with typed properties, an
/// explicit constructor that assigns the fields then evaluates invariants (throwing
/// <c>\Koine\Runtime\DomainInvariantViolationException</c> on failure), derived members as getter
/// methods, and identity <c>equals(self $other): bool</c> that compares <c>id</c> alone (the
/// <c>self</c> parameter type already guarantees the runtime type).
/// <para>
/// Each entity also emits its branded identity value object (<c>&lt;XId&gt;</c>) as a
/// <c>final class</c> (immutable, value-object style) per the entity's
/// <see cref="IdentityStrategy"/>:
/// <list type="bullet">
///   <item><b>Guid</b> — wraps a <c>string</c> UUID and gets a <c>generate()</c> static factory
///   that mints a fresh UUID v4 via <c>bin2hex(random_bytes(16))</c>.</item>
///   <item><b>Natural(String)</b> — wraps a <c>string</c>; no factory (caller-supplied).</item>
///   <item><b>Natural(Int)</b> — wraps an <c>int</c>; no factory.</item>
///   <item><b>Sequence</b> — wraps a store-assigned <c>int</c>; no factory.</item>
/// </list>
/// </para>
/// <para>
/// Commands, factories, and state machines are NOT emitted here (later tasks): the entity is
/// data + identity + invariants + computed properties for now.
/// </para>
/// </summary>
public sealed partial class PhpEmitter
{
    // -------------------------------------------------------------------------
    // Entity (mutable class with identity equality)
    // -------------------------------------------------------------------------

    private void EmitEntity(
        PhpEmitContext emit,
        List<EmittedFile> files,
        EntityDecl entity,
        string contextName,
        PhpTypeMapper typeMapper)
    {
        // 1. Emit the branded identity value object — unless the model ALSO declares it explicitly
        // (`value OrderId { … }`), which is already emitted via the ValueObjectDecl case elsewhere;
        // synthesizing a second one here would duplicate it under the same RelativePath (#1848).
        if (!DeclaredIdentityValueObject.IsDeclaredIn(emit.Index, contextName, entity.IdentityName))
        {
            files.Add(EmitIdType(entity.IdentityName, contextName, entity.IdStrategy, entity.IdBackingType));
        }

        // 2. Emit the entity class itself.
        files.Add(EmitEntityClass(emit, entity, contextName, typeMapper));
    }

    private EmittedFile EmitEntityClass(
        PhpEmitContext emit,
        EntityDecl entity,
        string contextName,
        PhpTypeMapper typeMapper)
    {
        var name = PhpNaming.ClassName(entity.Name);
        var idTypeName = PhpNaming.ClassName(entity.IdentityName);
        var memberNames = new HashSet<string>(entity.Members.Select(m => m.Name), StringComparer.Ordinal);

        // Stored/defaulted members get constructor-promoted properties; derived members become getters.
        var fields = entity.Members.Where(m => !MemberAnalysis.IsDerived(m, memberNames)).ToList();
        var derived = entity.Members.Where(m => MemberAnalysis.IsDerived(m, memberNames)).ToList();

        // Augment scope with the synthetic `id` property so invariants/derived members can reference it.
        var scopeMembers = entity.Members
            .Append(new Member("id", new TypeRef(entity.IdentityName), null))
            .ToList();

        var translator = new PhpExpressionTranslator(
            emit.Index,
            scopeMembers,
            emit.EnumMemberToType,
            context: contextName,
            regexMatchTimeoutMs: _options.RegexMatchTimeoutMs);

        // Per-symbol import hint for Assemble/CollectUses (issue #1712, mirroring #1701's read-model
        // fix and EmitValueObject's own fix): a field's own `use` import must resolve against ITS
        // declared type's context — the field's explicit `Context.Type` qualifier when present, else
        // this entity's own context — not unconditionally this entity's own context.
        var symbolContext = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Member m in fields)
        {
            CollectImportHints(m.Type, contextName, symbolContext);
        }
        foreach (Member m in derived)
        {
            CollectImportHints(m.Type, contextName, symbolContext);
        }

        // Commands'/factories' own parameters need the same hint (issue #1716, the third call site
        // of the #1701/#1712 gap): a parameter's explicit `Context.Type` qualifier must win over this
        // entity's own context, the same as a field's.
        foreach (CommandDecl cmd in entity.Commands)
        {
            foreach (Param p in cmd.Parameters)
            {
                CollectImportHints(p.Type, contextName, symbolContext);
            }
        }
        foreach (FactoryDecl factory in entity.Factories)
        {
            foreach (Param p in factory.Parameters)
            {
                CollectImportHints(p.Type, contextName, symbolContext);
            }
        }

        // A domain member already named `version` is the token itself: don't declare a second `$version`.
        bool versioned = emit.VersionedRoots.Contains((contextName, entity.Name))
            && !fields.Any(f => PhpNaming.PropertyName(f.Name) == "version");

        var sb = new StringBuilder();

        WriteDoc(sb, DocWithDeprecated(entity.Doc, entity.Deprecated), "");

        // The aggregate root lives under Entities/ like any entity in PHP, so root-ness is looked up
        // (not read off the folder) to give it the aggregate stereotype rather than a plain entity.
        bool isRoot = emit.RootEntities.Contains((contextName, entity.Name));
        sb.Append("class ").Append(name);
        if (isRoot)
        {
            sb.Append(" implements \\Koine\\Runtime\\AggregateRoot");
        }

        sb.Append('\n');
        sb.Append("{\n");

        // Public typed properties (not promoted — entity is mutable, properties may be reassigned
        // by commands). The identity property is declared separately.
        sb.Append(Indent).Append("public ").Append(idTypeName).Append(" $id;\n");

        foreach (Member m in fields)
        {
            WritePropertyDoc(sb, DocWithDeprecated(m.Doc, m.Deprecated), typeMapper.DocType(m.Type, contextName), Indent);
            var propName = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(m.Name));
            var typeName = typeMapper.Map(m.Type, contextName);
            sb.Append(Indent).Append("public ").Append(typeName).Append(" $").Append(propName).Append(";\n");
        }

        if (versioned)
        {
            // Optimistic-concurrency token of a `versioned` aggregate root (Python/C# parity): assigned by
            // the persistence layer, so it is not a constructor argument and not part of identity equality.
            sb.Append(Indent).Append("/** Optimistic-concurrency token, assigned by the persistence layer. */\n");
            sb.Append(Indent).Append("public int $version = 0;\n");
        }

        sb.Append('\n');

        // Constructor: accepts id + all stored fields, assigns properties, checks invariants.
        WriteEntityConstructor(sb, name, idTypeName, fields, entity.Invariants, translator, typeMapper,
            factoryOnly: entity.Factories.Count > 0);

        // Derived (computed) members as public getter methods. Reconciled against the member's OWN
        // declared type (#1888) — the entity half of the same fix applied to a value object's derived
        // getter in PhpEmitter.ValueObjects.cs, and the sibling half of the `MemberAnalysis.IsDerived`
        // split whose stored-default arm #1880 closed.
        foreach (Member m in derived)
        {
            sb.Append('\n');
            var getterType = translator.NarrowDerivedType(m.Initializer!, m.Type);
            WriteMethodDoc(sb, Indent, typeMapper, NoDocParams, getterType, DocWithDeprecated(m.Doc, m.Deprecated), contextName);
            var methodName = PhpNaming.MethodName(m.Name);
            var returnType = typeMapper.Map(getterType, contextName);
            sb.Append(Indent).Append("public function ").Append(methodName).Append("(): ").Append(returnType).Append('\n');
            sb.Append(Indent).Append("{\n");
            sb.Append(Indent).Append(Indent).Append("return ")
              .Append(translator.TranslateReconciled(m.Initializer!, PhpExpressionTranslator.NameMode.Property, expectedEnum: null, getterType)).Append(";\n");
            sb.Append(Indent).Append("}\n");
        }

        // Identity equality: compares id only (the `self` parameter type guarantees the runtime type).
        sb.Append('\n');
        WriteEntityEquals(sb);

        if (versioned)
        {
            WriteAssertVersion(sb, name);
        }

        // checkInvariants() private helper — emitted when any command mutates state (so it can
        // re-check invariants after the transition, before recording events).
        bool hasTransitions = entity.Commands.Any(c => c.Body.OfType<Transition>().Any());
        if (hasTransitions && entity.Invariants.Count > 0)
        {
            WriteCheckInvariants(sb, name, entity.Invariants, translator);
        }

        // Domain-event buffer — emitted when any command or factory records an event.
        if (EmitsEvents(entity))
        {
            WriteDomainEventsBuffer(sb);
        }

        // Integration-event buffer (R19) — emitted when any command publishes a published-language
        // contract; a SEPARATE buffer from the domain events above.
        if (PublishesEvents(entity))
        {
            WriteIntegrationEventsBuffer(sb);
        }

        // Commands — mutating instance methods.
        foreach (CommandDecl cmd in entity.Commands)
        {
            WriteCommand(sb, entity, cmd, translator, typeMapper, emit.Index);
        }

        // Factories — static creation methods.
        foreach (FactoryDecl factory in entity.Factories)
        {
            WriteFactory(sb, entity, name, idTypeName, factory, fields, translator, typeMapper, emit.Index);
        }

        sb.Append("}\n");

        var kind = isRoot ? DddKind.Aggregate : DddKind.Entity;
        return new EmittedFile(
            PathFor(contextName, KindFolder.Entities, entity.Name),
            Assemble(contextName, KindFolder.Entities, sb.ToString(), name,
                symbolContext.Count > 0 ? symbolContext : null),
            Kind: kind);
    }

    // -------------------------------------------------------------------------
    // Entity constructor
    // -------------------------------------------------------------------------

    private static void WriteEntityConstructor(
        StringBuilder sb,
        string className,
        string idTypeName,
        IReadOnlyList<Member> fields,
        IReadOnlyList<Invariant> invariants,
        PhpExpressionTranslator translator,
        PhpTypeMapper typeMapper,
        bool factoryOnly = false)
    {
        // Defaulted/optional fields move last so PHP never sees a required parameter after an optional
        // one (phpstan `parameter.requiredAfterOptional`). The non-defaulted `$id` parameter still
        // leads; declaration order is preserved within each group (stable sort). Factories that
        // construct positionally (`new self($id, …)`) reorder their args to match.
        var ordered = OrderCtorParams(fields).ToList();

        // PHPDoc refines any collection-typed constructor parameter (e.g. `@param list<OrderLine> $lines`)
        // so phpstan --level max sees the element type the bare `array` hint erases.
        var docParams = ordered
            .Select(m => (PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(m.Name)), m.Type))
            .ToList();
        WriteMethodDoc(sb, Indent, typeMapper, docParams, null, null, translator.Context);

        // A declared factory is the only way in (#2131): the constructor goes private so it cannot be
        // bypassed, and `reconstitute()` is the explicit path for infrastructure (hydration).
        sb.Append(Indent).Append(factoryOnly ? "private" : "public").Append(" function __construct(\n");

        // The identity parameter comes first (always required — no default).
        sb.Append(Indent).Append(Indent).Append(idTypeName).Append(" $id");
        if (ordered.Count > 0)
        {
            sb.Append(",\n");
        }

        // All stored fields as plain parameters (not constructor-promoted because the entity
        // must be mutable — promoted readonly would prevent reassignment in commands).
        for (int i = 0; i < ordered.Count; i++)
        {
            Member m = ordered[i];
            var paramName = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(m.Name));
            var typeName = typeMapper.Map(m.Type, translator.Context);
            sb.Append(Indent).Append(Indent).Append(typeName).Append(" $").Append(paramName);

            // Default value for constant-initializer fields. A Decimal default is folded first
            // (FoldDecimalConstantDefault, issue #971) so a computed value never reaches this PHP
            // constant-required position as a method-call chain; every other type's arithmetic
            // already renders as native PHP operators, which are valid constant expressions as-is.
            if (m.Initializer is not null
                && !MemberAnalysis.IsDerived(m, fields.Select(f => f.Name).ToHashSet()))
            {
                var initializer = m.Type.Name == "Decimal" ? FoldDecimalConstantDefault(m.Initializer) : m.Initializer;
                var defaultVal = translator.Translate(initializer, PhpExpressionTranslator.NameMode.Parameter);
                sb.Append(" = ").Append(defaultVal);
            }
            else if (m.Type.IsOptional)
            {
                sb.Append(" = null");
            }

            var sep = i < ordered.Count - 1 ? "," : "";
            sb.Append(sep).Append('\n');
        }

        sb.Append(Indent).Append(") {\n");

        // Assign all properties.
        sb.Append(Indent).Append(Indent).Append("$this->id = $id;\n");
        foreach (Member m in fields)
        {
            var propName = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(m.Name));
            var rhs = m.Type.Name == ModelIndex.SetTypeName ? SetDedupe(propName, m.Type.IsOptional) : "$" + propName;
            sb.Append(Indent).Append(Indent).Append("$this->").Append(propName).Append(" = ").Append(rhs).Append(";\n");
        }

        // Invariant checks.
        foreach (Invariant inv in invariants)
        {
            WriteInvariantGuard(sb, className, inv, translator);
        }

        sb.Append(Indent).Append("}\n");

        if (factoryOnly)
        {
            sb.Append('\n');
            sb.Append(Indent).Append("/**\n");
            sb.Append(Indent).Append(" * Rebuilds an instance from stored state (infrastructure only; domain code uses a factory).\n");
            foreach (Member m in ordered)
            {
                var pn = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(m.Name));
                var dt = typeMapper.DocType(m.Type, translator.Context);
                if (dt is not null)
                {
                    sb.Append(Indent).Append(" * @param ").Append(dt).Append(" $").Append(pn).Append('\n');
                }
            }

            sb.Append(Indent).Append(" */\n");
            sb.Append(Indent).Append("public static function reconstitute(\n");
            sb.Append(Indent).Append(Indent).Append(idTypeName).Append(" $id");
            foreach (Member m in ordered)
            {
                var pn = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(m.Name));
                sb.Append(",\n").Append(Indent).Append(Indent).Append(typeMapper.Map(m.Type, translator.Context)).Append(" $").Append(pn);
            }

            sb.Append('\n').Append(Indent).Append("): self {\n");
            sb.Append(Indent).Append(Indent).Append("return new self($id");
            foreach (Member m in ordered)
            {
                sb.Append(", $").Append(PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(m.Name)));
            }

            sb.Append(");\n");
            sb.Append(Indent).Append("}\n");
        }
    }

    /// <summary>
    /// The concurrency check of a <c>versioned</c> root: a repository's <c>update</c>/<c>remove</c> calls
    /// <c>$aggregate-&gt;assertVersion($expected)</c> and a stale write throws the runtime
    /// <c>ConcurrencyConflictException</c>.
    /// </summary>
    private static void WriteAssertVersion(StringBuilder sb, string className)
    {
        sb.Append('\n');
        sb.Append(Indent).Append("/** Throws ConcurrencyConflictException when the stored version is not the expected one. */\n");
        sb.Append(Indent).Append("public function assertVersion(int $expected): void\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("if ($this->version !== $expected) {\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("throw new \\Koine\\Runtime\\ConcurrencyConflictException(\"")
          .Append(className).Append("\", $expected, $this->version);\n");
        sb.Append(Indent).Append(Indent).Append("}\n");
        sb.Append(Indent).Append("}\n");
    }

    // -------------------------------------------------------------------------
    // Identity equals
    // -------------------------------------------------------------------------

    private static void WriteEntityEquals(StringBuilder sb)
    {
        // The `self $other` parameter type already guarantees the runtime type, so an `instanceof`
        // guard here is redundant (phpstan --level max flags it as always-true). Identity equality is
        // the id comparison alone -- but the id itself is a branded value object (#686's structural-
        // equals fix applies to it too), so it must be compared via its own `equals()`, never PHP's
        // `===` (reference identity), matching the TypeScript (`this.id.equals(other.id)`) and Python
        // (`self.id == other.id`, value-based via the frozen dataclass's generated `__eq__`) backends.
        sb.Append(Indent).Append("public function equals(self $other): bool\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("return $this->id->equals($other->id);\n");
        sb.Append(Indent).Append("}\n");
    }

    // -------------------------------------------------------------------------
    // Branded identity value object (per IdentityStrategy)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Emits an entity's branded <c>&lt;XId&gt;</c> as a <c>final class</c> (immutable,
    /// value-object style). The backing field and the optional <c>generate()</c> factory follow
    /// the identity strategy:
    /// <list type="bullet">
    ///   <item><b>Guid</b> — <c>string $value</c> + a <c>generate()</c> static factory minting
    ///   a fresh UUID v4 via <c>bin2hex(random_bytes(16))</c> formatted as a UUID string.</item>
    ///   <item><b>Natural(String)</b> — <c>string $value</c>; no <c>generate()</c>.</item>
    ///   <item><b>Natural(Int)</b> — <c>int $value</c>; no <c>generate()</c>.</item>
    ///   <item><b>Sequence</b> — <c>int $value</c> (store-assigned); no <c>generate()</c>.</item>
    /// </list>
    /// </summary>
    private EmittedFile EmitIdType(
        string idRaw,
        string contextName,
        IdentityStrategy strategy,
        string? backing)
    {
        var idName = PhpNaming.ClassName(idRaw);
        var backingType = strategy switch
        {
            IdentityStrategy.Sequence => "int",
            IdentityStrategy.Natural => backing == "Int" ? "int" : "string",
            _ => "string"   // Guid wraps a UUID string
        };

        var sb = new StringBuilder();

        sb.Append("/** A strongly-typed, branded identity value object. */\n");
        sb.Append("final class ").Append(idName).Append('\n');
        sb.Append("{\n");

        // Constructor-promoted readonly property (the id is immutable once created).
        sb.Append(Indent).Append("public function __construct(\n");
        sb.Append(Indent).Append(Indent).Append("public readonly ").Append(backingType)
          .Append(" $value\n");
        sb.Append(Indent).Append(") {}\n");

        // A Guid identity gets a generate() factory; sequence/natural keys are supplied externally.
        if (strategy == IdentityStrategy.Guid)
        {
            sb.Append('\n');
            sb.Append(Indent).Append("/** Mints a fresh ").Append(idName).Append(" (a random UUID v4). */\n");
            sb.Append(Indent).Append("public static function generate(): self\n");
            sb.Append(Indent).Append("{\n");
            // PHP 8.1 UUID v4 generation via random_bytes, formatted as xxxxxxxx-xxxx-4xxx-yxxx-xxxxxxxxxxxx.
            sb.Append(Indent).Append(Indent).Append("$bytes = random_bytes(16);\n");
            sb.Append(Indent).Append(Indent).Append("$bytes[6] = chr((ord($bytes[6]) & 0x0f) | 0x40);\n");
            sb.Append(Indent).Append(Indent).Append("$bytes[8] = chr((ord($bytes[8]) & 0x3f) | 0x80);\n");
            sb.Append(Indent).Append(Indent).Append("$hex = bin2hex($bytes);\n");
            sb.Append(Indent).Append(Indent).Append("$uuid = sprintf(\n");
            sb.Append(Indent).Append(Indent).Append(Indent).Append("'%s-%s-%s-%s-%s',\n");
            sb.Append(Indent).Append(Indent).Append(Indent).Append("substr($hex, 0, 8),\n");
            sb.Append(Indent).Append(Indent).Append(Indent).Append("substr($hex, 8, 4),\n");
            sb.Append(Indent).Append(Indent).Append(Indent).Append("substr($hex, 12, 4),\n");
            sb.Append(Indent).Append(Indent).Append(Indent).Append("substr($hex, 16, 4),\n");
            sb.Append(Indent).Append(Indent).Append(Indent).Append("substr($hex, 20)\n");
            sb.Append(Indent).Append(Indent).Append(");\n");
            sb.Append(Indent).Append(Indent).Append("return new self($uuid);\n");
            sb.Append(Indent).Append("}\n");
        }

        // Value equality.
        sb.Append('\n');
        sb.Append(Indent).Append("public function equals(self $other): bool\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("return $this->value === $other->value;\n");
        sb.Append(Indent).Append("}\n");

        sb.Append("}\n");

        return new EmittedFile(
            PathFor(contextName, KindFolder.ValueObjects, idRaw),
            Assemble(contextName, KindFolder.ValueObjects, sb.ToString(), idName),
            Kind: KindForFolder(KindFolder.ValueObjects));
    }
}
