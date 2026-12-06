namespace Koine.Compiler.Ast;

/// <summary>The resolved category of a type reference.</summary>
public enum TypeKind
{
    Primitive,
    List,
    Set,
    Map,
    Range,
    Value,
    Entity,
    Aggregate,
    Enum,
    Event,
    /// <summary>A read-model DTO projected from a source type (R12.3).</summary>
    ReadModel,
    /// <summary>A query object with typed criteria (R12.4).</summary>
    Query,
    /// <summary>A cross-boundary integration event / published-language contract (R14.3).</summary>
    IntegrationEvent,
    /// <summary>A generated ID value object (wraps a Guid), e.g. <c>OrderId</c>.</summary>
    IdValueObject,
    Unknown
}

/// <summary>
/// Target-agnostic name resolution over a <see cref="KoineModel"/>. Used by both
/// the semantic validator and the emitter so they classify type references the
/// same way.
///
/// <para>For v0, user type names are treated as unique within a model (flat
/// resolution); nested aggregate types resolve from anywhere in their context.</para>
///
/// <para><b>ID convention:</b> a name is an <see cref="TypeKind.IdValueObject"/>
/// when it appears in an <c>identified by</c> clause, or when it is referenced as
/// a field type and matches <c>^[A-Z]\w*Id$</c> without being otherwise declared.
/// This lets fields like <c>product: ProductId</c> resolve even when no entity
/// declares <c>ProductId</c>.</para>
/// </summary>
public sealed class ModelIndex
{
    public static readonly IReadOnlySet<string> Primitives =
        new HashSet<string> { "String", "Int", "Decimal", "Bool", "Instant" };

    public const string ListTypeName = "List";
    public const string SetTypeName = "Set";
    public const string MapTypeName = "Map";
    public const string RangeTypeName = "Range";

    private readonly Dictionary<string, TypeDecl> _byName = new(StringComparer.Ordinal);
    private readonly HashSet<string> _idTypeNames = new(StringComparer.Ordinal);

    // Per-context resolution (R13.2/R13.3). _declaringContexts: a simple type name -> the
    // contexts that declare it (>1 means it's cross-context ambiguous unless qualified).
    // _namespaceByContextType: context -> (type name -> the C# namespace it emits into).
    private readonly HashSet<string> _contextNames = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _declaringContexts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Dictionary<string, string>> _namespaceByContextType = new(StringComparer.Ordinal);
    // context -> (type name -> its declaration), for context-aware member resolution when
    // the same simple name is declared in more than one context (R13.2).
    private readonly Dictionary<string, Dictionary<string, TypeDecl>> _declsByContext = new(StringComparer.Ordinal);
    // context -> (imported type name -> the context(s) that name was imported from).
    private readonly Dictionary<string, Dictionary<string, List<string>>> _importsByContext = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _enumMemberToType = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<string>> _enumMembersByName = new(StringComparer.Ordinal);
    // Specs keyed by target type name, then spec name (R10.1). v0 flat resolution.
    private readonly Dictionary<string, Dictionary<string, SpecDecl>> _specsByTarget = new(StringComparer.Ordinal);
    private static readonly IReadOnlyDictionary<string, SpecDecl> NoSpecs = new Dictionary<string, SpecDecl>();

    // Context map (R14). Relations whose endpoints are unknown contexts are skipped here
    // (the validator reports them). A bidirectional relation is indexed in both directions.
    private readonly List<ContextRelation> _relations = new();
    // Shared-kernel (R14.2): the kernel namespace each shared type is redirected into (owner-only),
    // and, per context, the set of kernel type names that context may reference without an import.
    private readonly Dictionary<string, string> _kernelNamespaceByType = new(StringComparer.Ordinal);
    // The single context responsible for EMITTING each shared type (so a co-declared type
    // is emitted exactly once); the emitter skips the type in any other context.
    private readonly Dictionary<string, string> _kernelOwnerByType = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<string>> _kernelVisibleByContext = new(StringComparer.Ordinal);
    // Memoized VisibleTypeNamespaces results. The index is immutable for these reads, and the
    // emitter asks for the same context's visible-type map once per emitted file (R13.2/R13.3),
    // so the per-context dictionary is built once and reused across all of that context's files.
    private readonly Dictionary<string, IReadOnlyDictionary<string, string>> _visibleTypeNamespacesCache = new(StringComparer.Ordinal);
    // Each kernel namespace -> its (order-normalized) partner contexts, for cross-namespace
    // using computation in the emitter (the kernel namespace is not a real context).
    private readonly Dictionary<string, List<string>> _kernelNamespaces = new(StringComparer.Ordinal);
    // Integration events a context publishes (R14.3), for subscribe validation.
    private readonly Dictionary<string, HashSet<string>> _publishedByContext = new(StringComparer.Ordinal);

    // Call graph (derived lazily on first access, then cached). The keys are target-agnostic
    // semantic names — entity type names, command names, event names — so the graph stays usable
    // by any consumer (LSP, emitters, docs) without leaking a target concept.
    //   _emitsByCommand:        (entityType, commandName) -> the events that command emits.
    //   _commandsByEvent:       eventName -> the (entityType, commandName) commands that emit it.
    //   _policyReactionsByEvent: eventName -> the (targetType, commandName) reactions it triggers.

    // Relation roles that PERMIT a downstream to reference an upstream type without an import (R14.1).
    private static readonly HashSet<ContextRelationKind> PermitKinds = new()
    {
        ContextRelationKind.Conformist, ContextRelationKind.SharedKernel,
        ContextRelationKind.OpenHost, ContextRelationKind.PublishedLanguage,
        ContextRelationKind.Partnership
    };

    public KoineModel Model { get; }

    /// <summary>All ID value-object names that must be generated.</summary>
    public IReadOnlyCollection<string> IdTypeNames => _idTypeNames;

    /// <summary>
    /// Maps an enum member name to its owning enum type name (e.g. <c>Draft</c> -&gt;
    /// <c>OrderStatus</c>). For v0 members are assumed globally unique; on a clash
    /// the last declaration wins (see roadmap R3.5 for scoped resolution).
    /// </summary>
    public IReadOnlyDictionary<string, string> EnumMemberToType => _enumMemberToType;

    /// <summary>All enum types that declare a given member name (≥2 means ambiguous).</summary>
    public IReadOnlyList<string> EnumsDeclaring(string member) =>
        _enumMembersByName.TryGetValue(member, out List<string>? list) ? list : Array.Empty<string>();

    /// <summary>
    /// Context-aware counterpart to <see cref="EnumsDeclaring(string)"/> (#1739), mirroring
    /// <see cref="Classify(string?, string)"/>'s pattern: owners are restricted to enums declared in,
    /// or imported into, <paramref name="context"/> — an enum only reachable through an unrelated
    /// context can't widen an ambiguity check that never sees it. Falls back to the flat, global list
    /// when <paramref name="context"/> is null, or when nothing in it is visible from that context
    /// (e.g. reached only via a context-map permit this method doesn't model) — never narrower than
    /// the flat answer for a caller with no scoped match.
    /// </summary>
    public IReadOnlyList<string> EnumsDeclaring(string? context, string member)
    {
        IReadOnlyList<string> all = EnumsDeclaring(member);
        if (context is null || all.Count <= 1)
        {
            return all; // nothing to scope: no context, or already unambiguous either way
        }

        HashSet<string> visible = EnumsVisibleFrom(context);
        List<string>? scoped = null;
        foreach (var name in all)
        {
            if (visible.Contains(name))
            {
                (scoped ??= new List<string>()).Add(name);
            }
        }

        return scoped is { Count: > 0 } ? scoped : all;
    }

    // Memoized per-context visible-enum-name sets for EnumsDeclaring(context, member) — the index is
    // immutable for these reads, and a model can call this once per bare enum-member reference.
    private readonly Dictionary<string, HashSet<string>> _visibleEnumNamesByContext = new(StringComparer.Ordinal);

