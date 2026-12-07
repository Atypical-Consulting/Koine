using System.Text;
using Koine.Compiler.Ast;

namespace Koine.Compiler;

/// <summary>
/// The state-machine slice of <see cref="KotlinEmitter"/> (R7, Phase 2 / issue #1104) — the Kotlin port of
/// <c>JavaEmitter.Behaviors.cs</c> (itself the analogue of the C# emitter's <c>WriteStateMachineGuard</c>).
/// A transition on a field governed by a <c>states</c> block, with a literal target state, is preceded by
/// a reachability guard: the move is illegal unless the current state is one of the rule sources that
/// reach the target, so an illegal move throws <c>koine.runtime.DomainException</c> before the entity is
/// mutated.
/// </summary>
public sealed partial class KotlinEmitter
{
    /// <summary>
    /// Writes the reachability guard preceding one transition. A no-op when the field has no state machine,
    /// the target is dynamic or unreachable (the latter already KOI0703), or when the guard would carry a
    /// SINGLE source condition that one of the behavior's own <c>requires</c> already states verbatim —
    /// that precondition was emitted, with the modeller's own message, just above.
    /// </summary>
    private static void WriteTransitionGuard(
        StringBuilder sb, KotlinEmitContext emit, EntityDecl entity, CommandDecl cmd, Transition tr,
        KotlinExpressionTranslator translator, ISet<string> requiresConds)
    {
        Member? field = entity.Members.FirstOrDefault(m => m.Name == tr.Field);
        StatesDecl? states = entity.States.FirstOrDefault(s => s.Field == tr.Field);
        if (field is null || states is null || tr.Value is not IdentifierExpr target
            || emit.Index.Classify(field.Type.Qualifier ?? translator.Context, field.Type.Name) != TypeKind.Enum
            || !emit.Index.EnumsDeclaring(translator.Context, target.Name).Contains(field.Type.Name))
        {
            return;
        }

        var sources = states.Rules.Where(r => r.To.Contains(target.Name)).ToList();
        if (sources.Count == 0)
        {
            return;
        }

        // A guard reads PERSISTED entity state, so a same-named command parameter must not shadow the
        // member it names while the source checks (and any per-rule `when`) are translated.
        foreach (Param p in cmd.Parameters)
        {
            translator.PopLocal(p.Name);
        }

        // Each source check is rendered through the translator from a synthetic `field == Source`, so it is
        // textually identical to a `requires field == Source` precondition — which is what the
        // restates-a-precondition suppression below compares against.
        var conditions = sources.Select(r =>
        {
            var srcEq = StripOuterParens(translator.Translate(
                new BinaryExpr(BinaryOp.Eq, new IdentifierExpr(tr.Field), new IdentifierExpr(r.From)),
                KotlinExpressionTranslator.NameMode.Property, field.Type.Name));
            return r.Guard is null
                ? srcEq
                : $"{srcEq} && ({translator.Translate(r.Guard, KotlinExpressionTranslator.NameMode.Property)})";
        }).ToList();

        foreach (Param p in cmd.Parameters)
        {
            translator.PushLocal(p.Name, p.Type);
        }

        if (conditions.Count == 1 && requiresConds.Contains(conditions[0]))
        {
            return;
        }

        var test = conditions.Count == 1 ? conditions[0] : string.Join(" || ", conditions.Select(c => "(" + c + ")"));
        sb.Append(Indent).Append(Indent).Append("if (!(").Append(test)
          .Append(")) throw koine.runtime.DomainException(")
          .Append(KotlinStringLiteral($"illegal transition of {tr.Field} to {target.Name}")).Append(")\n");
    }

    /// <summary>
    /// Removes one balanced outer parenthesis pair when the whole string is wrapped in it
    /// (<c>(a == b)</c> → <c>a == b</c>), leaving <c>(a) &amp;&amp; (b)</c> untouched. A private copy of the
    /// C#/Python/Java <c>StripOuterParens</c> — #1725 lifts these into <c>Koine.Emit.Common</c>.
    /// </summary>
    private static string StripOuterParens(string s)
    {
        if (s.Length < 2 || s[0] != '(' || s[^1] != ')')
        {
            return s;
        }

        var depth = 0;
        for (var i = 0; i < s.Length; i++)
        {
            if (s[i] == '(')
            {
                depth++;
            }
            else if (s[i] == ')')
            {
                depth--;
                if (depth == 0 && i != s.Length - 1)
                {
                    return s;
                }
            }
        }

        return s[1..^1];
    }
}
