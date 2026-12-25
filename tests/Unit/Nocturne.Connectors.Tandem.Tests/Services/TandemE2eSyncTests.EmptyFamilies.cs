using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Tandem.Models;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Services;

public partial class TandemE2eSyncTests
{
    private static readonly SyncDataType[] GlucoseAndBoluses = [SyncDataType.Glucose, SyncDataType.Boluses];

    private static string[] BolusLog =>
    [
        BolusOf(1, 1000, "2026-03-05T08:00:00"), BolusOf(2, 1100, "2026-04-05T08:00:00"), BolusOf(3, 1200, "2026-05-19T08:00:00"),
    ];

    private static string BolusOf(int id, long sequenceNumber, string at) =>
        Logs.Event(20, sequenceNumber, at,
            $$"""{"completionStatus": 3, "bolusId": {{id}}, "iob": 2, "insulinDelivered": 1, "insulinRequested": 1}""");

    private static string[] ReadingLog =>
        [.. new[] { "2026-03-05", "2026-04-05", "2026-05-19" }
            .Select((day, i) => Logs.Cgm(1000 + (100 * i), $"{day}T08:00:00", $"{day}T08:00:00", 120))];

    /// <summary>A pump whose log begins in March, of which nothing is stored before the first run.</summary>
    private static Fixture FromNothing(string[] log, SyncDataType[]? only = null, string? leavesUnanswered = null, TimeProvider? clock = null) =>
        new(PumperUpTo("2026-05-20T10:00:00", first: "2026-03-01T00:00:00"), PumpLogsOf(log),
            clock: clock ?? At(5, 20, 15), watermarksFollowPublishes: true, only: only ?? GlucoseAndBoluses,
            leavesUnanswered: leavesUnanswered, nothingStored: true);

    private static async Task<string[]> StartDatesOfNextSyncAsync(Fixture fixture)
    {
        fixture.Requests.Clear();
        (await fixture.RunScheduledAsync()).Success.Should().BeTrue();
        return StartDates(fixture);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_family_the_pump_holds_nothing_of_does_not_lead_a_sync_back_after_a_full_read(bool holdsBoluses)
    {
        var fixture = FromNothing(holdsBoluses ? BolusLog : ReadingLog);

        (await StartDatesOfNextSyncAsync(fixture)).Should().StartWith("2026-03-01");

        (await StartDatesOfNextSyncAsync(fixture)).Should().OnlyContain(day => day.CompareTo("2026-05-18") >= 0);
        (await StartDatesOfNextSyncAsync(fixture)).Should().OnlyContain(day => day.CompareTo("2026-05-18") >= 0);
    }

    [Fact]
    public async Task The_first_reading_of_a_pump_that_gets_a_sensor_later_is_stored()
    {
        var fixture = FromNothing(BolusLog);
        await fixture.RunScheduledAsync();
        await fixture.RunScheduledAsync();

        fixture.ServePumpLogs(PumpLogsOf([.. BolusLog, Logs.Cgm(1300, "2026-05-20T09:00:00", "2026-05-20T09:00:00", 120)]));
        await fixture.RunScheduledAsync();

        fixture.Publisher.SensorGlucoses.Should().ContainSingle();
        fixture.State.Vendor.Should().ContainKey("empty-reads:e2e-device-assignment-id");

        await fixture.RunScheduledAsync();

        fixture.State.Vendor.Should().NotContainKey("empty-reads:e2e-device-assignment-id", "a stored reading is the point now");
    }

    [Fact]
    public async Task A_family_that_is_switched_off_gives_no_start()
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00", first: "2026-03-01T00:00:00"), PumpLogsOf(BolusLog),
            latestEntry: Utc(2026, 3, 10, 0, 0, 0), latestTreatment: Utc(2026, 5, 19, 12, 0, 0),
            clock: At(5, 20, 15), only: [SyncDataType.Boluses]);

