using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The application/domain-service slice of <see cref="PhpEmitter"/> (R10.2 / R12.2):
/// <list type="bullet">
///   <item><b>Application-service boundary</b> (R12.2): a <c>service</c> with <c>usecase</c>s emits
///   a PHP <c>interface &lt;Name&gt;</c> whose methods are the use cases — <c>void</c> for a command
///   style use case (no <c>ReturnType</c>) or the mapped PHP type for a query-style one. Mirrors the
///   C# <c>I&lt;Name&gt;</c> interface pattern and the Python/TypeScript application-service
///   protocol/interface equivalents.</item>
///   <item><b>Domain service</b> (R10.2): a <c>service</c> with pure <c>operation</c>s emits a PHP
///   class — <c>final class</c> when all operations have bodies, <c>abstract class</c> when any is
///   bodyless (an abstract seam). Each concrete operation is a method that returns the translated
///   expression body; each bodyless operation is an <c>abstract</c> method declaration.</item>
///   <item><b>Specifications</b> (R10.1): a context's <c>spec</c> declarations (and any nested inside
///   aggregates) are gathered into a single <c>&lt;Context&gt;Specifications</c> final class of static
///   boolean predicate methods — <c>public static function is&lt;Name&gt;(TargetType $target): bool</c>
///   — mirroring the C# static-class extension predicates and the TypeScript exported-function module.
///   Each method translates the spec condition against the target type's members (rooted at the
///   <c>$target</c> parameter rather than <c>$this</c>). PHP has no extension methods, so static
///   methods on a dedicated class are idiomatic.</item>
/// </list>
/// </summary>
public sealed partial class PhpEmitter
{
    // -----------------------------------------------------------------------
    // Dispatcher — called from the Emit loop in PhpEmitter.cs
    // -----------------------------------------------------------------------

    /// <summary>
    /// Dispatches a single <see cref="ServiceDecl"/> to the operations and/or use-cases emitters,
    /// mirroring <c>PythonEmitter.EmitServiceFiles</c> and <c>TypeScriptEmitter</c>.
    /// </summary>
    private void EmitServiceFiles(
        PhpEmitContext emit,
        List<EmittedFile> files,
        ServiceDecl svc,
        string ctxName,
        PhpTypeMapper typeMapper)
    {
        if (svc.Operations.Count > 0)
        {
            files.Add(EmitDomainService(emit, svc, ctxName, typeMapper));
        }

        if (svc.UseCases.Count > 0)
        {
            files.Add(EmitApplicationService(emit, svc, ctxName, typeMapper));
        }
    }

    // -----------------------------------------------------------------------
    // R10.2 — Domain service → stateless class of pure operations
    // -----------------------------------------------------------------------

