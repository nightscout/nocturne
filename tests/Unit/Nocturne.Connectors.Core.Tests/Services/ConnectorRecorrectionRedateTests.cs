using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Core.Extensions;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Services;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Core.Tests.Services;

public class ConnectorRecorrectionRedateTests
{
    [ConnectorRegistration("Probe", "probe", "PROBE", "Probe", Manufacturer = null, Relay = false)]
    private sealed class TestConfig : BaseConnectorConfiguration;

    private sealed class TestConnectorService(
        Func<TestConnectorService, SyncResult, Task> body, IConnectorPublisher publisher)
        : BaseConnectorService<TestConfig>(
            new HttpClient(),
            new ConnectorServerResolver<TestConfig>(null, null, null),
            NullLogger<TestConnectorService>.Instance,
            new RecordingRetryDelayStrategy(),
            TimeProvider.System,
            publisher)
    {
        protected override string ConnectorSource => "test";
        public override string ServiceName => "Test";

        public bool Marks { get; set; }

        public bool IsRecorrecting => Recorrecting;

        public void Mark() => MarkRedated<Bolus>();

        public Task<bool> PublishBolusAsync(SyncResult result, params Bolus[] boluses) =>
            PublishRecordTypeAsync(
                result, [SyncDataType.Boluses], boluses.ToList(), new TestConfig(), CancellationToken.None);

        public Task<bool> PublishBolusWithItsOwnPublishAsync(SyncResult result, Bolus bolus) =>
            PublishRecordTypeAsync(
                result, [SyncDataType.Boluses], [bolus], new TestConfig(), CancellationToken.None,
                publish: (publisher, records, source, origin, token) =>
                    publisher.Treatments.PublishBolusesAsync(records, source, origin, token));

        public Task<bool> PublishSpanAsync(SyncResult result) =>
            PublishRecordTypeAsync(
                result, [SyncDataType.TempBasals], [new TempBasal { LegacyId = "t" }], new TestConfig(), CancellationToken.None);

        public Task<bool> PublishGlucoseAsync(SyncResult result) =>
            PublishRecordTypeAsync(
                result, [SyncDataType.Glucose], [new SensorGlucose { LegacyId = "g" }], new TestConfig(),
                CancellationToken.None);

        protected override async Task<SyncResult> PerformSyncInternalAsync(
            SyncRequest request, TestConfig config, CancellationToken cancellationToken)
        {
            var result = new SyncResult { Success = true };
            await body(this, result);
            return result;
        }
    }

    private static Bolus Bolus(string id) => new() { LegacyId = id, Timestamp = DateTime.UtcNow };

    private static readonly SyncRequest Recorrection =
        SyncRequest.Recorrection(DateTime.UtcNow.AddDays(-1), DateTime.UtcNow);

    private static Task<SyncResult> RunAsync(
        StoringConnectorPublisher store, SyncRequest request, Func<TestConnectorService, SyncResult, Task> body) =>
        new TestConnectorService(body, store).SyncDataAsync(request, new TestConfig(), CancellationToken.None);

    [Fact]
    public void ARecorrectionRequestSaysSoAndAnOrdinaryOneDoesNot()
    {
        Recorrection.IsRecorrection.Should().BeTrue();
        new SyncRequest().IsRecorrection.Should().BeFalse();
        SyncRequest.Reset(null, DateTime.UtcNow, null).IsRecorrection.Should().BeFalse();
    }

    [Fact]
    public async Task ARecorrectionMovesTheStoredRowsOfTheRecordsItPublishes()
    {
        var store = new StoringConnectorPublisher();

        var result = await RunAsync(store, Recorrection, async (service, r) =>
        {
            service.IsRecorrecting.Should().BeTrue();
            (await service.PublishBolusAsync(r, Bolus("a"), Bolus("b"))).Should().BeTrue();
        });

        result.Success.Should().BeTrue();
        store.Redated[nameof(Bolus)].Cast<Bolus>().Select(b => b.LegacyId).Should().Equal("a", "b");
        store.Stored.Keys.Select(k => k.Key).Should().BeEquivalentTo("a", "b");
    }

