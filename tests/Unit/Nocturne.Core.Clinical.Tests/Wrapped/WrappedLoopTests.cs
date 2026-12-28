using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Clinical.Wrapped;
using Nocturne.Core.Models.V4;
using static Nocturne.Core.Clinical.Tests.Wrapped.WrappedTherapyFixtures;

namespace Nocturne.Core.Clinical.Tests.Wrapped;

public class WrappedLoopTests
{
    [Fact]
    public void The_insulin_runs_each_temp_by_its_origin_and_fills_a_short_gap_with_the_rate_the_temp_before_replaced()
    {
        var insulin = WrappedInsulin.Build(
        [
            Temp(At(0, 0), At(0, 1), 2.0),
            Temp(At(0, 2), At(0, 3), 0.5, origin: TempBasalOrigin.Manual),
            Temp(At(0, 3), At(0, 4), 0, origin: TempBasalOrigin.Suspended),
            Temp(At(0, 9), At(0, 10), 1.0),
        ], [], At(1, 0));

        insulin.Over(At(0, 0), At(0, 1)).AlgorithmTemp.Should().BeApproximately(1, 1e-9);
        var gap = insulin.Over(At(0, 1), At(0, 2));
        (gap.Total, gap.CoveredMs).Should().Be((0.0, Hour), "the hour between two temps runs the schedule the first replaced");
        insulin.Over(At(0, 2), At(0, 3)).ManualTemp.Should().BeApproximately(-0.5, 1e-9);
        insulin.Over(At(0, 3), At(0, 4)).Suspend.Should().BeApproximately(-1, 1e-9);
        insulin.Over(At(0, 4), At(0, 9)).CoveredMs.Should().Be(0, "five hours without a record are not taken to run the schedule");
    }

    private static readonly long From = At(0, 0);
    private static readonly long To = At(3, 0);
    private static readonly long RiseAt = At(1, 12);

    /// <summary>Flat at 110, then from <see cref="RiseAt"/> a climb of 3 mg/dL a minute to 200.</summary>
    private static List<GlucoseSample> Rise() =>
    [
        .. Readings(From, To, m => From + m * Minute <= RiseAt ? 110 : Math.Min(200, 110 + 3.0 * (From + m * Minute - RiseAt) / Minute)),
    ];

    /// <summary>An hour-long neutral algorithm temp every hour of the first two days, one stored twice.</summary>
    private static List<TempBasal> LoopTemps() =>
    [
        .. Enumerable.Range(0, 48).Select(h => Temp(From + h * Hour, From + (h + 1) * Hour, 1.0)),
        Temp(From + 5 * Hour, From + 6 * Hour, 1.0),
        Temp(At(2, 6), At(2, 7), 0.5, origin: TempBasalOrigin.Manual),
    ];

    [Fact]
    public void Loop_changes_are_the_algorithms_temps_once_per_start_and_its_boluses_and_a_rise_it_met_is_counted()
    {
        var temps = LoopTemps();
        var boluses = new[] { AutomaticBolus(RiseAt + 10 * Minute, 1.0), ManualBolus(At(0, 8), 4) };

        var result = WrappedLoop.Loop(temps, WrappedInsulin.Build(temps, boluses, To), Rise(), [], From, To);

        result.Should().Be(new WrappedLoopResult(49, 1));
    }

    /// <summary>The loop changes of <paramref name="temps"/> alone.</summary>
    private static int? Changes(params TempBasal[] temps) =>
        WrappedLoop.Loop(temps, WrappedInsulin.Build(temps, [], To), [], [], From, To)?.Changes;

    [Theory]
    [InlineData(0, 2)]
    [InlineData(1, 2)]
    [InlineData(11, 3)]
    public void A_loop_change_that_two_devices_report_counts_once(int copyStartsLater, int expected) =>
        Changes(
            Temp(At(0, 1), At(0, 2), 2.0),
            Temp(At(0, 1, copyStartsLater), At(0, 2, copyStartsLater), 2.0, device: "service"),
            Temp(At(0, 2, 30), At(0, 3), 2.0)).Should().Be(expected);

    [Fact]
    public void Two_changes_of_one_device_a_minute_apart_count_twice() =>
        Changes(Temp(At(0, 1), At(0, 1, 1), 2.0), Temp(At(0, 1, 1), At(0, 2), 1.5)).Should().Be(2);

