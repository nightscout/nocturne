using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models.Analytics;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Tests.Statistics;

public class GlucoseGapsCalculatorTests
{
    private static readonly DateTime Midnight = new(2026, 5, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime NextMidnight = Midnight.AddDays(1);
    private static readonly DateTime MuchLater = Midnight.AddDays(30);

    /// <summary>A connection that sent readings long before the period.</summary>
    private static readonly GlucoseConnection Phone = new("phone", Midnight.AddDays(-90));

    private static DateTime At(double hours) => Midnight.AddHours(hours);

    private static (GlucoseArrival, GlucoseConnection) Copy(
        GlucoseConnection connection, DateTime at, DateTime arrivedAt, bool shown = true) =>
        (new GlucoseArrival(new GlucoseStreamReading(Guid.NewGuid(), at, null, connection.Key, null), arrivedAt, null, shown), connection);

    /// <summary>A reading every <paramref name="cadence"/> minutes of [from, to), each arriving when <paramref name="arrival"/> says.</summary>
    private static List<(GlucoseArrival, GlucoseConnection)> Series(
        GlucoseConnection connection, DateTime from, DateTime to, Func<DateTime, DateTime>? arrival = null,
        bool shown = true, double cadence = 5)
    {
        var series = new List<(GlucoseArrival, GlucoseConnection)>();
        for (var at = from; at < to; at = at.AddMinutes(cadence))
            series.Add(Copy(connection, at, arrival?.Invoke(at) ?? at.AddMinutes(1), shown));
        return series;
    }

    /// <summary>On time, but what is dated in [from, to) came at <paramref name="caughtUp"/>.</summary>
    private static Func<DateTime, DateTime> Outage(double from, double to, double caughtUp) =>
        at => at >= At(from) && at < At(to) ? At(caughtUp) : at.AddMinutes(1);

    private static GlucoseGapsReport Day(
        IReadOnlyCollection<(GlucoseArrival, GlucoseConnection)> arrivals, DateTime? now = null) =>
        GlucoseGapsCalculator.Build(arrivals, Midnight, NextMidnight, now ?? MuchLater);

    private static (double Start, double End, double? FilledAt) Hours(GlucoseGap gap) => (
        Hour(gap.StartMills), Hour(gap.EndMills), gap.FilledAtMills is { } filled ? Hour(filled) : null);

    private static double Hour(long mills) => (mills - Midnight.ToMills()) / 3_600_000.0;

    [Fact]
    public void A_day_that_arrived_as_it_came_is_covered_at_the_time_as_it_is_now()
    {
        var report = Day(Series(Phone, Midnight, NextMidnight));

        report.CoverageNowPercent.Should().BeApproximately(100, 1e-9);
        report.CoverageAtTheTimePercent.Should().BeApproximately(100, 1e-9);
        report.LateAfterMinutes.Should().Be(12);
        report.KnownFromMills.Should().BeNull();
        report.NotKnown.Should().BeEmpty();
        report.Gaps.Should().BeEmpty();
    }

    [Fact]
    public void A_gap_that_was_filled_later_counts_now_and_not_at_the_time()
    {
        var report = Day(Series(Phone, Midnight, NextMidnight, Outage(10, 13, 13.5)));

        report.CoverageNowPercent.Should().BeApproximately(100, 1e-9);
        report.CoverageAtTheTimePercent.Should().BeApproximately(100 * 21 / 24.0, 1e-9);
        var gap = report.Gaps.Should().ContainSingle().Subject;
        Hours(gap).Should().Be((10 - 5 / 60.0, 13.0, 13.5));
        gap.DurationMinutes.Should().Be(185);
        gap.Ongoing.Should().BeFalse();
    }

    [Theory]
    [InlineData(12 * 60, 100)]
    [InlineData(12 * 60 + 1, 0)]
    public void A_reading_is_late_only_when_it_took_more_than_twelve_minutes(int seconds, double covered)
    {
        var report = Day(Series(Phone, Midnight, NextMidnight, at => at.AddSeconds(seconds)));

        report.CoverageAtTheTimePercent.Should().BeApproximately(covered, 1e-9);
    }

    [Fact]
    public void A_source_that_is_always_late_was_never_there_at_the_time()
    {
        var report = Day(Series(Phone, Midnight, NextMidnight, at => at.AddHours(2)));

        report.CoverageNowPercent.Should().BeApproximately(100, 1e-9);
        report.CoverageAtTheTimePercent.Should().Be(0);
        Hours(report.Gaps.Should().ContainSingle().Subject).Should().Be((0.0, 24.0, 24 - 15 / 60.0 + 2),
            "the last readings are not needed to close the gap");
    }

    [Fact]
    public void Single_late_readings_count_in_the_figure_and_make_no_gap()
    {
        var report = Day(Series(Phone, Midnight, NextMidnight, at => at.AddMinutes(at.Minute % 10 == 5 ? 30 : 1)));

        report.CoverageNowPercent.Should().BeApproximately(100, 1e-9);
        report.CoverageAtTheTimePercent.Should().BeApproximately(50, 1e-9, "a late reading leaves its own five minutes uncovered");
        report.Gaps.Should().BeEmpty();
    }

    [Fact]
    public void A_gap_that_is_still_open_stands_in_the_list_newest_first()
    {
        var report = Day(
        [
            .. Series(Phone, Midnight, At(4)),
            .. Series(Phone, At(6), NextMidnight, Outage(10, 13, 13.5)),
        ]);

        report.CoverageNowPercent.Should().BeApproximately(100 * 22 / 24.0, 1e-9);
        report.CoverageAtTheTimePercent.Should().BeApproximately(100 * 19 / 24.0, 1e-9);
        report.Gaps.Select(Hours).Should().Equal((10 - 5 / 60.0, 13.0, 13.5), (4 - 5 / 60.0, 6.0, null));
    }

    [Fact]
    public void A_gap_filled_in_part_is_split_into_what_was_filled_and_what_is_open()
    {
        var report = Day(
        [
            .. Series(Phone, Midnight, At(11), Outage(10, 11, 13.5)),
            .. Series(Phone, At(13), NextMidnight),
        ]);

        report.Gaps.Select(Hours).Should().Equal(
            (11 - 5 / 60.0, 13.0, null), (10 - 5 / 60.0, 11 - 5 / 60.0, 13.5));
    }

    [Fact]
    public void One_straggler_does_not_move_when_a_gap_was_filled()
    {
        var report = Day(Series(Phone, Midnight, NextMidnight, at =>
            at == At(11) ? At(20) : at >= At(12) && at < At(13) ? At(14) : Outage(10, 12, 13.5)(at)));

        Hours(report.Gaps.Should().ContainSingle().Subject).Should().Be((10 - 5 / 60.0, 13.0, 14.0));
    }

    [Fact]
    public void Stragglers_that_leave_a_gap_among_them_do_move_it()
    {
        var report = Day(Series(Phone, Midnight, NextMidnight, at =>
            at >= At(11) && at < At(11.5) ? At(20) : Outage(10, 13, 13.5)(at)));

        report.Gaps.Should().ContainSingle().Which.FilledAtMills.Should().Be(At(20).ToMills());
    }

    [Fact]
    public void The_earliest_copy_decides_when_two_sources_send_one_reading()
    {
        var cloud = new GlucoseConnection("cloud", Midnight.AddDays(-30));

        var report = Day(
        [
            .. Series(Phone, Midnight, NextMidnight, Outage(10, 13, 13.5)),
            .. Series(cloud, At(9).AddMinutes(1), At(14), shown: false),
        ]);

        report.CoverageAtTheTimePercent.Should().BeApproximately(100, 1e-9);
        report.Gaps.Should().BeEmpty();
    }

    [Fact]
    public void A_gap_is_filled_by_the_first_copy_that_came()
    {
        var cloud = new GlucoseConnection("cloud", Midnight.AddDays(-30));

        var report = Day(
        [
            .. Series(Phone, Midnight, NextMidnight, Outage(10, 13, 20)),
            .. Series(cloud, At(9), At(14), at => At(15), shown: false),
        ]);

        report.Gaps.Should().ContainSingle().Which.FilledAtMills.Should().Be(At(15).ToMills());
    }

    /// <summary>Its neighbors of the same source are other readings, however near.</summary>
    [Fact]
    public void A_one_minute_sensors_late_reading_is_late_though_the_next_one_was_not()
    {
        var report = Day(Series(Phone, Midnight, NextMidnight, at => at.AddMinutes(at.Minute % 2 == 1 ? 30 : 1), cadence: 1));

        report.CoverageAtTheTimePercent.Should().BeApproximately(50, 1e-9);
    }

    [Fact]
    public void Imported_history_is_left_out_and_the_report_says_from_when_it_knows()
    {
        var started = new GlucoseConnection("new", At(12));

        var report = Day(Series(started, Midnight, NextMidnight, at => at < At(12) ? At(12) : at.AddMinutes(1)));

        report.CoverageNowPercent.Should().BeApproximately(100, 1e-9);
        report.CoverageAtTheTimePercent.Should().BeApproximately(100, 1e-9);
        report.KnownFromMills.Should().Be(At(12).AddMinutes(-10).ToMills(), "that reading was not late");
        report.NotKnown.Should().BeEmpty();
        report.Gaps.Should().BeEmpty("an import is not a gap that was filled");
    }

    [Fact]
    public void With_imported_readings_only_there_is_no_figure_for_the_time()
    {
        var import = new GlucoseConnection("import", MuchLater);

        var report = Day([.. Series(import, Midnight, At(4), _ => MuchLater), .. Series(import, At(6), At(20), _ => MuchLater)]);

        report.CoverageNowPercent.Should().BeApproximately(100 * 18 / 24.0, 1e-9);
        report.CoverageAtTheTimePercent.Should().BeNull();
        report.Gaps.Select(Hours).Should().Equal([(4 - 5 / 60.0, 6.0, null)], "the end of an import is no gap");
    }

    [Fact]
    public void History_that_a_new_source_brought_for_the_time_after_the_old_one_stopped_is_left_out()
    {
        var next = new GlucoseConnection("next", At(18));

        var report = Day(
        [
            .. Series(Phone, Midnight, At(6)),
            .. Series(next, At(6), NextMidnight, at => at < At(18) ? At(18) : at.AddMinutes(1)),
        ]);

        report.CoverageAtTheTimePercent.Should().BeApproximately(100, 1e-3);
        report.KnownFromMills.Should().BeNull();
        var span = report.NotKnown.Should().ContainSingle().Subject;
        Hour(span.StartMills).Should().BeApproximately(6 - 5 / 60.0, 1e-3);
        span.EndMills.Should().Be(At(18).AddMinutes(-10).ToMills(), "that reading was not late");
        report.Gaps.Should().BeEmpty();
    }

    [Fact]
    public void Time_with_no_source_and_no_history_is_a_gap()
    {
        var next = new GlucoseConnection("next", At(18).AddMinutes(1));

        var report = Day([.. Series(Phone, Midnight, At(6)), .. Series(next, At(18), NextMidnight)]);

        report.CoverageAtTheTimePercent.Should().BeApproximately(50, 1e-9);
        report.NotKnown.Should().BeEmpty();
        Hours(report.Gaps.Should().ContainSingle().Subject).Should().Be((6 - 5 / 60.0, 18.0, null));
    }

    [Fact]
    public void The_hours_before_a_short_first_sync_are_a_gap_and_only_its_history_is_left_out()
    {
        var next = new GlucoseConnection("next", At(18));

        var report = Day(
        [
            .. Series(Phone, Midnight, At(6)),
            .. Series(next, At(15), NextMidnight, at => at < At(18) ? At(18) : at.AddMinutes(1)),
        ]);

        Hour(report.NotKnown.Should().ContainSingle().Subject.StartMills).Should().Be(15);
        report.CoverageAtTheTimePercent.Should().BeApproximately(100 * (12 + 1 / 6.0) / (21 + 1 / 6.0), 1e-9);
        Hours(report.Gaps.Should().ContainSingle().Subject).Should().Be((6 - 5 / 60.0, 15.0, null));
    }

    [Fact]
    public void Gaps_in_imported_history_are_listed_and_do_not_count_against_the_time()
    {
        var next = new GlucoseConnection("next", At(18));
        DateTime Synced(DateTime at) => at < At(18) ? At(18) : at.AddMinutes(1);

        var report = Day(
        [
            .. Series(Phone, Midnight, At(6)),
            .. Series(next, At(6), At(8), Synced),
            .. Series(next, At(10), At(12), Synced),
            .. Series(next, At(14), NextMidnight, Synced),
        ]);

        report.CoverageAtTheTimePercent.Should().BeApproximately(100, 1e-3);
        report.NotKnown.Should().ContainSingle();
        report.Gaps.Select(Hours).Should().Equal((12 - 5 / 60.0, 14.0, null), (8 - 5 / 60.0, 10.0, null));
    }

    [Fact]
    public void A_late_reading_takes_nothing_from_the_reading_before_it()
    {
        var report = Day(
        [
            .. Series(Phone, Midnight, NextMidnight),
            .. Series(Phone, Midnight.AddMinutes(2.5), NextMidnight, at => at.AddHours(1), cadence: 60),
        ]);

        report.CoverageAtTheTimePercent.Should().BeApproximately(100, 1e-9);
    }

    [Fact]
    public void A_gap_of_a_running_source_is_filled_by_the_first_sync_of_a_new_one()
    {
        var next = new GlucoseConnection("next", At(18));

        var report = Day(
        [
            .. Series(Phone, Midnight, At(6)),
            .. Series(Phone, At(9), NextMidnight),
            .. Series(next, At(6), At(9), _ => At(18)),
        ]);

        report.NotKnown.Should().BeEmpty();
        report.CoverageAtTheTimePercent.Should().BeApproximately(100 * 21 / 24.0, 1e-9);
        Hours(report.Gaps.Should().ContainSingle().Subject).Should().Be((6 - 5 / 60.0, 9.0, 18.0));
    }

    [Fact]
    public void A_gap_at_the_start_of_the_period_counts_when_the_source_was_already_sending()
    {
        var report = Day(Series(Phone, At(6), NextMidnight));

        report.CoverageAtTheTimePercent.Should().BeApproximately(75, 1e-9);
        Hours(report.Gaps.Should().ContainSingle().Subject).Should().Be((0.0, 6.0, null));
    }

    [Fact]
    public void The_time_before_the_first_source_started_is_no_gap()
    {
        var started = new GlucoseConnection("new", At(6).AddMinutes(1));

        var report = Day(Series(started, At(6), NextMidnight));

        report.CoverageNowPercent.Should().BeApproximately(75, 1e-9);
        report.CoverageAtTheTimePercent.Should().BeApproximately(100, 1e-9);
        report.KnownFromMills.Should().Be(At(6).ToMills());
        report.Gaps.Should().BeEmpty();
    }

    [Theory]
    [InlineData(20.1, false)]
    [InlineData(21, true)]
    public void A_gap_that_has_not_ended_runs_up_to_now(double now, bool isGap)
    {
        var report = Day(Series(Phone, Midnight, At(20)), At(now));

        if (!isGap)
        {
            report.Gaps.Should().BeEmpty();
            return;
        }

        var gap = report.Gaps.Should().ContainSingle().Subject;
        Hours(gap).Should().Be((20 - 5 / 60.0, now, null));
        gap.Ongoing.Should().BeTrue();
        report.CoverageNowPercent.Should().BeApproximately(100 * 20 / 21.0, 1e-9, "the hours to come owe no readings");
    }

    [Fact]
    public void A_gap_at_the_end_of_a_past_period_is_not_ongoing()
    {
        var gap = Day(Series(Phone, Midnight, At(20))).Gaps.Should().ContainSingle().Subject;

        Hours(gap).Should().Be((20 - 5 / 60.0, 24.0, null));
        gap.Ongoing.Should().BeFalse();
    }

    [Fact]
    public void Without_readings_there_are_no_figures()
    {
        var report = Day([]);

        report.CoverageNowPercent.Should().BeNull();
        report.CoverageAtTheTimePercent.Should().BeNull();
        report.Gaps.Should().BeEmpty();
    }
}
