using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Connectors.Tandem.Services;
using Nocturne.Core.Models;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Services;

public partial class TandemE2eSyncTests
{
    private const string OpenExerciseId = "tandem_usermode_1100";

    private static string[] ThreeWindowLog =>
    [
        Logs.Cgm(1000, "2026-03-05T08:00:00", "2026-03-05T08:00:00", 120),
        Logs.Basal(1010, "2026-03-10T08:00:00"),
        Logs.Cgm(1200, "2026-04-05T08:00:00", "2026-04-05T08:00:00", 130),
        Logs.Cgm(1300, "2026-05-10T08:00:00", "2026-05-10T08:00:00", 140),
    ];

    /// <summary>When the fixtures here sync unless a test moves their clock.</summary>
    private static readonly DateTime SyncedAt = Utc(2026, 5, 20, 15, 0, 0);

    /// <summary>A first failure long enough before <see cref="SyncedAt"/> that a count of the limit gives its window up then.</summary>
    private static readonly DateTime DayBefore = SyncedAt - TandemFailedSyncs.MinimumSpan;

    /// <summary>How far to move the clock between failed syncs so the one that reaches the limit is a day after the first.</summary>
    private static readonly TimeSpan SpreadOverADay = TandemFailedSyncs.MinimumSpan / (TandemFailedSyncs.Limit - 1);

    private static Fixture ThreeWindowFixture(
        string? leavesUnanswered, DateTime latestRecord, ILogger<TandemConnectorService>? logger = null,
        TimeProvider? clock = null, HttpStatusCode? unansweredWith = null) =>
        new(
            PumperUpTo("2026-05-20T10:00:00", first: "2026-03-01T00:00:00"),
            PumpLogsOf(ThreeWindowLog),
            latestEntry: latestRecord,
            latestTreatment: latestRecord,
            clock: clock ?? At(5, 20, 15),
            leavesUnanswered: leavesUnanswered,
            unansweredWith: unansweredWith,
            logger: logger);

    private static string[] StartDates(Fixture fixture) =>
        [.. PumpLogReads(fixture).Select(path => path.Split("startDate=")[1][..10])];

    [Fact]
    public async Task A_window_left_unanswered_in_the_middle_keeps_the_position_before_it_and_is_read_again()
    {
        var first = ThreeWindowFixture("startDate=2026-03-29", Utc(2026, 3, 1, 0, 0, 0));

        (await first.RunAsync()).Success.Should().BeTrue();

        StartDates(first).Should().Equal("2026-03-01", "2026-03-29", "2026-04-26");
        first.Publisher.SensorGlucoses.Select(r => r.Timestamp).Should().Equal(
            Utc(2026, 3, 5, 12, 0, 0), Utc(2026, 5, 10, 12, 0, 0));
        first.State.Vendor[PositionKey].Deserialize<TandemPosition>().Should().Be(new TandemPosition(
            0, 1010, Utc(2026, 3, 10, 12, 0, 0), Unanswered: new TandemFailedSyncs("2026-03-29", 1, SyncedAt)));

        var second = ThreeWindowFixture(null, Utc(2026, 5, 10, 12, 0, 0));
        second.State.Vendor[PositionKey] = first.State.Vendor[PositionKey];

        (await second.RunAsync()).Success.Should().BeTrue();

        StartDates(second).Should().StartWith(["2026-03-10", "2026-04-07"]);
        second.Publisher.SensorGlucoses.Select(r => r.Timestamp).Should().Contain(Utc(2026, 4, 5, 12, 0, 0));
        second.State.Vendor[PositionKey].Deserialize<TandemPosition>()
            .Should().Be(new TandemPosition(0, 1300, Utc(2026, 5, 10, 12, 0, 0)));
    }

    [Theory]
    [InlineData(HttpStatusCode.Unauthorized)]
    [InlineData(HttpStatusCode.Forbidden)]
    public async Task A_window_the_service_refuses_is_unanswered_and_not_empty(HttpStatusCode status)
    {
        var fixture = ThreeWindowFixture("startDate=2026-03-29", Utc(2026, 3, 1, 0, 0, 0), unansweredWith: status);

        await fixture.RunAsync();

        PositionOf(fixture).Should().Be(new TandemPosition(
            0, 1010, Utc(2026, 3, 10, 12, 0, 0), Unanswered: new TandemFailedSyncs("2026-03-29", 1, SyncedAt)));
    }

    [Fact]
    public async Task A_run_whose_first_window_is_unanswered_holds_the_start_there_with_no_position_stored()
    {
        var first = ThreeWindowFixture("startDate=2026-03-01", Utc(2026, 3, 1, 0, 0, 0));

        (await first.RunAsync()).Success.Should().BeTrue();

        first.Publisher.SensorGlucoses.Select(r => r.Timestamp).Should().Equal(
            Utc(2026, 4, 5, 12, 0, 0), Utc(2026, 5, 10, 12, 0, 0));
        var held = first.State.Vendor[PositionKey].Deserialize<TandemPosition>()!;
        (held.SequenceGroup, held.SequenceNumber).Should().Be((0, 0u));
        held.At.Date.Should().Be(new DateTime(2026, 3, 1));

        var second = ThreeWindowFixture(null, Utc(2026, 5, 10, 12, 0, 0));
        second.State.Vendor[PositionKey] = first.State.Vendor[PositionKey];

        (await second.RunAsync()).Success.Should().BeTrue();

        StartDates(second).Should().StartWith("2026-03-01");
        second.Publisher.SensorGlucoses.Select(r => r.Timestamp).Should().Contain(Utc(2026, 3, 5, 12, 0, 0));
        second.State.Vendor[PositionKey].Deserialize<TandemPosition>()
            .Should().Be(new TandemPosition(0, 1300, Utc(2026, 5, 10, 12, 0, 0)));
    }