    [Fact]
    public void A_cancel_that_two_devices_report_counts_once_and_is_no_copy_of_a_temp() =>
        Changes(
            Temp(At(0, 1), At(0, 1), 0),
            Temp(At(0, 1, 1), At(0, 1, 1), 0, device: "service"),
            Temp(At(0, 1, 2), At(0, 2), 0, device: "third")).Should().Be(2);

    [Fact]
    public void A_cancel_and_the_temp_that_starts_with_it_are_one_change() =>
        Changes(Temp(At(0, 1), At(0, 1), 0), Temp(At(0, 1), At(0, 2), 2.0)).Should().Be(1);

    [Theory]
    [InlineData(-1, null)]
    [InlineData(1, null)]
    [InlineData(2, 1)]
    [InlineData(-1, 1)]
    public void A_cancel_and_the_temp_that_starts_with_it_are_one_change_when_a_second_device_reports_them(
        int tempCopyLater, int? cancelCopyLater)
    {
        List<TempBasal> temps =
        [
            Temp(At(0, 1), At(0, 1), 0),
            Temp(At(0, 1), At(0, 2), 2.0),
            Temp(At(0, 1, tempCopyLater), At(0, 2, tempCopyLater), 2.0, device: "service"),
        ];
        if (cancelCopyLater is { } later)
            temps.Add(Temp(At(0, 1, later), At(0, 1, later), 0, device: "service"));

        Changes([.. temps]).Should().Be(1);
        temps.Reverse();
        Changes([.. temps]).Should().Be(1);
    }

    [Fact]
    public void A_copy_that_starts_in_the_window_of_a_temp_before_it_is_no_change_in_the_window() =>
        Changes(
            Temp(From - Minute, From + Hour, 2.0),
            Temp(From, From + Hour, 2.0, device: "service"),
            Temp(At(0, 2), At(0, 3), 2.0)).Should().Be(1);

    [Fact]
    public void A_rise_a_carb_entry_announced_is_not_unannounced()
    {
        var temps = LoopTemps();
        var boluses = new[] { AutomaticBolus(RiseAt + 10 * Minute, 1.0) };

        var result = WrappedLoop.Loop(temps, WrappedInsulin.Build(temps, boluses, To), Rise(), [Carbs(RiseAt, 40)], From, To);

        result!.Unannounced.Should().Be(0);
    }

    [Fact]
    public void Without_an_algorithm_temp_or_an_automatic_bolus_there_is_no_loop()
    {
        var temps = new[] { Temp(At(0, 6), At(0, 7), 0.5, origin: TempBasalOrigin.Manual) };
        var boluses = new[] { ManualBolus(At(0, 8), 4) };

        WrappedLoop.Loop(temps, WrappedInsulin.Build(temps, boluses, To), Rise(), [], From, To).Should().BeNull();
    }

    /// <summary>Each day: the algorithm at 2 U/h from 00:00 to 06:00, the schedule at 1 U/h to 18:00, an automatic 1 U at 09:00 and a manual 5 U at 12:00.</summary>
    private static NetInsulinAboveSchedule SharedDays(int days, int shiftHours = 0)
    {
        var temps = new List<TempBasal>();
        var boluses = new List<Bolus>();
        for (var d = 0; d < days; d++)
        {
            temps.Add(Temp(At(d, 0) + shiftHours * Hour, At(d, 6) + shiftHours * Hour, 2.0));
            temps.Add(Temp(At(d, 6) + shiftHours * Hour, At(d, 18) + shiftHours * Hour, 1.0, origin: TempBasalOrigin.Scheduled));
            boluses.Add(AutomaticBolus(At(d, 9) + shiftHours * Hour, 1));
            boluses.Add(ManualBolus(At(d, 12) + shiftHours * Hour, 5));
        }
        return WrappedInsulin.Build(temps, boluses, At(days, 0) + shiftHours * Hour);
    }

