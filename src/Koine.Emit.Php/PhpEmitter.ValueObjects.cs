using System.Globalization;
using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;
using Koine.Compiler.Semantics;

namespace Koine.Compiler;

/// <summary>
/// The value-object slice of <see cref="PhpEmitter"/>. A Koine <c>value</c> emits as a PHP 8.1
/// <c>final class</c> with <c>public readonly</c> typed constructor-promoted properties, an explicit
/// constructor that assigns the fields then evaluates invariants (throwing
/// <c>\Koine\Runtime\DomainInvariantViolationException</c> on failure), derived members as getter
/// methods, and a structural <c>equals(self $other): bool</c>.
/// <para>
/// A <c>quantity</c> additionally gets unit-checked <c>add()</c>/<c>subtract()</c> and scalar
/// <c>multipliedBy()</c>/<c>dividedBy()</c> methods — the PHP equivalent of the Python
/// <c>__add__</c>/<c>__mul__</c> dunders and the C# operator overloads.
/// </para>
/// </summary>
public sealed partial class PhpEmitter
{
    private EmittedFile EmitValueObject(PhpEmitContext emit, ValueObjectDecl vo, string contextName, PhpTypeMapper typeMapper)
    {
        var name = PhpNaming.ClassName(vo.Name);
        var memberNames = new HashSet<string>(vo.Members.Select(m => m.Name), StringComparer.Ordinal);

        // Stored members go into the constructor; derived members become getter methods.
        var fields = vo.Members.Where(m => !MemberAnalysis.IsDerived(m, memberNames)).ToList();
        var derived = vo.Members.Where(m => MemberAnalysis.IsDerived(m, memberNames)).ToList();

        var translator = new PhpExpressionTranslator(
            emit.Index,
            vo.Members,
            emit.EnumMemberToType,
            context: contextName,
            regexMatchTimeoutMs: _options.RegexMatchTimeoutMs);

        // Classifies a field's type for `equals()`: a value object / id value object compares
        // structurally (via its own `equals()`), a primitive/enum by value (`===`) — see #686.
        // Passing contextName lets IsValueLike/IsUserType resolve context-first (#1633/#1641), so a
        // same-named type in another context can't misclassify this context's own declaration.
        var resolver = new TypeResolver(emit.Index, contextName);

        // This value object's full operator demand, resolved once from the analyzer's single-pass model
        // (#836): the scalar multiply factors, the `sum`-fold `Summable` flag, the plain binary `+`/`-`
        // ops, and the precomputed `add`-need union. `null` = this VO needs no generated arithmetic.
        var needs = emit.OperatorNeeds.GetValueOrDefault(vo.Name);

        // A value object folded with `sum` implements the runtime `Summable` seam so the generic
        // `Decimal::sum(@template T of Summable)` helper preserves its type under phpstan --level max
        // (issue #692). `add()` is already emitted demand-driven (WriteAdditiveOp / WriteQuantityOps);
        // implementing the interface only adds the `implements` clause and widens `add()`'s parameter
        // to the interface type (PHP forbids narrowing it to the concrete class on an implementer).
        bool isSummable = needs?.IsSummable ?? false;

        // Per-symbol import hint for Assemble/CollectUses (issue #1712, mirroring #1701's read-model
        // fix): a field's own `use` import must resolve against ITS declared type's context — the
        // field's explicit `Context.Type` qualifier when present, else this VO's own context — not
        // unconditionally this VO's own context. Without a hint here, CollectUses falls back to this
        // VO's own context, so a same-named-but-unrelated local/other-context type can silently
        // shadow the field's actually-declared, explicitly-qualified type.
        var symbolContext = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (Member m in fields)
        {
            CollectImportHints(m.Type, contextName, symbolContext);
        }
        foreach (Member m in derived)
        {
            CollectImportHints(m.Type, contextName, symbolContext);
        }

        var sb = new StringBuilder();

        WriteDoc(sb, DocWithDeprecated(vo.Doc, vo.Deprecated), "");

        sb.Append("final class ").Append(name);
        if (isSummable)
        {
            sb.Append(" implements \\Koine\\Runtime\\Summable");
        }

        sb.Append('\n');
        sb.Append("{\n");

        // Constructor with promoted readonly properties.
        WriteConstructor(sb, name, fields, vo.Invariants, translator, typeMapper);

        // Derived (computed) members as public getter methods. The body is reconciled against the
        // member's OWN declared type (#1888) via the same TranslateReconciled the sibling call sites in
        // this family already use — including the DEFAULT-initializer half of the very
        // `MemberAnalysis.IsDerived` split that routes a member here (#1880). The getter's return type IS
        // the declared type, so an `Int`-typed body on a `Decimal` member emitted a bare `int` under a
        // `\Koine\Runtime\Decimal` return type: a real `phpstan analyse --level max` return.type error.
        // Rust closed this site at #961 (and #1329 for the optional-declared variant).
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

        // Structural equals method.
        sb.Append('\n');
        WriteEquals(sb, fields, resolver);

        // Quantity-specific arithmetic methods.
        if (vo.IsQuantity)
        {
            WriteQuantityOps(sb, name, fields, isSummable);
        }
        else
        {
            // Demand-driven scalar multiply/divide — each gated independently off its own factor set
            // (issue #1301), mirroring every other emitter (Rust/Java/Kotlin/TypeScript/Python/C#): a
            // multiply-only VO gets exactly `multipliedBy`, a divide-only VO gets exactly `dividedBy`,
            // and a VO needing both gets both (unchanged, byte-identical to before).
            bool numericField = fields.Any(m => m.Type.Name is "Int" or "Decimal");
            if (needs is { MultiplyFactors.Count: > 0 } && numericField)
            {
                WriteScalarOp(sb, fields, "multipliedBy", "mul");
            }

            if (needs is { DivideFactors.Count: > 0 } && numericField)
            {
                WriteScalarOp(sb, fields, "dividedBy", "div");
            }

            // Demand-driven `add`. The analyzer pre-computes the union of the two demands —
            // `needs.NeedsAdd` = a `sum`-fold (issue #692) OR a plain binary `+` (issue #813) — so the
            // emitter no longer recombines two maps itself (#836). `isSummable` (kept distinct by the
            // analyzer) selects the SHAPE: a summed VO routes its `add` through the `Summable` seam (an
            // interface-typed parameter, WriteAdditiveOp); a binary-only VO gets a concrete `add(self)`.
            // Exactly one `add` is emitted, so the previous duplicate-`add` suppression is now structural.
            if (needs?.NeedsAdd == true)
            {
                if (isSummable)
                {
                    WriteAdditiveOp(sb, fields);
                }
                else
                {
                    WriteValueObjectAdditiveMethod(sb, fields, "add", "add", "+");
                }
            }

            // Demand-driven `subtract` — `base - base` (issue #813). Never part of the `Summable` seam, so
            // it is emitted purely on the binary `-` demand.
            if (needs is not null && needs.BinaryOps.Contains(BinaryOp.Sub))
            {
                WriteValueObjectAdditiveMethod(sb, fields, "subtract", "sub", "-");
            }
        }

        sb.Append("}\n");

        return new EmittedFile(
            PathFor(contextName, KindFolder.ValueObjects, vo.Name),
            Assemble(contextName, KindFolder.ValueObjects, sb.ToString(), name,
                symbolContext.Count > 0 ? symbolContext : null),
            Kind: KindForFolder(KindFolder.ValueObjects));
    }

