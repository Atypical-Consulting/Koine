using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// Context-map ACL translators for the Kotlin backend (issue #1104, Phase 2 Task 5) — the Kotlin analogue
/// of <see cref="JavaAclTests"/>. The <c>kotlinc</c> proof lives in <see cref="Conformance.KotlinConformanceTests"/>.
/// </summary>
public class KotlinAclTests
{
    /// <summary>
    /// An ACL relation whose two mappings share a downstream type (legal), plus a non-ACL relation that
    /// must contribute no translator.
    /// </summary>
    internal const string Fixture = """
        context Legacy {
          value Account { reference: String }
          value Charge  { amount: Decimal }
        }
        context Billing {
          value Customer { name: String }
        }
        context Shipping {
          value Parcel { weight: Decimal }
        }
        contextmap {
          Legacy -> Billing : anti-corruption-layer
            acl { Legacy.Account -> Billing.Customer
                  Legacy.Charge  -> Billing.Customer }
          Billing -> Shipping : customer-supplier
        }
        """;

    [Fact]
    public Task Kotlin_acl_relation_emits_a_downstream_translator()
    {
        var result = new KoineCompiler().Compile(Fixture, new KotlinEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var translator = result.Files.Single(f => f.RelativePath.EndsWith("/billing/LegacyToBillingTranslator.kt", StringComparison.Ordinal));
        translator.Contents.ShouldContain("interface LegacyToBillingTranslator {");
        translator.Contents.ShouldContain("fun translateAccountToCustomer(source: koine.generated.legacy.Account): Customer");
        translator.Contents.ShouldContain("fun translateChargeToCustomer(source: koine.generated.legacy.Charge): Customer");
        result.Files.ShouldNotContain(f => f.RelativePath.EndsWith("Translator.kt", StringComparison.Ordinal) && f != translator);
        return Verify(translator.Contents).UseDirectory("Snapshots");
    }
}
