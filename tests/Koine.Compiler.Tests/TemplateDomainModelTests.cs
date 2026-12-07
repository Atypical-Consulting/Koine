using Koine.Compiler.Ast;
using Koine.Compiler.Services;

namespace Koine.Compiler.Tests;

/// <summary>The target-agnostic view model a template pack renders (issue #1938).</summary>
public class TemplateDomainModelTests
{
    internal static SemanticModel CompileBilling()
    {
        string source = File.ReadAllText(TestSupport.RepoPath("templates/starters/billing/billing.koi"));
        var result = new KoineCompiler().Compile(source, new CSharpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));
        return new SemanticModel(result.Model!);
    }

    [Fact]
    public void ProjectsAggregatesWithFieldsFromTheBillingStarter()
    {
        TemplateDomainModel model = TemplateDomainModel.Project(CompileBilling());

        TemplateContext ctx = model.Contexts.ShouldHaveSingleItem();
        ctx.Name.ShouldBe("Billing");
        TemplateType sales = ctx.Aggregates.ShouldHaveSingleItem();
        sales.Name.ShouldBe("Sales");
        sales.Kind.ShouldBe("aggregate");
        sales.Root.ShouldBe("Order");
        sales.Identity.ShouldBe("OrderId");
        sales.Fields.Select(f => (f.Name, f.TypeName, f.IsCollection))
            .ShouldBe([("customer", "CustomerId", false), ("lines", "OrderLine", true), ("status", "OrderStatus", false)]);
    }

    [Fact]
    public void GroupsEveryStereotypeInDeclarationOrderAndExcludesTheRootFromEntities()
    {
        TemplateContext ctx = TemplateDomainModel.Project(CompileBilling()).Contexts.Single();

        ctx.Entities.Select(e => e.Name).ShouldBe(["Customer"]);
        ctx.Entities[0].Kind.ShouldBe("entity");
        ctx.ValueObjects.Select(v => v.Name).ShouldBe(["Money", "Email", "OrderLine"]);
        ctx.ValueObjects.ShouldAllBe(v => v.Kind == "value");
        ctx.Enums.Select(e => e.Name).ShouldBe(["Currency", "OrderStatus"]);
        ctx.Enums[0].Values.ShouldBe(["EUR", "USD", "GBP"]);
        ctx.Events.ShouldBeEmpty();
    }

    [Fact]
    public void MarksDerivedFieldsAndKeepsDefaultedFieldsStored()
    {
        TemplateContext ctx = TemplateDomainModel.Project(CompileBilling()).Contexts.Single();

        TemplateType line = ctx.ValueObjects.Single(v => v.Name == "OrderLine");
        line.Fields.Single(f => f.Name == "subtotal").IsDerived.ShouldBeTrue();
        line.Fields.Single(f => f.Name == "quantity").IsDerived.ShouldBeFalse();
        ctx.Aggregates[0].Fields.Single(f => f.Name == "status").IsDerived.ShouldBeFalse();
    }

    [Fact]
    public void ARangeIsNotACollectionAndKeepsItsFullSpelling()
    {
        string source = File.ReadAllText(TestSupport.RepoPath("templates/starters/values/values.koi"));
        var result = new KoineCompiler().Compile(source, new CSharpEmitter());
        result.Success.ShouldBeTrue(string.Join("\n", result.Diagnostics.Select(d => d.ToString())));

        TemplateField window = TemplateDomainModel.Project(new SemanticModel(result.Model!)).Contexts
            .SelectMany(c => c.ValueObjects).Single(v => v.Name == "SalePeriod").Fields.Single(f => f.Name == "window");

        window.TypeName.ShouldBe("Range<Instant>");
        window.IsCollection.ShouldBeFalse();
    }
}
