using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Wrapped;

/// <summary>
/// The Wrapped story's glucose facts for one window of sensor readings. Pure: no clock, no I/O.
/// </summary>
public static class WrappedGlucoseYear
{
    /// <summary>
    /// The days with readings over at least half of them (<see cref="GlucoseYearSummary.DaysWithData"/>) a story
    /// needs. Both the entry point and the story judge by this one rule, so one never offers what the other refuses.
    /// </summary>
    public const int MinimumDaysWithData = 7;

    /// <summary>Whether <paramref name="facts"/> have <see cref="MinimumDaysWithData"/>.</summary>
    public static bool HasEnoughData(WrappedGlucoseFacts facts) =>
        facts.Summary is { DaysWithData: >= MinimumDaysWithData };

    /// <summary>
    /// Whether <paramref name="readings"/> have <see cref="MinimumDaysWithData"/> in <paramref name="window"/>, without
    /// computing the facts.
    /// </summary>
    public static bool HasEnoughData(IReadOnlyList<SensorGlucose> readings, WrappedWindow window, TimeZoneInfo zone)
    {
        var grid = GlucoseYearGrid.Build(readings, window, zone);
        var days = 0;
        for (var d = 0; d < grid.DayCount && days < MinimumDaysWithData; d++)
        {
            if (grid.HasData(d))
                days++;
        }
        return days >= MinimumDaysWithData;
    }

    /// <param name="readings">
    /// Sensor readings in any order; duplicates, implausible values and readings outside the window
    /// are left out.
    /// </param>
    /// <param name="window">Local dates, both inclusive; a window still running ends today.</param>
    /// <param name="zone">The zone local days, hours and clock times are read in.</param>
    /// <param name="unit">The person's unit, which decides the facts about displayed values.</param>
    /// <param name="seed">A stable per-person, per-year number that picks the dots and examples.</param>
    /// <param name="sleep">The typical sleep window, when known; without it there is no slept-steady fact.</param>
    public static WrappedGlucoseFacts Compute(
        IReadOnlyList<SensorGlucose> readings,
        WrappedWindow window,
        TimeZoneInfo zone,
        GlucoseUnit unit,
        int seed,
        WrappedSleepWindow? sleep = null)
    {
        ArgumentNullException.ThrowIfNull(readings);
        ArgumentNullException.ThrowIfNull(window);
        ArgumentNullException.ThrowIfNull(zone);
        if (window.To < window.From)
            throw new ArgumentException("The window ends before it starts.", nameof(window));

        var grid = GlucoseYearGrid.Build(readings, window, zone);
        var counts = GlucoseNumberFacts.CountKeys(grid, unit);
        var hourSpread = GlucosePeriodFacts.HourSpread(grid);
        var calmestHour = GlucosePeriodFacts.CalmestHour(hourSpread);
        var (bestNight, nights, nightsInRange) = GlucoseTraceFacts.Nights(grid);

        return new WrappedGlucoseFacts(
            Readings: new ReadingsFact(grid.Count),
            BestDay: GlucoseTraceFacts.BestDay(grid),
            LongestRun: GlucoseTraceFacts.LongestRun(grid),
            FullDays: GlucoseTraceFacts.FullDays(grid),
            BestMonth: GlucosePeriodFacts.BestMonth(grid),
            GoldenHour: GlucosePeriodFacts.GoldenHour(grid),
            Weekday: GlucosePeriodFacts.Weekday(grid),
            TypicalDay: GlucoseTraceFacts.TypicalDay(grid),
            Favourite: GlucoseNumberFacts.Favourite(counts, unit),
            NeverSeen: GlucoseNumberFacts.NeverSeen(counts, unit),
            RepeatedDigits: GlucoseNumberFacts.RepeatedDigits(counts, unit),
            DateMatch: GlucoseCoincidenceFacts.DateMatch(grid, unit, seed),
            ClockMatch: GlucoseCoincidenceFacts.ClockMatch(grid, unit, seed),
            NoonMidnight: GlucoseCoincidenceFacts.NoonMidnight(grid, unit),
            FiveInARow: GlucoseCoincidenceFacts.FiveInARow(grid, unit),
            Milestone: GlucoseNumberFacts.Milestone(grid),
            FlattestHour: GlucoseTraceFacts.FlattestHour(grid, unit),
            BestNight: bestNight,
            SleptSteady: GlucosePeriodFacts.SleptSteady(hourSpread, sleep),
            Growth: GlucoseGrowthFacts.Growth(grid),
            ComingBack: GlucoseRecoveryFacts.ComingBack(grid, readings),
            Dots: GlucoseStoryRows.Dots(grid, seed),
            Days: GlucoseStoryRows.Days(grid),
            Summary: GlucosePeriodFacts.Summary(grid, nights, nightsInRange, calmestHour),
            HourSpreadMgdl: hourSpread,
            FavouriteHistogram: GlucoseNumberFacts.Histogram(counts, unit, GlucoseNumberFacts.FavouriteKeys(counts, unit)),
            RepeatedDigitsHistogram: GlucoseNumberFacts.Histogram(counts, unit, GlucoseNumberFacts.RepeatedDigitsKeys(counts, unit)),
            InRangeHistogram: GlucoseNumberFacts.Histogram(counts, unit, DisplayedGlucose.InRangeKeys(unit)));
    }

    /// <summary>
    /// The slept-steady fact for a sleep window found after <see cref="Compute"/>, from its
    /// <see cref="WrappedGlucoseFacts.HourSpreadMgdl"/>.
    /// </summary>
    public static SleptSteadyFact? SleptSteady(WrappedGlucoseFacts facts, WrappedSleepWindow sleep) =>
        GlucosePeriodFacts.SleptSteady(facts.HourSpreadMgdl, sleep);
}
