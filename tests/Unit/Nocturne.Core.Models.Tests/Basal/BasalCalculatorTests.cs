using FluentAssertions;
using Nocturne.Core.Models.Basal;
using Nocturne.Core.Models.V4;
using Xunit;

namespace Nocturne.Core.Models.Tests.Basal;

[Trait("Category", "Unit")]
public class BasalCalculatorTests
{
    private const long HourMs = 3_600_000L;
    private const long DayMs = 24 * HourMs;
    private const long HalfMinuteMs = 30_000L;

    /// <summary>2026-01-15 00:00:00 UTC — a non-DST winter date for clean math.</summary>
    private const long Jan15Midnight = 1768435200000L;

    private static ScheduleEntry Entry(string time, double value, int? seconds = null)
        => new() { Time = time, Value = value, TimeAsSeconds = seconds ?? (int)TimeOnly.Parse(time).ToTimeSpan().TotalSeconds };

    private static ScheduleAssignment Assign(
        long start, long end, IReadOnlyList<ScheduleEntry>? entries = null,
        double percentage = 100, long timeshiftMs = 0, string? tz = "UTC")
        => new(start, end, "Default", entries ?? [Entry("00:00", 1.0)], percentage, timeshiftMs, tz);

    // ─── basic shape ───────────────────────────────────────────────────────────

    [Fact]
    public void Empty_window_yields_no_segments()
    {
        var window = new BasalWindow(Jan15Midnight, Jan15Midnight); // zero-length
        var assignment = Assign(0, long.MaxValue);

        BasalCalculator.BuildSegments(window, [assignment]).Should().BeEmpty();
    }

    [Fact]
    public void Inverted_window_yields_no_segments()
    {
        var window = new BasalWindow(Jan15Midnight + HourMs, Jan15Midnight);
        var assignment = Assign(0, long.MaxValue);

        BasalCalculator.BuildSegments(window, [assignment]).Should().BeEmpty();
    }

    [Fact]
    public void No_assignments_yields_no_segments()
    {
        var window = new BasalWindow(Jan15Midnight, Jan15Midnight + DayMs);
        BasalCalculator.BuildSegments(window, []).Should().BeEmpty();
    }

    // ─── single-entry schedule ─────────────────────────────────────────────────

    [Fact]
    public void Single_entry_24h_is_cut_where_the_next_day_starts_clipped_to_window()
    {
        var window = new BasalWindow(Jan15Midnight, Jan15Midnight + DayMs);
        var assignment = Assign(Jan15Midnight - DayMs, Jan15Midnight + 2 * DayMs,
            [Entry("00:00", 0.8)]);

        var segs = BasalCalculator.BuildSegments(window, [assignment]).ToList();

        segs.Select(s => (s.StartMills, s.EndMills, s.UnitsPerHour)).Should().Equal(
            (Jan15Midnight, Jan15Midnight + DayMs - HalfMinuteMs, 0.8),
            (Jan15Midnight + DayMs - HalfMinuteMs, Jan15Midnight + DayMs, 0.8));
        segs.Sum(s => s.Units).Should().BeApproximately(0.8 * 24, 1e-9);
    }

    [Fact]
    public void Empty_entries_yield_no_segments()
    {
        var window = new BasalWindow(Jan15Midnight, Jan15Midnight + 6 * HourMs);
        var assignment = Assign(Jan15Midnight, Jan15Midnight + DayMs, []);

        BasalCalculator.BuildSegments(window, [assignment]).Should().BeEmpty();
    }

    [Fact]
    public void Empty_entries_leave_a_gap_between_scheduled_assignments()
    {
        var window = new BasalWindow(Jan15Midnight, Jan15Midnight + 3 * HourMs);
        var assignments = new[]
        {
            Assign(Jan15Midnight, Jan15Midnight + HourMs, [Entry("00:00", 0.6)]),
            Assign(Jan15Midnight + HourMs, Jan15Midnight + 2 * HourMs, []),
            Assign(Jan15Midnight + 2 * HourMs, Jan15Midnight + DayMs, [Entry("00:00", 0.9)]),
        };

        BasalCalculator.BuildSegments(window, assignments)
            .Select(s => (s.StartMills, s.EndMills, s.UnitsPerHour))
            .Should().Equal(
                (Jan15Midnight, Jan15Midnight + HourMs, 0.6),
                (Jan15Midnight + 2 * HourMs, Jan15Midnight + 3 * HourMs, 0.9));
    }

