using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Mappers;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Timezones;
using Xunit;

namespace Nocturne.Connectors.Tandem.Tests.EventParser;

/// <summary>
/// A pump in New York whose clock was not moved when daylight saving ended on 2026-11-01, so it ran
/// an hour ahead until it was set back.
/// </summary>
public class TandemPumpClockTests
{
    private const string NewYork = "America/New_York";
    private static readonly TandemTimeResolver Zone = new(0, NewYork);

    private static TandemPumpEvent Logged(int code, uint seq, string wall, string json = "{}", long group = 1) =>
        TandemEventDecoder.Decode(new TandemPumpLogEvent
        {
            EventCode = code,
            SequenceGroup = group,
            SequenceNumber = seq,
            PumpDateTime = wall,
            EventProperties = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!,
        });

    private static TandemPumpEvent Basal(uint seq, string wall, long group = 1) =>
        Logged(279, seq, wall, """{"commandedRateSource": 3, "commandedRate": 800}""", group);

    private static TandemPumpEvent TimeChanged(uint seq, string wall, TimeSpan prior, TimeSpan after, long group = 1) =>
        Logged(13, seq, wall, $$"""{"timePrior": {{(long)prior.TotalMilliseconds}}, "timeAfter": {{(long)after.TotalMilliseconds}}}""", group);

    private static TandemPumpEvent DateChanged(uint seq, string wall, int prior, int after) =>
        Logged(14, seq, wall, $$"""{"datePrior": {{prior}}, "dateAfter": {{after}}}""");

    private static TandemPumpEvent DateChanged(uint seq, string wall, DateOnly prior, DateOnly after) =>
        DateChanged(seq, wall, Day(prior), Day(after));

    private static int Day(DateOnly date) => date.DayNumber - new DateOnly(2008, 1, 1).DayNumber;

    private static TimeSpan Clock(int hour, int minute, int second, int ms = 0) => new(0, hour, minute, second, ms);

    private static DateTime Utc(int month, int day, int hour, int minute) =>
        new(2026, month, day, hour, minute, 0, DateTimeKind.Utc);

    /// <summary>The clock of <paramref name="events"/>, its sets in the clock changes too, as the pump-logs API returns them.</summary>
    private static TandemPumpClock ClockOf(IReadOnlyList<TandemPumpEvent> events, TandemTimeResolver? zone = null) =>
        TandemPumpClock.Of(zone ?? Zone, events, [.. events.Where(e => e.Name is "LID_TIME_CHANGED" or "LID_DATE_CHANGED")]);

    private static List<TandemPumpEvent> SetBackOnNovemberThird() =>
    [
        Basal(100, "2026-11-03T07:00:00"),
        Basal(101, "2026-11-03T08:30:00"),
        TimeChanged(102, "2026-11-03T09:00:00", TimeSpan.FromHours(9), TimeSpan.FromHours(8)),
        Basal(103, "2026-11-03T08:10:00"),
        Basal(104, "2026-11-03T09:00:00"),
    ];

    [Fact]
    public void Events_before_a_set_back_are_read_at_the_offset_the_pump_clock_had()
    {
        var events = SetBackOnNovemberThird();
        var clock = ClockOf(events);

        events.Where(e => e.Name != "LID_TIME_CHANGED").Select(clock.ToUtc).Should().Equal(
            Utc(11, 3, 11, 0), Utc(11, 3, 12, 30), Utc(11, 3, 13, 10), Utc(11, 3, 14, 0));
        clock.Resolve(events[0]).OffsetMinutes.Should().Be(-240);
        clock.ReadingOf(events[0]).Should().Be(TandemClockReading.ClockChange);
        clock.ReadingOf(events[3]).Should().Be(TandemClockReading.Zone);
        clock.Changes.Should().ContainSingle().Which.Shift.Should().Be(TimeSpan.FromHours(-1));
    }

    [Fact]
    public void A_sets_own_time_is_read_in_the_zone()
    {
        var events = SetBackOnNovemberThird();

        var clock = ClockOf(events);

        clock.ReadingOf(events[2]).Should().Be(TandemClockReading.Zone);
        clock.ToUtc(events[2]).Should().Be(Zone.ToUtc(events[2].RawTimestampSeconds));
    }

    /// <summary>
    /// Set back an hour at 22:00 on 2026-10-31, four hours before New York leaves daylight saving, by a
    /// user who readied the pump for the change.
    /// </summary>
    private static List<TandemPumpEvent> SetBackTheEveningBeforeDaylightSavingEnds() =>
    [
        Basal(100, "2026-10-10T12:00:00"),
        Basal(101, "2026-10-31T21:50:00"),
        TimeChanged(102, "2026-10-31T22:00:00", Clock(22, 0, 0), Clock(21, 0, 0)),
        Basal(103, "2026-10-31T21:05:00"),
        Basal(104, "2026-11-01T00:59:00"),
        Basal(105, "2026-11-01T01:00:00"),
        Basal(106, "2026-11-01T01:30:00"),
        Basal(107, "2026-11-02T12:00:00"),
    ];

    [Fact]
    public void A_set_back_the_evening_before_daylight_saving_ends_moves_no_event_before_it()
    {
        var events = SetBackTheEveningBeforeDaylightSavingEnds();
        var at = events.ToDictionary(e => e.SeqNum);

        var clock = ClockOf(events);

        events.Where(e => e.Name == "LID_BASAL_DELIVERY").Select(clock.ToUtc).Should().Equal(
            Utc(10, 10, 16, 0), Utc(11, 1, 1, 50), Utc(11, 1, 2, 5), Utc(11, 1, 5, 59), Utc(11, 1, 6, 0), Utc(11, 1, 6, 30),
            Utc(11, 2, 17, 0));
        foreach (var seq in new uint[] { 100, 101, 105, 106, 107 })
            clock.ReadingOf(at[seq]).Should().Be(TandemClockReading.Zone, "seq {0} is read in the zone", seq);
        clock.ReadingOf(at[103]).Should().Be(TandemClockReading.ClockChange);
        clock.Resolve(at[103]).OffsetMinutes.Should().Be(-300, "the pump was already on standard time");
        clock.Stretches.Select(s => (s.First, s.Last, s.Ahead)).Should().Equal(
            (100u, 101u, (TimeSpan?)null), (103u, 104u, TimeSpan.FromHours(-1)), (105u, 107u, null));
    }

    [Fact]
    public void Each_event_read_is_in_the_stretch_that_holds_its_sequence_number_and_any_other_is_in_none()
    {
        var events = SetBackTheEveningBeforeDaylightSavingEnds();
        var at = events.ToDictionary(e => e.SeqNum);

        var clock = ClockOf(events);

        new uint[] { 100, 101, 103, 104, 105, 107 }.Select(seq => clock.StretchOf(at[seq])).Should().Equal(0, 0, 1, 1, 2, 2);
        clock.StretchOf(at[102]).Should().Be(-1, "the set lies between two stretches");
        clock.StretchOf(Basal(108, "2026-11-02T13:00:00")).Should().Be(-1);
        clock.StretchOf(Basal(104, "2026-11-01T00:59:00", group: 2)).Should().Be(-1);
    }

    [Fact]
    public void A_set_back_in_two_halves_the_evening_before_daylight_saving_ends_is_taken_for_the_zones_change()
    {
        List<TandemPumpEvent> events =
        [
            TimeChanged(102, "2026-10-31T22:00:00", Clock(22, 0, 0), Clock(21, 30, 0)),
            TimeChanged(103, "2026-10-31T21:31:00", Clock(21, 31, 0), Clock(21, 1, 0)),
            Basal(104, "2026-10-31T21:05:00"),
        ];

        var clock = ClockOf(events);

        clock.ToUtc(events[2]).Should().Be(Utc(11, 1, 2, 5));
    }

