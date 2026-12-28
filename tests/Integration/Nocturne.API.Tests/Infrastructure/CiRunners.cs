using Nocturne.API.Tests.Integration.Infrastructure;
using Nocturne.Tests.Shared.Infrastructure;
using Xunit;
using Xunit.Abstractions;

[assembly: TestFramework(
    "Nocturne.API.Tests.Integration.Infrastructure." + nameof(ApiIntegrationTestFramework), "Nocturne.API.Tests")]

namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>
/// The CI runners the suite is split across: the <c>integration-api</c> matrix in
/// <c>.github/workflows/tests.yml</c> runs one per runner, each with
/// <c>--filter "CiRunner=&lt;runner&gt;"</c>.
/// </summary>
/// <remarks>
/// Every test carries a <see cref="CiRunnerTestFramework.Trait"/> trait, read off its xUnit
/// collection: a shard named in <see cref="ByCollection"/> runs on that runner, and every other
/// collection (the classes that are not in a shard) runs on <see cref="Default"/>. Each test has
/// exactly one runner, so the runners together run the whole suite. A runner's shards run in one process, which pays the containers, the template migration and the hosts once. The runners
/// are balanced by measured duration (<c>tests/README.md</c>). <see cref="CiRunnerTests"/> holds
/// these rules.
/// </remarks>
public static class CiRunners
{
    public const int Default = 1;

    public static readonly IReadOnlyList<int> All = [1, 2, 3];

    public static readonly IReadOnlyDictionary<string, int> ByCollection = new Dictionary<string, int>
    {
        [ApiIntegrationShards.One] = 1,
        [ApiIntegrationShards.Two] = 1,
        [ApiIntegrationShards.Four] = 1,
        [ApiIntegrationShards.Seven] = 1,
        [ApiIntegrationShards.Five] = 2,
        [ApiIntegrationShards.Six] = 2,
        [ApiIntegrationShards.Ten] = 2,
        [ApiIntegrationShards.Eleven] = 2,
        [ParityShards.One] = 2,
        [ParityShards.Two] = 2,
        [ApiIntegrationShards.Three] = 3,
        [ApiIntegrationShards.Eight] = 3,
        [ApiIntegrationShards.Nine] = 3,
    };

    public static int Of(ITestCollection collection) =>
        ByCollection.GetValueOrDefault(collection.DisplayName, Default);
}

/// <summary>Gives each test of this suite its runner.</summary>
public sealed class ApiIntegrationTestFramework(IMessageSink messageSink)
    : CiRunnerTestFramework(messageSink, CiRunners.Of);
