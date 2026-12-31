using System.Net;
using System.Text;
using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Models.Connectors;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Services;

/// <summary>What a run makes of a pump log it could not read whole.</summary>
public partial class TandemE2eSyncTests
{
    private const string MiddleWindow = "startDate=2026-03-29";
    private const string LastWindow = "startDate=2026-04-26";

    private static readonly UnansweredDays MiddleDays = new(new DateOnly(2026, 3, 29), new DateOnly(2026, 4, 25));

    /// <summary>Two basals before 29 March, one in the window from there, and two after 25 April.</summary>
    private static readonly string[] BasalsInThreeWindows =
    [
        Logs.Basal(1000, "2026-03-10T07:00:00"),
        Logs.Basal(1010, "2026-03-10T08:00:00"),
        Logs.Basal(1200, "2026-04-05T08:00:00"),
        Logs.Basal(1400, "2026-05-10T09:00:00"),
        Logs.Basal(1410, "2026-05-10T10:00:00"),
    ];

    private static Fixture OverThreeWindows(
        string[] log, Func<string, HttpResponseMessage?> answers, TimeProvider? clock = null, string[]? clockChanges = null) =>
        new(
            PumperUpTo("2026-05-20T10:00:00", first: "2026-03-01T00:00:00"),
            TandemPumpLogJson.PumpLogs(log, clockChanges ?? []),
            latestEntry: Utc(2026, 3, 1, 0, 0, 0),
            latestTreatment: Utc(2026, 3, 1, 0, 0, 0),
            clock: clock ?? At(5, 20, 15))
        {
            Answers = answers,
        };

    /// <summary>Answers each request that names one of <paramref name="windows"/> with <paramref name="status"/>.</summary>
    private static Func<string, HttpResponseMessage?> Refusing(HttpStatusCode status, params string[] windows) =>
        request => windows.Any(request.Contains) ? new HttpResponseMessage(status) { Content = new StringContent("") } : null;

    private static Func<string, HttpResponseMessage?> TimingOut(string window) =>
        request => request.Contains(window) ? throw new TaskCanceledException("The request timed out.") : null;

    private static Func<string, HttpResponseMessage?> Unreachable(string window) =>
        request => request.Contains(window)
            ? throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused")
            : null;

    private static SyncRequest TheWholeRange => new() { From = Utc(2026, 3, 1, 0, 0, 0), To = Utc(2026, 5, 20, 0, 0, 0) };

    private static IEnumerable<(string?, DateTime?)> Ends(IEnumerable<TempBasal> spans) =>
        spans.Select(span => (span.PumpRecordId, span.EndTimestamp));

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task The_basal_before_an_unanswered_window_has_no_end_and_each_side_is_a_batch_of_its_own(bool ranged)
    {
        var fixture = OverThreeWindows(BasalsInThreeWindows, Refusing(HttpStatusCode.Forbidden, MiddleWindow));

        var result = await fixture.RunAsync(ranged ? TheWholeRange : null);

        result.Success.Should().BeTrue();
        fixture.Publisher.TempBasalBatches.Should().HaveCount(2);
        Ends(fixture.Publisher.TempBasalBatches[0]).Should().Equal(("1000", Utc(2026, 3, 10, 12, 0, 0)), ("1010", null));
        Ends(fixture.Publisher.TempBasalBatches[1]).Should().Equal(
            ("1400", Utc(2026, 5, 10, 14, 0, 0)), ("1410", Utc(2026, 5, 20, 14, 0, 0)));
        fixture.Publisher.TempBasalsReconciled.Should().Equal(true, true);
        result.UnansweredDays.Should().Equal(MiddleDays);
        result.Message.Should().Contain("The pump log was not answered for 2026-03-29 to 2026-04-25.");
    }

    [Fact]
    public async Task A_log_answered_whole_is_one_batch_with_no_end_left_out_and_names_no_days()
    {
        var fixture = OverThreeWindows(BasalsInThreeWindows, _ => null);

        var result = await fixture.RunAsync();

        fixture.Publisher.TempBasalBatches.Should().ContainSingle().Which.Should().OnlyContain(span => span.EndTimestamp != null);
        result.UnansweredDays.Should().BeEmpty();
        result.Message.Should().BeEmpty();
    }

    [Fact]
    public async Task The_newest_basal_has_no_end_when_the_window_after_it_was_not_answered()
    {
        var fixture = OverThreeWindows(BasalsInThreeWindows, Refusing(HttpStatusCode.Forbidden, LastWindow));

        await fixture.RunAsync();

        Ends(fixture.Publisher.TempBasalBatches.Should().ContainSingle().Which).Should().Equal(
            ("1000", Utc(2026, 3, 10, 12, 0, 0)), ("1010", Utc(2026, 4, 5, 12, 0, 0)), ("1200", null));
    }

