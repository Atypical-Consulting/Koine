using Koine.Compiler.Ast;

namespace Koine.Compiler;

/// <summary>
/// Maps Koine <see cref="TypeRef"/>s to their Kotlin 2.x/JVM type strings (Kotlin stdlib + JDK types only —
/// no third-party dependency).
/// <list type="bullet">
///   <item><c>String</c> → <c>String</c></item>
///   <item><c>Int</c> → <c>Long</c> (64-bit, matching the JVM sibling's <c>long</c>)</item>
///   <item><c>Bool</c> → <c>Boolean</c></item>
///   <item><c>Decimal</c> → <c>java.math.BigDecimal</c> (money-safe)</item>
///   <item><c>Instant</c> → <c>java.time.Instant</c></item>
///   <item><c>List&lt;T&gt;</c> → read-only <c>List&lt;T&gt;</c> (<c>kotlin.collections.List</c>)</item>
///   <item><c>Set&lt;T&gt;</c> → read-only <c>Set&lt;T&gt;</c></item>
///   <item><c>Map&lt;K,V&gt;</c> → read-only <c>Map&lt;K, V&gt;</c></item>
///   <item><c>Range&lt;T&gt;</c> → <c>koine.runtime.Range&lt;T&gt;</c> (the shared runtime interval type)</item>
///   <item><c>T?</c> → Kotlin nullable <c>T?</c> — never <c>Optional</c></item>
///   <item>All other named types (value/entity/aggregate/enum/generated-ID) → their PascalCase name</item>
/// </list>
/// <para>
/// JDK types are emitted <b>fully qualified</b> (<c>java.math.BigDecimal</c>, <c>java.time.Instant</c>, …)
/// so the emitter needs no <c>import</c> bookkeeping and the output always compiles; the Kotlin
/// collection types (<c>List</c>/<c>Set</c>/<c>Map</c>) live in the auto-imported <c>kotlin.collections</c>
/// package, so they stay bare. Unlike the Java mapper there is no boxing distinction — Kotlin generics
/// hold the reference form automatically, so a bare <c>Int</c> and a <c>List&lt;Int&gt;</c> element both
/// render as <c>Long</c>. Optionality is expressed in the type system as <c>T?</c>, preserving the
/// model's optional-vs-required distinction that consuming Java platform types would erase.
/// </para>
/// </summary>
internal sealed class KotlinTypeMapper
{
    private readonly ModelIndex _index;
    private readonly string? _context;
    private readonly Func<string, string>? _packageFor;
    private readonly Func<string, string, string>? _packageOfType;

    /// <summary>
    /// Creates a type mapper over <paramref name="index"/> (used to classify named references). When
    /// <paramref name="context"/> and <paramref name="packageFor"/> are supplied the mapper is
    /// <em>context-aware</em>: a declared type owned by a <em>different</em> bounded context is emitted
    /// <b>package-qualified</b> (<c>&lt;ownerPackage&gt;.&lt;Type&gt;</c>) so a flat multi-context source
    /// tree's cross-context references resolve — exactly like the Java backend does, and the Rust
    /// backend's <c>crate::&lt;module&gt;::Type</c>. A null <paramref name="context"/> keeps the legacy
    /// single-context behaviour (bare names). <paramref name="packageFor"/> is the emitter's own
    /// <c>PackageFor</c> so the qualification matches the owner's emitted package byte-for-byte.
    /// </summary>
    /// <param name="packageOfType">
    /// Optional <c>(ownerContext, koineTypeName) -&gt; package</c> resolver (module sub-packages #2208 and the
    /// shared-kernel package #2210). When supplied, a type that lives below its context's root package (a
    /// <c>module</c> type of a foreign context, or ANY shared-kernel type) is qualified with that exact package.
    /// </param>
    public KotlinTypeMapper(
        ModelIndex index,
        string? context = null,
        Func<string, string>? packageFor = null,
        Func<string, string, string>? packageOfType = null)
    {
        _index = index;
        _context = context;
        _packageFor = packageFor;
        _packageOfType = packageOfType;
    }

    /// <summary>
    /// The Kotlin type string for a member's declared type. A nullable field appends <c>?</c> (Kotlin's
    /// type-system optionality); a non-nullable field uses the value form.
    /// </summary>
    public string Map(TypeRef type)
    {
        var baseType = MapBase(type);
        return type.IsOptional ? baseType + "?" : baseType;
    }

    /// <summary>The Kotlin rendering of a type ignoring its optionality.</summary>
    private string MapBase(TypeRef type) => type.Name switch
    {
        "String" => "String",
        "Int" => "Long",
        "Bool" => "Boolean",
        "Decimal" => "java.math.BigDecimal",
        "Instant" => "java.time.Instant",
        ModelIndex.ListTypeName => $"List<{MapArg(type.Element)}>",
        ModelIndex.SetTypeName => $"Set<{MapArg(type.Element)}>",
        ModelIndex.MapTypeName => $"Map<{MapArg(type.Element)}, {MapArg(type.Value)}>",
        ModelIndex.RangeTypeName => $"koine.runtime.Range<{MapArg(type.Element)}>",
        // value / entity / aggregate / enum / generated-ID / unknown types map to their Kotlin type name,
        // package-qualified when owned by a different context than the one being emitted — honoring any
        // explicit `Context.T` qualifier the reference carries (#1124).
        _ => QualifyTypeName(type),
    };

