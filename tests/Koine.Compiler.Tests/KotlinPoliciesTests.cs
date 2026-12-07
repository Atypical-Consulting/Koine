using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// Policy and integration-subscriber seams for the Kotlin backend (issue #1104, Phase 2 Task 4) — the
/// Kotlin analogue of <see cref="JavaPoliciesTests"/> and the subscriber half of
/// <see cref="JavaInfrastructureTests"/>. The <c>kotlinc</c> proof lives in
/// <see cref="Conformance.KotlinConformanceTests"/>.
/// </summary>
public class KotlinPoliciesTests
{
    /// <summary>A policy over a local event, plus a subscription to another context's integration event.</summary>
    internal const string Fixture = """
        context Sales {
          integration event OrderPlaced {
            orderRef: String
          }

          publishes OrderPlaced

          /// Recorded when a charge is captured. Triggers the ledger-posting policy.
          event ChargeCaptured {
            charge:         Int
            capturedAmount: Decimal
          }

          aggregate Books root LedgerEntry {
            entity LedgerEntry identified by LedgerEntryId {
              charge:  Int
              balance: Decimal

              /// Post an amount to the ledger entry.
              command record(amount: Decimal) {
                balance -> amount
              }
            }
          }

          /// R10.3 — react to a captured charge by posting it to the ledger.
          policy PostToLedger when ChargeCaptured then Books.record(amount: capturedAmount)
        }

        context Shipping {
          subscribes Sales.OrderPlaced

          aggregate Fulfillment root Shipment {
            entity Shipment identified by ShipmentId {
              orderRef: String
            }
          }
        }
        """;

    /// <summary>Two publishers of the same event short name, both subscribed to by one context.</summary>
    private const string AmbiguousFixture = """
        context Sales {
          integration event Changed {
            ref: String
          }
          publishes Changed
        }

        context Billing {
          integration event Changed {
            ref: String
          }
          publishes Changed
        }

        context Audit {
          subscribes Sales.Changed
          subscribes Billing.Changed
        }
        """;

    private static IReadOnlyList<Koine.Compiler.Emit.EmittedFile> Compile(string source)
    {
        var result = new KoineCompiler().Compile(source, new KotlinEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    [Fact]
    public Task Kotlin_policy_and_subscriber_emit_expected_seams()
    {
        var files = Compile(Fixture);
        var policy = files.Single(f => f.RelativePath.EndsWith("/sales/PostToLedgerPolicy.kt", StringComparison.Ordinal));
        var handler = files.Single(f => f.RelativePath.EndsWith("/shipping/HandleOrderPlaced.kt", StringComparison.Ordinal));

        policy.Contents.ShouldContain("fun interface PostToLedgerPolicy {");
        policy.Contents.ShouldContain("fun react(event: ChargeCaptured)");
        policy.Contents.ShouldContain("Books.record(amount = event.capturedAmount)");
        handler.Contents.ShouldContain("interface HandleOrderPlaced {");
        handler.Contents.ShouldContain("suspend fun handle(event: koine.generated.sales.OrderPlaced)");
        return Verify(TestSupport.Render([policy, handler])).UseDirectory("Snapshots");
    }

    [Fact]
    public void Subscriber_names_are_publisher_qualified_when_the_event_short_name_is_ambiguous()
    {
        var files = Compile(AmbiguousFixture);

        files.ShouldContain(f => f.RelativePath.EndsWith("/audit/HandleSalesChanged.kt", StringComparison.Ordinal));
        files.ShouldContain(f => f.RelativePath.EndsWith("/audit/HandleBillingChanged.kt", StringComparison.Ordinal));
    }
}
