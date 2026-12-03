using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Connectors.Tandem.Mappers;
using Nocturne.Connectors.Tandem.Models;
using Nocturne.Core.Models;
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

    private static DateTime Utc(int month, int day, int hour, int minute) =>
        new(2026, month, day, hour, minute, 0, DateTimeKind.Utc);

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
        var clock = TandemPumpClock.Of(Zone, events, []);

        events.Where(e => e.Name != "LID_TIME_CHANGED").Select(clock.ToUtc).Should().Equal(
            Utc(11, 3, 11, 0), Utc(11, 3, 12, 30), Utc(11, 3, 13, 10), Utc(11, 3, 14, 0));
        clock.Resolve(events[0]).OffsetMinutes.Should().Be(-240);
        clock.ReadingOf(events[0]).Should().Be(TandemClockReading.ClockChange);
        clock.ReadingOf(events[3]).Should().Be(TandemClockReading.Zone);
        clock.Changes.Should().ContainSingle().Which.Shift.Should().Be(TimeSpan.FromHours(-1));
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

        var zoneOnly = new TandemBasalMapper(NullLogger.Instance, TandemPumpClock.Of(Zone, [], []))
            .Map(events.Where(e => e.Name == "LID_BASAL_DELIVERY"), through, ignoreZeroUnitBasal: false).Spans;
        var spans = new TandemBasalMapper(NullLogger.Instance, TandemPumpClock.Of(Zone, events, []))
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
        var clock = TandemPumpClock.Of(Zone, events, []);

        var spans = new TandemBasalMapper(NullLogger.Instance, clock)
            .Map(events.Where(e => e.Name == "LID_BASAL_DELIVERY"), Utc(11, 1, 8, 0), ignoreZeroUnitBasal: false).Spans;

        spans.Select(s => s.StartTimestamp).Should().Equal(
            Utc(11, 1, 5, 40), Utc(11, 1, 6, 10), Utc(11, 1, 6, 50), Utc(11, 1, 7, 10));
        spans.Should().AllSatisfy(s => s.EndTimestamp.Should().BeAfter(s.StartTimestamp));
        spans.Skip(1).Should().AllSatisfy(s => s.UtcOffset.Should().Be(-300));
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

        var clock = TandemPumpClock.Of(Zone, events, []);

        events.Should().AllSatisfy(e =>
        {
            clock.Resolve(e).Should().Be(Zone.Resolve(e.RawTimestampSeconds));
            clock.ReadingOf(e).Should().Be(TandemClockReading.Zone);
        });
        clock.Changes.Should().BeEmpty();
        clock.Runs.Should().ContainSingle().Which.Should().Be(new TandemSequenceRun(1, 300, 303));
    }

    [Fact]
    public void With_no_clock_change_the_repeated_hour_is_read_as_the_zone_reads_it()
    {
        List<TandemPumpEvent> events =
        [
            Basal(300, "2026-11-01T01:30:00"),
            Basal(301, "2026-11-01T01:20:00"),
        ];

        var clock = TandemPumpClock.Of(Zone, events, []);

        Zone.Resolve(events[1].RawTimestampSeconds).Should()
            .NotBe(Zone.ResolveLater(TandemTimeResolver.WallClock(events[1].RawTimestampSeconds)));
        events.Should().AllSatisfy(e => clock.Resolve(e).Should().Be(Zone.Resolve(e.RawTimestampSeconds)));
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

        var clock = TandemPumpClock.Of(Zone, events, []);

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

        var clock = TandemPumpClock.Of(Zone, events, []);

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

        var clock = TandemPumpClock.Of(Zone, events, []);

        clock.Changes.Select(c => c.Shift).Should().Equal(TimeSpan.FromDays(31), TimeSpan.FromDays(-31));
        events.Where(e => e.Name == "LID_BASAL_DELIVERY").Select(clock.ToUtc).Should().Equal(
            Utc(11, 3, 12, 0), Utc(11, 3, 12, 40), Utc(11, 3, 13, 1));
        clock.Resolve(events[0]).OffsetMinutes.Should().Be(-300);
        clock.ReadingOf(events[0]).Should().Be(TandemClockReading.ClockChange);
        clock.ReadingOf(events[2]).Should().Be(TandemClockReading.ClockChange);
        clock.ReadingOf(events[4]).Should().Be(TandemClockReading.Zone);
    }

    [Fact]
    public void The_reading_does_not_cross_a_gap_in_the_sequence()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-11-03T07:00:00"),
            Basal(101, "2026-11-03T08:30:00"),
            TimeChanged(103, "2026-11-03T09:00:00", TimeSpan.FromHours(9), TimeSpan.FromHours(8)),
            Basal(104, "2026-11-03T08:10:00"),
        ];

        var clock = TandemPumpClock.Of(Zone, events, []);

        clock.ToUtc(events[1]).Should().Be(Zone.ToUtc(events[1].RawTimestampSeconds));
        clock.ReadingOf(events[1]).Should().Be(TandemClockReading.ZoneBelowGap);
        clock.ReadingOf(events[3]).Should().Be(TandemClockReading.Zone);
        clock.Runs.Should().Equal(new TandemSequenceRun(1, 100, 101), new TandemSequenceRun(1, 103, 104));
    }

    [Fact]
    public void A_change_with_no_event_after_it_is_not_used()
    {
        List<TandemPumpEvent> events =
        [
            Basal(100, "2026-11-03T07:00:00"),
            TimeChanged(101, "2026-11-03T09:00:00", TimeSpan.FromHours(9), TimeSpan.FromHours(8)),
        ];

        var clock = TandemPumpClock.Of(Zone, events, []);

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

        var clock = TandemPumpClock.Of(Zone, events, []);

        clock.ToUtc(events[0]).Should().Be(Zone.ToUtc(events[0].RawTimestampSeconds));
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

        var clock = TandemPumpClock.Of(Zone, events, []);

        clock.ToUtc(events[1]).Should().Be(Zone.ToUtc(events[1].RawTimestampSeconds));
        clock.ReadingOf(events[1]).Should().Be(TandemClockReading.ZoneBelowGap);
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
        var clock = TandemPumpClock.Of(Zone, events, []);

        var glucose = new TandemCgmMapper(NullLogger.Instance, clock).Map(events);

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
}
