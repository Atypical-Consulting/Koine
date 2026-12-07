using System.Collections;
using System.Reflection;
using System.Text.RegularExpressions;
using Koine.Cli;
using Koine.Cli.Commands;
using Koine.Compiler.Ast;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// R18: the opt-in C# Infrastructure layer (issue #128). The layer is selected via
/// <c>--layers domain,infrastructure</c> (CLI) / <c>targets.csharp.layers</c> (config) and threads
/// <c>KoineConfig</c>/<c>TargetOptions</c> → neutral <c>EmitterOptions</c> →
/// <c>CSharpEmitterOptions</c> → <c>CSharpEmitter</c>. Default = Domain-only, so output is
/// byte-identical to today when the layer is off.
/// </summary>
public class R18CSharpInfrastructureTests
{
    // A representative model: two contexts, a versioned aggregate, a value object, a smart enum,
    // an integration event published across an open-host relation, and a subscriber.
    internal const string Fixture = """
        context Sales {
          enum OrderStatus { Pending, Paid, Shipped }
          value Money { amount: Decimal  currency: String }
          aggregate Order root Order versioned {
            repository {
              find byStatus(status: OrderStatus): List<Order>
              find mostRecent(status: OrderStatus): Order
            }
            entity Order identified by OrderId {
              total: Money
              status: OrderStatus
            }
          }
          publishes OrderPlaced
          integration event OrderPlaced { orderId: OrderId  total: Decimal }
        }
        context Shipping {
          subscribes Sales.OrderPlaced
          value Address { city: String }
          aggregate Shipment root Shipment {
            entity Shipment identified by ShipmentId { address: Address }
          }
        }
        contextmap {
          Sales -> Shipping : open-host
        }
        """;

