using System.Linq.Expressions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Nocturne.Infrastructure.Data;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.TestSuite;

[Trait("Category", "Unit")]
public class EfServiceProvidersTests
{
    private const string Options = "Sqlite=1";

    private readonly EfServiceProviderLog _log = new();

    /// <summary>
    /// With EF's cache off a context asks for providers of its own and uses none of the process's twenty, so
    /// these contexts stand for a class whose every test brings a new interceptor.
    /// </summary>
    [Fact]
    public void AClassThatMakesAProviderForEachContext_IsNamedByItsOwnFailure()
    {
        using (TestDbContextFactory.CreateInMemoryContext())
        {
        }

        var contexts = () =>
        {
            for (var i = 0; i <= EfServiceProviders.EqualForOneMaker; i++)
                ContextWithItsOwnProvider();
        };

        contexts.Should().Throw<InvalidOperationException>()
            .WithMessage($"{typeof(EfServiceProvidersTests).FullName} makes EF Core build a service provider for each context*");
    }

    [Fact]
    public void AClass_MayMakeOneProviderTwice()
    {
        for (var i = 0; i < EfServiceProviders.EqualForOneMaker; i++)
            _log.Admit("Class", Options, held: 1);

        FluentActions.Invoking(() => _log.Admit("Class", Options, held: 1)).Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void OtherClasses_MayMakeProvidersWithTheSameOptions()
    {
        for (var i = 0; i < EfServiceProviders.Limit; i++)
            _log.Admit($"Class{i}", Options, held: i);
    }

    [Fact]
    public void AClass_MayMakeProvidersWithDifferentOptions()
    {
        for (var i = 0; i < EfServiceProviders.Limit; i++)
            _log.Admit("Class", $"Core:ConfigureWarnings={i}", held: i);
    }

    [Fact]
    public void AProviderBeyondTheLimit_IsRefusedWithEveryMaker()
    {
        for (var i = 0; i < EfServiceProviders.Limit; i++)
            _log.Admit($"Class{i}", Options, held: i);

        var refused = FluentActions.Invoking(() => _log.Admit("Stranger", Options, held: EfServiceProviders.Limit))
            .Should().Throw<InvalidOperationException>().Which.Message;

        refused.Should().Contain("Stranger asks for one more");
        for (var i = 0; i < EfServiceProviders.Limit; i++)
            refused.Should().Contain($"\n  Class{i}: {Options}");
    }

    private static void ContextWithItsOwnProvider()
    {
        using var context = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase("own_provider")
            .EnableServiceProviderCaching(false)
            .AddInterceptors(new PassesQueriesThrough())
            .Options);
        _ = context.Database.IsInMemory();
    }

    private sealed class PassesQueriesThrough : IQueryExpressionInterceptor
    {
        public Expression QueryCompilationStarting(Expression queryExpression, QueryExpressionEventData eventData) =>
            queryExpression;
    }
}
