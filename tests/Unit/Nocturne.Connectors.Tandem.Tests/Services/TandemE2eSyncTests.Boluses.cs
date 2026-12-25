using System.Text.Json;
using FluentAssertions;
using Nocturne.Connectors.Core.Models;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Tests.Shared.Connectors;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.Services;

/// <summary>
/// A bolus whose events lie on both sides of midnight is stored whole, whichever runs read it. The pump and the times
/// below are on UTC.
/// </summary>
public partial class TandemE2eSyncTests
{
    private const string BolusEventsOnly = "eventCodes=20%2C21%2C59%2C64%2C65%2C66";
    private const string BolusId = "tandem_bolus_7";

    private static string[] Request(long sequenceNumber, string at, int carbs, int glucose, int options, int percentNow, int minutes) =>
    [
        Logs.Event(64, sequenceNumber, at,
            $$"""{"bolusId": 7, "bolusType": 1, "correctionBolusIncluded": 0, "carbAmount": {{carbs}}, "bg": {{glucose}}, "iob": 1.5, "carbRatio": 10000}"""),
        Logs.Event(65, sequenceNumber + 1, at,
            $$"""{"bolusId": 7, "options": {{options}}, "standardPercent": {{percentNow}}, "duration": {{minutes}}, "userOverride": 0, "declinedCorrection": 0}"""),
        Logs.Event(66, sequenceNumber + 2, at,
            """{"bolusId": 7, "foodBolusSize": 4, "correctionBolusSize": 0, "totalBolusSize": 4}"""),
    ];

    /// <summary>The end of the bolus (20), or of its extended part (21).</summary>
    private static string Completed(int code, long sequenceNumber, string at, double units) =>
        Logs.Event(code, sequenceNumber, at,
            FormattableString.Invariant($$"""{"completionStatus": 3, "bolusId": 7, "iob": 2, "insulinDelivered": {{units}}, "insulinRequested": {{units}}}"""));

    private static string[] AutomaticRequest => Request(1100, "2026-05-15T23:58:00", 45, 151, options: 3, percentNow: 100, minutes: 0);

    /// <summary>1 U at once and 3 U over three hours.</summary>
    private static string[] ExtendedStart =>
        [.. Request(1100, "2026-05-15T22:00:00", 0, 0, options: 1, percentNow: 25, minutes: 180), Completed(20, 1110, "2026-05-15T22:01:00", 1)];

    /// <summary>The extended part starts right after the part given at once.</summary>
    private static string ExtendedPart =>
        Logs.Event(59, 1111, "2026-05-15T22:01:00", """{"bolusId": 7, "selectedIob": 1, "iob": 2, "bolexSize": 3}""");

    private static string ExtendedEnd => Completed(21, 1300, "2026-05-16T01:01:00", 3);