    [Fact]
    public async Task A_run_whose_first_window_is_unanswered_moves_a_stored_position_after_it_back_and_counts_the_window()
    {
        var fixture = ThreeWindowFixture("startDate=2026-03-01", Utc(2026, 3, 1, 0, 0, 0));
        var stored = new TandemPosition(0, 500, Utc(2026, 3, 10, 12, 0, 0));
        fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(stored)!;

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.State.Vendor[PositionKey].Deserialize<TandemPosition>()
            .Should().Be(stored with { At = Utc(2026, 3, 1, 0, 0, 0), Unanswered = new TandemFailedSyncs("2026-03-01", 1, SyncedAt) });
    }

    [Fact]
    public async Task A_bounded_run_with_an_old_window_unanswered_leaves_a_recent_stored_position_as_it_is()
    {
        var fixture = ThreeWindowFixture("startDate=2026-03-01", Utc(2026, 3, 1, 0, 0, 0));
        var stored = new TandemPosition(0, 90000, Utc(2026, 5, 19, 12, 0, 0));
        fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(stored)!;

        (await fixture.RunAsync(new SyncRequest { From = Utc(2026, 3, 1, 0, 0, 0), To = Utc(2026, 3, 30, 0, 0, 0) }))
            .Success.Should().BeTrue();

        StartDates(fixture).Should().StartWith("2026-03-01");
        fixture.State.Vendor[PositionKey].Deserialize<TandemPosition>().Should().Be(stored);
    }

    [Fact]
    public async Task A_bounded_run_with_no_stored_position_and_an_old_window_unanswered_stores_no_floor()
    {
        var logger = LoggerAtEveryLevel();
        var fixture = ThreeWindowFixture("startDate=2026-03-01", Utc(2026, 3, 1, 0, 0, 0), logger.Object);

        (await fixture.RunAsync(new SyncRequest { From = Utc(2026, 3, 1, 0, 0, 0), To = Utc(2026, 3, 30, 0, 0, 0) }))
            .Success.Should().BeTrue();

        StartDates(fixture).Should().StartWith("2026-03-01");
        fixture.State.Vendor.Should().NotContainKey(PositionKey);
        VerifyLogged(logger, LogLevel.Warning, "window starting 2026-03-01 of device");
        VerifyLogged(logger, LogLevel.Warning, "the next scheduled syncs read it");
        VerifyLogged(logger, LogLevel.Warning, "the next sync reads it again", Times.Never());
    }

    [Fact]
    public async Task A_run_with_no_position_and_a_failed_publish_holds_the_start_at_its_own()
    {
        string[] exercise = [StartExercise(1250, "2026-05-10T09:00:00"), StopExercise(1260, "2026-05-10T09:30:00")];
        var first = new Fixture(
            PumperUpTo("2026-05-20T10:00:00", first: "2026-03-01T00:00:00"),
            PumpLogsOf([.. ThreeWindowLog, .. exercise]),
            latestEntry: Utc(2026, 3, 1, 0, 0, 0),
            latestTreatment: Utc(2026, 3, 1, 0, 0, 0),
            clock: At(5, 20, 15),
            leavesUnanswered: "startDate=2026-03-29");
        first.Publisher.FailStateSpans = true;

        (await first.RunAsync()).Success.Should().BeFalse();

        var held = first.State.Vendor[PositionKey].Deserialize<TandemPosition>()!;
        (held.SequenceGroup, held.SequenceNumber).Should().Be((0, 0u));
        held.At.Date.Should().Be(new DateTime(2026, 3, 1));

        var second = ThreeWindowFixture(null, Utc(2026, 5, 10, 12, 0, 0));
        second.State.Vendor[PositionKey] = first.State.Vendor[PositionKey];

        await second.RunAsync();

        StartDates(second).Should().StartWith("2026-03-01");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_failed_publish_stores_the_failed_sync_of_an_unanswered_row_and_nothing_else(bool stateStored)
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00", first: "2026-03-01T00:00:00"),
            PumpLogsOf(
                StartExercise(900, "2026-03-10T10:00:00"),
                StopExercise(901, "2026-03-10T11:00:00"),
                StartExercise(1100, "2026-05-15T10:00:00"),
                StopExercise(1200, "2026-05-15T11:00:00"),
                Logs.Basal(2000, "2026-05-20T09:00:00")),
            latestEntry: Utc(2026, 5, 20, 12, 0, 0),
            latestTreatment: Utc(2026, 5, 20, 12, 0, 0),
            clock: At(5, 20, 15),
            leavesUnanswered: "startDate=2026-05-14");
        fixture.Publisher.OpenStateSpans["tandem_usermode_900"] = Utc(2026, 3, 10, 14, 0, 0);
        fixture.Publisher.OpenStateSpans[OpenExerciseId] = Utc(2026, 5, 15, 14, 0, 0);
        fixture.Publisher.FailStateSpans = true;
        var earlier = stateStored ? ReadAfter(Utc(2026, 3, 1, 14, 0, 0), 800) : null;
        if (stateStored)
            fixture.State.Vendor[ReadAgainKey] = JsonSerializer.SerializeToNode(new TandemExerciseReadAgain(false, earlier))!;

