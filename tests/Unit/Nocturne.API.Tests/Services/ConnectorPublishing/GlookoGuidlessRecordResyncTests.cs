using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Utilities;
using Nocturne.Connectors.Glooko.Configurations;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// A Glooko meter reading and a history meal without a guid, stored under one time zone history and synced under
/// another. An ordinary sync finds the stored row and leaves it as it is; the re-import moves it. A new record is
/// stored even when Glooko sends it with the time an older row's id was built from.
/// </summary>
[Trait("Category", "Unit")]
public sealed class GlookoGuidlessRecordResyncTests : IDisposable
{
    private const string Source = DataSources.GlookoConnector;
    private const string NewYork = "America/New_York";
    private const string London = "Europe/London";
    private const string RawTime = "2026-12-03T10:00:00Z";
    private const string FiveHoursEarlier = "2026-12-03T05:00:00Z";

    private static readonly DateTime UnderNewYork = new(2026, 12, 3, 15, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime UnderLondon = new(2026, 12, 3, 10, 0, 0, DateTimeKind.Utc);

    private static readonly ConnectorLegacyIds Ids = ConnectorLegacyIds.For<GlookoConnectorConfiguration>();

    private readonly SqliteTreatmentStore _store = new();

    public void Dispose() => _store.Dispose();

    private static BGCheck MeterReading(string zone, string rawTime = RawTime)
    {
        var check = new GlookoSensorGlucoseMapper(new GlookoConnectorConfiguration(), Source, OneZoneGlookoTime.In(zone), NullLogger.Instance)
            .TransformBatchDataToBGChecks(new GlookoBatchData
            {
                MeterReadings = [new GlookoMeterReading { Timestamp = rawTime, Value = 11000 }],
            }).Single();
        check.DataSource = Source;
        return check;
    }

    private static CarbIntake Meal(string zone, string rawTime = RawTime)
    {
        var carbs = new GlookoV4TreatmentMapper(Source, OneZoneGlookoTime.In(zone), NullLogger.Instance)
            .MapV3HistoryMealsToCarbIntakes(new GlookoV3HistoriesResponse
            {
                Histories = [new GlookoV3HistoryEntry { Type = "meals", Item = new GlookoV3HistoryMeal { Timestamp = rawTime, Carbs = 35 } }],
            }).Single();
        carbs.DataSource = Source;
        return carbs;
    }

    private static async Task<List<(Guid Id, DateTime At)>> RowsAsync<T>(IQueryable<T> rows) where T : class, IV4TimeSeriesEntity =>
        [.. (await rows.IgnoreQueryFilters().AsNoTracking().ToListAsync()).Select(row => (row.Id, row.Timestamp))];

    [Fact]
    public async Task A_meter_reading_stays_one_row_over_a_history_edit_and_the_reimport_moves_it()
    {
        var publisher = _store.Publisher;
        (await publisher.PublishBGChecksAsync([MeterReading(NewYork)], Source, WriteOrigin.Live)).Should().BeTrue();
        var stored = (await RowsAsync(_store.Context.BGChecks)).Should().ContainSingle().Which;
        stored.At.Should().Be(UnderNewYork);

        (await publisher.PublishBGChecksAsync([MeterReading(London)], Source, WriteOrigin.Live)).Should().BeTrue();
        (await RowsAsync(_store.Context.BGChecks)).Should().Equal(stored);

        (await publisher.RedateBGChecksAsync([MeterReading(London)], Source)).Should().BeTrue();
        (await publisher.PublishBGChecksAsync([MeterReading(London)], Source, WriteOrigin.Live)).Should().BeTrue();
        (await RowsAsync(_store.Context.BGChecks)).Should().Equal((stored.Id, UnderLondon));
    }

    [Fact]
    public async Task A_meal_stays_one_row_over_a_history_edit_and_the_reimport_moves_it()
    {
        var publisher = _store.Publisher;
        (await publisher.PublishCarbIntakesAsync([Meal(NewYork)], Source, WriteOrigin.Live)).Should().BeTrue();
        var stored = (await RowsAsync(_store.Context.CarbIntakes)).Should().ContainSingle().Which;
        stored.At.Should().Be(UnderNewYork);

        (await publisher.PublishCarbIntakesAsync([Meal(London)], Source, WriteOrigin.Live)).Should().BeTrue();
        (await RowsAsync(_store.Context.CarbIntakes)).Should().Equal(stored);

        (await publisher.RedateCarbIntakesAsync([Meal(London)], Source)).Should().BeTrue();
        (await publisher.PublishCarbIntakesAsync([Meal(London)], Source, WriteOrigin.Live)).Should().BeTrue();
        (await RowsAsync(_store.Context.CarbIntakes)).Should().Equal((stored.Id, UnderLondon));
    }

    [Theory]
    [InlineData(NewYork)]
    [InlineData(London)]
    public async Task A_meter_reading_sent_with_the_time_in_an_older_id_is_stored_beside_it(string zone)
    {
        var older = MeterReading(NewYork, FiveHoursEarlier);
        older.LegacyId = Ids.Of("meter", older.Timestamp.Ticks);
        var sent = MeterReading(zone);
        (await _store.Publisher.PublishBGChecksAsync([older], Source, WriteOrigin.Live)).Should().BeTrue();

        (await _store.Publisher.PublishBGChecksAsync([sent], Source, WriteOrigin.Live)).Should().BeTrue();

        (await RowsAsync(_store.Context.BGChecks)).Select(row => row.At).Should().BeEquivalentTo([older.Timestamp, sent.Timestamp]);
    }

    [Theory]
    [InlineData(NewYork)]
    [InlineData(London)]
    public async Task A_meal_sent_with_the_time_in_an_older_id_is_stored_beside_it(string zone)
    {
        var older = Meal(NewYork, FiveHoursEarlier);
        older.LegacyId = Ids.Hashed("v3meal", older.Timestamp.Ticks, $"carbs:{older.Carbs}");
        var sent = Meal(zone);
        (await _store.Publisher.PublishCarbIntakesAsync([older], Source, WriteOrigin.Live)).Should().BeTrue();

        (await _store.Publisher.PublishCarbIntakesAsync([sent], Source, WriteOrigin.Live)).Should().BeTrue();

        (await RowsAsync(_store.Context.CarbIntakes)).Select(row => row.At).Should().BeEquivalentTo([older.Timestamp, sent.Timestamp]);
    }
}
