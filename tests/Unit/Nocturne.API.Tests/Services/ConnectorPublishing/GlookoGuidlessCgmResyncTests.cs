using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Services.Audit;
using Nocturne.API.Services.ConnectorPublishing;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Audit;
using Nocturne.Core.Contracts.Devices;
using Nocturne.Core.Contracts.Entries;
using Nocturne.Core.Contracts.Legacy;
using Nocturne.Core.Contracts.Uploads;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Repositories.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Tests.Shared.Connectors;
using Nocturne.Tests.Shared.Infrastructure;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// A Glooko CGM reading without a guid, beside rows whose legacy id holds the corrected ticks and whose sync
/// identifier holds the time Glooko sent.
/// </summary>
[Trait("Category", "Unit")]
public sealed class GlookoGuidlessCgmResyncTests : IDisposable
{
    private const string Source = DataSources.GlookoConnector;
    private const string NewYork = "America/New_York";
    private const string London = "Europe/London";

    private static readonly ConnectorLegacyIds Ids = ConnectorLegacyIds.For<GlookoConnectorConfiguration>();

    private readonly SqliteTreatmentStore _store = new();
    private readonly GlucosePublisher _publisher;

    public GlookoGuidlessCgmResyncTests()
    {
        var audit = new AuditContext { IsSystem = true };
        _publisher = new GlucosePublisher(
            Mock.Of<IEntryService>(),
            Mock.Of<IDecomposedEntryKeys>(),
            new WithdrawnReadings(Mock.Of<IDecomposedEntryKeys>(), NullLogger<WithdrawnReadings>.Instance),
            new SensorGlucoseRepository(
                new TestNocturneDbContextFactory(_store.Context), Mock.Of<IDuplicateLinker>(), audit,
                NullLogger<SensorGlucoseRepository>.Instance, TimeProvider.System),
            Mock.Of<IMeterGlucoseRepository>(),
            Mock.Of<ICalibrationRepository>(),
            Mock.Of<IPatientDeviceStamper>(),
            audit,
            new PublishSkipTally(),
            new SettableTenantAccessor(),
            Mock.Of<IDocumentProcessingService>(),
            TimeProvider.System, Mock.Of<IRejectedUploadRecorder>(), NullLogger<GlucosePublisher>.Instance);
    }

    public void Dispose() => _store.Dispose();

    private static SensorGlucose Reading(string zone, int rawHour)
    {
        var reading = new GlookoSensorGlucoseMapper(
                new GlookoConnectorConfiguration(), Source, OneZoneGlookoTime.In(zone), NullLogger.Instance)
            .TransformBatchDataToSensorGlucose(new GlookoBatchData
            {
                Readings = [new GlookoCgmReading { Timestamp = $"2026-12-03T{rawHour:00}:00:00Z", Value = 12000 }],
            }).Single();
        reading.DataSource = Source;
        return reading;
    }

    private async Task PublishAsync(params SensorGlucose[] readings) =>
        (await _publisher.PublishSensorGlucoseAsync(readings, Source, WriteOrigin.Live)).Should().BeTrue();

    private static SensorGlucose KeyedByCorrectedTicks(string zone, int rawHour)
    {
        var reading = Reading(zone, rawHour);
        reading.LegacyId = Ids.Of(reading.Timestamp.Ticks);
        return reading;
    }

    private Task<List<SensorGlucoseEntity>> RowsAsync() =>
        _store.Context.SensorGlucose.IgnoreQueryFilters().AsNoTracking().ToListAsync();

    [Theory]
    [InlineData(NewYork)]
    [InlineData(London)]
    public async Task New_readings_sent_with_the_times_in_older_ids_are_all_stored(string zone)
    {
        SensorGlucose[] older = [.. Enumerable.Range(0, 10).Select(hour => KeyedByCorrectedTicks(NewYork, hour))];
        SensorGlucose[] sent = [.. Enumerable.Range(10, 10).Select(hour => Reading(zone, hour))];
        await PublishAsync(older);

        await PublishAsync(sent);

        (await RowsAsync()).Select(row => row.Timestamp).Should().HaveCount(20)
            .And.BeEquivalentTo(older.Concat(sent).Select(reading => reading.Timestamp));
    }

    [Theory]
    [InlineData(NewYork)]
    [InlineData(London)]
    public async Task A_stored_reading_read_again_stays_one_row_and_keeps_its_id(string zone)
    {
        var older = KeyedByCorrectedTicks(NewYork, 10);
        await PublishAsync(older);
        var stored = (await RowsAsync()).Should().ContainSingle().Which;
        var again = Reading(zone, 10);

        await PublishAsync(again);

        var row = (await RowsAsync()).Should().ContainSingle().Which;
        row.Id.Should().Be(stored.Id);
        row.LegacyId.Should().Be(older.LegacyId);
        row.Timestamp.Should().Be(again.Timestamp);
    }
}
