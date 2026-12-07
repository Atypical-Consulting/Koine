using System.Text;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;

namespace Koine.Compiler;

/// <summary>
/// The command-pipeline slice of the opt-in PHP Infrastructure layer (<c>--layers infrastructure</c>, #2141):
/// per bounded context a <c>ValidationBehavior</c> (runs the supplied validators before the handler), a
/// <c>TransactionBehavior</c> (commits the context's unit of work after a successful handler) and a
/// <c>&lt;Context&gt;Infrastructure</c> composition root that assembles them over the unit of work the caller
/// supplies — the PHP analogue of the C# <c>IPipelineBehavior</c> decorators and DI extension, and a port of
/// the TypeScript <c>Behaviors.ts</c>. The shared <c>PipelineBehavior</c>/<c>Validator</c>/<c>ValidationException</c>
/// contracts live in the once-emitted runtime (<see cref="PhpRuntime.InfrastructureInterfaces"/>).
/// The concrete repositories, unit of work and outbox (O01/O02) live in PhpEmitter.Infrastructure*.cs.
/// </summary>
public sealed partial class PhpEmitter
{
    /// <summary>
    /// Emits the Infrastructure layer for every context with an entity-rooted aggregate (the unit-of-work gate): the
    /// concrete repositories and unit of work (#2139), the outbox dispatcher for a publishing context (#2140), then the
    /// pipeline behaviors and composition root (#2141).
    /// </summary>
    private void EmitInfrastructure(KoineModel model, List<EmittedFile> files, PhpTypeMapper typeMapper)
    {
        foreach (ContextNode ctx in model.Contexts)
        {
            var aggregates = ctx.Types.OfType<AggregateDecl>().Where(a => a.RootEntity() is not null).ToList();
            if (aggregates.Count == 0)
            {
                continue;
            }

            foreach (AggregateDecl agg in aggregates)
            {
                files.Add(EmitRepositoryImpl(ctx.Name, agg, typeMapper));
            }

            var outbox = UsesOutbox(ctx);
            files.Add(EmitUnitOfWorkImpl(ctx.Name, aggregates, outbox));
            if (outbox)
            {
                files.Add(EmitIntegrationEventDispatcher(ctx.Name));
            }

            files.Add(EmitValidationBehavior(ctx.Name));
            files.Add(EmitTransactionBehavior(ctx.Name));
            files.Add(EmitCompositionRoot(ctx.Name));
        }
    }

    private EmittedFile InfraFile(string contextName, string className, string body) =>
        new(PathFor(contextName, KindFolder.Infrastructure, className),
            Assemble(contextName, KindFolder.Infrastructure, body, className));