    /// <summary>
    /// Enum type names visible from <paramref name="context"/> — R13.2's three ways a context can name a
    /// type, all of which <see cref="ResolveReference"/> already accepts:
    /// <list type="number">
    ///   <item><b>declared locally</b> (<c>_declsByContext</c>);</item>
    ///   <item><b>imported by name</b>, wildcard or explicit (<c>_importsByContext</c>) — the same
    ///   registries <see cref="TryGetDeclIn"/> resolves through, but looser on an ambiguous import:
    ///   <c>TryGetDeclIn</c> requires a SINGLE import owner to resolve a name at all, while this method
    ///   treats the name as visible if ANY of the import's owner contexts declares it as an enum —
    ///   appropriate here, since this only widens which of <see cref="EnumsDeclaring(string)"/>'s
    ///   already-known owners survive scoping, never invents a new one; a genuinely ambiguous import is
    ///   reported by the separate unqualified-import diagnostic, not by this method;</item>
    ///   <item><b>named outright by an explicit <c>Context.Type</c> qualifier</b> (#1797) — which needs
    ///   neither an import nor a context-map relationship, and which #1739 originally left out.</item>
    /// </list>
    ///
    /// <para>#1797: omitting (3) was a strict regression. <c>kind: Other.Kind</c> is legal with no import,
    /// but scoped <c>Kind</c> OUT of the owner list for a bare member compared against that field, so
    /// <c>ExpressionChecker.ResolveEnumOperand</c> declined to resolve it and a false, build-blocking
    /// <c>KOI0210</c> fired. Note the scoped list in that case is non-EMPTY (the local enum survives), so
    /// <see cref="EnumsDeclaring(string?, string)"/>'s "fall back to the flat list when nothing is
    /// visible" safety valve does not fire — which is what made the blind spot reachable.</para>
    ///
    /// <para>Because a qualifier lives on a <em>reference</em>, not on the context's own header, (3) is
    /// answered by walking the context's own type references (<see cref="AllTypeRefsIn"/>) and keeping the
    /// qualified ones that name an enum. That deliberately keeps #1739's guarantee intact: an enum in a
    /// context this one never imports AND never qualifies stays excluded, because nothing in this
    /// context's source names it. The walk is memoized per context alongside (1)/(2) and only ever runs
    /// for a member with ≥2 model-wide owners, so unambiguous models never pay for it.</para>
    /// </summary>
    private HashSet<string> EnumsVisibleFrom(string context)
    {
        if (_visibleEnumNamesByContext.TryGetValue(context, out HashSet<string>? cached))
        {
            return cached;
        }

        var visible = new HashSet<string>(StringComparer.Ordinal);
        if (_declsByContext.TryGetValue(context, out Dictionary<string, TypeDecl>? local))
        {
            foreach (KeyValuePair<string, TypeDecl> kv in local)
            {
                if (kv.Value is EnumDecl)
                {
                    visible.Add(kv.Key);
                }
            }
        }

        if (_importsByContext.TryGetValue(context, out Dictionary<string, List<string>>? imports))
        {
            foreach (KeyValuePair<string, List<string>> kv in imports)
            {
                foreach (var owner in kv.Value)
                {
                    if (_declsByContext.TryGetValue(owner, out Dictionary<string, TypeDecl>? theirs)
                        && theirs.TryGetValue(kv.Key, out TypeDecl? decl) && decl is EnumDecl)
                    {
                        visible.Add(kv.Key);
                        break;
                    }
                }
            }
        }

        // (3) #1797: enums this context names outright, by an explicit `Context.Type` qualifier. Guarded
        // by DeclaresType/_declsByContext on the QUALIFIER, so a stale or unknown qualifier adds nothing
        // (ResolveReference reports those as UnknownContext/NotExported); Contexts is scanned by name
        // rather than indexed because a hand-built KoineModel may carry two same-named ContextNodes that
        // KoineCompilation.Merge would otherwise have folded (see AllTypes()).
        foreach (ContextNode ctx in Model.Contexts)
        {
            if (!string.Equals(ctx.Name, context, StringComparison.Ordinal))
            {
                continue;
            }

            foreach (TypeRef tr in AllTypeRefsIn(ctx))
            {
                NoteQualifiedEnumsIn(tr, visible);
            }
        }

        _visibleEnumNamesByContext[context] = visible;
        return visible;
    }

    /// <summary>
    /// Adds every explicitly-qualified enum <paramref name="tr"/> names to <paramref name="visible"/>,
    /// recursing through <see cref="TypeRef.Element"/>/<see cref="TypeRef.Value"/> so a qualified enum
    /// buried in a collection (<c>List&lt;Other.Kind&gt;</c>, <c>Map&lt;K, Other.Kind&gt;</c>) counts too —
    /// <see cref="AllTypeRefsIn"/> yields only the outermost reference (#1797).
    /// </summary>
    private void NoteQualifiedEnumsIn(TypeRef tr, HashSet<string> visible)
    {
        if (tr.Qualifier is { } qualifier
            && _declsByContext.TryGetValue(qualifier, out Dictionary<string, TypeDecl>? theirs)
            && theirs.TryGetValue(tr.Name, out TypeDecl? decl) && decl is EnumDecl)
        {
            visible.Add(tr.Name);
        }

        if (tr.Element is not null)
        {
            NoteQualifiedEnumsIn(tr.Element, visible);
        }

        if (tr.Value is not null)
        {
            NoteQualifiedEnumsIn(tr.Value, visible);
        }
    }

    /// <summary>True when <paramref name="name"/> is the name of a declared enum type.</summary>
    public bool IsEnumType(string name) => Classify(name) == TypeKind.Enum;

    public ModelIndex(KoineModel model)
    {
        Model = model;

        // 1. Index every declared type (flat, recursing into aggregates).
        foreach (ContextNode ctx in model.Contexts)
        {
            foreach (TypeDecl t in ctx.Types)
            {
                IndexType(t);
            }
        }

        // 1b. Per-context indexing for namespace computation and cross-context
        //     resolution (R13.2/R13.3): which context owns each type, and the full
        //     namespace (context + module path) it emits into.
        foreach (ContextNode ctx in model.Contexts)
        {
            _contextNames.Add(ctx.Name);
            var nsByType = new Dictionary<string, string>(StringComparer.Ordinal);
            var declsByType = new Dictionary<string, TypeDecl>(StringComparer.Ordinal);
            foreach (TypeDecl t in ctx.AllTypeDecls())
            {
                var ns = NamespaceOf(ctx.Name, t.ModulePath);
                nsByType[t.Name] = ns;
                declsByType[t.Name] = t;
                if (!_declaringContexts.TryGetValue(t.Name, out List<string>? owners))
                {
                    _declaringContexts[t.Name] = owners = new List<string>();
                }

                if (!owners.Contains(ctx.Name))
                {
                    owners.Add(ctx.Name);
                }
            }
            _namespaceByContextType[ctx.Name] = nsByType;
            _declsByContext[ctx.Name] = declsByType;
        }

        // 1c. Resolve each context's imports to (name -> owning context(s)). A name
        //     imported from two contexts is ambiguous when used unqualified (R13.2).
        //     Unknown contexts / non-exported names are skipped here (the validator reports them).
        foreach (ContextNode ctx in model.Contexts)
        {
            var imported = new Dictionary<string, List<string>>(StringComparer.Ordinal);
            foreach (ImportDecl imp in ctx.Imports)
            {
                if (!_namespaceByContextType.TryGetValue(imp.Context, out Dictionary<string, string>? theirTypes))
                {
                    continue;
                }

                IEnumerable<string> names = imp.IsWildcard ? theirTypes.Keys : imp.Names;
                foreach (var name in names)
                {
                    if (!theirTypes.ContainsKey(name))
                    {
                        continue;
                    }

                    if (!imported.TryGetValue(name, out List<string>? owners))
                    {
                        imported[name] = owners = new List<string>();
                    }

                    if (!owners.Contains(imp.Context))
                    {
                        owners.Add(imp.Context);
                    }
                }
            }
            _importsByContext[ctx.Name] = imported;
        }

        // 2. Collect ID-value-object names from `identified by` clauses…
        foreach (TypeDecl decl in AllTypes())
        {
            if (decl is EntityDecl e)
            {
                _idTypeNames.Add(e.IdentityName);
            }
        }

        // 3. …and from `*Id` references not otherwise declared, anywhere a type can be
        //    named (fields, event payloads, command/factory/operation parameters, returns).
        foreach (ContextNode ctx in model.Contexts)
        {
            foreach (TypeRef typeRef in AllTypeRefsIn(ctx))
            {
                NoteIdReferences(typeRef);
            }
        }

        // 3b. Index specs by their target type (from context AND aggregate scope).
        foreach (ContextNode ctx in model.Contexts)
        {
            foreach (SpecDecl spec in ctx.Specs)
            {
                IndexSpec(spec);
            }

            foreach (TypeDecl t in ctx.Types)
            {
                if (t is AggregateDecl agg)
                {
                    foreach (SpecDecl spec in agg.Specs)
                    {
                        IndexSpec(spec);
                    }
                }
            }
        }

        // 3c. Register each context's ID value objects (emitted into its BASE namespace,
        //     R13.3) so a module-namespaced type that references an ID gets a precise using.
        foreach (ContextNode ctx in model.Contexts)
        {
            if (!_namespaceByContextType.TryGetValue(ctx.Name, out Dictionary<string, string>? nsByType))
            {
                continue;
            }

            void NoteId(string name)
            {
                if ((_idTypeNames.Contains(name) || IsIdConvention(name)) && !nsByType.ContainsKey(name))
                {
                    nsByType[name] = ctx.Name;
                }
            }
            foreach (TypeDecl t in ctx.AllTypeDecls())
            {
                if (t is EntityDecl e)
                {
                    NoteId(e.IdentityName);
                }
            }

            foreach (TypeRef tr in AllTypeRefsIn(ctx))
            {
                NoteIdNamesIn(tr, NoteId);
            }
        }

        // 4. Index enum members so bare members (e.g. `Draft`) resolve to a type.
        //    Track ALL owning enums per member so shared names can be disambiguated.
        foreach (TypeDecl decl in AllTypes())
        {
            if (decl is EnumDecl e)
            {
                foreach (var member in e.MemberNames)
                {
                    _enumMemberToType[member] = e.Name; // first/last owner (unambiguous case)
                    if (!_enumMembersByName.TryGetValue(member, out List<string>? owners))
                    {
                        _enumMembersByName[member] = owners = new List<string>();
                    }

                    if (!owners.Contains(e.Name))
                    {
                        owners.Add(e.Name);
                    }
                }
            }
        }

        // 5. Context map (R14.1): keep only relations whose endpoints are declared contexts.
        if (model.ContextMap is { } map)
        {
            foreach (ContextRelation r in map.Relations)
            {
                if (_contextNames.Contains(r.Upstream) && _contextNames.Contains(r.Downstream))
                {
                    _relations.Add(r);
                }
            }
        }

        // 5b. Shared-kernel (R14.2): redirect each shared type to one kernel namespace and
        //     record per-partner visibility. The emission owner is the order-normalized lower
        //     context that declares the type (so a co-declared type is emitted exactly once).
        //     ID value objects are skipped: they are universally available via the `*Id`
        //     convention and have a dedicated emission path, so they are never redirected.
        foreach (ContextRelation r in _relations)
        {
            if (r.Kind != ContextRelationKind.SharedKernel)
            {
                continue;
            }

            var kernelNs = KernelNamespaceOf(r.Upstream, r.Downstream);
            var (lo, hi) = string.CompareOrdinal(r.Upstream, r.Downstream) <= 0
                ? (r.Upstream, r.Downstream) : (r.Downstream, r.Upstream);
            foreach (var name in r.SharedTypes)
            {
                if (_idTypeNames.Contains(name) || IsIdConvention(name))
                {
                    continue;  // *Id convention handles it
                }

                var owner = DeclaresType(lo, name) ? lo : DeclaresType(hi, name) ? hi : null;
                if (owner is null)
                {
                    continue;                 // unknown kernel type (validator reports it)
                }

                // A type may belong to only one kernel; a second, conflicting pair is reported
                // (KOI1416) and ignored here so emission stays deterministic.
                if (_kernelNamespaceByType.TryGetValue(name, out var existing) && existing != kernelNs)
                {
                    continue;
                }

                _kernelNamespaceByType[name] = kernelNs;
                _kernelOwnerByType[name] = owner;
                if (!_kernelNamespaces.ContainsKey(kernelNs))
                {
                    _kernelNamespaces[kernelNs] = new List<string> { lo, hi };
                }

                KernelVisible(r.Upstream).Add(name);
                KernelVisible(r.Downstream).Add(name);
            }
        }

        // 5c. Integration-event publish index (R14.3): a context only publishes events it
        //     actually declares as integration events (the validator reports mismatches).
        foreach (ContextNode ctx in model.Contexts)
        {
            foreach (PublishDecl p in ctx.Publishes)
            {
                Published(ctx.Name).Add(p.EventName);
            }
        }
    }