    /// <summary>
    /// Emits a domain service's pure operations as a PHP class.
    /// <para>
    /// A service where ALL operations have expression bodies → <c>final class</c>. A service
    /// where ANY operation is bodyless → <c>abstract class</c> (the bodyless operations become
    /// <c>abstract</c> method declarations — seams the consumer implements). This mirrors the
    /// TypeScript <c>abstract class</c> pattern and the C# domain-service class shape.
    /// </para>
    /// </summary>
    private EmittedFile EmitDomainService(
        PhpEmitContext emit, ServiceDecl svc, string ctxName, PhpTypeMapper typeMapper)
    {
        var name = PhpNaming.ClassName(svc.Name);
        var isAbstract = svc.Operations.Any(op => op.Body is null);

        var sb = new StringBuilder();
        WriteDoc(sb, svc.Doc ?? "A stateless domain service.", "");

        sb.Append(isAbstract ? "abstract " : "final ").Append("class ").Append(name).Append("\n{\n");

        // Per-parameter import hint for Assemble/CollectUses (issue #1718, the fourth call site of
        // the #1701/#1712/#1716 gap): an operation's parameter's own `use` import must resolve
        // against ITS declared type's context — the parameter's explicit `Context.Type` qualifier
        // when present, else this service's own declaring context — not unconditionally this
        // service's own context. A service file isn't tied to one entity's own field set, so it
        // gets its own dictionary built from scratch (rather than extending an existing one).
        var symbolContext = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (OperationDecl op in svc.Operations)
        {
            foreach (Param p in op.Parameters)
            {
                CollectImportHints(p.Type, ctxName, symbolContext);
            }
            CollectImportHints(op.ReturnType, ctxName, symbolContext);
        }

        var translator = new PhpExpressionTranslator(
            emit.Index,
            Array.Empty<Member>(),
            emit.EnumMemberToType,
            ctxName,
            regexMatchTimeoutMs: _options.RegexMatchTimeoutMs);

        var first = true;
        foreach (OperationDecl op in svc.Operations)
        {
            if (!first)
            {
                sb.Append('\n');
            }

            first = false;
            var opDocParams = op.Parameters
                .Select(p => (PhpNaming.EscapeIdentifier(PhpNaming.MethodName(p.Name)), p.Type))
                .ToList();
            var method = PhpNaming.MethodName(op.Name);
            var ret = typeMapper.Map(op.ReturnType, ctxName);
            var paramList = string.Join(", ", op.Parameters.Select(p =>
                $"{typeMapper.Map(p.Type, ctxName)} ${PhpNaming.EscapeIdentifier(PhpNaming.MethodName(p.Name))}"));

            if (op.Body is null)
            {
                WriteMethodDoc(sb, Indent, typeMapper, opDocParams, op.ReturnType, op.Doc, ctxName);

                // Bodyless operation → abstract seam
                sb.Append(Indent).Append("abstract public function ").Append(method)
                  .Append('(').Append(paramList).Append("): ").Append(ret).Append(";\n");
            }
            else
            {
                // Concrete operation → translate expression body
                foreach (Param p in op.Parameters)
                {
                    translator.PushLocal(p.Name, p.Type);
                }

                var expectedEnum = emit.Index.Classify(op.ReturnType.Qualifier ?? translator.Context, op.ReturnType.Name) == TypeKind.Enum
                    ? op.ReturnType.Name
                    : null;
                var body = translator.TranslateReconciled(op.Body, PhpExpressionTranslator.NameMode.Property, expectedEnum, op.ReturnType);
                // A `T?` operation whose body can never be null narrows to `T` (PHP return types are
                // covariant): phpstan 2.4 rejects a nullable return type the body never produces.
                // The @return docblock narrows with it (computed BEFORE the doc is written): a `List<X>?` maps to
                // a native `array` but would still document `list<X>|null`, which phpstan rejects too.
                var docReturnType = op.ReturnType;
                if (op.ReturnType.IsOptional && translator.IsDefinitelyNonNull(op.Body))
                {
                    docReturnType = op.ReturnType with { IsOptional = false };
                    if (ret.StartsWith('?'))
                    {
                        ret = ret[1..];
                    }
                }

                WriteMethodDoc(sb, Indent, typeMapper, opDocParams, docReturnType, op.Doc, ctxName);

                foreach (Param p in op.Parameters)
                {
                    translator.PopLocal(p.Name);
                }

                sb.Append(Indent).Append("public function ").Append(method)
                  .Append('(').Append(paramList).Append("): ").Append(ret).Append("\n");
                sb.Append(Indent).Append("{\n");
                sb.Append(Indent).Append(Indent).Append("return ").Append(body).Append(";\n");
                sb.Append(Indent).Append("}\n");
            }
        }

        sb.Append("}\n");

        return new EmittedFile(
            PathFor(ctxName, KindFolder.Services, name),
            Assemble(ctxName, KindFolder.Services, sb.ToString(), name,
                symbolContext.Count > 0 ? symbolContext : null),
            Kind: KindForFolder(KindFolder.Services));
    }