        (await fixture.RunAsync()).Success.Should().BeFalse();

        fixture.Publisher.StateSpans.Should().BeEmpty();
        ReadAgainOf(fixture).Should().Be(new TandemExerciseReadAgain(
            false, earlier, null, new TandemFailedSyncs(OpenExerciseId, 1, SyncedAt)));
    }

    [Fact]
    public async Task A_run_whose_first_window_is_unanswered_keeps_a_stored_position_before_it_and_counts_the_window()
    {
        var fixture = ThreeWindowFixture("startDate=2026-03-01", Utc(2026, 3, 1, 0, 0, 0));
        var stored = new TandemPosition(0, 500, Utc(2026, 2, 20, 12, 0, 0));
        fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(stored)!;

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.State.Vendor[PositionKey].Deserialize<TandemPosition>()
            .Should().Be(stored with { Unanswered = new TandemFailedSyncs("2026-03-01", 1, SyncedAt) });
    }

    [Fact]
    public async Task A_run_that_leaves_a_window_unanswered_warns_once_which_window_is_read_again()
    {
        var logger = LoggerAtEveryLevel();
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00", first: "2026-03-01T00:00:00"),
            PumpLogsOf(ThreeWindowLog),
            latestEntry: Utc(2026, 3, 1, 0, 0, 0),
            latestTreatment: Utc(2026, 3, 1, 0, 0, 0),
            clock: At(5, 20, 15),
            leavesUnanswered: "startDate=2026-03-29",
            logger: logger.Object);

        await fixture.RunAsync();

        VerifyLogged(logger, LogLevel.Warning, "window starting 2026-03-29");
        VerifyLogged(logger, LogLevel.Warning, "the next sync reads it again");
        VerifyLogged(logger, LogLevel.Warning, "run the range again", Times.Never());
    }

    private static Fixture ReadAgainFixture(
        string? leavesUnanswered, bool clockAhead = false, ILogger<TandemConnectorService>? logger = null,
        bool honoursEventCodes = false, string? extra = null, TimeProvider? clock = null)
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00"),
            PumpLogsOf([
                StartExercise(1100, "2026-05-15T10:00:00"),
                .. extra is null ? [] : new[] { extra.TrimEnd(',', ' ', '\n') },
                .. clockAhead ? [] : new[] { StopExercise(1200, "2026-05-15T11:00:00") },
                .. clockAhead ? [] : new[] { StartExercise(1500, "2026-05-17T10:00:00"), StopExercise(1600, "2026-05-17T11:00:00") },
                Logs.Basal(2000, "2026-05-20T09:00:00"),
                .. clockAhead ? new[] { UserMode(2100, "2026-05-20T23:00:00", 1, 1, 2) } : [],
            ]),
            latestEntry: Utc(2026, 5, 20, 12, 0, 0),
            latestTreatment: Utc(2026, 5, 20, 12, 0, 0),
            clock: clock ?? At(5, 20, 15),
            leavesUnanswered: leavesUnanswered,
            logger: logger,
            honoursEventCodes: honoursEventCodes);
        fixture.Publisher.OpenStateSpans[OpenExerciseId] = Utc(2026, 5, 15, 14, 0, 0);
        return fixture;
    }

    private static TandemExerciseReadAgain ReadAgainOf(Fixture fixture) =>
        fixture.State.Vendor[ReadAgainKey].Deserialize<TandemExerciseReadAgain>()!;

    [Fact]
    public async Task The_read_again_gives_an_exercise_up_on_the_fifth_failed_sync_in_a_row_a_day_after_the_first()
    {
        var logger = LoggerAtEveryLevel();
        var clock = At(5, 20, 15);
        var service = ReadAgainFixture("startDate=2026-05-14", logger: logger.Object, clock: clock);

        for (var failed = 1; failed < TandemFailedSyncs.Limit; failed++)
        {
            (await service.RunAsync()).Success.Should().BeTrue();

            ReadAgainOf(service).Should().Be(new TandemExerciseReadAgain(
                false, null, null, new TandemFailedSyncs(OpenExerciseId, failed, SyncedAt)));
            clock.Advance(SpreadOverADay);
        }

        VerifyLogged(logger, LogLevel.Warning, "Gave up reading open exercise", Times.Never());

        (await service.RunAsync()).Success.Should().BeTrue();

        ReadAgainOf(service).Should().Be(new TandemExerciseReadAgain(true, ReadAfter(Utc(2026, 5, 15, 14, 0, 0), 1100)));
        VerifyLogged(logger, LogLevel.Warning, $"Gave up reading open exercise {OpenExerciseId}, started 2026-05-15 14:00 UTC");
        service.Publisher.StateSpans.Should().BeEmpty();
    }

    [Fact]
    public async Task An_answered_clock_ahead_read_again_neither_counts_as_a_failed_sync_nor_keeps_the_count()
    {
        var unanswered = ReadAgainFixture("startDate=2026-05-14");
        for (var i = 1; i < TandemFailedSyncs.Limit; i++)
            await unanswered.RunAsync();
        ReadAgainOf(unanswered).Failed.Should().Be(new TandemFailedSyncs(OpenExerciseId, TandemFailedSyncs.Limit - 1, SyncedAt));

        var ahead = ReadAgainFixture(leavesUnanswered: null, clockAhead: true);
        ahead.State.Vendor[ReadAgainKey] = unanswered.State.Vendor[ReadAgainKey];
        (await ahead.RunAsync()).Success.Should().BeTrue();

        var kept = ReadAgainOf(ahead);
        kept.Done.Should().BeFalse();
        kept.Failed.Should().BeNull();
        ahead.Publisher.StateSpans.Should().BeEmpty();

        var clock = At(5, 20, 15);
        var again = ReadAgainFixture("startDate=2026-05-14", clock: clock);
        again.State.Vendor[ReadAgainKey] = ahead.State.Vendor[ReadAgainKey];
        for (var i = 1; i < TandemFailedSyncs.Limit; i++)
        {
            await again.RunAsync();
            ReadAgainOf(again).Done.Should().BeFalse();
            clock.Advance(SpreadOverADay);
        }

        ReadAgainOf(again).Failed.Should().Be(new TandemFailedSyncs(OpenExerciseId, TandemFailedSyncs.Limit - 1, SyncedAt));
        await again.RunAsync();
        ReadAgainOf(again).Should().Be(new TandemExerciseReadAgain(true, ReadAfter(Utc(2026, 5, 15, 14, 0, 0), 1100)));
    }

    [Fact]
    public async Task A_stored_state_with_no_failure_field_loads_and_counts_from_one()
    {
        var fixture = ReadAgainFixture("startDate=2026-05-14");
        fixture.State.Vendor[ReadAgainKey] = JsonNode.Parse("""{"Done":false,"After":null}""")!;

        (await fixture.RunAsync()).Success.Should().BeTrue();

        ReadAgainOf(fixture).Failed.Should().Be(new TandemFailedSyncs(OpenExerciseId, 1, SyncedAt));
    }

    [Fact]
    public async Task A_failure_stored_for_another_exercise_does_not_count_for_this_one()
    {
        var fixture = ReadAgainFixture("startDate=2026-05-14");
        fixture.State.Vendor[ReadAgainKey] = JsonSerializer.SerializeToNode(new TandemExerciseReadAgain(
            false, null, null, new TandemFailedSyncs("tandem_usermode_900", TandemFailedSyncs.Limit - 1, SyncedAt)))!;

        await fixture.RunAsync();

        ReadAgainOf(fixture).Failed.Should().Be(new TandemFailedSyncs(OpenExerciseId, 1, SyncedAt));
    }

    [Fact]
    public async Task An_exercise_given_up_leaves_the_next_to_be_read_in_the_same_sync()
    {
        var fixture = ReadAgainFixture("startDate=2026-05-14");
        fixture.Publisher.OpenStateSpans["tandem_usermode_1500"] = Utc(2026, 5, 17, 14, 0, 0);
        fixture.State.Vendor[ReadAgainKey] = JsonSerializer.SerializeToNode(new TandemExerciseReadAgain(
            false, null, new TandemExerciseReadOn(OpenExerciseId, UtcOn("2026-05-15", 0)),
            new TandemFailedSyncs(OpenExerciseId, TandemFailedSyncs.Limit - 1, DayBefore)))!;

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Publisher.StateSpans.Select(span => span.OriginalId).Should().Equal("tandem_usermode_1500");
        ReadAgainOf(fixture).Should().Be(new TandemExerciseReadAgain(true, ReadAfter(Utc(2026, 5, 17, 14, 0, 0), 1500)));
    }

    [Fact]
    public async Task The_read_again_closes_an_exercise_against_a_server_that_honours_the_event_filter()
    {
        var fixture = ReadAgainFixture(leavesUnanswered: null, honoursEventCodes: true);
        fixture.Publisher.OpenStateSpans["tandem_usermode_1500"] = Utc(2026, 5, 17, 14, 0, 0);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Publisher.StateSpans.Select(span => (span.OriginalId, span.EndTimestamp)).Should().BeEquivalentTo(
        [
            (OpenExerciseId, (DateTime?)Utc(2026, 5, 15, 15, 0, 0)),
            ("tandem_usermode_1500", (DateTime?)Utc(2026, 5, 17, 15, 0, 0)),
        ]);
        ReadAgainOf(fixture).Should().Be(new TandemExerciseReadAgain(true, ReadAfter(Utc(2026, 5, 17, 14, 0, 0), 1500)));
    }

    [Fact]
    public async Task The_held_read_pairs_a_start_with_its_stop_against_a_server_that_honours_the_event_filter()
    {
        var store = new StoringConnectorPublisher();
        string[] before = [StartExercise(1100, "2026-05-15T10:00:00"), Logs.Basal(1150, "2026-05-16T00:30:00")];
        string[] after = [StopExercise(1300, "2026-05-16T09:30:00"), Logs.Basal(1350, "2026-05-16T09:40:00")];

        await new Fixture(PumperUpTo("2026-05-16T00:30:00"), PumpLogsOf(before), clock: At(5, 16, 5), publisher: store).RunAsync();
        store.Watermark = Utc(2026, 5, 16, 4, 30, 0);
        var during = new Fixture(
            PumperUpTo("2026-05-16T09:40:00"), PumpLogsOf([.. before, .. after]), clock: At(5, 16, 13, 45), publisher: store,
            honoursEventCodes: true);

        (await during.RunAsync()).Success.Should().BeTrue();

        PumpLogReads(during).Should().HaveCount(2).And.Subject.Last().Should().EndWith(UserModeOnly);
        var exercise = StoredExercises(store).Should().ContainSingle().Subject;
        exercise.StartTimestamp.Should().Be(Utc(2026, 5, 15, 14, 0, 0));
        exercise.EndTimestamp.Should().Be(Utc(2026, 5, 16, 13, 30, 0));
    }

    /// <summary>A daily basal event, which no default filter names, whose property cannot be decoded: decoding it is logged.</summary>
    private const string BadBasal = """
        {"deviceAssignmentId": "e2e-device-assignment-id", "eventCode": 81, "sequenceGroup": 0, "sequenceNumber": 1120, "pumpDateTime": "2026-05-15T12:00:00", "eventProperties": {"dailyTotalBasal": {"unusable": true}}},
        """;

    [Fact]
    public async Task The_extra_exercise_reads_decode_only_user_mode_and_clock_change_events_whatever_the_server_returns()
    {
        var logger = LoggerAtEveryLevel();
        var store = new StoringConnectorPublisher();
        string[] before = [StartExercise(1100, "2026-05-15T10:00:00"), Logs.Basal(1150, "2026-05-16T00:30:00")];
        var log = PumpLogsOf([.. before, StopExercise(1300, "2026-05-16T09:30:00"), Logs.Basal(1350, "2026-05-16T09:40:00")])
            .Replace("\"events\": [", "\"events\": [\n" + BadBasal);

        await new Fixture(PumperUpTo("2026-05-16T00:30:00"), PumpLogsOf(before), clock: At(5, 16, 5), publisher: store).RunAsync();
        store.Watermark = Utc(2026, 5, 16, 4, 30, 0);

        (await new Fixture(
            PumperUpTo("2026-05-16T09:40:00"), log, clock: At(5, 16, 13, 45), publisher: store, logger: logger.Object)
            .RunAsync()).Success.Should().BeTrue();

        VerifyLogged(logger, LogLevel.Debug, "Unusable eventProperties", Times.Never());
        StoredExercises(store).Should().ContainSingle().Which.EndTimestamp.Should().Be(Utc(2026, 5, 16, 13, 30, 0));
    }

    [Fact]
    public async Task The_main_read_decodes_every_event_it_is_given()
    {
        var logger = LoggerAtEveryLevel();
        var log = PumpLogsOf(StartExercise(1100, "2026-05-15T10:00:00"), Logs.Basal(1150, "2026-05-15T22:30:00"))
            .Replace("\"events\": [", "\"events\": [\n" + BadBasal);

        await new Fixture(
            PumperUpTo("2026-05-15T22:30:00"), log, latestEntry: Utc(2026, 5, 15, 0, 0, 0),
            latestTreatment: Utc(2026, 5, 15, 0, 0, 0), clock: At(5, 16, 3), logger: logger.Object)
            .RunAsync(new SyncRequest { DataTypes = [SyncDataType.Boluses] });

        VerifyLogged(logger, LogLevel.Debug, "Unusable eventProperties", Times.Once());
    }

    [Fact]
    public async Task The_read_again_decodes_only_user_mode_and_clock_change_events_whatever_the_server_returns()
    {
        var logger = LoggerAtEveryLevel();
        var fixture = ReadAgainFixture(leavesUnanswered: null, logger: logger.Object, extra: BadBasal);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        VerifyLogged(logger, LogLevel.Debug, "Unusable eventProperties", Times.Never());
        fixture.Publisher.StateSpans.Should().ContainSingle().Which.EndTimestamp.Should().Be(Utc(2026, 5, 15, 15, 0, 0));
    }

    [Fact]
    public async Task A_run_with_several_windows_unanswered_holds_the_position_before_the_first_of_them()
    {
        var logger = LoggerAtEveryLevel();
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00", first: "2026-03-01T00:00:00"),
            PumpLogsOf(ThreeWindowLog),
            latestEntry: Utc(2026, 3, 1, 0, 0, 0),
            latestTreatment: Utc(2026, 3, 1, 0, 0, 0),
            clock: At(5, 20, 15),
            leavesUnanswered: "2026-04-",
            logger: logger.Object);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        VerifyLogged(logger, LogLevel.Warning, "window starting 2026-03-29");
        fixture.State.Vendor[PositionKey].Deserialize<TandemPosition>().Should().Be(new TandemPosition(
            0, 1010, Utc(2026, 3, 10, 12, 0, 0), Unanswered: new TandemFailedSyncs("2026-03-29", 1, SyncedAt)));
    }

    [Fact]
    public async Task A_window_left_unanswered_after_a_stored_position_moves_it_to_the_newest_event_before_the_gap()
    {
        var fixture = ThreeWindowFixture("startDate=2026-03-29", Utc(2026, 3, 1, 0, 0, 0));
        fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(new TandemPosition(0, 500, Utc(2026, 2, 20, 12, 0, 0)))!;

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.State.Vendor[PositionKey].Deserialize<TandemPosition>().Should().Be(new TandemPosition(
            0, 1010, Utc(2026, 3, 10, 12, 0, 0), Unanswered: new TandemFailedSyncs("2026-03-29", 1, SyncedAt)));
    }

    private static TandemPosition PositionOf(Fixture fixture) =>
        fixture.State.Vendor[PositionKey].Deserialize<TandemPosition>()!;

    private const string GaveUpWindow = "Gave up reading the pump-logs window";

    [Fact]
    public async Task A_window_answered_after_four_failed_syncs_is_read_from_there_and_its_count_ends()
    {
        var failing = ThreeWindowFixture("startDate=2026-03-29", Utc(2026, 3, 1, 0, 0, 0));
        for (var failed = 1; failed < TandemFailedSyncs.Limit; failed++)
        {
            (await failing.RunAsync()).Success.Should().BeTrue();

            PositionOf(failing).Should().Be(new TandemPosition(
                0, 1010, Utc(2026, 3, 10, 12, 0, 0), Unanswered: new TandemFailedSyncs("2026-03-29", failed, SyncedAt)));
        }

        var answered = ThreeWindowFixture(null, Utc(2026, 3, 1, 0, 0, 0));
        answered.State.Vendor[PositionKey] = failing.State.Vendor[PositionKey];

        (await answered.RunAsync()).Success.Should().BeTrue();

        StartDates(answered).Should().Equal("2026-03-01", "2026-03-29", "2026-04-26");
        answered.Publisher.SensorGlucoses.Select(r => r.Timestamp).Should().Contain(Utc(2026, 4, 5, 12, 0, 0));
        PositionOf(answered).Should().Be(new TandemPosition(0, 1300, Utc(2026, 5, 10, 12, 0, 0)));
    }

    [Fact]
    public async Task A_window_left_unanswered_by_five_syncs_in_a_row_over_a_day_is_given_up_once_and_the_next_sync_starts_after_it()
    {
        var logger = LoggerAtEveryLevel();
        var clock = At(5, 20, 15);
        var failing = ThreeWindowFixture("startDate=2026-03-29", Utc(2026, 3, 1, 0, 0, 0), logger.Object, clock);
        for (var failed = 1; failed < TandemFailedSyncs.Limit; failed++)
        {
            (await failing.RunAsync()).Success.Should().BeTrue();
            clock.Advance(SpreadOverADay);
        }

        VerifyLogged(logger, LogLevel.Warning, GaveUpWindow, Times.Never());

        (await failing.RunAsync()).Success.Should().BeTrue();

        VerifyLogged(logger, LogLevel.Warning,
            $"{GaveUpWindow} 2026-03-29 to 2026-04-25 of device e2e-device-assignment-id after 5 failed syncs in a row");
        VerifyLogged(logger, LogLevel.Warning, "the next sync reads it again", Times.Exactly(TandemFailedSyncs.Limit));
        var past = new TandemPosition(0, 1300, Utc(2026, 5, 10, 12, 0, 0), NotBefore: Utc(2026, 4, 26, 0, 0, 0));
        PositionOf(failing).Should().Be(past);

        var next = ThreeWindowFixture("startDate=2026-03-29", Utc(2026, 3, 1, 0, 0, 0), logger.Object);
        next.State.Vendor[PositionKey] = failing.State.Vendor[PositionKey];

        (await next.RunAsync()).Success.Should().BeTrue();

        StartDates(next).Should().Equal("2026-04-26");
        PositionOf(next).Should().Be(past with { NotBefore = null }, "every type was read past the window by then");
        VerifyLogged(logger, LogLevel.Warning, GaveUpWindow);
        VerifyLogged(logger, LogLevel.Warning, "the next sync reads it again", Times.Exactly(TandemFailedSyncs.Limit));

        var caughtUp = ThreeWindowFixture("startDate=2026-03-29", Utc(2026, 5, 10, 12, 0, 0));
        caughtUp.State.Vendor[PositionKey] = failing.State.Vendor[PositionKey];

        (await caughtUp.RunAsync()).Success.Should().BeTrue();

        StartDates(caughtUp).Should().Equal("2026-05-10");
    }

    [Fact]
    public async Task A_window_given_up_holds_the_position_before_the_next_window_left_unanswered()
    {
        var fixture = ThreeWindowFixture("2026-04-", Utc(2026, 3, 1, 0, 0, 0));
        fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(new TandemPosition(
            0, 1010, Utc(2026, 3, 10, 12, 0, 0), Unanswered: new TandemFailedSyncs("2026-03-29", TandemFailedSyncs.Limit - 1, DayBefore),
            NotBefore: Utc(2026, 3, 1, 0, 0, 0)))!;

        (await fixture.RunAsync()).Success.Should().BeTrue();

        PositionOf(fixture).Should().Be(new TandemPosition(
            0, 1010, Utc(2026, 3, 10, 12, 0, 0), Unanswered: new TandemFailedSyncs("2026-04-26", 1, SyncedAt),
            NotBefore: Utc(2026, 4, 26, 0, 0, 0)));
    }

    [Fact]
    public async Task A_window_given_up_moves_the_position_to_the_newest_event_read_after_it()
    {
        var fixture = ThreeWindowFixture("startDate=2026-03-29", Utc(2026, 3, 29, 12, 0, 0));
        var stored = new TandemPosition(0, 0, Utc(2026, 3, 29, 12, 0, 0), Unanswered: new TandemFailedSyncs("2026-03-29", TandemFailedSyncs.Limit - 1, DayBefore));
        fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(stored)!;

        (await fixture.RunAsync()).Success.Should().BeTrue();

        StartDates(fixture).Should().Equal("2026-03-29", "2026-04-26");
        PositionOf(fixture).Should().Be(new TandemPosition(0, 1300, Utc(2026, 5, 10, 12, 0, 0), NotBefore: Utc(2026, 4, 26, 0, 0, 0)));
    }

    [Fact]
    public async Task Failed_syncs_of_different_windows_do_not_add_up()
    {
        var logger = LoggerAtEveryLevel();
        var first = ThreeWindowFixture("startDate=2026-03-29", Utc(2026, 3, 1, 0, 0, 0));
        for (var failed = 1; failed < TandemFailedSyncs.Limit; failed++)
            await first.RunAsync();
        var other = ThreeWindowFixture("startDate=2026-04-26", Utc(2026, 3, 1, 0, 0, 0), logger.Object);
        other.State.Vendor[PositionKey] = first.State.Vendor[PositionKey];

        (await other.RunAsync()).Success.Should().BeTrue();

        PositionOf(other).Should().Be(new TandemPosition(
            0, 1200, Utc(2026, 4, 5, 12, 0, 0), Unanswered: new TandemFailedSyncs("2026-04-26", 1, SyncedAt)));
        VerifyLogged(logger, LogLevel.Warning, GaveUpWindow, Times.Never());
    }

    [Fact]
    public async Task A_bounded_run_neither_counts_a_window_left_unanswered_nor_gives_it_up()
    {
        var logger = LoggerAtEveryLevel();
        var fixture = ThreeWindowFixture("startDate=2026-03-01", Utc(2026, 3, 1, 0, 0, 0), logger.Object);
        var stored = new TandemPosition(
            0, 500, Utc(2026, 2, 20, 12, 0, 0), Unanswered: new TandemFailedSyncs("2026-03-01", TandemFailedSyncs.Limit - 1, DayBefore));
        fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(stored)!;

        (await fixture.RunAsync(new SyncRequest { From = Utc(2026, 3, 1, 0, 0, 0), To = Utc(2026, 3, 30, 0, 0, 0) }))
            .Success.Should().BeTrue();

        PositionOf(fixture).Should().Be(stored);
        VerifyLogged(logger, LogLevel.Warning, GaveUpWindow, Times.Never());
    }

    [Fact]
    public async Task A_bounded_run_with_no_window_held_moves_the_position()
    {
        var fixture = ThreeWindowFixture(null, Utc(2026, 3, 1, 0, 0, 0));
        fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(new TandemPosition(0, 500, Utc(2026, 2, 20, 12, 0, 0)))!;

        (await fixture.RunAsync(new SyncRequest { From = Utc(2026, 3, 1, 0, 0, 0), To = Utc(2026, 3, 30, 0, 0, 0) }))
            .Success.Should().BeTrue();

        PositionOf(fixture).Should().Be(new TandemPosition(0, 1010, Utc(2026, 3, 10, 12, 0, 0)));
    }

    [Fact]
    public async Task A_bounded_run_after_a_held_window_leaves_the_position_and_the_next_open_ended_sync_counts_the_window()
    {
        var stored = new TandemPosition(
            0, 500, Utc(2026, 3, 1, 0, 0, 0), Unanswered: new TandemFailedSyncs("2026-03-01", 2, SyncedAt));
        var ranged = ThreeWindowFixture(null, Utc(2026, 3, 1, 0, 0, 0));
        ranged.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(stored)!;

        (await ranged.RunAsync(new SyncRequest { From = Utc(2026, 4, 1, 0, 0, 0), To = Utc(2026, 4, 30, 0, 0, 0) }))
            .Success.Should().BeTrue();

        ranged.Publisher.SensorGlucoses.Select(r => r.Timestamp).Should().Contain(Utc(2026, 4, 5, 12, 0, 0));
        PositionOf(ranged).Should().Be(stored);

        var next = ThreeWindowFixture("startDate=2026-03-01", Utc(2026, 3, 1, 0, 0, 0));
        next.State.Vendor[PositionKey] = ranged.State.Vendor[PositionKey];

        (await next.RunAsync()).Success.Should().BeTrue();

        StartDates(next).Should().StartWith("2026-03-01");
        PositionOf(next).Unanswered.Should().Be(new TandemFailedSyncs("2026-03-01", 3, SyncedAt));
    }

    [Fact]
    public async Task A_run_that_fails_to_publish_counts_the_window_and_the_next_that_publishes_gives_it_up()
    {
        var logger = LoggerAtEveryLevel();
        var failing = new Fixture(
            PumperUpTo("2026-05-20T10:00:00", first: "2026-03-01T00:00:00"),
            PumpLogsOf([.. ThreeWindowLog, StartExercise(1250, "2026-05-10T09:00:00"), StopExercise(1260, "2026-05-10T09:30:00")]),
            latestEntry: Utc(2026, 3, 1, 0, 0, 0),
            latestTreatment: Utc(2026, 3, 1, 0, 0, 0),
            clock: At(5, 20, 15),
            leavesUnanswered: "startDate=2026-03-29",
            logger: logger.Object);
        failing.Publisher.FailStateSpans = true;
        var stored = new TandemPosition(
            0, 1010, Utc(2026, 3, 10, 12, 0, 0), Unanswered: new TandemFailedSyncs("2026-03-29", TandemFailedSyncs.Limit - 1, DayBefore));
        failing.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(stored)!;

        (await failing.RunAsync()).Success.Should().BeFalse();

        PositionOf(failing).Should().Be(stored with
        {
            At = Utc(2026, 3, 1, 4, 0, 0),
            Unanswered = new TandemFailedSyncs("2026-03-29", TandemFailedSyncs.Limit, DayBefore),
        });
        VerifyLogged(logger, LogLevel.Warning, GaveUpWindow, Times.Never());

        var next = ThreeWindowFixture("startDate=2026-03-29", Utc(2026, 3, 1, 0, 0, 0), logger.Object);
        next.State.Vendor[PositionKey] = failing.State.Vendor[PositionKey];

        (await next.RunAsync()).Success.Should().BeTrue();

        PositionOf(next).NotBefore.Should().Be(Utc(2026, 4, 26, 0, 0, 0));
        VerifyLogged(logger, LogLevel.Warning, GaveUpWindow);
    }

    [Fact]
    public async Task A_run_that_reads_nothing_counts_the_window_it_left_unanswered()
    {
        var fixture = ThreeWindowFixture("startDate=2026-05-1", Utc(2026, 5, 10, 12, 0, 0));
        var stored = new TandemPosition(0, 1300, Utc(2026, 5, 10, 12, 0, 0));
        fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(stored)!;

        (await fixture.RunAsync()).Success.Should().BeTrue();

        StartDates(fixture).Should().Equal("2026-05-10");
        PositionOf(fixture).Should().Be(stored with { Unanswered = new TandemFailedSyncs("2026-05-10", 1, SyncedAt) });

        var answered = ThreeWindowFixture(null, Utc(2026, 5, 10, 12, 0, 0));
        answered.State.Vendor[PositionKey] = fixture.State.Vendor[PositionKey];

        await answered.RunAsync();

        PositionOf(answered).Should().Be(stored);
    }

    [Fact]
    public async Task A_window_left_unanswered_by_five_syncs_within_an_hour_is_kept_until_a_sync_a_day_after_the_first()
    {
        var logger = LoggerAtEveryLevel();
        var clock = At(5, 20, 15);
        var failing = ThreeWindowFixture("startDate=2026-03-29", Utc(2026, 3, 1, 0, 0, 0), logger.Object, clock);
        for (var failed = 1; failed <= TandemFailedSyncs.Limit; failed++)
        {
            (await failing.RunAsync()).Success.Should().BeTrue();
            clock.Advance(TimeSpan.FromMinutes(10));
        }

        VerifyLogged(logger, LogLevel.Warning, GaveUpWindow, Times.Never());
        PositionOf(failing).Should().Be(new TandemPosition(
            0, 1010, Utc(2026, 3, 10, 12, 0, 0),
            Unanswered: new TandemFailedSyncs("2026-03-29", TandemFailedSyncs.Limit, SyncedAt)));

        clock.SetUtcNow(new DateTimeOffset(SyncedAt + TandemFailedSyncs.MinimumSpan));
        (await failing.RunAsync()).Success.Should().BeTrue();

        VerifyLogged(logger, LogLevel.Warning,
            $"{GaveUpWindow} 2026-03-29 to 2026-04-25 of device e2e-device-assignment-id after {TandemFailedSyncs.Limit + 1} failed syncs in a row");
        PositionOf(failing).Should().Be(new TandemPosition(0, 1300, Utc(2026, 5, 10, 12, 0, 0), NotBefore: Utc(2026, 4, 26, 0, 0, 0)));
    }

    [Fact]
    public async Task A_window_given_up_that_reaches_the_end_of_the_run_leaves_what_the_pump_logs_later_to_the_next_sync()
    {
        var giving = ThreeWindowFixture("startDate=2026-05-1", Utc(2026, 5, 10, 12, 0, 0));
        giving.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(new TandemPosition(
            0, 1300, Utc(2026, 5, 10, 12, 0, 0),
            Unanswered: new TandemFailedSyncs("2026-05-10", TandemFailedSyncs.Limit - 1, DayBefore)))!;

        (await giving.RunAsync()).Success.Should().BeTrue();

        StartDates(giving).Should().Equal("2026-05-10");
        PositionOf(giving).Should().Be(new TandemPosition(0, 1300, Utc(2026, 5, 10, 12, 0, 0), NotBefore: Utc(2026, 5, 20, 14, 0, 0)));

        var later = new Fixture(
            PumperUpTo("2026-05-20T13:00:00", first: "2026-03-01T00:00:00"),
            PumpLogsOf([.. ThreeWindowLog, Logs.Cgm(1400, "2026-05-20T12:00:00", "2026-05-20T12:00:00", 150)]),
            latestEntry: Utc(2026, 5, 10, 12, 0, 0),
            latestTreatment: Utc(2026, 5, 10, 12, 0, 0),
            clock: At(5, 20, 18));
        later.State.Vendor[PositionKey] = giving.State.Vendor[PositionKey];

        (await later.RunAsync()).Success.Should().BeTrue();

        StartDates(later).Should().Equal("2026-05-20");
        later.Publisher.SensorGlucoses.Select(r => r.Timestamp).Should().Equal(Utc(2026, 5, 20, 16, 0, 0));
        PositionOf(later).Should().Be(new TandemPosition(0, 1400, Utc(2026, 5, 20, 16, 0, 0)), "every type was read past the window by then");

        later.Requests.Clear();
        (await later.RunAsync()).Success.Should().BeTrue();

        StartDates(later).Should().Equal("2026-05-20");
    }

    [Fact]
    public async Task The_read_again_keeps_an_exercise_left_unanswered_by_five_syncs_within_an_hour()
    {
        var logger = LoggerAtEveryLevel();
        var clock = At(5, 20, 15);
        var service = ReadAgainFixture("startDate=2026-05-14", logger: logger.Object, clock: clock);

        for (var failed = 1; failed <= TandemFailedSyncs.Limit; failed++)
        {
            (await service.RunAsync()).Success.Should().BeTrue();
            clock.Advance(TimeSpan.FromMinutes(10));
        }

        ReadAgainOf(service).Should().Be(new TandemExerciseReadAgain(
            false, null, null, new TandemFailedSyncs(OpenExerciseId, TandemFailedSyncs.Limit, SyncedAt)));
        VerifyLogged(logger, LogLevel.Warning, "Gave up reading open exercise", Times.Never());
    }
}
