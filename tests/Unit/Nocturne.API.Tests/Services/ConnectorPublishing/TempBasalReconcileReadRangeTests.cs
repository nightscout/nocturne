using System.Globalization;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Glooko.Mappers;
using Nocturne.Connectors.Glooko.Models;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Mappers;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;

namespace Nocturne.API.Tests.Services.ConnectorPublishing;

/// <summary>
/// An ordinary sync after a time zone history edit, over spans stored under the old history: the spans it did
/// not read stay, wherever their stored times lie, and a span it read past and did not find is deleted.
/// </summary>
/// <remarks>A span is named by its hour on the source's own clock. New York is five hours behind London here.</remarks>
[Trait("Category", "Unit")]
public sealed class TempBasalReconcileReadRangeTests : IDisposable
{
    private const string NewYork = "America/New_York";
    private const string London = "Europe/London";

    private static readonly DateTime Midnight = new(2026, 12, 3, 0, 0, 0, DateTimeKind.Utc);

    private readonly SqliteTreatmentStore _store = new();

    public void Dispose() => _store.Dispose();

    private static IEnumerable<int> Hours(int from, int through) => Enumerable.Range(from, through - from + 1);

    private async Task PublishAsync(List<TempBasal> spans, string source, Func<string, SourcePosition?>? positionOf)
    {
        foreach (var span in spans)
            span.DataSource = source;
        (await _store.Publisher.PublishTempBasalsAsync(spans, source, WriteOrigin.Live, positionOf: positionOf)).Should().BeTrue();
    }

    private async Task<List<string?>> DeletedAsync() =>
        await _store.Context.TempBasals.IgnoreQueryFilters().AsNoTracking()
            .Where(t => t.DeletedAt != null).OrderBy(t => t.Timestamp).Select(t => t.LegacyId).ToListAsync();

    private static long X(double hour) => new DateTimeOffset(Midnight.AddHours(hour)).ToUnixTimeSeconds();

    private static string Wall(double hour) => Midnight.AddHours(hour).ToString("yyyy-MM-dd'T'HH:mm:ss", CultureInfo.InvariantCulture);

    private static GlookoTempBasalMapper Glooko(string zone) =>
        new(DataSources.GlookoConnector, OneZoneGlookoTime.In(zone), NullLogger.Instance);

    private static List<TempBasal> V3(string zone, IEnumerable<int> scheduled, params double[] suspended) =>
        Glooko(zone).TransformV3ToTempBasals(new GlookoV3GraphResponse
        {
            Series = new GlookoV3Series
            {
                ScheduledBasal = [.. scheduled.Select(hour => new GlookoV3BasalDataPoint { X = X(hour), Y = 1, Duration = 3600 })],
                SuspendBasal = [.. suspended.Select(hour => new GlookoV3BasalDataPoint { X = X(hour), Duration = 600 })],
            },
        }).Spans;

    private static List<TempBasal> V2(string zone, IEnumerable<int> scheduled) =>
        Glooko(zone).TransformV2ToTempBasals(new GlookoBatchData
        {
            ScheduledBasals = [.. scheduled.Select(hour => new GlookoBasal { Timestamp = Wall(hour) + "Z", Rate = 1, Duration = 3600 })],
        }).Spans;

    private Task PublishGlookoAsync(List<TempBasal> spans) =>
        PublishAsync(spans, DataSources.GlookoConnector, GlookoTempBasalId.PositionOf);

    private static string Scheduled(int hour) => GlookoTempBasalId.V3Scheduled.Of(X(hour));

    private static string Suspended(double hour) => GlookoTempBasalId.V3Suspend.Of(X(hour));

    [Theory]
    [InlineData(NewYork, London, 10, 19)]
    [InlineData(London, NewYork, 5, 9)]
    [InlineData(NewYork, London, 10, 10)]
    [InlineData(London, NewYork, 5, 5)]
    public async Task Glooko_a_sync_after_a_history_edit_deletes_no_span_outside_the_raw_range_it_read(
        string before, string after, int first, int last)
    {
        await PublishGlookoAsync(V3(before, Hours(0, 19)));

        await PublishGlookoAsync(V3(after, Hours(first, last)));

        (await DeletedAsync()).Should().BeEmpty();
        (await _store.Context.TempBasals.CountAsync()).Should().Be(20);
    }

    [Theory]
    [InlineData(NewYork, London, 10, 19)]
    [InlineData(London, NewYork, 5, 14)]
    public async Task Glooko_a_span_in_the_raw_range_that_the_source_no_longer_sends_is_deleted_after_a_history_edit(
        string before, string after, int first, int last)
    {
        await PublishGlookoAsync(V3(before, Hours(0, 19)));

        await PublishGlookoAsync(V3(after, Hours(first, last).Where(hour => hour != 12)));

        (await DeletedAsync()).Should().Equal(Scheduled(12));
    }

    private const double Second = 1.0 / 3600;

    [Theory]
    [InlineData(NewYork, London, 10, 19, 10, 10 - Second)]
    [InlineData(London, NewYork, 5, 14, 14, 14 + Second)]
    public async Task Glooko_an_absent_span_at_the_first_or_the_last_raw_time_read_is_deleted_and_one_a_second_outside_is_kept(
        string before, string after, int first, int last, double edge, double outside)
    {
        await PublishGlookoAsync(V3(before, [], edge, outside));

        await PublishGlookoAsync(V3(after, [first, last]));

        (await DeletedAsync()).Should().Equal(Suspended(edge));
    }