    [Fact]
    public void Shared_work_splits_each_local_hours_insulin_between_the_loop_and_the_person()
    {
        var result = WrappedLoop.SharedWork(SharedDays(2), TimeZoneInfo.Utc, At(0, 0), At(2, 0))!;

        result.NightLoopPercent.Should().Be(100);
        result.DayYouPercent.Should().Be(94, "of 16 U from 08:00 to 21:00 a day, the loop gave the 1 U at 09:00");
        result.HourlyLoopShare.Should().HaveCount(24);
        result.HourlyLoopShare[0].Should().Be(100);
        result.HourlyLoopShare[9].Should().Be(50);
        result.HourlyLoopShare[12].Should().Be(0);
        result.HourlyLoopShare[18].Should().BeNull("nothing was delivered from 18:00");
        result.HourlyLoopShare[23].Should().BeNull();
    }

    [Fact]
    public void Shared_work_reads_hours_on_the_local_clock()
    {
        var zone = TimeZoneInfo.CreateCustomTimeZone("Test+10", TimeSpan.FromHours(10), "Test+10", "Test+10");

        var result = WrappedLoop.SharedWork(SharedDays(2, shiftHours: -10), zone, At(0, 0) - 10 * Hour, At(2, 0) - 10 * Hour)!;

        result.HourlyLoopShare[0].Should().Be(100, "local midnight is 14:00 UTC");
        result.HourlyLoopShare[14].Should().Be(0);
        result.HourlyLoopShare[18].Should().BeNull();
        result.DayYouPercent.Should().Be(94);
    }

    [Fact]
    public void Shared_work_needs_insulin_from_the_loop()
    {
        var insulin = WrappedInsulin.Build(
            [Temp(At(0, 0), At(1, 0), 1.0, origin: TempBasalOrigin.Scheduled)], [ManualBolus(At(0, 12), 5)], At(1, 0));

        WrappedLoop.SharedWork(insulin, TimeZoneInfo.Utc, At(0, 0), At(1, 0)).Should().BeNull();
    }

    [Fact]
    public void Shared_work_counts_an_extended_bolus_in_the_hours_it_was_given_in()
    {
        var insulin = WrappedInsulin.Build(
            [Temp(At(0, 0), At(2, 0), 1.0)], [SquareBolus(At(0, 23), 6, hours: 4), ManualBolus(At(1, 12), 1)], At(2, 0));

        var result = WrappedLoop.SharedWork(insulin, TimeZoneInfo.Utc, At(0, 0), At(2, 0))!;

        result.HourlyLoopShare[22].Should().Be(100);
        result.HourlyLoopShare.Take(4).Should().Equal([57, 57, 57, 100], "1.5 U of the bolus came each hour, beside 2 U of the loop's");
        result.HourlyLoopShare[23].Should().Be(57);
        result.NightLoopPercent.Should().Be(73, "4.5 U of the 16.5 U from 00:00 to 06:00 is the bolus's");
        result.DayYouPercent.Should().Be(4, "only the bolus at 12:00 is the person's by day");
    }

    [Fact]
    public void Shared_work_counts_only_what_an_extended_bolus_gave_in_the_window()
    {
        var insulin = WrappedInsulin.Build(
            [Temp(At(0, 0), At(1, 0), 1.0)],
            [SquareBolus(At(-1, 22), 4, hours: 4), SquareBolus(At(0, 23), 2, hours: 2)], At(1, 0));

        var result = WrappedLoop.SharedWork(insulin, TimeZoneInfo.Utc, At(0, 0), At(1, 0))!;

        result.HourlyLoopShare.Take(3).Should().Equal(50, 50, 100);
        result.HourlyLoopShare.TakeLast(2).Should().Equal(100, 50);
    }

    [Fact]
    public void The_insulin_over_a_stretch_holds_the_part_of_an_extended_bolus_given_in_it()
    {
        var insulin = WrappedInsulin.Build([], [SquareBolus(At(0, 23), 6, hours: 4)], At(2, 0));

        insulin.Over(At(0, 0), At(1, 0)).ManualBolus.Should().BeApproximately(1.5, 1e-9);
        insulin.Over(At(1, 0), At(1, 6)).ManualBolus.Should().BeApproximately(4.5, 1e-9);
        insulin.Doses.Should().Equal(Manual(At(0, 23), 6));
    }

    private static readonly long NightsFrom = At(0, 0);
    private static readonly long NightsTo = At(4, 0);