    [Fact]
    public async Task A_window_unanswered_before_every_basal_cuts_no_span()
    {
        var fixture = OverThreeWindows([.. BasalsInThreeWindows.Skip(3)], Refusing(HttpStatusCode.Forbidden, MiddleWindow));

        await fixture.RunAsync();

        fixture.Publisher.TempBasalBatches.Should().ContainSingle().Which.Should().OnlyContain(span => span.EndTimestamp != null);
    }

    /// <summary>
    /// The pump's date was set a month ahead on 10 March and back a day later, so what it logged between the two basals
    /// lies under dates that were not answered, though both basals are in one window.
    /// </summary>
    [Fact]
    public async Task A_basal_the_pump_logged_before_its_date_ran_into_an_unanswered_window_has_no_end()
    {
        string[] sets =
        [
            Logs.Event(14, 1100, "2026-03-10T09:00:00", """{"datePrior": 6643, "dateAfter": 6674}"""),
            Logs.Event(14, 1300, "2026-04-11T09:00:00", """{"datePrior": 6675, "dateAfter": 6644}"""),
        ];
        string[] log = [Logs.Basal(1010, "2026-03-10T08:00:00"), Logs.Basal(1310, "2026-03-11T10:00:00"), Logs.Basal(1320, "2026-03-11T11:00:00")];

        var cut = OverThreeWindows(log, Refusing(HttpStatusCode.Forbidden, MiddleWindow), clockChanges: sets);
        await cut.RunAsync();
        var whole = OverThreeWindows(log, _ => null, clockChanges: sets);
        await whole.RunAsync();

        Ends(cut.Publisher.TempBasals).Should().StartWith([("1010", (DateTime?)null), ("1310", Utc(2026, 3, 11, 15, 0, 0))]);
        Ends(whole.Publisher.TempBasals).Should().StartWith([("1010", (DateTime?)Utc(2026, 3, 11, 14, 0, 0))]);
        // A stored row can hold a nearer end, from a read of the dates the pump was set to in between.
        whole.Publisher.CorrectedTempBasals.Select(corrected => corrected.Span.LegacyId).Should().Equal("tandem_basal_1310");
    }

    /// <summary>The pump's date was set past the unanswered window and back, so it logged nothing under those dates.</summary>
    [Fact]
    public async Task A_basal_ends_at_the_next_when_the_date_of_the_pump_only_skipped_an_unanswered_window()
    {
        string[] sets =
        [
            Logs.Event(14, 1100, "2026-03-10T09:00:00", """{"datePrior": 6643, "dateAfter": 6704}"""),
            Logs.Event(14, 1300, "2026-05-10T10:00:00", """{"datePrior": 6704, "dateAfter": 6643}"""),
        ];
        string[] log = [Logs.Basal(1010, "2026-03-10T08:00:00"), Logs.Basal(1310, "2026-03-10T11:00:00")];
        var fixture = OverThreeWindows(log, Refusing(HttpStatusCode.Forbidden, MiddleWindow), clockChanges: sets);

        await fixture.RunAsync();

        Ends(fixture.Publisher.TempBasals).Should().StartWith([("1010", (DateTime?)Utc(2026, 3, 10, 15, 0, 0))]);
    }

    [Fact]
    public async Task A_recorrection_keeps_the_stored_end_of_the_basal_before_an_unanswered_window()
    {
        var fixture = OverThreeWindows(BasalsInThreeWindows, Refusing(HttpStatusCode.Forbidden, MiddleWindow));

        await fixture.RunAsync(SyncRequest.Recorrection(Utc(2026, 3, 1, 0, 0, 0), Utc(2026, 5, 20, 0, 0, 0)));

        fixture.Publisher.TempBasalsKeepLengthOf.Should().ContainSingle().Which.Should().BeEquivalentTo("tandem_basal_1010", "tandem_basal_1410");
    }

    [Fact]
    public async Task An_exercise_is_not_ended_by_a_stop_from_the_far_side_of_an_unanswered_window()
    {
        string[] log =
        [
            StartExercise(1010, "2026-03-10T08:00:00"), StopExercise(1020, "2026-03-10T09:00:00"),
            StartExercise(1030, "2026-03-28T23:30:00"),
            StopExercise(1400, "2026-05-10T09:00:00"),
            StartExercise(1410, "2026-05-10T10:00:00"), StopExercise(1420, "2026-05-10T11:00:00"),
        ];
        var fixture = OverThreeWindows(log, Refusing(HttpStatusCode.Forbidden, MiddleWindow));

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Publisher.StateSpans.Select(span => span.OriginalId).Should().Equal("tandem_usermode_1010", "tandem_usermode_1410");
    }

