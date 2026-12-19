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

    private static Fixture ThreeWindowFixture(
        string? leavesUnanswered, DateTime latestRecord, ILogger<TandemConnectorService>? logger = null) =>
        new(
            PumperUpTo("2026-05-20T10:00:00", first: "2026-03-01T00:00:00"),
            PumpLogsOf(ThreeWindowLog),
            latestEntry: latestRecord,
            latestTreatment: latestRecord,
            clock: At(5, 20, 15),
            leavesUnanswered: leavesUnanswered,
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
        first.State.Vendor[PositionKey].Deserialize<TandemPosition>()
            .Should().Be(new TandemPosition(0, 1010, Utc(2026, 3, 10, 12, 0, 0)));

        var second = ThreeWindowFixture(null, Utc(2026, 5, 10, 12, 0, 0));
        second.State.Vendor[PositionKey] = first.State.Vendor[PositionKey];

        (await second.RunAsync()).Success.Should().BeTrue();

        StartDates(second).Should().StartWith(["2026-03-10", "2026-04-07"]);
        second.Publisher.SensorGlucoses.Select(r => r.Timestamp).Should().Contain(Utc(2026, 4, 5, 12, 0, 0));
        second.State.Vendor[PositionKey].Deserialize<TandemPosition>()
            .Should().Be(new TandemPosition(0, 1300, Utc(2026, 5, 10, 12, 0, 0)));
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
    public async Task A_run_whose_first_window_is_unanswered_leaves_a_stored_position_after_it_as_it_is()
    {
        var fixture = ThreeWindowFixture("startDate=2026-03-01", Utc(2026, 3, 1, 0, 0, 0));
        var stored = new TandemPosition(0, 500, Utc(2026, 3, 10, 12, 0, 0));
        fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(stored)!;

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.State.Vendor[PositionKey].Deserialize<TandemPosition>().Should().Be(stored);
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
        VerifyLogged(logger, LogLevel.Warning, "run the range again to read it");
        VerifyLogged(logger, LogLevel.Warning, "the next sync reads it again", Times.Never());
    }

    [Fact]
    public async Task A_run_with_no_position_and_a_failed_publish_still_holds_the_start_at_the_unanswered_window()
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
        held.At.Date.Should().Be(new DateTime(2026, 3, 29));

        var second = ThreeWindowFixture(null, Utc(2026, 5, 10, 12, 0, 0));
        second.State.Vendor[PositionKey] = first.State.Vendor[PositionKey];

        await second.RunAsync();

        StartDates(second).Should().StartWith("2026-03-29");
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
            false, earlier, null, new TandemExerciseReadFailed(OpenExerciseId, 1)));
    }

    [Fact]
    public async Task A_run_whose_first_window_is_unanswered_leaves_a_stored_position_before_it_as_it_is()
    {
        var fixture = ThreeWindowFixture("startDate=2026-03-01", Utc(2026, 3, 1, 0, 0, 0));
        var stored = new TandemPosition(0, 500, Utc(2026, 2, 20, 12, 0, 0));
        fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(stored)!;

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.State.Vendor[PositionKey].Deserialize<TandemPosition>().Should().Be(stored);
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
        bool honoursEventCodes = false, string? extra = null)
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
            clock: At(5, 20, 15),
            leavesUnanswered: leavesUnanswered,
            logger: logger,
            honoursEventCodes: honoursEventCodes);
        fixture.Publisher.OpenStateSpans[OpenExerciseId] = Utc(2026, 5, 15, 14, 0, 0);
        return fixture;
    }

    private static TandemExerciseReadAgain ReadAgainOf(Fixture fixture) =>
        fixture.State.Vendor[ReadAgainKey].Deserialize<TandemExerciseReadAgain>()!;

    [Fact]
    public async Task The_read_again_gives_an_exercise_up_on_the_fifth_failed_sync_in_a_row()
    {
        var logger = LoggerAtEveryLevel();
        var service = ReadAgainFixture("startDate=2026-05-14", logger: logger.Object);

        for (var failed = 1; failed < ReadAgainFailedSyncsLimit; failed++)
        {
            (await service.RunAsync()).Success.Should().BeTrue();

            ReadAgainOf(service).Should().Be(new TandemExerciseReadAgain(
                false, null, null, new TandemExerciseReadFailed(OpenExerciseId, failed)));
        }

        VerifyLogged(logger, LogLevel.Warning, "Gave up reading open exercise", Times.Never());

        (await service.RunAsync()).Success.Should().BeTrue();

        ReadAgainOf(service).Should().Be(new TandemExerciseReadAgain(true, ReadAfter(Utc(2026, 5, 15, 14, 0, 0), 1100)));
        VerifyLogged(logger, LogLevel.Warning, $"Gave up reading open exercise {OpenExerciseId}, started 2026-05-15 14:00 UTC");
        service.Publisher.StateSpans.Should().BeEmpty();
    }

    private const int ReadAgainFailedSyncsLimit = TandemConnectorService.ReadAgainFailedSyncsLimit;

    [Fact]
    public async Task An_answered_clock_ahead_read_again_neither_counts_as_a_failed_sync_nor_keeps_the_count()
    {
        var unanswered = ReadAgainFixture("startDate=2026-05-14");
        for (var i = 1; i < ReadAgainFailedSyncsLimit; i++)
            await unanswered.RunAsync();
        ReadAgainOf(unanswered).Failed.Should().Be(new TandemExerciseReadFailed(OpenExerciseId, ReadAgainFailedSyncsLimit - 1));

        var ahead = ReadAgainFixture(leavesUnanswered: null, clockAhead: true);
        ahead.State.Vendor[ReadAgainKey] = unanswered.State.Vendor[ReadAgainKey];
        (await ahead.RunAsync()).Success.Should().BeTrue();

        var kept = ReadAgainOf(ahead);
        kept.Done.Should().BeFalse();
        kept.Failed.Should().BeNull();
        ahead.Publisher.StateSpans.Should().BeEmpty();

        var again = ReadAgainFixture("startDate=2026-05-14");
        again.State.Vendor[ReadAgainKey] = ahead.State.Vendor[ReadAgainKey];
        for (var i = 1; i < ReadAgainFailedSyncsLimit; i++)
        {
            await again.RunAsync();
            ReadAgainOf(again).Done.Should().BeFalse();
        }

        ReadAgainOf(again).Failed.Should().Be(new TandemExerciseReadFailed(OpenExerciseId, ReadAgainFailedSyncsLimit - 1));
        await again.RunAsync();
        ReadAgainOf(again).Should().Be(new TandemExerciseReadAgain(true, ReadAfter(Utc(2026, 5, 15, 14, 0, 0), 1100)));
    }

    [Fact]
    public async Task A_stored_state_with_no_failure_field_loads_and_counts_from_one()
    {
        var fixture = ReadAgainFixture("startDate=2026-05-14");
        fixture.State.Vendor[ReadAgainKey] = JsonNode.Parse("""{"Done":false,"After":null}""")!;

        (await fixture.RunAsync()).Success.Should().BeTrue();

        ReadAgainOf(fixture).Failed.Should().Be(new TandemExerciseReadFailed(OpenExerciseId, 1));
    }

    [Fact]
    public async Task A_failure_stored_for_another_exercise_does_not_count_for_this_one()
    {
        var fixture = ReadAgainFixture("startDate=2026-05-14");
        fixture.State.Vendor[ReadAgainKey] = JsonSerializer.SerializeToNode(new TandemExerciseReadAgain(
            false, null, null, new TandemExerciseReadFailed("tandem_usermode_900", ReadAgainFailedSyncsLimit - 1)))!;

        await fixture.RunAsync();

        ReadAgainOf(fixture).Failed.Should().Be(new TandemExerciseReadFailed(OpenExerciseId, 1));
    }

    [Fact]
    public async Task An_exercise_given_up_leaves_the_next_to_be_read_in_the_same_sync()
    {
        var fixture = ReadAgainFixture("startDate=2026-05-14");
        fixture.Publisher.OpenStateSpans["tandem_usermode_1500"] = Utc(2026, 5, 17, 14, 0, 0);
        fixture.State.Vendor[ReadAgainKey] = JsonSerializer.SerializeToNode(new TandemExerciseReadAgain(
            false, null, new TandemExerciseReadOn(OpenExerciseId, UtcOn("2026-05-15", 0)),
            new TandemExerciseReadFailed(OpenExerciseId, ReadAgainFailedSyncsLimit - 1)))!;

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
        string[] before = [StartExercise(1100, "2026-05-15T10:00:00"), Logs.Basal(1150, "2026-05-15T22:30:00")];
        string[] after = [StopExercise(1300, "2026-05-16T09:30:00"), Logs.Basal(1350, "2026-05-16T09:40:00")];

        await new Fixture(PumperUpTo("2026-05-15T22:30:00"), PumpLogsOf(before), clock: At(5, 16, 3), publisher: store).RunAsync();
        store.Watermark = Utc(2026, 5, 16, 2, 30, 0);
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
        string[] before = [StartExercise(1100, "2026-05-15T10:00:00"), Logs.Basal(1150, "2026-05-15T22:30:00")];
        var log = PumpLogsOf([.. before, StopExercise(1300, "2026-05-16T09:30:00"), Logs.Basal(1350, "2026-05-16T09:40:00")])
            .Replace("\"events\": [", "\"events\": [\n" + BadBasal);

        await new Fixture(PumperUpTo("2026-05-15T22:30:00"), PumpLogsOf(before), clock: At(5, 16, 3), publisher: store).RunAsync();
        store.Watermark = Utc(2026, 5, 16, 2, 30, 0);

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
        fixture.State.Vendor[PositionKey].Deserialize<TandemPosition>()
            .Should().Be(new TandemPosition(0, 1010, Utc(2026, 3, 10, 12, 0, 0)));
    }

    [Fact]
    public async Task A_window_left_unanswered_after_a_stored_position_moves_it_to_the_newest_event_before_the_gap()
    {
        var fixture = ThreeWindowFixture("startDate=2026-03-29", Utc(2026, 3, 1, 0, 0, 0));
        fixture.State.Vendor[PositionKey] = JsonSerializer.SerializeToNode(new TandemPosition(0, 500, Utc(2026, 2, 20, 12, 0, 0)))!;

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.State.Vendor[PositionKey].Deserialize<TandemPosition>()
            .Should().Be(new TandemPosition(0, 1010, Utc(2026, 3, 10, 12, 0, 0)));
    }
}
