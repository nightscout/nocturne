using System.Diagnostics;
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
    /// Raises the event as EF does. Providers of EF's own would use up some of the twenty this process has.
    /// </summary>
    [Fact]
    public void AClassThatMakesAProviderForEachContext_IsNamed_AndNotTheHelperItMakesThemThrough()
    {
        using var ef = new DiagnosticListener(DbLoggerCategory.Name);
        for (var held = 0; held < EfServiceProviders.EqualForOneMaker; held++)
            Helper.Raise(ef, held);

        FluentActions.Invoking(() => Helper.Raise(ef, EfServiceProviders.EqualForOneMaker))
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

    [Fact]
    public void ThreadsThatBuildOneProviderAtOnce_AreNotRefused()
    {
        for (var thread = 0; thread < 2 * EfServiceProviders.Limit; thread++)
            _log.Admit("Class", Options, held: thread == 0 ? [] : [Options]);
    }

    [Fact]
    public void AnotherClass_MayMakeAProviderWithTheOptionsAWastefulOneUsed()
    {
        for (var i = 0; i < EfServiceProviders.EqualForOneMaker; i++)
            _log.Admit("Wasteful", Options, Held(i));

        _log.Admit("Stranger", Options, Held(EfServiceProviders.EqualForOneMaker));

        FluentActions.Invoking(() => _log.Admit("Wasteful", Options, Held(EfServiceProviders.EqualForOneMaker + 1)))
            .Should().Throw<InvalidOperationException>().WithMessage("Wasteful makes*");
    }

    [Fact]
    public void AProviderBeyondTheLimit_IsRefusedWithEveryMaker()
    {
        for (var i = 0; i < EfServiceProviders.Limit; i++)
            _log.Admit($"Class{i}", Options, Held(i));

        var refused = FluentActions.Invoking(() => _log.Admit("Stranger", Options, Held(EfServiceProviders.Limit)))
            .Should().Throw<InvalidOperationException>().Which.Message;

        refused.Should().Contain("Stranger asks for one more");
        for (var i = 0; i < EfServiceProviders.Limit; i++)
            refused.Should().Contain($"\n  Class{i}: {Options}");
    }

    private static IReadOnlyList<string> Held(int count) => [.. Enumerable.Repeat(Options, count)];
}

file static class Helper
{
    public static void Raise(DiagnosticListener ef, int held)
    {
        var options = new Dictionary<string, string> { ["Raised"] = nameof(EfServiceProvidersTests) };
        ef.Write(
            CoreEventId.ServiceProviderDebugInfo.Name!,
            new ServiceProviderDebugInfoEventData(
                null!, (_, _) => "", options, [.. Enumerable.Repeat<IDictionary<string, string>>(options, held)]));
    }
}