    [Fact]
    public async Task A_range_names_only_its_own_days_among_those_not_answered()
    {
        var fixture = OverThreeWindows(BasalsInThreeWindows, Refusing(HttpStatusCode.Forbidden, "pump-logs"));

        var result = await fixture.RunAsync(new SyncRequest { From = Utc(2026, 4, 1, 0, 0, 0), To = Utc(2026, 4, 30, 0, 0, 0) });

        StartDates(fixture).Should().Equal("2026-03-31", "2026-04-28");
        result.UnansweredDays.Should().Equal(new UnansweredDays(new DateOnly(2026, 4, 1), new DateOnly(2026, 4, 30)));
    }

    [Fact]
    public async Task A_history_read_names_the_windows_that_were_not_answered()
    {
        var fixture = OverThreeWindows(BasalsInThreeWindows, Refusing(HttpStatusCode.Forbidden, MiddleWindow));
        var windows = new List<TandemWindowRead>();

        var history = await fixture.ReadHistoryAsync([(new DateOnly(2026, 3, 1), new DateOnly(2026, 5, 20))], windows.Add);

        history!.Unanswered.Should().Equal(new TandemUnansweredWindow(new DateTime(2026, 3, 29), new DateTime(2026, 4, 25)));
        windows.Select(window => window.Answered).Should().Equal(true, false, true);
        Ends(history.Records.Basals!.Value.Spans).Should().Contain(("1010", null));
    }

    [Theory]
    [InlineData(503, ConnectorSyncReason.SourceUnavailable)]
    [InlineData(501, ConnectorSyncReason.SourceUnavailable)]
    [InlineData(null, ConnectorSyncReason.SourceUnreachable)]
    [InlineData(0, ConnectorSyncReason.SourceUnreachable)]
    public async Task A_window_that_meets_a_fault_fails_the_run_and_is_counted_and_the_other_windows_are_stored(
        int? status, ConnectorSyncReason reason)
    {
        var fixture = OverThreeWindows(
            ThreeWindowLog,
            status switch { null => TimingOut(MiddleWindow), 0 => Unreachable(MiddleWindow), { } code => Refusing((HttpStatusCode)code, MiddleWindow) });

        var result = await fixture.RunAsync();

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(reason);
        result.Errors.Should().Equal("The pump log was not answered for 2026-03-29 to 2026-04-25.");
        result.UnansweredDays.Should().Equal(MiddleDays);
        fixture.Publisher.SensorGlucoses.Select(r => r.Timestamp).Should().Equal(
            Utc(2026, 3, 5, 12, 0, 0), Utc(2026, 5, 10, 12, 0, 0));
        PositionOf(fixture).Should().Be(new TandemPosition(
            0, 1010, Utc(2026, 3, 10, 12, 0, 0), Unanswered: new TandemFailedSyncs("2026-03-29", 1, SyncedAt)));
    }

    [Fact]
    public async Task A_window_that_meets_a_fault_for_a_day_is_given_up_and_the_run_that_does_so_succeeds()
    {
        var clock = At(5, 20, 15);
        var fixture = OverThreeWindows(ThreeWindowLog, Refusing(HttpStatusCode.ServiceUnavailable, MiddleWindow), clock);
        for (var failed = 1; failed < TandemFailedSyncs.Limit; failed++)
        {
            (await fixture.RunAsync()).Success.Should().BeFalse();
            PositionOf(fixture).Unanswered!.Count.Should().Be(failed);
            clock.Advance(SpreadOverADay);
        }

        var last = await fixture.RunAsync();

        last.Success.Should().BeTrue();
        last.UnansweredDays.Should().Equal(MiddleDays);
        PositionOf(fixture).Should().Be(new TandemPosition(0, 1300, Utc(2026, 5, 10, 12, 0, 0), NotBefore: Utc(2026, 4, 26, 0, 0, 0)));
    }

    [Fact]
    public async Task A_source_that_is_out_for_days_is_given_up_for_no_window_and_read_from_there_once_it_answers()
    {
        var clock = At(5, 20, 15);
        var fixture = OverThreeWindows(ThreeWindowLog, Refusing(HttpStatusCode.ServiceUnavailable, "pump-logs"), clock);
        for (var i = 0; i < TandemFailedSyncs.Limit * 2; i++)
        {
            var result = await fixture.RunAsync();

            (result.Success, result.Reason).Should().Be((false, ConnectorSyncReason.SourceUnavailable));
            result.UnansweredDays.Should().Equal(new UnansweredDays(new DateOnly(2026, 3, 1), new DateOnly(2026, 5, 20)));
            PositionOf(fixture).Should().Be(new TandemPosition(0, 0, Utc(2026, 3, 1, 0, 0, 0)));
            clock.Advance(SpreadOverADay);
        }

        StartDates(fixture).Take(5).Should().Equal(
            ["2026-03-01", "2026-03-29", "2026-05-20", "2026-04-26", "2026-03-01"],
            "a round stops at two faults, and the next starts with the window that had no turn");
        var after = OverThreeWindows(ThreeWindowLog, _ => null);
        after.State.Vendor[PositionKey] = fixture.State.Vendor[PositionKey];
        (await after.RunAsync()).Success.Should().BeTrue();
        after.Publisher.SensorGlucoses.Should().HaveCount(3);
    }

