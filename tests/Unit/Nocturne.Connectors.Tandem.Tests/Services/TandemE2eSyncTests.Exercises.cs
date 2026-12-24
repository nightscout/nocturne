using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Time.Testing;
using Nocturne.Connectors.Core.Interfaces;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Connectors.Tandem.Services;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Services;

/// <summary>
/// An exercise is one row from its start to its end, however the syncs that read it fall: the times
/// below are the pump's own, four hours behind UTC.
/// </summary>
public partial class TandemE2eSyncTests
{
    private const string ReadAgainKey = "exercise-read-again:e2e-device-assignment-id";

    private static string UserMode(long sequenceNumber, string pumpDateTime, int action, int current, int previous) =>
        Logs.Event(229, sequenceNumber, pumpDateTime,
            $$"""{"currentUserMode": {{current}}, "previousUserMode": {{previous}}, "requestedAction": {{action}}, "spareA3": 0, "sleepStartedByGui": 0, "activeSleepSchedule": [0], "spareB6": 0, "exerciseStoppedByTimer": 0, "exerciseChoice": 0, "exerciseTime": 0, "eatingSoonStoppedByTimer": 0}""");

    private static string StartExercise(long sequenceNumber, string pumpDateTime) => UserMode(sequenceNumber, pumpDateTime, 3, 2, 0);

    private static string StopExercise(long sequenceNumber, string pumpDateTime) => UserMode(sequenceNumber, pumpDateTime, 4, 0, 2);

    private static string PumpLogsOf(params string[] events) => TandemPumpLogJson.PumpLogs(events, []);

    private static string PumperUpTo(string newest, string first = "2026-05-14T00:00:00") =>
        TandemPumpLogJson.Pumper("e2e-device-assignment-id", newest, first, newest);

    /// <summary>The pump ran an hour ahead of its zone until it was set back at 23:30 on its clock that day.</summary>
    private static string SetBackAt(long sequenceNumber, string day) =>
        Logs.Event(13, sequenceNumber, $"{day}T23:30:00", """{"timePrior": 84600000, "timeAfter": 81000000}""");

    private static DateTime UtcOn(string day, int hour) =>
        DateTime.SpecifyKind(DateTime.Parse($"{day}T{hour:00}:00:00", CultureInfo.InvariantCulture), DateTimeKind.Utc);

    private static FakeTimeProvider At(int month, int day, int hour, int minute = 0) =>
        new(new DateTimeOffset(2026, month, day, hour, minute, 0, TimeSpan.Zero));

    private static List<StateSpan> StoredExercises(StoringConnectorPublisher store) =>
        [.. store.Stored.Where(row => row.Key.Type == nameof(StateSpan)).Select(row => (StateSpan)row.Value)];

    private static Dictionary<string, JsonNode> VendorOf(StoringConnectorPublisher store) =>
        ((InMemoryConnectorStateStore)store.State).Vendor;

    private static List<string> PumpLogReads(Fixture fixture) =>
        [.. fixture.Requests.Where(r => r.Path.Contains("/pump-logs/")).Select(r => r.Path)];

    /// <summary>
    /// The position a run that read an exercise's start and not up to the pump's newest event stores:
    /// it holds the exercise running and publishes no row of it.
    /// </summary>
    private static void SeedRunningExercisePosition(StoringConnectorPublisher store) =>
        VendorOf(store)[PositionKey] = JsonSerializer.SerializeToNode(new TandemPosition(
            0, 1150, Utc(2026, 5, 16, 4, 30, 0), [new TandemRunningExercise("tandem_usermode_1100", Utc(2026, 5, 16, 0, 0, 0))]))!;

    private static TandemExerciseReadAfter ReadAfter(DateTime start, int sequenceNumber) =>
        new(start, $"tandem_usermode_{sequenceNumber}");

    /// <summary>The query of a read that asks the pump log for user-mode events alone.</summary>
    private const string UserModeOnly = "eventCodes=229";

    private static string Days(string from, string through) =>
        $"startDate={from}T00%3A00%3A00Z&endDate={through}T23%3A59%3A59Z";

    [Fact]
    public async Task An_exercise_stopped_on_its_start_day_is_one_row_after_a_sync_during_it_and_one_after()
    {
        var store = new StoringConnectorPublisher();
        string[] before =
        [
            Logs.Basal(1000, "2026-05-15T08:00:00"),
            StartExercise(1100, "2026-05-15T10:00:00"),
            Logs.Basal(1150, "2026-05-15T13:00:00"),
        ];
        string[] after = [StopExercise(1300, "2026-05-15T18:00:00"), Logs.Basal(1350, "2026-05-15T18:30:00")];

        (await new Fixture(PumperUpTo("2026-05-15T13:00:00"), PumpLogsOf(before), clock: At(5, 15, 17, 30), publisher: store)
            .RunAsync()).Success.Should().BeTrue();

        StoredExercises(store).Should().ContainSingle().Which.EndTimestamp.Should().BeNull();

        store.Watermark = Utc(2026, 5, 15, 17, 0, 0);
        (await new Fixture(PumperUpTo("2026-05-15T18:30:00"), PumpLogsOf([.. before, .. after]), clock: At(5, 15, 23), publisher: store)
            .RunAsync()).Success.Should().BeTrue();

        var exercise = StoredExercises(store).Should().ContainSingle().Subject;
        exercise.OriginalId.Should().Be("tandem_usermode_1100");
        exercise.StartTimestamp.Should().Be(Utc(2026, 5, 15, 14, 0, 0));
        exercise.EndTimestamp.Should().Be(Utc(2026, 5, 15, 22, 0, 0));
    }

    [Fact]
    public async Task An_exercise_stopped_on_the_next_day_is_one_row_after_a_sync_during_it_and_one_after()
    {
        var store = new StoringConnectorPublisher();
        string[] before =
        [
            Logs.Basal(1000, "2026-05-15T08:00:00"),
            StartExercise(1100, "2026-05-15T10:00:00"),
            Logs.Basal(1150, "2026-05-15T22:30:00"),
        ];
        string[] after = [StopExercise(1300, "2026-05-16T09:30:00"), Logs.Basal(1350, "2026-05-16T09:40:00")];

        (await new Fixture(PumperUpTo("2026-05-15T22:30:00"), PumpLogsOf(before), clock: At(5, 16, 3), publisher: store)
            .RunAsync()).Success.Should().BeTrue();

        VendorOf(store)[PositionKey].Deserialize<TandemPosition>().Should().Be(new TandemPosition(
            0, 1150, Utc(2026, 5, 16, 2, 30, 0), [new TandemRunningExercise("tandem_usermode_1100", Utc(2026, 5, 15, 14, 0, 0))]));

        store.Watermark = Utc(2026, 5, 16, 2, 30, 0);
        var during = new Fixture(PumperUpTo("2026-05-16T09:40:00"), PumpLogsOf([.. before, .. after]), clock: At(5, 16, 13, 45), publisher: store);
        (await during.RunAsync()).Success.Should().BeTrue();

        var exercise = StoredExercises(store).Should().ContainSingle().Subject;
        exercise.OriginalId.Should().Be("tandem_usermode_1100");
        exercise.EndTimestamp.Should().Be(Utc(2026, 5, 16, 13, 30, 0));
        PumpLogReads(during).Should().SatisfyRespectively(
            main => main.Should().Contain("startDate=2026-05-16T00%3A00%3A00Z"),
            held => held.Should().Contain(Days("2026-05-15", "2026-05-15")).And.EndWith(UserModeOnly));
        VendorOf(store)[PositionKey].Deserialize<TandemPosition>()
            .Should().Be(new TandemPosition(0, 1350, Utc(2026, 5, 16, 13, 40, 0)));
    }

    [Fact]
    public async Task A_day_after_a_running_exercise_started_the_sync_no_longer_reads_its_start()
    {
        var store = new StoringConnectorPublisher();
        string[] before = [StartExercise(1100, "2026-05-15T10:00:00"), Logs.Basal(1150, "2026-05-15T22:30:00")];
        string[] after = [StopExercise(1300, "2026-05-16T09:30:00"), Logs.Basal(1350, "2026-05-16T10:20:00")];

        await new Fixture(PumperUpTo("2026-05-15T22:30:00"), PumpLogsOf(before), clock: At(5, 16, 3), publisher: store).RunAsync();
        store.Watermark = Utc(2026, 5, 16, 2, 30, 0);
        var late = new Fixture(PumperUpTo("2026-05-16T10:20:00"), PumpLogsOf([.. before, .. after]), clock: At(5, 16, 14, 30), publisher: store);
        (await late.RunAsync()).Success.Should().BeTrue();

        PumpLogReads(late).Should().ContainSingle().Which.Should().Contain("startDate=2026-05-16T00%3A00%3A00Z");
        StoredExercises(store).Should().ContainSingle().Which.EndTimestamp.Should().BeNull();
        VendorOf(store)[PositionKey].Deserialize<TandemPosition>()
            .Should().Be(new TandemPosition(0, 1350, Utc(2026, 5, 16, 14, 20, 0)));
    }