    // -----------------------------------------------------------------------
    // R12.2 — Application service → use-case interface
    // -----------------------------------------------------------------------

    /// <summary>
    /// The use-case interface's class name: the service's own name, or <c>&lt;Svc&gt;UseCases</c> when the service also has
    /// operations, whose domain-service class already takes <c>Services/&lt;Svc&gt;.php</c> (the Rust trait convention).
    /// </summary>
    private static string UseCaseInterfaceName(ServiceDecl svc) =>
        PhpNaming.ClassName(svc.Name) + (svc.Operations.Count > 0 ? "UseCases" : "");

    /// <summary>
    /// Emits a service's application boundary (R12.2) as a PHP <c>interface</c>: one method per
    /// use case. A use case with no <see cref="UseCaseDecl.ReturnType"/> (command-style) emits as
    /// <c>…: void</c>; a query-style use case emits as <c>…: &lt;MappedReturnType&gt;</c>.
    /// Mirrors the C# <c>I&lt;Name&gt;</c> interface and Python/TypeScript Protocol/interface.
    /// A service that also has operations names it <see cref="UseCaseInterfaceName"/>, so the two never share a path.
    /// </summary>
    private EmittedFile EmitApplicationService(
        PhpEmitContext emit, ServiceDecl svc, string ctxName, PhpTypeMapper typeMapper)
    {
        var name = UseCaseInterfaceName(svc);

        var sb = new StringBuilder();
        WriteDoc(sb, svc.Doc ?? $"Application-service boundary for the {svc.Name} use cases.", "");

        sb.Append("interface ").Append(name).Append("\n{\n");

        // Per-parameter import hint for Assemble/CollectUses (issue #1718, the fourth call site of
        // the #1701/#1712/#1716 gap): a use case's parameter's own `use` import must resolve
        // against ITS declared type's context — the parameter's explicit `Context.Type` qualifier
        // when present, else this service's own declaring context — not unconditionally this
        // service's own context. A service file isn't tied to one entity's own field set, so it
        // gets its own dictionary built from scratch (rather than extending an existing one).
        var symbolContext = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (UseCaseDecl uc in svc.UseCases)
        {
            foreach (Param p in uc.Parameters)
            {
                CollectImportHints(p.Type, ctxName, symbolContext);
            }
            if (uc.ReturnType is not null)
            {
                CollectImportHints(uc.ReturnType, ctxName, symbolContext);
            }
        }

        var first = true;
        foreach (UseCaseDecl uc in svc.UseCases)
        {
            if (!first)
            {
                sb.Append('\n');
            }

            first = false;
            var ucDocParams = uc.Parameters
                .Select(p => (PhpNaming.EscapeIdentifier(PhpNaming.MethodName(p.Name)), p.Type))
                .ToList();
            WriteMethodDoc(sb, Indent, typeMapper, ucDocParams, uc.ReturnType, uc.Doc, ctxName);

            var method = PhpNaming.MethodName(uc.Name);
            var ret = uc.ReturnType is null ? "void" : typeMapper.Map(uc.ReturnType, ctxName);
            var paramList = string.Join(", ", uc.Parameters.Select(p =>
                $"{typeMapper.Map(p.Type, ctxName)} ${PhpNaming.EscapeIdentifier(PhpNaming.MethodName(p.Name))}"));

            sb.Append(Indent).Append("public function ").Append(method)
              .Append('(').Append(paramList).Append("): ").Append(ret).Append(";\n");
        }

        sb.Append("}\n");

        return new EmittedFile(
            PathFor(ctxName, KindFolder.Services, name),
            Assemble(ctxName, KindFolder.Services, sb.ToString(), name,
                symbolContext.Count > 0 ? symbolContext : null),
            Kind: KindForFolder(KindFolder.Services));
    }

    // -----------------------------------------------------------------------
    // R10.1 — Specifications → static predicate class
    // -----------------------------------------------------------------------

