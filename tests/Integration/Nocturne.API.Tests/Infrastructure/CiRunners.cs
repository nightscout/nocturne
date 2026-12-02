using Nocturne.API.Tests.Integration.Infrastructure;
using Xunit;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: TestFramework(
    "Nocturne.API.Tests.Integration.Infrastructure.CiRunnerTestFramework", "Nocturne.API.Tests")]

namespace Nocturne.API.Tests.Integration.Infrastructure;

/// <summary>
/// The CI runners the suite is split across: the <c>integration-api</c> matrix in
/// <c>.github/workflows/tests.yml</c> runs one per runner, each with
/// <c>--filter "CiRunner=&lt;runner&gt;"</c>.
/// </summary>
/// <remarks>
/// Every test carries a <see cref="Trait"/> trait, which <see cref="CiRunnerTestFramework"/> reads off
/// its xUnit collection: a shard named in <see cref="ByCollection"/> runs on that runner, and every
/// other collection (the classes that are not in a shard) runs on <see cref="Default"/>. Each test
/// has exactly one runner, so the runners together run the whole suite. A runner's shards run in
/// one process, which pays the containers, the template migration and the hosts once, so each runner
/// holds four API shards. Runner 1 also runs the classes in no shard and the slowest API shard
/// (<c>DemoClinicIntegrationTests</c>), so both parity shards, which mostly wait on Nightscout, run on
/// runner 2. The runners are balanced by measured duration (<c>tests/README.md</c>).
/// <see cref="CiRunnerTests"/> holds these rules.
/// </remarks>
public static class CiRunners
{
    public const string Trait = "CiRunner";

    public const int Default = 1;

    public static readonly IReadOnlyList<int> All = [1, 2];

    public static readonly IReadOnlyDictionary<string, int> ByCollection = new Dictionary<string, int>
    {
        [ApiIntegrationShards.One] = 1,
        [ApiIntegrationShards.Two] = 1,
        [ApiIntegrationShards.Three] = 1,
        [ApiIntegrationShards.Four] = 1,
        [ApiIntegrationShards.Five] = 2,
        [ApiIntegrationShards.Six] = 2,
        [ApiIntegrationShards.Seven] = 2,
        [ApiIntegrationShards.Eight] = 2,
        [ParityShards.One] = 2,
        [ParityShards.Two] = 2,
    };

    public static int Of(ITestCollection collection) =>
        ByCollection.GetValueOrDefault(collection.DisplayName, Default);
}

/// <summary>
/// xUnit's own framework, with each discovered test given its <see cref="CiRunners.Trait"/> trait.
/// </summary>
public sealed class CiRunnerTestFramework(IMessageSink messageSink) : XunitTestFramework(messageSink)
{
    protected override ITestFrameworkDiscoverer CreateDiscoverer(IAssemblyInfo assemblyInfo) =>
        new CiRunnerTestFrameworkDiscoverer(assemblyInfo, SourceInformationProvider, DiagnosticMessageSink);
}

public sealed class CiRunnerTestFrameworkDiscoverer(
    IAssemblyInfo assemblyInfo,
    ISourceInformationProvider sourceProvider,
    IMessageSink diagnosticMessageSink)
    : XunitTestFrameworkDiscoverer(assemblyInfo, sourceProvider, diagnosticMessageSink)
{
    protected override bool FindTestsForType(
        ITestClass testClass,
        bool includeSourceInformation,
        IMessageBus messageBus,
        ITestFrameworkDiscoveryOptions discoveryOptions) =>
        base.FindTestsForType(
            testClass,
            includeSourceInformation,
            new RunnerTraitBus(messageBus, CiRunners.Of(testClass.TestCollection).ToString()),
            discoveryOptions);

    private sealed class RunnerTraitBus(IMessageBus inner, string runner) : IMessageBus
    {
        public bool QueueMessage(IMessageSinkMessage message)
        {
            if (message is ITestCaseDiscoveryMessage discovered)
                discovered.TestCase.Traits[CiRunners.Trait] = [runner];

            return inner.QueueMessage(message);
        }

        public void Dispose()
        {
        }
    }
}
