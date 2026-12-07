using Koine.Compiler.Diagnostics;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>#1840: a transition writing a non-optional value narrows the optional member for the rest of that command body only.</summary>
public class OptionalNarrowingTests
{
    // `other2` always reads `at` un-narrowed, so it contributes exactly one KOI0602 baseline.
    private static int Errors(string body) => new KoineCompiler().Diagnose($$"""
        context Shop {
          value Id { v: String }
          event Placed { at: Instant }
          integration event PlacedOut { at: Instant }
          publishes PlacedOut
          aggregate A {
            entity Order identified by Id {
              at: Instant?
              other: Instant?
              command place { {{body}} }
              command other2 { publish PlacedOut(at: at) }
            }
          }
        }
        """).Where(d => d.Code == DiagnosticCodes.EmitPayloadMismatch).Count();

    [Fact]
    public void Publish_after_transition_is_accepted() => Errors("at -> now\n publish PlacedOut(at: at)").ShouldBe(1);

    [Fact]
    public void Emit_after_transition_is_accepted() => Errors("at -> now\n emit Placed(at: at)").ShouldBe(1);

    [Fact]
    public void Read_before_transition_is_rejected() => Errors("publish PlacedOut(at: at)\n at -> now").ShouldBe(2);

    [Fact]
    public void Optional_source_does_not_narrow() => Errors("at -> other\n publish PlacedOut(at: at)").ShouldBeGreaterThan(1);
}
