using System.Reflection;
using Koine.Compiler.Emit;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>
/// A <c>when</c>-guarded rule (<c>rule when cond</c>, on an invariant or a <c>requires</c>) is emitted as
/// <c>if (cond &amp;&amp; !(rule)) throw</c>. When <c>cond</c> is a top-level <c>a || b</c> its parentheses
/// must survive: <c>a || b &amp;&amp; !(rule)</c> parses in C# as <c>a || (b &amp;&amp; !(rule))</c> and throws
/// whenever <c>a</c> holds, whatever the rule says. These tests compile the emitted C# and run it, so they
/// check behaviour rather than spelling.
/// </summary>
public class WhenGuardPrecedenceTests
{
    private const string Fixture = """
        context Cancellation {
          enum RequestStatus { Open, Rescinded, Completed }

          value Closure {
            status:   RequestStatus
            closedAt: Int?
            invariant closedAt.isPresent when status == Rescinded || status == Completed "a closed request says when it closed"
          }

          aggregate Requests root Request {
            entity Request identified by RequestId {
              status:   RequestStatus = Open
              closedAt: Int?

              invariant closedAt.isPresent when status == Rescinded || status == Completed "a closed request says when it closed"

              command close(to: RequestStatus, at: Int?) {
                requires at.isPresent when to == Rescinded || to == Completed "closing needs a time"
                status   -> to
                closedAt -> at
              }
            }
          }
        }
        """;

    private static IReadOnlyList<EmittedFile> Emit(CSharpEmitterOptions? options = null)
    {
        var result = new KoineCompiler().Compile(
            new[] { new SourceFile("cancellation.koi", Fixture) },
            new CSharpEmitter(options ?? CSharpEmitterOptions.Empty));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return result.Files;
    }

    private static Assembly Compile()
    {
        var (asm, errors) = TestSupport.Compile(Emit());
        (asm is not null).ShouldBeTrue("generated C# failed to compile:\n" + string.Join("\n", errors));
        return asm!;
    }

    private static object Status(Assembly asm, string name) =>
        TestSupport.EnumValue(asm.GetType("Cancellation.RequestStatus")!, name);

    private static bool Accepts(Func<object?> act)
    {
        try
        {
            act();
            return true;
        }
        catch (TargetInvocationException e) when (e.InnerException?.GetType().Name == "DomainInvariantViolationException")
        {
            return false;
        }
    }

    [Fact]
    public void Emitted_guard_parenthesizes_an_or_condition()
    {
        var closure = Emit().Single(f => f.RelativePath.EndsWith("Closure.cs", StringComparison.Ordinal)).Contents;

        closure.ShouldContain("if ((status == RequestStatus.Rescinded || status == RequestStatus.Completed) && !(");
        closure.ShouldNotContain("if (status == RequestStatus.Rescinded || status == RequestStatus.Completed && ");
    }

    [Theory]
    [InlineData("Rescinded", 5, true)]   // the case the unparenthesized form refused
    [InlineData("Completed", 5, true)]
    [InlineData("Rescinded", null, false)]
    [InlineData("Completed", null, false)]
    [InlineData("Open", null, true)]
    [InlineData("Open", 5, true)]
    public void Value_object_invariant_honours_the_whole_or_guard(string status, int? closedAt, bool accepted)
    {
        var asm = Compile();
        var type = asm.GetType("Cancellation.Closure")!;

        Accepts(() => Activator.CreateInstance(type, Status(asm, status), closedAt)).ShouldBe(accepted);
    }

    [Theory]
    [InlineData("Rescinded", 5, true)]
    [InlineData("Completed", 5, true)]
    [InlineData("Rescinded", null, false)]
    [InlineData("Completed", null, false)]
    [InlineData("Open", null, true)]
    public void Command_requires_honours_the_whole_or_guard(string to, int? at, bool accepted)
    {
        var asm = Compile();
        var type = asm.GetType("Cancellation.Request")!;
        var idType = asm.GetType("Cancellation.RequestId")!;
        var id = idType.GetMethod("New")!.Invoke(null, null);
        var request = Activator.CreateInstance(type, id, null, null)!;

        var close = type.GetMethod("Close")!;
        Accepts(() => close.Invoke(request, new[] { Status(asm, to), (object?)at })).ShouldBe(accepted);
    }

    /// <summary>A factory taking the guarded value object, so the Application layer re-encodes its invariant as a validator rule.</summary>
    private const string AppFixture = """
        context Cancellation {
          enum RequestStatus { Open, Rescinded, Completed }

          value Closure {
            status:   RequestStatus
            closedAt: Int?
            invariant closedAt.isPresent when status == Rescinded || status == Completed "a closed request says when it closed"
          }

          aggregate Requests root Request {
            repository { operations: getById, add, update }
            entity Request identified by RequestId {
              closure: Closure
              create open(closure: Closure) {}
            }
          }
        }
        """;

    [Theory]
    [InlineData("Open", null)]      // guard false: the validator must not demand closedAt
    [InlineData("Rescinded", 5)]
    [InlineData("Completed", 5)]
    public void Validator_rule_keeps_the_when_guard(string status, int? closedAt)
    {
        var result = new KoineCompiler().Compile(
            new[] { new SourceFile("cancellation.koi", AppFixture) },
            new CSharpEmitter(R18CSharpApplicationTests.AppOn));
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        var validatorSource = result.Files.Single(f => f.RelativePath.EndsWith("RequestOpenRequestValidator.cs", StringComparison.Ordinal)).Contents;
        validatorSource.ShouldContain(
            "Must(p => !(p.Status == RequestStatus.Rescinded || p.Status == RequestStatus.Completed) || (p.ClosedAt is not null))");

        var (asm, errors) = TestSupport.Compile(result.Files);
        (asm is not null).ShouldBeTrue("generated C# failed to compile:\n" + string.Join("\n", errors));

        var closure = Activator.CreateInstance(asm!.GetType("Cancellation.Closure")!, Status(asm, status), closedAt);
        var request = Activator.CreateInstance(asm.GetType("Cancellation.RequestOpenRequest")!, closure)!;
        var validator = (FluentValidation.IValidator)Activator.CreateInstance(asm.GetType("Cancellation.RequestOpenRequestValidator")!)!;

        var validation = validator.Validate(new FluentValidation.ValidationContext<object>(request));
        validation.IsValid.ShouldBeTrue(string.Join("; ", validation.Errors.Select(e => e.ErrorMessage)));
    }
}
