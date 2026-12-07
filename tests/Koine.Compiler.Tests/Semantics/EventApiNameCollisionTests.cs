using Koine.Compiler.Ast;
using Koine.Compiler.Diagnostics;
using Koine.Compiler.Semantics;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// #1835 — a member/command/factory whose emitted C# name collides with the generated domain- or
/// integration-event API must be a Koine diagnostic, but only when the entity actually carries that
/// API (the emitter gates on <c>EmitsEvents</c>/<c>PublishesEvents</c>; the validator mirrors it).
/// </summary>
public class EventApiNameCollisionTests
{
    private static IReadOnlyList<Diagnostic> Diagnose(string source) => new KoineCompiler().Diagnose(source);

    private static string Model(string entityBody, bool publishes = false) => $$"""
        context Ordering {
          value OrderId { value: String }
          event Shipped { orderId: OrderId }
          {{(publishes ? "publishes OrderPlaced\n  integration event OrderPlaced { orderId: OrderId }" : "")}}

          aggregate Sales root Order {
            entity Order identified by OrderId {
              {{entityBody}}
            }
          }
        }
        """;

    private const string Emit = "command ship { emit Shipped(orderId: id) }";
    private const string Publish = "command place { publish OrderPlaced(orderId: id) }";

    private static void ShouldReject(string src, string code) =>
        Diagnose(src).ShouldContain(d => d.Code == code);

    private static void ShouldAccept(string src) =>
        Diagnose(src).Where(d => d.Severity == DiagnosticSeverity.Error).ShouldBeEmpty();

    [Fact]
    public void Member_domainEvents_on_an_emitting_entity_is_rejected() =>
        ShouldReject(Model($"domainEvents: Int = 0\n{Emit}"), DiagnosticCodes.ReservedGeneratedMember);

    [Fact]
    public void Command_clearDomainEvents_on_an_emitting_entity_is_rejected() =>
        ShouldReject(Model($"command clearDomainEvents {{ }}\n{Emit}"), DiagnosticCodes.CommandNameCollision);

    [Fact]
    public void Member_integrationEvents_on_a_publishing_root_is_rejected() =>
        ShouldReject(Model($"integrationEvents: Int = 0\n{Publish}", publishes: true), DiagnosticCodes.ReservedGeneratedMember);

    [Fact]
    public void Command_clearIntegrationEvents_on_a_publishing_root_is_rejected() =>
        ShouldReject(Model($"command clearIntegrationEvents {{ }}\n{Publish}", publishes: true), DiagnosticCodes.CommandNameCollision);

    [Fact]
    public void Member_integrationEvents_without_publish_is_legal() =>
        ShouldAccept(Model($"integrationEvents: Int = 0\n{Emit}"));

    [Fact]
    public void Member_domainEvents_without_emit_is_legal() =>
        ShouldAccept(Model("domainEvents: Int = 0"));

    [Fact]
    public void Factory_integrationEvents_on_a_non_publishing_entity_is_legal() =>
        ShouldAccept(Model("create integrationEvents(order: OrderId) { }"));

    [Fact]
    public void Member_DomainEvents_on_an_entity_whose_only_emit_is_in_a_factory_is_rejected() =>
        ShouldReject(Model("DomainEvents: Int = 0\ncreate open(order: OrderId) { emit Shipped(orderId: id) }"),
            DiagnosticCodes.ReservedGeneratedMember);

    [Fact]
    public void Generated_member_names_are_shape_gated()
    {
        var neither = Model("n: Int = 0");
        var emits = Model(Emit);
        var publishes = Model(Publish, publishes: true);
        var both = Model($"{Emit}\n{Publish}", publishes: true);

        string[] Names(string src)
        {
            var model = new KoineCompiler().Parse(src).Model!;
            return EntityBehaviorValidator.GeneratedMemberNamesFor(model.Contexts.Single().AllEntities().Single())
                .Order(StringComparer.Ordinal).ToArray();
        }

        Names(neither).ShouldBe(["Equals", "GetHashCode", "Id"]);
        Names(emits).ShouldBe(["ClearDomainEvents", "DomainEvents", "Equals", "GetHashCode", "Id"]);
        Names(publishes).ShouldBe(["ClearIntegrationEvents", "Equals", "GetHashCode", "Id", "IntegrationEvents"]);
        Names(both).Length.ShouldBe(7);
    }
}