    /// <summary>
    /// Emits a context's reusable specifications (R10.1) as static boolean predicate methods on a
    /// <c>final class &lt;Context&gt;Specifications</c>. Each spec becomes:
    /// <c>public static function is&lt;Name&gt;(&lt;TargetType&gt; $target): bool</c> evaluating
    /// the spec condition with members rooted at <c>$target</c>. Mirrors the C# static-class
    /// extension predicates and the TypeScript exported-function module, adapting to PHP idiom
    /// (static class instead of extension methods or exported functions).
    /// </summary>
    private EmittedFile EmitSpecifications(
        PhpEmitContext emit,
        IReadOnlyList<SpecDecl> specs,
        string ctxName,
        PhpTypeMapper typeMapper)
    {
        var ctxPascal = PhpNaming.ToPascalCase(ctxName);
        var name = ctxPascal + "Specifications";

        var sb = new StringBuilder();
        WriteDoc(sb, $"Reusable boolean predicates for the {ctxName} bounded context.", "");
        sb.Append("final class ").Append(name).Append("\n{\n");

        var first = true;
        foreach (SpecDecl spec in specs)
        {
            if (!first)
            {
                sb.Append('\n');
            }

            first = false;
            WriteDoc(sb, spec.Doc, Indent);

            var fn = PhpNaming.MethodName("is" + SpecPredicateSubject(PhpNaming.ToPascalCase(spec.Name)));
            var targetClass = PhpNaming.ClassName(spec.TargetType);

            // Gather target-type members so the translator can resolve member references.
            IReadOnlyList<Member> members = SpecTargetMembers(ctxName, spec.TargetType, emit.Index);
            var translator = new PhpExpressionTranslator(
                emit.Index,
                members,
                emit.EnumMemberToType,
                ctxName,
                memberReceiver: "target",
                regexMatchTimeoutMs: _options.RegexMatchTimeoutMs);

            var body = translator.Translate(spec.Condition, PhpExpressionTranslator.NameMode.Property);

            sb.Append(Indent).Append("public static function ").Append(fn)
              .Append('(').Append(targetClass).Append(" $target): bool\n");
            sb.Append(Indent).Append("{\n");
            sb.Append(Indent).Append(Indent).Append("return ").Append(body).Append(";\n");
            sb.Append(Indent).Append("}\n");
        }

        sb.Append("}\n");

        return new EmittedFile(
            PathFor(ctxName, KindFolder.Specifications, name),
            Assemble(ctxName, KindFolder.Specifications, sb.ToString(), name),
            Kind: KindForFolder(KindFolder.Specifications));
    }

    /// <summary>
    /// The PascalCase spec subject with a redundant leading <c>Is</c> word stripped, so the emitted
    /// <c>is</c>-predicate name doesn't double: <c>IsFreeOrder</c> → <c>FreeOrder</c> (→ <c>isFreeOrder</c>),
    /// not <c>isIsFreeOrder</c>. A non-predicate name that merely starts with "Is" (e.g. <c>Island</c>)
    /// is left intact — the character after "Is" must be uppercase for it to count as a word prefix.
    /// Mirrors the identical de-doubling in the TypeScript emitter (#396).
    /// </summary>
    internal static string SpecPredicateSubject(string pascalName) =>
        pascalName.Length > 2 && pascalName[0] == 'I' && pascalName[1] == 's' && char.IsUpper(pascalName[2])
            ? pascalName[2..]
            : pascalName;

    /// <summary>
    /// Members in scope for a spec on <paramref name="targetType"/>: entities get a synthetic
    /// <c>id</c> member added (unless the entity already declares one). Mirrors the C# and TS
    /// emitters' <c>SpecTargetMembers</c>.
    /// </summary>
    private static IReadOnlyList<Member> SpecTargetMembers(string ctxName, string targetType, ModelIndex index)
    {
        if (!index.TryGetDeclIn(ctxName, targetType, out TypeDecl? decl) && !index.TryGetDecl(targetType, out decl))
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
}