    [Fact]
    public async Task AnOrdinarySyncMovesNothing()
    {
        var store = new StoringConnectorPublisher();

        await RunAsync(store, new SyncRequest { DataTypes = [SyncDataType.Boluses] }, async (service, r) =>
        {
            service.IsRecorrecting.Should().BeFalse();
            await service.PublishBolusAsync(r, Bolus("a"));
        });

        store.Redated.Should().BeEmpty();
        store.Stored.Should().ContainSingle();
    }

    [Fact]
    public async Task ARecordTypeWhoseRouteNamesNoRedateIsPublishedAsBefore()
    {
        var store = new StoringConnectorPublisher();

        var result = await RunAsync(store, Recorrection, async (service, r) =>
            (await service.PublishGlucoseAsync(r)).Should().BeTrue());

        result.Success.Should().BeTrue();
        store.Redated.Should().BeEmpty();
        store.Stored.Should().ContainSingle();
    }

    [Fact]
    public async Task APublishTheConnectorSuppliesItselfIsNotPrecededByTheRoutesMove()
    {
        var store = new StoringConnectorPublisher();

        await RunAsync(store, Recorrection, async (service, r) =>
            (await service.PublishBolusWithItsOwnPublishAsync(r, Bolus("a"))).Should().BeTrue());

        store.Redated.Should().BeEmpty();
        store.Stored.Should().ContainSingle();
    }

    [Fact]
    public async Task AFailedMoveIsAFailedPublishAndNothingIsPublished()
    {
        var store = new StoringConnectorPublisher { FailRedates = true };

        await RunAsync(store, Recorrection, async (service, r) =>
            (await service.PublishBolusAsync(r, Bolus("a"))).Should().BeFalse());

        store.Stored.Should().BeEmpty();
    }

    [Fact]
    public async Task AConnectorThatMovedATypeItselfIsNotMovedAgain()
    {
        var store = new StoringConnectorPublisher();

        await RunAsync(store, Recorrection, async (service, r) =>
        {
            service.Mark();
            await service.PublishBolusAsync(r, Bolus("a"));
        });

        store.Redated.Should().BeEmpty();
        store.Stored.Should().ContainSingle();
    }

    [Fact]
    public async Task WhatARunMarkedDoesNotCarryIntoTheNextRun()
    {
        var store = new StoringConnectorPublisher();
        var service = new TestConnectorService(
            async (s, r) =>
            {
                if (s.Marks)
                    s.Mark();
                await s.PublishBolusAsync(r, Bolus("a"));
            },
            store);

        service.Marks = true;
        await service.SyncDataAsync(Recorrection, new TestConfig(), CancellationToken.None);
        store.Redated.Should().BeEmpty();

        service.Marks = false;
        await service.SyncDataAsync(Recorrection, new TestConfig(), CancellationToken.None);
        store.Redated[nameof(Bolus)].Should().ContainSingle();

        await service.SyncDataAsync(
            new SyncRequest { DataTypes = [SyncDataType.Boluses] }, new TestConfig(), CancellationToken.None);
        store.Redated[nameof(Bolus)].Should().ContainSingle();
    }

    [Fact]
    public async Task ARecorrectionFollowedByTheScheduledEntryPointOnOneInstanceMovesNothingTheSecondTime()
    {
        var store = new StoringConnectorPublisher();
        var service = new TestConnectorService(async (s, r) => await s.PublishBolusAsync(r, Bolus("a")), store);

        await service.SyncDataAsync(Recorrection, new TestConfig(), CancellationToken.None);
        store.Redated[nameof(Bolus)].Should().ContainSingle();

        (await service.SyncDataAsync(new TestConfig(), CancellationToken.None)).Success.Should().BeTrue();

        store.Redated[nameof(Bolus)].Should().ContainSingle();
        service.IsRecorrecting.Should().BeFalse();
    }

    [Fact]
    public async Task ARecorrectionPublishesTempBasalsWithoutReconcilingAndAnOrdinaryRunReconciles()
    {
        var store = new StoringConnectorPublisher();
        var service = new TestConnectorService(async (s, r) => await s.PublishSpanAsync(r), store);

        await service.SyncDataAsync(Recorrection, new TestConfig(), CancellationToken.None);
        await service.SyncDataAsync(new SyncRequest { DataTypes = [SyncDataType.TempBasals] }, new TestConfig(), CancellationToken.None);

        store.Reconciles.Should().Equal(false, true);
    }
}
