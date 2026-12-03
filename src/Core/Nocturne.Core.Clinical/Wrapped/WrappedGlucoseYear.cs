using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Wrapped;

/// <summary>
/// The Wrapped story's glucose facts for one window of sensor readings. Pure: no clock, no I/O.
/// </summary>
public static class WrappedGlucoseYear
{
    /// <param name="readings">
    /// Sensor readings in any order; duplicates, implausible values and readings outside the window
    /// are left out.
    /// </param>
    /// <param name="window">Local dates, both inclusive; a year to date ends today.</param>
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
            HourSpreadMgdl: hourSpread);
    }

    /// <summary>
    /// The slept-steady fact for a sleep window found after <see cref="Compute"/>, from its
    /// <see cref="WrappedGlucoseFacts.HourSpreadMgdl"/>.
    /// </summary>
    public static SleptSteadyFact? SleptSteady(WrappedGlucoseFacts facts, WrappedSleepWindow sleep) =>
        GlucosePeriodFacts.SleptSteady(facts.HourSpreadMgdl, sleep);
}
