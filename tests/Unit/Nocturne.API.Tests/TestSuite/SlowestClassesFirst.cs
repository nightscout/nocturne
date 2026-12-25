using Nocturne.API.Tests.Infrastructure;
using Nocturne.API.Tests.OpenApi;
using Nocturne.API.Tests.Reports;
using Nocturne.API.Tests.Services.Analytics;
using Nocturne.API.Tests.Services.Seeding;
using Nocturne.API.Tests.Services.Treatments;
using Nocturne.API.Tests.Services.V4;
using Nocturne.API.Tests.TestSuite;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: TestCollectionOrderer("Nocturne.API.Tests.TestSuite.SlowestClassesFirst", "Nocturne.API.Tests")]

namespace Nocturne.API.Tests.TestSuite;

/// <summary>
/// Starts the slowest test classes before the rest, which keep xUnit's default order.
/// </summary>
/// <remarks>
/// The tests of one class run one after another, so a slow class that xUnit's default order starts
/// late runs alone at the end while the other threads idle; <see cref="DemoArchetypeTests"/> alone
/// takes over 360 s. Started first, the slow classes run beside the others. <see cref="Slowest"/> lists
/// the classes over about 40 s in CI's unit TRX (<c>unit-trx-api-&lt;runner&gt;</c>), slowest first, each on
/// the <see cref="CiRunners"/> runner that keeps the runners' total test durations equal.
/// </remarks>
public sealed class SlowestClassesFirst : ITestCollectionOrderer
{
    public static readonly IReadOnlyList<(Type Class, int Runner)> Slowest =
    [
        (typeof(DemoArchetypeTests), 1),
        (typeof(DeviceStatusDecomposerUnsetSuspendedTests), 1),
        (typeof(FlagFactEvaluatorTests), 2),
        (typeof(RuntimeOpenApiDocumentTests), 2),
        (typeof(DeviceStatusDecomposerExpiredSuspensionTests), 1),
        (typeof(DuplicateFlagWriterGuardTests), 1),
        (typeof(RollingFiguresDatasetTests), 2),
        (typeof(HiddenCopyAnnouncementTests), 1),
        (typeof(IobCobReaderTests), 2),
        (typeof(PerOperationContextGuardTests), 1),
        (typeof(InfrastructureRegistrationGuardTests), 1),
        (typeof(AlertRowQueryGuardTests), 2),
        (typeof(ServicesDoNotNameControllersGuardTests), 2),
    ];

    private static readonly Lazy<Dictionary<string, int>> Ranks = new(() =>
    {
        var collections = new CollectionPerClassTestCollectionFactory(
            new TestAssembly(Reflector.Wrap(typeof(SlowestClassesFirst).Assembly)), new NullMessageSink());

        return Slowest
            .Select((slow, rank) => (collections.Get(Reflector.Wrap(slow.Class)).DisplayName, rank))
            .ToDictionary(entry => entry.DisplayName, entry => entry.rank);
    });

    private readonly DefaultTestCollectionOrderer _default = new();

    /// <summary>The runner <see cref="Slowest"/> places the collection on, or null when it is not in the list.</summary>
    public static int? RunnerOf(ITestCollection collection) =>
        Ranks.Value.TryGetValue(collection.DisplayName, out var rank) ? Slowest[rank].Runner : null;

    public IEnumerable<ITestCollection> OrderTestCollections(IEnumerable<ITestCollection> testCollections) =>
        _default.OrderTestCollections(testCollections)
            .OrderBy(collection => Ranks.Value.GetValueOrDefault(collection.DisplayName, int.MaxValue));
}
