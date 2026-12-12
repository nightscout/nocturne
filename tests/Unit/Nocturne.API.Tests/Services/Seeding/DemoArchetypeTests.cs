using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Time.Testing;
using Nocturne.API.Reports;
using Nocturne.API.Reports.Datasets;
using Nocturne.API.Reports.Goals;
using Nocturne.API.Services.Analytics;
using Nocturne.API.Services.Demo;
using Nocturne.API.Tests.Reports;
using Nocturne.API.Tests.TestDoubles;
using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Constants;
using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Contracts.Profiles.Resolvers;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.Demo;
using Nocturne.Core.Models.Goals;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Services.Demo.Services;
using Xunit;

namespace Nocturne.API.Tests.Services.Seeding;

/// <summary>
/// What each person of the demo clinic must show whenever someone looks: the seeded history up to the
/// instant of the seed, then the timeline the live feed carries on from it, read at every five minutes
/// of a run that crosses a local midnight.
/// </summary>
public class DemoArchetypeTests
{
    private const int Days = DemoClinic.PersonBackfillDays;

    private static readonly DemoClock Sydney = new(
        new FakeTimeProvider(new DateTimeOffset(2026, 11, 30, 0, 0, 0, TimeSpan.Zero)),
        TimeZoneInfo.FindSystemTimeZoneById("Australia/Sydney"));

    /// <summary>
    /// Seed ends a few weeks apart, each 19:00 or 18:00 in Sydney, so the 36 hours after each cross a local midnight
    /// and the 14-day windows hold different days.
    /// </summary>
    private static readonly DateTime[] SeedEnds =
    [
        new(2026, 9, 8, 8, 0, 0, DateTimeKind.Utc),
        new(2026, 9, 29, 8, 0, 0, DateTimeKind.Utc),
        new(2026, 10, 20, 8, 0, 0, DateTimeKind.Utc),
        new(2026, 11, 10, 8, 0, 0, DateTimeKind.Utc),
    ];

    private static readonly TimeSpan RunLength = TimeSpan.FromHours(36);

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<(string, DateTime), Lazy<Run>> Runs = new();

    private sealed record Look(DateTime Now, Entry? Latest, IReadOnlyList<Entry> Readings);

    private sealed record Run(DateTime SeedEnd, IReadOnlyList<DemoTimeStep> Steps, IReadOnlyList<Entry> Readings)
    {
        /// <summary>The readings as the store holds them, in the order it reads them.</summary>
        public IReadOnlyList<SensorGlucose> Glucose { get; } =
        [
            .. Readings
                .Select(r => new SensorGlucose
                {
                    Id = Guid.CreateVersion7(),
                    Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(r.Mills).UtcDateTime,
                    Mgdl = r.Sgv!.Value,
                })
                .OrderBy(r => r.Timestamp).ThenBy(r => r.Id),
        ];

        public IEnumerable<Look> Looks()
        {
            for (var now = SeedEnd; now <= SeedEnd + RunLength; now = now.AddMinutes(5))
            {
                var mills = new DateTimeOffset(now).ToUnixTimeMilliseconds();
                var visible = Readings.Where(r => r.Mills <= mills).ToList();
                yield return new Look(now, visible.MaxBy(r => r.Mills), visible);
            }
        }
    }

    private static Run Simulate(DemoArchetype archetype, DateTime seedEnd)
    {
        var config = archetype.ConfigurationFor(Days);
        DemoDataGenerator Generator() => new(
            Options.Create(config), Sydney, NullLogger<DemoDataGenerator>.Instance, NullLoggerFactory.Instance);

        var seeded = Generator().GenerateHistoricalTimeline(seedEnd).ToList();
        var firstDay = Sydney.ToLocal(seedEnd).AddDays(-Days).Date;
        var live = Generator().ContinueTimeline(firstDay, seedEnd)
            .SkipWhile(step => step.Utc < seedEnd)
            .TakeWhile(step => step.Utc <= seedEnd + RunLength)
            .ToList();

        IReadOnlyList<DemoTimeStep> steps = [.. seeded, .. live];
        return new Run(seedEnd, steps, [.. steps.SelectMany(step => DemoCoverageSeeds.PrimaryReadings(step))]);
    }

    private static IEnumerable<Run> RunsOf(string key) => RunsOf(key, SeedEnds);

    private static IEnumerable<Run> RunsOf(string key, IEnumerable<DateTime> seedEnds) => seedEnds.Select(end =>
        Runs.GetOrAdd((key, end), _ => new Lazy<Run>(() => Simulate(DemoArchetypes.Find(key)!, end))).Value);

    private static double TimeInRange(Look look, TimeSpan window) => Share(look, window, sgv => sgv is >= 70 and <= 180);

    /// <summary>The percentage of the readings of the <paramref name="window"/> before the look that <paramref name="counted"/> holds for.</summary>
    private static double Share(Look look, TimeSpan window, Func<double, bool> counted)
    {
        var from = new DateTimeOffset(look.Now - window).ToUnixTimeMilliseconds();
        var readings = look.Readings.Where(r => r.Mills > from).ToList();
        return 100.0 * readings.Count(r => counted(r.Sgv!.Value)) / readings.Count;
    }

    private static readonly TimeSpan TwoWeeks = TimeSpan.FromDays(14);