    // -------------------------------------------------------------------------
    // Constructor
    // -------------------------------------------------------------------------

    private static void WriteConstructor(
        StringBuilder sb,
        string className,
        IReadOnlyList<Member> fields,
        IReadOnlyList<Invariant> invariants,
        PhpExpressionTranslator translator,
        PhpTypeMapper typeMapper)
    {
        // Defaulted/optional members move last so PHP never sees a required parameter after an
        // optional one (phpstan `parameter.requiredAfterOptional`); declaration order is preserved
        // within each group (stable sort), matching the C# emitter.
        var ordered = OrderCtorParams(fields).ToList();

        // A `Set` field cannot be a promoted readonly property: its de-duplication (#2127) is an
        // assignment in the constructor body, which PHP forbids on an already-initialised readonly
        // property. Declare it explicitly instead; every other field stays promoted.
        var setFields = ordered.Where(m => m.Type.Name == ModelIndex.SetTypeName).ToList();
        foreach (Member m in setFields)
        {
            var setProp = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(m.Name));
            WritePropertyDoc(sb, DocWithDeprecated(null, m.Deprecated), typeMapper.DocType(m.Type, translator.Context), Indent);

            sb.Append(Indent).Append("public readonly ").Append(typeMapper.Map(m.Type, translator.Context))
                .Append(" $").Append(setProp).Append(";\n\n");
        }