    /// <summary>One scheduled run at <paramref name="time"/>, which finds what the pump had logged by then.</summary>
    private static async Task<Fixture> RunAtAsync(
        StoringConnectorPublisher store, string time, IEnumerable<string> log, string? leavesUnanswered = null,
        string first = "2026-05-10T00:00:00")
    {
        var now = DateTime.SpecifyKind(DateTime.Parse(time, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc);
        var logged = Enumerable.Range(0, 12 * 24 * 3)
            .Select(i => Utc(2026, 5, 15, 0, 0, 0).AddMinutes(5 * i))
            .Select((at, i) => Logs.Basal(at < Utc(2026, 5, 15, 22, 0, 0) ? 100 + i : 2000 + i, $"{at:yyyy-MM-ddTHH:mm:ss}"))
            .Concat(log)
            .Where(entry => string.CompareOrdinal(TimeOf(entry), $"{now:yyyy-MM-ddTHH:mm:ss}") <= 0)
            .OrderBy(TimeOf, StringComparer.Ordinal)
            .ToArray();
        var fixture = new Fixture(
            PumperUpTo(TimeOf(logged[^1]), first), PumpLogsOf(logged), clock: At(now.Month, now.Day, now.Hour, now.Minute),
            publisher: store, timezoneOffset: 0, timeZoneId: "UTC", leavesUnanswered: leavesUnanswered);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        store.Watermark = now;
        return fixture;

        static string TimeOf(string entry) =>
            JsonDocument.Parse(entry).RootElement.GetProperty("pumpDateTime").GetString()!;
    }

    private static T? StoredAs<T>(StoringConnectorPublisher store, string key) where T : class =>
        store.Stored.GetValueOrDefault((typeof(T).Name, key)) as T;

    [Fact]
    public async Task An_extended_bolus_that_ends_the_next_day_is_stored_with_both_parts()
    {
        var store = new StoringConnectorPublisher();
        string[] log = [.. ExtendedStart, ExtendedEnd];

        await RunAtAsync(store, "2026-05-15T22:05:00", log);
        StoredAs<Bolus>(store, BolusId)!.Insulin.Should().Be(1);
        await RunAtAsync(store, "2026-05-16T00:30:00", log);
        var ended = await RunAtAsync(store, "2026-05-16T01:05:00", log);
        await RunAtAsync(store, "2026-05-16T09:00:00", log);

        var bolus = StoredAs<Bolus>(store, BolusId)!;
        bolus.Insulin.Should().Be(4);
        bolus.Programmed.Should().Be(4);
        bolus.ImmediateInsulin.Should().Be(1);
        bolus.BolusType.Should().Be(BolusType.Dual);
        bolus.Duration.Should().Be(180);
        bolus.Timestamp.Should().Be(Utc(2026, 5, 15, 22, 1, 0));
        StoredAs<BolusCalculation>(store, "tandem_boluscalc_7")!.InsulinProgrammed.Should().Be(4);
        PumpLogReads(ended).Should().SatisfyRespectively(
            main => main.Should().Contain(Days("2026-05-16", "2026-05-16")),
            held => held.Should().Contain(Days("2026-05-15", "2026-05-15")).And.EndWith(BolusEventsOnly));
    }

    [Theory]
    [InlineData(3, 180)]
    [InlineData(1.5, 90)]
    public async Task A_running_extended_bolus_is_stored_as_programmed_and_then_as_it_ended(double given, double ranFor)
    {
        var store = new StoringConnectorPublisher();
        string[] log =
        [
            .. ExtendedStart, ExtendedPart,
            Logs.Event(21, 1300, "2026-05-16T01:01:00",
                FormattableString.Invariant($$"""{"completionStatus": 0, "bolusId": 7, "iob": 2, "insulinDelivered": {{given}}, "insulinRequested": 3}""")),
        ];

        await RunAtAsync(store, "2026-05-15T22:05:00", log);
        ShouldBe(4, null, 180);
        await RunAtAsync(store, "2026-05-16T00:30:00", log);
        ShouldBe(4, null, 180);
        await RunAtAsync(store, "2026-05-16T01:05:00", log);
        ShouldBe(1 + given, 1 + given, ranFor);
        await RunAtAsync(store, "2026-05-16T09:00:00", log);
        ShouldBe(1 + given, 1 + given, ranFor);

        void ShouldBe(double insulin, double? delivered, double minutes)
        {
            var bolus = StoredAs<Bolus>(store, BolusId)!;
            (bolus.Insulin, bolus.Delivered, bolus.Programmed).Should().Be((insulin, delivered, 4));
            (bolus.BolusType, bolus.ImmediateInsulin, bolus.Duration).Should().Be((BolusType.Dual, 1, minutes));
        }
    }

    /// <summary>An older version did not note the start of the extended part, so each of the read and the row holds an event the other lacks.</summary>
    [Fact]
    public async Task A_stopped_square_bolus_keeps_the_length_it_ran_when_it_is_read_again_without_its_end()
    {
        var store = new StoringConnectorPublisher();
        string[] log =
        [
            .. Request(1100, "2026-05-15T22:00:00", 0, 0, options: 1, percentNow: 0, minutes: 180),
            Completed(20, 1110, "2026-05-15T22:01:00", 0), ExtendedPart,
            Logs.Event(21, 1300, "2026-05-15T23:01:00",
                """{"completionStatus": 0, "bolusId": 7, "iob": 2, "insulinDelivered": 1, "insulinRequested": 3}"""),
        ];
        await RunAtAsync(store, "2026-05-15T23:05:00", log);
        StoredAs<Bolus>(store, BolusId)!.PumpRecordId = "1110,1100,1101,1102,1300";

        await RunAtAsync(store, "2026-05-15T23:10:00", log[..^1]);

        var bolus = StoredAs<Bolus>(store, BolusId)!;
        (bolus.Insulin, bolus.Duration, bolus.BolusType, bolus.ImmediateInsulin).Should().Be((1, 60, BolusType.Square, null));
    }

    /// <summary>The end is read alone, so the length it ran comes from the stored plan.</summary>
    [Fact]
    public async Task The_early_end_of_a_running_bolus_is_put_together_with_its_stored_plan_when_its_request_is_not_answered()
    {
        var store = new StoringConnectorPublisher();
        string[] log =
        [
            .. Request(1100, "2026-05-15T23:59:00", 45, 151, options: 1, percentNow: 25, minutes: 180),
            Completed(20, 1300, "2026-05-16T00:01:00", 1),
            Logs.Event(59, 1301, "2026-05-16T00:01:00", """{"bolusId": 7, "selectedIob": 1, "iob": 2, "bolexSize": 3}"""),
            Logs.Event(21, 1400, "2026-05-16T01:01:00",
                """{"completionStatus": 0, "bolusId": 7, "iob": 2, "insulinDelivered": 1, "insulinRequested": 3}"""),
        ];
        await RunAtAsync(store, "2026-05-16T00:05:00", log);
        await RunAtAsync(store, "2026-05-16T00:10:00", log, leavesUnanswered: "startDate=2026-05-15");
        StoredAs<Bolus>(store, BolusId)!.Insulin.Should().Be(4, "a read without the request knows less than the stored bolus");

        await RunAtAsync(store, "2026-05-16T01:05:00", log, leavesUnanswered: "startDate=2026-05-15");

        var bolus = StoredAs<Bolus>(store, BolusId)!;
        (bolus.Insulin, bolus.Delivered, bolus.Programmed, bolus.ImmediateInsulin, bolus.Duration).Should().Be((2, 2, 4, 1, 60));
    }

    [Fact]
    public async Task A_bolus_completed_the_day_after_its_request_is_stored_with_what_the_request_said()
    {
        var store = new StoringConnectorPublisher();
        string[] log = [.. AutomaticRequest, Completed(20, 1300, "2026-05-16T00:08:00", 4.5)];

        await RunAtAsync(store, "2026-05-16T00:07:00", log);
        await RunAtAsync(store, "2026-05-16T00:20:00", log);

        ShouldBeTheAutomaticBolus(store);
    }

    [Fact]
    public async Task A_bolus_stored_whole_stays_so_when_a_run_reads_only_the_day_it_ended_on()
    {
        var store = new StoringConnectorPublisher();
        string[] log = [.. AutomaticRequest, Completed(20, 1300, "2026-05-16T00:02:00", 4.5)];

        await RunAtAsync(store, "2026-05-16T00:03:00", log);
        await RunAtAsync(store, "2026-05-16T00:10:00", log);
        await RunAtAsync(store, "2026-05-16T00:20:00", log);

        ShouldBeTheAutomaticBolus(store);
    }

    private static void ShouldBeTheAutomaticBolus(StoringConnectorPublisher store)
    {
        var bolus = StoredAs<Bolus>(store, BolusId)!;
        bolus.Insulin.Should().Be(4.5);
        bolus.Automatic.Should().BeTrue();
        bolus.BolusType.Should().Be(BolusType.Normal);
        StoredAs<CarbIntake>(store, "tandem_carb_7")!.Carbs.Should().Be(45);
        var calculation = StoredAs<BolusCalculation>(store, "tandem_boluscalc_7")!;
        calculation.BloodGlucoseInput.Should().Be(151);
        calculation.CarbInput.Should().Be(45);
    }

    [Fact]
    public async Task A_bolus_whose_request_could_not_be_read_is_not_written_over_the_one_stored_with_it()
    {
        var store = new StoringConnectorPublisher();
        string[] log = [.. AutomaticRequest, Completed(20, 1300, "2026-05-16T00:02:00", 4.5)];
        await RunAtAsync(store, "2026-05-16T00:10:00", log);

        await RunAtAsync(store, "2026-05-16T00:20:00", log, leavesUnanswered: "startDate=2026-05-15");
        var withoutTheDay = await RunAtAsync(store, "2026-05-16T00:30:00", log.Skip(3), first: "2026-05-16T00:00:00");

        PumpLogReads(withoutTheDay).Should().ContainSingle("the pump holds nothing of the day before");
        ShouldBeTheAutomaticBolus(store);
    }

    [Fact]
    public async Task A_read_without_the_end_of_the_extended_part_is_not_written_over_the_whole_bolus()
    {
        var store = new StoringConnectorPublisher();
        await RunAtAsync(store, "2026-05-16T01:05:00", [.. ExtendedStart, ExtendedEnd]);
        store.Watermark = Utc(2026, 5, 15, 22, 0, 0);
        VendorOf(store).Remove(PositionKey);

        await RunAtAsync(store, "2026-05-16T01:10:00", ExtendedStart);

        StoredAs<Bolus>(store, BolusId)!.Insulin.Should().Be(4);
    }

    /// <summary>The insulin is known, so it is stored; the request is asked for until it is answered.</summary>
    [Fact]
    public async Task A_new_bolus_whose_request_was_not_answered_is_stored_and_completed_by_a_later_run()
    {
        var store = new StoringConnectorPublisher();
        string[] log = [.. AutomaticRequest, Completed(20, 1300, "2026-05-16T00:08:00", 4.5)];
        await RunAtAsync(store, "2026-05-16T00:07:00", log);

        await RunAtAsync(store, "2026-05-16T00:20:00", log, leavesUnanswered: "startDate=2026-05-15");

        StoredAs<Bolus>(store, BolusId)!.Insulin.Should().Be(4.5);
        StoredAs<BolusCalculation>(store, "tandem_boluscalc_7").Should().BeNull("a calculation once stored is not written again");
        StoredPosition(store).Unanswered!.Id.Should().Be("2026-05-15");
        StoredPosition(store).At.Should().BeBefore(Utc(2026, 5, 16, 0, 8, 0));

        // The day ends before the source answers.
        await RunAtAsync(store, "2026-05-17T06:00:00", log);

        ShouldBeTheAutomaticBolus(store);
        StoredPosition(store).Unanswered.Should().BeNull();
        StoredPosition(store).At.Should().Be(Utc(2026, 5, 17, 6, 0, 0));
    }

    [Fact]
    public async Task A_calculation_whose_messages_lie_on_both_sides_of_midnight_waits_for_the_first_of_them()
    {
        var store = new StoringConnectorPublisher { Watermark = Utc(2026, 5, 16, 0, 5, 0) };
        string[] log =
        [
            AutomaticRequest[0], .. AutomaticRequest[1..].Select(message => message.Replace("2026-05-15T23:58:00", "2026-05-16T00:00:00")),
            Completed(20, 1300, "2026-05-16T00:08:00", 4.5),
        ];

        await RunAtAsync(store, "2026-05-16T00:20:00", log, leavesUnanswered: "startDate=2026-05-15");
        StoredAs<BolusCalculation>(store, "tandem_boluscalc_7").Should().BeNull();
        await RunAtAsync(store, "2026-05-16T00:30:00", log);

        ShouldBeTheAutomaticBolus(store);
    }

    /// <summary>The pump's log starts between the messages, so no later read holds the first.</summary>
    [Fact]
    public async Task A_calculation_whose_first_message_the_pump_no_longer_holds_is_stored_as_it_is()
    {
        var store = new StoringConnectorPublisher { Watermark = Utc(2026, 5, 16, 0, 5, 0) };

        await RunAtAsync(
            store, "2026-05-16T00:20:00", [AutomaticRequest[2].Replace("2026-05-15T23:58:00", "2026-05-16T00:00:00"), Completed(20, 1300, "2026-05-16T00:08:00", 4.5)],
            first: "2026-05-16T00:00:00");

        StoredAs<BolusCalculation>(store, "tandem_boluscalc_7")!.InsulinRecommendationForCarbs.Should().Be(4);
    }

    [Fact]
    public async Task A_day_before_that_is_never_answered_is_given_up_and_not_asked_for_again()
    {
        var store = new StoringConnectorPublisher();
        string[] log = [.. AutomaticRequest, Completed(20, 1300, "2026-05-16T00:08:00", 4.5)];
        await RunAtAsync(store, "2026-05-16T00:07:00", log);

        for (var failed = 0; failed < TandemFailedSyncs.Limit; failed++)
            await RunAtAsync(
                store, $"{Utc(2026, 5, 16, 0, 20, 0).AddHours(6 * failed):yyyy-MM-ddTHH:mm:ss}", log,
                leavesUnanswered: "startDate=2026-05-15");

        StoredPosition(store).NotBefore.Should().Be(Utc(2026, 5, 16, 0, 0, 0));
        StoredPosition(store).At.Should().Be(Utc(2026, 5, 17, 0, 20, 0));

        store.Watermark = Utc(2026, 5, 16, 1, 0, 0);
        var next = await RunAtAsync(store, "2026-05-17T00:30:00", log);
        PumpLogReads(next).Should().ContainSingle();
    }

    /// <summary>Such a position starts within the day the run that gave a window up ended on, and the runs after it read that day whole.</summary>
    [Fact]
    public async Task The_day_a_give_up_ended_on_is_still_read_for_a_bolus_that_was_requested_on_it()
    {
        var store = new StoringConnectorPublisher { Watermark = Utc(2026, 5, 16, 0, 5, 0) };
        VendorOf(store)[PositionKey] = JsonSerializer.SerializeToNode(
            new TandemPosition(0, 200, Utc(2026, 5, 16, 0, 5, 0), NotBefore: Utc(2026, 5, 15, 10, 0, 0)))!;

        await RunAtAsync(store, "2026-05-16T00:20:00", [.. AutomaticRequest, Completed(20, 1300, "2026-05-16T00:08:00", 4.5)]);

        ShouldBeTheAutomaticBolus(store);
    }

    [Fact]
    public async Task A_run_with_no_position_holds_its_own_first_day_and_not_the_day_before_that_was_not_answered()
    {
        var store = new StoringConnectorPublisher { Watermark = Utc(2026, 5, 16, 0, 5, 0) };
        string[] log = [.. AutomaticRequest, Completed(20, 1300, "2026-05-16T00:08:00", 4.5)];

        await RunAtAsync(store, "2026-05-16T00:20:00", log, leavesUnanswered: "startDate=2026-05-15");
        StoredPosition(store).At.Should().Be(Utc(2026, 5, 16, 0, 0, 0));

        var next = await RunAtAsync(store, "2026-05-16T00:30:00", log, leavesUnanswered: "startDate=2026-05-15");
        StartDates(next).Should().Equal("2026-05-16", "2026-05-15");
        StoredPosition(store).Unanswered!.Count.Should().Be(2);

        await RunAtAsync(store, "2026-05-16T00:40:00", log);
        ShouldBeTheAutomaticBolus(store);
        StoredPosition(store).At.Should().Be(Utc(2026, 5, 16, 0, 40, 0));
    }

    /// <summary>1 U at 00:01 with its request the evening before, and 3 U that end when that day is not answered.</summary>
    [Fact]
    public async Task The_end_of_an_extended_bolus_is_added_to_the_stored_one_when_its_request_is_not_answered()
    {
        var store = new StoringConnectorPublisher();
        string[] log =
        [
            .. Request(1100, "2026-05-15T23:59:00", 45, 151, options: 1, percentNow: 25, minutes: 180),
            Completed(20, 1300, "2026-05-16T00:01:00", 1), Completed(21, 1400, "2026-05-16T03:00:00", 3),
        ];
        await RunAtAsync(store, "2026-05-16T00:05:00", log);

        await RunAtAsync(store, "2026-05-16T03:05:00", log, leavesUnanswered: "startDate=2026-05-15");
        ShouldBeWhole();
        await RunAtAsync(store, "2026-05-16T03:10:00", log, leavesUnanswered: "startDate=2026-05-15");
        ShouldBeWhole();
        await RunAtAsync(store, "2026-05-16T03:15:00", log);
        ShouldBeWhole();

        void ShouldBeWhole()
        {
            var bolus = StoredAs<Bolus>(store, BolusId)!;
            (bolus.Insulin, bolus.Delivered, bolus.Programmed, bolus.ImmediateInsulin).Should().Be((4, 4, 4, 1));
            (bolus.BolusType, bolus.Duration).Should().Be((BolusType.Dual, 180));
            bolus.AdditionalProperties!["notes"].Should().Be("Extended Bolus");
            bolus.PumpRecordId!.Split(',').Should().BeEquivalentTo("1300", "1100", "1101", "1102", "1400");
        }
    }

    /// <summary>The run's first day is a UTC date and the pump log goes by the pump's own.</summary>
    [Theory]
    [InlineData(-5, "2026-05-16T05:05:00", "2026-05-16T05:20:00")]
    [InlineData(12, "2026-05-16T00:05:00", "2026-05-16T00:20:00")]
    public async Task A_pump_away_from_utc_has_its_bolus_over_its_own_midnight_stored_whole(int offset, string readTo, string now)
    {
        var store = new StoringConnectorPublisher
        {
            Watermark = DateTime.SpecifyKind(DateTime.Parse(readTo, System.Globalization.CultureInfo.InvariantCulture), DateTimeKind.Utc),
        };
        var fixture = new Fixture(
            PumperUpTo("2026-05-16T12:15:00", "2026-05-10T00:00:00"),
            PumpLogsOf([.. AutomaticRequest, Completed(20, 1300, "2026-05-16T00:08:00", 4.5)]),
            clock: new Microsoft.Extensions.Time.Testing.FakeTimeProvider(DateTimeOffset.Parse(now + "Z", System.Globalization.CultureInfo.InvariantCulture)),
            publisher: store, timezoneOffset: offset);

        (await fixture.RunAsync()).Success.Should().BeTrue();

        ShouldBeTheAutomaticBolus(store);
    }

    [Theory]
    [InlineData(SyncDataType.Boluses, true)]
    [InlineData(SyncDataType.CarbIntake, true)]
    [InlineData(SyncDataType.BolusCalculations, true)]
    [InlineData(SyncDataType.TempBasals, false)]
    public async Task The_day_before_is_read_only_for_a_run_that_publishes_what_a_request_says(SyncDataType type, bool reads)
    {
        var fixture = new Fixture(
            PumperUpTo("2026-05-16T00:08:00", "2026-05-10T00:00:00"),
            PumpLogsOf([.. AutomaticRequest, Completed(20, 1300, "2026-05-16T00:08:00", 4.5)]),
            latestEntry: Utc(2026, 5, 16, 0, 5, 0), latestTreatment: Utc(2026, 5, 16, 0, 5, 0),
            clock: At(5, 16, 0, 20), timezoneOffset: 0, timeZoneId: "UTC");

        await fixture.RunAsync(new SyncRequest { DataTypes = [type] });

        PumpLogReads(fixture).Should().HaveCount(reads ? 2 : 1);
    }

    /// <summary>What else the day before holds belongs to the runs that read that day.</summary>
    [Fact]
    public async Task Of_the_day_before_only_the_bolus_that_was_still_open_is_published()
    {
        string OtherBolus(int code, long sequenceNumber, string at) =>
            Completed(code, sequenceNumber, at, 2).Replace("\"bolusId\": 7", "\"bolusId\": 6");
        var fixture = new Fixture(
            PumperUpTo("2026-05-16T00:08:00", "2026-05-10T00:00:00"),
            PumpLogsOf([
                OtherBolus(20, 900, "2026-05-15T00:01:00"), Logs.Basal(950, "2026-05-15T12:00:00"),
                .. AutomaticRequest, Completed(20, 1300, "2026-05-16T00:08:00", 4.5)]),
            latestEntry: Utc(2026, 5, 16, 0, 5, 0), latestTreatment: Utc(2026, 5, 16, 0, 5, 0),
            clock: At(5, 16, 0, 20), timezoneOffset: 0, timeZoneId: "UTC");

        await fixture.RunAsync();

        fixture.Publisher.Boluses.Should().ContainSingle().Which.LegacyId.Should().Be(BolusId);
        fixture.Publisher.TempBasals.Should().BeEmpty();
        PositionOf(fixture).SequenceNumber.Should().Be(1300);
    }

    private static TandemPosition StoredPosition(StoringConnectorPublisher store) =>
        VendorOf(store)[PositionKey].Deserialize<TandemPosition>()!;
}
