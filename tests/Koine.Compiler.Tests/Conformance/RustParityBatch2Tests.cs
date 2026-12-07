using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>
/// Rust emitter parity batch 2 (epic #2099): policies (#2161), the IntegrationEvent marker (#2162),
/// subscribers (#2163), the module remap (#2166) and ACL translators (#2168). Each fact pins the
/// emitted Rust text and runs it for real through <c>cargo</c> where the toolchain is present.
/// </summary>
public class RustParityBatch2Tests
{
    private const string NoToolchainNotice =
        "No usable Rust toolchain (cargo, networked) available; compile not run.";

    private static IReadOnlyList<Koine.Compiler.Emit.EmittedFile> Emit(string src, RustEmitter? emitter = null)
    {
        var result = new KoineCompiler().Compile(src, emitter ?? new RustEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static string Module(IEnumerable<Koine.Compiler.Emit.EmittedFile> files, string name) =>
        files.Single(f => f.RelativePath == $"src/{name}.rs").Contents;

    private static void RunOrSkip(IEnumerable<Koine.Compiler.Emit.EmittedFile> files, string integrationTest)
    {
        var r = TestSupport.RunRust(files, integrationTest);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    private static void CheckOrSkip(IEnumerable<Koine.Compiler.Emit.EmittedFile> files)
    {
        var r = TestSupport.CompileRust(files);
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchainNotice);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    // ---- #2161 policies, #2162 marker, #2163 subscribers ----

    private const string EventsModel = """
        context Sales {
          integration event OrderPlaced {
            orderRef: String
          }

          publishes OrderPlaced

          event ChargeCaptured {
            charge:         Int
            capturedAmount: Decimal
          }

          aggregate Books root LedgerEntry {
            entity LedgerEntry identified by LedgerEntryId {
              charge:  Int
              balance: Decimal

              command record(amount: Decimal) {
                balance -> amount
              }
            }
          }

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

    [Fact]
    public Task Policy_marker_and_subscriber_seams_are_emitted()
    {
        var files = Emit(EventsModel);
        var sales = Module(files, "sales");
        sales.ShouldContain("pub trait PostToLedgerPolicy {");
        sales.ShouldContain("fn react(&self, event: &ChargeCaptured) -> Result<(), DomainError>;");
        sales.ShouldContain("`Books::record(amount: event.captured_amount)`");
        sales.ShouldContain("impl crate::koine_runtime::IntegrationEvent for OrderPlaced {}");
        Module(files, "shipping").ShouldContain("pub trait HandleOrderPlaced {");
        Module(files, "shipping").ShouldContain("fn handle(&mut self, event: &crate::sales::OrderPlaced) -> Result<(), DomainError>;");
        files.Single(f => f.RelativePath == "src/koine_runtime.rs").Contents.ShouldContain("pub trait IntegrationEvent {}");
        return Snapshot.Match(TestSupport.Render(files), "Snapshots");
    }

    [Fact]
    public void Marker_is_absent_when_the_model_has_no_integration_event()
    {
        var files = Emit("context C { value V { a: Int } }");
        files.Single(f => f.RelativePath == "src/koine_runtime.rs").Contents.ShouldNotContain("IntegrationEvent");
    }

    [Fact]
    public void Same_named_events_from_two_publishers_get_publisher_qualified_handlers()
    {
        var files = Emit("""
            context Sales {
              integration event Changed { ref: String }
              publishes Changed
            }
            context Billing {
              integration event Changed { ref: String }
              publishes Changed
            }
            context Audit {
              subscribes Sales.Changed
              subscribes Billing.Changed
            }
            """);
        var audit = Module(files, "audit");
        audit.ShouldContain("pub trait HandleSalesChanged {");
        audit.ShouldContain("pub trait HandleBillingChanged {");
        audit.ShouldContain("event: &crate::billing::Changed");
        CheckOrSkip(files);
    }

    [Fact]
    public void Policy_marker_and_subscriber_behave()
    {
        RunOrSkip(Emit(EventsModel),
            """
            use koine_domain::koine_runtime::IntegrationEvent;
            use koine_domain::sales::*;
            use koine_domain::shipping::HandleOrderPlaced;

            fn is_integration<E: IntegrationEvent>(_e: &E) -> bool { true }

            struct Ledger { posted: Vec<String> }
            impl PostToLedgerPolicy for Ledger {
                fn react(&self, _event: &ChargeCaptured) -> Result<(), DomainError> { Ok(()) }
            }

            struct Shipper { seen: Vec<String> }
            impl HandleOrderPlaced for Shipper {
                fn handle(&mut self, event: &OrderPlaced) -> Result<(), koine_domain::shipping::DomainError> {
                    self.seen.push(event.order_ref.clone());
                    Ok(())
                }
            }

            #[test]
            fn seams_work() {
                let placed = OrderPlaced::new("o-1".to_string());
                assert!(is_integration(&placed));
                let mut s = Shipper { seen: vec![] };
                s.handle(&placed).unwrap();
                assert_eq!(s.seen, vec!["o-1".to_string()]);
                let l = Ledger { posted: vec![] };
                l.react(&ChargeCaptured::new(1, "2".parse().unwrap())).unwrap();
                assert!(l.posted.is_empty());
            }
            """);
    }

    // ---- #2168 ACL translators ----

    private const string AclModel = """
        context Legacy {
          value Account { reference: String }
          value Charge  { amount: Decimal }
        }
        context Billing {
          value Customer { name: String }
          value Invoice  { total: Decimal }
        }
        contextmap {
          Legacy -> Billing : anti-corruption-layer
            acl { Legacy.Account -> Billing.Customer
                  Legacy.Charge  -> Billing.Invoice }
        }
        """;

    [Fact]
    public Task Acl_relation_emits_a_translator_trait_in_the_downstream_module()
    {
        var files = Emit(AclModel);
        var billing = Module(files, "billing");
        billing.ShouldContain("pub trait LegacyToBillingTranslator {");
        billing.ShouldContain("fn translate_account_to_customer(&self, source: &crate::legacy::Account) -> Customer;");
        billing.ShouldContain("fn translate_charge_to_invoice(&self, source: &crate::legacy::Charge) -> Invoice;");
        Module(files, "legacy").ShouldNotContain("Translator");
        return Snapshot.Match(TestSupport.Render(files), "Snapshots");
    }

    [Fact]
    public void Acl_translator_is_implementable_at_runtime()
    {
        RunOrSkip(Emit(AclModel),
            """
            use koine_domain::billing::*;
            use koine_domain::legacy::Account;

            struct T;
            impl LegacyToBillingTranslator for T {
                fn translate_account_to_customer(&self, source: &Account) -> Customer {
                    Customer::new(source.reference().to_string()).unwrap()
                }
                fn translate_charge_to_invoice(&self, source: &koine_domain::legacy::Charge) -> Invoice {
                    Invoice::new(source.amount()).unwrap()
                }
            }

            #[test]
            fn translates() {
                let c = T.translate_account_to_customer(&Account::new("acc-1".to_string()).unwrap());
                assert_eq!(c.name(), "acc-1");
            }
            """);
    }

    // ---- #2166 module remap ----

    private const string RemapModel = """
        context Catalog {
          value Sku { code: String }
        }
        context Sales {
          value Line { sku: Catalog.Sku }
        }
        """;

    [Fact]
    public Task Module_map_remaps_a_context_module_and_cross_context_paths()
    {
        var emitter = new RustEmitter(new RustEmitterOptions(new Dictionary<string, string> { ["catalog"] = "shop_catalog" }));
        var files = Emit(RemapModel, emitter);
        files.Select(f => f.RelativePath).ShouldContain("src/shop_catalog.rs");
        files.Select(f => f.RelativePath).ShouldNotContain("src/catalog.rs");
        Module(files, "sales").ShouldContain("crate::shop_catalog::Sku");
        files.Single(f => f.RelativePath == "src/lib.rs").Contents.ShouldContain("pub mod shop_catalog;");
        CheckOrSkip(files);
        return Snapshot.Match(TestSupport.Render(files), "Snapshots");
    }
}
