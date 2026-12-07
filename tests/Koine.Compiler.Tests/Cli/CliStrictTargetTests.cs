using Koine.Cli;
using Shouldly;
using Xunit;

namespace Koine.Compiler.Tests;

/// <summary>
/// Issue #2221 through the real <c>koine build</c> entry point: <c>--strict-target</c> and the
/// requested-option wiring reach the target-capability check.
/// </summary>
[Collection(CliConsoleCollection.Name)]
public class CliStrictTargetTests
{
    private static string Pizzeria()
    {
        for (DirectoryInfo? dir = new(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Koine.slnx")))
            {
                return Path.Combine(dir.FullName, "templates", "pizzeria");
            }
        }

        throw new DirectoryNotFoundException($"no Koine.slnx above {AppContext.BaseDirectory}");
    }

    private static (int Code, string Err) Run(params string[] args)
    {
        var prevOut = Console.Out;
        var prevErr = Console.Error;
        var serr = new StringWriter();
        try
        {
            Console.SetOut(new StringWriter());
            Console.SetError(serr);
            return (Program.Run(args), serr.ToString());
        }
        finally
        {
            Console.SetOut(prevOut);
            Console.SetError(prevErr);
        }
    }

    [Fact]
    public void Build_warns_and_succeeds_by_default()
    {
        var (code, err) = Run("build", Pizzeria(), "--target", "rust", "--layers", "infrastructure");

        code.ShouldBe(0);
        err.ShouldContain("warning KOI1701");
    }

    [Fact]
    public void Strict_target_fails_the_build()
    {
        var (code, err) = Run("build", Pizzeria(), "--target", "rust", "--layers", "infrastructure", "--strict-target");

        code.ShouldBe(1);
        err.ShouldContain("error KOI1701");
    }

    [Fact]
    public void Rust_application_layer_builds_clean()
    {
        var (code, err) = Run("build", Pizzeria(), "--target", "rust", "--layers", "application");

        code.ShouldBe(0);
        err.ShouldNotContain("KOI1701");
    }

    [Fact]
    public void A_requested_layer_reaches_the_check()
    {
        var (code, err) = Run("build", Pizzeria(), "--target", "kotlin", "--layers", "application");

        code.ShouldBe(0);
        err.ShouldContain("'application' layer");
    }
}