    /// <summary>
    /// The Kotlin type name for a member's declared type, package-qualified as
    /// <c>&lt;ownerPackage&gt;.&lt;Type&gt;</c> when the type is owned by a <em>different</em> bounded
    /// context than the one being emitted (so cross-context references resolve in the flat per-context
    /// package layout), threading the reference's explicit <see cref="TypeRef.Qualifier"/> (a
    /// <c>Context.T</c> the modeller wrote) into owner resolution so a qualified multi-owner reference
    /// qualifies to the named owner rather than the ordinal default (#1124). Bare PascalCase otherwise —
    /// in the legacy context-agnostic mode, for a same-context (local) type, and for branded ID types,
    /// which are re-materialized locally by the emitter's unowned-id pass rather than qualified.
    /// </summary>
    public string QualifyTypeName(TypeRef type)
    {
        var pascal = KotlinNaming.ToTypeName(type.Name);
        if (_context is null || _packageFor is null || !IsQualifiable(type)
            || OwnerContextOf(type.Name, type.Qualifier) is not { } owner)
        {
            return pascal;
        }

        // A shared-kernel type lives in its dedicated kernel package for EVERY context, its owner included.
        if (_packageOfType is not null && _index.IsSharedKernelType(type.Name))
        {
            return _packageOfType(owner, type.Name) + "." + pascal;
        }

        var ownerPackage = _packageFor(owner);
        return string.Equals(ownerPackage, _packageFor(_context), StringComparison.Ordinal)
            ? pascal
            : (_packageOfType?.Invoke(owner, type.Name) ?? ownerPackage) + "." + pascal;
    }

    /// <summary>
    /// The Kotlin type name for a declared Koine type named with no explicit qualifier (event / enum /
    /// read-model call sites). Delegates to <see cref="QualifyTypeName(TypeRef)"/> with a <c>null</c>
    /// qualifier via a synthetic <see cref="TypeRef"/>.
    /// </summary>
    public string QualifyTypeName(string koineName) => QualifyTypeName(new TypeRef(koineName));

    /// <summary>
    /// The single bounded context whose package emits a type, via the shared, deterministic
    /// <see cref="ModelIndex.ResolveOwner(string, string?, string)"/> policy (issue #1091) — so a
    /// <b>multi-owner</b> type referenced from a third context resolves to a canonical owner
    /// (<c>&lt;ownerPackage&gt;.T</c>) rather than degrading to a bare, unresolvable name. Shared-kernel
    /// homing, unique-owner resolution, and the #437 same-package bind are all handled by that one policy.
    /// An explicit <paramref name="qualifier"/> (the reference's <c>Context.T</c>) pins the owner when set
    /// (#1124). Null only in the legacy context-agnostic mode.
    /// </summary>
    private string? OwnerContextOf(string koineName, string? qualifier) =>
        _context is { } ctx ? _index.ResolveOwner(koineName, qualifier, ctx).Owner : null;

    /// <summary>
    /// True for the named declared kinds that emit a Kotlin type into a context package (so a foreign one is
    /// worth qualifying). Branded ID types are excluded: a foreign id is re-materialized locally by the
    /// emitter's unowned-id pass, never package-qualified.
    /// </summary>
    private bool IsQualifiable(TypeRef type) => _index.Classify(type.Qualifier ?? _context, type.Name) is
        TypeKind.Value or TypeKind.Entity or TypeKind.Aggregate or TypeKind.Enum
        or TypeKind.Event or TypeKind.IntegrationEvent or TypeKind.ReadModel or TypeKind.Query;

    /// <summary>
    /// Maps a type argument (a generic element / value). Defaults to <c>String</c> for a missing/null arg
    /// (mirrors the other backends' fallback). An optional argument keeps its <c>?</c> so a
    /// <c>List&lt;T?&gt;</c> reads through.
    /// </summary>
    private string MapArg(TypeRef? type) => type is not null ? Map(type) : "String";

    /// <summary>True when the member's type is a Koine <c>List&lt;T&gt;</c>.</summary>
    public static bool IsList(TypeRef type) => type.Name == ModelIndex.ListTypeName;

    /// <summary>True when the member's type is a Koine <c>Set&lt;T&gt;</c>.</summary>
    public static bool IsSet(TypeRef type) => type.Name == ModelIndex.SetTypeName;

    /// <summary>True when the member's type is a Koine <c>Map&lt;K,V&gt;</c>.</summary>
    public static bool IsMap(TypeRef type) => type.Name == ModelIndex.MapTypeName;

    /// <summary>True when the member's type is any Koine collection (<c>List</c>/<c>Set</c>/<c>Map</c>).</summary>
    public static bool IsCollection(TypeRef type) => IsList(type) || IsSet(type) || IsMap(type);

    /// <summary>True when the member's type classifies as a Koine smart enum.</summary>
    public bool IsEnum(TypeRef type) => _index.Classify(type.Qualifier ?? _context, type.Name) == TypeKind.Enum;
}
