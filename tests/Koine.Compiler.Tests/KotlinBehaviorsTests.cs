using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// State-machine transition guards for the Kotlin backend (issue #1104, Phase 2 Task 3) — the Kotlin
/// analogue of <see cref="JavaBehaviorsTests"/>. A transition on a <c>states</c>-governed field is preceded
/// by a reachability guard throwing <c>koine.runtime.DomainException</c>, suppressed when a <c>requires</c>
/// already restates its single legal source. The <c>kotlinc</c> proof lives in
/// <see cref="Conformance.KotlinConformanceTests"/>.
/// </summary>
public class KotlinBehaviorsTests
{
    /// <summary>Same lifecycle as the Java suite: several sources for one target, a guarded rule, and a restated precondition.</summary>
    internal const string Fixture = """
        context Sales {
          /// The lifecycle state of an order; the `states` machine below fixes the legal transitions.
          enum OrderStatus { Draft, Placed, InKitchen, Completed, Cancelled }

          aggregate Ordering root Order {
            entity Order identified by OrderId {
              status:  OrderStatus = Draft
              paid:    Bool        = false

              states status {
                Draft     -> Placed, Cancelled
                Placed    -> InKitchen, Cancelled
                InKitchen -> Completed when paid
                Completed
                Cancelled
              }

              /// Places a draft order. The precondition already states the only legal source.
              command place {
                requires status == Draft "only a draft order can be placed"
                status -> Placed
              }

              /// Cancels an order — legal from two different source states.
              command cancel {
                status -> Cancelled
              }

              /// Completes an order — legal only from InKitchen, and only when paid.
              command complete {
                status -> Completed
              }
            }
          }
        }
        """;

    [Fact]
    public Task Kotlin_state_machine_transitions_are_guarded()
    {
        var result = new KoineCompiler().Compile(Fixture, new KotlinEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        var order = result.Files.Single(f => f.RelativePath.EndsWith("/Order.kt", StringComparison.Ordinal)).Contents;

        order.ShouldContain("if (!((this.status == OrderStatus.Draft) || (this.status == OrderStatus.Placed))) throw");
        order.ShouldContain("if (!(this.status == OrderStatus.InKitchen && (this.paid))) throw");
        order.ShouldContain("throw koine.runtime.DomainException(\"illegal transition of status to Cancelled\")");
        order.ShouldContain("throw koine.runtime.DomainException(\"illegal transition of status to Completed\")");
        // `place`'s only legal source is already its precondition, so no second guard restates it.
        order.ShouldNotContain("illegal transition of status to Placed");
        return Verify(order).UseDirectory("Snapshots");
    }

    /// <summary>
    /// A guard reads PERSISTED state: a command parameter named like the guarded member must not shadow it,
    /// and a transition to a parameter (a dynamic target) gets no guard at all.
    /// </summary>
    internal const string ShadowFixture = """
        context Sales {
          enum Phase { Open, Review, Closed }

          aggregate Tickets root Ticket {
            entity Ticket identified by TicketId {
              phase:    Phase = Open
              approved: Bool  = false

              states phase {
                Open   -> Review
                Review -> Closed when approved
                Closed
              }

              command close(approved: Bool) {
                phase -> Closed
              }

              command moveTo(next: Phase) {
                phase -> next
              }
            }
          }
        }
        """;

    [Fact]
    public void Guard_reads_persisted_state_and_skips_a_dynamic_target()
    {
        var result = new KoineCompiler().Compile(ShadowFixture, new KotlinEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        var ticket = result.Files.Single(f => f.RelativePath.EndsWith("/Ticket.kt", StringComparison.Ordinal)).Contents;

        ticket.ShouldContain("if (!(this.phase == Phase.Review && (this.approved))) throw");
        ticket.ShouldNotContain("illegal transition of phase to next");
    }
}
