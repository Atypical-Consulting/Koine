using System.Text;
using Koine.Compiler.Ast;

namespace Koine.Compiler;

/// <summary>
/// The policy slice of <see cref="RustEmitter"/> (R10.3, issue #2161), the Rust analogue of the C#
/// <c>EmitPolicy</c>: a domain event to command reaction, emitted as a reactor <c>trait</c> seam the
/// consumer implements. Like every other backend Koine does NOT generate the imperative
/// cross-aggregate call; the intended reaction (target command and arguments, translated from the
/// triggering event's fields rooted at <c>event</c>) is recorded in the doc comment.
/// </summary>
public sealed partial class RustEmitter
{
    private void EmitPolicies(StringBuilder body, RustEmitContext emit, ContextNode ctx)
    {
        foreach (PolicyDecl policy in ctx.Policies)
        {
            var typeMapper = new RustTypeMapper(emit.Index, ctx.Name, _options);
            var eventType = RustNaming.ToPascalCase(policy.EventName);

            // Resolved context-aware (#1849): the flat index is last-write-wins across same-named events.
            IReadOnlyList<Member> eventMembers =
                emit.Index.TryGetDecl(ctx.Name, policy.EventName, out TypeDecl ed) && ed is EventDecl ev
                    ? ev.Members
                    : Array.Empty<Member>();
            var translator = new RustExpressionTranslator(
                emit.Index, eventMembers, emit.EnumMemberToType, emit.EnumVariants, typeMapper, ctx.Name,
                memberReceiver: "event");

            PolicyReaction r = policy.Reaction;
            var args = string.Join(", ", r.Args.Select(a =>
                RustNaming.Field(a.Parameter) + ": " + translator.Translate(a.Value)));
            var sketch = $"{RustNaming.ToPascalCase(r.TargetType)}::{RustNaming.ToSnakeCase(r.CommandName)}({args})";
            var traitName = RustNaming.ToPascalCase(policy.Name + "Policy");

            body.Append('\n');
            body.Append("/// Policy seam: when `").Append(eventType).Append("` occurs, the intended reaction is\n");
            body.Append("/// `").Append(sketch).Append("`. Koine does not generate the cross-aggregate call\n");
            body.Append("/// (no imperative logic in the model); implement `react` to wire it.\n");
            body.Append("pub trait ").Append(traitName).Append(" {\n");
            body.Append(Indent).Append("fn react(&self, event: &").Append(eventType).Append(") -> Result<(), DomainError>;\n");
            body.Append("}\n");
        }
    }
}