    private HashSet<string> KernelVisible(string context) =>
        _kernelVisibleByContext.TryGetValue(context, out HashSet<string>? s)
            ? s : _kernelVisibleByContext[context] = new HashSet<string>(StringComparer.Ordinal);

    private HashSet<string> Published(string context) =>
        _publishedByContext.TryGetValue(context, out HashSet<string>? s)
            ? s : _publishedByContext[context] = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>
    /// Resolves the declared type of a member on a named value/entity type, using the
    /// GLOBAL view (a simple-name lookup). Returns <c>false</c> for primitives, collections,
    /// unknown types, or unknown members. Prefer the context-aware overload when the
    /// reference site's context is known (so a name shared across contexts resolves locally).
    /// </summary>
    public bool TryGetMemberType(string typeName, string memberName, out TypeRef type)
    {
        type = null!;
        return _byName.TryGetValue(typeName, out TypeDecl? decl) && MemberTypeOf(decl, memberName, out type);
    }

    /// <summary>
    /// Resolves a member type with <paramref name="context"/>-aware type resolution (R13.2):
    /// the named type is resolved in that context's scope first (local, then an unambiguous
    /// import), falling back to the global view — so a <c>Money</c> declared in two contexts
    /// resolves to the right one at each reference site.
    /// </summary>
    public bool TryGetMemberType(string? context, string typeName, string memberName, out TypeRef type)
    {
        type = null!;
        if (context is not null && TryGetDeclIn(context, typeName, out TypeDecl decl))
        {
            return MemberTypeOf(decl, memberName, out type);
        }

        return TryGetMemberType(typeName, memberName, out type);
    }

    /// <summary>
    /// Resolves a type name to its declaration as seen from <paramref name="context"/>, walking the
    /// visibility ladder in order: the context's own <b>local</b> declarations, then a single
    /// <b>import</b> owner, then the single owner the <b>context map permits</b> an un-imported
    /// reference to (R14.1 — <c>conformist</c>, <c>shared-kernel</c>, <c>open-host</c>,
    /// <c>published-language</c>, <c>partnership</c>).
    /// </summary>
    /// <remarks>
    /// <para>Each rung is strictly narrower than the next, so an explicit statement of intent always
    /// outranks an inferred one: a local declaration shadows an import, an import shadows a permit.
    /// A relation that is <i>not</i> a permit kind (<c>anti-corruption-layer</c>,
    /// <c>customer-supplier</c>) grants no visibility at all.</para>
    /// <para><b>Ambiguity deliberately resolves to no answer.</b> Two import owners, or two
    /// map-permitted owners, return <c>false</c> rather than an arbitrary winner — the caller then
    /// reports an unresolved name instead of silently binding one of two same-named declarations.
    /// See <see cref="ResolveOwner(string, string?, string)"/> for the sibling policy that answers
    /// the different question of which module a name is <i>emitted</i> into, and which therefore
    /// must produce an owner even when ambiguous (it flags the tie-break instead).</para>
    /// <para>This is the one seam every context-aware caller resolves through — the validators, all
    /// seven code emitters, <see cref="Classify(string?, string)"/>,
    /// <see cref="TryGetDecl(string?, string, out TypeDecl)"/>,
    /// <see cref="TryGetMemberType(string?, string, string, out TypeRef)"/> — each of which falls back
    /// to the flat, last-declaration-wins <c>_byName</c> view when it answers <c>false</c>. The permit
    /// rung was missing until #1853, so a permit-visible type reached every one of those callers
    /// through that flat fallback, making the model's legality depend on <b>context source order</b>.
    /// That single gap is what surfaced construct-by-construct as #1632, #1711/#1715, #1739/#1797,
    /// #1796/#1816, #1834/#1844 and #1849/#1851. <b>A new context-aware call site belongs here, not on
    /// <c>_byName</c>:</b> reaching for the flat view directly is how that family kept re-opening.</para>
    /// </remarks>
    public bool TryGetDeclIn(string context, string typeName, out TypeDecl decl)
    {
        if (_declsByContext.TryGetValue(context, out Dictionary<string, TypeDecl>? local) && local.TryGetValue(typeName, out decl!))
        {
            return true;
        }

        if (_importsByContext.TryGetValue(context, out Dictionary<string, List<string>>? imports)
            && imports.TryGetValue(typeName, out List<string>? owners) && owners.Count == 1
            && _declsByContext.TryGetValue(owners[0], out Dictionary<string, TypeDecl>? theirs) && theirs.TryGetValue(typeName, out decl!))
        {
            return true;
        }

        // The map-permit rung. `DeclaringContextsOf` returns the empty singleton for a name no context
        // declares — by far the common miss here (primitives, collections, unknown names) — so that
        // case costs one dictionary probe and no allocation.
        if (SingleMapPermittedOwner(DeclaringContextsOf(typeName), context) is { } permitted
            && _declsByContext.TryGetValue(permitted, out Dictionary<string, TypeDecl>? permittedDecls)
            && permittedDecls.TryGetValue(typeName, out decl!))
        {
            return true;
        }

        decl = null!;
        return false;
    }

