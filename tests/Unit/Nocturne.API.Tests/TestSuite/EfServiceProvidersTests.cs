using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Internal;
using Nocturne.Infrastructure.Data;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.TestSuite;

[Trait("Category", "Unit")]
public class EfServiceProvidersTests
{
    private readonly EfServiceProviderLog _log = new();

    /// <summary>EF keeps these in a cache of the test's own, so they use none of the twenty this process has.</summary>
    [Fact]
    public void AClassThatMakesAProviderForEachContext_IsNamed_AndNotTheHelperItMakesThemThrough()
    {
        var ef = new Helper();
        // EF does not raise the event for the first provider of a cache.
        for (var made = 0; made < 1 + EfServiceProviders.EqualForOneMaker + 1; made++)
            ef.MakeProvider();

        FluentActions.Invoking(ef.MakeProvider)
            .Should().Throw<InvalidOperationException>()
            .WithMessage($"{typeof(EfServiceProvidersTests).FullName} makes EF Core build a service provider for each context*");
    }

    /// <summary>With EF's cache off a context asks for a provider of its own and uses none of the twenty.</summary>
    [Fact]
    public void EfRaisesTheEventTheGuardReads_InsideTheCallThatAsksForAProvider()
    {
        using (TestDbContextFactory.CreateInMemoryContext())
        {
        }

        var thread = Environment.CurrentManagedThreadId;
        var raised = new List<ServiceProviderDebugInfoEventData>();
        using var subscription = DiagnosticListener.AllListeners.Subscribe(new Observer<DiagnosticListener>(listener =>
        {
            if (listener.Name == DbLoggerCategory.Name && Environment.CurrentManagedThreadId == thread)
                listener.Subscribe(new Observer<KeyValuePair<string, object?>>(e =>
                {
                    if (Environment.CurrentManagedThreadId == thread && e.Value is ServiceProviderDebugInfoEventData made)
                        raised.Add(made);
                }));
        }));

        using var context = new NocturneDbContext(new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase("own_provider")
            .EnableServiceProviderCaching(false)
            .Options);
        _ = context.Database.ProviderName;

        raised.Should().NotBeEmpty();
        raised.Should().AllSatisfy(made => made.CachedDebugInfos.Should().NotBeEmpty());
    }

    private sealed class Observer<T>(Action<T> next) : IObserver<T>
    {
        public void OnNext(T value) => next(value);

        public void OnCompleted()
        {
        }

        public void OnError(Exception error)
        {
        }
    }

    /// <summary>
    /// Hosts that start at once are one maker and build the same provider. A host also keeps a second one that reads
    /// the same, so the maker already has its share when the slower hosts ask.
    /// </summary>
    [Fact]
    public void ThreadsThatBuildOneProviderAtOnce_AreNotRefused()
    {
        List<IDictionary<string, string>> held = [];
        for (var made = 0; made < EfServiceProviders.EqualForOneMaker; made++)
            held.Add(Admit("Hosts", held));

        for (var thread = 0; thread < 2 * EfServiceProviders.Limit; thread++)
            Admit("Hosts", held);
    }

    [Fact]
    public void AnotherClass_MayMakeAProviderWithTheOptionsAWastefulOneUsed()
    {
        List<IDictionary<string, string>> held = [];
        for (var made = 0; made <= EfServiceProviders.EqualForOneMaker; made++)
            held.Add(Admit("Wasteful", held));

        held.Add(Admit("Stranger", held));

        FluentActions.Invoking(() => Admit("Wasteful", held))
            .Should().Throw<InvalidOperationException>().WithMessage("Wasteful makes*");
    }

    [Fact]
    public void AProviderBeyondTheLimit_IsRefusedWithEveryMaker()
    {
        List<IDictionary<string, string>> held = [];
        for (var i = 0; i < EfServiceProviders.Limit; i++)
            held.Add(Admit($"Class{i}", held));

        var refused = FluentActions.Invoking(() => Admit("Stranger", held))
            .Should().Throw<InvalidOperationException>().Which.Message;

        refused.Should().Contain("Stranger asks for one more");
        for (var i = 0; i < EfServiceProviders.Limit; i++)
            refused.Should().Contain($"\n  Class{i}: Sqlite=1");
    }

    private Dictionary<string, string> Admit(string maker, List<IDictionary<string, string>> held)
    {
        var options = new Dictionary<string, string> { ["Sqlite"] = "1" };
        _log.Admit(maker, options, held);
        return options;
    }
}

file sealed class Helper
{
#pragma warning disable EF1001 // The cache is internal to EF; a public path would use up the process's own.
    private readonly ServiceProviderCache _cache = new();

    public void MakeProvider() => _cache.GetOrAdd(
        new DbContextOptionsBuilder<NocturneDbContext>()
            .UseInMemoryDatabase("wasteful")
            .AddInterceptors(new QueryInterceptor())
            .Options,
        providerRequired: true);
#pragma warning restore EF1001

    private sealed class QueryInterceptor : IQueryExpressionInterceptor;
}