    private EmittedFile EmitValidationBehavior(string contextName)
    {
        var sb = new StringBuilder();
        WriteDoc(sb, "Validation behavior: runs every supplied validator before the handler and throws "
            + "ValidationException on failure. With no validators it is a pass-through.", "");
        sb.Append("final class ValidationBehavior implements \\Koine\\Runtime\\PipelineBehavior\n{\n");
        sb.Append(Indent).Append("/** @param list<\\Koine\\Runtime\\Validator> $validators */\n");
        sb.Append(Indent).Append("public function __construct(public readonly array $validators = [])\n");
        sb.Append(Indent).Append("{\n").Append(Indent).Append("}\n\n");
        sb.Append(Indent).Append("public function handle(object $request, callable $next): mixed\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("$errors = [];\n");
        sb.Append(Indent).Append(Indent).Append("foreach ($this->validators as $validator) {\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("foreach ($validator->validate($request) as $error) {\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append(Indent).Append("$errors[] = $error;\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("}\n");
        sb.Append(Indent).Append(Indent).Append("}\n");
        sb.Append(Indent).Append(Indent).Append("if ($errors !== []) {\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("throw new \\Koine\\Runtime\\ValidationException($errors);\n");
        sb.Append(Indent).Append(Indent).Append("}\n\n");
        sb.Append(Indent).Append(Indent).Append("return $next();\n");
        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");
        return InfraFile(contextName, "ValidationBehavior", sb.ToString());
    }

    private EmittedFile EmitTransactionBehavior(string contextName)
    {
        var uow = PhpNaming.ToPascalCase(contextName) + "UnitOfWork";
        var sb = new StringBuilder();
        WriteDoc(sb, "Transaction behavior: commits the unit of work after a successful handler.", "");
        sb.Append("final class TransactionBehavior implements \\Koine\\Runtime\\PipelineBehavior\n{\n");
        sb.Append(Indent).Append("public function __construct(public readonly ").Append(uow).Append(" $unitOfWork)\n");
        sb.Append(Indent).Append("{\n").Append(Indent).Append("}\n\n");
        sb.Append(Indent).Append("public function handle(object $request, callable $next): mixed\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("$response = $next();\n");
        sb.Append(Indent).Append(Indent).Append("$this->unitOfWork->commit();\n\n");
        sb.Append(Indent).Append(Indent).Append("return $response;\n");
        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");
        return InfraFile(contextName, "TransactionBehavior", sb.ToString());
    }

    /// <summary>
    /// The context's composition root: <c>&lt;Context&gt;Infrastructure::compose($unitOfWork, $validators)</c>
    /// assembles the behaviors (validation outermost, then transaction) around the supplied unit of work, and
    /// <c>dispatch()</c> runs a handler through that pipeline. The idiomatic PHP analogue of C#'s
    /// <c>Add&lt;Context&gt;Infrastructure(IServiceCollection)</c> (PSR-4 has no free functions to autoload).
    /// </summary>
    private EmittedFile EmitCompositionRoot(string contextName)
    {
        var ctx = PhpNaming.ToPascalCase(contextName);
        var cls = ctx + "Infrastructure";
        var uow = ctx + "UnitOfWork";
        var sb = new StringBuilder();
        WriteDoc(sb, $"The assembled {contextName} infrastructure: the unit of work and the command-pipeline behaviors.", "");
        sb.Append("final class ").Append(cls).Append("\n{\n");
        sb.Append(Indent).Append("/** @param list<\\Koine\\Runtime\\PipelineBehavior> $behaviors */\n");
        sb.Append(Indent).Append("public function __construct(\n");
        sb.Append(Indent).Append(Indent).Append("public readonly ").Append(uow).Append(" $unitOfWork,\n");
        sb.Append(Indent).Append(Indent).Append("public readonly array $behaviors,\n");
        sb.Append(Indent).Append(") {\n").Append(Indent).Append("}\n\n");
        sb.Append(Indent).Append("/**\n");
        sb.Append(Indent).Append(" * Composition root: wires validation then transaction behaviors over the supplied unit of work.\n");
        sb.Append(Indent).Append(" *\n");
        sb.Append(Indent).Append(" * @param list<\\Koine\\Runtime\\Validator> $validators\n");
        sb.Append(Indent).Append(" */\n");
        sb.Append(Indent).Append("public static function compose(").Append(uow).Append(" $unitOfWork, array $validators = []): self\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("return new self($unitOfWork, [\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("new ValidationBehavior($validators),\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("new TransactionBehavior($unitOfWork),\n");
        sb.Append(Indent).Append(Indent).Append("]);\n");
        sb.Append(Indent).Append("}\n\n");
        sb.Append(Indent).Append("/** @param callable(object): mixed $handler */\n");
        sb.Append(Indent).Append("public function dispatch(object $request, callable $handler): mixed\n");
        sb.Append(Indent).Append("{\n");
        sb.Append(Indent).Append(Indent).Append("$next = static fn (): mixed => $handler($request);\n");
        sb.Append(Indent).Append(Indent).Append("foreach (array_reverse($this->behaviors) as $behavior) {\n");
        sb.Append(Indent).Append(Indent).Append(Indent).Append("$next = static fn (): mixed => $behavior->handle($request, $next);\n");
        sb.Append(Indent).Append(Indent).Append("}\n\n");
        sb.Append(Indent).Append(Indent).Append("return $next();\n");
        sb.Append(Indent).Append("}\n");
        sb.Append("}\n");
        return InfraFile(contextName, cls, sb.ToString());
    }
}
