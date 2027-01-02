using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Services;

/// <summary>
/// Summer time in New York ends on 1 November 2026 at 06:00 UTC. The person sets the pump back on 3 November at 18:00 on
/// its clock. Until then the pump runs an hour ahead of the zone.
/// </summary>
public partial class TandemE2eSyncTests
{
    private static readonly string SetBack =
        Logs.Event(13, 1030, "2026-11-03T18:00:00", """{"timePrior": 64800000, "timeAfter": 61200000}""");

    private static readonly string[] UpToNovemberThird =
    [
        Logs.Basal(900, "2026-10-31T12:00:00"),
        Logs.Basal(910, "2026-10-31T13:00:00"),
        Logs.Basal(1000, "2026-11-02T10:00:00"),
        Logs.Event(64, 1001, "2026-11-02T12:00:00", """{"bolusId": 7, "bolusType": 1, "correctionBolusIncluded": 0, "carbAmount": 45, "bg": 120, "iob": 0, "carbRatio": 10000}"""),
        Logs.Event(20, 1002, "2026-11-02T12:00:30", """{"completionStatus": 3, "bolusId": 7, "iob": 2, "insulinDelivered": 5, "insulinRequested": 5}"""),
        Logs.Basal(1003, "2026-11-02T12:30:00"),
        Logs.Basal(1010, "2026-11-03T08:00:00"),
    ];

    private static readonly string[] AfterTheSet =
    [
        .. UpToNovemberThird, Logs.Basal(1020, "2026-11-03T12:00:00"), Logs.Basal(1040, "2026-11-03T17:30:00"),
    ];

    private static async Task<Fixture> NewYorkRunAsync(
        StoringConnectorPublisher store, DateTime now, string newest, string[] log, string[]? sets = null, SyncRequest? request = null)
    {
        var fixture = new Fixture(
            PumperUpTo(newest, "2026-10-20T00:00:00"), TandemPumpLogJson.PumpLogs(log, sets ?? []),
            clock: new FakeTimeProvider(new DateTimeOffset(now)), publisher: store, timezoneOffset: 0,
            timeZoneId: "America/New_York");

        (await (request is null ? fixture.RunScheduledAsync() : fixture.RunAsync(request))).Success.Should().BeTrue();
        store.Watermark = now;
        return fixture;
    }

    private static async Task<StoringConnectorPublisher> StoredBeforeTheSetAsync()
    {
        var store = new StoringConnectorPublisher { Watermark = Utc(2026, 10, 31, 12, 0, 0) };
        await NewYorkRunAsync(store, Utc(2026, 11, 3, 14, 0, 0), "2026-11-03T08:00:00", UpToNovemberThird);
        StoredAs<Bolus>(store, "tandem_bolus_7")!.Timestamp.Should().Be(
            Utc(2026, 11, 2, 17, 0, 30), "before the set nothing says that the pump runs an hour ahead");
        return store;
    }

    /// <summary>
    /// The sync that first reads the set moves what earlier syncs stored since the zone moved, and leaves the days the
    /// pump was right. The next sync has nothing left to read again.
    /// </summary>
    [Fact]
    public async Task What_was_stored_before_the_pump_clock_was_set_late_takes_its_true_time()
    {
        var store = await StoredBeforeTheSetAsync();

        await NewYorkRunAsync(store, Utc(2026, 11, 3, 23, 0, 0), "2026-11-03T17:30:00", AfterTheSet, [SetBack]);

        StoredAs<TempBasal>(store, "tandem_basal_1020")!.StartTimestamp.Should().Be(Utc(2026, 11, 3, 16, 0, 0));
        StoredAs<Bolus>(store, "tandem_bolus_7")!.Timestamp.Should().Be(Utc(2026, 11, 2, 16, 0, 30));
        StoredAs<TempBasal>(store, "tandem_basal_1000")!.StartTimestamp.Should().Be(Utc(2026, 11, 2, 14, 0, 0));
        StoredAs<TempBasal>(store, "tandem_basal_900")!.StartTimestamp.Should().Be(Utc(2026, 10, 31, 16, 0, 0));
        store.Stored.Keys.Count(key => key.Type == nameof(Bolus)).Should().Be(1);

        var next = await NewYorkRunAsync(
            store, Utc(2026, 11, 4, 1, 0, 0), "2026-11-03T18:30:00", [.. AfterTheSet, Logs.Basal(1050, "2026-11-03T18:30:00")], [SetBack]);
        PumpLogReads(next).Should().ContainSingle("the set was known to the last sync");
        StoredAs<Bolus>(store, "tandem_bolus_7")!.Timestamp.Should().Be(Utc(2026, 11, 2, 16, 0, 30));
    }

    /// <summary>
    /// A set read before any event after it dates nothing yet, and the sync that reads the first event after it moves the
    /// stored records all the same.
    /// </summary>
    [Fact]
    public async Task A_set_that_no_event_follows_yet_moves_the_stored_records_once_one_does()
    {
        var store = await StoredBeforeTheSetAsync();

        await NewYorkRunAsync(store, Utc(2026, 11, 3, 22, 50, 0), "2026-11-03T18:00:00",
            [.. UpToNovemberThird, Logs.Basal(1020, "2026-11-03T12:00:00"), SetBack], [SetBack]);
        StoredAs<Bolus>(store, "tandem_bolus_7")!.Timestamp.Should().Be(Utc(2026, 11, 2, 17, 0, 30));

        await NewYorkRunAsync(store, Utc(2026, 11, 3, 23, 0, 0), "2026-11-03T18:10:00",
            [.. UpToNovemberThird, Logs.Basal(1020, "2026-11-03T12:00:00"), SetBack, Logs.Basal(1040, "2026-11-03T17:30:00")], [SetBack]);
        StoredAs<Bolus>(store, "tandem_bolus_7")!.Timestamp.Should().Be(Utc(2026, 11, 2, 16, 0, 30));
    }

    /// <summary>A range of days before the set is read with the set, which lies outside it.</summary>
    [Fact]
    public async Task A_range_that_ends_before_the_set_reads_the_time_the_pump_clock_had()
    {
        var store = new StoringConnectorPublisher { Watermark = Utc(2026, 11, 20, 0, 0, 0) };

        await NewYorkRunAsync(store, Utc(2026, 11, 20, 12, 0, 0), "2026-11-20T06:00:00",
            [.. AfterTheSet, Logs.Basal(3000, "2026-11-20T06:00:00")], [SetBack],
            new SyncRequest { From = Utc(2026, 11, 2, 0, 0, 0), To = Utc(2026, 11, 2, 23, 0, 0) });

        StoredAs<Bolus>(store, "tandem_bolus_7")!.Timestamp.Should().Be(Utc(2026, 11, 2, 16, 0, 30));
    }
}