    private static IReadOnlyList<EmittedFile> Emit(CSharpEmitterOptions options)
    {
        var result = new KoineCompiler().Compile(Fixture, new CSharpEmitter(options));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    // ----------------------------------------------------------------------
    // Default = Domain-only ⇒ byte-identical to the unconfigured emitter
    // ----------------------------------------------------------------------

    [Fact]
    public void Default_options_are_domain_only()
    {
        CSharpEmitterOptions.Empty.EmitsInfrastructure.ShouldBeFalse();
        new CSharpEmitter().GetType().ShouldBe(typeof(CSharpEmitter)); // sanity
    }

    [Fact]
    public void Domain_only_layer_is_byte_identical_to_default_emitter()
    {
        var defaultRender = TestSupport.Render(
            new KoineCompiler().Compile(Fixture, new CSharpEmitter()).Files);

        var domainOnly = TestSupport.Render(Emit(new CSharpEmitterOptions(
            new Dictionary<string, string>(StringComparer.Ordinal),
            Layers: new HashSet<CSharpLayer> { CSharpLayer.Domain })));

        domainOnly.ShouldBe(defaultRender);
    }

    [Fact]
    public void Empty_options_layer_is_byte_identical_to_default_emitter()
    {
        var defaultRender = TestSupport.Render(
            new KoineCompiler().Compile(Fixture, new CSharpEmitter()).Files);

        TestSupport.Render(Emit(CSharpEmitterOptions.Empty)).ShouldBe(defaultRender);
    }

    // ----------------------------------------------------------------------
    // Config / options / CLI plumbing
    // ----------------------------------------------------------------------

    [Fact]
    public void Config_parses_layers_key()
    {
        var cfg = KoineConfig.Parse(
            "target = csharp\n" +
            "targets.csharp.layers = domain,infrastructure\n");

        cfg.OptionsFor("csharp").Layers.ShouldBe(new[] { "domain", "infrastructure" });
    }

    [Fact]
    public void Layers_flag_overrides_config_and_implies_domain()
    {
        // No --layers: config drives it; infrastructure implies domain.
        var settings = new BuildSettings { Path = "x.koi", Layers = "infrastructure" };
        settings.TryResolve(out var plan, out var error).ShouldBeTrue(error);
        plan.Options.Layers.ShouldBe(new[] { "domain", "infrastructure" });
    }

    [Fact]
    public void Unknown_layer_is_a_hard_error()
    {
        var settings = new BuildSettings { Path = "x.koi", Layers = "domain,bogus" };
        settings.TryResolve(out _, out var error).ShouldBeFalse();
        error.ShouldNotBeNull();
        error.ShouldContain("bogus");
    }

    [Fact]
    public void Infrastructure_layer_option_threads_through_to_emitter_options()
    {
        var neutral = new EmitterOptions(
            new Dictionary<string, string>(StringComparer.Ordinal),
            Layers: "domain,infrastructure");
        neutral.Layers.ShouldBe("domain,infrastructure");
    }

    // ----------------------------------------------------------------------
    // EF Core + DI are reachable by the Roslyn meta-test (so generated infra compiles)
    // ----------------------------------------------------------------------

    [Fact]
    public void Ef_core_and_di_are_referenceable_by_the_roslyn_meta_test()
    {
        // The generated Infrastructure layer references Microsoft.EntityFrameworkCore and
        // Microsoft.Extensions.DependencyInjection — neither ships in the running framework's
        // reference set, so this proves the test project's package references land in TPA and the
        // Roslyn compile harness can therefore type-check the generated EF Core code.
        var snippet = """
            // <auto-generated/>
            #nullable enable
            using Microsoft.EntityFrameworkCore;
            using Microsoft.Extensions.DependencyInjection;

            namespace Probe;

            public sealed class ProbeDbContext : DbContext
            {
                public ProbeDbContext(DbContextOptions<ProbeDbContext> options) : base(options) { }
            }

            public static class ProbeRegistration
            {
                public static IServiceCollection AddProbe(this IServiceCollection services)
                    => services;
            }
            """;

        var (asm, errors) = TestSupport.Compile(new[] { new EmittedFile("Probe.cs", snippet) });
        asm.ShouldNotBeNull(string.Join("\n", errors));
    }

    // ----------------------------------------------------------------------
    // DbContext + entity configurations (Task 3)
    // ----------------------------------------------------------------------

    private static readonly CSharpEmitterOptions Infrastructure = new(
        new Dictionary<string, string>(StringComparer.Ordinal),
        Layers: new HashSet<CSharpLayer> { CSharpLayer.Domain, CSharpLayer.Infrastructure });

    private static EmittedFile File(IReadOnlyList<EmittedFile> files, string suffix) =>
        files.Single(f => f.RelativePath.EndsWith(suffix, StringComparison.Ordinal));

    [Fact]
    public void Infrastructure_emits_a_dbcontext_with_a_dbset_per_aggregate()
    {
        var files = Emit(Infrastructure);
        var db = File(files, "Sales/Infrastructure/SalesDbContext.cs");

        db.Contents.ShouldContain("public class SalesDbContext : DbContext");
        db.Contents.ShouldContain("public DbSet<Order> Orders => Set<Order>();");
        db.Contents.ShouldContain("modelBuilder.ApplyConfiguration(new OrderConfiguration());");
        db.Contents.ShouldContain("using Microsoft.EntityFrameworkCore;");
    }

    [Fact]
    public void Entity_configuration_maps_key_owned_type_rowversion_and_enum()
    {
        var files = Emit(Infrastructure);
        var cfg = File(files, "Sales/Infrastructure/OrderConfiguration.cs");

        cfg.Contents.ShouldContain("public sealed class OrderConfiguration : IEntityTypeConfiguration<Order>");
        cfg.Contents.ShouldContain("builder.HasKey(x => x.Id);");
        cfg.Contents.ShouldContain(".HasConversion(id => id.Value, value => new OrderId(value));");
        cfg.Contents.ShouldContain("builder.Property(x => x.Version).IsConcurrencyToken();");
        // Value object → owned type.
        cfg.Contents.ShouldContain("builder.OwnsOne(x => x.Total,");
        // Smart enum → shared value converter.
        cfg.Contents.ShouldContain("builder.Property(x => x.Status).HasConversion(SalesValueConverters.OrderStatusConverter);");
    }

    [Fact]
    public void Infrastructure_emits_a_shared_value_converter_per_smart_enum()
    {
        var files = Emit(Infrastructure);
        var conv = File(files, "Sales/Infrastructure/SalesValueConverters.cs");

        conv.Contents.ShouldContain("public static class SalesValueConverters");
        conv.Contents.ShouldContain("public static readonly ValueConverter<OrderStatus, string> OrderStatusConverter =");
        conv.Contents.ShouldContain("new(v => v.Name, v => OrderStatus.FromName(v));");
    }

    // ----------------------------------------------------------------------
    // Concrete repositories + UnitOfWork (Task 4)
    // ----------------------------------------------------------------------

    [Fact]
    public void Repository_implements_crud_and_finders_over_the_dbcontext()
    {
        var files = Emit(Infrastructure);
        var repo = File(files, "Sales/Infrastructure/OrderRepository.cs");

        repo.Contents.ShouldContain("public sealed class OrderRepository : IOrderRepository");
        repo.Contents.ShouldContain("private readonly SalesDbContext _context;");
        repo.Contents.ShouldContain("public async Task<Order?> GetByIdAsync(OrderId id, CancellationToken ct = default)");
        repo.Contents.ShouldContain("=> await _context.Orders.FindAsync(new object?[] { id }, ct);");
        repo.Contents.ShouldContain("public async Task AddAsync(Order aggregate, CancellationToken ct = default)");
        repo.Contents.ShouldContain("_context.Orders.Update(aggregate);");
        repo.Contents.ShouldContain("_context.Orders.Remove(aggregate);");
        // List finder → convention Where + ToListAsync; single finder → FirstOrDefaultAsync.
        repo.Contents.ShouldContain("public async Task<IReadOnlyList<Order>> ByStatusAsync(OrderStatus status, CancellationToken ct = default)");
        repo.Contents.ShouldContain("=> await _context.Orders.Where(x => x.Status == status).ToListAsync(ct);");
        repo.Contents.ShouldContain("=> _context.Orders.FirstOrDefaultAsync(x => x.Status == status, ct);");
    }

    [Fact]
    public void Unit_of_work_exposes_a_repository_per_aggregate_and_saves()
    {
        var files = Emit(Infrastructure);
        var uow = File(files, "Sales/Infrastructure/UnitOfWork.cs");

        uow.Contents.ShouldContain("public sealed class UnitOfWork : IUnitOfWork");
        uow.Contents.ShouldContain("public IOrderRepository Orders { get; }");
        uow.Contents.ShouldContain("public async Task<int> SaveChangesAsync(CancellationToken ct = default)");
        // Versioned context maps EF's concurrency failure to the runtime exception.
        uow.Contents.ShouldContain("catch (DbUpdateConcurrencyException ex)");
        uow.Contents.ShouldContain("throw new ConcurrencyConflictException(entry.Metadata.DisplayName(), expected, actual);");
    }

    [Fact]
    public void Unversioned_context_has_a_plain_save_with_no_concurrency_handling()
    {
        const string unversioned = """
            context Catalog {
              value Sku { code: String }
              aggregate Product root Product {
                entity Product identified by ProductId { sku: Sku }
              }
            }
            """;
        var result = new KoineCompiler().Compile(unversioned, new CSharpEmitter(Infrastructure));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        var uow = File(result.Files, "Catalog/Infrastructure/UnitOfWork.cs");

        uow.Contents.ShouldContain("=> _context.SaveChangesAsync(ct);");
        uow.Contents.ShouldNotContain("DbUpdateConcurrencyException");
    }

    // ----------------------------------------------------------------------
    // Transactional outbox + dispatcher (Task 5)
    // ----------------------------------------------------------------------

    [Fact]
    public void Publishing_context_emits_outbox_and_dispatcher()
    {
        var files = Emit(Infrastructure);

        files.ShouldContain(f => f.RelativePath == "Sales/Infrastructure/OutboxMessage.cs");
        files.ShouldContain(f => f.RelativePath == "Sales/Infrastructure/IntegrationEventDispatcher.cs");
        files.ShouldContain(f => f.RelativePath == "Sales/Abstractions/IIntegrationEventHandler.cs");

        // The DbContext gains the outbox table; the UnitOfWork gains the enqueue seam + flush.
        File(files, "Sales/Infrastructure/SalesDbContext.cs").Contents
            .ShouldContain("public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();");
        var uow = File(files, "Sales/Infrastructure/UnitOfWork.cs").Contents;
        uow.ShouldContain("public void Enqueue(IIntegrationEvent integrationEvent)");
        uow.ShouldContain("_context.Set<OutboxMessage>().Add(OutboxMessage.From(integrationEvent));");

        // The seam is on the CONTRACT too (R19), so an application handler holding IUnitOfWork can
        // reach it; both members are gated on the same `publishes` condition and cannot drift apart.
        File(files, "Sales/Abstractions/IUnitOfWork.cs").Contents
            .ShouldContain("void Enqueue(IIntegrationEvent integrationEvent);");

        // The dispatcher drains unprocessed rows and hands each to the delivery seam.
        var dispatcher = File(files, "Sales/Infrastructure/IntegrationEventDispatcher.cs").Contents;
        dispatcher.ShouldContain("public sealed class IntegrationEventDispatcher");
        dispatcher.ShouldContain(".Where(m => m.ProcessedOn == null)");
        dispatcher.ShouldContain("await _handler.HandleAsync(integrationEvent, ct);");
    }

    [Fact]
    public void Subscribe_only_context_has_no_outbox_or_dispatcher()
    {
        var files = Emit(Infrastructure);

        // Shipping has an aggregate (so it gets a DbContext + UoW) but only subscribes — no outbox.
        files.ShouldContain(f => f.RelativePath == "Shipping/Infrastructure/ShippingDbContext.cs");
        files.ShouldNotContain(f => f.RelativePath == "Shipping/Infrastructure/OutboxMessage.cs");
        files.ShouldNotContain(f => f.RelativePath == "Shipping/Infrastructure/IntegrationEventDispatcher.cs");

        File(files, "Shipping/Infrastructure/ShippingDbContext.cs").Contents
            .ShouldNotContain("OutboxMessage");
        File(files, "Shipping/Infrastructure/UnitOfWork.cs").Contents
            .ShouldNotContain("Enqueue");
        File(files, "Shipping/Abstractions/IUnitOfWork.cs").Contents
            .ShouldNotContain("Enqueue");
    }

    // ----------------------------------------------------------------------
    // DI registration extension (Task 6)
    // ----------------------------------------------------------------------

    [Fact]
    public void Di_extension_registers_dbcontext_repositories_uow_and_dispatcher()
    {
        var files = Emit(Infrastructure);
        var di = File(files, "Sales/Infrastructure/SalesServiceCollectionExtensions.cs").Contents;

        di.ShouldContain("public static class SalesServiceCollectionExtensions");
        di.ShouldContain("public static IServiceCollection AddSalesInfrastructure(this IServiceCollection services, Action<DbContextOptionsBuilder> configureDbContext)");
        di.ShouldContain("services.AddDbContext<SalesDbContext>(configureDbContext);");
        di.ShouldContain("services.AddScoped<IOrderRepository, OrderRepository>();");
        di.ShouldContain("services.AddScoped<IUnitOfWork, UnitOfWork>();");
        di.ShouldContain("services.AddScoped<IntegrationEventDispatcher>();");
        di.ShouldContain("return services;");
    }

    [Fact]
    public void Di_extension_for_a_non_publishing_context_omits_the_dispatcher()
    {
        var files = Emit(Infrastructure);
        var di = File(files, "Shipping/Infrastructure/ShippingServiceCollectionExtensions.cs").Contents;

        di.ShouldContain("services.AddDbContext<ShippingDbContext>(configureDbContext);");
        di.ShouldContain("services.AddScoped<IShipmentRepository, ShipmentRepository>();");
        di.ShouldNotContain("IntegrationEventDispatcher");
    }

    [Fact]
    public void The_generated_infrastructure_layer_compiles()
    {
        var files = Emit(Infrastructure);
        var (asm, errors) = TestSupport.Compile(files);
        asm.ShouldNotBeNull(string.Join("\n", errors));
    }

    // ----------------------------------------------------------------------
    // Edge cases (Task 7)
    // ----------------------------------------------------------------------

    private static IReadOnlyList<EmittedFile> EmitInfra(string fixture)
    {
        var result = new KoineCompiler().Compile(fixture, new CSharpEmitter(Infrastructure));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    [Fact]
    public void Aggregate_with_no_value_object_fields_emits_a_minimal_configuration()
    {
        // Only a primitive field — no OwnsOne, just the key (+ Version), and it must still compile.
        var files = EmitInfra("""
            context Catalog {
              aggregate Product root Product versioned {
                entity Product identified by ProductId { name: String }
              }
            }
            """);

        var cfg = File(files, "Catalog/Infrastructure/ProductConfiguration.cs").Contents;
        cfg.ShouldContain("builder.HasKey(x => x.Id);");
        cfg.ShouldContain("builder.Property(x => x.Version).IsConcurrencyToken();");
        cfg.ShouldNotContain("OwnsOne");
        TestSupport.Compile(files).Assembly.ShouldNotBeNull();
    }

    [Fact]
    public void Context_with_no_aggregates_emits_no_infrastructure()
    {
        // A context of only value objects / enums has no aggregate root → no DbContext, no error.
        var files = EmitInfra("""
            context Reference {
              enum Color { Red, Green }
              value Label { text: String }
            }
            """);

        files.ShouldNotContain(f => f.RelativePath.Contains("/Infrastructure/", StringComparison.Ordinal));
    }

    [Fact]
    public void Nested_same_named_value_objects_do_not_shadow_owned_builder_parameters()
    {
        // A value object nested under a same-named member must not produce two owned-builder lambdas
        // with the same parameter name (CS0136). The depth-suffixed name keeps them distinct.
        // The member `location` repeats at two nesting levels (Address.location → Geo.location),
        // so the owned-builder lambda parameters would collide without the depth suffix.
        var files = EmitInfra("""
            context T {
              value Geo { lat: Decimal }
              value Address { location: Geo }
              aggregate A root A { entity A identified by AId { location: Address } }
            }
            """);

        var cfg = File(files, "T/Infrastructure/AConfiguration.cs").Contents;
        cfg.ShouldContain("builder.OwnsOne(x => x.Location, location =>");
        cfg.ShouldContain("location.OwnsOne(x => x.Location, location2 =>"); // distinct inner parameter
        var (asm, errors) = TestSupport.Compile(files);
        asm.ShouldNotBeNull(string.Join("\n", errors));
    }

    [Fact]
    public void Sequence_identity_key_is_marked_value_generated()
    {
        // A store-assigned sequence key must be ValueGeneratedOnAdd so EF lets the DB produce it.
        var files = EmitInfra("""
            context Billing {
              aggregate Invoice root Invoice {
                entity Invoice identified by InvoiceId as sequence { amount: Decimal }
              }
            }
            """);

        var cfg = File(files, "Billing/Infrastructure/InvoiceConfiguration.cs").Contents;
        cfg.ShouldContain(".HasConversion(id => id.Value, value => new InvoiceId(value))");
        cfg.ShouldContain(".ValueGeneratedOnAdd();");
        TestSupport.Compile(files).Assembly.ShouldNotBeNull();
    }

    [Fact]
    public void List_of_enum_does_not_produce_a_dead_value_converter()
    {
        // A smart enum used ONLY as a List<Enum> element is emitted as a primitive collection (no
        // HasConversion), so no converter should be generated for it.
        var files = EmitInfra("""
            context Docs {
              enum Tag { Draft, Final }
              aggregate Doc root Doc { entity Doc identified by DocId { tags: List<Tag> } }
            }
            """);

        // No converter holder at all (the only enum is list-only and therefore unmapped).
        files.ShouldNotContain(f => f.RelativePath == "Docs/Infrastructure/DocsValueConverters.cs");
        File(files, "Docs/Infrastructure/DocConfiguration.cs").Contents
            .ShouldNotContain("Converter");
    }

    // ----------------------------------------------------------------------
    // EF Core round-trip: owned value-object collections must MATERIALIZE (issue #171)
    // ----------------------------------------------------------------------

    // The exact shape issue #171 is about: an aggregate that owns a value-object collection. Today the
    // domain emitter exposes it as a read-only IReadOnlyList<T> over a ReadOnlyCollection, which EF Core
    // cannot populate when materializing an OwnsMany — so this round-trips only once the collection is
    // backed by a mutable list with field access configured.
    private const string VoCollectionFixture = """
        context Sales {
          value OrderLine { sku: String  quantity: Int }
          aggregate Order root Order {
            entity Order identified by OrderId { lines: List<OrderLine> }
          }
        }
        """;

    [Fact]
    public void Round_trip_harness_persists_and_reloads_a_simple_aggregate()
    {
        // Proves the SQLite round-trip plumbing itself works against generated EF code with no owned
        // *collection* — so a RED on the value-object-collection model below is the bug, not the harness.
        // A smart-enum member is explicitly mapped (HasConversion), so EF binds it in the aggregate's
        // constructor and the aggregate materializes without any of issue #171's machinery.
        var files = EmitInfra("""
            context Catalog {
              enum Color { Red, Green }
              aggregate Product root Product {
                entity Product identified by ProductId { color: Color }
              }
            }
            """);
        using var harness = TestSupport.EfRoundTripHarness.Create(files, "CatalogDbContext");

        var productType = harness.Type("Product");
        var productIdType = harness.Type("ProductId");
        var colorType = harness.Type("Color");

        var productId = productIdType.GetMethod("New", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        var product = Activator.CreateInstance(productType, productId, TestSupport.EnumValue(colorType, "Red"))!;

        using (var write = harness.NewContext())
        {
            write.Add(product);
            write.SaveChanges();
        }

        using var read = harness.NewContext();
        var loaded = TestSupport.EfRoundTripHarness.Query(read, productType).ShouldHaveSingleItem();
        var loadedColor = productType.GetProperty("Color")!.GetValue(loaded);
        colorType.GetProperty("Name")!.GetValue(loadedColor).ShouldBe("Red");
    }

    [Fact]
    public void Owns_many_configures_field_access_so_ef_binds_the_backing_list()
    {
        var cfg = File(EmitInfra(VoCollectionFixture), "Sales/Infrastructure/OrderConfiguration.cs").Contents;

        cfg.ShouldContain("builder.OwnsMany(x => x.Lines,");
        // Field access so EF reads/writes the mutable _lines backing field, not the read-only property.
        cfg.ShouldContain("builder.Navigation(x => x.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);");
        // A single-column surrogate key so the owned rows persist on every provider (the default
        // composite synthesized key is not auto-generated on SQLite).
        cfg.ShouldContain("lines.Property<int>(\"Id\").ValueGeneratedOnAdd();");
        cfg.ShouldContain("lines.HasKey(\"Id\");");
    }

    [Fact]
    public void Owned_value_object_collection_round_trips_through_ef_core()
    {
        var files = EmitInfra(VoCollectionFixture);
        using var harness = TestSupport.EfRoundTripHarness.Create(files, "SalesDbContext");

        var orderType = harness.Type("Order");
        var orderIdType = harness.Type("OrderId");
        var lineType = harness.Type("OrderLine");

        // new Order(OrderId.New(), new List<OrderLine> { new OrderLine("SKU-1", 2) })
        var line = Activator.CreateInstance(lineType, "SKU-1", 2)!;
        var lines = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(lineType))!;
        lines.Add(line);
        var orderId = orderIdType.GetMethod("New", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        var order = Activator.CreateInstance(orderType, orderId, lines)!;

        using (var write = harness.NewContext())
        {
            write.Add(order);
            write.SaveChanges();
        }

        using var read = harness.NewContext();
        var loaded = TestSupport.EfRoundTripHarness.Query(read, orderType).ShouldHaveSingleItem();
        var loadedLines = ((IEnumerable)orderType.GetProperty("Lines")!.GetValue(loaded)!).Cast<object>().ToList();
        var loadedLine = loadedLines.ShouldHaveSingleItem();
        lineType.GetProperty("Sku")!.GetValue(loadedLine).ShouldBe("SKU-1");
        lineType.GetProperty("Quantity")!.GetValue(loadedLine).ShouldBe(2);
    }

    private static IReadOnlyList<object> AsList(object collection) =>
        ((IEnumerable)collection).Cast<object>().ToList();

    [Fact]
    public void Owned_value_object_collection_round_trips_when_empty()
    {
        var files = EmitInfra(VoCollectionFixture);
        using var harness = TestSupport.EfRoundTripHarness.Create(files, "SalesDbContext");

        var orderType = harness.Type("Order");
        var orderIdType = harness.Type("OrderId");
        var lineType = harness.Type("OrderLine");

        // An order with no lines (an empty list) must persist and reload as an empty — not throwing — collection.
        var emptyLines = Activator.CreateInstance(typeof(List<>).MakeGenericType(lineType))!;
        var orderId = orderIdType.GetMethod("New", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        var order = Activator.CreateInstance(orderType, orderId, emptyLines)!;

        using (var write = harness.NewContext())
        {
            write.Add(order);
            write.SaveChanges();
        }

        using var read = harness.NewContext();
        var loaded = TestSupport.EfRoundTripHarness.Query(read, orderType).ShouldHaveSingleItem();
        AsList(orderType.GetProperty("Lines")!.GetValue(loaded)!).ShouldBeEmpty();
    }

    [Fact]
    public void Optional_owned_value_object_collection_round_trips()
    {
        // An optional (nullable) value-object collection backs a nullable List<T> and still materializes
        // its rows when present.
        var files = EmitInfra("""
            context Sales {
              value OrderLine { sku: String  quantity: Int }
              aggregate Order root Order {
                entity Order identified by OrderId { lines: List<OrderLine>? }
              }
            }
            """);
        using var harness = TestSupport.EfRoundTripHarness.Create(files, "SalesDbContext");

        var orderType = harness.Type("Order");
        var orderIdType = harness.Type("OrderId");
        var lineType = harness.Type("OrderLine");

        var lines = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(lineType))!;
        lines.Add(Activator.CreateInstance(lineType, "SKU-9", 5)!);
        var orderId = orderIdType.GetMethod("New", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        var order = Activator.CreateInstance(orderType, orderId, lines)!;

        using (var write = harness.NewContext())
        {
            write.Add(order);
            write.SaveChanges();
        }

        using var read = harness.NewContext();
        var loaded = TestSupport.EfRoundTripHarness.Query(read, orderType).ShouldHaveSingleItem();
        var loadedLine = AsList(orderType.GetProperty("Lines")!.GetValue(loaded)!).ShouldHaveSingleItem();
        lineType.GetProperty("Sku")!.GetValue(loadedLine).ShouldBe("SKU-9");
    }

    [Fact]
    public void Nested_owned_value_object_collections_round_trip()
    {
        // A value-object collection nested inside another (depth-2 OwnsMany) must materialize end to end:
        // the inner value object is itself backed by a mutable list with field access.
        var files = EmitInfra("""
            context Sales {
              value Topping { name: String }
              value Line { sku: String  toppings: List<Topping> }
              aggregate Order root Order {
                entity Order identified by OrderId { lines: List<Line> }
              }
            }
            """);
        using var harness = TestSupport.EfRoundTripHarness.Create(files, "SalesDbContext");

        var orderType = harness.Type("Order");
        var orderIdType = harness.Type("OrderId");
        var lineType = harness.Type("Line");
        var toppingType = harness.Type("Topping");

        var toppings = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(toppingType))!;
        toppings.Add(Activator.CreateInstance(toppingType, "Cheese")!);
        var lines = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(lineType))!;
        lines.Add(Activator.CreateInstance(lineType, "PIZZA-1", toppings)!);
        var orderId = orderIdType.GetMethod("New", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        var order = Activator.CreateInstance(orderType, orderId, lines)!;

        using (var write = harness.NewContext())
        {
            write.Add(order);
            write.SaveChanges();
        }

        using var read = harness.NewContext();
        var loaded = TestSupport.EfRoundTripHarness.Query(read, orderType).ShouldHaveSingleItem();
        var loadedLine = AsList(orderType.GetProperty("Lines")!.GetValue(loaded)!).ShouldHaveSingleItem();
        lineType.GetProperty("Sku")!.GetValue(loadedLine).ShouldBe("PIZZA-1");
        var loadedTopping = AsList(lineType.GetProperty("Toppings")!.GetValue(loadedLine)!).ShouldHaveSingleItem();
        toppingType.GetProperty("Name")!.GetValue(loadedTopping).ShouldBe("Cheese");
    }

    [Fact]
    public void Owned_collection_surrogate_key_avoids_colliding_with_a_value_object_member_named_id()
    {
        // A value object that already maps an `id` member must not clash with the synthesized surrogate
        // key: the key is disambiguated to `OwnedId` so EF does not see two `Id` properties of different
        // CLR types, and the rows still round-trip.
        var fixture = """
            context Sales {
              value OrderLine { id: String  quantity: Int }
              aggregate Order root Order {
                entity Order identified by OrderId { lines: List<OrderLine> }
              }
            }
            """;
        var cfg = File(EmitInfra(fixture), "Sales/Infrastructure/OrderConfiguration.cs").Contents;
        cfg.ShouldContain("lines.Property<int>(\"OwnedId\").ValueGeneratedOnAdd();");
        cfg.ShouldContain("lines.HasKey(\"OwnedId\");");
        cfg.ShouldNotContain("lines.HasKey(\"Id\");");

        using var harness = TestSupport.EfRoundTripHarness.Create(EmitInfra(fixture), "SalesDbContext");
        var orderType = harness.Type("Order");
        var lineType = harness.Type("OrderLine");
        var lines = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(lineType))!;
        lines.Add(Activator.CreateInstance(lineType, "L-1", 3)!);
        var orderId = harness.Type("OrderId").GetMethod("New", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        var order = Activator.CreateInstance(orderType, orderId, lines)!;

        using (var write = harness.NewContext())
        {
            write.Add(order);
            write.SaveChanges();
        }

        using var read = harness.NewContext();
        var loaded = TestSupport.EfRoundTripHarness.Query(read, orderType).ShouldHaveSingleItem();
        var loadedLine = AsList(orderType.GetProperty("Lines")!.GetValue(loaded)!).ShouldHaveSingleItem();
        lineType.GetProperty("Id")!.GetValue(loadedLine).ShouldBe("L-1");
        lineType.GetProperty("Quantity")!.GetValue(loadedLine).ShouldBe(3);
    }

    [Fact]
    public void Scalar_string_collection_is_left_to_the_primitive_collection_convention()
    {
        // A scalar List<String> is NOT an OwnsMany: no owned mapping, no surrogate key, no field access,
        // and the domain keeps the read-only-copy shape (regression guard for issue #171's scope).
        var files = EmitInfra("""
            context Docs {
              aggregate Doc root Doc { entity Doc identified by DocId { tags: List<String> } }
            }
            """);
        var cfg = File(files, "Docs/Infrastructure/DocConfiguration.cs").Contents;

        cfg.ShouldContain("Tags is a primitive collection, mapped by EF Core convention.");
        cfg.ShouldNotContain("OwnsMany");
        cfg.ShouldNotContain("UsePropertyAccessMode");
        cfg.ShouldNotContain("HasKey(\"Id\")");
    }

    // ----------------------------------------------------------------------
    // EF Core round-trip: scalar-only and OwnsOne aggregates must MATERIALIZE (issue #276)
    // ----------------------------------------------------------------------
    // The same root cause as #171, broadened: an aggregate root with no value-object *collection*
    // — a scalar-only root, or a root that owns a *scalar* value object (OwnsOne) — also fails to
    // materialize, because its all-args constructor's owned parameter is a navigation EF cannot bind
    // and the get-only property cannot be set after construction. EF needs the parameterless
    // persistence constructor + field access for *every* persisted root, not only collection owners.

    [Fact]
    public void Scalar_only_aggregate_round_trips_through_ef_core()
    {
        // entity Product identified by ProductId { name: String } — a root with only a primitive
        // field. Construct, save, re-query, assert Name survived.
        var files = EmitInfra("""
            context Catalog {
              aggregate Product root Product {
                entity Product identified by ProductId { name: String }
              }
            }
            """);
        using var harness = TestSupport.EfRoundTripHarness.Create(files, "CatalogDbContext");

        var productType = harness.Type("Product");
        var productIdType = harness.Type("ProductId");

        var productId = productIdType.GetMethod("New", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        var product = Activator.CreateInstance(productType, productId, "Widget")!;

        using (var write = harness.NewContext())
        {
            write.Add(product);
            write.SaveChanges();
        }

        using var read = harness.NewContext();
        var loaded = TestSupport.EfRoundTripHarness.Query(read, productType).ShouldHaveSingleItem();
        productType.GetProperty("Name")!.GetValue(loaded).ShouldBe("Widget");
    }

    [Fact]
    public void Owns_one_value_object_aggregate_round_trips_through_ef_core()
    {
        // value Money { amount: Decimal  currency: String }, entity Order { total: Money } — a root
        // that owns a *scalar* value object (OwnsOne). Assert Total.Amount / Total.Currency survived.
        var files = EmitInfra("""
            context Sales {
              value Money { amount: Decimal  currency: String }
              aggregate Order root Order {
                entity Order identified by OrderId { total: Money }
              }
            }
            """);
        using var harness = TestSupport.EfRoundTripHarness.Create(files, "SalesDbContext");

        var orderType = harness.Type("Order");
        var orderIdType = harness.Type("OrderId");
        var moneyType = harness.Type("Money");

        var money = Activator.CreateInstance(moneyType, 9.99m, "USD")!;
        var orderId = orderIdType.GetMethod("New", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        var order = Activator.CreateInstance(orderType, orderId, money)!;

        using (var write = harness.NewContext())
        {
            write.Add(order);
            write.SaveChanges();
        }

        using var read = harness.NewContext();
        var loaded = TestSupport.EfRoundTripHarness.Query(read, orderType).ShouldHaveSingleItem();
        var loadedTotal = orderType.GetProperty("Total")!.GetValue(loaded)!;
        moneyType.GetProperty("Amount")!.GetValue(loadedTotal).ShouldBe(9.99m);
        moneyType.GetProperty("Currency")!.GetValue(loadedTotal).ShouldBe("USD");
    }

    [Fact]
    public void Nested_owns_one_value_object_round_trips_through_ef_core()
    {
        // A value object that owns another value object (depth-2 OwnsOne): the inner-owning VO's
        // owned navigation cannot bind as a constructor parameter, so it too needs the parameterless
        // persistence constructor for EF to materialize it (issue #276).
        var files = EmitInfra("""
            context Places {
              value Geo { lat: Decimal  lng: Decimal }
              value Address { street: String  geo: Geo }
              aggregate Place root Place {
                entity Place identified by PlaceId { address: Address }
              }
            }
            """);
        using var harness = TestSupport.EfRoundTripHarness.Create(files, "PlacesDbContext");

        var placeType = harness.Type("Place");
        var placeIdType = harness.Type("PlaceId");
        var addressType = harness.Type("Address");
        var geoType = harness.Type("Geo");

        var geo = Activator.CreateInstance(geoType, 1.5m, 2.5m)!;
        var address = Activator.CreateInstance(addressType, "Main St", geo)!;
        var placeId = placeIdType.GetMethod("New", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        var place = Activator.CreateInstance(placeType, placeId, address)!;

        using (var write = harness.NewContext())
        {
            write.Add(place);
            write.SaveChanges();
        }

        using var read = harness.NewContext();
        var loaded = TestSupport.EfRoundTripHarness.Query(read, placeType).ShouldHaveSingleItem();
        var loadedAddress = placeType.GetProperty("Address")!.GetValue(loaded)!;
        addressType.GetProperty("Street")!.GetValue(loadedAddress).ShouldBe("Main St");
        var loadedGeo = addressType.GetProperty("Geo")!.GetValue(loadedAddress)!;
        geoType.GetProperty("Lat")!.GetValue(loadedGeo).ShouldBe(1.5m);
        geoType.GetProperty("Lng")!.GetValue(loadedGeo).ShouldBe(2.5m);
    }

    [Fact]
    public void Versioned_aggregate_round_trips_with_its_concurrency_token()
    {
        // A versioned aggregate root materializes (it now carries the persistence ctor) and its
        // optimistic-concurrency token is mapped and round-trips.
        var files = EmitInfra("""
            context Sales {
              value Money { amount: Decimal  currency: String }
              aggregate Order root Order versioned {
                entity Order identified by OrderId { total: Money }
              }
            }
            """);
        using var harness = TestSupport.EfRoundTripHarness.Create(files, "SalesDbContext");

        var orderType = harness.Type("Order");
        var orderIdType = harness.Type("OrderId");
        var moneyType = harness.Type("Money");

        var money = Activator.CreateInstance(moneyType, 5m, "EUR")!;
        var orderId = orderIdType.GetMethod("New", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        var order = Activator.CreateInstance(orderType, orderId, money)!;

        using (var write = harness.NewContext())
        {
            write.Add(order);
            write.SaveChanges();
        }

        using var read = harness.NewContext();
        var loaded = TestSupport.EfRoundTripHarness.Query(read, orderType).ShouldHaveSingleItem();
        var loadedTotal = orderType.GetProperty("Total")!.GetValue(loaded)!;
        moneyType.GetProperty("Amount")!.GetValue(loadedTotal).ShouldBe(5m);
        // The concurrency token is mapped (IsConcurrencyToken) and materializes via its init/backing field.
        orderType.GetProperty("Version")!.GetValue(loaded).ShouldBe(0);
    }

    [Fact]
    public void Aggregate_mixing_scalar_owns_one_and_value_object_collection_round_trips()
    {
        // A root that simultaneously has a plain scalar, an OwnsOne value object, and a #171
        // value-object collection — all three round-trip together: #276 generalizes #171 without
        // regressing it.
        var files = EmitInfra("""
            context Sales {
              value Money { amount: Decimal  currency: String }
              value OrderLine { sku: String  quantity: Int }
              aggregate Order root Order {
                entity Order identified by OrderId {
                  code: String
                  total: Money
                  lines: List<OrderLine>
                }
              }
            }
            """);
        using var harness = TestSupport.EfRoundTripHarness.Create(files, "SalesDbContext");

        var orderType = harness.Type("Order");
        var orderIdType = harness.Type("OrderId");
        var moneyType = harness.Type("Money");
        var lineType = harness.Type("OrderLine");

        var money = Activator.CreateInstance(moneyType, 42m, "USD")!;
        var lines = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(lineType))!;
        lines.Add(Activator.CreateInstance(lineType, "SKU-7", 3)!);
        var orderId = orderIdType.GetMethod("New", BindingFlags.Public | BindingFlags.Static)!.Invoke(null, null)!;
        var order = Activator.CreateInstance(orderType, orderId, "ORD-1", money, lines)!;

        using (var write = harness.NewContext())
        {
            write.Add(order);
            write.SaveChanges();
        }

        using var read = harness.NewContext();
        var loaded = TestSupport.EfRoundTripHarness.Query(read, orderType).ShouldHaveSingleItem();
        orderType.GetProperty("Code")!.GetValue(loaded).ShouldBe("ORD-1");
        moneyType.GetProperty("Amount")!.GetValue(orderType.GetProperty("Total")!.GetValue(loaded)!).ShouldBe(42m);
        var loadedLine = AsList(orderType.GetProperty("Lines")!.GetValue(loaded)!).ShouldHaveSingleItem();
        lineType.GetProperty("Sku")!.GetValue(loadedLine).ShouldBe("SKU-7");
        lineType.GetProperty("Quantity")!.GetValue(loadedLine).ShouldBe(3);
    }

    // ----------------------------------------------------------------------
    // Domain shape: value-object collections are backed by a mutable list (issue #171)
    // ----------------------------------------------------------------------

    private static string DomainEntity(string fixture, string entityFile)
    {
        var result = new KoineCompiler().Compile(fixture, new CSharpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files.Single(f => f.RelativePath.EndsWith(entityFile, StringComparison.Ordinal)).Contents;
    }

    [Fact]
    public void Value_object_collection_entity_is_backed_by_a_mutable_list_with_readonly_surface()
    {
        var order = DomainEntity("""
            context Sales {
              value OrderLine { sku: String  quantity: Int }
              aggregate Order root Order {
                entity Order identified by OrderId { lines: List<OrderLine> }
              }
            }
            """, "Order.cs");

        // Mutable private backing list EF can materialize into, exposed read-only.
        order.ShouldContain("private readonly List<OrderLine> _lines = new();");
        order.ShouldContain("public IReadOnlyList<OrderLine> Lines => _lines;");
        // Defensive copy preserved (constructor copies the caller's list into the backing field).
        order.ShouldContain("_lines.AddRange(lines);");
        order.ShouldNotContain("new List<OrderLine>(lines).AsReadOnly()");
        // A parameterless constructor so EF can materialize the aggregate (its collection
        // constructor parameter can never bind to a navigation).
        order.ShouldContain("private Order()");
    }

    [Fact]
    public void Scalar_collection_entity_keeps_the_read_only_collection_shape_byte_for_byte()
    {
        var doc = DomainEntity("""
            context Docs {
              aggregate Doc root Doc { entity Doc identified by DocId { tags: List<String> } }
            }
            """, "Doc.cs");

        // A scalar (String) collection is intentionally left to EF's primitive-collection convention:
        // unchanged read-only property + defensive AsReadOnly copy, no backing field.
        doc.ShouldContain("public IReadOnlyList<string> Tags { get; }");
        doc.ShouldContain("Tags = new List<string>(tags).AsReadOnly();");
        doc.ShouldNotContain("_tags");
        // Doc is an aggregate root, so it now carries the parameterless EF persistence constructor
        // (issue #276) — the scalar-collection *shape* is byte-identical, only the root ctor is added.
        doc.ShouldContain("private Doc() { }");
    }

    [Fact]
    public void Owns_one_and_scalar_aggregate_roots_emit_the_ef_persistence_constructor()
    {
        // issue #276: every persisted aggregate root gains the parameterless EF persistence constructor
        // (wrapped in the CS8618 pragma), generalizing #171 beyond value-object collections.

        // A root that owns a scalar value object (OwnsOne).
        var order = DomainEntity("""
            context Sales {
              value Money { amount: Decimal  currency: String }
              aggregate Order root Order {
                entity Order identified by OrderId { total: Money }
              }
            }
            """, "Order.cs");
        order.ShouldContain("#pragma warning disable CS8618");
        order.ShouldContain("private Order() { }");
        order.ShouldContain("#pragma warning restore CS8618");

        // A scalar-only root (no value objects at all) still gets the ctor — it is an aggregate root.
        var product = DomainEntity("""
            context Catalog {
              aggregate Product root Product {
                entity Product identified by ProductId { name: String }
              }
            }
            """, "Product.cs");
        product.ShouldContain("private Product() { }");
    }

    [Fact]
    public void Non_root_entity_that_owns_no_value_object_gets_no_persistence_constructor()
    {
        // The predicate is bounded: an entity that is neither an aggregate root nor owns a value object
        // is byte-identical to today — no inserted persistence constructor.
        var note = DomainEntity("""
            context Foo {
              entity Note identified by NoteId { text: String }
            }
            """, "Note.cs");
        note.ShouldNotContain("private Note()");
    }

    [Fact]
    public void Smart_enum_used_by_multiple_aggregates_shares_one_converter()
    {
        var files = EmitInfra("""
            context Sales {
              enum Status { Open, Closed }
              aggregate Order root Order {
                entity Order identified by OrderId { status: Status }
              }
              aggregate Ticket root Ticket {
                entity Ticket identified by TicketId { status: Status }
              }
            }
            """);

        var conv = File(files, "Sales/Infrastructure/SalesValueConverters.cs").Contents;
        // Exactly one shared converter for the enum, referenced by both configurations.
        Regex.Matches(conv, "StatusConverter =").Count.ShouldBe(1);
        File(files, "Sales/Infrastructure/OrderConfiguration.cs").Contents
            .ShouldContain("SalesValueConverters.StatusConverter");
        File(files, "Sales/Infrastructure/TicketConfiguration.cs").Contents
            .ShouldContain("SalesValueConverters.StatusConverter");
        TestSupport.Compile(files).Assembly.ShouldNotBeNull();
    }

    // ----------------------------------------------------------------------
    // ClassifyMember — the single source of truth shared by the domain
    // persistence-ctor gate and the infra EF mapping (issue #344).
    // ----------------------------------------------------------------------

    [Fact]
    public void ClassifyMember_assigns_each_member_shape_its_owned_kind()
    {
        // Both the persistence-ctor gate and the EF infra mapping switch consume ClassifyMember, so
        // each shape must land on the OwnedKind that drives its mapping — that is what stops the two
        // classification sites from drifting (issue #344). Every call passes the owning context "C",
        // which is how the emitter itself calls it (R13.2, #1870).
        var index = new SemanticModel(new KoineCompiler().Compile("""
            context C {
              enum Status { Active, Inactive }
              value Money { amount: Decimal  currency: String }
              aggregate Order root Order {
                entity Order identified by OrderId {
                  total: Money
                  status: Status
                }
              }
            }
            """, new CSharpEmitter()).Model!).Index;

        // Scalars.
        CSharpEmitter.ClassifyMember(new TypeRef("String"), index, "C").ShouldBe(OwnedKind.Primitive);
        CSharpEmitter.ClassifyMember(new TypeRef("OrderId"), index, "C").ShouldBe(OwnedKind.ForeignId);
        CSharpEmitter.ClassifyMember(new TypeRef("Status"), index, "C").ShouldBe(OwnedKind.SmartEnum);
        CSharpEmitter.ClassifyMember(new TypeRef("Money"), index, "C").ShouldBe(OwnedKind.ScalarValueObject);

        // Collections: only a List of value objects is an owned collection (OwnsMany).
        CSharpEmitter.ClassifyMember(new TypeRef(ModelIndex.ListTypeName, Element: new TypeRef("Money")), index, "C")
            .ShouldBe(OwnedKind.ValueObjectCollection);
        CSharpEmitter.ClassifyMember(new TypeRef(ModelIndex.ListTypeName, Element: new TypeRef("String")), index, "C")
            .ShouldBe(OwnedKind.OtherCollection);
        CSharpEmitter.ClassifyMember(new TypeRef(ModelIndex.SetTypeName, Element: new TypeRef("String")), index, "C")
            .ShouldBe(OwnedKind.OtherCollection);
        CSharpEmitter.ClassifyMember(new TypeRef(ModelIndex.MapTypeName, Element: new TypeRef("String"), Value: new TypeRef("Int")), index, "C")
            .ShouldBe(OwnedKind.OtherCollection);

        // Optionality is irrelevant to ownership: Money? is still an owned scalar value object.
        CSharpEmitter.ClassifyMember(new TypeRef("Money", IsOptional: true), index, "C").ShouldBe(OwnedKind.ScalarValueObject);
    }

    [Fact]
    public void Entity_configuration_maps_every_member_shape_to_its_expected_ef_call()
    {
        // Characterization (issue #344): pin the exact EF mapping line each member shape emits — foreign
        // id, smart enum, scalar value object, value-object collection, primitive collection, and plain
        // scalar — before WriteMemberMapping/WriteOwnedMemberMapping are rewritten to switch on
        // ClassifyMember. The switch rewrite must leave every one of these byte-identical.
        var cfg = File(EmitInfra("""
            context Sales {
              enum Status { Open, Closed }
              value Money { amount: Decimal  currency: String }
              value Line { sku: String  qty: Int }
              aggregate Customer root Customer {
                entity Customer identified by CustomerId { name: String }
              }
              aggregate Order root Order {
                entity Order identified by OrderId {
                  label: String
                  customer: CustomerId
                  status: Status
                  total: Money
                  lines: List<Line>
                  tags: List<String>
                }
              }
            }
            """), "Sales/Infrastructure/OrderConfiguration.cs").Contents;

        // Plain primitive → explicit Property (issue #276, so the get-only auto-property round-trips).
        cfg.ShouldContain("builder.Property(x => x.Label);");
        // Foreign strongly-typed id → value HasConversion.
        cfg.ShouldContain("builder.Property(x => x.Customer).HasConversion(v => v.Value, v => new CustomerId(v));");
        // Smart enum → shared value converter.
        cfg.ShouldContain("builder.Property(x => x.Status).HasConversion(SalesValueConverters.StatusConverter);");
        // Scalar value object → OwnsOne.
        cfg.ShouldContain("builder.OwnsOne(x => x.Total,");
        // Value-object collection → OwnsMany + field-access navigation (issue #171).
        cfg.ShouldContain("builder.OwnsMany(x => x.Lines,");
        cfg.ShouldContain("builder.Navigation(x => x.Lines).UsePropertyAccessMode(PropertyAccessMode.Field);");
        // Primitive collection → convention comment.
        cfg.ShouldContain("// Tags is a primitive collection, mapped by EF Core convention.");
    }
}