    // ─── multi-entry schedule, UTC, integration ────────────────────────────────

    [Fact]
    public void Multi_entry_emits_one_segment_per_entry_within_a_day()
    {
        // Schedule: 00:00 → 0.5, 06:00 → 1.0, 22:00 → 0.7
        var window = new BasalWindow(Jan15Midnight, Jan15Midnight + DayMs);
        var assignment = Assign(0, long.MaxValue,
            [Entry("00:00", 0.5), Entry("06:00", 1.0), Entry("22:00", 0.7)]);

        var segs = BasalCalculator.BuildSegments(window, [assignment]).ToList();

        // Each entry takes effect half a minute before its time, as a lookup rounds to the minute.
        segs.Select(s => (s.StartMills - Jan15Midnight, s.EndMills - Jan15Midnight, s.UnitsPerHour)).Should().Equal(
            (0L, 6 * HourMs - HalfMinuteMs, 0.5),
            (6 * HourMs - HalfMinuteMs, 22 * HourMs - HalfMinuteMs, 1.0),
            (22 * HourMs - HalfMinuteMs, DayMs - HalfMinuteMs, 0.7),
            (DayMs - HalfMinuteMs, DayMs, 0.5));
        segs.Sum(s => s.Units).Should().BeApproximately(20.4, 1e-9);
    }

    [Fact]
    public void Window_starts_mid_segment_takes_active_rate_until_next_boundary()
    {
        // Schedule: 00:00 → 0.5, 06:00 → 1.0
        // Window: 03:00 to 09:00 → segment (03:00..06:00 at 0.5), (06:00..09:00 at 1.0)
        var window = new BasalWindow(Jan15Midnight + 3 * HourMs, Jan15Midnight + 9 * HourMs);
        var assignment = Assign(0, long.MaxValue,
            [Entry("00:00", 0.5), Entry("06:00", 1.0)]);

        var segs = BasalCalculator.BuildSegments(window, [assignment]).ToList();

        segs.Select(s => (s.StartMills, s.EndMills, s.UnitsPerHour)).Should().Equal(
            (Jan15Midnight + 3 * HourMs, Jan15Midnight + 6 * HourMs - HalfMinuteMs, 0.5),
            (Jan15Midnight + 6 * HourMs - HalfMinuteMs, Jan15Midnight + 9 * HourMs, 1.0));
    }

    [Fact]
    public void Multi_day_window_repeats_schedule_per_day()
    {
        // 3-day window with constant 1.0 schedule should produce the same total as the closed form.
        var window = new BasalWindow(Jan15Midnight, Jan15Midnight + 3 * DayMs);
        var assignment = Assign(0, long.MaxValue,
            [Entry("00:00", 1.0), Entry("12:00", 2.0)]);

        var total = BasalCalculator.BuildSegments(window, [assignment]).Sum(s => s.Units);

        // 3 days × (12h × 1.0 + 12h × 2.0) = 3 × 36 = 108
        total.Should().BeApproximately(108.0, 1e-9);
    }

    // ─── CCP scaling ───────────────────────────────────────────────────────────

    [Fact]
    public void Ccp_percentage_scales_effective_rate_but_not_scheduled()
    {
        var window = new BasalWindow(Jan15Midnight, Jan15Midnight + 4 * HourMs);
        var assignment = Assign(0, long.MaxValue,
            [Entry("00:00", 1.0)],
            percentage: 80);

        var seg = BasalCalculator.BuildSegments(window, [assignment]).Single();
        seg.UnitsPerHour.Should().BeApproximately(0.8, 1e-9);
        seg.ScheduledUnitsPerHour.Should().Be(1.0);
        seg.Units.Should().BeApproximately(0.8 * 4, 1e-9);
    }

    [Fact]
    public void A_timeshift_starts_each_entry_that_many_hours_later()
    {
        var window = new BasalWindow(Jan15Midnight + 4 * HourMs, Jan15Midnight + 8 * HourMs);
        var assignment = Assign(0, long.MaxValue,
            [Entry("00:00", 0.5), Entry("06:00", 1.0)],
            timeshiftMs: HourMs);

        var segs = BasalCalculator.BuildSegments(window, [assignment]).ToList();

        segs.Select(s => (s.StartMills, s.EndMills, s.UnitsPerHour)).Should().Equal(
            (Jan15Midnight + 4 * HourMs, Jan15Midnight + 7 * HourMs - HalfMinuteMs, 0.5),
            (Jan15Midnight + 7 * HourMs - HalfMinuteMs, Jan15Midnight + 8 * HourMs, 1.0));
    }