    /// <summary>An ordinary run asks for one window, from its resume point to now.</summary>
    [Fact]
    public async Task The_one_window_of_a_run_is_given_up_after_a_day_when_the_newest_day_alone_is_answered()
    {
        var clock = At(5, 20, 15);
        var fixture = new Fixture(
            PumperUpTo("2026-05-20T10:00:00"),
            PumpLogsOf(Logs.Cgm(1000, "2026-05-15T08:00:00", "2026-05-15T08:00:00", 120), Logs.Cgm(1100, "2026-05-20T08:00:00", "2026-05-20T08:00:00", 130)),
            latestEntry: Utc(2026, 5, 15, 12, 0, 0), latestTreatment: Utc(2026, 5, 15, 12, 0, 0), clock: clock)
        {
            Answers = Refusing(HttpStatusCode.ServiceUnavailable, "startDate=2026-05-15"),
        };
        for (var failed = 1; failed < TandemFailedSyncs.Limit; failed++)
        {
            (await fixture.RunAsync()).Success.Should().BeFalse();
            PositionOf(fixture).Unanswered!.Count.Should().Be(failed);
            clock.Advance(SpreadOverADay);
        }

        (await fixture.RunAsync()).Success.Should().BeTrue();
        PositionOf(fixture).NotBefore.Should().Be(Utc(2026, 5, 20, 0, 0, 0));
        fixture.Publisher.SensorGlucoses.Should().BeEmpty();

        (await fixture.RunAsync()).Success.Should().BeTrue();
        fixture.Publisher.SensorGlucoses.Select(r => r.Timestamp).Should().Equal(Utc(2026, 5, 20, 12, 0, 0));
    }

    /// <summary>All tenants share the client's circuit, so another tenant's faults can open it.</summary>
    [Fact]
    public async Task A_window_the_open_circuit_of_the_client_held_back_is_not_counted()
    {
        var fixture = OverThreeWindows(ThreeWindowLog, request =>
            request.Contains(MiddleWindow) ? throw new Polly.CircuitBreaker.BrokenCircuitException() : null);

        (await fixture.RunAsync()).Reason.Should().Be(ConnectorSyncReason.SourceUnavailable);

        fixture.Publisher.SensorGlucoses.Should().HaveCount(2);
        PositionOf(fixture).Unanswered.Should().BeNull();
    }

    [Fact]
    public async Task A_fault_that_passes_is_asked_again_in_the_same_run()
    {
        var asked = 0;
        var fixture = OverThreeWindows(ThreeWindowLog, request =>
            request.Contains(MiddleWindow) && ++asked < 3 ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("") } : null);

        var result = await fixture.RunAsync();

