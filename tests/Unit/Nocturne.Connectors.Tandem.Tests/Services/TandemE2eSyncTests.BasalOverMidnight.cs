using System.Globalization;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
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
    private static async Task<Fixture> SyncBasalsAtAsync(StoringConnectorPublisher store, string time, int behindUtc, params string[] basals)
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
            clock: new FakeTimeProvider(now.AddHours(behindUtc)), publisher: store, timezoneOffset: -behindUtc, timeZoneId: null);

        (await fixture.RunAsync())!.Success.Should().BeTrue();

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

    /// <summary>A pump that logs no basal for days must not have each sync read them all.</summary>
    [Fact]
    public async Task A_basal_that_started_more_than_a_day_ago_leads_no_sync_back()
    {
        var store = new StoringConnectorPublisher();
        await SyncBasalsAtAsync(store, "2026-05-15T23:50:00", 0, LateBasal);
        await SyncBasalsAtAsync(store, "2026-05-16T21:00:00", 0, LateBasal);

        PumpLogReads(await SyncBasalsAtAsync(store, "2026-05-16T21:30:00", 0, LateBasal))
            .Should().ContainSingle().Which.Should().Contain(Days("2026-05-15", "2026-05-16"));
        await SyncBasalsAtAsync(store, "2026-05-16T23:00:00", 0, LateBasal);
        PumpLogReads(await SyncBasalsAtAsync(store, "2026-05-16T23:30:00", 0, LateBasal))
            .Should().ContainSingle().Which.Should().Contain(Days("2026-05-16", "2026-05-16"));
    }
}