    // ─── multiple assignments (mid-window switch) ──────────────────────────────

    [Fact]
    public void Multiple_assignments_chronological_no_gap()
    {
        // First half: profile A at 0.5; second half: profile B at 1.5.
        var midWindow = Jan15Midnight + 12 * HourMs;
        var window = new BasalWindow(Jan15Midnight, Jan15Midnight + DayMs);
        var profileA = new ScheduleAssignment(
            Jan15Midnight, midWindow, "A", [Entry("00:00", 0.5)], 100, 0, "UTC");
        var profileB = new ScheduleAssignment(
            midWindow, Jan15Midnight + DayMs, "B", [Entry("00:00", 1.5)], 100, 0, "UTC");

        var segs = BasalCalculator.BuildSegments(window, [profileA, profileB]).ToList();

        segs.Select(s => (s.ProfileName, s.UnitsPerHour)).Should().Equal(("A", 0.5), ("B", 1.5), ("B", 1.5));
        for (var i = 1; i < segs.Count; i++)
            segs[i].StartMills.Should().Be(segs[i - 1].EndMills);
        segs.Sum(s => s.Units).Should().BeApproximately(0.5 * 12 + 1.5 * 12, 1e-9);
    }

    [Fact]
    public void Out_of_order_assignments_are_sorted_chronologically()
    {
        var midWindow = Jan15Midnight + 12 * HourMs;
        var window = new BasalWindow(Jan15Midnight, Jan15Midnight + DayMs);
        var second = new ScheduleAssignment(
            midWindow, Jan15Midnight + DayMs, "B", [Entry("00:00", 1.5)], 100, 0, "UTC");
        var first = new ScheduleAssignment(
            Jan15Midnight, midWindow, "A", [Entry("00:00", 0.5)], 100, 0, "UTC");

        var segs = BasalCalculator.BuildSegments(window, [second, first]).ToList();

        segs.Select(s => s.ProfileName).Should().Equal("A", "B", "B");
    }

    [Fact]
    public void Assignment_outside_window_is_skipped()
    {
        var window = new BasalWindow(Jan15Midnight, Jan15Midnight + 6 * HourMs);
        var inside = Assign(Jan15Midnight, Jan15Midnight + 6 * HourMs, [Entry("00:00", 1.0)]);
        var beforeWindow = new ScheduleAssignment(
            Jan15Midnight - 2 * DayMs, Jan15Midnight - DayMs, "Old",
            [Entry("00:00", 99.0)], 100, 0, "UTC");

        var segs = BasalCalculator.BuildSegments(window, [beforeWindow, inside]).ToList();

        segs.Should().AllSatisfy(s => s.UnitsPerHour.Should().Be(1.0));
    }

    // ─── duplicate entries (review #1) ─────────────────────────────────────────

    [Fact]
    public void Duplicate_entries_at_same_time_keep_last_value()
    {
        // Two entries at 06:00 — last upload should win (0.5, not 0.9).
        var window = new BasalWindow(Jan15Midnight, Jan15Midnight + DayMs);
        var assignment = Assign(0, long.MaxValue,
            [Entry("00:00", 0.4), Entry("06:00", 0.9), Entry("06:00", 0.5)]);

        var segs = BasalCalculator.BuildSegments(window, [assignment]).ToList();

        // The 0.9 must NOT appear.
        segs.Select(s => s.UnitsPerHour).Should().Equal(0.4, 0.5, 0.4);
        segs[1].StartMills.Should().Be(Jan15Midnight + 6 * HourMs - HalfMinuteMs);
    }

    // ─── DST handling (review #2) ──────────────────────────────────────────────

