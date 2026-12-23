using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests.Conformance;

/// <summary>Follow-ups to the Java API/realtime layers (#2275), tracked in #2280.</summary>
public class JavaFollowUpsJavaB6Tests
{
    private const string NoToolchain = "No usable JDK 17+ toolchain (javac >= 17) available; javac not run.";

    private static IReadOnlyList<EmittedFile> Emit(string source, IEmitter emitter)
    {
        var result = new KoineCompiler().Compile(source, emitter);
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static IEmitter WithLayers(string layers) =>
        new JavaEmitterProvider().Create(EmitterOptions.Empty with { Layers = layers });

    private static void Ok(TestSupport.JavaCheck r)
    {
        TestSupport.RequireOrSkip(r.ToolchainAvailable, NoToolchain);
        r.Ok.ShouldBeTrue(string.Join("\n", r.Errors));
    }

    [Fact]
    public void Java_group_key_normalizes_an_uppercase_or_braced_guid_and_rejects_garbage()
    {
        const string driver = """
            import koine.generated.sales.realtime.*;

            public class Driver {
                public static void main(String[] args) {
                    String id = java.util.UUID.randomUUID().toString();
                    String want = "Order:" + id;
                    System.out.println("upper=" + SalesRealtimeHub.orderGroup(id.toUpperCase()).equals(want));
                    System.out.println("braced=" + SalesRealtimeHub.orderGroup("{" + id.toUpperCase() + "}").equals(want));
                    try {
                        SalesRealtimeHub.orderGroup("nope");
                        System.out.println("bad=accepted");
                    } catch (IllegalArgumentException ex) {
                        System.out.println("bad=" + ex.getMessage());
                    }
                }
            }
            """;
        var r = TestSupport.RunJava(Emit(R18CSharpApplicationTests.Fixture, WithLayers("domain,infrastructure,realtime")), driver);
        Ok(r);
        r.Output.ShouldContain("upper=true");
        r.Output.ShouldContain("braced=true");
        r.Output.ShouldContain("bad='nope' is not a valid OrderId.");
    }

    [Fact]
    public void TypeScript_group_key_normalizes_a_guid_identity()
    {
        var ts = Emit(R18CSharpApplicationTests.Fixture, new TypeScriptEmitterProvider().Create(EmitterOptions.Empty with { Layers = "realtime" }));
        var realtime = ts.Single(f => f.RelativePath.EndsWith("Realtime.ts", StringComparison.Ordinal)).Contents;
        realtime.ShouldContain("toLowerCase()");
        realtime.ShouldContain("return `Order:${key}`;");
    }

    [Fact]
    public void Api_decodes_a_defaulted_value_object_member_as_optional()
    {
        const string model = """
            context Sales {
              value Money { amount: Decimal  currency: String = "EUR" }
              aggregate Orders root Order {
                repository { operations: getById, add }
                entity Order identified by OrderId {
                  total: Money
                  create open(total: Money) { total -> total }
                }
              }
            }
            """;
        const string driver = """
            import koine.generated.sales.*;
            import koine.generated.sales.application.*;
            import koine.generated.sales.api.*;
            import koine.runtime.KoineApi;
            import java.util.Map;

            public class Driver {
                static String open(java.util.List<KoineApi.Route> routes, Map<String, Object> total) {
                    var r = KoineApi.dispatch(routes, new KoineApi.Call("POST", "/order/open", null, Map.of("total", total), null)).join();
                    return r.status() + " " + (r.status() == 200 ? ((Order) r.body()).total().currency() : r.body());
                }

                public static void main(String[] args) {
                    var routes = SalesRoutes.routes(SalesApplication.create(SalesInfrastructure.create().unitOfWork));
                    System.out.println("omitted=" + open(routes, Map.of("amount", "5")));
                    System.out.println("given=" + open(routes, Map.of("amount", "5", "currency", "USD")));
                    System.out.println("missing=" + open(routes, Map.of("currency", "USD")).substring(0, 3));
                }
            }
            """;
        var r = TestSupport.RunJava(Emit(model, WithLayers("domain,infrastructure,api")), driver);
        Ok(r);
        r.Output.ShouldContain("omitted=200 EUR");
        r.Output.ShouldContain("given=200 USD");
        r.Output.ShouldContain("missing=400");
    }

    [Fact]
    public void Foreign_decoder_cannot_collide_with_a_local_type_named_like_it()
    {
        const string model = """
            context Billing {
              value Money { amount: Decimal }
            }
            context Sales {
              import Billing.{ Money }
              value BillingMoney { cents: Int }
              aggregate Orders root Order {
                repository { operations: getById, add }
                entity Order identified by OrderId {
                  create open(foreign: Money, local: BillingMoney) { }
                }
              }
            }
            """;
        var files = Emit(model, WithLayers("domain,infrastructure,api"));
        var routes = files.Single(f => f.RelativePath.EndsWith("SalesRoutes.java", StringComparison.Ordinal)).Contents;
        routes.ShouldContain("decodeBilling_Money(");
        routes.ShouldContain("decodeBillingMoney(");
        Ok(TestSupport.CompileJava(files));
    }

    [Fact]
    public void Domain_type_named_like_the_wiring_record_is_not_shadowed()
    {
        const string model = """
            context Sales {
              value SalesApplication { note: String }
              aggregate Orders root Order {
                repository { operations: getById, add }
                entity Order identified by OrderId {
                  app: SalesApplication
                  create open(app: SalesApplication) { app -> app }
                }
              }
            }
            """;
        var files = Emit(model, WithLayers("domain,infrastructure,api,realtime"));
        var paths = files.Select(f => f.RelativePath).ToList();
        paths.ShouldContain("koine/generated/sales/SalesApplication.java");
        paths.ShouldContain("koine/generated/sales/application/SalesApplicationWiring.java");
        paths.ShouldNotContain("koine/generated/sales/application/SalesApplication.java");
        Ok(TestSupport.CompileJava(files));
    }

    [Fact]
    public void A_shared_emitter_instance_emits_identically_under_concurrent_emits()
    {
        const string model = """
            context Sales {
              module Application {
                value OrderPlaceRequest { note: String }
              }
              aggregate Orders root Order {
                repository { operations: getById, add }
                entity Order identified by OrderId {
                  note: OrderPlaceRequest
                  command place(note: OrderPlaceRequest) { note -> note }
                }
              }
            }
            """;
        const string plain = "context Shop { value Money { amount: Decimal } }";
        var emitter = WithLayers("domain,infrastructure,api");
        var expected = TestSupport.Render(Emit(model, emitter));
        var expectedPlain = TestSupport.Render(Emit(plain, emitter));
        var results = new System.Collections.Concurrent.ConcurrentBag<(bool Module, string Text)>();
        Parallel.For(0, 40, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
        {
            var module = i % 2 == 0;
            results.Add((module, TestSupport.Render(Emit(module ? model : plain, emitter))));
        });
        foreach (var (module, text) in results)
        {
            text.ShouldBe(module ? expected : expectedPlain);
        }
    }
}