    [Fact]
    public void A_set_back_by_an_hour_less_the_tolerance_the_evening_before_daylight_saving_ends_is_taken_for_the_zones_change()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-10-31T12:00:00"),
            TimeChanged(101, "2026-10-31T22:00:00", Clock(22, 0, 0), Clock(22, 0, 0) - TimeSpan.FromHours(1) + DeviceClockSkew.Tolerance),
            Basal(102, "2026-10-31T21:10:00"),
        ];

        var clock = ClockOf(events);

        clock.ToUtc(events[2]).Should().Be(Utc(11, 1, 2, 10));
        clock.ReadingOf(events[0]).Should().Be(TandemClockReading.Zone);
    }

    [Fact]
    public void A_set_the_evening_before_daylight_saving_ends_that_is_not_its_size_is_read_as_the_set_it_is()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-10-31T12:00:00"),
            TimeChanged(101, "2026-10-31T22:00:00", Clock(22, 0, 0), Clock(21, 40, 0)),
            Basal(102, "2026-10-31T21:45:00"),
        ];

        var clock = ClockOf(events);

        clock.ToUtc(events[2]).Should().Be(Utc(11, 1, 1, 45));
        clock.ToUtc(events[0]).Should().Be(Utc(10, 31, 15, 40));
    }

    [Fact]
    public void A_set_back_twenty_three_hours_before_daylight_saving_ends_is_taken_for_the_zones_change()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-10-20T12:00:00"),
            TimeChanged(101, "2026-10-31T03:00:00", Clock(3, 0, 0), Clock(2, 0, 0)),
            Basal(102, "2026-10-31T02:10:00"),
        ];

        var clock = ClockOf(events);

        clock.ToUtc(events[2]).Should().Be(Utc(10, 31, 7, 10));
        clock.ReadingOf(events[0]).Should().Be(TandemClockReading.Zone);
    }

    [Fact]
    public void A_set_forward_logged_at_a_time_the_zone_skips_is_taken_for_the_zones_change()
    {
        List<TandemPumpEvent> events =
        [
            Basal(200, "2027-03-01T12:00:00"),
            TimeChanged(201, "2027-03-14T02:30:00", Clock(1, 30, 0), Clock(2, 30, 0)),
            Basal(202, "2027-03-14T02:40:00"),
            Basal(203, "2027-03-14T03:10:00"),
        ];

        var clock = ClockOf(events);

        clock.ToUtc(events[2]).Should().Be(new DateTime(2027, 3, 14, 6, 40, 0, DateTimeKind.Utc));
        clock.ToUtc(events[3]).Should().Be(new DateTime(2027, 3, 14, 7, 10, 0, DateTimeKind.Utc));
        clock.ReadingOf(events[0]).Should().Be(TandemClockReading.Zone);
    }

    [Fact]
    public void A_set_forward_the_evening_before_daylight_saving_begins_moves_no_event_before_it()
    {
        List<TandemPumpEvent> events =
        [
            Basal(200, "2027-02-20T12:00:00"),
            TimeChanged(201, "2027-03-13T22:00:00", Clock(22, 0, 0), Clock(23, 0, 0)),
            Basal(202, "2027-03-13T23:30:00"),
            Basal(203, "2027-03-14T02:30:00"),
            Basal(204, "2027-03-14T03:30:00"),
            Basal(205, "2027-03-15T12:00:00"),
        ];
        var at = events.ToDictionary(e => e.SeqNum);

        var clock = ClockOf(events);

        events.Where(e => e.Name == "LID_BASAL_DELIVERY").Select(clock.ToUtc).Should().Equal(
            new DateTime(2027, 2, 20, 17, 0, 0, DateTimeKind.Utc), new DateTime(2027, 3, 14, 3, 30, 0, DateTimeKind.Utc),
            new DateTime(2027, 3, 14, 6, 30, 0, DateTimeKind.Utc), new DateTime(2027, 3, 14, 7, 30, 0, DateTimeKind.Utc),
            new DateTime(2027, 3, 15, 16, 0, 0, DateTimeKind.Utc));
        clock.ReadingOf(at[200]).Should().Be(TandemClockReading.Zone);
        clock.Resolve(at[202]).OffsetMinutes.Should().Be(-240, "the pump was already on daylight saving time");
        clock.Stretches.Select(s => (s.First, s.Last, s.Ahead)).Should().Equal(
            (200u, 200u, (TimeSpan?)null), (202u, 203u, TimeSpan.FromHours(1)), (204u, 205u, null));
    }

    [Fact]
    public void A_set_back_the_evening_before_daylight_saving_ends_then_a_drift_fix_after_an_event_is_taken_for_the_zones_change()
    {
        List<TandemPumpEvent> events =
        [
            Basal(400, "2026-10-10T12:00:00"),
            Basal(401, "2026-10-31T21:50:00"),
            TimeChanged(402, "2026-10-31T22:00:00", Clock(22, 0, 0), Clock(21, 0, 0)),
            Basal(403, "2026-10-31T21:05:00"),
            TimeChanged(404, "2026-10-31T21:15:00", Clock(21, 15, 0), Clock(21, 13, 0)),
            Basal(405, "2026-10-31T21:20:00"),
            Basal(406, "2026-11-01T01:30:00"),
        ];
        var at = events.ToDictionary(e => e.SeqNum);

        var clock = ClockOf(events);

        clock.ReadingOf(at[400]).Should().Be(TandemClockReading.Zone);
        clock.ToUtc(at[400]).Should().Be(Utc(10, 10, 16, 0));
        clock.ToUtc(at[401]).Should().Be(Utc(11, 1, 1, 50));
        clock.ToUtc(at[403]).Should().BeCloseTo(Utc(11, 1, 2, 5), DeviceClockSkew.Tolerance);
        clock.ToUtc(at[405]).Should().Be(Utc(11, 1, 2, 20));
        clock.ToUtc(at[406]).Should().Be(Utc(11, 1, 6, 30));
    }

    [Fact]
    public void Two_half_hour_sets_back_an_hour_apart_the_evening_before_daylight_saving_ends_are_taken_for_the_zones_change()
    {
        List<TandemPumpEvent> events =
        [
            Basal(400, "2026-10-10T12:00:00"),
            TimeChanged(401, "2026-10-31T22:00:00", Clock(22, 0, 0), Clock(21, 30, 0)),
            Basal(402, "2026-10-31T21:40:00"),
            Basal(403, "2026-10-31T22:00:00"),
            TimeChanged(404, "2026-10-31T22:30:00", Clock(22, 30, 0), Clock(22, 0, 0)),
            Basal(405, "2026-10-31T22:10:00"),
            Basal(406, "2026-11-01T01:30:00"),
        ];
        var at = events.ToDictionary(e => e.SeqNum);

        var clock = ClockOf(events);

        clock.ReadingOf(at[400]).Should().Be(TandemClockReading.Zone);
        new uint[] { 400, 402, 403, 405, 406 }.Select(seq => clock.ToUtc(at[seq])).Should().Equal(
            Utc(10, 10, 16, 0), Utc(11, 1, 2, 10), Utc(11, 1, 2, 30), Utc(11, 1, 3, 10), Utc(11, 1, 6, 30));
    }

    [Fact]
    public void A_set_a_day_before_the_last_counts_toward_the_zones_change()
    {
        List<TandemPumpEvent> events =
        [
            Basal(500, "2026-10-20T12:00:00"),
            TimeChanged(501, "2026-10-30T22:30:00", Clock(22, 30, 0), Clock(22, 0, 0)),
            Basal(502, "2026-10-31T12:00:00"),
            TimeChanged(503, "2026-10-31T22:00:00", Clock(22, 0, 0), Clock(21, 30, 0)),
            Basal(504, "2026-10-31T21:40:00"),
        ];

        var clock = ClockOf(events);

        clock.ReadingOf(events[0]).Should().Be(TandemClockReading.Zone);
        new[] { events[0], events[2], events[4] }.Select(clock.ToUtc).Should().Equal(
            Utc(10, 20, 16, 0), Utc(10, 31, 16, 30), Utc(11, 1, 2, 40));
    }

    [Fact]
    public void A_read_that_starts_after_a_set_back_the_evening_before_daylight_saving_ends_takes_it_for_the_zones_change()
    {
        List<TandemPumpEvent> sets =
        [
            DateChanged(10, "2008-01-01T00:05:00", new DateOnly(2008, 1, 1), new DateOnly(2025, 3, 1)),
            TimeChanged(11, "2025-03-01T00:05:30", Clock(0, 5, 30), Clock(9, 0, 0)),
            TimeChanged(402, "2026-10-31T22:00:00", Clock(22, 0, 0), Clock(21, 0, 0)),
        ];
        List<TandemPumpEvent> events = [Basal(403, "2026-11-01T00:30:00"), Basal(404, "2026-11-01T01:30:00")];

        var clock = TandemPumpClock.Of(Zone, events, sets);

        events.Select(clock.ToUtc).Should().Equal(Utc(11, 1, 5, 30), Utc(11, 1, 6, 30));
    }

    [Fact]
    public void A_time_set_back_across_midnight_then_its_date_the_night_daylight_saving_ends_is_taken_for_the_zones_change()
    {
        List<TandemPumpEvent> events =
        [
            Basal(400, "2026-10-10T12:00:00"),
            TimeChanged(401, "2026-11-01T00:30:00", Clock(0, 30, 0), Clock(23, 30, 0)),
            DateChanged(402, "2026-11-01T23:31:00", new DateOnly(2026, 11, 1), new DateOnly(2026, 10, 31)),
            Basal(403, "2026-10-31T23:45:00"),
            Basal(404, "2026-11-01T01:30:00"),
        ];

        var clock = ClockOf(events);

        clock.ReadingOf(events[0]).Should().Be(TandemClockReading.Zone);
        new[] { events[0], events[3], events[4] }.Select(clock.ToUtc).Should().Equal(
            Utc(10, 10, 16, 0), Utc(11, 1, 4, 45), Utc(11, 1, 6, 30));
    }

    [Fact]
    public void A_date_set_back_then_its_time_across_midnight_the_night_daylight_saving_ends_is_taken_for_the_zones_change()
    {
        List<TandemPumpEvent> events =
        [
            Basal(400, "2026-10-10T12:00:00"),
            DateChanged(401, "2026-11-01T00:30:00", new DateOnly(2026, 11, 1), new DateOnly(2026, 10, 31)),
            TimeChanged(402, "2026-10-31T00:31:00", Clock(0, 31, 0), Clock(23, 31, 0)),
            Basal(403, "2026-10-31T23:45:00"),
            Basal(404, "2026-11-01T01:30:00"),
        ];

        var clock = ClockOf(events);

        clock.ReadingOf(events[0]).Should().Be(TandemClockReading.Zone);
        new[] { events[0], events[3], events[4] }.Select(clock.ToUtc).Should().Equal(
            Utc(10, 10, 16, 0), Utc(11, 1, 4, 45), Utc(11, 1, 6, 30));
    }

    [Fact]
    public void A_time_set_forward_across_midnight_then_its_date_the_night_daylight_saving_begins_is_taken_for_the_zones_change()
    {
        List<TandemPumpEvent> events =
        [
            Basal(200, "2027-03-01T12:00:00"),
            TimeChanged(201, "2027-03-13T23:30:00", Clock(23, 30, 0), Clock(0, 30, 0)),
            DateChanged(202, "2027-03-13T00:31:00", new DateOnly(2027, 3, 13), new DateOnly(2027, 3, 14)),
            Basal(203, "2027-03-14T00:45:00"),
            Basal(204, "2027-03-14T03:30:00"),
        ];

        var clock = ClockOf(events);

        clock.ReadingOf(events[0]).Should().Be(TandemClockReading.Zone);
        new[] { events[0], events[3], events[4] }.Select(clock.ToUtc).Should().Equal(
            new DateTime(2027, 3, 1, 17, 0, 0, DateTimeKind.Utc), new DateTime(2027, 3, 14, 4, 45, 0, DateTimeKind.Utc),
            new DateTime(2027, 3, 14, 7, 30, 0, DateTimeKind.Utc));
    }

    [Fact]
    public void A_set_back_the_evening_before_daylight_saving_ends_then_a_date_slip_set_right_is_taken_for_the_zones_change()
    {
        List<TandemPumpEvent> events =
        [
            Basal(400, "2026-10-10T12:00:00"),
            Basal(401, "2026-10-31T21:50:00"),
            TimeChanged(402, "2026-10-31T22:00:00", Clock(22, 0, 0), Clock(21, 0, 0)),
            DateChanged(403, "2026-10-31T21:01:00", new DateOnly(2026, 10, 31), new DateOnly(2026, 11, 1)),
            DateChanged(404, "2026-11-01T21:02:00", new DateOnly(2026, 11, 1), new DateOnly(2026, 10, 31)),
            Basal(405, "2026-10-31T21:05:00"),
            Basal(406, "2026-11-01T01:30:00"),
        ];
        var at = events.ToDictionary(e => e.SeqNum);

        var clock = ClockOf(events);

        clock.ReadingOf(at[400]).Should().Be(TandemClockReading.Zone);
        new uint[] { 400, 401, 405, 406 }.Select(seq => clock.ToUtc(at[seq])).Should().Equal(
            Utc(10, 10, 16, 0), Utc(11, 1, 1, 50), Utc(11, 1, 2, 5), Utc(11, 1, 6, 30));
    }

    [Fact]
    public void A_clock_fix_earlier_the_same_day_leaves_the_set_back_the_evening_before_daylight_saving_ends_taken_for_the_zones_change()
    {
        List<TandemPumpEvent> events =
        [
            Basal(400, "2026-10-10T12:00:00"),
            TimeChanged(401, "2026-10-31T09:00:00", Clock(9, 0, 0), Clock(8, 54, 0)),
            Basal(402, "2026-10-31T12:00:00"),
            Basal(403, "2026-10-31T21:50:00"),
            TimeChanged(404, "2026-10-31T22:00:00", Clock(22, 0, 0), Clock(21, 0, 0)),
            Basal(405, "2026-10-31T21:05:00"),
            Basal(406, "2026-11-01T01:30:00"),
        ];
        var at = events.ToDictionary(e => e.SeqNum);

        var clock = ClockOf(events);

        clock.ReadingOf(at[402]).Should().Be(TandemClockReading.Zone);
        clock.ReadingOf(at[400]).Should().Be(TandemClockReading.ClockChange, "the clock ran six minutes fast before the fix");
        new uint[] { 400, 402, 403, 405, 406 }.Select(seq => clock.ToUtc(at[seq])).Should().Equal(
            Utc(10, 10, 15, 54), Utc(10, 31, 16, 0), Utc(11, 1, 1, 50), Utc(11, 1, 2, 5), Utc(11, 1, 6, 30));
    }

    [Fact]
    public void A_set_back_more_than_a_day_before_daylight_saving_ends_is_not_taken_for_the_zones_change()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-10-29T12:00:00"),
            TimeChanged(101, "2026-10-30T22:00:00", Clock(22, 0, 0), Clock(21, 0, 0)),
            Basal(102, "2026-10-30T21:05:00"),
        ];

        var clock = ClockOf(events);

        clock.ReadingOf(events[0]).Should().Be(TandemClockReading.ClockChange);
        clock.ToUtc(events[0]).Should().Be(Utc(10, 29, 15, 0));
    }

    [Fact]
    public void An_hour_set_forward_by_mistake_and_back_the_evening_before_daylight_saving_ends_moves_no_event()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-10-10T12:00:00"),
            TimeChanged(101, "2026-10-31T20:00:00", Clock(20, 0, 0), Clock(21, 0, 0)),
            TimeChanged(102, "2026-10-31T21:05:00", Clock(21, 5, 0), Clock(20, 5, 0)),
            Basal(103, "2026-10-31T22:00:00"),
        ];

        var clock = ClockOf(events);

        new[] { events[0], events[3] }.Select(clock.ToUtc).Should().Equal(Utc(10, 10, 16, 0), Utc(11, 1, 2, 0));
        new[] { events[0], events[3] }.Select(clock.ReadingOf).Should().OnlyContain(r => r == TandemClockReading.Zone);
    }

    [Fact]
    public void Sets_of_the_evening_before_daylight_saving_ends_that_add_up_to_the_tolerance_move_no_event()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-10-10T12:00:00"),
            TimeChanged(101, "2026-10-31T20:00:00", Clock(20, 0, 0), Clock(21, 0, 0)),
            TimeChanged(102, "2026-10-31T21:05:00", Clock(21, 5, 0), Clock(20, 5, 0) + DeviceClockSkew.Tolerance),
            Basal(103, "2026-10-31T22:00:00"),
        ];

        var clock = ClockOf(events);

        new[] { events[0], events[3] }.Select(clock.ToUtc).Should().Equal(Utc(10, 10, 16, 0), Utc(11, 1, 2, 0));
    }

    [Fact]
    public void Sets_an_hour_apart_that_undo_each_other_the_evening_before_daylight_saving_ends_move_no_event()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-10-10T12:00:00"),
            TimeChanged(101, "2026-10-31T20:00:00", Clock(20, 0, 0), Clock(21, 0, 0)),
            TimeChanged(102, "2026-10-31T22:00:00", Clock(22, 0, 0), Clock(21, 0, 0)),
            Basal(103, "2026-10-31T21:30:00"),
        ];

        var clock = ClockOf(events);

        new[] { events[0], events[3] }.Select(clock.ToUtc).Should().Equal(Utc(10, 10, 16, 0), Utc(11, 1, 1, 30));
    }

    [Fact]
    public void Sets_more_than_an_hour_apart_that_undo_each_other_the_evening_before_daylight_saving_ends_are_taken_for_the_zones_change()
    {
        List<TandemPumpEvent> events =
        [
            TimeChanged(101, "2026-10-31T20:00:00", Clock(20, 0, 0), Clock(21, 0, 0)),
            TimeChanged(102, "2026-10-31T22:35:00", Clock(22, 35, 0), Clock(21, 35, 0)),
            Basal(103, "2026-10-31T22:00:00"),
        ];

        ClockOf(events).ToUtc(events[2]).Should().Be(Utc(11, 1, 3, 0));
    }

    [Fact]
    public void A_drift_fix_between_a_mistake_and_its_undoing_the_evening_before_daylight_saving_ends_moves_no_event()
    {
        List<TandemPumpEvent> events =
        [
            TimeChanged(101, "2026-10-31T20:00:00", Clock(20, 0, 0), Clock(21, 0, 0)),
            TimeChanged(102, "2026-10-31T21:02:00", Clock(21, 2, 0), Clock(21, 3, 0)),
            TimeChanged(103, "2026-10-31T21:05:00", Clock(21, 5, 0), Clock(20, 5, 0)),
            Basal(104, "2026-10-31T22:00:00"),
        ];

        ClockOf(events).ToUtc(events[3]).Should().Be(Utc(11, 1, 2, 0));
    }

    [Fact]
    public void Two_half_hour_sets_back_more_than_a_day_apart_before_daylight_saving_ends_are_not_taken_for_the_zones_change()
    {
        List<TandemPumpEvent> events =
        [
            TimeChanged(101, "2026-10-30T12:00:00", Clock(12, 0, 0), Clock(11, 30, 0)),
            TimeChanged(102, "2026-10-31T22:00:00", Clock(22, 0, 0), Clock(21, 30, 0)),
            Basal(103, "2026-10-31T21:40:00"),
        ];

        ClockOf(events).ToUtc(events[2]).Should().Be(Utc(11, 1, 1, 40));
    }

    [Fact]
    public void A_set_of_an_earlier_day_does_not_stop_a_mistake_undone_the_evening_before_daylight_saving_ends_moving_no_event()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-10-01T12:00:00"),
            TimeChanged(101, "2026-10-05T12:00:00", Clock(12, 0, 0), Clock(13, 0, 0)),
            Basal(102, "2026-10-10T12:00:00"),
            TimeChanged(103, "2026-10-31T20:00:00", Clock(20, 0, 0), Clock(21, 0, 0)),
            TimeChanged(104, "2026-10-31T21:05:00", Clock(21, 5, 0), Clock(20, 5, 0)),
            Basal(105, "2026-10-31T22:00:00"),
        ];

        var clock = ClockOf(events);

        new[] { events[0], events[2], events[5] }.Select(clock.ToUtc).Should().Equal(
            Utc(10, 1, 17, 0), Utc(10, 10, 16, 0), Utc(11, 1, 2, 0));
    }

    [Fact]
    public void A_set_back_the_evening_before_daylight_saving_ends_in_sydney_is_read_up_to_the_zones_change()
    {
        var sydney = new TandemTimeResolver(0, "Australia/Sydney");
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-04-04T21:30:00"),
            TimeChanged(101, "2026-04-04T22:00:00", Clock(22, 0, 0), Clock(21, 0, 0)),
            Basal(102, "2026-04-04T21:05:00"),
            Basal(103, "2026-04-05T01:30:00"),
            Basal(104, "2026-04-05T09:00:00"),
        ];

        var clock = ClockOf(events, sydney);

        new[] { events[0], events[2], events[3], events[4] }.Select(clock.ToUtc).Should().Equal(
            Utc(4, 4, 10, 30), Utc(4, 4, 11, 5), Utc(4, 4, 15, 30), Utc(4, 4, 23, 0));
    }

    [Fact]
    public void A_mistake_undone_and_then_the_set_back_the_evening_before_daylight_saving_ends_is_taken_for_the_zones_change()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-10-10T12:00:00"),
            TimeChanged(101, "2026-10-31T20:00:00", Clock(20, 0, 0), Clock(21, 0, 0)),
            TimeChanged(102, "2026-10-31T21:05:00", Clock(21, 5, 0), Clock(20, 5, 0)),
            TimeChanged(103, "2026-10-31T22:00:00", Clock(22, 0, 0), Clock(21, 0, 0)),
            Basal(104, "2026-10-31T21:05:00"),
        ];

        var clock = ClockOf(events);

        new[] { events[0], events[4] }.Select(clock.ToUtc).Should().Equal(Utc(10, 10, 16, 0), Utc(11, 1, 2, 5));
        clock.ReadingOf(events[4]).Should().Be(TandemClockReading.ClockChange);
    }

    [Fact]
    public void A_drift_fix_of_the_tolerance_the_morning_of_a_mistake_undone_the_evening_before_daylight_saving_ends_moves_no_event()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-10-10T12:00:00"),
            TimeChanged(101, "2026-10-31T08:00:00", Clock(8, 0, 0), Clock(8, 0, 0) + DeviceClockSkew.Tolerance),
            TimeChanged(102, "2026-10-31T20:00:00", Clock(20, 0, 0), Clock(21, 0, 0)),
            TimeChanged(103, "2026-10-31T21:05:00", Clock(21, 5, 0), Clock(20, 5, 0)),
            Basal(104, "2026-10-31T22:00:00"),
        ];

        var clock = ClockOf(events);

        new[] { events[0], events[4] }.Select(clock.ToUtc).Should().Equal(Utc(10, 10, 16, 0), Utc(11, 1, 2, 0));
        new[] { events[0], events[4] }.Select(clock.ReadingOf).Should().OnlyContain(r => r == TandemClockReading.Zone);
    }

    [Fact]
    public void A_drift_fix_after_a_mistake_undone_the_evening_before_daylight_saving_ends_moves_no_event()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-10-10T12:00:00"),
            TimeChanged(101, "2026-10-31T20:00:00", Clock(20, 0, 0), Clock(21, 0, 0)),
            TimeChanged(102, "2026-10-31T21:05:00", Clock(21, 5, 0), Clock(20, 5, 0)),
            TimeChanged(103, "2026-10-31T21:30:00", Clock(21, 30, 0), Clock(21, 31, 0)),
            Basal(104, "2026-10-31T22:00:00"),
        ];

        var clock = ClockOf(events);

        new[] { events[0], events[4] }.Select(clock.ToUtc).Should().Equal(Utc(10, 10, 16, 0), Utc(11, 1, 2, 0));
        new[] { events[0], events[4] }.Select(clock.ReadingOf).Should().OnlyContain(r => r == TandemClockReading.Zone);
    }

    /// <summary>
    /// A pump an hour behind New York, set forward an hour at 08:00 on 2026-10-31, then back an hour at
    /// 22:00 for the zone's change.
    /// </summary>
    private static List<TandemPumpEvent> SetRightInTheMorningAndBackTheEveningBeforeDaylightSavingEnds() =>
    [
        Basal(100, "2026-10-10T12:00:00"),
        TimeChanged(101, "2026-10-31T08:00:00", Clock(8, 0, 0), Clock(9, 0, 0)),
        Basal(102, "2026-10-31T12:00:00"),
        TimeChanged(103, "2026-10-31T22:00:00", Clock(22, 0, 0), Clock(21, 0, 0)),
        Basal(104, "2026-10-31T21:05:00"),
        Basal(105, "2026-11-01T01:30:00"),
    ];

    [Fact]
    public void An_hour_set_forward_in_the_morning_does_not_cancel_the_set_back_the_evening_before_daylight_saving_ends()
    {
        var events = SetRightInTheMorningAndBackTheEveningBeforeDaylightSavingEnds();

        var clock = ClockOf(events);

        events.Where(e => e.Name == "LID_BASAL_DELIVERY").Select(clock.ToUtc).Should().Equal(
            Utc(10, 10, 17, 0), Utc(10, 31, 16, 0), Utc(11, 1, 2, 5), Utc(11, 1, 6, 30));
    }

    /// <summary>The same sets after a trip to Chicago from 2026-10-20 that ends at 09:00 on 2026-10-31.</summary>
    [Fact]
    public void An_hour_set_forward_coming_home_does_not_cancel_the_set_back_the_evening_before_daylight_saving_ends()
    {
        var history = new TimezoneTimeline(
        [
            new TimezoneTimelineEntry { EffectiveFrom = DateTime.MinValue, Timezone = NewYork },
            new TimezoneTimelineEntry { EffectiveFrom = new DateTime(2026, 10, 20, 0, 0, 0), Timezone = "America/Chicago" },
            new TimezoneTimelineEntry { EffectiveFrom = new DateTime(2026, 10, 31, 9, 0, 0), Timezone = NewYork },
        ]);
        var zone = new TandemTimeResolver(0, null, null, history, Utc(12, 1, 0, 0));
        var events = SetRightInTheMorningAndBackTheEveningBeforeDaylightSavingEnds();

        var clock = ClockOf(events, zone);

        events.Where(e => e.Name == "LID_BASAL_DELIVERY").Select(clock.ToUtc).Should().Equal(
            Utc(10, 10, 17, 0), Utc(10, 31, 16, 0), Utc(11, 1, 2, 5), Utc(11, 1, 6, 30));
    }

    [Fact]
    public void An_event_months_after_a_set_back_the_evening_before_daylight_saving_ends_is_read_in_the_zone_when_read_alone()
    {
        var set = TimeChanged(102, "2026-10-31T22:00:00", Clock(22, 0, 0), Clock(21, 0, 0));
        var march = Basal(200, "2027-03-20T12:00:00");

        var clock = TandemPumpClock.Of(Zone, [march], [set]);

        clock.ToUtc(march).Should().Be(new DateTime(2027, 3, 20, 16, 0, 0, DateTimeKind.Utc));
        clock.ReadingOf(march).Should().Be(TandemClockReading.Zone);
    }

    [Fact]
    public void A_set_undone_by_an_earlier_day_does_not_stop_the_set_back_the_evening_before_daylight_saving_ends_being_taken_for_the_zones_change()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-10-01T12:00:00"),
            TimeChanged(101, "2026-10-05T12:00:00", Clock(12, 0, 0), Clock(13, 0, 0)),
            Basal(102, "2026-10-10T12:00:00"),
            TimeChanged(103, "2026-10-31T22:00:00", Clock(22, 0, 0), Clock(21, 0, 0)),
            Basal(104, "2026-10-31T21:05:00"),
        ];

        var clock = ClockOf(events);

        new[] { events[0], events[2], events[4] }.Select(clock.ToUtc).Should().Equal(
            Utc(10, 1, 17, 0), Utc(10, 10, 16, 0), Utc(11, 1, 2, 5));
    }

    [Fact]
    public void An_hour_set_back_by_mistake_and_forward_the_evening_before_daylight_saving_begins_moves_no_event()
    {
        List<TandemPumpEvent> events =
        [
            Basal(200, "2027-02-20T12:00:00"),
            TimeChanged(201, "2027-03-13T20:00:00", Clock(20, 0, 0), Clock(19, 0, 0)),
            TimeChanged(202, "2027-03-13T19:05:00", Clock(19, 5, 0), Clock(20, 5, 0)),
            Basal(203, "2027-03-13T21:00:00"),
        ];

        var clock = ClockOf(events);

        new[] { events[0], events[3] }.Select(clock.ToUtc).Should().Equal(
            new DateTime(2027, 2, 20, 17, 0, 0, DateTimeKind.Utc), new DateTime(2027, 3, 14, 2, 0, 0, DateTimeKind.Utc));
        new[] { events[0], events[3] }.Select(clock.ReadingOf).Should().OnlyContain(r => r == TandemClockReading.Zone);
    }

    /// <summary>
    /// A history of New York, then Los Angeles from 18:00 on 2026-06-10, and a pump set back three hours
    /// at 22:00 the evening before.
    /// </summary>
    [Fact]
    public void A_set_back_the_evening_before_a_move_in_the_zone_history_is_read_up_to_the_move()
    {
        var zone = NewYorkThenLosAngelesFromTheEveningOfJuneTenth();
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-06-01T12:00:00"),
            Basal(101, "2026-06-09T21:50:00"),
            TimeChanged(102, "2026-06-09T22:00:00", Clock(22, 0, 0), Clock(19, 0, 0)),
            Basal(103, "2026-06-09T19:05:00"),
            Basal(104, "2026-06-10T12:00:00"),
            Basal(105, "2026-06-10T17:00:00"),
            Basal(106, "2026-06-10T18:30:00"),
            Basal(107, "2026-11-10T12:00:00"),
        ];
        var at = events.ToDictionary(e => e.SeqNum);

        var clock = ClockOf(events, zone);

        new uint[] { 100, 101, 103, 104, 105, 106, 107 }.Select(seq => clock.ToUtc(at[seq])).Should().Equal(
            Utc(6, 1, 16, 0), Utc(6, 10, 1, 50), Utc(6, 10, 2, 5), Utc(6, 10, 19, 0), Utc(6, 11, 0, 0), Utc(6, 11, 1, 30),
            Utc(11, 10, 20, 0));
        clock.Stretches.Select(s => (s.First, s.Last, s.Ahead)).Should().Equal(
            (100u, 101u, (TimeSpan?)null), (103u, 105u, TimeSpan.FromHours(-3)), (106u, 107u, null));
    }

    [Fact]
    public void An_event_after_the_zone_history_leaves_daylight_saving_is_read_in_the_zone_whichever_events_are_read_with_it()
    {
        var zone = NewYorkThenLosAngelesFromTheEveningOfJuneTenth();
        var set = TimeChanged(102, "2026-06-09T22:00:00", Clock(22, 0, 0), Clock(19, 0, 0));
        var june = Basal(110, "2026-06-11T12:00:00");
        var november = Basal(111, "2026-11-10T12:00:00");

        TandemPumpClock.Of(zone, [june, november], [set]).ToUtc(november).Should().Be(Utc(11, 10, 20, 0));
        TandemPumpClock.Of(zone, [november], [set]).ToUtc(november).Should().Be(Utc(11, 10, 20, 0));
    }

    /// <summary>
    /// A Sydney profile, a history of only Tokyo from 18:00 on 2026-06-10, and a pump set back an hour at
    /// 22:00 the evening before.
    /// </summary>
    [Fact]
    public void A_set_back_the_evening_before_the_first_entry_of_a_history_is_read_up_to_the_move_from_the_profile_zone()
    {
        var zone = new TandemTimeResolver(0, null, "Australia/Sydney", new TimezoneTimeline(
        [
            new TimezoneTimelineEntry { EffectiveFrom = new DateTime(2026, 6, 10, 18, 0, 0), Timezone = "Asia/Tokyo" },
        ]), Utc(12, 1, 0, 0));
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-06-01T12:00:00"),
            TimeChanged(101, "2026-06-09T22:00:00", Clock(22, 0, 0), Clock(21, 0, 0)),
            Basal(102, "2026-06-09T21:05:00"),
            Basal(103, "2026-06-10T12:00:00"),
        ];

        var clock = ClockOf(events, zone);

        new[] { events[0], events[2], events[3] }.Select(clock.ToUtc).Should().Equal(
            Utc(6, 1, 2, 0), Utc(6, 9, 12, 5), Utc(6, 10, 3, 0));
    }

    /// <summary>
    /// A New York profile, a history that starts with Los Angeles from 18:00 on 2026-06-10, and a pump set
    /// back three hours 27 hours before then: read as with New York in the history before it.
    /// </summary>
    [Fact]
    public void A_set_more_than_a_day_before_the_first_entry_of_a_history_is_not_taken_for_the_move()
    {
        var losAngeles = new TimezoneTimelineEntry { EffectiveFrom = new DateTime(2026, 6, 10, 18, 0, 0), Timezone = "America/Los_Angeles" };
        var alone = new TandemTimeResolver(0, null, NewYork, new TimezoneTimeline([losAngeles]), Utc(12, 1, 0, 0));
        var withNewYork = new TandemTimeResolver(0, null, NewYork, new TimezoneTimeline(
        [
            new TimezoneTimelineEntry { EffectiveFrom = DateTime.MinValue, Timezone = NewYork },
            losAngeles,
        ]), Utc(12, 1, 0, 0));
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-06-01T12:00:00"),
            TimeChanged(101, "2026-06-09T15:00:00", Clock(15, 0, 0), Clock(12, 0, 0)),
            Basal(102, "2026-06-09T12:05:00"),
        ];

        var expected = new[] { Utc(6, 1, 13, 0), Utc(6, 9, 16, 5) };
        new[] { events[0], events[2] }.Select(ClockOf(events, withNewYork).ToUtc).Should().Equal(expected);
        new[] { events[0], events[2] }.Select(ClockOf(events, alone).ToUtc).Should().Equal(expected);
    }

    private static TandemTimeResolver NewYorkThenLosAngelesFromTheEveningOfJuneTenth() =>
        new(0, null, null, new TimezoneTimeline(
        [
            new TimezoneTimelineEntry { EffectiveFrom = DateTime.MinValue, Timezone = NewYork },
            new TimezoneTimelineEntry { EffectiveFrom = new DateTime(2026, 6, 10, 18, 0, 0), Timezone = "America/Los_Angeles" },
        ]), Utc(12, 1, 0, 0));

    [Fact]
    public void A_stretch_whose_later_events_ran_ahead_of_the_zone_is_split_where_they_start()
    {
        List<TandemPumpEvent> events =
        [
            Basal(300, "2026-10-30T12:00:00"),
            Basal(301, "2026-11-01T00:30:00"),
            Basal(302, "2026-11-01T12:00:00"),
            Basal(303, "2026-11-10T09:00:00"),
            TimeChanged(304, "2026-11-10T10:00:00", Clock(10, 0, 0), Clock(9, 0, 0)),
            Basal(305, "2026-11-10T09:30:00"),
        ];

        var clock = ClockOf(events);

        clock.Stretches.Where(s => s.Last < 304).Select(s => (s.First, s.Last, s.Ahead)).Should().Equal(
            (300u, 301u, (TimeSpan?)null), (302u, 303u, TimeSpan.FromHours(1)));
        clock.ToUtc(events[2]).Should().Be(Utc(11, 1, 16, 0));
    }

    [Fact]
    public void A_set_the_events_hold_and_the_clock_changes_do_not_stops_the_reading()
    {
        var setUp = TimeChanged(50, "2026-01-02T09:00:00", Clock(9, 0, 0), Clock(9, 0, 30));
        var events = SetBackOnNovemberThird();

        var clock = TandemPumpClock.Of(Zone, events, [setUp]);

        clock.Unlisted.Select(c => (c.SequenceNumber, c.PumpTime)).Should().Equal((102u, new DateTime(2026, 11, 3, 9, 0, 0)));
        clock.ReadingOf(events[0]).Should().Be(TandemClockReading.ZoneBelowBreak);
        clock.ToUtc(events[1]).Should().Be(Zone.ToUtc(events[1].RawTimestampSeconds));
        ClockOf(events).Unlisted.Should().BeEmpty();
    }

    [Fact]
    public void A_set_after_the_newest_event_read_is_named()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-11-03T07:00:00"),
            TimeChanged(101, "2026-11-03T09:00:00", TimeSpan.FromHours(9), TimeSpan.FromHours(8)),
            Basal(102, "2026-11-03T08:10:00"),
            Logged(13, 103, "2026-11-03T08:20:00"),
            TimeChanged(90000, "2026-11-02T08:20:00", TimeSpan.FromHours(8), TimeSpan.FromHours(10), group: 0),
            TimeChanged(1, "2026-11-04T08:20:00", TimeSpan.FromHours(8), TimeSpan.FromHours(10), group: 2),
        ];
        var later = TimeChanged(104, "2026-11-03T08:30:00", TimeSpan.FromHours(8), TimeSpan.FromHours(10));

        var clock = TandemPumpClock.Of(Zone, events, [.. events.Where(e => e.Name == "LID_TIME_CHANGED"), later]);

        clock.AfterNewest.Select(c => (c.SequenceNumber, c.PumpTime)).Should().Equal((104u, new DateTime(2026, 11, 3, 8, 30, 0)));
    }

    private static TandemPumpClock TwoSetsAfterTheNewestEvent(TimeSpan first, TimeSpan second) =>
        ClockOf(
        [
            Basal(100, "2026-11-03T07:00:00"),
            TimeChanged(101, "2026-11-03T07:30:00", Clock(7, 30, 0), Clock(7, 30, 0) + first),
            TimeChanged(102, "2026-11-03T07:40:00", Clock(7, 40, 0), Clock(7, 40, 0) + second),
        ]);

    [Fact]
    public void Sets_after_the_newest_event_read_that_together_only_correct_drift_are_not_named()
    {
        var rest = TimeSpan.FromMinutes(3) - DeviceClockSkew.Tolerance;
        var clock = TwoSetsAfterTheNewestEvent(TimeSpan.FromMinutes(-3), rest);
        var past = TwoSetsAfterTheNewestEvent(TimeSpan.FromMinutes(-3), rest - TimeSpan.FromSeconds(1));

        clock.AfterNewest.Should().BeEmpty();
        past.AfterNewest.Select(c => c.SequenceNumber).Should().Equal(101u, 102u);
    }

    [Fact]
    public void Sets_after_the_newest_event_read_each_within_the_tolerance_are_named_when_together_they_are_not()
    {
        var clock = TwoSetsAfterTheNewestEvent(TimeSpan.FromMinutes(4), TimeSpan.FromMinutes(4));

        clock.AfterNewest.Select(c => c.SequenceNumber).Should().Equal(101u, 102u);
    }

    [Fact]
    public void A_set_back_returned_apart_from_the_events_is_used()
    {
        var events = SetBackOnNovemberThird();
        var change = events[2];
        events.RemoveAt(2);

        var clock = TandemPumpClock.Of(Zone, events, [change]);

        clock.ToUtc(events[1]).Should().Be(Utc(11, 3, 12, 30));
    }

    [Fact]
    public void Basal_spans_either_side_of_a_set_back_do_not_overlap()
    {
        var events = SetBackOnNovemberThird();
        var through = Utc(11, 3, 15, 0);

        var zoneOnly = new TandemBasalMapper(NullLogger.Instance, TandemPumpClock.Of(Zone, [], []), TandemTestPump.Bare)
            .Map(events.Where(e => e.Name == "LID_BASAL_DELIVERY"), through, ignoreZeroUnitBasal: false).Spans;
        var spans = new TandemBasalMapper(NullLogger.Instance, ClockOf(events), TandemTestPump.Bare)
            .Map(events.Where(e => e.Name == "LID_BASAL_DELIVERY"), through, ignoreZeroUnitBasal: false).Spans;

        zoneOnly[1].EndTimestamp.Should().BeNull("the zone alone dates the span after the one that follows it");
        spans.Select(s => (s.StartTimestamp, s.EndTimestamp)).Should().Equal(
            (Utc(11, 3, 11, 0), Utc(11, 3, 12, 30)),
            (Utc(11, 3, 12, 30), Utc(11, 3, 13, 10)),
            (Utc(11, 3, 13, 10), Utc(11, 3, 14, 0)),
            (Utc(11, 3, 14, 0), through));
    }

    [Fact]
    public void The_hour_a_set_back_repeats_is_read_after_the_set()
    {
        List<TandemPumpEvent> events =
        [
            Basal(200, "2026-11-01T01:40:00"),
            TimeChanged(201, "2026-11-01T02:00:00", TimeSpan.FromHours(2), TimeSpan.FromHours(1)),
            Basal(202, "2026-11-01T01:10:00"),
            Basal(203, "2026-11-01T01:50:00"),
            Basal(204, "2026-11-01T02:10:00"),
        ];
        var clock = ClockOf(events);

        var spans = new TandemBasalMapper(NullLogger.Instance, clock, TandemTestPump.Bare)
            .Map(events.Where(e => e.Name == "LID_BASAL_DELIVERY"), Utc(11, 1, 8, 0), ignoreZeroUnitBasal: false).Spans;

        spans.Select(s => s.StartTimestamp).Should().Equal(
            Utc(11, 1, 5, 40), Utc(11, 1, 6, 10), Utc(11, 1, 6, 50), Utc(11, 1, 7, 10));
        spans.Should().AllSatisfy(s => s.EndTimestamp.Should().BeAfter(s.StartTimestamp));
        spans.Skip(1).Should().AllSatisfy(s => s.UtcOffset.Should().Be(-300));
    }

    [Fact]
    public void The_hour_a_set_back_repeats_is_read_after_the_set_when_no_event_before_it_was_read()
    {
        List<TandemPumpEvent> events =
        [
            TimeChanged(201, "2026-11-01T02:00:00", TimeSpan.FromHours(2), TimeSpan.FromHours(1)),
            Basal(202, "2026-11-01T01:10:00"),
            Basal(203, "2026-11-01T01:50:00"),
        ];
        var clock = ClockOf(events);

        var times = events.Skip(1).Select(clock.ToUtc).ToList();

        times.Should().Equal(Utc(11, 1, 6, 10), Utc(11, 1, 6, 50));
        times.Should().AllSatisfy(time => time.Should().BeIn(DateTimeKind.Utc));
    }

    [Fact]
    public void With_no_clock_change_every_event_is_read_in_the_zone()
    {
        List<TandemPumpEvent> events =
        [
            Basal(300, "2026-10-31T23:00:00"),
            Basal(301, "2026-11-01T01:30:00"),
            Basal(302, "2026-11-01T03:00:00"),
            Basal(303, "2026-11-02T12:00:00"),
        ];

        var clock = ClockOf(events);

        events.Should().AllSatisfy(e =>
        {
            clock.Resolve(e).Should().Be(Zone.Resolve(e.RawTimestampSeconds));
            clock.ReadingOf(e).Should().Be(TandemClockReading.Zone);
        });
        clock.Changes.Should().BeEmpty();
        clock.Stretches.Should().ContainSingle().Which.Should().Match<TandemClockStretch>(s =>
            s.First == 300 && s.Last == 303 && s.Events == 4 && s.Ahead == null);
    }

    [Fact]
    public void With_no_clock_change_the_repeated_hour_is_read_as_the_zone_reads_it()
    {
        List<TandemPumpEvent> events =
        [
            Basal(300, "2026-11-01T01:30:00"),
            Basal(301, "2026-11-01T01:20:00"),
        ];

        var clock = ClockOf(events);

        Zone.Resolve(events[1].RawTimestampSeconds).Should()
            .NotBe(Zone.ResolveLater(TandemTimeResolver.WallClock(events[1].RawTimestampSeconds)));
        events.Should().AllSatisfy(e => clock.Resolve(e).Should().Be(Zone.Resolve(e.RawTimestampSeconds)));
    }

    [Fact]
    public void The_repeated_hour_long_after_a_set_is_read_as_the_zone_reads_it()
    {
        List<TandemPumpEvent> events =
        [
            Basal(300, "2026-10-20T08:00:00"),
            TimeChanged(301, "2026-10-20T09:00:00", Clock(9, 0, 0), Clock(8, 0, 0)),
            Basal(302, "2026-10-20T08:10:00"),
            Basal(303, "2026-11-01T01:30:00"),
        ];

        var clock = ClockOf(events);

        clock.ToUtc(events[3]).Should().Be(Utc(11, 1, 5, 30));
    }

    [Fact]
    public void A_set_with_no_event_after_it_leaves_the_sets_before_it_in_use()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-11-03T07:00:00"),
            TimeChanged(101, "2026-11-03T09:00:00", TimeSpan.FromHours(9), TimeSpan.FromHours(8)),
            Basal(102, "2026-11-03T08:10:00"),
            TimeChanged(103, "2026-11-03T08:20:00", TimeSpan.FromHours(8), TimeSpan.FromHours(10)),
        ];

        var clock = ClockOf(events);

        clock.ToUtc(events[0]).Should().Be(Utc(11, 3, 11, 0));
        clock.ToUtc(events[2]).Should().Be(Utc(11, 3, 13, 10));
        clock.Changes.Select(c => c.SequenceNumber).Should().Equal(101u, 103u);
    }

    [Fact]
    public void A_date_set_back_moves_the_events_before_it_a_day()
    {
        List<TandemPumpEvent> events =
        [
            Basal(400, "2026-11-04T10:00:00"),
            DateChanged(401, "2026-11-04T10:30:00", 6882, 6881),
            Basal(402, "2026-11-03T10:31:00"),
        ];

        var clock = ClockOf(events);

        clock.ToUtc(events[0]).Should().Be(Utc(11, 3, 15, 0));
        clock.ToUtc(events[2]).Should().Be(Utc(11, 3, 15, 31));
    }

    [Fact]
    public void A_date_set_ahead_and_then_back_returns_the_stretch_between_to_its_day_and_the_events_before_to_the_zone()
    {
        List<TandemPumpEvent> events =
        [
            Basal(300, "2026-11-03T07:00:00"),
            DateChanged(301, "2026-11-03T07:30:00", 6881, 6912),
            Basal(302, "2026-12-04T07:40:00"),
            DateChanged(303, "2026-12-04T08:00:00", 6912, 6881),
            Basal(304, "2026-11-03T08:01:00"),
        ];

        var clock = ClockOf(events);

        clock.Changes.Select(c => c.Shift).Should().Equal(TimeSpan.FromDays(31), TimeSpan.FromDays(-31));
        events.Where(e => e.Name == "LID_BASAL_DELIVERY").Select(clock.ToUtc).Should().Equal(
            Utc(11, 3, 12, 0), Utc(11, 3, 12, 40), Utc(11, 3, 13, 1));
        clock.Resolve(events[0]).OffsetMinutes.Should().Be(-300);
        clock.Resolve(events[2]).OffsetMinutes.Should().Be(-300, "the days the date was wrong by are the clock's error, not the zone's");
        clock.ReadingOf(events[0]).Should().Be(TandemClockReading.Zone);
        clock.ReadingOf(events[2]).Should().Be(TandemClockReading.ClockChange);
        clock.ReadingOf(events[4]).Should().Be(TandemClockReading.Zone);
    }

    [Fact]
    public void The_reading_runs_across_gaps_in_the_sequence()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-11-03T07:00:00"),
            Basal(104, "2026-11-03T08:30:00"),
            TimeChanged(109, "2026-11-03T09:00:00", TimeSpan.FromHours(9), TimeSpan.FromHours(8)),
            Basal(115, "2026-11-03T08:10:00"),
        ];

        var clock = ClockOf(events);

        clock.ToUtc(events[1]).Should().Be(Utc(11, 3, 12, 30));
        clock.ReadingOf(events[1]).Should().Be(TandemClockReading.ClockChange);
        clock.ReadingOf(events[3]).Should().Be(TandemClockReading.Zone);
    }

    [Fact]
    public void A_set_that_corrects_drift_within_the_tolerance_leaves_the_events_before_it_in_the_zone()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-11-03T07:00:00"),
            TimeChanged(101, "2026-11-03T08:00:00", Clock(8, 0, 0), Clock(7, 53, 59)),
            Basal(102, "2026-11-03T07:56:00"),
            TimeChanged(103, "2026-11-03T09:00:00", Clock(9, 0, 0), Clock(8, 58, 0)),
            Basal(104, "2026-11-03T09:00:00"),
        ];

        var clock = ClockOf(events);

        clock.ReadingOf(events[2]).Should().Be(TandemClockReading.Zone);
        clock.ToUtc(events[2]).Should().Be(Utc(11, 3, 12, 56));
        clock.ReadingOf(events[0]).Should().Be(TandemClockReading.ClockChange);
        clock.ToUtc(events[0]).Should().Be(new DateTime(2026, 11, 3, 11, 51, 59, DateTimeKind.Utc));
    }

    [Fact]
    public void A_set_of_exactly_the_tolerance_leaves_the_events_before_it_in_the_zone()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-11-03T07:00:00"),
            TimeChanged(101, "2026-11-03T08:00:00", Clock(8, 0, 0), Clock(8, 0, 0) - DeviceClockSkew.Tolerance),
            Basal(102, "2026-11-03T08:00:00"),
        ];

        var clock = ClockOf(events);

        clock.ReadingOf(events[0]).Should().Be(TandemClockReading.Zone);
    }

    [Fact]
    public void A_set_time_outside_the_day_is_not_read_as_a_time()
    {
        var change = TimeChanged(101, "2026-11-03T00:00:00", TimeSpan.Zero, TimeSpan.FromDays(1));
        var negative = TimeChanged(102, "2026-11-04T00:00:00", TimeSpan.FromMilliseconds(-1), TimeSpan.Zero);

        var clock = ClockOf([change, negative, Basal(103, "2026-11-04T00:10:00")]);

        clock.Changes.Select(c => (c.TimePrior, c.TimeAfter)).Should().Equal(
            (TimeOnly.MinValue, (TimeOnly?)null), (null, TimeOnly.MinValue));
    }

    [Fact]
    public void A_stretch_whose_date_was_a_day_ahead_and_time_three_hours_behind_keeps_the_hours_as_its_offset()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-11-03T07:00:00"),
            DateChanged(101, "2026-11-03T07:30:00", new DateOnly(2026, 11, 3), new DateOnly(2026, 11, 4)),
            TimeChanged(102, "2026-11-04T07:30:05", Clock(7, 30, 5), Clock(4, 30, 5)),
            Basal(103, "2026-11-04T05:00:00"),
            DateChanged(104, "2026-11-04T06:00:00", new DateOnly(2026, 11, 4), new DateOnly(2026, 11, 3)),
            TimeChanged(105, "2026-11-03T06:00:05", Clock(6, 0, 5), Clock(9, 0, 5)),
            Basal(106, "2026-11-03T09:10:00"),
        ];

        var clock = ClockOf(events);

        clock.ToUtc(events[3]).Should().Be(Utc(11, 3, 13, 0));
        clock.Resolve(events[3]).OffsetMinutes.Should().Be(-480);
    }

    [Fact]
    public void A_new_sequence_group_starts_a_new_stretch_with_its_first_event()
    {
        var clock = TandemPumpClock.Of(Zone,
            [Basal(100, "2026-11-03T07:00:00"), Basal(1, "2026-11-03T08:00:00", group: 2), Basal(2, "2026-11-03T09:00:00", group: 2)],
            []);

        clock.Stretches.Select(s => (s.SequenceGroup, s.First, s.Last, s.Events)).Should().Equal(
            (1L, 100u, 100u, 1), (2L, 1u, 2u, 2));
    }

    [Fact]
    public void How_far_a_stretch_ran_ahead_is_read_against_the_zone_at_its_own_time_across_a_daylight_saving_change()
    {
        var sydney = new TandemTimeResolver(0, "Australia/Sydney");
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-10-04T09:00:00"),
            TimeChanged(101, "2026-10-04T09:30:00", Clock(9, 30, 0), Clock(10, 30, 0)),
            Basal(102, "2026-10-04T10:40:00"),
        ];

        var clock = ClockOf(events, sydney);

        clock.Stretches[0].Ahead.Should().Be(TimeSpan.FromHours(-1), "the pump was not moved forward when daylight saving began");
    }

    /// <summary>
    /// The shape of the hosted pump's log: the API returns about two sequence numbers in five, the date
    /// set 64 days ahead with a time set beside it, the set back with an hour's DST correction, and two
    /// hour sets about a week apart later on.
    /// </summary>
    private static List<TandemPumpEvent> DateSetSixtyFourDaysAhead() =>
    [
        Basal(236029, "2026-10-25T08:00:00"),
        Basal(251197, "2026-10-28T21:51:00"),
        DateChanged(251212, "2026-10-28T21:53:10", new DateOnly(2026, 10, 28), new DateOnly(2026, 12, 31)),
        TimeChanged(251213, "2026-12-31T21:53:28", Clock(21, 53, 28, 75), Clock(21, 51, 0)),
        Basal(251230, "2026-12-31T21:56:00"),
        Basal(265374, "2027-01-04T19:48:00"),
        DateChanged(265385, "2027-01-04T19:52:00", new DateOnly(2027, 1, 4), new DateOnly(2026, 11, 1)),
        TimeChanged(265386, "2026-11-01T19:52:00", Clock(19, 52, 0), Clock(18, 55, 5, 73)),
        Basal(265409, "2026-11-01T19:05:00"),
        DateChanged(347662, "2026-11-23T10:00:00", new DateOnly(2026, 11, 23), new DateOnly(2026, 11, 23)),
        TimeChanged(347663, "2026-11-23T10:00:05", Clock(10, 0, 5), Clock(9, 0, 12, 325)),
        Basal(347670, "2026-11-23T09:30:00"),
        DateChanged(371070, "2026-11-29T12:00:00", new DateOnly(2026, 11, 29), new DateOnly(2026, 11, 29)),
        TimeChanged(371071, "2026-11-29T12:00:10", Clock(12, 0, 10), Clock(12, 59, 32, 338)),
        Basal(371080, "2026-11-29T13:30:00"),
        Basal(391622, "2026-12-04T06:00:00"),
    ];

    [Fact]
    public void A_stretch_logged_with_the_date_set_sixty_four_days_ahead_is_read_back_at_its_real_dates_across_the_gaps()
    {
        var events = DateSetSixtyFourDaysAhead();
        var at = events.ToDictionary(e => e.SeqNum);

        var clock = ClockOf(events);

        clock.ToUtc(at[251230]).Should().Be(new DateTime(2026, 10, 29, 1, 58, 34, 736, DateTimeKind.Utc));
        clock.ToUtc(at[265374]).Should().Be(new DateTime(2026, 11, 1, 23, 50, 34, 736, DateTimeKind.Utc));
        clock.Resolve(at[251230]).OffsetMinutes.Should().Be(-243);
        clock.ReadingOf(at[251230]).Should().Be(TandemClockReading.ClockChange);
        clock.ToUtc(at[347670]).Should().Be(new DateTime(2026, 11, 23, 15, 29, 22, 338, DateTimeKind.Utc));
        clock.ReadingOf(at[347670]).Should().Be(TandemClockReading.ClockChange);
        foreach (var seq in new uint[] { 236029, 251197, 265409, 371080, 391622 })
        {
            clock.ReadingOf(at[seq]).Should().Be(TandemClockReading.Zone, "seq {0} is read in the zone", seq);
            clock.ToUtc(at[seq]).Should().Be(Zone.ToUtc(at[seq].RawTimestampSeconds));
        }
    }

    [Fact]
    public void Each_stretch_between_the_sets_says_how_far_the_pump_clock_ran_ahead_of_the_zone()
    {
        var clock = ClockOf(DateSetSixtyFourDaysAhead());

        clock.Stretches.Select(s => (s.First, s.Last, s.Events, s.Ahead, s.AheadAtLast)).Should().Equal(
            (236029u, 251197u, 2, (TimeSpan?)null, (TimeSpan?)null),
            (251230u, 265374u, 2, TimeSpan.FromDays(64) - new TimeSpan(0, 0, 2, 34, 736), TimeSpan.FromDays(64) + new TimeSpan(0, 0, 57, 25, 264)),
            (265409u, 265409u, 1, null, null),
            (347670u, 347670u, 1, -new TimeSpan(0, 0, 59, 22, 338), -new TimeSpan(0, 0, 59, 22, 338)),
            (371080u, 391622u, 2, null, null));
        clock.Stretches[1].Should().Match<TandemClockStretch>(s =>
            s.PumpFrom == new DateTime(2026, 12, 31, 21, 56, 0) && s.PumpTo == new DateTime(2027, 1, 4, 19, 48, 0)
            && s.UtcFrom == new DateTime(2026, 10, 29, 1, 58, 34, 736) && s.UtcTo == new DateTime(2026, 11, 1, 23, 50, 34, 736));
        clock.Changes[0].Should().Match<TandemClockChange>(c =>
            c.DatePrior == new DateOnly(2026, 10, 28) && c.DateAfter == new DateOnly(2026, 12, 31)
            && c.PumpTime == new DateTime(2026, 10, 28, 21, 53, 10));
        clock.Changes[1].Should().Match<TandemClockChange>(c =>
            c.TimePrior == new TimeOnly(21, 53, 28, 75) && c.TimeAfter == new TimeOnly(21, 51, 0));
    }

    [Fact]
    public void The_pump_dates_of_a_stretch_logged_with_its_date_wrong_are_read_for_its_real_dates()
    {
        var clock = ClockOf(DateSetSixtyFourDaysAhead());

        clock.ShiftedPumpDates(new DateOnly(2026, 10, 25), new DateOnly(2026, 12, 4)).Should().Equal(
            (new DateOnly(2026, 12, 30), new DateOnly(2027, 1, 5)));
        clock.ShiftedPumpDates(new DateOnly(2026, 11, 4), new DateOnly(2026, 12, 4)).Should().BeEmpty(
            "the stretch's real dates end on 2026-11-01");
        clock.ShiftedPumpDates(new DateOnly(2026, 10, 30), new DateOnly(2026, 10, 30)).Should().Equal(
            (new DateOnly(2027, 1, 1), new DateOnly(2027, 1, 3)));
    }

    [Fact]
    public void The_pump_dates_of_a_wrong_date_are_read_when_no_time_set_is_beside_it_and_other_sets_came_before()
    {
        var clock = ClockOf(
        [
            TimeChanged(10, "2026-10-25T08:00:00", Clock(8, 0, 0), Clock(8, 5, 0)),
            DateChanged(11, "2026-10-25T08:06:00", new DateOnly(2026, 10, 25), new DateOnly(2026, 10, 25)),
            DateChanged(20, "2026-10-28T12:00:00", new DateOnly(2026, 10, 28), new DateOnly(2026, 11, 28)),
            DateChanged(30, "2026-12-01T12:00:00", new DateOnly(2026, 12, 1), new DateOnly(2026, 10, 31)),
        ]);

        clock.ShiftedPumpDates(new DateOnly(2026, 10, 25), new DateOnly(2026, 12, 4)).Should().Equal(
            (new DateOnly(2026, 11, 27), new DateOnly(2026, 12, 2)));
    }

    [Fact]
    public void A_set_whose_shift_cannot_be_read_hides_no_wrong_date_set_after_it()
    {
        var clock = ClockOf(
        [
            DateChanged(20, "2026-10-28T12:00:00", new DateOnly(2026, 10, 28), new DateOnly(2026, 11, 28)),
            Logged(13, 21, "2026-11-28T12:01:00"),
            DateChanged(30, "2026-12-01T12:00:00", new DateOnly(2026, 12, 1), new DateOnly(2026, 10, 31)),
            DateChanged(40, "2026-11-10T12:00:00", new DateOnly(2026, 11, 10), new DateOnly(2026, 11, 20)),
            DateChanged(50, "2026-11-22T12:00:00", new DateOnly(2026, 11, 22), new DateOnly(2026, 11, 12)),
        ]);

        clock.ShiftedPumpDates(new DateOnly(2026, 10, 25), new DateOnly(2026, 12, 4)).Should().Equal(
            (new DateOnly(2026, 11, 19), new DateOnly(2026, 11, 23)));
    }

    [Fact]
    public void A_change_with_no_event_after_it_is_not_used()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-11-03T07:00:00"),
            TimeChanged(101, "2026-11-03T09:00:00", TimeSpan.FromHours(9), TimeSpan.FromHours(8)),
        ];

        var clock = ClockOf(events);

        clock.ToUtc(events[0]).Should().Be(Zone.ToUtc(events[0].RawTimestampSeconds));
        clock.ReadingOf(events[0]).Should().Be(TandemClockReading.Zone);
        clock.Changes.Should().ContainSingle();
    }

    [Fact]
    public void A_change_whose_shift_cannot_be_read_is_not_used()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-11-03T07:00:00"),
            Logged(13, 101, "2026-11-03T09:00:00"),
            Basal(102, "2026-11-03T08:10:00"),
        ];

        var clock = ClockOf(events);

        clock.ToUtc(events[0]).Should().Be(Zone.ToUtc(events[0].RawTimestampSeconds));
        clock.ReadingOf(events[0]).Should().Be(TandemClockReading.ZoneBelowBreak);
        clock.Changes.Should().ContainSingle().Which.Shift.Should().BeNull();
    }

    [Fact]
    public void A_change_in_a_new_sequence_group_does_not_reach_the_group_before()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-11-03T07:00:00"),
            Basal(101, "2026-11-03T08:30:00"),
            TimeChanged(1, "2026-11-03T09:00:00", TimeSpan.FromHours(9), TimeSpan.FromHours(8), group: 2),
            Basal(2, "2026-11-03T08:10:00", group: 2),
        ];

        var clock = ClockOf(events);

        clock.ToUtc(events[1]).Should().Be(Zone.ToUtc(events[1].RawTimestampSeconds));
        clock.ReadingOf(events[1]).Should().Be(TandemClockReading.ZoneBelowBreak);
    }

    [Fact]
    public void A_cgm_reading_whose_sensor_time_is_ahead_keeps_its_pump_time()
    {
        var pumpTime = Logged(256, 500, "2026-11-03T10:00:00");
        var egvAhead = TandemTimeResolver.WallClock(pumpTime.RawTimestampSeconds).AddHours(1);
        var egvSeconds = (long)(egvAhead - TandemTimeResolver.WallClock(0)).TotalSeconds;
        var reading = Logged(256, 500, "2026-11-03T10:00:00",
            $$"""{"currentGlucoseDisplayValue": 120, "egvTimestamp": {{egvSeconds}}}""");
        var clock = TandemPumpClock.Of(Zone, [reading], []);

        var (at, rejected) = TandemCgmMapper.ReadingAt(reading, clock);

        rejected.Should().BeTrue();
        at.Utc.Should().Be(Utc(11, 3, 15, 0));
    }

    [Fact]
    public void A_cgm_reading_is_timed_by_its_sensor_time_read_at_the_pump_clock_offset()
    {
        var egvSeconds = Logged(256, 0, "2026-11-03T07:55:00").RawTimestampSeconds;
        List<TandemPumpEvent> events =
        [
            Logged(256, 100, "2026-11-03T08:00:00", $$"""{"currentGlucoseDisplayValue": 120, "egvTimestamp": {{egvSeconds}}}"""),
            TimeChanged(101, "2026-11-03T09:00:00", TimeSpan.FromHours(9), TimeSpan.FromHours(8)),
            Basal(102, "2026-11-03T08:10:00"),
        ];
        var clock = ClockOf(events);

        var glucose = new TandemCgmMapper(NullLogger.Instance, clock, TandemTestPump.Bare).Map(events);

        glucose.Should().ContainSingle().Which.Timestamp.Should().Be(Utc(11, 3, 11, 55));
    }

    [Fact]
    public void A_cgm_reading_whose_sensor_time_is_ahead_by_the_tolerance_is_timed_by_it()
    {
        var pumpTime = Logged(256, 0, "2026-11-03T10:00:00").RawTimestampSeconds;
        var egvSeconds = pumpTime + (long)DeviceClockSkew.Tolerance.TotalSeconds;
        var reading = Logged(256, 500, "2026-11-03T10:00:00",
            $$"""{"currentGlucoseDisplayValue": 120, "egvTimestamp": {{egvSeconds}}}""");
        var clock = TandemPumpClock.Of(Zone, [reading], []);

        var (at, rejected) = TandemCgmMapper.ReadingAt(reading, clock);

        rejected.Should().BeFalse();
        at.Utc.Should().Be(Utc(11, 3, 15, 0) + DeviceClockSkew.Tolerance);
    }

    [Fact]
    public void A_cgm_reading_with_no_sensor_time_is_timed_by_the_pump()
    {
        var reading = Logged(256, 500, "2026-11-03T10:00:00", """{"currentGlucoseDisplayValue": 120, "egvTimestamp": 0}""");
        var clock = TandemPumpClock.Of(Zone, [reading], []);

        var (at, rejected) = TandemCgmMapper.ReadingAt(reading, clock);

        rejected.Should().BeFalse();
        at.Utc.Should().Be(Utc(11, 3, 15, 0));
    }

    private static TandemPumpEvent SetBy(uint seq, string wall, TimeSpan shift)
    {
        var time = DateTime.Parse(wall, System.Globalization.CultureInfo.InvariantCulture).TimeOfDay;
        return TimeChanged(seq, wall, time, time + shift);
    }

    private static readonly TandemPumpEvent SetBackOnTime = SetBy(500, "2026-11-01T08:00:00", TimeSpan.FromHours(-1));
    private static readonly TandemPumpEvent ToLosAngeles = SetBy(1000, "2026-12-01T12:00:00", TimeSpan.FromHours(-3));
    private static readonly TandemPumpEvent FromLosAngeles = SetBy(1100, "2026-12-05T10:00:00", TimeSpan.FromHours(3));
    private static readonly TandemPumpEvent ToLosAngelesAgain = SetBy(1200, "2026-12-20T12:00:00", TimeSpan.FromHours(-3));

    /// <summary>What a run that reads the last of <paramref name="sets"/> first finds misread before it.</summary>
    private static (DateTime Since, DateTime Until)? Misread(DateTime first, params TandemPumpEvent[] sets) =>
        TandemPumpClock.MisreadBeforeSet(
            Zone, [Basal(sets[^1].SeqNum - 1, "2026-11-20T12:00:00"), Basal(sets[^1].SeqNum + 1, "2026-12-30T12:00:00")],
            sets, 1, sets[^1].SeqNum - 1, first);

    /// <summary>
    /// The zone does not know of a trip, so read back from the set that began one, all the days before it look wrong. They
    /// were right, for a pump that was set for daylight saving and for one that never was.
    /// </summary>
    [Fact]
    public void A_set_for_a_trip_the_zone_does_not_know_of_makes_no_earlier_day_wrong()
    {
        Misread(Utc(3, 20, 0, 0), SetBackOnTime, ToLosAngeles).Should().BeNull();
        Misread(Utc(11, 10, 0, 0), ToLosAngeles).Should().BeNull();
        Misread(Utc(3, 20, 0, 0), SetBackOnTime, ToLosAngeles, FromLosAngeles, ToLosAngelesAgain)
            .Should().BeNull("the days at home between two trips are right");
        Misread(Utc(3, 20, 0, 0), SetBackOnTime, SetBy(1000, "2026-12-01T12:00:00", TimeSpan.FromHours(-1)))
            .Should().BeNull("a pump set for daylight saving in time is not an hour ahead of it");
    }

    [Fact]
    public void The_set_that_ends_a_trip_or_a_mistake_makes_only_the_days_of_it_wrong()
    {
        var trip = Misread(Utc(3, 20, 0, 0), SetBackOnTime, ToLosAngeles, FromLosAngeles);
        trip!.Value.Until.Should().Be(Utc(12, 5, 18, 0));
        trip.Value.Since.Should().BeAfter(Utc(11, 30, 17, 0).AddTicks(-1)).And.BeBefore(Utc(12, 1, 17, 0));

        var mistake = Misread(
            Utc(3, 20, 0, 0), SetBackOnTime, SetBy(1000, "2026-12-01T12:00:00", TimeSpan.FromHours(1)),
            SetBy(1100, "2026-12-03T12:00:00", TimeSpan.FromHours(-1)));
        mistake!.Value.Until.Should().Be(Utc(12, 3, 16, 0));
        mistake.Value.Since.Should().BeAfter(Utc(11, 30, 17, 0).AddTicks(-1)).And.BeBefore(Utc(12, 1, 17, 0));
    }

    /// <summary>The newest event of the last run is the second of two sets, and no event had followed the first either.</summary>
    [Theory]
    [InlineData(1031)]
    [InlineData(1035)]
    public void Two_sets_in_a_row_that_no_event_followed_still_show_the_days_before_them(uint second)
    {
        TandemPumpEvent[] sets =
        [
            SetBy(1030, "2026-11-03T18:00:00", TimeSpan.FromHours(-1)), SetBy(second, "2026-11-03T17:00:10", TimeSpan.FromSeconds(20)),
        ];

        var misread = TandemPumpClock.MisreadBeforeSet(
            Zone, [Basal(1020, "2026-11-03T12:00:00"), .. sets, Basal(1040, "2026-11-03T17:30:00")], sets, 1, second, Utc(3, 20, 0, 0));

        misread!.Value.Since.Should().BeBefore(Utc(11, 1, 7, 0));
        misread.Value.Until.Should().BeCloseTo(Utc(11, 3, 22, 0), TimeSpan.FromMinutes(1));
    }

    /// <summary>A factory clock, set right when the pump is set up, does not count against a pump that is a few weeks old.</summary>
    [Fact]
    public void A_late_set_of_a_pump_set_up_some_weeks_before_is_found()
    {
        var misread = Misread(
            new DateTime(2008, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            DateChanged(1, "2008-01-01T00:05:00", new DateOnly(2008, 1, 1), new DateOnly(2026, 10, 1)),
            SetBy(1030, "2026-11-03T18:00:00", TimeSpan.FromHours(-1)));

        misread!.Value.Since.Should().BeBefore(Utc(11, 1, 7, 0)).And.BeAfter(Utc(10, 30, 0, 0));
    }

    [Fact]
    public void Past_days_are_read_back_only_from_a_set_that_put_the_clock_right()
    {
        static DateTime Read(string wall, uint seq, params TandemPumpEvent[] sets)
        {
            var ev = Basal(seq, wall);
            return TandemPumpClock.OfPastDays(Zone, [ev], sets, Utc(3, 20, 0, 0)).ToUtc(ev);
        }

        var late = SetBy(600, "2026-11-10T08:00:00", TimeSpan.FromHours(-1));

        Read("2026-11-05T12:00:00", 550, late).Should().Be(Utc(11, 5, 16, 0));
        Read("2026-11-05T12:00:00", 550, late, ToLosAngeles).Should().Be(Utc(11, 5, 16, 0), "the trip is not what put the clock right");
        Read("2026-11-20T12:00:00", 900, late, ToLosAngeles).Should().Be(Utc(11, 20, 17, 0));
        Read("2026-12-03T12:00:00", 1050, late, ToLosAngeles, FromLosAngeles).Should().Be(Utc(12, 3, 20, 0));
        Read("2026-12-03T12:00:00", 1050, late, ToLosAngeles, FromLosAngeles, ToLosAngelesAgain).Should().Be(Utc(12, 3, 20, 0));
    }

    /// <summary>A pump set back an hour just after its first event had the set, by its new clock, before that event.</summary>
    [Fact]
    public void A_set_dated_before_the_first_event_of_the_pump_is_not_read_back_from()
    {
        var set = SetBy(20, "2026-12-01T12:10:00", TimeSpan.FromHours(-1));
        var ev = Basal(10, "2026-12-01T12:00:00");

        Misread(Utc(12, 1, 17, 0), set).Should().BeNull();
        TandemPumpClock.OfPastDays(Zone, [ev], [set], Utc(12, 1, 17, 0)).ToUtc(ev).Should().Be(Utc(12, 1, 17, 0));
    }

    /// <summary>Every daylight saving set of this pump also corrects three minutes of drift.</summary>
    [Fact]
    public void Drift_corrected_by_later_sets_moves_no_past_day()
    {
        TandemPumpEvent[] sets =
        [
            SetBy(100, "2025-03-09T08:00:00", TimeSpan.FromMinutes(57)), SetBy(200, "2025-11-02T08:00:00", TimeSpan.FromMinutes(-63)),
            SetBy(300, "2026-03-08T08:00:00", TimeSpan.FromMinutes(57)), SetBy(400, "2026-11-01T08:00:00", TimeSpan.FromMinutes(-63)),
        ];
        var ev = Basal(50, "2025-01-20T12:00:00");

        TandemPumpClock.OfPastDays(Zone, [ev], sets, new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)).ToUtc(ev)
            .Should().Be(new DateTime(2025, 1, 20, 17, 0, 0, DateTimeKind.Utc));
    }
}