        (await StartDatesOfNextSyncAsync(fixture)).Should().StartWith("2026-05-19");
    }

    /// <summary>The time is that of the types that were on, so one switched on later is still read from the start.</summary>
    [Fact]
    public async Task A_type_switched_on_later_is_read_from_the_start_once()
    {
        var fixture = FromNothing([.. BolusLog, Logs.Cgm(900, "2026-03-04T08:00:00", "2026-03-04T08:00:00", 120)], [SyncDataType.Boluses]);
        await fixture.RunScheduledAsync();
        (await StartDatesOfNextSyncAsync(fixture)).Should().NotContain("2026-03-01");

        fixture.SwitchOn(GlucoseAndBoluses);

        (await StartDatesOfNextSyncAsync(fixture)).Should().StartWith("2026-03-01");
        fixture.Publisher.SensorGlucoses.Should().ContainSingle();
    }

    /// <summary>Each type keeps its own time, so a type that was off for a while is read from where it was left.</summary>
    [Fact]
    public async Task A_type_of_an_empty_family_that_was_off_for_a_while_resumes_where_it_was_left()
    {
        var fixture = FromNothing(BolusLog[..2]);
        await fixture.RunScheduledAsync();
        fixture.SwitchOn(SyncDataType.Boluses);
        fixture.ServePumpLogs(PumpLogsOf([.. BolusLog, Logs.Cgm(1150, "2026-04-20T08:00:00", "2026-04-20T08:00:00", 120)]));
        await fixture.RunScheduledAsync();

        fixture.SwitchOn(GlucoseAndBoluses);

        (await StartDatesOfNextSyncAsync(fixture)).Should().StartWith("2026-04-05");
        fixture.Publisher.SensorGlucoses.Should().ContainSingle();
    }

    [Fact]
    public async Task A_full_read_with_an_unanswered_window_is_not_taken_as_read()
    {
        var fixture = FromNothing(BolusLog, leavesUnanswered: "startDate=2026-03-29");
        await fixture.RunScheduledAsync();

        (await StartDatesOfNextSyncAsync(fixture)).Should().StartWith("2026-03-01");
    }

    [Fact]
    public async Task A_full_read_that_was_not_stored_is_not_taken_as_read()
    {
        var fixture = FromNothing(ReadingLog);
        fixture.Publisher.FailGlucoseBefore = DateTime.MaxValue;
        (await fixture.RunScheduledAsync()).Success.Should().BeFalse();
        fixture.Publisher.FailGlucoseBefore = null;

        (await StartDatesOfNextSyncAsync(fixture)).Should().StartWith("2026-03-01");
    }

    [Fact]
    public async Task A_range_is_not_taken_as_a_full_read()
    {
        var fixture = FromNothing(BolusLog);
        await fixture.RunAsync(new SyncRequest { From = Utc(2026, 5, 10, 0, 0, 0), To = SyncedAt });

        (await StartDatesOfNextSyncAsync(fixture)).Should().StartWith("2026-03-01");
    }

    [Fact]
    public async Task A_sync_of_the_profiles_alone_does_not_ask_for_the_log()
    {
        var fixture = FromNothing(BolusLog);

        (await fixture.RunAsync(new SyncRequest { DataTypes = [SyncDataType.Profiles] })).Success.Should().BeTrue();

        PumpLogReads(fixture).Should().BeEmpty();
        fixture.State.Vendor.Should().NotContainKey(PositionKey);
    }

    /// <summary>A range that a person starts leaves no window behind that later syncs do not read.</summary>
    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, "2026-05-20")]
    [InlineData(true, "2026-05-20")]
    public async Task An_unanswered_window_of_a_range_joins_the_owed_history(bool positionStored, string? to)
    {
        var fixture = ThreeWindowFixture("startDate=2026-03", Utc(2026, 5, 19, 0, 0, 0));
        if (positionStored)
            fixture.State.Vendor[PositionKey] = System.Text.Json.JsonSerializer.SerializeToNode(
                new TandemPosition(0, 90000, Utc(2026, 5, 19, 12, 0, 0)))!;

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = Utc(2026, 3, 1, 0, 0, 0),
            To = to is null ? null : SyncedAt,
        });

        result.Success.Should().BeTrue();
        Owed(fixture).Should().NotBeNull();
        Owed(fixture)!.From.Should().Be(Utc(2026, 3, 1, 0, 0, 0));
        Owed(fixture)!.To.Date.Should().BeOnOrAfter(new DateTime(2026, 3, 28)).And.BeBefore(new DateTime(2026, 4, 28));
        result.HistoryToCome.Should().Be(new HistoryStretch(Owed(fixture)!.From, Owed(fixture)!.To));
    }

    [Fact]
    public async Task Later_scheduled_syncs_read_the_unanswered_window_of_a_range()
    {
        var range = ThreeWindowFixture("startDate=2026-03-01", Utc(2026, 5, 19, 0, 0, 0));
        await range.RunAsync(new SyncRequest { From = Utc(2026, 3, 1, 0, 0, 0), To = SyncedAt });
        range.Publisher.SensorGlucoses.Should().NotContain(reading => reading.Timestamp.Month == 3);

        var later = ThreeWindowFixture(null, Utc(2026, 5, 19, 0, 0, 0));
        foreach (var (key, value) in range.State.Vendor)
            later.State.Vendor[key] = value;
        for (var sync = 0; sync < 5 && Owed(later) is not null; sync++)
            await later.RunScheduledAsync();

        Owed(later).Should().BeNull();
        later.Publisher.SensorGlucoses.Should().Contain(reading => reading.Timestamp.Month == 3);
    }

    /// <summary>A day beyond the range that was not answered leaves the records at that edge incomplete.</summary>
    [Fact]
    public async Task An_unanswered_window_beyond_the_range_owes_the_day_at_its_edge()
    {
        // The read goes from 28 February, clamped to the first event, to 29 March: the last day is a window of its own.
        var fixture = ThreeWindowFixture("startDate=2026-03-29", Utc(2026, 5, 19, 0, 0, 0));

        await fixture.RunAsync(new SyncRequest { From = Utc(2026, 3, 1, 0, 0, 0), To = Utc(2026, 3, 28, 0, 0, 0) });

        StartDates(fixture).Should().Contain("2026-03-29");
        Owed(fixture)!.From.Should().Be(Utc(2026, 3, 28, 0, 0, 0));
        Owed(fixture)!.To.Date.Should().Be(new DateTime(2026, 3, 28));
    }

    [Fact]
    public async Task A_range_over_the_owed_window_that_is_answered_closes_it()
    {
        var first = ThreeWindowFixture("startDate=2026-03-01", Utc(2026, 5, 19, 0, 0, 0));
        var range = new SyncRequest { From = Utc(2026, 3, 1, 0, 0, 0), To = Utc(2026, 3, 20, 10, 0, 0) };
        await first.RunAsync(range);
        Owed(first).Should().NotBeNull();

        var again = ThreeWindowFixture(null, Utc(2026, 5, 19, 0, 0, 0));
        foreach (var (key, value) in first.State.Vendor)
            again.State.Vendor[key] = value;
        await again.RunAsync(range);

        Owed(again).Should().BeNull();
    }
}