    [Fact]
    public async Task Glooko_a_batch_of_one_deletes_the_absent_span_at_its_own_raw_time()
    {
        await PublishGlookoAsync(V3(NewYork, [], 10));

        await PublishGlookoAsync(V3(NewYork, [10]));

        (await DeletedAsync()).Should().Equal(Suspended(10));
    }

    [Fact]
    public async Task Glooko_spans_stored_from_the_v2_feeds_are_judged_by_the_raw_range_of_a_v3_batch()
    {
        await PublishGlookoAsync(V2(NewYork, Hours(8, 11)));

        await PublishGlookoAsync(V3(London, Hours(10, 19)));

        (await DeletedAsync()).Should().Equal(
            V2(NewYork, Hours(10, 11)).Select(span => span.LegacyId));
    }

    [Fact]
    public async Task A_stored_span_without_a_readable_id_is_deleted_by_its_stored_time()
    {
        TempBasal Stored(string? legacyId, int hour) =>
            new() { LegacyId = legacyId, StartTimestamp = Midnight.AddHours(hour), Rate = 1, Origin = TempBasalOrigin.Manual };
        await PublishAsync([Stored("unreadable", 12), Stored(null, 13), Stored("later", 20)], DataSources.GlookoConnector, null);

        await PublishGlookoAsync(V3(London, Hours(10, 19)));

        (await DeletedAsync()).Should().Equal("unreadable", null);
    }

    [Fact]
    public async Task A_batch_without_a_readable_id_deletes_no_span_whose_position_reads()
    {
        await PublishGlookoAsync(V3(London, Hours(10, 12)));
        List<TempBasal> batch =
        [
            new() { LegacyId = "a", StartTimestamp = Midnight.AddHours(9), Rate = 1, Origin = TempBasalOrigin.Manual },
            new() { LegacyId = "b", StartTimestamp = Midnight.AddHours(14), Rate = 1, Origin = TempBasalOrigin.Manual },
        ];

        await PublishGlookoAsync(batch);

        (await DeletedAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task A_source_without_a_reader_reconciles_by_stored_time_alone()
    {
        await PublishAsync(V3(NewYork, Hours(0, 19)), DataSources.GlookoConnector, null);

        await PublishAsync(V3(London, Hours(10, 19)), DataSources.GlookoConnector, null);

        (await DeletedAsync()).Should().Equal(Hours(5, 9).Select(Scheduled));
    }

    private static readonly TandemPumpKey Pump = new("assignment-1", "90556643");

    private static List<TempBasal> Tandem(string zone, IEnumerable<int> hours, TandemPumpKey? pump = null, int group = 7)
    {
        var json = new TandemPumpLogJson(sequenceGroup: group);
        var events = hours.Select(hour => TandemEventDecoder.Decode(
            JsonSerializer.Deserialize<TandemPumpLogEvent>(json.Basal(1000 + hour, Wall(hour)))!)).ToList();
        return new TandemBasalMapper(NullLogger.Instance, TandemPumpClock.Of(new TandemTimeResolver(0, zone), [], []), pump ?? Pump)
            .Map(events, Midnight.AddDays(3), ignoreZeroUnitBasal: false).Spans;
    }

    private Task PublishTandemAsync(List<TempBasal> spans) =>
        PublishAsync(spans, DataSources.TConnectSyncConnector, TandemBasalMapper.PositionOf);

    [Theory]
    [InlineData(NewYork, London, 10, 19)]
    [InlineData(London, NewYork, 5, 9)]
    [InlineData(NewYork, London, 10, 10)]
    [InlineData(London, NewYork, 5, 5)]
    public async Task Tandem_a_sync_after_a_zone_change_deletes_no_span_outside_the_sequence_numbers_it_read(
        string before, string after, int first, int last)
    {
        await PublishTandemAsync(Tandem(before, Hours(0, 19)));

        await PublishTandemAsync(Tandem(after, Hours(first, last)));

        (await DeletedAsync()).Should().BeEmpty();
        (await _store.Context.TempBasals.CountAsync()).Should().Be(20);
    }

    [Theory]
    [InlineData(NewYork, London, 10, 19)]
    [InlineData(London, NewYork, 5, 14)]
    public async Task Tandem_a_span_among_the_sequence_numbers_read_that_the_source_no_longer_sends_is_deleted_after_a_zone_change(
        string before, string after, int first, int last)
    {
        await PublishTandemAsync(Tandem(before, Hours(0, 19)));

        await PublishTandemAsync(Tandem(after, Hours(first, last).Where(hour => hour != 12)));

        (await DeletedAsync()).Should().Equal(Tandem(before, [12]).Single().LegacyId);
    }

    [Fact]
    public async Task Tandem_the_spans_of_a_pump_or_sequence_group_the_batch_does_not_hold_are_kept()
    {
        await PublishTandemAsync(Tandem(London, [11], TandemPumpKey.Bare("assignment-2")));
        await PublishTandemAsync(Tandem(London, [12], new TandemPumpKey("assignment-3", "90556644")));
        await PublishTandemAsync(Tandem(London, [13], group: 6));
        await PublishTandemAsync(Tandem(London, [14]));

        await PublishTandemAsync(Tandem(London, [10, 15]));

        (await DeletedAsync()).Should().Equal(Tandem(London, [14]).Single().LegacyId);
    }
}