    /// <summary>
    /// Finds a member's declared type on a value/entity/event/enum declaration (entity <c>id</c> -&gt; its
    /// ID type; smart enum -&gt; its associated-data parameter, e.g. <c>symbol</c> on
    /// <c>enum Currency(symbol: String, decimals: Int)</c>).
    /// </summary>
    private static bool MemberTypeOf(TypeDecl decl, string memberName, out TypeRef type)
    {
        type = null!;
        IReadOnlyList<Member> members;
        switch (decl)
        {
            case ValueObjectDecl v:
                members = v.Members;
                break;
            case EventDecl ev:
                members = ev.Members;
                break;
            case IntegrationEventDecl ie:
                members = ie.Members;
                break;
            case EntityDecl e:
                if (memberName is "id" or "Id")
                {
                    type = new TypeRef(e.IdentityName);
                    return true;
                }
                members = e.Members;
                break;
            case EnumDecl en:
                // A smart enum's associated data reads like any other member (`currency.symbol`), so its
                // signature IS its member set. A bare-name enum has an empty signature and so resolves
                // nothing — which is exactly what makes every member access on one an unknown member.
                foreach (Param p in en.Signature)
                {
                    if (string.Equals(p.Name, memberName, StringComparison.Ordinal))
                    {
                        type = p.Type;
                        return true;
                    }
                }

                return false;
            default:
                return false;
        }

        foreach (Member m in members)
        {
            if (string.Equals(m.Name, memberName, StringComparison.Ordinal))
            {
                type = m.Type;
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Every type reference a context names: value/entity/event fields, command,
    /// factory and operation parameters, and operation return types. Used so an
    /// <c>*Id</c> (or other) type referenced only in a payload or a parameter is still
    /// indexed and emitted.
    /// </summary>
    public static IEnumerable<TypeRef> AllTypeRefsIn(ContextNode ctx)
    {
        foreach (TypeDecl t in ctx.AllTypeDecls())
        {
            switch (t)
            {
                case ValueObjectDecl v:
                    foreach (Member m in v.Members)
                    {
                        yield return m.Type;
                    }

                    break;
                case EntityDecl e:
                    foreach (Member m in e.Members)
                    {
                        yield return m.Type;
                    }

                    foreach (CommandDecl c in e.Commands)
                    {
                        foreach (Param p in c.Parameters)
                        {
                            yield return p.Type;
                        }
                    }

                    foreach (FactoryDecl f in e.Factories)
                    {
                        foreach (Param p in f.Parameters)
                        {
                            yield return p.Type;
                        }
                    }

                    break;
                case EventDecl ev:
                    foreach (Member m in ev.Members)
                    {
                        yield return m.Type;
                    }

                    break;
                case IntegrationEventDecl ie:
                    foreach (Member m in ie.Members)
                    {
                        yield return m.Type;
                    }

                    break;
                case AggregateDecl agg when agg.Repository is { } repo:
                    foreach (FinderDecl finder in repo.Finders)
                    {
                        yield return finder.ResultType;
                        foreach (Param p in finder.Parameters)
                        {
                            yield return p.Type;
                        }
                    }
                    break;
                case ReadModelDecl rm:
                    foreach (ReadModelField f in rm.Fields)
                    {
                        if (f.Type is not null)
                        {
                            yield return f.Type;
                        }
                    }

                    break;
                case QueryDecl q:
                    yield return q.ResultType;
                    foreach (Param p in q.Criteria)
                    {
                        yield return p.Type;
                    }

                    break;
            }
        }

        foreach (ServiceDecl svc in ctx.Services)
        {
            foreach (OperationDecl op in svc.Operations)
            {
                yield return op.ReturnType;
                foreach (Param p in op.Parameters)
                {
                    yield return p.Type;
                }
            }
            foreach (UseCaseDecl uc in svc.UseCases)
            {
                if (uc.ReturnType is not null)
                {
                    yield return uc.ReturnType;
                }

                foreach (Param p in uc.Parameters)
                {
                    yield return p.Type;
                }
            }
        }
    }

    private void IndexSpec(SpecDecl spec)
    {
        if (!_specsByTarget.TryGetValue(spec.TargetType, out Dictionary<string, SpecDecl>? map))
        {
            _specsByTarget[spec.TargetType] = map = new Dictionary<string, SpecDecl>(StringComparer.Ordinal);
        }

        map[spec.Name] = spec; // last wins on a duplicate (the validator reports it)
    }

    /// <summary>The specs declared over <paramref name="targetType"/>, by spec name.</summary>
    public IReadOnlyDictionary<string, SpecDecl> SpecsFor(string targetType) =>
        _specsByTarget.TryGetValue(targetType, out Dictionary<string, SpecDecl>? map) ? map : NoSpecs;

    /// <summary>Looks up the spec named <paramref name="name"/> declared over <paramref name="targetType"/>.</summary>
    public bool TryGetSpec(string targetType, string name, out SpecDecl spec)
    {
        spec = null!;
        return _specsByTarget.TryGetValue(targetType, out Dictionary<string, SpecDecl>? map) && map.TryGetValue(name, out spec!);
    }

    /// <summary>Every spec declared in the model.</summary>
    public IEnumerable<SpecDecl> AllSpecs() => _specsByTarget.Values.SelectMany(m => m.Values);

    /// <summary>True when <paramref name="name"/> is a spec on any target type.</summary>
    public bool IsAnySpec(string name)
    {
        foreach (Dictionary<string, SpecDecl> map in _specsByTarget.Values)
        {
            if (map.ContainsKey(name))
            {
                return true;
            }
        }

        return false;
    }

    private void IndexType(TypeDecl t)
    {
        _byName[t.Name] = t;
        if (t is AggregateDecl agg)
        {
            foreach (TypeDecl nested in agg.Types)
            {
                IndexType(nested);
            }
        }
    }

    /// <summary>Invokes <paramref name="note"/> for every type name within a (possibly generic) type reference.</summary>
    private static void NoteIdNamesIn(TypeRef tr, Action<string> note)
    {
        note(tr.Name);
        if (tr.Element is not null)
        {
            NoteIdNamesIn(tr.Element, note);
        }

        if (tr.Value is not null)
        {
            NoteIdNamesIn(tr.Value, note);
        }
    }

    private void NoteIdReferences(TypeRef type)
    {
        if (type.Element is not null)
        {
            NoteIdReferences(type.Element);
        }

        if (type.Value is not null)
        {
            NoteIdReferences(type.Value);
        }

        if (!_byName.ContainsKey(type.Name) && IsIdConvention(type.Name))
        {
            _idTypeNames.Add(type.Name);
        }
    }

    /// <summary>True when <paramref name="name"/> follows the ID naming convention.</summary>
    public static bool IsIdConvention(string name) =>
        name.Length > 2 && name.EndsWith("Id", StringComparison.Ordinal) && char.IsUpper(name[0]);

    /// <summary>
    /// Every declared type across all contexts and aggregates.
    /// </summary>
    /// <remarks>
    /// Enumerates the per-context registry (<c>_declsByContext</c>) rather than the flat,
    /// last-write-wins <c>_byName</c> view, because R13.2 lets two bounded contexts each legally
    /// declare a type with the same simple name (uniqueness is enforced PER CONTEXT, not globally).
    /// Walking <c>_byName</c> made the losing context's declaration <b>entirely invisible</b> — so
    /// every index built by iterating this method (chiefly <see cref="EnumsDeclaring"/> /
    /// <c>_enumMemberToType</c>) silently dropped it (issue #1632).
    /// For a model with no cross-context name collision this yields exactly the same declarations in
    /// the same order as before: <c>_byName</c> is filled by <see cref="IndexType"/> walking
    /// <c>ctx.Types</c> pre-order into each aggregate, <c>_declsByContext</c> by
    /// <c>ctx.AllTypeDecls()</c> doing the identical walk, over the same <c>model.Contexts</c>
    /// sequence — so only a genuine collision adds an entry. (Both the old and the new enumeration
    /// order rest on <see cref="Dictionary{TKey,TValue}"/> enumerating in insertion order, which holds
    /// absent removals — there are none — but is an implementation detail rather than a contract; the
    /// snapshot suite is the real guard.)
    /// <para><b>Ordering requirement:</b> this reads <c>_declsByContext</c>, so it must not be called
    /// from the constructor before step 1b has filled it. Today's two in-constructor callers (steps 2
    /// and 4) both run after.</para>
    /// </remarks>
    public IEnumerable<TypeDecl> AllTypes()
    {
        // Reference equality, not the record's structural Equals: two contexts can legally declare
        // identically-shaped types, and collapsing those would reintroduce the very drop this fixes.
        var seen = new HashSet<TypeDecl>(ReferenceEqualityComparer.Instance);
        foreach (Dictionary<string, TypeDecl> declsByType in _declsByContext.Values)
        {
            foreach (TypeDecl decl in declsByType.Values)
            {
                if (seen.Add(decl))
                {
                    yield return decl;
                }
            }
        }

        // Unreachable for any model the compiler itself builds — KoineCompilation.Merge folds
        // same-named contexts into one, so `_declsByContext[ctx.Name]` can't clobber and it covers
        // exactly what `_byName` does. It IS reachable for a hand-built KoineModel carrying two
        // ContextNodes with the same Name (the public `new ModelIndex(model)` /
        // `SemanticValidator.Validate(model)` entry points don't go through Merge), where the loop
        // above would keep only the last. Cheap insurance that this can only ever ADD visibility.
        foreach (TypeDecl decl in _byName.Values)
        {
            if (seen.Add(decl))
            {
                yield return decl;
            }
        }
    }

    // Lazy: reads _declsByContext, so it must not be built from the constructor before that is filled.
    private Dictionary<string, EntityDecl>? _firstEntityByIdentity;

    /// <summary>
    /// The entity that declares <c>identified by <paramref name="idName"/></c>, resolved in
    /// <paramref name="context"/> first so a same-named entity in another context can't win by
    /// enumeration order (#1740). Falls back to the first global match (<see cref="AllTypes"/> order)
    /// when <paramref name="context"/> is null or declares no such identity; null when no entity does.
    /// </summary>
    public EntityDecl? EntityDeclaringIdentity(string? context, string idName)
    {
        if (context is not null && _declsByContext.TryGetValue(context, out Dictionary<string, TypeDecl>? local))
        {
            foreach (TypeDecl d in local.Values)
            {
                if (d is EntityDecl e && string.Equals(e.IdentityName, idName, StringComparison.Ordinal))
                {
                    return e;
                }
            }
        }

        if (_firstEntityByIdentity is null)
        {
            var map = new Dictionary<string, EntityDecl>(StringComparer.Ordinal);
            foreach (EntityDecl e in AllTypes().OfType<EntityDecl>())
            {
                map.TryAdd(e.IdentityName, e);
            }

            _firstEntityByIdentity = map;
        }

        return _firstEntityByIdentity.GetValueOrDefault(idName);
    }

    public bool TryGetDecl(string typeName, out TypeDecl decl) => _byName.TryGetValue(typeName, out decl!);

    /// <summary>
    /// Resolves a type's declaration with <paramref name="context"/>-aware resolution (R13.2),
    /// mirroring <see cref="Classify(string?, string)"/>: the named type is resolved in that
    /// context's scope first (local, then an unambiguous import), falling back to the global,
    /// flat lookup — so a same-named type declared in another context can't be returned instead
    /// (#1711).
    /// </summary>
    public bool TryGetDecl(string? context, string typeName, out TypeDecl decl)
    {
        if (context is not null && TryGetDeclIn(context, typeName, out decl))
        {
            return true;
        }

        return TryGetDecl(typeName, out decl);
    }

    /// <summary>All names a type reference could legally resolve to (for suggestions).</summary>
    public IEnumerable<string> CandidateTypeNames =>
        _byName.Keys
            .Concat(Primitives)
            .Concat(new[] { ListTypeName, SetTypeName, MapTypeName, RangeTypeName })
            .Concat(_idTypeNames)
            .Distinct(StringComparer.Ordinal);

    /// <summary>
    /// The declared member names of a value/entity/enum type (for suggestions) — for a smart enum, its
    /// associated-data parameters, the same set <see cref="MemberTypeOf"/> resolves against.
    /// <para>
    /// NOT the same list as <see cref="EnumDecl.MemberNames"/>, which is the enum's VARIANT names: for
    /// <c>enum Currency(symbol: String, decimals: Int) { EUR("€", 2) }</c> this returns
    /// <c>symbol</c>/<c>decimals</c> (what a <c>currency.x</c> access may name) while
    /// <see cref="EnumDecl.MemberNames"/> returns <c>EUR</c> (what a <c>Currency.X</c> qualified
    /// reference may name). Reach for whichever question you are actually asking.
    /// </para>
    /// </summary>
    public IEnumerable<string> MemberNames(string typeName) => _byName.TryGetValue(typeName, out TypeDecl? decl)
        ? MemberNamesOf(decl)
        : Enumerable.Empty<string>();

    /// <summary>
    /// The declared member names of a type with <paramref name="context"/>-aware type resolution
    /// (R13.2), mirroring <see cref="Classify(string?, string)"/>: the named type is resolved in that
    /// context's scope first (local, then an unambiguous import), falling back to the global, flat
    /// view — so a <c>Money</c> declared in two contexts lists the members of the right one at each
    /// reference site (#1897).
    /// </summary>
    public IEnumerable<string> MemberNames(string? context, string typeName) =>
        context is not null && TryGetDeclIn(context, typeName, out TypeDecl decl)
            ? MemberNamesOf(decl)
            : MemberNames(typeName);

    /// <summary>
    /// The declared member names of an ALREADY-RESOLVED declaration — the name-free core both
    /// <see cref="MemberNames(string)"/> overloads share. Prefer this when you are holding the
    /// <see cref="TypeDecl"/> itself: re-looking the name up would push it back through the flat,
    /// last-declaration-wins <c>_byName</c> view and silently answer for a same-named declaration in
    /// another context (#1897).
    /// </summary>
    public static IEnumerable<string> MemberNamesOf(TypeDecl decl) => decl switch
    {
        ValueObjectDecl v => v.Members.Select(m => m.Name),
        EntityDecl e => e.Members.Select(m => m.Name),
        EnumDecl en => en.Signature.Select(p => p.Name),
        _ => Enumerable.Empty<string>()
    };

    // ------------------------------------------------------------------------
    // Cross-context resolution & namespaces (R13.2 / R13.3)
    // ------------------------------------------------------------------------

    /// <summary>How a type reference resolves from a given context.</summary>
    public enum RefKind
    {
        Resolved,
        UnimportedCrossContext,
        Ambiguous,
        UnknownContext,
        NotExported,
        Unknown
    }

    /// <summary>The outcome of resolving a reference, plus the candidate contexts (for the message).</summary>
    public readonly record struct RefResolution(RefKind Kind, IReadOnlyList<string> Candidates);

    /// <summary>
    /// The result of <see cref="ResolveOwner(string, string)"/>: the single bounded context whose module
    /// qualifies a reference (<c>null</c> when the name is not a context-homed declared type), plus
    /// <paramref name="WasAmbiguous"/> — <c>true</c> only when that owner was picked by the multi-owner
    /// ordinal-least tie-break (no explicit qualifier, single import, or single map-permit determined it),
    /// which is exactly the KOI1419 "ambiguous multi-owner reference" case. Every other outcome
    /// (shared-kernel, not-declared, #437 local bind, unique owner) carries <c>WasAmbiguous = false</c>.
    /// Purely target-agnostic model data (context names + a bool), so both the emitters and the semantic
    /// validator can share this one decision instead of re-deriving it.
    /// </summary>
    public readonly record struct OwnerResolution(string? Owner, bool WasAmbiguous);

    /// <summary>True when <paramref name="name"/> is a declared bounded context.</summary>
    public bool IsContext(string name) => _contextNames.Contains(name);

    /// <summary>True when <paramref name="context"/> declares a type named <paramref name="typeName"/>.</summary>
    public bool DeclaresType(string context, string typeName) =>
        _namespaceByContextType.TryGetValue(context, out Dictionary<string, string>? m) && m.ContainsKey(typeName);

    /// <summary>The contexts that declare a type with this simple name.</summary>
    public IReadOnlyList<string> DeclaringContextsOf(string typeName) =>
        _declaringContexts.TryGetValue(typeName, out List<string>? l) ? l : Array.Empty<string>();

    /// <summary>
    /// The single bounded context whose module a reference to <paramref name="koineName"/> from
    /// <paramref name="referencingContext"/> qualifies to — the one, target-agnostic owner-resolution
    /// policy every flat-module emitter (Rust <c>crate::&lt;owner&gt;::T</c>, Java <c>&lt;ownerPackage&gt;.T</c>)
    /// delegates to (issue #1091) — carried in an <see cref="OwnerResolution"/> together with whether the
    /// choice was the ambiguous multi-owner tie-break. It resolves the previously-uncovered
    /// <b>multi-owner</b> case: a type declared in more than one context and referenced from a THIRD,
    /// which the mappers used to degrade to a bare, unresolvable name.
    ///
    /// <para>The policy, in order:</para>
    /// <list type="number">
    ///   <item>a <b>shared-kernel</b> type stays homed in its one canonical kernel owner's module,
    ///   regardless of the referencing context (R14.2, unchanged);</item>
    ///   <item>a name declared by no context has no qualifiable owner (<c>null</c>) — primitives, the
    ///   <c>*Id</c> convention, and genuinely-unknown names are re-materialized/handled locally;</item>
    ///   <item>an <b>explicit <c>Context.T</c> qualifier</b> the modeller wrote wins — when it names an
    ///   actual declaring context of the type (a stale/unknown qualifier is ignored here and surfaced by
    ///   <see cref="ResolveReference"/>);</item>
    ///   <item>a reference from <b>within one of the type's own owning contexts</b> binds to that local
    ///   sibling (#437), so the referencing context itself is returned (the mapper then emits a bare
    ///   name because the owner and current module match);</item>
    ///   <item>a <b>uniquely-owned</b> type resolves to its single owner (unchanged);</item>
    ///   <item>a <b>multi-owner</b> type referenced from a third context resolves deterministically: to
    ///   the single context the name is <b>imported</b> from, else the single context the <b>context map
    ///   permits</b> it from without an import (conformist / open-host / published-language / partnership /
    ///   shared-kernel), else — genuinely ambiguous — to the <b>ordinal-least</b> declaring context, a
    ///   stable choice independent of declaration order so output is reproducible build-to-build.</item>
    /// </list>
    ///
    /// <para><see cref="OwnerResolution.WasAmbiguous"/> is <c>true</c> <b>only</b> for that last
    /// ordinal-least tie-break — the genuinely-ambiguous case KOI1419 surfaces — and <c>false</c> for
    /// every deterministic outcome above (including an explicit qualifier, a single import, and a single
    /// map-permit, each of which pins the owner unambiguously).</para>
    ///
    /// <para>Purely model data (context names, no target syntax), so it lives here next to
    /// <see cref="DeclaringContextsOf"/> / <see cref="IsSharedKernelType"/> / <see cref="KernelOwnerOfType"/>
    /// and is reachable by both the emitters and the semantic validator without inverting the layering.</para>
    /// </summary>
    public OwnerResolution ResolveOwner(string koineName, string? qualifier, string referencingContext)
    {
        // 1. A shared-kernel type is physically emitted into one canonical owner's module (R14.2) —
        //    resolved the same from any context, so this precedes every other rule.
        if (IsSharedKernelType(koineName) && KernelOwnerOfType(koineName) is { } kernelOwner)
        {
            return new OwnerResolution(kernelOwner, WasAmbiguous: false);
        }

        IReadOnlyList<string> declaring = DeclaringContextsOf(koineName);
        if (declaring.Count == 0)
        {
            return new OwnerResolution(null, WasAmbiguous: false);   // not a context-homed declared type
        }

        // 2. An explicit Context.T qualifier the modeller wrote pins the owner — provided it actually
        //    declares the type. An unknown/stale qualifier falls through (ResolveReference reports it).
        if (qualifier is { } q && ContainsOrdinal(declaring, q))
        {
            return new OwnerResolution(q, WasAmbiguous: false);
        }

        // 3. #437: a reference from within one of the type's own owning contexts binds locally.
        if (ContainsOrdinal(declaring, referencingContext))
        {
            return new OwnerResolution(referencingContext, WasAmbiguous: false);
        }

        // 4. Uniquely owned — unchanged.
        if (declaring.Count == 1)
        {
            return new OwnerResolution(declaring[0], WasAmbiguous: false);
        }

        // 5. Multi-owner from a third context. Prefer the single imported owner (the reference binds
        //    there, so any other choice would qualify to a DIFFERENT same-named type)...
        IReadOnlyList<string> importOwners = ImportOwnersOf(referencingContext, koineName);
        if (importOwners.Count == 1 && ContainsOrdinal(declaring, importOwners[0]))
        {
            return new OwnerResolution(importOwners[0], WasAmbiguous: false);
        }

        // ...else the single owner the context map permits an un-imported reference to (mirrors what
        //    ResolveReference already honors for binding), which likewise determines the owner...
        if (SingleMapPermittedOwner(declaring, referencingContext) is { } permitted)
        {
            return new OwnerResolution(permitted, WasAmbiguous: false);
        }

        // ...else it is genuinely ambiguous: fall back to the stable ordinal-least declaring context and
        //    flag the choice so KOI1419 surfaces it.
        return new OwnerResolution(OrdinalLeast(declaring), WasAmbiguous: true);
    }

    /// <summary>
    /// The owner + ambiguity for a reference carrying no explicit qualifier — a thin delegator to
    /// <see cref="ResolveOwner(string, string?, string)"/> (<paramref name="qualifier"/> <c>null</c>).
    /// </summary>
    public OwnerResolution ResolveOwner(string koineName, string referencingContext) =>
        ResolveOwner(koineName, qualifier: null, referencingContext);

    /// <summary>
    /// The single declaring context the context map permits <paramref name="referencingContext"/> to
    /// reference without an import (R14.1), or <c>null</c> when none — or more than one — does (the
    /// latter is not determinate, so it stays the ambiguous ordinal-fallback case).
    /// </summary>
    /// <remarks>
    /// <paramref name="referencingContext"/> is never its own permitted owner: a context either
    /// declares the name — which both callers settle before reaching here — or it does not. Skipping
    /// it explicitly matters because a self-relation is only <i>diagnosed</i> by
    /// <c>ContextMapValidator</c>, not removed from <c>_relations</c>, so on an erroneous model
    /// <see cref="MapPermitsReference"/> can answer <c>true</c> for a context against itself and
    /// poison the single-owner count.
    /// </remarks>
    private string? SingleMapPermittedOwner(IReadOnlyList<string> declaring, string referencingContext)
    {
        string? only = null;
        foreach (var upstream in declaring)
        {
            if (string.Equals(upstream, referencingContext, StringComparison.Ordinal)
                || !MapPermitsReference(referencingContext, upstream))
            {
                continue;
            }

            if (only is not null)
            {
                return null;   // two permitted owners — ambiguous, fall through to the ordinal tie-break
            }

            only = upstream;
        }

        return only;
    }

    /// <summary>The ordinal-least element of a non-empty context list (a stable, allocation-free min).</summary>
    private static string OrdinalLeast(IReadOnlyList<string> contexts)
    {
        var least = contexts[0];
        for (var i = 1; i < contexts.Count; i++)
        {
            if (string.CompareOrdinal(contexts[i], least) < 0)
            {
                least = contexts[i];
            }
        }

        return least;
    }

    private static bool ContainsOrdinal(IReadOnlyList<string> contexts, string value)
    {
        foreach (var c in contexts)
        {
            if (string.Equals(c, value, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // ---- Context map, shared kernel & integration events (R14) -------------

    /// <summary>Every relation on the context map whose endpoints are declared contexts.</summary>
    public IReadOnlyList<ContextRelation> Relations => _relations;

    /// <summary>The (deterministic) namespace a shared-kernel type pair emits into.</summary>
    public static string KernelNamespaceOf(string a, string b)
    {
        var (lo, hi) = string.CompareOrdinal(a, b) <= 0 ? (a, b) : (b, a);
        return $"{lo}__{hi}.Kernel";
    }

    /// <summary>True when <paramref name="name"/> is a shared-kernel type (emitted into a kernel namespace).</summary>
    public bool IsSharedKernelType(string name) => _kernelNamespaceByType.ContainsKey(name);

    /// <summary>The kernel namespace a shared type emits into, or <c>null</c> when it is not shared.</summary>
    public string? KernelNamespaceOfType(string name) =>
        _kernelNamespaceByType.TryGetValue(name, out var ns) ? ns : null;

    /// <summary>The single context responsible for emitting a shared type (else <c>null</c>).</summary>
    public string? KernelOwnerOfType(string name) =>
        _kernelOwnerByType.TryGetValue(name, out var owner) ? owner : null;

    /// <summary>True when <paramref name="context"/> may reference shared type <paramref name="name"/> without an import.</summary>
    public bool IsKernelVisibleFrom(string context, string name) =>
        _kernelVisibleByContext.TryGetValue(context, out HashSet<string>? s) && s.Contains(name);

    /// <summary>True when <paramref name="ns"/> is a dedicated shared-kernel namespace.</summary>
    public bool IsKernelNamespace(string ns) => _kernelNamespaces.ContainsKey(ns);

    /// <summary>
    /// For the emitter: every type name a kernel file may reference (its partner contexts' visible
    /// types), mapped to the namespace it lives in. Lets a kernel type that depends on an
    /// owner-local (non-shared) type get a precise <c>using</c> — the kernel namespace is not a
    /// real context, so <see cref="VisibleTypeNamespaces"/> cannot be used directly.
    /// </summary>
    public IReadOnlyDictionary<string, string> KernelVisibleTypeNamespaces(string kernelNs)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (_kernelNamespaces.TryGetValue(kernelNs, out List<string>? partners))
        {
            foreach (var partner in partners)
            {
                foreach (var (name, ns) in VisibleTypeNamespaces(partner))
                {
                    result[name] = ns;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// True when the context map authorizes <paramref name="fromContext"/> to reference a type
    /// owned by <paramref name="upstream"/> WITHOUT an import (R14.1): a conformist, shared-kernel,
    /// open-host, published-language, or partnership relation between them.
    /// </summary>
    public bool MapPermitsReference(string fromContext, string upstream)
    {
        foreach (ContextRelation r in _relations)
        {
            if (!PermitKinds.Contains(r.Kind))
            {
                continue;
            }

            // Directed: downstream (fromContext) may see upstream's types. Bidirectional: either way.
            var match = (r.Downstream == fromContext && r.Upstream == upstream)
                        || (r.IsBidirectional && r.Upstream == fromContext && r.Downstream == upstream);
            if (match)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>True when any relation relates the two contexts (either direction).</summary>
    public bool ArePartners(string a, string b) =>
        _relations.Any(r => (r.Upstream == a && r.Downstream == b) || (r.Upstream == b && r.Downstream == a));

    /// <summary>True when an anti-corruption-layer relation is declared with this exact direction (upstream -&gt; downstream).</summary>
    public bool HasAclRelation(string upstream, string downstream)
    {
        foreach (ContextRelation r in _relations)
        {
            if (r.Kind == ContextRelationKind.AntiCorruptionLayer
                && r.Upstream == upstream && r.Downstream == downstream)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>The context(s) a type name is imported from into <paramref name="fromContext"/> (R13.2).</summary>
    public IReadOnlyList<string> ImportOwnersOf(string fromContext, string name) =>
        _importsByContext.TryGetValue(fromContext, out Dictionary<string, List<string>>? m) && m.TryGetValue(name, out List<string>? owners)
            ? owners : Array.Empty<string>();

    /// <summary>The relation, if any, with <paramref name="downstream"/> as the downstream of <paramref name="upstream"/>.</summary>
    public ContextRelation? RelationFor(string downstream, string upstream) =>
        _relations.FirstOrDefault(r =>
            (r.Downstream == downstream && r.Upstream == upstream)
            || (r.IsBidirectional && r.Upstream == downstream && r.Downstream == upstream));

    /// <summary>True when <paramref name="context"/> publishes integration event <paramref name="eventName"/>.</summary>
    public bool PublishesEvent(string context, string eventName) =>
        _publishedByContext.TryGetValue(context, out HashSet<string>? s) && s.Contains(eventName);

    /// <summary>True when <paramref name="context"/> declares <paramref name="typeName"/> as an integration event.</summary>
    public bool IsIntegrationEventIn(string context, string typeName) =>
        TryGetDeclIn(context, typeName, out TypeDecl decl) && decl is IntegrationEventDecl
        || _declsByContext.TryGetValue(context, out Dictionary<string, TypeDecl>? local) && local.TryGetValue(typeName, out TypeDecl? d) && d is IntegrationEventDecl;

    /// <summary>
    /// True when the map authorizes <paramref name="subscriber"/> to consume integration events
    /// published by <paramref name="publisher"/> (R14.3): the publisher is the upstream of an
    /// open-host, published-language, or customer-supplier relation to the subscriber.
    /// </summary>
    public bool MaySubscribe(string publisher, string subscriber)
    {
        foreach (ContextRelation r in _relations)
        {
            var kindOk = r.Kind is ContextRelationKind.OpenHost
                or ContextRelationKind.PublishedLanguage or ContextRelationKind.CustomerSupplier;
            if (!kindOk)
            {
                continue;
            }

            if (r.Upstream == publisher && r.Downstream == subscriber)
            {
                return true;
            }

            if (r.IsBidirectional && r.Downstream == publisher && r.Upstream == subscriber)
            {
                return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True when subscriber context <paramref name="subscriberContext"/> subscribes to integration
    /// events sharing the short name <paramref name="eventShortName"/> from two or more distinct
    /// publishers (R14.3, #420). Every emitter derives the subscriber handler seam from the bare event
    /// short name (<c>IHandle&lt;Event&gt;</c> / <c>Handle&lt;Event&gt;</c>), so such a model would emit
    /// two seams at one path unless the colliding ones are qualified by their publisher. This is the
    /// single, target-agnostic detection each emitter consults before deciding to qualify; the naming
    /// convention stays in each <c>Emit/&lt;Target&gt;/</c>. Deterministic; a pure model query.
    /// </summary>
    public bool SubscriptionEventNameIsAmbiguous(string subscriberContext, string eventShortName)
    {
        ContextNode? ctx = Model.Contexts.FirstOrDefault(c => c.Name == subscriberContext);
        if (ctx is null)
        {
            return false;
        }

        var publishers = new HashSet<string>(StringComparer.Ordinal);
        foreach (SubscribeDecl s in ctx.Subscribes)
        {
            if (s.EventName == eventShortName)
            {
                publishers.Add(s.Context);
            }
        }

        return publishers.Count >= 2;
    }

    // ---- Call graph (derived: command emits & policy reactions) ------------

    /// <summary>
    /// The domain events the command named <paramref name="commandName"/> on entity type
    /// <paramref name="targetType"/> emits (its <c>emit E(…)</c> statements). Empty for an
    /// unknown entity/command. Factory emits are out of scope (these keys are command names).
    /// </summary>
    public IReadOnlyList<string> EventsEmittedBy(string targetType, string commandName) =>
        EmitsByCommand.TryGetValue((targetType, commandName), out List<string>? events) ? events : Array.Empty<string>();

    /// <summary>
    /// The reverse edge: every <c>(entityType, commandName)</c> whose command body emits
    /// <paramref name="eventName"/>. Empty for an event no command emits.
    /// </summary>
    public IReadOnlyList<(string targetType, string commandName)> CommandsEmitting(string eventName) =>
        CommandsByEvent.TryGetValue(eventName, out List<(string, string)>? commands) ? commands : Array.Empty<(string, string)>();

    /// <summary>
    /// The integration events the command <paramref name="commandName"/> on <paramref name="targetType"/>
    /// publishes (its <c>publish E(…)</c> statements, ADR 0019), in source order. A graph parallel to, and
    /// deliberately never merged with, <see cref="EventsEmittedBy"/>. Empty for an unknown entity/command.
    /// </summary>
    public IReadOnlyList<string> IntegrationEventsPublishedBy(string targetType, string commandName) =>
        PublishGraph.forward.TryGetValue((targetType, commandName), out List<string>? events) ? events : Array.Empty<string>();

    /// <summary>The reverse of <see cref="IntegrationEventsPublishedBy"/>: every command whose body publishes <paramref name="eventName"/>.</summary>
    public IReadOnlyList<(string targetType, string commandName)> CommandsPublishing(string eventName) =>
        PublishGraph.reverse.TryGetValue(eventName, out List<(string, string)>? commands) ? commands : Array.Empty<(string, string)>();

    private (Dictionary<(string, string), List<string>> forward, Dictionary<string, List<(string, string)>> reverse)? _publishGraph;

    private (Dictionary<(string, string), List<string>> forward, Dictionary<string, List<(string, string)>> reverse) PublishGraph => _publishGraph ??= BuildPublishGraph();

    private (Dictionary<(string, string), List<string>> forward, Dictionary<string, List<(string, string)>> reverse) BuildPublishGraph()
    {
        var forward = new Dictionary<(string, string), List<string>>();
        var reverse = new Dictionary<string, List<(string, string)>>(StringComparer.Ordinal);
        foreach (ContextNode ctx in Model.Contexts)
        {
            foreach (EntityDecl entity in ctx.AllTypeDecls().OfType<EntityDecl>())
            {
                foreach (CommandDecl command in entity.Commands)
                {
                    var key = (entity.Name, command.Name);
                    foreach (PublishClause publish in command.Body.OfType<PublishClause>())
                    {
                        if (!forward.TryGetValue(key, out List<string>? events))
                        {
                            forward[key] = events = new List<string>();
                        }

                        if (!events.Contains(publish.EventName))
                        {
                            events.Add(publish.EventName);
                        }

                        if (!reverse.TryGetValue(publish.EventName, out List<(string, string)>? commands))
                        {
                            reverse[publish.EventName] = commands = new List<(string, string)>();
                        }

                        if (!commands.Contains(key))
                        {
                            commands.Add(key);
                        }
                    }
                }
            }
        }

        return (forward, reverse);
    }

    /// <summary>
    /// The reaction targets of every policy that reacts to <paramref name="context"/>'s
    /// <paramref name="eventName"/>: the <c>(TargetType, CommandName)</c> each such <c>PolicyDecl</c>
    /// invokes. R13.2 lets two bounded contexts each legally declare an event with the same simple
    /// name and a different payload, so the event is resolved by declaration identity — the same
    /// context-first-then-flat-fallback ladder <see cref="TryGetDecl(string?, string, out TypeDecl)"/>
    /// uses, and the same rule <c>ScenarioFanOutResolver</c> established for policy matching (#1854) —
    /// not merged across the whole model by bare name (#1876). Empty for an unknown context, an
    /// unknown event, or an event no policy reacts to; never throws.
    /// </summary>
    public IReadOnlyList<(string targetType, string commandName)> PoliciesTriggeredByEvent(string context, string eventName)
    {
        if (!TryGetDecl(context, eventName, out TypeDecl requestedDecl))
        {
            return Array.Empty<(string, string)>();
        }

        var key = (DeclaringContextOf(requestedDecl), requestedDecl.Name);
        return PolicyReactionsByEvent.TryGetValue(key, out List<(string, string)>? reactions) ? reactions : Array.Empty<(string, string)>();
    }

    private Dictionary<(string, string), List<string>> EmitsByCommand { get => field ??= BuildEmitGraph().forward; set; }

    private Dictionary<string, List<(string, string)>> CommandsByEvent { get => field ??= BuildEmitGraph().reverse; set; }

    private Dictionary<(string Context, string EventName), List<(string, string)>> PolicyReactionsByEvent => field ??= BuildPolicyGraph();

    /// <summary>
    /// The bounded context that DECLARES <paramref name="decl"/>, found by REFERENCE rather than by
    /// re-deriving it from <paramref name="decl"/>'s simple name (which two contexts may share under
    /// R13.2, and which <see cref="DeclaringContextsOf(string)"/> alone therefore cannot disambiguate).
    /// Empty when <paramref name="decl"/> is (unexpectedly) not reachable from any context in the model.
    /// Internal (not public API): <c>KoineLanguageService.OutgoingCalls</c> reuses it to resolve an
    /// already-known <c>EventDecl</c>'s owning context for <see cref="PoliciesTriggeredByEvent"/>.
    /// </summary>
    internal string DeclaringContextOf(TypeDecl decl)
    {
        foreach (KeyValuePair<string, Dictionary<string, TypeDecl>> ctx in _declsByContext)
        {
            if (ctx.Value.TryGetValue(decl.Name, out TypeDecl? candidate) && ReferenceEquals(candidate, decl))
            {
                return ctx.Key;
            }
        }

        return string.Empty;
    }

    /// <summary>
    /// Builds both directions of the command-emit graph in one pass and caches them together (the
    /// reverse map is just the forward map transposed, so they share the walk). Edges are deduped.
    /// </summary>
    private (Dictionary<(string, string), List<string>> forward, Dictionary<string, List<(string, string)>> reverse) BuildEmitGraph()
    {
        var forward = new Dictionary<(string, string), List<string>>();
        var reverse = new Dictionary<string, List<(string, string)>>(StringComparer.Ordinal);

        foreach (ContextNode ctx in Model.Contexts)
        {
            foreach (EntityDecl entity in ctx.AllTypeDecls().OfType<EntityDecl>())
            {
                foreach (CommandDecl command in entity.Commands)
                {
                    var key = (entity.Name, command.Name);
                    foreach (CommandStmt stmt in command.Body)
                    {
                        if (stmt is not EmitClause emit)
                        {
                            continue;
                        }

                        if (!forward.TryGetValue(key, out List<string>? events))
                        {
                            forward[key] = events = new List<string>();
                        }

                        if (!events.Contains(emit.EventName))
                        {
                            events.Add(emit.EventName);
                        }

                        if (!reverse.TryGetValue(emit.EventName, out List<(string, string)>? commands))
                        {
                            reverse[emit.EventName] = commands = new List<(string, string)>();
                        }

                        if (!commands.Contains(key))
                        {
                            commands.Add(key);
                        }
                    }
                }
            }
        }

        EmitsByCommand = forward;
        CommandsByEvent = reverse;
        return (forward, reverse);
    }

    /// <summary>
    /// Builds the event -&gt; policy-reaction graph (deduped edges), keyed by <c>(Context, EventName)</c>
    /// rather than a bare event name: R13.2 lets two bounded contexts each legally declare an event
    /// with the same simple name, so a flat key would silently merge unrelated events' reactions
    /// (#1876). Each policy's trigger is resolved from ITS OWN declaring context via
    /// <see cref="TryGetDecl(string?, string, out TypeDecl)"/> — the same context-first-then-flat-
    /// fallback ladder the validator and every code emitter use (#1849), not <see cref="TryGetDeclIn"/>
    /// alone — and the entry is keyed by that resolved declaration's OWN owning context (via
    /// <see cref="DeclaringContextOf"/>), which may differ from the policy's own context for an
    /// imported or context-map-permit-visible trigger. A policy whose trigger doesn't resolve at all
    /// is already a validation error elsewhere and contributes nothing here.
    /// </summary>
    private Dictionary<(string Context, string EventName), List<(string, string)>> BuildPolicyGraph()
    {
        var byEvent = new Dictionary<(string, string), List<(string, string)>>();
        foreach (ContextNode ctx in Model.Contexts)
        {
            foreach (PolicyDecl policy in ctx.Policies)
            {
                if (!TryGetDecl(ctx.Name, policy.EventName, out TypeDecl triggerDecl))
                {
                    continue;
                }

                var key = (DeclaringContextOf(triggerDecl), triggerDecl.Name);
                var edge = (policy.Reaction.TargetType, policy.Reaction.CommandName);
                if (!byEvent.TryGetValue(key, out List<(string, string)>? reactions))
                {
                    byEvent[key] = reactions = new List<(string, string)>();
                }

                if (!reactions.Contains(edge))
                {
                    reactions.Add(edge);
                }
            }
        }

        return byEvent;
    }

    /// <summary>The C# namespace a context+module-path emits into (e.g. <c>Billing.Pricing</c>).</summary>
    public static string NamespaceOf(string context, IReadOnlyList<string> modulePath) =>
        modulePath.Count == 0 ? context : context + "." + string.Join(".", modulePath);

    /// <summary>
    /// The namespace a type emits into, as declared in <paramref name="context"/> (or null). A
    /// shared-kernel type resolves to its dedicated kernel namespace regardless of context (R14.2).
    /// </summary>
    public string? NamespaceOfTypeIn(string context, string typeName) =>
        _kernelNamespaceByType.TryGetValue(typeName, out var kernelNs) ? kernelNs
        : _namespaceByContextType.TryGetValue(context, out Dictionary<string, string>? m) && m.TryGetValue(typeName, out var ns) ? ns
        : null;

    /// <summary>
    /// For the emitter: every type name visible from <paramref name="context"/> (its own types,
    /// across all modules, plus unambiguously-imported foreign types) mapped to the namespace it
    /// lives in. Used to compute the precise <c>using</c> set for a file (R13.2/R13.3).
    /// </summary>
    public IReadOnlyDictionary<string, string> VisibleTypeNamespaces(string context)
    {
        if (_visibleTypeNamespacesCache.TryGetValue(context, out IReadOnlyDictionary<string, string>? cached))
        {
            return cached;
        }

        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (_namespaceByContextType.TryGetValue(context, out Dictionary<string, string>? local))
        {
            foreach (KeyValuePair<string, string> kv in local)
            {
                // A shared-kernel type lives in its kernel namespace, not this context's (R14.2).
                result[kv.Key] = _kernelNamespaceByType.TryGetValue(kv.Key, out var kns) ? kns : kv.Value;
            }
        }

        if (_importsByContext.TryGetValue(context, out Dictionary<string, List<string>>? imported))
        {
            foreach (KeyValuePair<string, List<string>> kv in imported)
            {
                // A local type shadows an imported one of the same name — never overwrite it.
                if (!result.ContainsKey(kv.Key) && kv.Value.Count == 1 && NamespaceOfTypeIn(kv.Value[0], kv.Key) is { } ns)
                {
                    result[kv.Key] = ns;
                }
            }
        }

        // Shared-kernel types this context may reference without an import (R14.2): surface them at
        // the kernel namespace so each partner file gets a precise `using <lo>__<hi>.Kernel;`.
        if (_kernelVisibleByContext.TryGetValue(context, out HashSet<string>? kernel))
        {
            foreach (var name in kernel)
            {
                if (_kernelNamespaceByType.TryGetValue(name, out var kns))
                {
                    result[name] = kns;
                }
            }
        }

        // Context-map permit relations (R14.1): a conformist/open-host/published-language/partnership
        // downstream may reference upstream types without an import, so surface them (and their
        // namespaces) too — otherwise the emitted file would lack the upstream `using`.
        foreach (var up in _contextNames)
        {
            if (up != context && MapPermitsReference(context, up)
                && _namespaceByContextType.TryGetValue(up, out Dictionary<string, string>? theirTypes))
            {
                foreach (KeyValuePair<string, string> kv in theirTypes)
                {
                    if (!result.ContainsKey(kv.Key))
                    {
                        result[kv.Key] = _kernelNamespaceByType.TryGetValue(kv.Key, out var kns2) ? kns2 : kv.Value;
                    }
                }
            }
        }

        _visibleTypeNamespacesCache[context] = result;
        return result;
    }

    /// <summary>
    /// Resolves a type reference from <paramref name="fromContext"/> (R13.2): local types and the
    /// <c>*Id</c> convention need no import; a qualified <c>Context.T</c> resolves directly; an
    /// imported name resolves (ambiguous if imported from two contexts); an un-imported foreign
    /// type is an error. Primitives/collections and genuinely-unknown names resolve trivially
    /// (the latter is reported as KOI0101 elsewhere).
    /// </summary>
    public RefResolution ResolveReference(string fromContext, TypeRef tr)
    {
        var name = tr.Name;

        if (tr.Qualifier is { } qualifier)
        {
            if (!IsContext(qualifier))
            {
                return new RefResolution(RefKind.UnknownContext, new[] { qualifier });
            }

            if (!DeclaresType(qualifier, name))
            {
                return new RefResolution(RefKind.NotExported, new[] { qualifier });
            }

            return Ok;
        }

        TypeKind kind = Classify(name);
        if (kind is TypeKind.Primitive or TypeKind.List or TypeKind.Set or TypeKind.Map or TypeKind.Range)
        {
            return Ok;
        }

        if (DeclaresType(fromContext, name))
        {
            return Ok;                              // local to this context
        }

        if (kind == TypeKind.IdValueObject)
        {
            return Ok;                              // *Id convention: emitted locally, no import
        }

        if (IsKernelVisibleFrom(fromContext, name))
        {
            return Ok;                              // shared-kernel type visible to this partner (R14.2)
        }

        if (_importsByContext.TryGetValue(fromContext, out Dictionary<string, List<string>>? imports) && imports.TryGetValue(name, out List<string>? owners))
        {
            return owners.Count == 1 ? Ok : new RefResolution(RefKind.Ambiguous, owners);
        }

        // Build the declaring-contexts-other-than-this list directly (preserving order) so a
        // genuinely-unknown name — by far the common case here — costs no Where iterator / list.
        List<string>? declaring = null;
        foreach (var c in DeclaringContextsOf(name))
        {
            if (c != fromContext)
            {
                (declaring ??= new List<string>()).Add(c);
            }
        }

        if (declaring is not null)
        {
            // The context map may PERMIT an un-imported upstream reference (conformist, shared-kernel,
            // open-host, published-language, partnership). ACL & customer-supplier are not permitted (R14.1).
            foreach (var up in declaring)
            {
                if (MapPermitsReference(fromContext, up))
                {
                    return Ok;
                }
            }

            return new RefResolution(RefKind.UnimportedCrossContext, declaring);
        }

        return new RefResolution(RefKind.Unknown, Array.Empty<string>());
    }

    private static readonly RefResolution Ok = new(RefKind.Resolved, Array.Empty<string>());

    /// <summary>
    /// The built-in half of <see cref="Classify(string)"/>: the kind of a language built-in (a
    /// primitive or one of the generic collection/range names), or <see langword="null"/> when the
    /// name is not a built-in and must be looked up among the declared types.
    /// <para>
    /// Factored out so this set has ONE definition. Callers that must keep built-ins ahead of a
    /// context-local declaration of the same name — <c>SemanticValidator.ValidateTypeRef</c>, on an
    /// already-invalid model where KOI0908 forbids the shadowing declaration — ask this directly
    /// instead of hand-copying the list, so adding a sixth built-in here cannot silently change
    /// their precedence.
    /// </para>
    /// </summary>
    internal static TypeKind? ClassifyBuiltIn(string typeName)
    {
        if (Primitives.Contains(typeName))
        {
            return TypeKind.Primitive;
        }

        if (typeName == ListTypeName)
        {
            return TypeKind.List;
        }

        if (typeName == SetTypeName)
        {
            return TypeKind.Set;
        }

        if (typeName == MapTypeName)
        {
            return TypeKind.Map;
        }

        if (typeName == RangeTypeName)
        {
            return TypeKind.Range;
        }

        return null;
    }

    /// <summary>Classifies a type by its simple name.</summary>
    public TypeKind Classify(string typeName)
    {
        if (ClassifyBuiltIn(typeName) is { } builtIn)
        {
            return builtIn;
        }

        if (_byName.TryGetValue(typeName, out TypeDecl? decl))
        {
            return ClassifyDecl(decl);
        }

        if (_idTypeNames.Contains(typeName) || IsIdConvention(typeName))
        {
            return TypeKind.IdValueObject;
        }

        return TypeKind.Unknown;
    }

    /// <summary>
    /// Classifies a type with <paramref name="context"/>-aware type resolution (R13.2): the named type
    /// is resolved in that context's scope first (local, then an unambiguous import), falling back to
    /// the global view — so a <c>Status</c> declared in two contexts classifies to the right one at
    /// each reference site.
    /// </summary>
    public TypeKind Classify(string? context, string typeName)
    {
        if (context is not null && TryGetDeclIn(context, typeName, out TypeDecl decl))
        {
            return ClassifyDecl(decl);
        }

        return Classify(typeName);
    }

    private static TypeKind ClassifyDecl(TypeDecl decl) => decl switch
    {
        ValueObjectDecl => TypeKind.Value,
        EntityDecl => TypeKind.Entity,
        AggregateDecl => TypeKind.Aggregate,
        EnumDecl => TypeKind.Enum,
        EventDecl => TypeKind.Event,
        IntegrationEventDecl => TypeKind.IntegrationEvent,
        ReadModelDecl => TypeKind.ReadModel,
        QueryDecl => TypeKind.Query,
        _ => TypeKind.Unknown
    };

    /// <summary>True when a type reference resolves to a known type.</summary>
    public bool IsKnownType(string typeName) => Classify(typeName) != TypeKind.Unknown;

    /// <summary>
    /// True when a type reference resolves to a known type with <paramref name="context"/>-aware type
    /// resolution (R13.2): the named type is resolved in that context's scope first (local, then an
    /// unambiguous import), falling back to the global view — so a reference site is judged against the
    /// declaration its own context actually sees.
    /// </summary>
    public bool IsKnownType(string? context, string typeName) => Classify(context, typeName) != TypeKind.Unknown;
}
