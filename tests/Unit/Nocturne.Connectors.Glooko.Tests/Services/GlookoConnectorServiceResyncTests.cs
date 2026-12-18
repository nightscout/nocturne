using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Services;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Services;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Glooko.Tests.Services;

public class GlookoConnectorServiceResyncTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SyncDataAsync_SecondSyncOfTheSameWindow_StoresNoNewRow(bool useV3Api)
    {
        var store = new StoringConnectorPublisher();
        var service = new GlookoConnectorService(
            new HttpClient(new GlookoEndpointHandler(withHistoryMeals: true, withBolusAndGlucose: true)),
            new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
            NullLogger<GlookoConnectorService>.Instance,
            Mock.Of<IRetryDelayStrategy>(),
            new StaticGlookoTokenProvider(),
            TimeProvider.System,
            store,
            endpointPause: TimeSpan.Zero);
        var request = new SyncRequest
        {
            DataTypes =
            [
                SyncDataType.StateSpans, SyncDataType.TempBasals, SyncDataType.DeviceEvents,
                SyncDataType.CarbIntake, SyncDataType.Food, SyncDataType.Profiles, SyncDataType.Glucose,
                SyncDataType.Boluses,
            ],
            From = DateTime.UtcNow.AddDays(-3),
        };
        var config = GlookoSyncHarness.Config(useV3Api);
        config.V3IncludeCgmBackfill = true;

        (await service.SyncDataAsync(request, config, CancellationToken.None)).Success.Should().BeTrue();
        var stored = store.Stored.Keys.ToList();
        var offered = store.Offered;
        (await service.SyncDataAsync(request, config, CancellationToken.None)).Success.Should().BeTrue();

        stored.Select(k => k.Type).Distinct().Should().Contain(
            [
                nameof(TempBasal), nameof(StateSpan), nameof(CarbIntake), nameof(ProfileActivation),
                nameof(SensorGlucose), nameof(Bolus),
            ]);
        store.Offered.Should().BeEquivalentTo(offered.ToDictionary(o => o.Key, o => o.Value * 2));
        store.Unkeyed.Should().BeEmpty();
        store.Stored.Keys.Should().BeEquivalentTo(stored);
    }

    private static (GlookoConnectorService Service, StoringConnectorPublisher Store) Connector()
    {
        var store = new StoringConnectorPublisher();
        return (
            new GlookoConnectorService(
                new HttpClient(new GlookoEndpointHandler(withHistoryMeals: true, withBolusAndGlucose: true)),
                new ConnectorServerResolver<GlookoConnectorConfiguration>(null, null, null),
                NullLogger<GlookoConnectorService>.Instance,
                Mock.Of<IRetryDelayStrategy>(),
                new StaticGlookoTokenProvider(),
                TimeProvider.System,
                store,
                endpointPause: TimeSpan.Zero),
            store);
    }

    private static readonly SyncDataType[] Types =
    [
        SyncDataType.StateSpans, SyncDataType.TempBasals, SyncDataType.DeviceEvents, SyncDataType.CarbIntake,
        SyncDataType.Food, SyncDataType.Profiles, SyncDataType.Glucose, SyncDataType.Boluses,
    ];

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SyncDataAsync_ARecorrection_RedatesTheStoredRowsOfTheTypesARepublishSkips(bool useV3Api)
    {
        var (service, store) = Connector();
        var config = GlookoSyncHarness.Config(useV3Api);
        config.V3IncludeCgmBackfill = true;

        var result = await service.SyncDataAsync(
            SyncRequest.Recorrection(DateTime.UtcNow.AddDays(-3), DateTime.UtcNow), config, CancellationToken.None);

        result.Success.Should().BeTrue();
        store.Redated.Keys.Should().Contain(nameof(TempBasal));
        store.Redated[nameof(TempBasal)].Cast<TempBasal>().Select(t => t.LegacyId)
            .Should().BeEquivalentTo(store.Stored.Where(s => s.Key.Type == nameof(TempBasal)).Select(s => s.Key.Key));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SyncDataAsync_AnOrdinarySync_RedatesNothing(bool useV3Api)
    {
        var (service, store) = Connector();
        var config = GlookoSyncHarness.Config(useV3Api);
        config.V3IncludeCgmBackfill = true;

        var result = await service.SyncDataAsync(
            new SyncRequest { DataTypes = [.. Types], From = DateTime.UtcNow.AddDays(-3) }, config, CancellationToken.None);

        result.Success.Should().BeTrue();
        store.Redated.Should().BeEmpty();
        store.Stored.Keys.Should().NotBeEmpty();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SyncDataAsync_AnOrdinarySync_PublishesTempBasalsWithAReaderOfEveryIdItStores(bool useV3Api)
    {
        var (service, store) = Connector();

        await service.SyncDataAsync(
            new SyncRequest { DataTypes = [.. Types], From = DateTime.UtcNow.AddDays(-3) },
            GlookoSyncHarness.Config(useV3Api), CancellationToken.None);

        store.PositionReaders.Should().NotBeEmpty().And.NotContainNulls();
        store.Stored.Keys.Where(key => key.Type == nameof(TempBasal)).Select(key => store.PositionReaders[0]!(key.Key))
            .Should().NotBeEmpty().And.NotContainNulls();
        store.Reconciles.Should().OnlyContain(reconcile => reconcile);
    }

    [Fact]
    public async Task SyncDataAsync_ARecorrectionFollowedByAnOrdinarySync_RedatesOnlyInTheFirst()
    {
        var (service, store) = Connector();
        var config = GlookoSyncHarness.Config(useV3Api: true);

        await service.SyncDataAsync(
            SyncRequest.Recorrection(DateTime.UtcNow.AddDays(-3), DateTime.UtcNow), config, CancellationToken.None);
        var first = store.Redated.ToDictionary(r => r.Key, r => r.Value.Count);
        await service.SyncDataAsync(
            new SyncRequest { DataTypes = [.. Types], From = DateTime.UtcNow.AddDays(-3) }, config, CancellationToken.None);

        first.Should().NotBeEmpty();
        store.Redated.ToDictionary(r => r.Key, r => r.Value.Count).Should().BeEquivalentTo(first);
    }
}
