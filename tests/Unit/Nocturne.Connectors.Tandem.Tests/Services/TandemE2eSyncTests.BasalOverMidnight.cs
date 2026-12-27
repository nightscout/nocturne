using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Services;

/// <summary>
/// A basal that runs over midnight gets the end the pump logged, although the syncs after midnight resume on the new day.
/// The times below are the pump's, which logs a reading every five minutes.
/// </summary>
public partial class TandemE2eSyncTests
{
    /// <summary>One scheduled run at <paramref name="time"/> on a pump <paramref name="behindUtc"/> hours behind UTC, which finds the <paramref name="basals"/> the pump had logged by then.</summary>
    private static async Task<Fixture> SyncBasalsAtAsync(StoringConnectorPublisher store, string time, int behindUtc, params string[] basals) =>
        await SyncBasalsAtAsync(store, time, behindUtc, request: null, basals);

    private static async Task<Fixture> SyncBasalsAtAsync(
        StoringConnectorPublisher store, string time, int behindUtc, SyncRequest? request, string[] basals, string? leavesUnanswered = null, bool succeeds = true)
    {
        var now = DateTime.SpecifyKind(DateTime.Parse(time, CultureInfo.InvariantCulture), DateTimeKind.Utc);
        var readings = Enumerable.Range(0, 12 * 24 * 3)
            .Select(i => (Number: 5000 + i, At: $"{Utc(2026, 5, 15, 0, 1, 0).AddMinutes(5 * i):yyyy-MM-ddTHH:mm:ss}"))
            .Select(reading => Logs.Cgm(reading.Number, reading.At, reading.At, 120));
        var logged = readings.Concat(basals)
            .Where(entry => string.CompareOrdinal(
                JsonDocument.Parse(entry).RootElement.GetProperty("pumpDateTime").GetString(), $"{now:yyyy-MM-ddTHH:mm:ss}") <= 0)
            .ToArray();
        var fixture = new Fixture(
            PumperUpTo($"{now:yyyy-MM-ddTHH:mm:ss}", "2026-05-10T00:00:00"), PumpLogsOf(logged),
            clock: new FakeTimeProvider(now.AddHours(behindUtc)), publisher: store, timezoneOffset: -behindUtc, timeZoneId: null,
            leavesUnanswered: leavesUnanswered);

        (await fixture.RunAsync(request))!.Success.Should().Be(succeeds);

        store.Watermark = now.AddHours(behindUtc);
        return fixture;
    }

    private static string LateBasal => Logs.Basal(1000, "2026-05-15T22:00:00");
    private static string EarlyBasal => Logs.Basal(9000, "2026-05-16T06:00:00");

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public async Task A_basal_that_runs_over_midnight_ends_at_the_next_one(int behindUtc)
    {
        var store = new StoringConnectorPublisher();
        await SyncBasalsAtAsync(store, "2026-05-15T23:50:00", behindUtc, LateBasal, EarlyBasal);
        await SyncBasalsAtAsync(store, "2026-05-16T00:20:00", behindUtc, LateBasal, EarlyBasal);
        await SyncBasalsAtAsync(store, "2026-05-16T03:00:00", behindUtc, LateBasal, EarlyBasal);

        await SyncBasalsAtAsync(store, "2026-05-16T06:10:00", behindUtc, LateBasal, EarlyBasal);

        StoredAs<TempBasal>(store, "tandem_basal_1000")!.EndTimestamp.Should().Be(Utc(2026, 5, 16, 6, 0, 0).AddHours(behindUtc));
        PumpLogReads(await SyncBasalsAtAsync(store, "2026-05-16T07:00:00", behindUtc, LateBasal, EarlyBasal))
            .Should().ContainSingle().Which.Should().Contain(Days("2026-05-16", "2026-05-16"), "the ended basal needs its day no more");
    }

    /// <summary>A manual sync stores the next basal, after which no scheduled one is led back to the basal before it.</summary>
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task A_basal_that_runs_over_midnight_ends_at_the_next_one_when_a_person_syncs_first(bool ranged, bool glucoseAlone)
    {
        var store = new StoringConnectorPublisher();
        await SyncBasalsAtAsync(store, "2026-05-15T23:50:00", 0, LateBasal, EarlyBasal);
        await SyncBasalsAtAsync(store, "2026-05-16T03:00:00", 0, LateBasal, EarlyBasal);

        await SyncBasalsAtAsync(store, "2026-05-16T06:10:00", 0, new SyncRequest
        {
            From = ranged ? Utc(2026, 5, 16, 0, 0, 0) : Utc(2026, 5, 14, 0, 0, 0),
            To = ranged ? Utc(2026, 5, 16, 6, 10, 0) : null,
            DataTypes = glucoseAlone ? [SyncDataType.Glucose] : [],
        }, [LateBasal, EarlyBasal]);
        await SyncBasalsAtAsync(store, "2026-05-16T07:00:00", 0, LateBasal, EarlyBasal);

        StoredAs<TempBasal>(store, "tandem_basal_9000").Should().NotBeNull();
        StoredAs<TempBasal>(store, "tandem_basal_1000")!.EndTimestamp.Should().Be(Utc(2026, 5, 16, 6, 0, 0));
    }