    /// <summary>Each pair of readings five minutes apart, in order.</summary>
    private static IEnumerable<(Entry Earlier, Entry Later)> Neighbours(Run run) =>
        run.Readings.Zip(run.Readings.Skip(1)).Where(pair => pair.Second.Mills - pair.First.Mills == 300_000);

    private static DateTime Local(Entry reading) => Sydney.ToLocal(reading.Mills.ToUtcDateTime());

    /// <summary>The longest run of <paramref name="values"/> in which <paramref name="joins"/> holds for each index after the first.</summary>
    private static int LongestRun(IReadOnlyList<double> values, Func<int, bool> joins)
    {
        var longest = 1;
        var current = 1;
        for (var i = 1; i < values.Count; i++)
        {
            current = joins(i) ? current + 1 : 1;
            longest = Math.Max(longest, current);
        }

        return longest;
    }

    private static readonly string[] SteadyKeys = ["john", "paula", "liam", "maddie", "sam", "gus"];

    private static readonly string[] InRangeKeys = [.. SteadyKeys, "katie", "lena"];

    [Fact]
    public void Every_person_of_the_clinic_has_one_row_and_no_row_is_for_anyone_else()
    {
        DemoArchetypes.All.Select(a => a.Key).Should().BeEquivalentTo(DemoClinic.People.Select(p => p.Key));
        DemoArchetypes.All.Select(a => a.Seed).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public void Each_run_crosses_a_local_midnight()
    {
        foreach (var seedEnd in SeedEnds)
            Sydney.ToLocal(seedEnd + RunLength).Date.Should().Be(Sydney.ToLocal(seedEnd).Date.AddDays(2));
    }

    [Fact]
    public void Katie_Staledata_has_no_reading_from_the_last_two_hours_and_no_fingerstick_or_calibration_while_quiet()
    {
        foreach (var run in RunsOf("katie"))
        {
            var looks = run.Looks().ToList();

            looks.Should().OnlyContain(look => look.Latest != null);
            looks.Should().OnlyContain(look => look.Now - look.Latest!.Mills.ToUtcDateTime() > TimeSpan.FromHours(2));
            run.Steps.Where(step => step.Loop == DemoLoopState.SignalLost).Should().NotBeEmpty()
                .And.OnlyContain(step => step.ExtraEntries.Count == 0);
        }
    }

    [Fact]
    public void Lena_Lowlastnight_has_a_low_in_the_last_24_hours_at_any_look_and_it_is_in_the_night()
    {
        foreach (var run in RunsOf("lena"))
        {
            foreach (var look in run.Looks())
            {
                var from = new DateTimeOffset(look.Now.AddHours(-24)).ToUnixTimeMilliseconds();
                look.Readings.Where(r => r.Mills > from).Should()
                    .Contain(r => r.Sgv < 70, $"a visitor at {look.Now:u} looks at the last 24 hours");
            }

            run.Readings.Where(r => r.Sgv < 70).Select(r => Local(r).TimeOfDay)
                .Should().OnlyContain(
                    time => time >= new TimeSpan(1, 30, 0) && time < new TimeSpan(4, 0, 0),
                    "her low is around 03:00 local, which follows 01:55 on the night the clocks go forward");
        }
    }

    [Fact]
    public void Lena_Lowlastnight_meets_the_low_in_the_last_day_view_and_none_of_the_two_week_low_rules()
    {
        foreach (var run in RunsOf("lena"))
        {
            foreach (var look in run.Looks().Where(l => l.Now.Minute == 0))
            {
                Share(look, TimeSpan.FromDays(1), sgv => sgv < 70).Should().BeGreaterThan(1, $"at {look.Now:u}");
                Share(look, TwoWeeks, sgv => sgv < 70).Should().BeLessThan(3.5, $"the rule flags over 4, at {look.Now:u}");
                Share(look, TwoWeeks, sgv => sgv < 54).Should().BeLessThan(0.5, $"the rule flags over 1, at {look.Now:u}");
            }
        }
    }

    /// <summary>Seed ends 11 days and 5 hours 7 minutes apart, so they fall at every time of day, on and off the five-minute grid.</summary>
    private static readonly DateTime[] ManySeedEnds =
        [.. Enumerable.Range(0, 20).Select(i => new DateTime(2026, 5, 3, 16, 58, 0, DateTimeKind.Utc).AddDays(11 * i).AddMinutes(307 * i))];

    [Fact]
    public void Lena_Lowlastnight_is_over_one_percent_low_in_the_last_day_at_every_reading_as_the_view_rounds_it()
    {
        var lena = DemoArchetypes.Find("lena")!;
        foreach (var seedEnd in ManySeedEnds)
        {
            var readings = new DemoDataGenerator(
                    Options.Create(lena.ConfigurationFor(3)), Sydney, NullLogger<DemoDataGenerator>.Instance, NullLoggerFactory.Instance)
                .ContinueTimeline(Sydney.ToLocal(seedEnd).AddDays(-3).Date, seedEnd)
                .TakeWhile(step => step.Utc <= seedEnd.AddHours(30))
                .SelectMany(DemoCoverageSeeds.PrimaryReadings)
                .ToList();

            for (var now = seedEnd; now <= seedEnd.AddHours(30); now = now.AddMinutes(5))
            {
                var to = new DateTimeOffset(now).ToUnixTimeMilliseconds();
                var day = readings.Where(r => r.Mills > to - 86_400_000 && r.Mills <= to).ToList();
                ScaledRounding.Round(100.0 * day.Count(r => r.Sgv < 70) / day.Count, 1)
                    .Should().BeGreaterThan(1, $"the view shows a figure over 1, at {now:u}");
            }
        }
    }

    [Fact]
    public void Every_night_low_holds_the_same_four_readings_at_its_nadir()
    {
        var lena = DemoArchetypes.Find("lena")!;
        var nights = Enumerable.Range(0, 120).Select(d => lena.NightLowOn(new DateTime(2026, 6, 1).AddDays(d))!).ToList();

        nights.Should().OnlyContain(night => night.NadirAt.TimeOfDay == DemoArchetype.NightLowNadirAt && night.HoldSteps >= 3);
        nights.Should().OnlyContain(
            night => night.NadirMgdl + 1.5 + DemoDataGenerator.SensorNoiseLimitMgdl < 69.5,
            "the nadir reads under 70 with the step's jitter and the sensor's noise on it");
        nights.Select(night => night.NadirMgdl).Distinct().Should().HaveCountGreaterThan(4);
        nights.Select(night => night.HoldSteps).Distinct().Should().HaveCountGreaterThan(1);
    }

    [Fact]
    public void Lena_Lowlastnight_falls_into_each_low_and_comes_out_of_it_and_no_two_nights_are_the_same()
    {
        foreach (var run in RunsOf("lena"))
        {
            var nights = run.Readings
                .Where(r => Local(r).TimeOfDay >= new TimeSpan(1, 0, 0) && Local(r).TimeOfDay < new TimeSpan(4, 30, 0))
                .GroupBy(r => Local(r).Date)
                .Where(night => night.Count() == 42)
                .Select(night => night.Select(r => r.Sgv!.Value).ToList())
                .ToList();

            nights.Should().HaveCountGreaterThan(25);
            nights.Select(night => string.Join(',', night)).Should().OnlyHaveUniqueItems();
            nights.Select(night => night.Min()).Distinct().Should().HaveCountGreaterThan(3, "the depth of the low changes");
            foreach (var night in nights)
            {
                night.Count(sgv => sgv < 70).Should().BeInRange(3, 11);
                night[0].Should().BeGreaterThan(night.Min() + 10, "she falls into the low");
                night[^1].Should().BeGreaterThan(night.Min() + 10, "and comes out of it");
            }
        }
    }

    [Fact]
    public void Tom_Belowtarget_meets_the_time_in_range_rule_over_14_days_at_every_look()
    {
        foreach (var run in RunsOf("tom"))
        {
            foreach (var look in run.Looks().Where(l => l.Now.Minute == 0))
            {
                TimeInRange(look, TwoWeeks).Should().BeLessThan(45, $"the rule flags under 50, at {look.Now:u}");
                Share(look, TwoWeeks, sgv => sgv < 70).Should().BeLessThan(3, $"the rule flags over 4, at {look.Now:u}");
            }
        }
    }

    [Fact]
    public void Rory_Risingfast_runs_high_over_14_days_at_every_look_and_meets_the_range_and_very_high_rules()
    {
        foreach (var run in RunsOf("rory"))
        {
            foreach (var look in run.Looks().Where(l => l.Now.Minute == 0))
            {
                TimeInRange(look, TwoWeeks).Should().BeInRange(24, 45, $"the rule flags under 50, at {look.Now:u}");
                Share(look, TwoWeeks, sgv => sgv > 250).Should().BeInRange(26, 40, $"the rule flags over 10, at {look.Now:u}");
                Share(look, TwoWeeks, sgv => sgv < 70).Should().BeLessThan(1, $"at {look.Now:u}");
            }
        }
    }

    [Fact]
    public void Rory_Risingfast_reads_rising_fast_far_more_often_than_a_steady_person()
    {
        static double Rising(Run run) =>
            (double)run.Readings.Count(r => r.Direction is "DoubleUp") / run.Readings.Count;

        foreach (var (rory, sam) in RunsOf("rory").Zip(RunsOf("sam")))
        {
            Rising(rory).Should().BeGreaterThan(0.005);
            Rising(rory).Should().BeGreaterThan(1.5 * Rising(sam));
        }
    }

    /// <summary>How much a reading rose in the five minutes since the reading before it, in mg/dL per minute, for each pair of neighbours.</summary>
    private static IEnumerable<double> Rates(IEnumerable<Run> runs) =>
        runs.SelectMany(Neighbours).Select(pair => (pair.Later.Sgv!.Value - pair.Earlier.Sgv!.Value) / 5.0);

    [Fact]
    public void Nobody_but_Rory_Risingfast_ever_rises_faster_than_the_seeded_rule_flags()
    {
        foreach (var person in DemoArchetypes.All.Where(a => a.Key != "rory"))
            Rates(RunsOf(person.Key)).Max().Should().BeLessThanOrEqualTo((double)GlucoseConstants.DoubleArrowMgdlPerMinute, person.Key);
    }

    [Fact]
    public void A_steady_person_can_still_fall_faster_than_the_steady_rise_cap_allows_a_rise()
    {
        // The noise carries over between readings, so two differ in it by under its limit.
        var steadyRiseCapPerMinute = (DemoArchetype.SteadyMaxRiseMgdl + DemoDataGenerator.SensorNoiseLimitMgdl) / 5.0;

        SteadyKeys.SelectMany(key => Rates(RunsOf(key))).Min()
            .Should().BeLessThan(-steadyRiseCapPerMinute, "falls keep the generator's step cap");
    }

    [Fact]
    public void Lena_Lowlastnight_falls_into_her_low_as_fast_as_the_night_low_allows()
    {
        var fastestFallPerStep = RunsOf("lena").SelectMany(Neighbours)
            .Min(pair => (pair.Later.Sgv!.Value - pair.Earlier.Sgv!.Value) * 1.0);

        fastestFallPerStep.Should().BeLessThan(-DemoArchetype.SteadyMaxRiseMgdl - 1, "the 12 mg/dL a step of the night low is not cut to the steady cap");
    }

    [Fact]
    public void Rory_Risingfast_rises_faster_than_the_seeded_rule_flags_in_each_run_of_14_days_or_more()
    {
        foreach (var run in RunsOf("rory"))
        {
            var rises = Rates([run]).Count(rate => rate > (double)GlucoseConstants.DoubleArrowMgdlPerMinute);

            rises.Should().BeGreaterThan(30, "his meals climb past the rule's rate on most days");
        }
    }

    /// <summary>
    /// A meal of 40 g or more with no other carbs from an hour before it to four hours after: the glucose before
    /// it, the peak in those four hours, and the minutes to the peak and from it to half way back down.
    /// </summary>
    private sealed record MealResponse(double Before, double Peak, double MinutesToPeak, double? MinutesToHalfWayDown);

    private static List<MealResponse> MealResponses(Run run)
    {
        var carbs = run.Steps.Where(step => step.Treatments.Any(t => t.Carbs > 0)).Select(step => step.Utc).ToList();
        var responses = new List<MealResponse>();
        for (var i = 0; i < run.Steps.Count; i++)
        {
            var at = run.Steps[i].Utc;
            if (!run.Steps[i].Treatments.Any(t => t.Carbs >= 40)
                || carbs.Any(other => other != at && other > at.AddHours(-1) && other < at.AddHours(4)))
                continue;

            var after = run.Steps.Skip(i).TakeWhile(step => step.Utc <= at.AddHours(4)).Select(step => step.Entry.Sgv!.Value).ToList();
            if (after.Count < 49)
                continue;

            var peakAt = after.IndexOf(after.Max());
            var halfWay = after[0] + (after[peakAt] - after[0]) / 2;
            var downAt = after.FindIndex(peakAt, sgv => sgv <= halfWay);
            responses.Add(new MealResponse(after[0], after[peakAt], peakAt * 5, downAt < 0 ? null : (downAt - peakAt) * 5));
        }

        return responses;
    }

    private static double Median(IEnumerable<double> values)
    {
        var sorted = values.Order().ToList();
        return sorted[sorted.Count / 2];
    }

    [Fact]
    public void Rory_Risingfast_climbs_steeply_after_a_meal_and_comes_down_slowly_as_the_insulin_acts()
    {
        var meals = RunsOf("rory").SelectMany(MealResponses).ToList();
        var risen = meals.Where(m => m.Peak - m.Before >= 40).ToList();

        meals.Should().HaveCountGreaterThan(40);
        risen.Count.Should().BeGreaterThan(meals.Count * 3 / 4, "most meals raise him by 40 mg/dL or more");
        Median(risen.Select(m => m.Peak - m.Before)).Should().BeInRange(60, 200);
        Median(risen.Select(m => m.MinutesToPeak)).Should().BeInRange(30, 120);
        risen.Count(m => m.MinutesToPeak is >= 20 and <= 180).Should().BeGreaterThan(risen.Count * 8 / 10);

        var down = risen.Where(m => m.MinutesToHalfWayDown is not null).Select(m => m.MinutesToHalfWayDown!.Value).ToList();
        down.Should().HaveCountGreaterThan(risen.Count / 3);
        down.Should().OnlyContain(minutes => minutes >= 20, "he never drops back at once");
        Median(down).Should().BeInRange(45, 240);
    }

    [Fact]
    public void Rory_Risingfast_rises_at_dawn_after_a_flatter_night()
    {
        foreach (var run in RunsOf("rory"))
        {
            var dawnFrom = new TimeSpan(3, 30, 0);
            var dawnTo = new TimeSpan(6, 30, 0);
            var ateBeforeDawnEnded = run.Steps
                .Where(step => step.Time.TimeOfDay < dawnTo && step.Treatments.Any(t => t.Carbs > 0))
                .Select(step => step.Time.Date)
                .ToHashSet();
            var byDay = run.Readings.GroupBy(r => Local(r).Date)
                .Where(day => !ateBeforeDawnEnded.Contains(day.Key))
                .Select(day => day.ToDictionary(r => Local(r).TimeOfDay, r => r.Sgv!.Value))
                .Where(day => day.ContainsKey(dawnFrom) && day.ContainsKey(dawnTo))
                .ToList();
            double MeanStep(TimeSpan from, TimeSpan to) => Neighbours(run)
                .Where(pair => Local(pair.Later).TimeOfDay >= from && Local(pair.Later).TimeOfDay < to)
                .Average(pair => Math.Abs(pair.Later.Sgv!.Value - pair.Earlier.Sgv!.Value));

            byDay.Should().HaveCountGreaterThan(20);
            byDay.Average(day => day[dawnTo] - day[dawnFrom]).Should().BeGreaterThan(15, "no food is eaten before 06:30 on the days counted");
            MeanStep(TimeSpan.FromHours(1), TimeSpan.FromHours(4))
                .Should().BeLessThan(0.6 * MeanStep(TimeSpan.FromHours(8), TimeSpan.FromHours(22)));
        }
    }

    [Fact]
    public void Rory_Risingfast_eats_at_different_times_and_sizes_and_sometimes_corrects()
    {
        var mealsPerDay = new HashSet<int>();
        foreach (var run in RunsOf("rory"))
        {
            var meals = run.Steps
                .SelectMany(step => step.Treatments.Where(t => t.Carbs >= 30).Select(t => (step.Time, Carbs: t.Carbs!.Value)))
                .ToList();
            var firstMeals = meals.GroupBy(m => m.Time.Date).Select(day => day.Min(m => m.Time).TimeOfDay.TotalMinutes).ToList();
            var corrections = run.Steps.SelectMany(step => step.Treatments).Count(t => t.EventType == TreatmentTypes.CorrectionBolus);
            var days = run.Steps.Select(step => step.Time.Date).Distinct().Count();

            (firstMeals.Max() - firstMeals.Min()).Should().BeGreaterThan(90, "the first meal of the day moves");
            firstMeals.Distinct().Should().HaveCountGreaterThan(10);
            meals.Select(m => m.Carbs).Distinct().Should().HaveCountGreaterThan(15);
            mealsPerDay.UnionWith(meals.GroupBy(m => m.Time.Date).Select(day => day.Count()));
            corrections.Should().BeInRange(days / 2, days * 3);
        }

        mealsPerDay.Should().HaveCountGreaterThan(1, "a meal is skipped some days, though a run of a month may skip none");
    }

    [Fact]
    public void No_person_moves_faster_than_a_sensor_reports_holds_a_flat_line_or_follows_a_straight_one()
    {
        foreach (var archetype in DemoArchetypes.All)
        {
            foreach (var run in RunsOf(archetype.Key))
            {
                Neighbours(run).Max(pair => Math.Abs(pair.Later.Sgv!.Value - pair.Earlier.Sgv!.Value))
                    .Should().BeLessThanOrEqualTo(20, $"{archetype.Key} moves no faster than 4 mg/dL a minute");

                var values = run.Readings.Select(r => r.Sgv!.Value).ToList();
                values.Should().OnlyContain(sgv => sgv >= 40 && sgv <= 400);
                (100.0 * values.Count(sgv => sgv == 400) / values.Count)
                    .Should().BeLessThan(1.5, $"{archetype.Key} is seldom at the top of the sensor's range");
                (100.0 * values.Count(sgv => sgv == 40) / values.Count)
                    .Should().BeLessThan(0.2, $"{archetype.Key} is seldom at the bottom of the sensor's range");
                LongestRun(values, i => values[i] == values[i - 1] && values[i] is > 40 and < 400)
                    .Should().BeLessThan(12, $"{archetype.Key} holds no value for an hour inside the sensor's range");
                LongestRun(values, i => i >= 2 && Math.Abs(values[i] - values[i - 1]) >= 3 && values[i] - values[i - 1] == values[i - 1] - values[i - 2])
                    .Should().BeLessThan(12, $"{archetype.Key} climbs or falls along no straight line for an hour");
            }
        }
    }

    [Fact]
    public void Each_reading_carries_the_change_from_the_reading_before_it_and_the_arrow_of_that_change()
    {
        foreach (var archetype in DemoArchetypes.All)
        {
            var steps = RunsOf(archetype.Key).First().Steps;
            foreach (var (earlier, later) in steps.Zip(steps.Skip(1)).Where(pair => pair.Second.Utc - pair.First.Utc == TimeSpan.FromMinutes(5)))
            {
                var change = later.Entry.Sgv!.Value - earlier.Entry.Sgv!.Value;
                Math.Abs(later.Entry.Delta!.Value - change).Should().BeLessThanOrEqualTo(1.1, $"{archetype.Key}'s readings are rounded");
                if (change >= 11)
                    later.Entry.Direction.Should().BeOneOf("SingleUp", "DoubleUp");
                if (change >= 16)
                    later.Entry.Direction.Should().Be("DoubleUp");
                if (change <= -11)
                    later.Entry.Direction.Should().BeOneOf("SingleDown", "DoubleDown");
                if (change <= -16)
                    later.Entry.Direction.Should().Be("DoubleDown");
                if (Math.Abs(change) <= 4)
                    later.Entry.Direction.Should().Be("Flat");
            }
        }
    }

    [Fact]
    public void No_person_has_two_days_alike()
    {
        foreach (var archetype in DemoArchetypes.All)
        {
            foreach (var run in RunsOf(archetype.Key))
            {
                var days = run.Readings.GroupBy(r => Local(r).Date)
                    .Where(day => day.Count() == 288)
                    .OrderBy(day => day.Key)
                    .Select(day => day.Select(r => r.Sgv!.Value).ToList())
                    .ToList();

                days.Should().HaveCountGreaterThan(20);
                days.Select(day => string.Join(',', day)).Should().OnlyHaveUniqueItems();
                foreach (var (day, next) in days.Zip(days.Skip(1)))
                {
                    day.Zip(next, (a, b) => Math.Abs(a - b)).Average()
                        .Should().BeGreaterThan(5, $"{archetype.Key}'s next day differs at the same time of day");
                }
            }
        }
    }

    /// <summary>
    /// Seed ends in Sydney at 18:00, at 03:02 inside a night low and with the evening's insulin on board, and at
    /// 22:07 around the bedtime check, the last two off the five-minute grid.
    /// </summary>
    [Theory]
    [InlineData(8, 8, 0)]
    [InlineData(7, 17, 2)]
    [InlineData(8, 12, 7)]
    public void The_live_feed_carries_each_person_on_from_the_seed_without_a_jump(int day, int hour, int minute)
    {
        var seedEnd = new DateTime(2026, 9, day, hour, minute, 0, DateTimeKind.Utc);
        foreach (var archetype in DemoArchetypes.All)
        {
            DemoDataGenerator Generator() => new(
                Options.Create(archetype.ConfigurationFor(3)), Sydney, NullLogger<DemoDataGenerator>.Instance, NullLoggerFactory.Instance);
            var seeded = Generator().GenerateHistoricalTimeline(seedEnd)
                .Select(step => (step.Utc, step.Entry.Sgv, step.Entry.Direction, step.Iob)).ToList();
            var carriedOn = Generator().ContinueTimeline(Sydney.ToLocal(seedEnd).AddDays(-3).Date, seedEnd)
                .Take(seeded.Count + 36)
                .Select(step => (step.Utc, step.Entry.Sgv, step.Entry.Direction, step.Iob))
                .ToList();

            carriedOn.Take(seeded.Count).Should().Equal(seeded, $"{archetype.Key}'s feed repeats the seed");
            carriedOn.Skip(seeded.Count - 1).Zip(carriedOn.Skip(seeded.Count), (a, b) => Math.Abs(b.Sgv!.Value - a.Sgv!.Value))
                .Should().OnlyContain(step => step <= 20, $"{archetype.Key}'s feed joins the seed and goes on as smoothly");
        }
    }

    [Theory]
    [InlineData(DemoBehaviour.InRange, 30, 85)]
    [InlineData(DemoBehaviour.InRange, 300, 160)]
    [InlineData(DemoBehaviour.None, 30, 58)]
    [InlineData(DemoBehaviour.None, 400, 260)]
    public void A_person_is_pulled_back_toward_their_bound_and_never_past_it_and_left_alone_inside(
        DemoBehaviour behaviour, double glucose, double bound)
    {
        var person = DemoArchetypes.All[0] with { Behaviour = behaviour };

        var settled = person.Settle(glucose);

        Math.Abs(settled - bound).Should().BeLessThan(Math.Abs(glucose - bound));
        Math.Sign(settled - bound).Should().Be(Math.Sign(glucose - bound));
        person.Settle(bound).Should().Be(bound);
        person.Settle(120).Should().Be(120);
    }

    [Fact]
    public void Only_a_person_with_a_daily_low_has_a_night_low_and_it_is_the_same_each_time_it_is_planned()
    {
        var night = new DateTime(2026, 10, 12);
        var lena = DemoArchetypes.Find("lena")!;

        DemoArchetypes.All.Where(a => a.NightLowOn(night) is not null).Should().Equal(lena);
        lena.NightLowOn(night).Should().Be(lena.NightLowOn(night.AddHours(9)));
        Enumerable.Range(0, 14).Select(d => lena.NightLowOn(night.AddDays(d))! with { NadirAt = default })
            .Distinct().Should().HaveCountGreaterThan(7);
    }

    [Fact]
    public void A_night_low_falls_along_a_curve_to_its_nadir_holds_there_and_lets_glucose_back_up()
    {
        var low = new DemoNightLow(new DateTime(2026, 10, 12, 3, 0, 0), NadirMgdl: 60, HoldSteps: 2, Curve: 1.3);
        var fall = Enumerable.Range(-DemoNightLow.FallSteps, DemoNightLow.FallSteps).Select(s => low.CeilingAt(s)!.Value).ToList();
        var drops = fall.Zip(fall.Skip(1), (a, b) => a - b).ToList();

        low.CeilingAt(-DemoNightLow.FallSteps - 1).Should().BeNull();
        fall.Should().BeInDescendingOrder().And.OnlyContain(ceiling => ceiling > 60);
        drops.Should().OnlyContain(drop => drop <= DemoNightLow.MaxFallMgdlPerStep);
        drops.Should().BeInDescendingOrder("the fall slows as it nears the nadir");
        new[] { 0, 1, 2 }.Select(s => low.CeilingAt(s)).Should().OnlyContain(ceiling => ceiling == 60);
        Enumerable.Range(3, DemoNightLow.RecoverySteps).Select(s => low.CeilingAt(s)!.Value)
            .Should().BeInAscendingOrder().And.OnlyContain(ceiling => ceiling > 60);
        low.CeilingAt(2 + DemoNightLow.RecoverySteps + 1).Should().BeNull();
    }

    [Fact]
    public void The_people_who_keep_in_range_stay_over_the_time_in_range_target()
    {
        foreach (var key in InRangeKeys)
        {
            foreach (var run in RunsOf(key))
            {
                foreach (var look in run.Looks().Where(l => l.Now.Minute == 0))
                    TimeInRange(look, TimeSpan.FromDays(14)).Should().BeGreaterThanOrEqualTo(70, $"{key} at {look.Now:u}");
            }
        }
    }

    [Fact]
    public void The_steady_people_have_no_low_in_the_last_24_hours_at_any_look()
    {
        foreach (var key in SteadyKeys)
        {
            foreach (var run in RunsOf(key))
            {
                foreach (var look in run.Looks().Where(l => l.Now.Minute == 0))
                {
                    var from = new DateTimeOffset(look.Now.AddHours(-24)).ToUnixTimeMilliseconds();
                    look.Readings.Where(r => r.Mills > from).Should().NotContain(r => r.Sgv < 70, $"{key} at {look.Now:u}");
                }
            }
        }
    }

    [Fact]
    public void Only_a_looping_person_uploads_a_loop_status_and_only_a_pump_person_sets_temp_basals_by_hand()
    {
        foreach (var archetype in DemoArchetypes.All)
        {
            var steps = RunsOf(archetype.Key).First().Steps;
            var tempBasals = steps.SelectMany(s => s.Treatments).Count(t => t.EventType == "Temp Basal");

            (steps.Any(s => s.Loop is DemoLoopState.Closed)).Should().Be(archetype.Therapy == DemoTherapy.Loop, archetype.Key);
            (tempBasals > 0).Should().Be(archetype.Therapy != DemoTherapy.Mdi, archetype.Key);
        }
    }

    /// <summary>
    /// Each goal a person is seeded with that is judged now (<see cref="DemoClinicSeeds.Goals"/>), their active goals and
    /// Rory's proposal, judged by the engine as the daily judging judges it, at every hour of each run: met or not as its
    /// seed intends, never on too little data. Katie's goal is pinned by
    /// <see cref="Katie_Staledata_goal_is_not_met_then_on_too_little_data_then_without_data_and_never_met"/>.
    /// </summary>
    [Theory]
    [InlineData("sam", "timeInRangePercent", true)]
    [InlineData("sam", "cv", true)]
    [InlineData("tom", "timeInRangePercent", false)]
    [InlineData("lena", "timeBelow", false)]
    [InlineData("liam", "timeInRangePercent", true)]
    [InlineData("rory", "timeAbove", false)]
    [InlineData("paula", "timeBelow", true)]
    [InlineData("john", "timeInRangePercent", true)]
    public async Task Each_seeded_goal_is_met_or_not_at_every_look_as_its_seed_intends(string key, string field, bool met)
    {
        var goal = DemoClinicSeeds.Goals[key].Last(g => g.Field == field);

        foreach (var run in RunsOf(key))
        {
            foreach (var now in LookTimes(run, TimeSpan.FromHours(1)))
            {
                var judged = await JudgedAsync(run, now, goal);
                judged.Outcome.Should().Be(
                    met ? FlagOutcome.Matched : FlagOutcome.NotMatched, $"{key}'s {field} is {judged.Value} at {now:u}");
            }
        }
    }

    [Fact]
    public async Task Liam_Loop_met_his_first_step_on_the_day_it_is_seeded_as_reached()
    {
        var first = DemoClinicSeeds.Goals["liam"][0];

        foreach (var run in RunsOf("liam"))
        {
            var reachedAt = run.SeedEnd.AddDays(-first.ReachedDaysAgo!.Value);
            (await JudgedAsync(run, reachedAt, first)).Outcome.Should().Be(FlagOutcome.Matched, $"at {reachedAt:u}");
        }
    }

    /// <summary>
    /// Seed ends of Katie's goal runs: <see cref="ManySeedEnds"/>, and a morning one, whose last day before the sensor goes
    /// quiet is mostly night, when her mean is lowest.
    /// </summary>
    private static readonly DateTime[] KatieSeedEnds = [.. ManySeedEnds, new(2026, 3, 30, 20, 44, 0, DateTimeKind.Utc)];

    /// <summary>
    /// Katie's goal (<see cref="DemoClinicSeeds.Goals"/>) judged by the engine at every look of runs seeded at every time
    /// of day: the cycle its remarks state, and never met, so the daily judging never records it reached.
    /// </summary>
    [Fact]
    public async Task Katie_Staledata_goal_is_not_met_then_on_too_little_data_then_without_data_and_never_met()
    {
        var goal = DemoClinicSeeds.Goals["katie"].Single();
        var window = TimeSpan.FromDays(goal.Days);
        var lastReadingLeaves = window - DemoArchetype.SignalLostLag;
        var tooLittleFrom = lastReadingLeaves - window * (DataSufficiencyAssessment.MinimumCompleteness / 100);

        foreach (var run in RunsOf("katie", KatieSeedEnds))
        {
            var outcomes = new List<FlagOutcome>();
            foreach (var now in LookTimes(run, TimeSpan.FromMinutes(5)))
            {
                var judged = await JudgedAsync(run, now, goal);
                var after = now - run.SeedEnd;
                var expected = after < tooLittleFrom ? FlagOutcome.NotMatched
                    : after < lastReadingLeaves ? FlagOutcome.TooLittleData
                    : FlagOutcome.NoData;
                judged.Outcome.Should().Be(
                    expected, $"her mean is {judged.Value} at {now:u}, {after.TotalHours:0.00} hours after the seed {run.SeedEnd:u}");
                outcomes.Add(judged.Outcome);
            }

            outcomes.Distinct().Should().Equal(FlagOutcome.NotMatched, FlagOutcome.TooLittleData, FlagOutcome.NoData);
        }
    }

    private static readonly GoalJudge Judge = new(new GoalCatalogue(ReportSpecValidatorTests.Registry, RecordDatasetTests.Validator));

    private static IEnumerable<DateTime> LookTimes(Run run, TimeSpan step)
    {
        for (var now = run.SeedEnd; now <= run.SeedEnd + RunLength; now += step)
            yield return now;
    }

    /// <summary>
    /// The goal judged at <paramref name="now"/> as the daily judging (<see cref="GoalJudgingJob"/>) judges it: by the
    /// reports engine, over the run's readings the store holds by then, in the demo's time zone.
    /// </summary>
    private static async Task<FlagJudgement> JudgedAsync(Run run, DateTime now, DemoGoal seed)
    {
        var at = new DateTimeOffset(now);
        var glucose = new Mock<ISensorGlucoseRepository>();
        glucose.Setup(g => g.GetForAnalyticsAsync(It.IsAny<DateTime?>(), It.IsAny<DateTime?>(), null, null, It.IsAny<int>(), It.IsAny<int>(),
                It.IsAny<bool>(), It.IsAny<DateTime?>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>(), It.IsAny<Guid?>(), It.IsAny<GlucoseStreams>()))
            .ReturnsAsync((DateTime? from, DateTime? to, string? _, string? _, int limit, int _, bool _, DateTime? afterAt, Guid? afterId,
                CancellationToken _, Guid? _, GlucoseStreams _) =>
                run.Glucose
                    .Where(r => r.Timestamp >= from && r.Timestamp <= to && r.Timestamp <= now)
                    .Where(r => afterAt is not { } after || r.Timestamp > after || (r.Timestamp == after && r.Id.CompareTo(afterId!.Value) > 0))
                    .Take(limit)
                    .ToList());
        var therapy = new Mock<ITherapySettingsResolver>();
        therapy.Setup(t => t.GetTimezoneAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(Sydney.Zone.Id);
        var time = new FakeTimeProvider(at);
        await using var services = new ServiceCollection()
            .AddSingleton(glucose.Object)
            .AddSingleton(new TenantClockResolver(
                therapy.Object, new CategoryReadContext(), new ShareClockDouble(therapy.Object), NullLogger<TenantClockResolver>.Instance))
            .AddSingleton<IStatisticsService>(new StatisticsService(time))
            .AddSingleton<TimeProvider>(time)
            .AddSingleton<ILoggerFactory>(NullLoggerFactory.Instance)
            .AddSingleton(therapy.Object)
            .AddAnalyticsReaders()
            .BuildServiceProvider();
        Goal goal = new(
            Guid.CreateVersion7(), GlucoseStatisticsParameters.Name, seed.Field, seed.Days, seed.Comparison, seed.Value, null,
            GoalState.Active, null, null, null, null, null, now, []);

        var judged = await Judge.JudgeAsync([goal], GoalJudgingJob.SystemReader, services, at, CancellationToken.None, previousPeriod: false);
        return judged[0].Judgement!;
    }

    [Fact]
    public void Two_steady_people_have_different_days_nights_and_activity_over_a_week()
    {
        var john = DemoArchetypes.Find("john")!;
        var sam = DemoArchetypes.Find("sam")!;
        var days = Enumerable.Range(0, 28).Select(d => new DateTime(2026, 10, 1).AddDays(d)).ToList();

        days.Select(day => DayScenarios.For(day, john)).Should().NotEqual(days.Select(day => DayScenarios.For(day, sam)));

        var week = days.Take(7).ToList();
        string Night(DateTime day, DemoArchetype who)
        {
            var sleep = DemoHealthDataGenerator.GenerateSleepSession(day, "demo-service", Sydney, who);
            return $"{sleep.StartTime:o}|{sleep.DeepSleepMs}|{sleep.RemSleepMs}";
        }
        string Activity(DateTime day, DemoArchetype who) => string.Join(
            ',', DemoHealthDataGenerator.GenerateDailyActivity(day, "demo-service", Sydney, who).HeartRates.Select(h => h.Bpm));

        week.Select(day => Night(day, john)).Should().NotEqual(week.Select(day => Night(day, sam)));
        week.Count(day => Night(day, john) != Night(day, sam)).Should().BeGreaterThanOrEqualTo(5);
        week.Count(day => Activity(day, john) != Activity(day, sam)).Should().BeGreaterThanOrEqualTo(5);
        var changeDays = days.Where(day => DemoDeviceLifecycle.ChangeTimeOn(day, TreatmentTypes.SensorStart, john) is not null).ToList();
        changeDays.Should().NotBeEmpty();
        changeDays.Select(day => DemoDeviceLifecycle.ChangeTimeOn(day, TreatmentTypes.SensorStart, john))
            .Should().NotEqual(changeDays.Select(day => DemoDeviceLifecycle.ChangeTimeOn(day, TreatmentTypes.SensorStart, sam)));
    }
}