        // PHPDoc refines a promoted property whose native hint loses type info: a generic `Range<T>`
        // (e.g. `@param Range<\DateTimeImmutable> $window`) or a bare collection `array`. On a promoted
        // constructor parameter the `@param` types both the parameter and the property for phpstan.
        var docParams = ordered
            .Select(m => (PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(m.Name)), m.Type))
            .ToList();
        WriteMethodDoc(sb, Indent, typeMapper, docParams, null, null, translator.Context);

        sb.Append(Indent).Append("public function __construct(\n");

        // Constructor-promoted readonly properties for all stored fields.
        for (int i = 0; i < ordered.Count; i++)
        {
            Member m = ordered[i];
            var propName = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(m.Name));
            var typeName = typeMapper.Map(m.Type, translator.Context);
            var promoted = m.Type.Name != ModelIndex.SetTypeName;
            if (promoted)
            {
                WriteDeprecatedParamDoc(sb, m);
            }

            sb.Append(Indent).Append(Indent).Append(promoted ? "public readonly " : "").Append(typeName).Append(" $").Append(propName);
            // Default value for constant-initializer fields (not derived, but has an initializer).
            // A Decimal default is folded first (FoldDecimalConstantDefault, issue #971) so a
            // computed value never reaches this PHP constant-required position as a method-call
            // chain; every other type's arithmetic already renders as native PHP operators, which
            // are valid constant expressions as-is.
            if (m.Initializer is not null && !MemberAnalysis.IsDerived(m, fields.Select(f => f.Name).ToHashSet()))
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

        // `Set` semantics (#2127): drop duplicates (loose `==` under SORT_REGULAR, so value-object
        // elements compare by content) and re-index to keep the `list<T>` shape.
        foreach (Member m in setFields)
        {
            var setProp = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(m.Name));
            sb.Append(Indent).Append(Indent).Append("$this->").Append(setProp).Append(" = ")
                .Append(SetDedupe(setProp, m.Type.IsOptional)).Append(";\n");
        }

        // Invariant checks inside the constructor body.
        foreach (Invariant inv in invariants)
        {
            WriteInvariantGuard(sb, className, inv, translator);
        }

        sb.Append(Indent).Append("}\n");
    }

    /// <summary>The de-duplicating assignment RHS for a <c>Set</c> parameter (#2127).</summary>
    internal static string SetDedupe(string param, bool optional) =>
        optional
            ? $"${param} === null ? null : array_values(array_unique(${param}, SORT_REGULAR))"
            : $"array_values(array_unique(${param}, SORT_REGULAR))";

    // -------------------------------------------------------------------------
    // Computed Decimal constant defaults (issue #971)
    // -------------------------------------------------------------------------

    // PHP only permits constant expressions in a constructor-promoted property/parameter default.
    // PhpExpressionTranslator.WriteDecimalBinary always lowers Decimal arithmetic to a runtime
    // method-call chain (`->add(...)`/`->sub(...)`/…) — never a constant expression — so a Decimal
    // member whose default is COMPUTED (e.g. `amount: Decimal = 0.1 + 0.05`) would otherwise land
    // invalid PHP in the default position. A non-derived initializer can never reference another
    // member — that is what makes it non-derived — so the only way it can be non-literal is pure
    // arithmetic over Int/Decimal literals, which is always foldable to a single value at emit time.
    // Folding always re-boxes as a Decimal literal (never Int) so the folded value matches the
    // declared Decimal property/parameter type. A bare DECIMAL-kind literal default is already valid
    // PHP (a `new` expression, legal via PHP 8.1's "new in initializers") and is returned unchanged;
    // a bare Int-kind literal on a Decimal member (e.g. `amount: Decimal = 5`) falls through to
    // LiteralZeroDivisorAnalysis.TryFoldNumericLiteral below, which re-boxes it as a Decimal literal
    // too (issue #1030). That fold is the SAME implementation SemanticValidator's
    // DivisionByZeroInConstantDefault (KOI1606, issue #1031) uses to reject a literal-zero divisor
    // before this emitter ever runs — shared via the InternalsVisibleTo already granted to
    // Koine.Emit.Php, rather than a second hand-maintained copy, and already never-throws on an
    // overflowing intermediate (so no try/catch is needed here either).
    private static Expr FoldDecimalConstantDefault(Expr expr)
    {
        if (expr is LiteralExpr { Kind: LiteralKind.Decimal })
        {
            return expr;
        }

        return LiteralZeroDivisorAnalysis.TryFoldNumericLiteral(expr, out decimal value)
            ? new LiteralExpr(LiteralKind.Decimal, value.ToString(CultureInfo.InvariantCulture))
            : expr;
    }

    // -------------------------------------------------------------------------
    // Invariant guard
    // -------------------------------------------------------------------------

    /// <summary>Emits one invariant guard in the constructor body (parameters → $camelParam).</summary>
    private static void WriteInvariantGuard(
        StringBuilder sb, string typeName, Invariant inv, PhpExpressionTranslator translator)
    {
        const PhpExpressionTranslator.NameMode mode = PhpExpressionTranslator.NameMode.Parameter;

        string test;
        if (inv.Condition is GuardExpr guard)
        {
            // `when guard: body` → check only when guard holds.
            var guardStr = translator.Translate(guard.Condition, mode);
            var bodyNeg = translator.TranslateNegated(guard.Body, mode);
            test = guardStr + " && " + bodyNeg;
        }
        else
        {
            test = translator.TranslateNegated(inv.Condition, mode);
        }

        sb.Append(Indent).Append(Indent).Append("if (").Append(test).Append(") {\n");
        sb.Append(Indent).Append(Indent).Append(Indent)
          .Append("throw new \\Koine\\Runtime\\DomainInvariantViolationException(")
          .Append('"').Append(typeName).Append('"')
          .Append(", ")
          .Append(RuleLiteral(inv.Message ?? "invariant failed"))
          .Append(");\n");
        sb.Append(Indent).Append(Indent).Append("}\n");
    }

    // -------------------------------------------------------------------------
    // Equals
    // -------------------------------------------------------------------------

    private static void WriteEquals(StringBuilder sb, IReadOnlyList<Member> fields, TypeResolver resolver)
    {
        sb.Append(Indent).Append("public function equals(self $other): bool\n");
        sb.Append(Indent).Append("{\n");

        if (fields.Count == 0)
        {
            sb.Append(Indent).Append(Indent).Append("return true;\n");
        }
        else
        {
            sb.Append(Indent).Append(Indent).Append("return ");
            for (int i = 0; i < fields.Count; i++)
            {
                Member field = fields[i];
                var prop = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(field.Name));

                // A field whose type carries a structural `equals()` — `Decimal` (a runtime class) or a
                // value object / id value object — must be compared via that `equals()`, never PHP
                // `===`, which is reference identity for objects (#686). Primitives/enums keep `===`
                // (value equality). Nested recursion is automatic: each nested VO's own `equals()`
                // applies the same rule, matching C# record equality.
                bool structural = field.Type.Name == "Decimal" || resolver.IsValueLike(field.Type);
                if (structural)
                {
                    var lhs = "$this->" + prop;
                    var rhs = "$other->" + prop;
                    if (field.Type.IsOptional)
                    {
                        // The generated `equals(self $other)` is non-nullable, so guard nulls first:
                        // two nulls are equal, a present-vs-null pair is unequal, two present values
                        // compare structurally.
                        sb.Append('(').Append(lhs).Append(" === null ? ").Append(rhs).Append(" === null : (")
                          .Append(rhs).Append(" !== null && ").Append(lhs).Append("->equals(").Append(rhs).Append(")))");
                    }
                    else
                    {
                        sb.Append(lhs).Append("->equals(").Append(rhs).Append(')');
                    }
                }
                else
                {
                    sb.Append("$this->").Append(prop).Append(" === $other->").Append(prop);
                }
                if (i < fields.Count - 1)
                {
                    sb.Append("\n").Append(Indent).Append(Indent).Append(Indent).Append("&& ");
                }
            }
            sb.Append(";\n");
        }

        sb.Append(Indent).Append("}\n");
    }

    // -------------------------------------------------------------------------
    // Quantity arithmetic methods
    // -------------------------------------------------------------------------

    /// <summary>
    /// Emits unit-checked <c>add()</c>/<c>subtract()</c> and scalar
    /// <c>multipliedBy()</c>/<c>dividedBy()</c> on a quantity value object.
    /// </summary>
    private static void WriteQuantityOps(
        StringBuilder sb, string name,
        IReadOnlyList<Member> fields,
        bool isSummable)
    {
        Member? amount = fields.FirstOrDefault(m => m.Type.Name == "Decimal" && !m.Type.IsOptional);
        Member? unit = fields.FirstOrDefault(m => !ReferenceEquals(m, amount) && !m.Type.IsOptional);
        if (amount is null || unit is null)
        {
            return;
        }

        var amt = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(amount.Name));
        var u = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(unit.Name));

        // Build a constructor call placing amount/unit at their positions in the reordered ctor
        // signature (defaulted/optional params last), so the positional args line up.
        string Construct(string amtExpr, string unitExpr) =>
            "new self(" + string.Join(", ", OrderCtorParams(fields).Select(m =>
                ReferenceEquals(m, amount) ? amtExpr
                : ReferenceEquals(m, unit) ? unitExpr
                : "$this->" + PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(m.Name)))) + ")";

        // add() and subtract() — unit-checked.
        foreach (var (methodName, verb, op) in new[] {
            ("add", "add", "+"),
            ("subtract", "subtract", "-") })
        {
            sb.Append('\n');
            // A summed quantity implements `Summable`, so its `add()` takes the interface type (PHP
            // forbids narrowing it to the concrete class) with `@param self` narrowing it back for the
            // body; `subtract()` is not part of the interface and keeps the concrete `self` parameter.
            if (methodName == "add" && isSummable)
            {
                sb.Append(Indent).Append("/** @param self $other */\n");
                sb.Append(Indent).Append("public function add(\\Koine\\Runtime\\Summable $other): self\n");
            }
            else
            {
                sb.Append(Indent).Append("public function ").Append(methodName).Append("(self $other): self\n");
            }

            sb.Append(Indent).Append("{\n");
            sb.Append(Indent).Append(Indent).Append("if ($this->").Append(u).Append(" !== $other->").Append(u).Append(") {\n");
            sb.Append(Indent).Append(Indent).Append(Indent)
              .Append("throw new \\Koine\\Runtime\\DomainInvariantViolationException(\"").Append(name)
              .Append("\", \"cannot ").Append(verb).Append(" quantities of different units\");\n");
            sb.Append(Indent).Append(Indent).Append("}\n");

            // Use Decimal->add() / ->sub() (not PHP + / -) since Decimal is our runtime type.
            string amtExpr = op == "+" ? "$this->" + amt + "->add($other->" + amt + ")" : "$this->" + amt + "->sub($other->" + amt + ")";
            sb.Append(Indent).Append(Indent).Append("return ")
              .Append(Construct(amtExpr, "$this->" + u)).Append(";\n");
            sb.Append(Indent).Append("}\n");
        }

        // multipliedBy() and dividedBy() — scalar scaling.
        foreach (var (methodName, decimalOp) in new[] { ("multipliedBy", "mul"), ("dividedBy", "div") })
        {
            sb.Append('\n');
            sb.Append(Indent).Append("public function ").Append(methodName)
              .Append(@"(\Koine\Runtime\Decimal $factor): self").Append('\n');
            sb.Append(Indent).Append("{\n");
            sb.Append(Indent).Append(Indent).Append("return ")
              .Append(Construct("$this->" + amt + "->" + decimalOp + "($factor)", "$this->" + u)).Append(";\n");
            sb.Append(Indent).Append("}\n");
        }
    }

    // -------------------------------------------------------------------------
    // Demand-driven scalar multiply (non-quantity value objects)
    // -------------------------------------------------------------------------

    private static void WriteScalarOp(
        StringBuilder sb,
        IReadOnlyList<Member> fields,
        string methodName,
        string decimalOp)
    {
        var numeric = new HashSet<string>(
            fields.Where(m => m.Type.Name is "Int" or "Decimal").Select(m => m.Name),
            StringComparer.Ordinal);

        // multipliedBy() / dividedBy() — scalar scaling (mirrors the WriteQuantityOps pattern). Each
        // call site gates on its own factor set (issue #1301), so this emits exactly one of the two.
        sb.Append('\n');
        sb.Append(Indent).Append("public function ").Append(methodName)
          .Append(@"(\Koine\Runtime\Decimal $factor): self").Append('\n');
        sb.Append(Indent).Append("{\n");

        WriteFieldwiseSelf(sb, fields, m =>
        {
            var prop = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(m.Name));
            if (!numeric.Contains(m.Name))
            {
                return "$this->" + prop;
            }

            // Decimal: use the runtime op directly; Int: cast to Decimal via runtime for consistency.
            return m.Type.Name == "Decimal"
                ? "$this->" + prop + "->" + decimalOp + "($factor)"
                : "(new \\Koine\\Runtime\\Decimal($this->" + prop + "))->" + decimalOp + "($factor)";
        });

        sb.Append(Indent).Append("}\n");
    }

    // -------------------------------------------------------------------------
    // Demand-driven additive (non-quantity value objects, used in sum() folds)
    // -------------------------------------------------------------------------

    private static void WriteAdditiveOp(StringBuilder sb, IReadOnlyList<Member> fields)
    {
        var numeric = new HashSet<string>(
            fields.Where(m => m.Type.Name is "Int" or "Decimal").Select(m => m.Name),
            StringComparer.Ordinal);

        sb.Append('\n');
        // The native parameter is the `Summable` interface (the class `implements` it) — PHP forbids an
        // implementer from narrowing it to the concrete class — and `@param self` narrows it back so the
        // body's `$other->prop` access stays phpstan --level max clean (issue #692).
        sb.Append(Indent).Append("/** @param self $other */\n");
        sb.Append(Indent).Append("public function add(\\Koine\\Runtime\\Summable $other): self\n");
        sb.Append(Indent).Append("{\n");

        WriteFieldwiseSelf(sb, fields, m =>
        {
            var prop = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(m.Name));
            if (!numeric.Contains(m.Name))
            {
                return "$this->" + prop;
            }

            return m.Type.Name == "Decimal"
                ? "$this->" + prop + "->add($other->" + prop + ")"
                : "$this->" + prop + " + $other->" + prop;
        });

        sb.Append(Indent).Append("}\n");
    }

    // -------------------------------------------------------------------------
    // Demand-driven plain binary arithmetic (non-quantity value objects, used in `value + value`)
    // -------------------------------------------------------------------------

    /// <summary>
    /// Writes one concrete <c>methodName(self $other): self</c> that combines this value object with
    /// another field-by-field: a <c>Decimal</c> field delegates to the runtime Decimal's
    /// <paramref name="decimalMethod"/> (<c>add</c>/<c>sub</c>), an <c>Int</c> field uses the native PHP
    /// <paramref name="intOp"/> (<c>+</c>/<c>-</c>), and any other field is carried through from
    /// <c>$this</c> unchanged. Positional constructor args follow the reordered ctor signature
    /// (defaulted/optional last), matching <see cref="WriteScalarOp"/> / <see cref="WriteAdditiveOp"/>.
    /// </summary>
    private static void WriteValueObjectAdditiveMethod(
        StringBuilder sb, IReadOnlyList<Member> fields, string methodName, string decimalMethod, string intOp)
    {
        var numeric = new HashSet<string>(
            fields.Where(m => m.Type.Name is "Int" or "Decimal").Select(m => m.Name),
            StringComparer.Ordinal);

        sb.Append('\n');
        sb.Append(Indent).Append("public function ").Append(methodName).Append("(self $other): self\n");
        sb.Append(Indent).Append("{\n");

        WriteFieldwiseSelf(sb, fields, m =>
        {
            var prop = PhpNaming.EscapeIdentifier(PhpNaming.PropertyName(m.Name));
            if (!numeric.Contains(m.Name))
            {
                return "$this->" + prop;
            }

            return m.Type.Name == "Decimal"
                ? "$this->" + prop + "->" + decimalMethod + "($other->" + prop + ")"
                : "$this->" + prop + " " + intOp + " $other->" + prop;
        });

        sb.Append(Indent).Append("}\n");
    }

    /// <summary>
    /// Writes a <c>return new self(&lt;args&gt;);</c> body whose positional arguments follow the reordered
    /// constructor signature (defaulted/optional last, via <see cref="OrderCtorParams"/>) — one per field,
    /// each produced by <paramref name="argFor"/>. Shared by the demand-driven arithmetic emitters
    /// (<see cref="WriteScalarOp"/>, <see cref="WriteAdditiveOp"/>,
    /// <see cref="WriteValueObjectAdditiveMethod"/>) so the field-wise reconstruction lives in one place;
    /// each caller supplies only the per-field argument expression.
    /// </summary>
    private static void WriteFieldwiseSelf(StringBuilder sb, IReadOnlyList<Member> fields, Func<Member, string> argFor)
    {
        sb.Append(Indent).Append(Indent).Append("return new self(\n");

        var ordered = OrderCtorParams(fields).ToList();
        for (int i = 0; i < ordered.Count; i++)
        {
            var arg = argFor(ordered[i]);
            var sep = i < ordered.Count - 1 ? "," : "";
            sb.Append(Indent).Append(Indent).Append(Indent).Append(arg).Append(sep).Append('\n');
        }

        sb.Append(Indent).Append(Indent).Append(");\n");
    }
}