    /// <summary>
    /// The position names the exercise the last run read running, so its start is read again across
    /// midnight even when no row of it is stored: the start read again and the stop of the run's own read
    /// make one finished row under the start's id, and the days read again reach no other record.
    /// </summary>
    [Fact]
    public async Task The_exercise_the_position_holds_running_is_read_from_its_start_with_no_row_stored()
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-16T09:40:00"),
            PumpLogsOf(
                Logs.Basal(1000, "2026-05-15T08:00:00"),
                StartExercise(1100, "2026-05-15T10:00:00"),
                Logs.Cgm(1120, "2026-05-15T21:00:00", "2026-05-15T21:00:00", 120),
                Logs.Basal(1150, "2026-05-15T22:30:00"),
                StopExercise(1300, "2026-05-16T09:30:00"),
                Logs.Basal(1350, "2026-05-16T09:40:00")),
            latestEntry: Utc(2026, 5, 16, 2, 30, 0),
            latestTreatment: Utc(2026, 5, 16, 2, 30, 0),
            clock: At(5, 16, 13, 45));
        fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(new TandemPosition(
            0, 1150, Utc(2026, 5, 16, 2, 30, 0), [new TandemRunningExercise("tandem_usermode_1100", Utc(2026, 5, 15, 14, 0, 0))]))!;

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Publisher.OpenStateSpanReads.Should().Equal(StateSpanCategory.Exercise);
        var exercise = fixture.Publisher.StateSpans.Should().ContainSingle().Subject;
        exercise.OriginalId.Should().Be("tandem_usermode_1100");
        exercise.StartTimestamp.Should().Be(Utc(2026, 5, 15, 14, 0, 0));
        exercise.EndTimestamp.Should().Be(Utc(2026, 5, 16, 13, 30, 0));
        fixture.Publisher.TempBasalBatches.SelectMany(batch => batch).Select(span => span.LegacyId)
            .Should().NotContain(["tandem_basal_1000", "tandem_basal_1150"]);
        fixture.Publisher.SensorGlucoses.Should().BeEmpty();
        fixture.State.Vendor[PositionKey].Deserialize<TandemPosition>()
            .Should().Be(new TandemPosition(0, 1350, Utc(2026, 5, 16, 13, 40, 0)));
    }

    [Fact]
    public async Task A_bounded_run_that_reads_a_start_without_its_stop_leaves_the_stored_exercise_as_it_is()
    {
        var store = new StoringConnectorPublisher();
        var fixture = new Fixture(
            PumperUpTo("2026-05-17T10:00:00"),
            PumpLogsOf(
                Logs.Basal(1000, "2026-05-14T08:00:00"),
                StartExercise(1100, "2026-05-15T10:00:00"),
                StopExercise(1300, "2026-05-17T09:30:00"),
                Logs.Basal(1400, "2026-05-17T10:00:00")),
            clock: At(5, 18, 0),
            publisher: store);
        (await fixture.RunAsync()).Success.Should().BeTrue();
        var offered = store.Offered[nameof(StateSpan)];

        (await fixture.RunAsync(new SyncRequest
        {
            From = Utc(2026, 5, 14, 0, 0, 0),
            To = Utc(2026, 5, 15, 0, 0, 0),
            DataTypes = [SyncDataType.StateSpans],
        })).Success.Should().BeTrue();

        store.Offered[nameof(StateSpan)].Should().Be(offered);
        StoredExercises(store).Should().ContainSingle().Which.EndTimestamp.Should().Be(Utc(2026, 5, 17, 13, 30, 0));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task An_ordinary_sync_publishes_a_running_exercise_only_when_every_window_was_answered(bool windowUnanswered)
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-15T13:00:00", first: "2026-04-01T00:00:00"),
            PumpLogsOf(
                Logs.Basal(1000, "2026-04-02T08:00:00"),
                StartExercise(1100, "2026-05-15T10:00:00"),
                Logs.Basal(1150, "2026-05-15T13:00:00")),
            latestEntry: Utc(2026, 4, 1, 0, 0, 0),
            latestTreatment: Utc(2026, 4, 1, 0, 0, 0),
            clock: At(5, 15, 18),
            leavesUnanswered: windowUnanswered ? "startDate=2026-04-01" : null);

        await fixture.RunAsync();

        PumpLogReads(fixture).Should().HaveCount(2);
        fixture.Publisher.StateSpans.Select(span => span.OriginalId)
            .Should().Equal(windowUnanswered ? [] : ["tandem_usermode_1100"]);
    }

    /// <summary>
    /// The exercises stored open before an exercise was named by its start alone are read again once,
    /// from the day before each start, and each one a stop or the next start ends is published closed.
    /// The days read again reach no other record and do not move the position.
    /// </summary>
    [Fact]
    public async Task The_exercises_stored_open_are_read_again_once_and_closed_by_a_stop_or_the_next_start()
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00"),
            PumpLogsOf(
                Logs.Basal(1000, "2026-05-15T09:00:00"),
                Logs.Cgm(1010, "2026-05-15T09:05:00", "2026-05-15T09:05:00", 120),
                StartExercise(1100, "2026-05-15T10:00:00"),
                StartExercise(1200, "2026-05-15T12:00:00"),
                StopExercise(1250, "2026-05-15T13:00:00"),
                StartExercise(1500, "2026-05-17T10:00:00"),
                StopExercise(1600, "2026-05-17T11:00:00"),
                Logs.Basal(2000, "2026-05-20T09:00:00")),
            latestEntry: Utc(2026, 5, 20, 12, 0, 0),
            latestTreatment: Utc(2026, 5, 20, 12, 0, 0),
            clock: At(5, 20, 15));
        fixture.Publisher.OpenStateSpans["tandem_usermode_1100"] = Utc(2026, 5, 15, 14, 0, 0);
        fixture.Publisher.OpenStateSpans["tandem_usermode_1500"] = Utc(2026, 5, 17, 14, 0, 0);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Publisher.StateSpans.Select(span => (span.OriginalId, span.EndTimestamp)).Should().BeEquivalentTo(
        [
            ("tandem_usermode_1100", (DateTime?)Utc(2026, 5, 15, 16, 0, 0)),
            ("tandem_usermode_1500", (DateTime?)Utc(2026, 5, 17, 15, 0, 0)),
        ]);
        PumpLogReads(fixture).Should().SatisfyRespectively(
            main => main.Should().Contain(Days("2026-05-20", "2026-05-20")),
            again => again.Should().Contain(Days("2026-05-14", "2026-05-20")).And.EndWith(UserModeOnly));
        fixture.Publisher.TempBasalBatches.SelectMany(batch => batch).Select(span => span.LegacyId)
            .Should().NotContain("tandem_basal_1000");
        fixture.Publisher.SensorGlucoses.Should().BeEmpty();
        fixture.State.Vendor[PositionKey].Deserialize<TandemPosition>()
            .Should().Be(new TandemPosition(0, 2000, Utc(2026, 5, 20, 13, 0, 0)));
        fixture.State.Vendor[ReadAgainKey].Deserialize<TandemExerciseReadAgain>()
            .Should().Be(new TandemExerciseReadAgain(true, ReadAfter(Utc(2026, 5, 17, 14, 0, 0), 1500)));

        (await fixture.RunAsync()).Success.Should().BeTrue();

        PumpLogReads(fixture).Should().HaveCount(3);
        fixture.Publisher.StateSpans.Should().HaveCount(2);
    }

    [Fact]
    public async Task An_open_exercise_whose_start_the_sync_read_itself_is_not_read_again()
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00"),
            PumpLogsOf(
                StartExercise(1100, "2026-05-15T10:00:00"),
                StopExercise(1200, "2026-05-16T11:00:00"),
                Logs.Basal(2000, "2026-05-20T09:00:00")),
            latestEntry: Utc(2026, 5, 15, 12, 0, 0),
            latestTreatment: Utc(2026, 5, 15, 12, 0, 0),
            clock: At(5, 20, 15));
        fixture.Publisher.OpenStateSpans["tandem_usermode_1100"] = Utc(2026, 5, 15, 14, 0, 0);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        PumpLogReads(fixture).Should().ContainSingle().Which.Should().Contain(Days("2026-05-15", "2026-05-20"));
        fixture.Publisher.StateSpans.Should().ContainSingle().Which.EndTimestamp.Should().Be(Utc(2026, 5, 16, 15, 0, 0));
        fixture.State.Vendor[ReadAgainKey].Deserialize<TandemExerciseReadAgain>()
            .Should().Be(new TandemExerciseReadAgain(true, ReadAfter(Utc(2026, 5, 15, 14, 0, 0), 1100)));
    }

    [Fact]
    public async Task An_exercise_the_log_holds_no_end_for_stays_open_and_only_rows_of_the_pump_within_its_log_are_read()
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00", first: "2026-05-10T00:00:00"),
            PumpLogsOf(
                Logs.Basal(1000, "2026-05-10T08:00:00"),
                StartExercise(1010, "2026-05-10T09:00:00"),
                StopExercise(1020, "2026-05-10T09:30:00"),
                StartExercise(1100, "2026-05-15T10:00:00"),
                Logs.Basal(2000, "2026-05-20T09:00:00")),
            latestEntry: Utc(2026, 5, 20, 12, 0, 0),
            latestTreatment: Utc(2026, 5, 20, 12, 0, 0),
            clock: At(5, 20, 15));
        fixture.Publisher.OpenStateSpans["tandem_usermode_900"] = Utc(2026, 5, 1, 14, 0, 0);
        fixture.Publisher.OpenStateSpans["tandem_usermode_1010"] = Utc(2026, 5, 10, 13, 0, 0);
        fixture.Publisher.OpenStateSpans["tandem_usermode_1100"] = Utc(2026, 5, 15, 14, 0, 0);
        fixture.Publisher.OpenStateSpans["tandem_usermode_2222222.1050"] = Utc(2026, 5, 12, 14, 0, 0);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Publisher.StateSpans.Select(span => (span.OriginalId, span.EndTimestamp))
            .Should().Equal(("tandem_usermode_1010", (DateTime?)Utc(2026, 5, 10, 13, 30, 0)));
        PumpLogReads(fixture).Should().SatisfyRespectively(
            main => main.Should().Contain(Days("2026-05-20", "2026-05-20")),
            again => again.Should().Contain(Days("2026-05-10", "2026-05-20")));
        fixture.State.Vendor[ReadAgainKey].Deserialize<TandemExerciseReadAgain>()
            .Should().Be(new TandemExerciseReadAgain(true, ReadAfter(Utc(2026, 5, 15, 14, 0, 0), 1100)));
    }

    /// <summary>
    /// A sync asks for a few windows at most and the next goes on from the last exercise it settled,
    /// starting a new stretch after a gap of days with no exercise.
    /// </summary>
    [Fact]
    public async Task The_read_again_asks_for_a_few_windows_a_sync_and_the_next_sync_goes_on()
    {
        string[] starts = ["2025-12-01", "2026-01-15", "2026-03-01", "2026-04-10", "2026-05-18"];
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00", first: "2025-11-01T00:00:00"),
            PumpLogsOf([
                .. starts.SelectMany((day, i) => new[]
                {
                    StartExercise(1000 + (i * 10), $"{day}T10:00:00"),
                    StopExercise(1001 + (i * 10), $"{day}T11:00:00"),
                }),
                Logs.Basal(2000, "2026-05-20T09:00:00"),
            ]),
            latestEntry: Utc(2026, 5, 20, 12, 0, 0),
            latestTreatment: Utc(2026, 5, 20, 12, 0, 0),
            clock: At(5, 20, 15));
        for (var i = 0; i < starts.Length; i++)
            fixture.Publisher.OpenStateSpans[$"tandem_usermode_{1000 + (i * 10)}"] = UtcOn(starts[i], 14);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        PumpLogReads(fixture).Skip(1).Should().SatisfyRespectively(
            a => a.Should().Contain(Days("2025-11-30", "2025-12-27")),
            b => b.Should().Contain(Days("2026-01-14", "2026-02-10")),
            c => c.Should().Contain(Days("2026-02-28", "2026-03-27")),
            d => d.Should().Contain(Days("2026-04-09", "2026-05-06")));
        fixture.Publisher.StateSpans.Select(span => span.OriginalId).Should().Equal(
            "tandem_usermode_1000", "tandem_usermode_1010", "tandem_usermode_1020", "tandem_usermode_1030");
        fixture.Publisher.StateSpans.Should().OnlyContain(span => span.EndTimestamp == span.StartTimestamp.AddHours(1));
        fixture.State.Vendor[ReadAgainKey].Deserialize<TandemExerciseReadAgain>()
            .Should().Be(new TandemExerciseReadAgain(false, ReadAfter(Utc(2026, 4, 10, 14, 0, 0), 1030)));

        (await fixture.RunAsync()).Success.Should().BeTrue();

        PumpLogReads(fixture).Skip(6).Should().ContainSingle().Which.Should().Contain(Days("2026-05-17", "2026-05-20"));
        fixture.Publisher.StateSpans.Select(span => span.OriginalId).Should().EndWith("tandem_usermode_1040").And.HaveCount(5);
        fixture.State.Vendor[ReadAgainKey].Deserialize<TandemExerciseReadAgain>()
            .Should().Be(new TandemExerciseReadAgain(true, ReadAfter(Utc(2026, 5, 18, 14, 0, 0), 1040)));

        await fixture.RunAsync();

        PumpLogReads(fixture).Should().HaveCount(8);
    }

    /// <summary>
    /// An exercise whose read runs out of windows before its stop is read on by the next sync, which reads its
    /// start's days again and goes on from the day after the last one read.
    /// </summary>
    [Fact]
    public async Task An_exercise_whose_stop_lies_past_the_windows_of_one_sync_is_closed_by_the_next()
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00", first: "2025-11-01T00:00:00"),
            PumpLogsOf(
                StartExercise(1000, "2025-12-01T10:00:00"),
                StopExercise(1001, "2026-04-20T10:00:00"),
                StartExercise(1100, "2026-05-15T10:00:00"),
                StopExercise(1101, "2026-05-15T11:00:00"),
                Logs.Basal(2000, "2026-05-20T09:00:00")),
            latestEntry: Utc(2026, 5, 20, 12, 0, 0),
            latestTreatment: Utc(2026, 5, 20, 12, 0, 0),
            clock: At(5, 20, 15));
        fixture.Publisher.OpenStateSpans["tandem_usermode_1000"] = UtcOn("2025-12-01", 14);
        fixture.Publisher.OpenStateSpans["tandem_usermode_1100"] = UtcOn("2026-05-15", 14);

        await fixture.RunAsync();

        PumpLogReads(fixture).Skip(1).Should().SatisfyRespectively(
            a => a.Should().Contain(Days("2025-11-30", "2025-12-27")),
            b => b.Should().Contain(Days("2025-12-28", "2026-01-24")),
            c => c.Should().Contain(Days("2026-01-25", "2026-02-21")),
            d => d.Should().Contain(Days("2026-02-22", "2026-03-21")));
        fixture.Publisher.StateSpans.Should().BeEmpty();
        fixture.State.Vendor[ReadAgainKey].Deserialize<TandemExerciseReadAgain>().Should().Be(
            new TandemExerciseReadAgain(false, null, new TandemExerciseReadOn("tandem_usermode_1000", UtcOn("2026-03-21", 0))));

        await fixture.RunAsync();

        PumpLogReads(fixture).Skip(6).Should().SatisfyRespectively(
            a => a.Should().Contain(Days("2025-11-30", "2025-12-01")),
            b => b.Should().Contain(Days("2026-03-22", "2026-04-18")),
            c => c.Should().Contain(Days("2026-04-19", "2026-05-16")));
        fixture.Publisher.StateSpans.Select(span => (span.OriginalId, span.StartTimestamp, span.EndTimestamp)).Should().Equal(
            ("tandem_usermode_1000", UtcOn("2025-12-01", 14), (DateTime?)UtcOn("2026-04-20", 14)),
            ("tandem_usermode_1100", UtcOn("2026-05-15", 14), (DateTime?)UtcOn("2026-05-15", 15)));
        fixture.State.Vendor[ReadAgainKey].Deserialize<TandemExerciseReadAgain>()
            .Should().Be(new TandemExerciseReadAgain(true, ReadAfter(UtcOn("2026-05-15", 14), 1100)));
    }

    [Fact]
    public async Task The_read_again_is_not_recorded_when_the_publish_fails()
    {
        var fixture = ReadAgainFixture(leavesUnanswered: null);
        fixture.Publisher.FailStateSpans = true;

        var result = await fixture.RunAsync();

        result.Success.Should().BeFalse();
        fixture.Publisher.StateSpans.Should().BeEmpty();
        fixture.State.Vendor.Should().NotContainKey(ReadAgainKey);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_run_that_reads_only_what_it_was_asked_for_follows_no_exercise(bool range)
    {
        var fixture = new Fixture();
        fixture.Publisher.OpenStateSpans["tandem_usermode_1100"] = Utc(2026, 5, 1, 14, 0, 0);

        await fixture.RunAsync(range
            ? new SyncRequest { From = Utc(2026, 5, 14, 0, 0, 0), To = Utc(2026, 5, 15, 0, 0, 0), DataTypes = [SyncDataType.StateSpans] }
            : new SyncRequest { DataTypes = [SyncDataType.Boluses] });

        fixture.Publisher.OpenStateSpanReads.Should().BeEmpty();
    }

    [Fact]
    public async Task The_held_days_reach_back_to_the_first_exercise_that_started_within_a_day_and_no_further()
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-16T15:00:00"),
            PumpLogsOf(
                StartExercise(1100, "2026-05-15T16:00:00"),
                StartExercise(1200, "2026-05-16T08:00:00"),
                Logs.Basal(1300, "2026-05-16T15:00:00")),
            latestEntry: Utc(2026, 5, 16, 2, 30, 0),
            latestTreatment: Utc(2026, 5, 16, 2, 30, 0),
            clock: At(5, 16, 20));
        fixture.Publisher.OpenStateSpans["tandem_usermode_1100"] = Utc(2026, 5, 15, 20, 0, 0);
        fixture.Publisher.OpenStateSpans["tandem_usermode_1200"] = Utc(2026, 5, 16, 12, 0, 0);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        PumpLogReads(fixture).Should().SatisfyRespectively(
            main => main.Should().Contain("startDate=2026-05-16T00%3A00%3A00Z"),
            held => held.Should().Contain(Days("2026-05-15", "2026-05-15")));
        fixture.Publisher.StateSpans.Select(span => (span.OriginalId, span.EndTimestamp)).Should().BeEquivalentTo(
        [
            ("tandem_usermode_1100", (DateTime?)Utc(2026, 5, 16, 12, 0, 0)),
            ("tandem_usermode_1200", (DateTime?)null),
        ]);
    }

    [Fact]
    public async Task A_running_exercise_the_position_holds_is_published_open_and_an_ended_one_on_its_start_day_is_not_published_again()
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-16T09:40:00"),
            PumpLogsOf(
                StartExercise(1050, "2026-05-15T08:00:00"),
                StopExercise(1060, "2026-05-15T08:30:00"),
                StartExercise(1100, "2026-05-15T10:00:00"),
                Logs.Basal(1150, "2026-05-15T22:30:00"),
                Logs.Basal(1350, "2026-05-16T09:40:00")),
            latestEntry: Utc(2026, 5, 16, 2, 30, 0),
            latestTreatment: Utc(2026, 5, 16, 2, 30, 0),
            clock: At(5, 16, 13, 45));
        var running = new TandemRunningExercise("tandem_usermode_1100", Utc(2026, 5, 15, 14, 0, 0));
        fixture.State.Vendor[PositionKey] =
            JsonSerializer.SerializeToNode(new TandemPosition(0, 1150, Utc(2026, 5, 16, 2, 30, 0), [running]))!;

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Publisher.StateSpans.Select(span => (span.OriginalId, span.EndTimestamp))
            .Should().Equal(("tandem_usermode_1100", (DateTime?)null));
        fixture.State.Vendor[PositionKey].Deserialize<TandemPosition>()
            .Should().Be(new TandemPosition(0, 1350, Utc(2026, 5, 16, 13, 40, 0), [running]));
    }

    [Fact]
    public async Task A_held_read_that_answers_with_no_exercise_event_keeps_the_running_exercise_for_the_next_run()
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-16T09:40:00"),
            PumpLogsOf(Logs.Basal(1350, "2026-05-16T09:40:00")),
            latestEntry: Utc(2026, 5, 16, 2, 30, 0),
            latestTreatment: Utc(2026, 5, 16, 2, 30, 0),
            clock: At(5, 16, 13, 45));
        var running = new TandemRunningExercise("tandem_usermode_1100", Utc(2026, 5, 15, 14, 0, 0));
        fixture.State.Vendor[PositionKey] =
            JsonSerializer.SerializeToNode(new TandemPosition(0, 1150, Utc(2026, 5, 16, 2, 30, 0), [running]))!;

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Publisher.StateSpans.Should().BeEmpty();
        fixture.State.Vendor[PositionKey].Deserialize<TandemPosition>()
            .Should().Be(new TandemPosition(0, 1350, Utc(2026, 5, 16, 13, 40, 0), [running]));
    }

    [Fact]
    public async Task A_stored_open_exercise_still_running_in_the_held_days_is_left_as_stored()
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-16T09:40:00"),
            PumpLogsOf(
                StartExercise(1100, "2026-05-15T20:00:00"),
                Logs.Basal(1150, "2026-05-15T22:30:00"),
                Logs.Basal(1350, "2026-05-16T09:40:00")),
            latestEntry: Utc(2026, 5, 16, 2, 30, 0),
            latestTreatment: Utc(2026, 5, 16, 2, 30, 0),
            clock: At(5, 16, 13, 45));
        fixture.Publisher.OpenStateSpans["tandem_usermode_1100"] = Utc(2026, 5, 16, 0, 0, 0);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Publisher.StateSpans.Should().BeEmpty();
    }

    /// <summary>
    /// The pump-logs API returns every clock change with every read, and the held days and the days read
    /// again are read with them, so an exercise on the day of a set is dated as the set says.
    /// </summary>
    [Fact]
    public async Task An_exercise_on_a_day_the_pump_clock_was_set_is_dated_by_the_set()
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-16T02:00:00"),
            TandemPumpLogJson.PumpLogs(
                [
                    StartExercise(1050, "2026-05-15T02:00:00"),
                    StopExercise(1060, "2026-05-15T02:30:00"),
                    StartExercise(1100, "2026-05-15T20:00:00"),
                    Logs.Basal(1160, "2026-05-15T22:40:00"),
                    StopExercise(1200, "2026-05-16T01:00:00"),
                    StartExercise(1300, "2026-05-16T01:10:00"),
                    StopExercise(1310, "2026-05-16T01:20:00"),
                    Logs.Basal(1400, "2026-05-16T02:00:00"),
                ],
                [SetBackAt(1155, "2026-05-15")]),
            latestEntry: Utc(2026, 5, 16, 3, 0, 0),
            latestTreatment: Utc(2026, 5, 16, 3, 0, 0),
            clock: At(5, 16, 6, 30));
        fixture.Publisher.OpenStateSpans["tandem_usermode_1050"] = Utc(2026, 5, 15, 5, 0, 0);
        fixture.Publisher.OpenStateSpans["tandem_usermode_1100"] = Utc(2026, 5, 15, 23, 0, 0);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Publisher.StateSpans.Select(span => (span.OriginalId, span.StartTimestamp, span.EndTimestamp)).Should().BeEquivalentTo(
        [
            ("tandem_usermode_1100", Utc(2026, 5, 15, 23, 0, 0), (DateTime?)Utc(2026, 5, 16, 5, 0, 0)),
            ("tandem_usermode_1300", Utc(2026, 5, 16, 5, 10, 0), (DateTime?)Utc(2026, 5, 16, 5, 20, 0)),
            ("tandem_usermode_1050", Utc(2026, 5, 15, 5, 0, 0), (DateTime?)Utc(2026, 5, 15, 5, 30, 0)),
        ]);
    }

    [Fact]
    public async Task An_open_exercise_on_the_newest_day_is_read_again_when_a_window_of_the_run_was_not_answered()
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00", first: "2026-04-01T00:00:00"),
            PumpLogsOf(
                Logs.Basal(1000, "2026-04-02T08:00:00"),
                StartExercise(1100, "2026-05-20T08:00:00"),
                StopExercise(1200, "2026-05-20T08:30:00"),
                Logs.Basal(2000, "2026-05-20T10:00:00")),
            latestEntry: Utc(2026, 4, 1, 0, 0, 0),
            latestTreatment: Utc(2026, 4, 1, 0, 0, 0),
            clock: At(5, 21, 16),
            leavesUnanswered: "startDate=2026-04-01");
        fixture.Publisher.OpenStateSpans["tandem_usermode_1100"] = Utc(2026, 5, 20, 12, 0, 0);

        await fixture.RunAsync();

        PumpLogReads(fixture).Should().HaveCount(3).And.Subject.Last().Should().Contain(Days("2026-05-19", "2026-05-20"));
        fixture.State.Vendor[ReadAgainKey].Deserialize<TandemExerciseReadAgain>()
            .Should().Be(new TandemExerciseReadAgain(true, ReadAfter(Utc(2026, 5, 20, 12, 0, 0), 1100)));
    }

    /// <summary>
    /// A read goes on to the next window only while an exercise it read has not ended, or one whose start it
    /// did not find starts on the last day it read. An exercise starting the day after is read in the next
    /// window of the same stretch, and one starting later starts a stretch of its own.
    /// </summary>
    [Fact]
    public async Task The_read_again_goes_on_to_the_next_window_only_for_an_exercise_it_has_not_read_to_its_end()
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00", first: "2025-11-01T00:00:00"),
            PumpLogsOf(
                StartExercise(1000, "2025-12-01T10:00:00"),
                StopExercise(1001, "2025-12-01T11:00:00"),
                StartExercise(1030, "2025-12-27T10:00:00"),
                StopExercise(1031, "2025-12-27T11:00:00"),
                StartExercise(1040, "2026-01-15T10:00:00"),
                StopExercise(1041, "2026-01-15T11:00:00"),
                StartExercise(1050, "2026-02-11T10:00:00"),
                StopExercise(1051, "2026-02-11T11:00:00"),
                Logs.Basal(2000, "2026-05-20T09:00:00")),
            latestEntry: Utc(2026, 5, 20, 12, 0, 0),
            latestTreatment: Utc(2026, 5, 20, 12, 0, 0),
            clock: At(5, 20, 15));
        (int Id, string Day)[] open =
            [(1000, "2025-12-01"), (1010, "2025-12-10"), (1020, "2025-12-26"), (1030, "2025-12-27"), (1040, "2026-01-15"), (1050, "2026-02-11")];
        foreach (var (id, day) in open)
            fixture.Publisher.OpenStateSpans[$"tandem_usermode_{id}"] = UtcOn(day, 14);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        PumpLogReads(fixture).Skip(1).Should().SatisfyRespectively(
            a => a.Should().Contain(Days("2025-11-30", "2025-12-27")),
            b => b.Should().Contain(Days("2026-01-14", "2026-02-10")),
            c => c.Should().Contain(Days("2026-02-11", "2026-03-10")));
        fixture.Publisher.StateSpans.Select(span => span.OriginalId).Should().Equal(
            "tandem_usermode_1000", "tandem_usermode_1030", "tandem_usermode_1040", "tandem_usermode_1050");
        fixture.State.Vendor[ReadAgainKey].Deserialize<TandemExerciseReadAgain>()
            .Should().Be(new TandemExerciseReadAgain(true, ReadAfter(UtcOn("2026-02-11", 14), 1050)));
    }

    /// <summary>
    /// An exercise that started before the pump's log costs no window, and the read stops at the windows a
    /// sync asks for, even before an exercise the sync read itself.
    /// </summary>
    [Fact]
    public async Task The_read_again_stops_at_the_windows_a_sync_asks_for_before_an_exercise_it_need_not_read()
    {
        string[] starts = ["2025-12-01", "2026-01-15", "2026-03-01", "2026-04-10", "2026-05-18"];
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00", first: "2025-11-01T00:00:00"),
            PumpLogsOf([
                .. starts.SelectMany((day, i) => new[]
                {
                    StartExercise(1000 + (i * 10), $"{day}T10:00:00"),
                    StopExercise(1001 + (i * 10), $"{day}T11:00:00"),
                }),
                Logs.Basal(2000, "2026-05-20T09:00:00"),
            ]),
            latestEntry: Utc(2026, 5, 18, 12, 0, 0),
            latestTreatment: Utc(2026, 5, 18, 12, 0, 0),
            clock: At(5, 20, 15));
        for (var i = 0; i < starts.Length; i++)
            fixture.Publisher.OpenStateSpans[$"tandem_usermode_{1000 + (i * 10)}"] = UtcOn(starts[i], 14);
        fixture.Publisher.OpenStateSpans["tandem_usermode_990"] = UtcOn("2025-10-01", 14);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        PumpLogReads(fixture).Should().HaveCount(1 + TandemConnectorService.ReadAgainWindowsPerSync);
        fixture.State.Vendor[ReadAgainKey].Deserialize<TandemExerciseReadAgain>()
            .Should().Be(new TandemExerciseReadAgain(false, ReadAfter(UtcOn("2026-04-10", 14), 1030)));
    }

    /// <summary>
    /// An exercise whose read runs out of windows after others were read is read on by the next sync, from
    /// the day after the last one read, until the next start ends it.
    /// </summary>
    [Fact]
    public async Task An_exercise_a_sync_runs_out_of_windows_for_after_reading_others_is_read_on_by_the_next_sync()
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00", first: "2025-11-01T00:00:00"),
            PumpLogsOf(
                StartExercise(1000, "2025-12-01T10:00:00"),
                StopExercise(1001, "2025-12-01T11:00:00"),
                StartExercise(1010, "2026-01-15T10:00:00"),
                StartExercise(1100, "2026-05-15T10:00:00"),
                StopExercise(1101, "2026-05-15T11:00:00"),
                Logs.Basal(2000, "2026-05-20T09:00:00")),
            latestEntry: Utc(2026, 5, 20, 12, 0, 0),
            latestTreatment: Utc(2026, 5, 20, 12, 0, 0),
            clock: At(5, 20, 15));
        fixture.Publisher.OpenStateSpans["tandem_usermode_1000"] = UtcOn("2025-12-01", 14);
        fixture.Publisher.OpenStateSpans["tandem_usermode_1010"] = UtcOn("2026-01-15", 14);

        await fixture.RunAsync();

        fixture.Publisher.StateSpans.Select(span => span.OriginalId).Should().Equal("tandem_usermode_1000");
        fixture.State.Vendor[ReadAgainKey].Deserialize<TandemExerciseReadAgain>().Should().Be(new TandemExerciseReadAgain(
            false, ReadAfter(UtcOn("2025-12-01", 14), 1000), new TandemExerciseReadOn("tandem_usermode_1010", UtcOn("2026-04-07", 0))));

        await fixture.RunAsync();

        PumpLogReads(fixture).Skip(6).Should().SatisfyRespectively(
            a => a.Should().Contain(Days("2026-01-14", "2026-01-15")),
            b => b.Should().Contain(Days("2026-04-08", "2026-05-05")),
            c => c.Should().Contain(Days("2026-05-06", "2026-05-20")));
        fixture.Publisher.StateSpans.Select(span => (span.OriginalId, span.EndTimestamp)).Should().Equal(
            ("tandem_usermode_1000", (DateTime?)UtcOn("2025-12-01", 15)),
            ("tandem_usermode_1010", (DateTime?)UtcOn("2026-05-15", 14)));
        fixture.State.Vendor[ReadAgainKey].Deserialize<TandemExerciseReadAgain>()
            .Should().Be(new TandemExerciseReadAgain(true, ReadAfter(UtcOn("2026-01-15", 14), 1010)));
    }

    [Fact]
    public async Task A_state_store_that_is_down_reads_no_open_exercise_again()
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00"),
            PumpLogsOf(
                StartExercise(1100, "2026-05-15T10:00:00"),
                StopExercise(1200, "2026-05-15T11:00:00"),
                Logs.Basal(2000, "2026-05-20T09:00:00")),
            latestEntry: Utc(2026, 5, 20, 12, 0, 0),
            latestTreatment: Utc(2026, 5, 20, 12, 0, 0),
            clock: At(5, 20, 15),
            stateOnRead: _ => throw new ConnectorStoreUnavailableException("connection refused", new InvalidOperationException()));
        fixture.Publisher.OpenStateSpans["tandem_usermode_1100"] = Utc(2026, 5, 15, 14, 0, 0);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        PumpLogReads(fixture).Should().ContainSingle();
        fixture.Publisher.StateSpans.Should().BeEmpty();
    }

    /// <summary>
    /// A run with a window left unanswered publishes no exercise that has not ended, but keeps the one it read
    /// running, so the run after midnight reads its start again and pairs it with its stop.
    /// </summary>
    [Fact]
    public async Task An_exercise_a_run_read_running_but_did_not_publish_is_one_finished_row_after_the_next_sync()
    {
        var store = new StoringConnectorPublisher { Watermark = Utc(2026, 4, 1, 0, 0, 0) };
        string[] before =
        [
            Logs.Basal(1000, "2026-04-02T08:00:00"),
            StartExercise(1100, "2026-05-15T20:00:00"),
            Logs.Basal(1150, "2026-05-16T00:30:00"),
        ];
        string[] after = [StopExercise(1300, "2026-05-16T09:00:00"), Logs.Basal(1350, "2026-05-16T10:00:00")];

        SeedRunningExercisePosition(store);

        StoredExercises(store).Should().BeEmpty();

        store.Watermark = Utc(2026, 5, 16, 4, 30, 0);
        (await new Fixture(
            PumperUpTo("2026-05-16T10:00:00", first: "2026-04-01T00:00:00"), PumpLogsOf([.. before, .. after]),
            clock: At(5, 16, 14), publisher: store).RunAsync()).Success.Should().BeTrue();

        StoredExercises(store).Select(span => (span.OriginalId, span.StartTimestamp, span.EndTimestamp)).Should().Equal(
            ("tandem_usermode_1100", Utc(2026, 5, 16, 0, 0, 0), (DateTime?)Utc(2026, 5, 16, 13, 0, 0)));
    }

    /// <summary>
    /// A run that does not read the held days keeps the exercise the last run read running, so the run after it
    /// still holds its start: here the held day is not answered, or the run does not follow exercises. A sleep
    /// that starts in its own events does not end the exercise.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_run_that_does_not_read_the_held_days_keeps_the_running_exercise_for_the_next_run(bool followsExercises)
    {
        var store = new StoringConnectorPublisher { Watermark = Utc(2026, 4, 1, 0, 0, 0) };
        string[] before =
        [
            Logs.Basal(1000, "2026-04-02T08:00:00"),
            StartExercise(1100, "2026-05-15T20:00:00"),
            Logs.Basal(1150, "2026-05-16T00:30:00"),
        ];
        string[] middle = [UserMode(1180, "2026-05-16T02:00:00", 1, 1, 2), Logs.Basal(1200, "2026-05-16T03:00:00")];
        string[] after = [StopExercise(1300, "2026-05-16T09:00:00"), Logs.Basal(1350, "2026-05-16T10:00:00")];
        var running = new TandemRunningExercise("tandem_usermode_1100", Utc(2026, 5, 16, 0, 0, 0));

        SeedRunningExercisePosition(store);

        store.Watermark = Utc(2026, 5, 16, 4, 30, 0);
        (await new Fixture(
            PumperUpTo("2026-05-16T03:00:00", first: "2026-04-01T00:00:00"), PumpLogsOf([.. before, .. middle]),
            clock: At(5, 16, 8), publisher: store, leavesUnanswered: followsExercises ? "startDate=2026-05-15" : null)
            .RunAsync(followsExercises ? null : new SyncRequest { DataTypes = [SyncDataType.Boluses] })).Success.Should().BeTrue();

        VendorOf(store)[PositionKey].Deserialize<TandemPosition>()
            .Should().Be(new TandemPosition(0, 1200, Utc(2026, 5, 16, 7, 0, 0), [running]));

        store.Watermark = Utc(2026, 5, 16, 7, 0, 0);
        (await new Fixture(
            PumperUpTo("2026-05-16T10:00:00", first: "2026-04-01T00:00:00"), PumpLogsOf([.. before, .. middle, .. after]),
            clock: At(5, 16, 14), publisher: store).RunAsync()).Success.Should().BeTrue();

        StoredExercises(store).Select(span => (span.OriginalId, span.StartTimestamp, span.EndTimestamp)).Should().Equal(
            ("tandem_usermode_1100", Utc(2026, 5, 16, 0, 0, 0), (DateTime?)Utc(2026, 5, 16, 13, 0, 0)));
    }

    /// <summary>
    /// An exercise a run withheld, whose stop comes in a run that did not read its held days, is one finished
    /// row after the run after that: the stop alone does not end what the position holds, so that run reads the
    /// start again and pairs it with the stop. Here the held day is not answered, or the run does not follow
    /// exercises.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_exercise_whose_stop_comes_in_a_run_that_did_not_read_its_held_days_is_published_finished_by_the_next_run(
        bool followsExercises)
    {
        var store = new StoringConnectorPublisher { Watermark = Utc(2026, 4, 1, 0, 0, 0) };
        string[] before =
        [
            Logs.Basal(1000, "2026-04-02T08:00:00"),
            StartExercise(1100, "2026-05-15T20:00:00"),
            Logs.Basal(1150, "2026-05-16T00:30:00"),
        ];
        string[] after = [StopExercise(1300, "2026-05-16T01:00:00"), Logs.Basal(1350, "2026-05-16T01:30:00")];
        string[] later = [Logs.Basal(1400, "2026-05-16T03:00:00")];

        SeedRunningExercisePosition(store);

        store.Watermark = Utc(2026, 5, 16, 4, 30, 0);
        (await new Fixture(
            PumperUpTo("2026-05-16T01:30:00", first: "2026-04-01T00:00:00"), PumpLogsOf([.. before, .. after]),
            clock: At(5, 16, 6), publisher: store, leavesUnanswered: followsExercises ? "startDate=2026-05-15" : null)
            .RunAsync(followsExercises ? null : new SyncRequest { DataTypes = [SyncDataType.Boluses] })).Success.Should().BeTrue();

        StoredExercises(store).Should().BeEmpty();
        VendorOf(store)[PositionKey].Deserialize<TandemPosition>().Should().Be(new TandemPosition(
            0, 1350, Utc(2026, 5, 16, 5, 30, 0), [new TandemRunningExercise("tandem_usermode_1100", Utc(2026, 5, 16, 0, 0, 0))]));

        store.Watermark = Utc(2026, 5, 16, 5, 30, 0);
        (await new Fixture(
            PumperUpTo("2026-05-16T03:00:00", first: "2026-04-01T00:00:00"), PumpLogsOf([.. before, .. after, .. later]),
            clock: At(5, 16, 8), publisher: store).RunAsync()).Success.Should().BeTrue();

        StoredExercises(store).Select(span => (span.OriginalId, span.StartTimestamp, span.EndTimestamp)).Should().Equal(
            ("tandem_usermode_1100", Utc(2026, 5, 16, 0, 0, 0), (DateTime?)Utc(2026, 5, 16, 5, 0, 0)));
    }

    /// <summary>
    /// An exercise a run withheld is not lost to a later start in the events of a run that did not read its held
    /// days: the carry keeps both, and the run that reads those days stores the first with its real stop, the
    /// start of the second. The held read of that run is not answered, or the run does not follow exercises.
    /// </summary>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_exercise_withheld_before_a_run_that_did_not_read_its_held_days_and_started_another_is_stored_once_with_its_stop(
        bool followsExercises)
    {
        var store = new StoringConnectorPublisher { Watermark = Utc(2026, 4, 1, 0, 0, 0) };
        string[] before =
        [
            Logs.Basal(1000, "2026-04-02T08:00:00"),
            StartExercise(1100, "2026-05-15T20:00:00"),
            Logs.Basal(1150, "2026-05-16T00:30:00"),
        ];
        string[] middle = [StartExercise(1180, "2026-05-16T02:00:00"), Logs.Basal(1200, "2026-05-16T03:00:00")];
        string[] after = [StopExercise(1300, "2026-05-16T09:00:00"), Logs.Basal(1350, "2026-05-16T10:00:00")];
        var first = new TandemRunningExercise("tandem_usermode_1100", Utc(2026, 5, 16, 0, 0, 0));
        var second = new TandemRunningExercise("tandem_usermode_1180", Utc(2026, 5, 16, 6, 0, 0));

        SeedRunningExercisePosition(store);

        store.Watermark = Utc(2026, 5, 16, 4, 30, 0);
        (await new Fixture(
            PumperUpTo("2026-05-16T03:00:00", first: "2026-04-01T00:00:00"), PumpLogsOf([.. before, .. middle]),
            clock: At(5, 16, 8), publisher: store, leavesUnanswered: followsExercises ? "startDate=2026-05-15" : null)
            .RunAsync(followsExercises ? null : new SyncRequest { DataTypes = [SyncDataType.Boluses] })).Success.Should().BeTrue();

        VendorOf(store)[PositionKey].Deserialize<TandemPosition>()
            .Should().Be(new TandemPosition(0, 1200, Utc(2026, 5, 16, 7, 0, 0), [first, second]));

        store.Watermark = Utc(2026, 5, 16, 7, 0, 0);
        (await new Fixture(
            PumperUpTo("2026-05-16T10:00:00", first: "2026-04-01T00:00:00"), PumpLogsOf([.. before, .. middle, .. after]),
            clock: At(5, 16, 14), publisher: store).RunAsync()).Success.Should().BeTrue();

        StoredExercises(store).Select(span => (span.OriginalId, span.StartTimestamp, span.EndTimestamp))
            .Should().BeEquivalentTo(
            [
                ("tandem_usermode_1100", Utc(2026, 5, 16, 0, 0, 0), (DateTime?)Utc(2026, 5, 16, 6, 0, 0)),
                ("tandem_usermode_1180", Utc(2026, 5, 16, 6, 0, 0), (DateTime?)Utc(2026, 5, 16, 13, 0, 0)),
            ]);
    }

    /// <summary>
    /// The position a run stored before it held more than one exercise holds the one, as an object. It loads as
    /// a list of one, and the run after it writes the list.
    /// </summary>
    [Fact]
    public void A_position_stored_with_a_single_running_exercise_loads_as_a_list_of_one()
    {
        var stored = JsonNode.Parse(
            """{"SequenceGroup":0,"SequenceNumber":1150,"At":"2026-05-16T02:30:00Z","Running":{"Id":"tandem_usermode_1100","Start":"2026-05-15T14:00:00Z"}}""")!;

        var position = stored.Deserialize<TandemPosition>()!;

        position.Running.Should().Equal(new TandemRunningExercise("tandem_usermode_1100", Utc(2026, 5, 15, 14, 0, 0)));
        JsonSerializer.SerializeToNode(position)!["Running"]!.Should().BeAssignableTo<JsonArray>();
    }

    /// <summary>
    /// Every exercise the position holds is read again from its start and published with its stop, and an
    /// exercise of the held days that starts with or after the earliest of them is published too, and one before it
    /// is not.
    /// </summary>
    [Fact]
    public async Task Two_exercises_the_position_holds_and_one_that_starts_after_them_are_all_published_by_the_run_that_reads_the_held_days()
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-16T09:40:00"),
            PumpLogsOf(
                StartExercise(1050, "2026-05-15T09:00:00"),
                StopExercise(1060, "2026-05-15T09:30:00"),
                StartExercise(1100, "2026-05-15T12:00:00"),
                StartExercise(1101, "2026-05-15T12:00:00"),
                StartExercise(1110, "2026-05-15T14:00:00"),
                StartExercise(1120, "2026-05-15T16:00:00"),
                StartExercise(1140, "2026-05-15T19:00:00"),
                StopExercise(1160, "2026-05-15T20:00:00"),
                Logs.Basal(1150, "2026-05-15T22:30:00"),
                Logs.Basal(1350, "2026-05-16T09:40:00")),
            latestEntry: Utc(2026, 5, 16, 2, 30, 0),
            latestTreatment: Utc(2026, 5, 16, 2, 30, 0),
            clock: At(5, 16, 13, 45));
        fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(new TandemPosition(
            0, 1150, Utc(2026, 5, 16, 2, 30, 0),
            [
                new TandemRunningExercise("tandem_usermode_1100", Utc(2026, 5, 15, 16, 0, 0)),
                new TandemRunningExercise("tandem_usermode_1120", Utc(2026, 5, 15, 20, 0, 0)),
            ]))!;

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Publisher.StateSpans.Select(span => (span.OriginalId, span.StartTimestamp, span.EndTimestamp))
            .Should().BeEquivalentTo(
            [
                ("tandem_usermode_1100", Utc(2026, 5, 15, 16, 0, 0), (DateTime?)Utc(2026, 5, 15, 16, 0, 0)),
                ("tandem_usermode_1101", Utc(2026, 5, 15, 16, 0, 0), (DateTime?)Utc(2026, 5, 15, 18, 0, 0)),
                ("tandem_usermode_1110", Utc(2026, 5, 15, 18, 0, 0), (DateTime?)Utc(2026, 5, 15, 20, 0, 0)),
                ("tandem_usermode_1120", Utc(2026, 5, 15, 20, 0, 0), (DateTime?)Utc(2026, 5, 15, 23, 0, 0)),
                ("tandem_usermode_1140", Utc(2026, 5, 15, 23, 0, 0), (DateTime?)Utc(2026, 5, 16, 0, 0, 0)),
            ]);
    }

    /// <summary>
    /// A run keeps the exercise the last run read running only while it is held: up to
    /// <see cref="TandemConnectorService.ExerciseHoldLimit"/> after its start, and not after.
    /// </summary>
    [Theory]
    [InlineData(24, true)]
    [InlineData(32, false)]
    public async Task A_run_keeps_a_running_exercise_only_while_it_is_held(int hoursAfterStart, bool kept)
    {
        var store = new StoringConnectorPublisher { Watermark = Utc(2026, 4, 1, 0, 0, 0) };
        var start = Utc(2026, 5, 16, 0, 0, 0);
        var now = start.AddHours(hoursAfterStart);
        var newest = now.AddHours(-1);
        string[] before =
        [
            Logs.Basal(1000, "2026-04-02T08:00:00"),
            StartExercise(1100, "2026-05-15T20:00:00"),
            Logs.Basal(1150, "2026-05-16T00:30:00"),
        ];
        var pumpNewest = newest.AddHours(TimezoneOffsetHours).ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture);
        string[] later = [Logs.Basal(1200, pumpNewest)];

        SeedRunningExercisePosition(store);

        store.Watermark = Utc(2026, 5, 16, 4, 30, 0);
        (await new Fixture(
            PumperUpTo(pumpNewest, first: "2026-04-01T00:00:00"), PumpLogsOf([.. before, .. later]),
            clock: new FakeTimeProvider(new DateTimeOffset(now)), publisher: store).RunAsync()).Success.Should().BeTrue();

        VendorOf(store)[PositionKey].Deserialize<TandemPosition>().Should().Be(new TandemPosition(
            0, 1200, newest, kept ? [new TandemRunningExercise("tandem_usermode_1100", start)] : null));
    }

    /// <summary>
    /// Two exercises of one pump that start at the same time are told apart by their id when the read again
    /// goes on: the first ends at the second, and the second, whose stop lies past the windows of one sync, is
    /// read on and closed by the next sync.
    /// </summary>
    [Fact]
    public async Task An_exercise_that_starts_with_the_one_read_before_it_is_read_on_by_the_next_sync()
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00", first: "2025-11-01T00:00:00"),
            PumpLogsOf(
                StartExercise(1000, "2025-12-01T10:00:00"),
                StartExercise(1001, "2025-12-01T10:00:00"),
                StopExercise(1002, "2026-04-20T10:00:00"),
                Logs.Basal(2000, "2026-05-20T09:00:00")),
            latestEntry: Utc(2026, 5, 20, 12, 0, 0),
            latestTreatment: Utc(2026, 5, 20, 12, 0, 0),
            clock: At(5, 20, 15));
        fixture.Publisher.OpenStateSpans["tandem_usermode_1000"] = UtcOn("2025-12-01", 14);
        fixture.Publisher.OpenStateSpans["tandem_usermode_1001"] = UtcOn("2025-12-01", 14);

        await fixture.RunAsync();

        fixture.Publisher.StateSpans.Select(span => span.OriginalId).Should().Equal("tandem_usermode_1000");
        fixture.State.Vendor[ReadAgainKey].Deserialize<TandemExerciseReadAgain>().Should().Be(new TandemExerciseReadAgain(
            false, ReadAfter(UtcOn("2025-12-01", 14), 1000), new TandemExerciseReadOn("tandem_usermode_1001", UtcOn("2026-03-21", 0))));

        await fixture.RunAsync();

        fixture.Publisher.StateSpans.Select(span => (span.OriginalId, span.EndTimestamp)).Should().Equal(
            ("tandem_usermode_1000", (DateTime?)UtcOn("2025-12-01", 14)),
            ("tandem_usermode_1001", (DateTime?)UtcOn("2026-04-20", 14)));
        fixture.State.Vendor[ReadAgainKey].Deserialize<TandemExerciseReadAgain>()
            .Should().Be(new TandemExerciseReadAgain(true, ReadAfter(UtcOn("2025-12-01", 14), 1001)));
    }

    /// <summary>
    /// A stop the read again finds dated past the latest credible time, by a pump clock that ran ahead, ends no
    /// exercise, and the window it was in does not count as read: a later sync reads it again and ends the
    /// exercise there once the stop is no longer ahead.
    /// </summary>
    [Fact]
    public async Task The_read_again_does_not_end_an_exercise_at_a_stop_dated_ahead_of_now()
    {
        var clock = At(5, 20, 15);
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00"),
            PumpLogsOf(
                StartExercise(1100, "2026-05-15T10:00:00"),
                Logs.Basal(2000, "2026-05-20T09:00:00"),
                StopExercise(2100, "2026-05-20T20:00:00")),
            latestEntry: Utc(2026, 5, 20, 12, 0, 0),
            latestTreatment: Utc(2026, 5, 20, 12, 0, 0),
            clock: clock);
        fixture.Publisher.OpenStateSpans["tandem_usermode_1100"] = Utc(2026, 5, 15, 14, 0, 0);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        PumpLogReads(fixture).Should().HaveCount(2).And.Subject.Last().Should().Contain(Days("2026-05-14", "2026-05-20"));
        fixture.Publisher.StateSpans.Should().BeEmpty();
        fixture.State.Vendor[ReadAgainKey].Deserialize<TandemExerciseReadAgain>().Should().Be(new TandemExerciseReadAgain(
            false, null, new TandemExerciseReadOn("tandem_usermode_1100", UtcOn("2026-05-13", 0))));

        clock.SetUtcNow(new DateTimeOffset(2026, 5, 21, 2, 0, 0, TimeSpan.Zero));
        (await fixture.RunAsync()).Success.Should().BeTrue();

        PumpLogReads(fixture).Skip(2).Should().SatisfyRespectively(
            main => main.Should().Contain(Days("2026-05-20", "2026-05-20")),
            startDays => startDays.Should().Contain(Days("2026-05-14", "2026-05-15")),
            window => window.Should().Contain(Days("2026-05-14", "2026-05-20")));
        fixture.Publisher.StateSpans.Select(span => (span.OriginalId, span.EndTimestamp)).Should().Equal(
            ("tandem_usermode_1100", (DateTime?)Utc(2026, 5, 21, 0, 0, 0)));
        fixture.State.Vendor[ReadAgainKey].Deserialize<TandemExerciseReadAgain>()
            .Should().Be(new TandemExerciseReadAgain(true, ReadAfter(Utc(2026, 5, 15, 14, 0, 0), 1100)));
    }

    /// <summary>
    /// An exercise the pump logged with its clock an hour ahead, set back that night, after which the pump
    /// logged only events a read of exercises alone does not decode, as it did before the exercise.
    /// </summary>
    private static string ExerciseBeforeASetBackFollowedByGlucoseOnly() => TandemPumpLogJson.PumpLogs(
        [
            Logs.Cgm(1050, "2026-05-15T09:00:00", "2026-05-15T09:00:00", 110),
            StartExercise(1100, "2026-05-15T10:00:00"),
            StopExercise(1200, "2026-05-15T11:00:00"),
            Logs.Cgm(1400, "2026-05-15T23:00:00", "2026-05-15T23:00:00", 120),
            Logs.Cgm(2000, "2026-05-20T09:00:00", "2026-05-20T09:00:00", 130),
        ],
        [SetBackAt(1300, "2026-05-15")]);

    [Fact]
    public async Task The_read_again_dates_an_exercise_through_a_later_set_that_only_undecoded_events_follow_as_the_main_read_does()
    {
        var main = new Fixture(
            PumperUpTo("2026-05-20T10:00:00"), ExerciseBeforeASetBackFollowedByGlucoseOnly(),
            latestEntry: Utc(2026, 5, 14, 0, 0, 0), latestTreatment: Utc(2026, 5, 14, 0, 0, 0), clock: At(5, 20, 15));
        (await main.RunAsync()).Success.Should().BeTrue();
        var mainRead = main.Publisher.StateSpans.Should().ContainSingle().Subject;

        var again = new Fixture(
            PumperUpTo("2026-05-20T10:00:00"), ExerciseBeforeASetBackFollowedByGlucoseOnly(),
            latestEntry: Utc(2026, 5, 20, 12, 0, 0), latestTreatment: Utc(2026, 5, 20, 12, 0, 0), clock: At(5, 20, 15));
        again.Publisher.OpenStateSpans[OpenExerciseId] = Utc(2026, 5, 15, 14, 0, 0);

        (await again.RunAsync()).Success.Should().BeTrue();

        PumpLogReads(again).Should().Contain(read => read.Contains(UserModeOnly));
        again.Publisher.StateSpans.Select(span => (span.OriginalId, span.StartTimestamp, span.EndTimestamp)).Should().Equal(
            (OpenExerciseId, Utc(2026, 5, 15, 13, 0, 0), (DateTime?)Utc(2026, 5, 15, 14, 0, 0)))
            .And.Equal((mainRead.OriginalId, mainRead.StartTimestamp, mainRead.EndTimestamp));
    }

    /// <summary>
    /// An exercise a pump in New York logged with its clock a day and an hour ahead, set right that night by its
    /// time and then its date, after which the pump logged only glucose, the newest of it in a new sequence group
    /// under a number between those of the set and of the event that follows it.
    /// </summary>
    private static string ExerciseBeforeATimeAndADateSetInALaterSequenceGroup()
    {
        var logs = new TandemPumpLogJson("e2e-device-assignment-id", sequenceGroup: 7);
        var next = new TandemPumpLogJson("e2e-device-assignment-id", sequenceGroup: 8);
        return TandemPumpLogJson.PumpLogs(
            [
                logs.Event(229, 1100, "2026-05-16T10:00:00", """{"requestedAction": 3}"""),
                logs.Event(229, 1200, "2026-05-16T11:00:00", """{"requestedAction": 4}"""),
                logs.Cgm(1400, "2026-05-15T23:00:00", "2026-05-15T23:00:00", 120),
                next.Cgm(1350, "2026-05-20T09:00:00", "2026-05-20T09:00:00", 130),
            ],
            [
                logs.Event(13, 1300, "2026-05-16T23:30:00", """{"timePrior": 84600000, "timeAfter": 81000000}"""),
                logs.Event(14, 1301, "2026-05-16T22:31:00", """{"datePrior": 6710, "dateAfter": 6709}"""),
            ]);
    }

    [Fact]
    public async Task The_read_again_dates_an_exercise_through_a_time_and_a_date_set_of_its_sequence_group_as_the_main_read_does()
    {
        const string exerciseId = "tandem_usermode_7-1100";
        Fixture Resuming(DateTime from) => new(
            PumperUpTo("2026-05-20T10:00:00"), ExerciseBeforeATimeAndADateSetInALaterSequenceGroup(),
            latestEntry: from, latestTreatment: from, clock: At(5, 20, 15), timeZoneId: "America/New_York");

        var main = Resuming(Utc(2026, 5, 14, 0, 0, 0));
        (await main.RunAsync()).Success.Should().BeTrue();

        var again = Resuming(Utc(2026, 5, 20, 12, 0, 0));
        again.Publisher.OpenStateSpans[exerciseId] = Utc(2026, 5, 15, 13, 0, 0);
        (await again.RunAsync()).Success.Should().BeTrue();

        PumpLogReads(again).Should().Contain(read => read.Contains(UserModeOnly));
        foreach (var read in new[] { main, again })
            read.Publisher.StateSpans.Select(span => (span.OriginalId, span.StartTimestamp, span.EndTimestamp)).Should().Equal(
                (exerciseId, Utc(2026, 5, 15, 13, 0, 0), (DateTime?)Utc(2026, 5, 15, 14, 0, 0)));
    }

    /// <summary>
    /// An exercise a pump in New York logged in winter with its clock an hour ahead, set back the next night,
    /// after which the pump logged only glucose, the newest of it after the zone moved to summer time.
    /// </summary>
    private static string ExerciseBeforeASetBackAndASummerTimeChange() => TandemPumpLogJson.PumpLogs(
        [
            Logs.Cgm(1050, "2026-03-01T09:00:00", "2026-03-01T09:00:00", 110),
            StartExercise(1100, "2026-03-01T10:00:00"),
            StopExercise(1200, "2026-03-01T11:00:00"),
            Logs.Cgm(1400, "2026-03-02T23:00:00", "2026-03-02T23:00:00", 120),
            Logs.Cgm(2000, "2026-03-20T09:00:00", "2026-03-20T09:00:00", 130),
        ],
        [SetBackAt(1300, "2026-03-02")]);

    [Fact]
    public async Task The_read_again_dates_an_exercise_through_a_later_set_as_the_main_read_does_when_the_zone_changes_after_the_set()
    {
        var main = new Fixture(
            PumperUpTo("2026-03-20T10:00:00", first: "2026-02-25T00:00:00"), ExerciseBeforeASetBackAndASummerTimeChange(),
            latestEntry: Utc(2026, 2, 26, 0, 0, 0), latestTreatment: Utc(2026, 2, 26, 0, 0, 0), clock: At(3, 20, 18),
            timeZoneId: "America/New_York");
        (await main.RunAsync()).Success.Should().BeTrue();
        var mainRead = main.Publisher.StateSpans.Should().ContainSingle().Subject;

        var again = new Fixture(
            PumperUpTo("2026-03-20T10:00:00", first: "2026-02-25T00:00:00"), ExerciseBeforeASetBackAndASummerTimeChange(),
            latestEntry: Utc(2026, 3, 20, 13, 0, 0), latestTreatment: Utc(2026, 3, 20, 13, 0, 0), clock: At(3, 20, 18),
            timeZoneId: "America/New_York");
        again.Publisher.OpenStateSpans[OpenExerciseId] = Utc(2026, 3, 1, 14, 0, 0);

        (await again.RunAsync()).Success.Should().BeTrue();

        PumpLogReads(again).Should().Contain(read => read.Contains(UserModeOnly));
        again.Publisher.StateSpans.Select(span => (span.OriginalId, span.StartTimestamp, span.EndTimestamp)).Should().Equal(
            (OpenExerciseId, Utc(2026, 3, 1, 14, 0, 0), (DateTime?)Utc(2026, 3, 1, 15, 0, 0)))
            .And.Equal((mainRead.OriginalId, mainRead.StartTimestamp, mainRead.EndTimestamp));
    }
}