    [Fact]
    public void Dst_spring_forward_skipped_local_hour_resolves_to_gap_end()
    {
        // 2026-03-08 02:00 EST → 03:00 EDT. Local 02:30 doesn't exist.
        // A schedule entry at 02:30 should activate at the moment the gap ends (03:00 EDT).
        // 03:00 EDT = 07:00 UTC.
        var marchSundayMidnight = new DateTimeOffset(2026, 3, 8, 5, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds(); // 2026-03-08 00:00 EST = 05:00 UTC
        var window = new BasalWindow(marchSundayMidnight, marchSundayMidnight + DayMs);
        var assignment = Assign(0, long.MaxValue,
            [Entry("00:00", 0.5), Entry("02:30", 1.0)],
            tz: "America/New_York");

        var segs = BasalCalculator.BuildSegments(window, [assignment]).ToList();

        // The 02:30 boundary lands at 03:00 EDT = 07:00 UTC, less the half minute a lookup rounds by
        var transitionUtc = new DateTimeOffset(2026, 3, 8, 7, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() - HalfMinuteMs;
        var transitionSeg = segs.FirstOrDefault(s => s.StartMills == transitionUtc);
        transitionSeg.UnitsPerHour.Should().Be(1.0,
            "the 02:30 entry should activate at the end of the DST gap");
    }

    // ─── timeshift edge cases ──────────────────────────────────────────────────

    [Fact]
    public void A_negative_timeshift_starts_each_entry_that_many_hours_earlier_in_order()
    {
        var window = new BasalWindow(Jan15Midnight, Jan15Midnight + DayMs);
        var assignment = Assign(0, long.MaxValue,
            [Entry("00:00", 0.5), Entry("06:00", 1.0)],
            timeshiftMs: -2 * HourMs);

        var segs = BasalCalculator.BuildSegments(window, [assignment]).ToList();

        segs.Select(s => (s.StartMills, s.EndMills, s.UnitsPerHour)).Should().Equal(
            (Jan15Midnight, Jan15Midnight + 4 * HourMs - HalfMinuteMs, 0.5),
            (Jan15Midnight + 4 * HourMs - HalfMinuteMs, Jan15Midnight + 22 * HourMs - HalfMinuteMs, 1.0),
            (Jan15Midnight + 22 * HourMs - HalfMinuteMs, Jan15Midnight + DayMs, 0.5));
    }

    [Fact]
    public void Empty_entries_with_ccp_percentage_yield_no_segments()
    {
        var window = new BasalWindow(Jan15Midnight, Jan15Midnight + 4 * HourMs);
        var assignment = Assign(Jan15Midnight, Jan15Midnight + DayMs, [],
            percentage: 80);

        BasalCalculator.BuildSegments(window, [assignment]).Should().BeEmpty();
    }

    // ─── agreement with the lookup at one time ─────────────────────────────────

    /// <summary>
    /// The first entry of each schedule is not at midnight, so the hours before it read the earliest entry,
    /// from whatever hour the window starts.
    /// </summary>
    [Theory]
    [InlineData(0, "UTC")]
    [InlineData(3, "UTC")]
    [InlineData(-3, "UTC")]
    [InlineData(23, "Pacific/Auckland")]
    [InlineData(-23, "America/New_York")]
    public void Every_hour_reads_the_entry_a_lookup_at_that_time_reads(int timeshiftHours, string timezone)
    {
        List<ScheduleEntry> entries = [Entry("22:00", 0.5), Entry("06:00", 1.0), Entry("12:30", 1.7), Entry("06:00", 1.2)];
        var end = Jan15Midnight + 2 * DayMs;

        for (var start = Jan15Midnight; start < Jan15Midnight + DayMs; start += HourMs)
        {
            var segs = BasalCalculator.BuildSegments(
                new BasalWindow(start, end),
                [Assign(0, long.MaxValue, entries, timeshiftMs: timeshiftHours * HourMs, tz: timezone)]).ToList();

            segs[0].StartMills.Should().Be(start);
            segs[^1].EndMills.Should().Be(end);
            for (var t = start; t < end; t += HourMs / 2)
            {
                var local = ScheduleEntryTime.SecondsOfDay(t, TimeZoneInfo.FindSystemTimeZoneById(timezone));
                var second = (local - timeshiftHours * 3600 + 86_400) % 86_400;
                ScheduleEntryTime.TryEntryAt(entries, second, e => e.TimeAsSeconds!.Value, out var expected);
                segs.Single(s => s.StartMills <= t && t < s.EndMills).UnitsPerHour
                    .Should().Be(expected.Value, "from {0} at {1}", start, t);
            }
        }
    }

    [Fact]
    public void A_night_before_the_first_entry_is_given_at_the_earliest_entrys_rate()
    {
        var segs = BasalCalculator.BuildSegments(
            new BasalWindow(Jan15Midnight - 4 * HourMs, Jan15Midnight + 8 * HourMs),
            [Assign(0, long.MaxValue, [Entry("06:00", 1.0), Entry("22:00", 0.5)])]).ToList();

        segs.Select(s => (s.StartMills - Jan15Midnight, s.EndMills - Jan15Midnight, s.UnitsPerHour)).Should().Equal(
            (-4 * HourMs, -2 * HourMs - HalfMinuteMs, 1.0),
            (-2 * HourMs - HalfMinuteMs, -HalfMinuteMs, 0.5),
            (-HalfMinuteMs, 6 * HourMs - HalfMinuteMs, 1.0),
            (6 * HourMs - HalfMinuteMs, 8 * HourMs, 1.0));
        segs.Sum(s => s.Units).Should().BeApproximately(11.0, 1e-9);
    }

    [Fact]
    public void Of_two_entries_inside_a_spring_forward_gap_the_later_is_in_force_after_it()
    {
        // 2026-03-08 02:00 EST → 03:00 EDT, at 07:00 UTC.
        var gapEnd = new DateTimeOffset(2026, 3, 8, 7, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();

        var segs = BasalCalculator.BuildSegments(
            new BasalWindow(gapEnd - HourMs, gapEnd + HourMs),
            [Assign(0, long.MaxValue, [Entry("00:00", 0.5), Entry("02:00", 0.8), Entry("02:30", 1.0)], tz: "America/New_York")])
            .ToList();

        segs.Select(s => (s.StartMills, s.UnitsPerHour)).Should().Equal((gapEnd - HourMs, 0.5), (gapEnd - HalfMinuteMs, 1.0));
    }

    /// <summary>
    /// The clocks change once in the two days: back at 01:00 UTC-4 in New York, back over midnight in Havana,
    /// back by half an hour on Lord Howe Island, and forward in New York.
    /// </summary>
    [Theory]
    [InlineData("America/New_York", "2026-10-31T12:00Z", 0)]
    [InlineData("America/New_York", "2026-10-31T12:00Z", 3)]
    [InlineData("America/New_York", "2026-10-31T12:00Z", -3)]
    [InlineData("America/Havana", "2020-10-31T12:00Z", 0)]
    [InlineData("Australia/Lord_Howe", "2026-04-04T00:00Z", 0)]
    [InlineData("America/New_York", "2026-03-07T12:00Z", 0)]
    public void Across_a_clock_change_every_window_start_reads_the_entry_a_lookup_reads(
        string timezone, string from, int timeshiftHours)
    {
        const long step = 15 * 60_000L;
        List<ScheduleEntry> entries =
            [Entry("00:00", 0.5), Entry("00:30", 0.6), Entry("01:30", 1.0), Entry("01:45", 1.1), Entry("08:00", 0.7), Entry("23:30", 0.9)];
        var zone = TimeZoneInfo.FindSystemTimeZoneById(timezone);
        var first = DateTimeOffset.Parse(from, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds();
        var end = first + 36 * HourMs;
        zone.GetUtcOffset(DateTimeOffset.FromUnixTimeMilliseconds(first))
            .Should().NotBe(zone.GetUtcOffset(DateTimeOffset.FromUnixTimeMilliseconds(end)), "the clocks change in between");

        for (var start = first; start < end; start += step)
        {
            var segs = BasalCalculator.BuildSegments(
                new BasalWindow(start, end),
                [Assign(0, long.MaxValue, entries, timeshiftMs: timeshiftHours * HourMs, tz: timezone)]).ToList();

            for (var t = start; t < end; t += step)
            {
                var second = (ScheduleEntryTime.SecondsOfDay(t, zone) - timeshiftHours * 3600 + 86_400) % 86_400;
                ScheduleEntryTime.TryEntryAt(entries, second, e => e.TimeAsSeconds!.Value, out var expected);
                segs.Single(s => s.StartMills <= t && t < s.EndMills).UnitsPerHour
                    .Should().Be(expected.Value, "from {0} at {1}", start, t);
            }
        }
    }

    /// <summary>Every time is half a minute early, as a lookup rounds to the minute.</summary>
    [Theory]
    [InlineData("2026-11-01T05:00Z", 0.5 * 0.5 + 0.5 * 1.0 + 0.5 * 0.5 + 6.5 * 1.0)]
    [InlineData("2026-11-01T06:10Z", 0.5 * 20 / 60 + 6.5 * 1.0)]
    public void In_the_hour_the_clocks_repeat_each_entry_starts_twice(string from, double expectedUnits)
    {
        var clockChange = new DateTimeOffset(2026, 11, 1, 6, 0, 0, TimeSpan.Zero).ToUnixTimeMilliseconds() - HalfMinuteMs;
        var start = DateTimeOffset.Parse(from, System.Globalization.CultureInfo.InvariantCulture).ToUnixTimeMilliseconds() - HalfMinuteMs;
        (long, double)[] steps =
        [
            (clockChange - HourMs, 0.5), (clockChange - HourMs / 2, 1.0), (clockChange, 0.5), (clockChange + HourMs / 2, 1.0),
        ];

        var segs = BasalCalculator.BuildSegments(
            new BasalWindow(start, clockChange + 7 * HourMs),
            [Assign(0, long.MaxValue, [Entry("00:00", 0.5), Entry("01:30", 1.0), Entry("08:00", 0.7)], tz: "America/New_York")])
            .ToList();

        var inForceAtStart = steps.Last(s => s.Item1 <= start).Item2;
        segs.Select(s => (s.StartMills, s.UnitsPerHour))
            .Should().Equal([(start, inForceAtStart), .. steps.Where(s => s.Item1 > start)]);
        segs.Sum(s => s.Units).Should().BeApproximately(expectedUnits, 1e-9);
    }

    /// <summary>Read half a minute before its time, a start inside a minute would still give the entry before it.</summary>
    [Fact]
    public void An_entry_that_starts_inside_a_minute_takes_effect_with_the_minute_after_it()
    {
        var segs = BasalCalculator.BuildSegments(
            new BasalWindow(Jan15Midnight, Jan15Midnight + 8 * HourMs),
            [Assign(0, long.MaxValue, [Entry("00:00", 0.5), Entry("06:00:20", 1.0)])]).ToList();

        segs.Select(s => (s.StartMills - Jan15Midnight, s.UnitsPerHour)).Should().Equal(
            (0L, 0.5), (6 * HourMs + HalfMinuteMs, 1.0));
    }

    [Theory]
    [InlineData("UTC", 0)]
    [InlineData("Europe/London", 0)]
    [InlineData("Europe/London", 5_400_000)]
    [InlineData("America/Santiago", -3_600_000)]
    public void Every_segment_reads_the_entry_in_force_at_its_start_whatever_the_order_entries_are_listed_in(string tz, long timeshiftMs)
    {
        var random = new Random(7);
        var entries = Enumerable.Range(0, 40)
            .Select(i => new ScheduleEntry { TimeAsSeconds = random.Next(1, 48) * 1_800, Value = i })
            .ToList();
        var window = new BasalWindow(Jan15Midnight, Jan15Midnight + 330 * DayMs);

        var segments = BasalCalculator.BuildSegments(
            window, [Assign(window.StartMills, window.EndMills, entries, timeshiftMs: timeshiftMs, tz: tz)]).ToList();

        segments[0].StartMills.Should().Be(window.StartMills);
        segments[^1].EndMills.Should().Be(window.EndMills);
        segments.Zip(segments.Skip(1)).Should().OnlyContain(pair =>
            pair.First.EndMills == pair.Second.StartMills && pair.First.StartMills < pair.First.EndMills);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(tz);
        foreach (var segment in segments)
        {
            ScheduleEntryTime.TryEntryAt(
                entries, ScheduleShift.SecondOfDayAt(segment.StartMills, zone, timeshiftMs), e => e.TimeAsSeconds!.Value, out var inForce);
            segment.ScheduledUnitsPerHour.Should().Be(inForce.Value);
        }
    }

    [Fact]
    public void A_year_of_a_long_schedule_is_cut_without_reading_the_whole_schedule_at_every_cut()
    {
        var entries = Enumerable.Range(0, 1_440).Select(i => new ScheduleEntry { TimeAsSeconds = i * 60, Value = i }).ToList();
        var window = new BasalWindow(Jan15Midnight, Jan15Midnight + 365 * DayMs);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        var allocated = GC.GetAllocatedBytesForCurrentThread();

        var count = BasalCalculator.BuildSegments(window, [Assign(window.StartMills, window.EndMills, entries)]).Count();

        // The midnight that ends the window is read half a minute before it.
        count.Should().Be(365 * 1_440 + 1);
        (GC.GetAllocatedBytesForCurrentThread() - allocated).Should().BeLessThan(60_000_000);
        clock.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(4));
    }
}