    /// <summary>One change on the night of day 0, three on the night of day 1.</summary>
    private static (List<TempBasal> Temps, List<InsulinDose> Doses) NightChanges() =>
    (
        [
            Temp(At(0, 23, 30), At(1, 0), 2.0),
            Temp(At(1, 23), At(2, 0), 2.0),
            Temp(At(2, 2), At(2, 3), 0),
        ],
        [Automatic(At(2, 3), 0.3), Manual(At(2, 4), 2)]
    );

    [Fact]
    public void The_busy_night_is_the_one_with_the_most_loop_changes()
    {
        var (temps, doses) = NightChanges();

        var result = WrappedLoop.BusyNight(temps, doses, Flat(NightsFrom, NightsTo, 120), TimeZoneInfo.Utc, NightsFrom, NightsTo)!;

        result.Date.Should().Be(new DateOnly(2026, 3, 3));
        result.Changes.Should().Equal(new WrappedLoopChange(60, true), new WrappedLoopChange(240, false), new WrappedLoopChange(300, true));
        result.Trace.Should().HaveCount(WrappedLoop.NightTracePoints).And.OnlyContain(v => v == 120);
        result.WakeMgdl.Should().Be(120);
    }

    [Fact]
    public void Copies_from_a_second_device_do_not_make_a_night_the_busiest()
    {
        var (temps, doses) = NightChanges();
        foreach (var minute in new[] { 0, 40 })
        {
            temps.Add(Temp(At(0, 22, minute), At(0, 22, minute + 15), 2.0, scheduled: null));
            temps.Add(Temp(At(0, 22, minute + 1), At(0, 22, minute + 16), 2.0, device: "service"));
        }
        doses.Add(Automatic(At(2, 4), 0.3));

        WrappedLoop.BusyNight(temps, doses, Flat(NightsFrom, NightsTo, 120), TimeZoneInfo.Utc, NightsFrom, NightsTo)!
            .Date.Should().Be(new DateOnly(2026, 3, 3), "five records of the night before are three changes");

        var night = WrappedLoop.BusyNight(temps, [], Flat(NightsFrom, NightsTo, 120), TimeZoneInfo.Utc, NightsFrom, NightsTo)!;
        night.Changes.Should().Equal(
            [new WrappedLoopChange(0, true), new WrappedLoopChange(40, true), new WrappedLoopChange(90, true)],
            "the copy that knows the rate it replaced says that it gave more");
    }

    [Fact]
    public void A_night_that_wakes_out_of_range_gives_way_to_the_next_busiest()
    {
        var (temps, doses) = NightChanges();
        var glucose = Flat(NightsFrom, NightsTo, 120).Select(g => g.Mills >= At(2, 6, 30) && g.Mills < At(2, 7, 30) ? g with { Mgdl = 200 } : g);

        var result = WrappedLoop.BusyNight(temps, doses, glucose, TimeZoneInfo.Utc, NightsFrom, NightsTo)!;

        result.Date.Should().Be(new DateOnly(2026, 3, 2));
        result.Changes.Should().Equal(new WrappedLoopChange(90, true));
    }

    [Fact]
    public void A_night_with_too_few_readings_does_not_count()
    {
        var (temps, doses) = NightChanges();
        var glucose = Flat(NightsFrom, NightsTo, 120).Where(g => g.Mills < At(0, 22) || g.Mills >= At(1, 7));

        WrappedLoop.BusyNight(temps, doses, glucose, TimeZoneInfo.Utc, NightsFrom, NightsTo)!.Date.Should().Be(new DateOnly(2026, 3, 3));
        WrappedLoop.BusyNight(temps, doses, glucose.Where(g => g.Mills < At(1, 22) || g.Mills >= At(2, 1)), TimeZoneInfo.Utc, NightsFrom, NightsTo)
            .Should().BeNull("the night of day 1 has three hours without readings and the night of day 0 none");
    }

    [Fact]
    public void Without_a_loop_change_there_is_no_busy_night() =>
        WrappedLoop.BusyNight([], [Manual(At(1, 23), 2)], Flat(NightsFrom, NightsTo, 120), TimeZoneInfo.Utc, NightsFrom, NightsTo)
            .Should().BeNull();
}
