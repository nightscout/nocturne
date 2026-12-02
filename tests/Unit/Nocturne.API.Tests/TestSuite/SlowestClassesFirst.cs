using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.OpenApi;
using Nocturne.API.Tests.Reports;
using Nocturne.API.Tests.Services.Seeding;
using Nocturne.API.Tests.TestSuite;
using Nocturne.API.Tests.Validators.V4;
using Xunit.Abstractions;
using Xunit.Sdk;

// TEMP A/B [assembly: TestCollectionOrderer("Nocturne.API.Tests.TestSuite.SlowestClassesFirst", "Nocturne.API.Tests")]

namespace Nocturne.API.Tests.TestSuite;

/// <summary>
/// Starts the slowest test classes before the rest, which keep xUnit's default order.
/// </summary>
/// <remarks>
/// The tests of one class run one after another, so a slow class that xUnit happens to start late
/// runs alone at the end while the other threads idle: <see cref="DemoArchetypeTests"/> once started
/// at 378 s and held the run for another 106 s. Started first, the slow classes run beside the
/// others. <see cref="Slowest"/> lists the classes over about 40 s in CI's unit TRX, slowest first.
/// </remarks>
public sealed class SlowestClassesFirst : ITestCollectionOrderer
{
    public static readonly IReadOnlyList<Type> Slowest =
    [
        typeof(FlagFactEvaluatorTests),
        typeof(DemoArchetypeTests),
        typeof(InfrastructureRegistrationGuardTests),
        typeof(RuntimeOpenApiDocumentTests),
        typeof(RollingFiguresDatasetTests),
        typeof(CallerCancellationFilterRuleTests),
        typeof(ValidatorColumnCapTests),
    ];

    private static readonly Lazy<Dictionary<string, int>> Ranks = new(() =>
    {
        var collections = new CollectionPerClassTestCollectionFactory(
            new TestAssembly(Reflector.Wrap(typeof(SlowestClassesFirst).Assembly)), new NullMessageSink());

        return Slowest
            .Select((type, rank) => (collections.Get(Reflector.Wrap(type)).DisplayName, rank))
            .ToDictionary(entry => entry.DisplayName, entry => entry.rank);
    });

    private readonly DefaultTestCollectionOrderer _default = new();

    public IEnumerable<ITestCollection> OrderTestCollections(IEnumerable<ITestCollection> testCollections) =>
        _default.OrderTestCollections(testCollections)
            .OrderBy(collection => Ranks.Value.GetValueOrDefault(collection.DisplayName, int.MaxValue));
}
