using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>Kotlin parity batch 1 (epic #2099): small emitter gaps closed against the C# reference.</summary>
public class KotlinParityBatch1Tests
{
    internal static IReadOnlyList<EmittedFile> Emit(string source, KotlinEmitter? emitter = null)
    {
        var result = new KoineCompiler().Compile(source, emitter ?? new KotlinEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    internal static string Src(IReadOnlyList<EmittedFile> files, string suffix) =>
        files.Single(f => f.RelativePath.EndsWith(suffix, StringComparison.Ordinal)).Contents;

    [Fact]
    public void Enum_exposes_fromValue_by_declaration_index()
    {
        var e = Src(Emit("context C { enum Status { Open Closed } }"), "Status.kt");
        e.ShouldContain("fun fromValue(value: Int): Status");
        e.ShouldContain("entries.getOrNull(value)");
        e.ShouldContain("fun tryFromValue(value: Int): Status?");
    }

    [Fact]
    public void Runtime_range_rejects_start_after_end()
    {
        var rt = Src(Emit("context C { value V { r: Range<Int> } }"), "koine/runtime/Runtime.kt");
        rt.ShouldContain("if (start > end) throw DomainException(\"range start must not exceed end\")");
    }

    /// <summary>One context exercising an aggregate root, factory, domain + integration events and a deprecated field.</summary>
    internal const string Fixture = """
        context Sales {
          integration event OrderPlaced { orderId: OrderId }

          publishes OrderPlaced

          aggregate Ordering root Order {
            event OrderOpened { orderId: OrderId }

            entity Order identified by OrderId {
              note: String
              @deprecated("use note") legacyNote: String = ""

              command place {
                publish OrderPlaced(orderId: id)
              }

              create open(note: String) {
                emit OrderOpened(orderId: id)
              }
            }
          }
        }
        """;

    [Fact]
    public void Aggregate_root_implements_the_AggregateRoot_marker()
    {
        var files = Emit(Fixture);
        Src(files, "koine/runtime/AggregateRoot.kt").ShouldContain("interface AggregateRoot<ID>");
        var order = Src(files, "Order.kt");
        order.ShouldContain(") : koine.runtime.AggregateRoot<OrderId> {");
        order.ShouldContain("override val id: OrderId = id");
    }

    [Fact]
    public void Aggregate_free_model_emits_no_AggregateRoot_marker()
    {
        Emit("context C { enum S { A B } }").ShouldNotContain(f => f.RelativePath.EndsWith("AggregateRoot.kt", StringComparison.Ordinal));
    }

    [Fact]
    public void Integration_event_implements_the_IntegrationEvent_marker_not_DomainEvent()
    {
        var files = Emit(Fixture);
        Src(files, "koine/runtime/IntegrationEvent.kt").ShouldContain("interface IntegrationEvent");
        Src(files, "OrderPlaced.kt").ShouldContain(") : koine.runtime.IntegrationEvent");
        Src(files, "OrderOpened.kt").ShouldContain(") : DomainEvent");
        var order = Src(files, "Order.kt");
        order.ShouldContain("MutableList<koine.runtime.IntegrationEvent>");
        order.ShouldContain("fun integrationEvents(): List<koine.runtime.IntegrationEvent>");
    }

    [Fact]
    public void Entity_clears_recorded_domain_and_integration_events()
    {
        var order = Src(Emit(Fixture), "Order.kt");
        order.ShouldContain("fun clearDomainEvents() = this._domainEvents.clear()");
        order.ShouldContain("fun clearIntegrationEvents() = this._integrationEvents.clear()");
    }

    [Fact]
    public void Entity_with_a_factory_has_a_private_constructor()
    {
        Src(Emit(Fixture), "Order.kt").ShouldContain("class Order private constructor(");
        Src(Emit("context C { entity E identified by EId { n: String } }"), "E.kt").ShouldContain("class E(");
    }

    [Fact]
    public void Deprecated_member_and_type_emit_the_Deprecated_annotation()
    {
        Src(Emit(Fixture), "Order.kt").ShouldContain("@Deprecated(\"use note\")\n    val legacyNote");
        var vo = Src(Emit("context C { @deprecated(\"use Money\") value OldMoney { amount: Decimal } }"), "OldMoney.kt");
        vo.ShouldContain("@Deprecated(\"use Money\")\ndata class OldMoney(");
    }

    [Fact]
    public void Context_with_an_aggregate_emits_a_UnitOfWork_contract()
    {
        var uow = Src(Emit(Fixture), "UnitOfWork.kt");
        uow.ShouldContain("interface UnitOfWork {");
        uow.ShouldContain("val orders: OrderRepository");
        uow.ShouldContain("fun enqueue(integrationEvent: koine.runtime.IntegrationEvent)");
        uow.ShouldContain("fun saveChanges(): Int");
        Emit("context C { enum S { A B } }").ShouldNotContain(f => f.RelativePath.EndsWith("UnitOfWork.kt", StringComparison.Ordinal));
    }

    internal const string TwoContexts = """
        contextmap {
          Catalog -> Sales : conformist
        }

        context Catalog {
          enum Currency { EUR, USD }
        }

        context Sales {
          import Catalog.{ Currency }

          value Price {
            amount:   Decimal
            currency: Currency
          }
        }
        """;

    private static IReadOnlyList<EmittedFile> EmitWith(Dictionary<string, string> map) =>
        Emit(TwoContexts, (KotlinEmitter)new KotlinEmitterProvider().Create(new EmitterOptions(map)));

    [Fact]
    public Task Kotlin_namespace_remap_rewrites_packages_and_cross_context_references()
    {
        var files = EmitWith(new() { ["Catalog"] = "com.acme.catalogue", ["Sales"] = "com.acme.sales" });
        Src(files, "com/acme/sales/Price.kt").ShouldContain("val currency: com.acme.catalogue.Currency");
        return Snapshot.Match(TestSupport.Render(files.Where(f => !f.RelativePath.StartsWith("koine/", StringComparison.Ordinal))), "Snapshots");
    }

    [Fact]
    public void Kotlin_base_package_key_moves_every_unmapped_context()
    {
        var files = EmitWith(new() { [KotlinEmitterProvider.BasePackageKey] = "com.acme" });
        Src(files, "com/acme/sales/Price.kt").ShouldContain("package com.acme.sales");
        Src(files, "com/acme/sales/Price.kt").ShouldContain("val currency: com.acme.catalog.Currency");
    }
}