    [Fact]
    public async Task The_day_a_running_basal_started_on_holds_no_reading_of_today_back_when_it_is_not_answered()
    {
        var store = new StoringConnectorPublisher();
        await SyncBasalsAtAsync(store, "2026-05-15T23:50:00", 0, LateBasal);
        await SyncBasalsAtAsync(store, "2026-05-16T01:00:00", 0, LateBasal);

        await SyncBasalsAtAsync(store, "2026-05-16T03:00:00", 0, request: null, [LateBasal], leavesUnanswered: "startDate=2026-05-15");

        store.Stored.Values.OfType<SensorGlucose>().Max(reading => reading.Timestamp).Should().Be(Utc(2026, 5, 16, 2, 56, 0));
    }

    /// <summary>The run stores the next basal, so the newest stored one no longer leads back to the basal before it.</summary>
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task A_basal_a_run_could_not_end_is_ended_by_the_next_that_can(bool unanswered, bool ranged)
    {
        var store = new StoringConnectorPublisher();
        await SyncBasalsAtAsync(store, "2026-05-15T23:50:00", 0, LateBasal, EarlyBasal);
        await SyncBasalsAtAsync(store, "2026-05-16T03:00:00", 0, LateBasal, EarlyBasal);

        store.FailCorrections = !unanswered;
        var range = ranged ? new SyncRequest { From = Utc(2026, 5, 16, 0, 0, 0), To = Utc(2026, 5, 16, 6, 10, 0) } : null;
        for (var minute = 10; minute < 30; minute += 5)
            await SyncBasalsAtAsync(
                store, $"2026-05-16T06:{minute}:00", 0, range, [LateBasal, EarlyBasal],
                leavesUnanswered: unanswered ? "startDate=2026-05-15" : null, succeeds: unanswered);
        StoredAs<TempBasal>(store, "tandem_basal_9000").Should().NotBeNull();
        StoredAs<TempBasal>(store, "tandem_basal_1000")!.EndTimestamp.Should().Be(Utc(2026, 5, 15, 23, 50, 0));
        store.FailCorrections = false;

        await SyncBasalsAtAsync(store, "2026-05-16T07:00:00", 0, LateBasal, EarlyBasal);

        StoredAs<TempBasal>(store, "tandem_basal_1000")!.EndTimestamp.Should().Be(Utc(2026, 5, 16, 6, 0, 0));
        PumpLogReads(await SyncBasalsAtAsync(store, "2026-05-16T07:30:00", 0, LateBasal, EarlyBasal))
            .Should().ContainSingle("the ended basal needs its day no more");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_basal_a_run_could_not_end_is_kept_in_mind_by_one_that_reads_its_start_alone(bool unanswered)
    {
        var store = new StoringConnectorPublisher();
        string[] basals = [LateBasal, EarlyBasal];
        await SyncBasalsAtAsync(store, "2026-05-15T23:50:00", 0, basals);
        await SyncBasalsAtAsync(store, "2026-05-16T03:00:00", 0, basals);
        store.FailCorrections = !unanswered;
        await SyncBasalsAtAsync(
            store, "2026-05-16T06:10:00", 0, request: null, basals,
            leavesUnanswered: unanswered ? "startDate=2026-05-15" : null, succeeds: unanswered);
        store.FailCorrections = false;

        await SyncBasalsAtAsync(store, "2026-05-16T06:15:00", 0, request: null, basals, leavesUnanswered: "startDate=2026-05-16");
        await SyncBasalsAtAsync(store, "2026-05-16T06:20:00", 0, basals);

        StoredAs<TempBasal>(store, "tandem_basal_1000")!.EndTimestamp.Should().Be(Utc(2026, 5, 16, 6, 0, 0));
    }

    [Fact]
    public async Task A_basal_no_run_could_end_for_a_day_hides_no_later_one()
    {
        var store = new StoringConnectorPublisher();
        string[] basals = [LateBasal, EarlyBasal, Logs.Basal(9100, "2026-05-16T23:00:00"), Logs.Basal(9200, "2026-05-17T05:00:00")];
        await SyncBasalsAtAsync(store, "2026-05-15T23:50:00", 0, basals);
        store.FailCorrections = true;
        await SyncBasalsAtAsync(store, "2026-05-16T06:10:00", 0, request: null, basals, succeeds: false);
        await SyncBasalsAtAsync(store, "2026-05-16T23:30:00", 0, request: null, basals, succeeds: false);
        store.FailCorrections = false;

        await SyncBasalsAtAsync(store, "2026-05-17T05:10:00", 0, basals);

        StoredAs<TempBasal>(store, "tandem_basal_9100")!.EndTimestamp.Should().Be(Utc(2026, 5, 17, 5, 0, 0));
    }

    /// <summary>A pump that logs no basal for days must not have each sync read them all.</summary>
    [Fact]
    public async Task A_basal_that_started_more_than_a_day_ago_leads_no_sync_back()
    {
        var store = new StoringConnectorPublisher();
        await SyncBasalsAtAsync(store, "2026-05-15T23:50:00", 0, LateBasal);
        await SyncBasalsAtAsync(store, "2026-05-16T21:00:00", 0, LateBasal);

        PumpLogReads(await SyncBasalsAtAsync(store, "2026-05-16T21:30:00", 0, LateBasal))
            .Should().SatisfyRespectively(
                before => before.Should().Contain(Days("2026-05-15", "2026-05-15")),
                today => today.Should().Contain(Days("2026-05-16", "2026-05-16")));
        await SyncBasalsAtAsync(store, "2026-05-16T23:00:00", 0, LateBasal);
        PumpLogReads(await SyncBasalsAtAsync(store, "2026-05-16T23:30:00", 0, LateBasal))
            .Should().ContainSingle().Which.Should().Contain(Days("2026-05-16", "2026-05-16"));
    }
}
