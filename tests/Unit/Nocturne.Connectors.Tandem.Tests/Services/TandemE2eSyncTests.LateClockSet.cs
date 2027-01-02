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
            PumperUpTo(newest, "2026-06-01T00:00:00"), TandemPumpLogJson.PumpLogs(log, sets ?? []),
            clock: new FakeTimeProvider(new DateTimeOffset(now)), publisher: store, timezoneOffset: 0,
            timeZoneId: "America/New_York");

        (await (request is null ? fixture.RunScheduledAsync() : fixture.RunAsync(request))).Success.Should().BeTrue();
        store.Watermark = now;
        return fixture;
    }

    /// <summary>The stored basals a sync gave another start, since a publish does not write over one.</summary>
    private static List<(string? Id, DateTime Start)> MovedBasals(StoringConnectorPublisher store) =>
        [.. store.Redated.GetValueOrDefault(nameof(TempBasal), []).Cast<TempBasal>().Select(basal => (basal.LegacyId, basal.StartTimestamp))];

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

        var run = await NewYorkRunAsync(store, Utc(2026, 11, 3, 23, 0, 0), "2026-11-03T17:30:00", AfterTheSet, [SetBack]);
        PumpLogReads(run).Select(path => path[(path.IndexOf("startDate=", StringComparison.Ordinal) + 10)..][..10])
            .Should().Equal(["2026-11-03", "2026-10-29"], "the pump was right until 1 November, the day before is read for a set made on it, and a read takes one more");

        StoredAs<TempBasal>(store, "tandem_basal_1020")!.StartTimestamp.Should().Be(Utc(2026, 11, 3, 16, 0, 0));
        StoredAs<Bolus>(store, "tandem_bolus_7")!.Timestamp.Should().Be(Utc(2026, 11, 2, 16, 0, 30));
        MovedBasals(store).Should().Contain(("tandem_basal_1000", Utc(2026, 11, 2, 14, 0, 0)))
            .And.NotContain(moved => moved.Id == "tandem_basal_900", "the pump agreed with the zone on 31 October");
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

        await NewYorkRunAsync(store, Utc(2026, 11, 3, 23, 5, 0), "2026-11-03T18:00:00",
            [.. UpToNovemberThird, Logs.Basal(1020, "2026-11-03T12:00:00"), SetBack], [SetBack]);
        StoredAs<Bolus>(store, "tandem_bolus_7")!.Timestamp.Should().Be(Utc(2026, 11, 2, 17, 0, 30));

        await NewYorkRunAsync(store, Utc(2026, 11, 3, 23, 15, 0), "2026-11-03T18:10:00",
            [.. UpToNovemberThird, Logs.Basal(1020, "2026-11-03T12:00:00"), SetBack, Logs.Basal(1040, "2026-11-03T17:30:00")], [SetBack]);
        StoredAs<Bolus>(store, "tandem_bolus_7")!.Timestamp.Should().Be(Utc(2026, 11, 2, 16, 0, 30));
    }

    /// <summary>A range of days before the set is read with the set, which lies outside what the range asks for.</summary>
    [Fact]
    public async Task A_range_that_ends_before_the_set_reads_the_time_the_pump_clock_had()
    {
        var store = new StoringConnectorPublisher { Watermark = Utc(2026, 12, 20, 0, 0, 0) };

        await NewYorkRunAsync(store, Utc(2026, 12, 20, 12, 0, 0), "2026-12-20T06:00:00",
            [.. UpToNovemberThird, Logs.Basal(3000, "2026-12-20T06:00:00")],
            [Logs.Event(13, 2000, "2026-12-10T18:00:00", """{"timePrior": 64800000, "timeAfter": 61200000}""")],
            new SyncRequest { From = Utc(2026, 11, 2, 0, 0, 0), To = Utc(2026, 11, 2, 23, 0, 0) });

        StoredAs<Bolus>(store, "tandem_bolus_7")!.Timestamp.Should().Be(Utc(2026, 11, 2, 16, 0, 30));
    }

    /// <summary>
    /// A range a person asks for can be the first sync to read the set. It moves the pump's position past the set, so it
    /// leaves the days before for the scheduled sync to read again.
    /// </summary>
    [Fact]
    public async Task A_range_that_reads_the_set_first_leaves_the_days_before_it_to_the_next_sync()
    {
        var store = await StoredBeforeTheSetAsync();
        string[] log = [.. AfterTheSet, Logs.Basal(2000, "2026-11-10T06:00:00")];

        await NewYorkRunAsync(store, Utc(2026, 11, 10, 12, 0, 0), "2026-11-10T06:00:00", log, [SetBack],
            new SyncRequest { From = Utc(2026, 11, 9, 0, 0, 0), To = Utc(2026, 11, 10, 12, 0, 0) });
        await NewYorkRunAsync(store, Utc(2026, 11, 10, 13, 0, 0), "2026-11-10T06:00:00", log, [SetBack]);

        StoredAs<Bolus>(store, "tandem_bolus_7")!.Timestamp.Should().Be(Utc(2026, 11, 2, 16, 0, 30));
    }

    /// <summary>
    /// A pump set two months late has more wrong days than one window holds. The syncs after the set read them one piece
    /// each, every piece with the time the clock had.
    /// </summary>
    [Fact]
    public async Task A_pump_set_two_months_late_is_read_again_piece_by_piece()
    {
        static string Dose(uint sequence, int id, string day) =>
            Logs.Event(20, sequence, $"{day}T12:00:30", $$"""{"completionStatus": 3, "bolusId": {{id}}, "iob": 2, "insulinDelivered": 5, "insulinRequested": 5}""");
        string[] log =
        [
            Dose(1000, 1, "2026-10-30"), Dose(1010, 2, "2026-11-02"), Dose(1020, 3, "2026-12-01"), Dose(1030, 4, "2027-01-04"),
            Logs.Basal(1040, "2027-01-05T08:00:00"),
        ];
        var set = Logs.Event(13, 1050, "2027-01-05T09:00:00", """{"timePrior": 32400000, "timeAfter": 28800000}""");
        var store = new StoringConnectorPublisher { Watermark = Utc(2026, 10, 30, 0, 0, 0) };
        await NewYorkRunAsync(store, Utc(2027, 1, 5, 13, 30, 0), "2027-01-05T08:00:00", log);

        for (var run = 0; run < 5; run++)
            await NewYorkRunAsync(store, Utc(2027, 1, 5, 15 + run, 0, 0), "2027-01-05T09:30:00", [.. log, Logs.Basal(1060, "2027-01-05T09:30:00")], [set]);

        new[] { 1, 2, 3, 4 }.Select(id => StoredAs<Bolus>(store, $"tandem_bolus_{id}")!.Timestamp).Should().Equal(
            Utc(2026, 10, 30, 16, 0, 30), Utc(2026, 11, 2, 16, 0, 30), Utc(2026, 12, 1, 16, 0, 30), Utc(2027, 1, 4, 16, 0, 30));
        store.State.Should().BeOfType<InMemoryConnectorStateStore>().Which.Vendor.Should().NotContainKey(OwedKey);
    }

    /// <summary>
    /// The person travels to Los Angeles and sets the pump for it, which the zone does not know of. Nothing stored before
    /// the day of the set moves, and that day, in UTC the day before the set, is right again after the way home.
    /// </summary>
    [Fact]
    public async Task A_trip_moves_no_record_stored_before_it()
    {
        string[] log =
        [
            Logs.Event(20, 1000, "2026-09-10T12:00:30", """{"completionStatus": 3, "bolusId": 7, "iob": 2, "insulinDelivered": 5, "insulinRequested": 5}"""),
            Logs.Basal(1010, "2026-09-20T08:00:00"),
        ];
        var away = Logs.Event(13, 1020, "2026-09-20T20:30:00", """{"timePrior": 73800000, "timeAfter": 63000000}""");
        var home = Logs.Event(13, 1040, "2026-09-24T17:20:00", """{"timePrior": 62400000, "timeAfter": 73200000}""");
        var store = new StoringConnectorPublisher { Watermark = Utc(2026, 9, 10, 0, 0, 0) };
        await NewYorkRunAsync(store, Utc(2026, 9, 20, 13, 0, 0), "2026-09-20T08:00:00", log);

        string[] during = [.. log, Logs.Basal(1030, "2026-09-20T18:00:00")];
        for (var run = 0; run < 3; run++)
            await NewYorkRunAsync(store, Utc(2026, 9, 21, 2 + run, 0, 0), "2026-09-20T18:00:00", during, [away]);
        StoredAs<Bolus>(store, "tandem_bolus_7")!.Timestamp.Should().Be(Utc(2026, 9, 10, 16, 0, 30));

        for (var run = 0; run < 3; run++)
            await NewYorkRunAsync(store, Utc(2026, 9, 25, 1 + run, 0, 0), "2026-09-24T20:30:00", [.. during, Logs.Basal(1050, "2026-09-24T20:30:00")], [away, home]);
        StoredAs<Bolus>(store, "tandem_bolus_7")!.Timestamp.Should().Be(Utc(2026, 9, 10, 16, 0, 30));
        MovedBasals(store).Last(moved => moved.Id == "tandem_basal_1010").Start.Should().Be(Utc(2026, 9, 20, 12, 0, 0));
        MovedBasals(store).Last(moved => moved.Id == "tandem_basal_1030").Start.Should().Be(Utc(2026, 9, 21, 1, 0, 0));
    }
}