        result.Success.Should().BeTrue();
        result.UnansweredDays.Should().BeEmpty();
        StartDates(fixture).Should().Equal("2026-03-01", "2026-03-29", "2026-04-26", "2026-03-29", "2026-03-29");
        fixture.Publisher.SensorGlucoses.Should().HaveCount(3);
    }

    [Fact]
    public async Task A_range_that_meets_a_fault_with_no_position_holds_the_next_sync_at_the_window()
    {
        var fixture = OverThreeWindows(ThreeWindowLog, Refusing(HttpStatusCode.ServiceUnavailable, "startDate=2026-03-01"));

        (await fixture.RunAsync(TheWholeRange)).Success.Should().BeFalse();

        PositionOf(fixture).At.Should().Be(Utc(2026, 3, 1, 0, 0, 0));
        PositionOf(fixture).Unanswered.Should().BeNull();
    }

    [Fact]
    public async Task A_range_names_the_day_after_it_when_a_basal_at_its_edge_needed_it()
    {
        var fixture = OverThreeWindows(
            [Logs.Basal(1000, "2026-04-10T08:00:00"), Logs.Basal(1010, "2026-04-27T15:00:00")],
            Refusing(HttpStatusCode.Forbidden, "startDate=2026-04-28"));

        var result = await fixture.RunAsync(new SyncRequest { From = Utc(2026, 4, 1, 0, 0, 0), To = Utc(2026, 4, 27, 0, 0, 0) });

        Ends(fixture.Publisher.TempBasals).Last().Should().Be(("1010", null));
        result.UnansweredDays.Should().Equal(new UnansweredDays(new DateOnly(2026, 4, 28), new DateOnly(2026, 4, 28)));
    }

    [Fact]
    public async Task Windows_that_meet_a_fault_apart_do_not_stop_the_read()
    {
        var fixture = new Fixture(PumperUpTo("2026-05-20T10:00:00", first: "2026-01-01T00:00:00"), PumpLogsOf(ThreeWindowLog), clock: At(5, 20, 15))
        {
            Answers = Refusing(HttpStatusCode.ServiceUnavailable, "startDate=2026-01-01", "startDate=2026-02-26"),
        };

        await fixture.RunAsync(new SyncRequest { From = Utc(2026, 1, 1, 0, 0, 0), To = Utc(2026, 5, 20, 0, 0, 0) });

        StartDates(fixture).Distinct().Should().Equal("2026-01-01", "2026-01-29", "2026-02-26", "2026-03-26", "2026-04-23");
    }

    [Fact]
    public async Task Windows_that_are_refused_do_not_stop_the_read()
    {
        var fixture = OverThreeWindows(ThreeWindowLog, Refusing(HttpStatusCode.Forbidden, "startDate=2026-03-"));

        await fixture.RunAsync();

        fixture.Publisher.SensorGlucoses.Should().ContainSingle();
    }

    [Fact]
    public async Task A_source_that_limits_the_rate_to_the_last_round_ends_the_run_and_counts_against_no_window()
    {
        var fixture = OverThreeWindows(ThreeWindowLog, Refusing(HttpStatusCode.TooManyRequests, MiddleWindow));

        var result = await fixture.RunAsync();

        result.Reason.Should().Be(ConnectorSyncReason.RateLimited);
        StartDates(fixture).Should().Equal("2026-03-01", "2026-03-29", "2026-04-26", "2026-03-29", "2026-03-29");
        fixture.Publisher.PublishedAnything.Should().BeFalse();
        fixture.State.Vendor.Should().NotContainKey(PositionKey);
    }

    [Fact]
    public async Task A_window_whose_rate_limit_passes_is_read_in_the_same_run()
    {
        var asked = 0;
        var fixture = OverThreeWindows(ThreeWindowLog, request =>
            request.Contains(MiddleWindow) && asked++ == 0 ? new HttpResponseMessage(HttpStatusCode.TooManyRequests) { Content = new StringContent("") } : null);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Publisher.SensorGlucoses.Should().HaveCount(3);
    }

    [Theory]
    [InlineData("""{"pumps": []}""", "11111111", ConnectorSyncReason.TandemNoPump)]
    [InlineData("""{"pumps": []}""", "2222222", ConnectorSyncReason.TandemNoPump)]
    [InlineData("""{"pumps": null}""", "11111111", ConnectorSyncReason.AnswerUnreadable)]
    [InlineData("{}", "2222222", ConnectorSyncReason.AnswerUnreadable)]
    [InlineData("null", "11111111", ConnectorSyncReason.AnswerUnreadable)]
    [InlineData(null, "2222222", ConnectorSyncReason.TandemPumpUnknown)]
    public async Task A_run_that_finds_no_pump_to_follow_fails_and_says_why(string? pumper, string serial, ConnectorSyncReason reason)
    {
        var result = await new Fixture(pumper, pumpSerialNumber: serial).RunAsync();

        result.Success.Should().BeFalse();
        result.Reason.Should().Be(reason);
    }

    private static string WithoutTime(string logEvent) =>
        System.Text.RegularExpressions.Regex.Replace(logEvent, "\"pumpDateTime\": \"[^\"]*\"", "\"pumpDateTime\": null");

    /// <summary>One run over 14 to 18 May whose log is <paramref name="log"/> as it stands, with times that cannot be read.</summary>
    private static Task<(Fixture Fixture, SyncResult Result)> RunOverAsync(params string[] log) => RunOverAsync(null, log);

    private static async Task<(Fixture Fixture, SyncResult Result)> RunOverAsync(
        StoringConnectorPublisher? store, string[] log, SyncRequest? request = null)
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-18T10:00:00", first: "2026-05-10T00:00:00"), publisher: store, clock: At(5, 18, 15), timezoneOffset: 0, timeZoneId: "UTC")
        {
            Answers = request => request.Contains("pump-logs")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(PumpLogsOf(log), Encoding.UTF8, "application/json") }
                : null,
        };
        var result = await fixture.RunAsync(request);
        result.Success.Should().BeTrue();
        return (fixture, result);
    }

    [Fact]
    public async Task A_bolus_with_no_readable_time_is_counted_and_neither_stored_nor_the_pumps_position()
    {
        var (fixture, result) = await RunOverAsync(
            Logs.Cgm(1000, "2026-05-15T09:00:00", "2026-05-15T09:00:00", 120), WithoutTime(Completed(20, 1110, "2026-05-15T10:00:00", 4)));

        result.DosesUnreadable.Should().Be(1);
        result.ItemsUnreadable.Should().Be(0);
        fixture.Publisher.Boluses.Should().BeEmpty();
        PositionOf(fixture).Should().Be(new TandemPosition(0, 1000, Utc(2026, 5, 15, 9, 0, 0)));
    }

    /// <summary>The extended part, its bolus and a clock that ran ahead all name one dose, and a reading has its own key.</summary>
    [Fact]
    public async Task What_the_log_left_out_stands_under_one_key_until_a_sync_reads_it()
    {
        var store = new StoringConnectorPublisher();
        async Task SyncAsync(params string[] log) => (await RunOverAsync(store, log)).Result.Success.Should().BeTrue();
        var bolus = Completed(20, 1110, "2026-05-15T22:01:00", 1);
        var end = Completed(21, 1300, "2026-05-16T01:01:00", 3);
        var reading = Logs.Cgm(1000, "2026-05-15T09:00:00", "2026-05-15T09:00:00", 120);

        await SyncAsync(end, WithoutTime(reading));
        var dose = store.Unread.Standing.Values.Should().ContainSingle(r => r.Kind == UnreadRecordKind.Insulin).Subject;
        dose.At.Should().Be(Utc(2026, 5, 16, 1, 1, 0));
        store.Unread.Standing.Values.Should().ContainSingle(r => r.Kind == UnreadRecordKind.Record);

        foreach (var log in new string[][] { [WithoutTime(bolus), end], [Completed(20, 1110, "2026-05-19T10:00:00", 1)] })
        {
            await SyncAsync([.. log, WithoutTime(reading)]);
            store.Unread.Standing.Should().HaveCount(2).And.ContainKey(dose.Key);
            store.Unread.Standing[dose.Key].At.Should().BeNull();
        }

        await SyncAsync(bolus, end, reading);
        store.Unread.Standing.Should().BeEmpty();
    }

    /// <summary>The bolus is stored with its extended part as programmed, with its end, with its immediate part alone, or not.</summary>
    [Theory]
    [InlineData("running", 0)]
    [InlineData("ended", 0)]
    [InlineData("immediate", 1)]
    [InlineData("none", 1)]
    public async Task The_end_of_an_extended_bolus_read_alone_is_a_missing_dose_unless_the_stored_bolus_has_that_part(string stored, int missing)
    {
        var store = new StoringConnectorPublisher();
        async Task<SyncResult> SyncAsync(params string[] log) => (await RunOverAsync(store, log)).Result;
        string[] given =
            [.. Request(1100, "2026-05-15T22:00:00", 0, 0, options: 1, percentNow: 25, minutes: 180), Completed(20, 1110, "2026-05-15T22:01:00", 1)];
        string[]? before = stored switch
        {
            "running" => [.. given, ExtendedPart],
            "ended" => [.. given, ExtendedPart, ExtendedEnd],
            "immediate" => given,
            _ => null,
        };
        if (before is not null)
            await SyncAsync(before);

        var result = await SyncAsync(ExtendedEnd);

        result.DosesUnreadable.Should().Be(missing);
        store.Unread.Standing.Should().HaveCount(missing);
    }

    [Fact]
    public async Task A_log_of_nothing_but_a_bolus_with_no_readable_time_counts_it()
    {
        var (fixture, result) = await RunOverAsync(WithoutTime(Completed(20, 1110, "2026-05-15T10:00:00", 4)));

        result.DosesUnreadable.Should().Be(1);
        PumpLogReads(fixture).Should().ContainSingle("no time says that it was requested the day before");
        fixture.Publisher.PublishedAnything.Should().BeFalse();
        fixture.State.Vendor.Should().NotContainKey(PositionKey);
    }

    [Fact]
    public async Task A_request_with_no_readable_time_still_says_what_its_bolus_was_for()
    {
        var (fixture, result) = await RunOverAsync(
            [.. AutomaticRequest.Select(WithoutTime), Completed(20, 1110, "2026-05-15T10:00:00", 4)]);

        result.DosesUnreadable.Should().Be(0);
        fixture.Publisher.Boluses.Should().ContainSingle().Which.Automatic.Should().BeTrue();
        fixture.Publisher.CarbIntakes.Should().ContainSingle().Which.Carbs.Should().Be(45);
    }

    [Fact]
    public async Task A_request_of_the_day_before_with_no_readable_time_still_says_what_its_bolus_was_for()
    {
        HttpResponseMessage Log(params string[] log) =>
            new(HttpStatusCode.OK) { Content = new StringContent(PumpLogsOf(log), Encoding.UTF8, "application/json") };
        var fixture = new Fixture(
            PumperUpTo("2026-05-16T10:00:00"), latestEntry: Utc(2026, 5, 16, 1, 0, 0), latestTreatment: Utc(2026, 5, 16, 1, 0, 0),
            clock: At(5, 16, 15), timezoneOffset: 0, timeZoneId: "UTC")
        {
            Answers = request => request.Contains("startDate=2026-05-15") ? Log([.. AutomaticRequest.Select(WithoutTime)])
                : request.Contains("startDate=2026-05-16") ? Log(Completed(20, 1300, "2026-05-16T00:02:00", 4.5))
                : null,
        };

        (await fixture.RunAsync()).Success.Should().BeTrue();

        fixture.Publisher.Boluses.Should().ContainSingle().Which.Automatic.Should().BeTrue();
        fixture.Publisher.CarbIntakes.Should().ContainSingle().Which.Carbs.Should().Be(45);
    }

    [Fact]
    public async Task A_clock_change_with_no_readable_time_still_moves_what_was_logged_before_it()
    {
        var (fixture, _) = await RunOverAsync(
            Logs.Cgm(1000, "2026-05-15T09:00:00", "2026-05-15T09:00:00", 120), WithoutTime(SetBackAt(1010, "2026-05-15")),
            Logs.Cgm(1020, "2026-05-16T09:00:00", "2026-05-16T09:00:00", 130));

        fixture.Publisher.SensorGlucoses.Select(reading => reading.Timestamp).Should().Equal(
            Utc(2026, 5, 15, 8, 0, 0), Utc(2026, 5, 16, 9, 0, 0));
    }

    [Fact]
    public async Task The_newest_basal_has_no_end_when_one_with_no_readable_time_follows_it()
    {
        var (fixture, _) = await RunOverAsync(
            Logs.Basal(1000, "2026-05-15T09:00:00"), WithoutTime(Logs.Basal(1010, "2026-05-15T10:00:00")));

        Ends(fixture.Publisher.TempBasals).Should().Equal(("1000", null));
    }

    [Fact]
    public async Task A_basal_with_no_readable_time_is_counted_and_leaves_the_one_before_it_with_no_end()
    {
        var (fixture, result) = await RunOverAsync(
            Logs.Basal(1000, "2026-05-15T09:00:00"), WithoutTime(Logs.Basal(1010, "2026-05-15T10:00:00")),
            Logs.Basal(1020, "2026-05-15T11:00:00"));

        (result.ItemsUnreadable, result.DosesUnreadable).Should().Be((1, 0));
        fixture.Publisher.TempBasalBatches.Select(batch => Ends(batch).Single()).Should().Equal(
            ("1000", null), ("1020", Utc(2026, 5, 18, 10, 0, 0)));
    }

    [Fact]
    public async Task Records_with_no_readable_time_are_counted_for_the_types_the_run_stores()
    {
        string[] untimed =
        [
            WithoutTime(Logs.Cgm(1000, "2026-05-15T09:00:00", "2026-05-15T09:00:00", 120)),
            WithoutTime(Logs.Event(12, 1001, "2026-05-15T09:00:00", "{}")),
            WithoutTime(Logs.Event(5, 1002, "2026-05-15T09:00:00", """{"alarmId": 2}""")),
            WithoutTime(StartExercise(1003, "2026-05-15T09:00:00")),
            WithoutTime(Logs.DailyBasal(1004, "2026-05-15T09:00:00")),
            WithoutTime(Logs.Event(9999, 1005, "2026-05-15T09:00:00", "{}")),
        ];
        var (fixture, result) = await RunOverAsync(untimed);

        result.ItemsUnreadable.Should().Be(5);
        fixture.Publisher.PublishedAnything.Should().BeFalse();
    }

    [Fact]
    public async Task An_extended_part_with_no_completion_of_its_bolus_is_counted()
    {
        var (fixture, result) = await RunOverAsync(
            [.. Request(1100, "2026-05-15T22:00:00", 0, 0, options: 1, percentNow: 0, minutes: 120), Completed(21, 1300, "2026-05-16T00:01:00", 5)]);

        result.DosesUnreadable.Should().Be(1);
        fixture.Publisher.Boluses.Should().BeEmpty();
    }

    [Fact]
    public async Task A_running_extended_bolus_with_no_readable_time_is_counted_though_nothing_was_given_at_once()
    {
        var (fixture, result) = await RunOverAsync(
        [
            .. Request(1100, "2026-05-15T22:00:00", 0, 0, options: 1, percentNow: 0, minutes: 120),
            WithoutTime(Completed(20, 1110, "2026-05-15T22:01:00", 0)),
            Logs.Event(59, 1111, "2026-05-15T22:01:00", """{"bolusId": 7, "iob": 2, "bolexSize": 5}"""),
        ]);

        result.DosesUnreadable.Should().Be(1);
        fixture.Publisher.Boluses.Should().BeEmpty();
    }

    [Theory]
    [InlineData(20)]
    [InlineData(21)]
    public async Task A_dose_that_names_no_bolus_is_counted_unless_it_gave_nothing(int code)
    {
        string Unnamed(double units) => Completed(code, 1300, "2026-05-16T00:01:00", units).Replace("\"bolusId\": 7, ", "");

        (await RunOverAsync(Unnamed(5))).Result.DosesUnreadable.Should().Be(1);
        (await RunOverAsync(Unnamed(0))).Result.DosesUnreadable.Should().Be(0);
    }

    [Theory]
    [InlineData(20, 3)]
    [InlineData(21, 1)]
    public async Task A_bolus_that_lacks_the_amount_of_one_part_is_stored_with_the_other_and_counted(int lacks, double stored)
    {
        string[] parts = [Completed(20, 1110, "2026-05-15T22:01:00", 1), Completed(21, 1300, "2026-05-16T01:01:00", 3)];
        parts[lacks - 20] = System.Text.RegularExpressions.Regex.Replace(parts[lacks - 20], "\"insulinDelivered\": [0-9.]+, ", "");

        var (fixture, result) = await RunOverAsync([.. Request(1100, "2026-05-15T22:00:00", 0, 0, 1, 25, 180), .. parts]);

        fixture.Publisher.Boluses.Should().ContainSingle().Which.Insulin.Should().Be(stored);
        result.DosesUnreadable.Should().Be(1);
    }

    /// <summary>A bolus stored with one part of its amount moves with the others; a dose that names no bolus has no row to move.</summary>
    [Fact]
    public async Task A_recorrection_tells_the_doses_it_moved_from_those_it_could_not_name()
    {
        var (_, result) = await RunOverAsync(
            null,
            [
                .. Request(1100, "2026-05-15T22:00:00", 0, 0, 1, 25, 180),
                Completed(20, 1110, "2026-05-15T22:01:00", 1),
                System.Text.RegularExpressions.Regex.Replace(
                    Completed(21, 1300, "2026-05-16T01:01:00", 3), "\"insulinDelivered\": [0-9.]+, ", ""),
                Completed(20, 1400, "2026-05-16T03:00:00", 5).Replace("\"bolusId\": 7, ", ""),
            ],
            SyncRequest.Recorrection(Utc(2026, 5, 14, 0, 0, 0), Utc(2026, 5, 18, 0, 0, 0)));

        (result.DosesUnreadable, result.DosesRedated).Should().Be((2, 1));
    }

    [Fact]
    public async Task A_bolus_the_pump_dated_ahead_of_now_is_counted()
    {
        var (fixture, result) = await RunOverAsync(
            Logs.Basal(1000, "2026-05-15T09:00:00"), Completed(20, 1300, "2026-05-19T10:00:00", 4));

        result.DosesUnreadable.Should().Be(1);
        fixture.Publisher.Boluses.Should().BeEmpty();
    }

    /// <summary>A range of one type stores the others from the resume point on, so it counts their doses from there.</summary>
    [Theory]
    [InlineData("2026-05-14T10:00:00", 0)]
    [InlineData("2026-05-17T10:00:00", 1)]
    public async Task A_dose_left_out_is_counted_only_from_where_its_type_is_stored(string at, int counted)
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-18T10:00:00", first: "2026-05-01T00:00:00"), PumpLogsOf(Completed(21, 1300, at, 5)),
            latestEntry: Utc(2026, 5, 16, 12, 0, 0), latestTreatment: Utc(2026, 5, 16, 12, 0, 0),
            clock: At(5, 18, 15), timezoneOffset: 0, timeZoneId: "UTC");

        var result = await fixture.RunAsync(new SyncRequest
        {
            From = Utc(2026, 5, 13, 0, 0, 0),
            To = Utc(2026, 5, 18, 0, 0, 0),
            DataTypes = [SyncDataType.Glucose],
        });

        result.DosesUnreadable.Should().Be(counted);
    }

    [Fact]
    public async Task Owed_days_that_meet_a_fault_are_named_and_fail_no_sync()
    {
        var fixture = ReadingsSinceJanuary(
            Utc(2026, 1, 1, 12, 0, 0), leavesUnanswered: "startDate=2026-04-14", unansweredWith: HttpStatusCode.ServiceUnavailable);
        await fixture.RunAsync(FromMayTenth);

        var result = await fixture.RunScheduledAsync();

        result.Success.Should().BeTrue();
        result.UnansweredDays.Should().Equal(new UnansweredDays(new DateOnly(2026, 4, 15), new DateOnly(2026, 5, 10)));
        result.Message.Should().Contain("The pump log was not answered for 2026-04-15 to 2026-05-10.");
    }

    [Fact]
    public async Task A_dose_left_out_is_not_counted_by_a_run_that_stores_no_boluses_or_a_range_it_is_outside_of()
    {
        string[] log = [Completed(21, 1300, "2026-05-15T10:00:00", 5)];
        Fixture Of(SyncDataType[]? only = null) => new(
            PumperUpTo("2026-05-18T10:00:00"), PumpLogsOf(log), clock: At(5, 18, 15), timezoneOffset: 0, timeZoneId: "UTC", only: only);

        (await Of([SyncDataType.CarbIntake]).RunAsync()).DosesUnreadable.Should().Be(0);
        (await Of().RunAsync(new SyncRequest { From = Utc(2026, 5, 16, 0, 0, 0), To = Utc(2026, 5, 17, 0, 0, 0) })).DosesUnreadable.Should().Be(0);
        (await Of().RunAsync(new SyncRequest { From = Utc(2026, 5, 15, 0, 0, 0), To = Utc(2026, 5, 16, 0, 0, 0) })).DosesUnreadable.Should().Be(1);
    }
}
