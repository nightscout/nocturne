using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Models.V4;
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
            fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(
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

    /// <summary>A type of a family without records that is switched on later was not read with the others.</summary>
    [Fact]
    public async Task A_type_switched_on_later_in_a_family_without_records_is_read_from_the_start_once()
    {
        var fixture = FromNothing([.. ReadingLog, BolusOf(1, 900, "2026-03-04T08:00:00")], [SyncDataType.Glucose, SyncDataType.StateSpans]);
        await fixture.RunScheduledAsync();
        (await StartDatesOfNextSyncAsync(fixture)).Should().NotContain("2026-03-01");

        fixture.SwitchOn(SyncDataType.Glucose, SyncDataType.StateSpans, SyncDataType.Boluses);

        (await StartDatesOfNextSyncAsync(fixture)).Should().StartWith("2026-03-01");
        fixture.Publisher.Boluses.Should().ContainSingle();
    }

    [Fact]
    public async Task A_read_that_was_not_stored_is_not_taken_as_read_with_a_position_stored()
    {
        var fixture = FromNothing(ReadingLog);
        fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(new TandemPosition(0, 1200, Utc(2026, 5, 19, 12, 0, 0)))!;
        fixture.Publisher.FailGlucoseBefore = DateTime.MaxValue;
        (await fixture.RunScheduledAsync()).Success.Should().BeFalse();
        fixture.Publisher.FailGlucoseBefore = null;

        (await StartDatesOfNextSyncAsync(fixture)).Should().StartWith("2026-03-01");
    }

    /// <summary>The position leads the scheduled syncs back to the window, and an owed read would only repeat it.</summary>
    [Fact]
    public async Task An_unanswered_window_of_a_scheduled_sync_is_not_owed()
    {
        var fixture = ThreeWindowFixture("startDate=2026-03-29", Utc(2026, 3, 1, 0, 0, 0));

        await fixture.RunScheduledAsync();

        fixture.State.Vendor.Should().ContainKey(PositionKey);
        Owed(fixture).Should().BeNull();
    }

    /// <summary>An owed read moves no stored record, so it cannot finish a re-correction.</summary>
    [Fact]
    public async Task An_unanswered_window_of_a_re_correction_is_not_owed()
    {
        var logger = LoggerAtEveryLevel();
        var fixture = ThreeWindowFixture("startDate=2026-03-29", Utc(2026, 5, 19, 0, 0, 0), logger.Object);

        await fixture.RunAsync(SyncRequest.Recorrection(Utc(2026, 3, 2, 0, 0, 0), SyncedAt));

        Owed(fixture).Should().BeNull();
        VerifyLogged(logger, LogLevel.Warning, "run the range again to read it");
    }

    [Fact]
    public async Task A_range_that_is_answered_with_no_event_owes_nothing()
    {
        var fixture = ThreeWindowFixture(null, Utc(2026, 4, 10, 0, 0, 0));

        await fixture.RunAsync(new SyncRequest { From = Utc(2026, 5, 15, 0, 0, 0), To = Utc(2026, 5, 17, 0, 0, 0) });

        Owed(fixture).Should().BeNull();
    }

    [Fact]
    public async Task An_unanswered_window_of_one_day_is_read_by_the_next_scheduled_sync()
    {
        var fixture = ThreeWindowFixture("startDate=2026-03-29", Utc(2026, 5, 19, 0, 0, 0));
        fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(new TandemPosition(0, 90000, Utc(2026, 5, 19, 0, 0, 0)))!;
        await fixture.RunAsync(new SyncRequest { From = Utc(2026, 3, 1, 0, 0, 0), To = Utc(2026, 3, 28, 0, 0, 0) });

        (await StartDatesOfNextSyncAsync(fixture)).Should().Contain("2026-03-27", "the owed day is read with the day before it");
        Owed(fixture).Should().BeNull();
    }

    /// <summary>A sensor that stopped leaves records, and its last one stays the newest for good.</summary>
    [Fact]
    public async Task A_family_whose_records_ended_months_ago_does_not_lead_a_sync_back_after_a_full_read()
    {
        var fixture = FromNothing([Logs.Cgm(900, "2026-03-04T08:00:00", "2026-03-04T08:00:00", 120), .. BolusLog]);
        await fixture.RunScheduledAsync();

        (await StartDatesOfNextSyncAsync(fixture)).Should().OnlyContain(day => day.CompareTo("2026-05-18") >= 0);
        fixture.Publisher.SensorGlucoses.Should().ContainSingle();
    }

    [Fact]
    public async Task A_type_of_the_same_family_that_was_off_for_a_while_resumes_where_it_was_left()
    {
        var fixture = FromNothing(ReadingLog[..2], [SyncDataType.Glucose, SyncDataType.Boluses, SyncDataType.StateSpans]);
        await fixture.RunScheduledAsync();
        fixture.SwitchOn(SyncDataType.Glucose, SyncDataType.StateSpans);
        fixture.ServePumpLogs(PumpLogsOf([.. ReadingLog, BolusOf(1, 1150, "2026-04-20T08:00:00")]));
        await fixture.RunScheduledAsync();

        fixture.SwitchOn(SyncDataType.Glucose, SyncDataType.Boluses, SyncDataType.StateSpans);

        (await StartDatesOfNextSyncAsync(fixture)).Should().StartWith("2026-04-05");
        fixture.Publisher.Boluses.Should().ContainSingle();
    }

    /// <summary>The types of a family share its newest record, so what one of them stored must not hide that another failed.</summary>
    [Fact]
    public async Task A_first_sync_that_stored_some_types_alone_is_read_from_its_start_again()
    {
        var fixture = FromNothing([StartExercise(990, "2026-03-04T08:00:00"), StopExercise(991, "2026-03-04T09:00:00"), .. BolusLog],
            [SyncDataType.Boluses, SyncDataType.StateSpans]);
        fixture.Publisher.FailStateSpans = true;
        (await fixture.RunScheduledAsync()).Success.Should().BeFalse();
        fixture.Publisher.Boluses.Should().NotBeEmpty();
        fixture.Publisher.FailStateSpans = false;

        (await StartDatesOfNextSyncAsync(fixture)).Should().StartWith("2026-03-01");
        fixture.Publisher.StateSpans.Should().NotBeEmpty();
    }

    /// <summary>A sync that stops between two publishes leaves the same behind as one whose publish failed.</summary>
    [Fact]
    public async Task A_first_sync_holds_its_start_before_it_stores_anything()
    {
        var fixture = FromNothing(BolusLog);
        TandemPosition? held = null;
        fixture.Publisher.BeforeBoluses = () => held = fixture.State.Vendor[PositionKey].Deserialize<TandemPosition>();

        await fixture.RunScheduledAsync();

        held!.At.Date.Should().Be(new DateTime(2026, 3, 1));
    }

    /// <summary>The position lies past a window that only a type switched on later leads the sync back to.</summary>
    [Fact]
    public async Task An_unanswered_window_before_the_position_of_a_scheduled_sync_moves_the_position_back_to_it()
    {
        var fixture = FromNothing(ReadingLog, leavesUnanswered: "startDate=2026-03-29");
        fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(new TandemPosition(0, 1200, Utc(2026, 5, 19, 12, 0, 0)))!;

        await fixture.RunScheduledAsync();

        PositionOf(fixture)!.At.Should().Be(Utc(2026, 3, 29, 0, 0, 0));
        (await StartDatesOfNextSyncAsync(fixture)).Should().Contain("2026-03-29");
        fixture.AnswerEveryWindow();
        await fixture.RunScheduledAsync();

        (await StartDatesOfNextSyncAsync(fixture)).Should().StartWith("2026-05-19", "the window was read");
    }

    /// <summary>The day after a window given up bounds the start only until every type was read past it.</summary>
    [Fact]
    public async Task A_window_given_up_does_not_hide_the_history_of_a_type_switched_on_later()
    {
        var fixture = FromNothing([Logs.Cgm(900, "2026-03-04T08:00:00", "2026-03-04T08:00:00", 120), .. BolusLog], [SyncDataType.Boluses]);
        fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(
            new TandemPosition(0, 1100, Utc(2026, 4, 5, 12, 0, 0), NotBefore: Utc(2026, 4, 1, 0, 0, 0)))!;
        await fixture.RunScheduledAsync();

        fixture.SwitchOn(GlucoseAndBoluses);
        await fixture.RunScheduledAsync();

        fixture.Publisher.SensorGlucoses.Should().ContainSingle();
    }

    /// <summary>The position lies past what the types switched on later still need, so it cannot lead a sync back.</summary>
    [Fact]
    public async Task Types_switched_on_later_that_were_stored_in_part_are_read_again()
    {
        var fixture = FromNothing(
            [StartExercise(990, "2026-03-04T08:00:00"), StopExercise(991, "2026-03-04T09:00:00"), .. BolusLog, .. ReadingLog[2..]],
            [SyncDataType.Glucose]);
        await fixture.RunScheduledAsync();
        fixture.SwitchOn(SyncDataType.Glucose, SyncDataType.Boluses, SyncDataType.StateSpans);
        fixture.Publisher.FailStateSpans = true;
        (await fixture.RunScheduledAsync()).Success.Should().BeFalse();
        fixture.Publisher.FailStateSpans = false;

        for (var sync = 0; sync < 8; sync++)
            await fixture.RunScheduledAsync();

        fixture.Publisher.StateSpans.Should().NotBeEmpty();
        (await StartDatesOfNextSyncAsync(fixture)).Should().StartWith("2026-05-19", "the start is let go once every type is stored");
    }

    [Fact]
    public async Task Types_switched_on_later_that_were_stored_in_full_leave_nothing_owed()
    {
        var fixture = FromNothing([.. BolusLog[..2], .. ReadingLog[2..]], [SyncDataType.Glucose]);
        await fixture.RunScheduledAsync();
        fixture.SwitchOn(GlucoseAndBoluses);

        var result = await fixture.RunScheduledAsync();

        fixture.Publisher.Boluses.Should().HaveCount(2);
        result.HistoryToCome.Should().BeNull();
        Owed(fixture).Should().BeNull();
    }

    /// <summary>A sibling that stayed on moves the family's newest record past what this type still needs.</summary>
    [Fact]
    public async Task A_type_that_was_off_while_another_of_its_family_stored_records_resumes_where_it_was_left()
    {
        SyncDataType[] both = [SyncDataType.Boluses, SyncDataType.CarbIntake];
        var fixture = FromNothing(BolusLog[..1], both);
        await fixture.RunScheduledAsync();
        fixture.SwitchOn(SyncDataType.CarbIntake);
        fixture.ServePumpLogs(PumpLogsOf(BolusLog));
        fixture.Publisher.CarbIntakes.Add(new CarbIntake { Timestamp = Utc(2026, 5, 19, 12, 0, 0) });
        await fixture.RunScheduledAsync();

        fixture.SwitchOn(both);
        await fixture.RunScheduledAsync();

        fixture.Publisher.Boluses.Select(bolus => bolus.Timestamp).Distinct().Should().HaveCount(3);
    }

    [Fact]
    public async Task Profiles_that_are_not_stored_do_not_hold_the_log_back()
    {
        var fixture = new Fixture(PumperWithSettings(basalRate: 1000));
        fixture.Publisher.FailProfiles = true;

        (await fixture.RunScheduledAsync()).Success.Should().BeFalse();

        PositionOf(fixture)!.SequenceNumber.Should().BePositive();
    }

    /// <summary>Such a run is not scheduled, and what it stores moves the newest records past the types it did not store.</summary>
    [Fact]
    public async Task A_manual_sync_with_no_end_holds_what_it_did_not_store()
    {
        var fixture = FromNothing(
            [StartExercise(990, "2026-03-04T08:00:00"), StopExercise(991, "2026-03-04T09:00:00"), .. BolusLog, .. ReadingLog[2..]],
            [SyncDataType.Glucose]);
        await fixture.RunScheduledAsync();
        fixture.SwitchOn(SyncDataType.Glucose, SyncDataType.Boluses, SyncDataType.StateSpans);
        fixture.Publisher.FailStateSpans = true;
        (await fixture.RunAsync(new SyncRequest { From = Utc(2026, 5, 1, 0, 0, 0) })).Success.Should().BeFalse();
        fixture.Publisher.FailStateSpans = false;

        await fixture.RunScheduledAsync();

        fixture.Publisher.StateSpans.Should().NotBeEmpty();
    }

    [Fact]
    public async Task A_manual_sync_from_before_the_resume_point_holds_at_that_point()
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00", first: "2026-03-01T00:00:00"), PumpLogsOf(ReadingLog),
            latestEntry: Utc(2026, 5, 1, 0, 5, 0), latestTreatment: Utc(2026, 5, 1, 0, 5, 0), clock: At(5, 20, 15));
        fixture.Publisher.FailGlucoseBefore = DateTime.MaxValue;

        (await fixture.RunAsync(new SyncRequest { From = Utc(2026, 3, 2, 0, 0, 0) })).Success.Should().BeFalse();

        PositionOf(fixture).At.Should().Be(Utc(2026, 5, 1, 0, 0, 0));
    }

    /// <summary>The pump is at UTC-4, and its evening has the date of the next day in UTC.</summary>
    [Fact]
    public async Task An_event_of_the_evening_on_the_pump_is_stored_after_a_sync_in_that_evening()
    {
        var clock = new Microsoft.Extensions.Time.Testing.FakeTimeProvider(new DateTimeOffset(2026, 5, 20, 0, 15, 0, TimeSpan.Zero));
        var first = BolusOf(1, 1000, "2026-05-19T20:10:00");
        var evening = BolusOf(2, 1010, "2026-05-19T20:30:00");
        var fixture = FromNothing([first], [SyncDataType.Boluses], clock: clock);
        await fixture.RunScheduledAsync();

        clock.Advance(TimeSpan.FromHours(6));
        fixture.ServePumpLogs(PumpLogsOf(first, evening, BolusOf(3, 1020, "2026-05-20T01:00:00")));
        await fixture.RunScheduledAsync();

        fixture.Publisher.Boluses.Select(bolus => bolus.Timestamp).Should().Contain(Utc(2026, 5, 20, 0, 30, 0));
    }
}
