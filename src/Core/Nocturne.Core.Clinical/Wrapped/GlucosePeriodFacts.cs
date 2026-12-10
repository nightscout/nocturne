namespace Nocturne.Core.Clinical.Wrapped;

/// <summary>
/// The Wrapped facts that compare parts of the year: months, hours, weekdays. Time in range here
/// is the share of every five-minute sample in the part, not an average of days.
/// </summary>
internal static class GlucosePeriodFacts
{
    /// <summary>A month counts as having data with at least this many days with data.</summary>
    internal const int MonthMinDays = 7;

    internal const int BestMonthMinMonths = 3;

    /// <summary>Golden hour is a waking hour: one starting 06:00 to 21:00.</summary>
    internal const int WakingFromHour = 6;

    internal const int WakingToHour = 22;

    /// <summary>An hour of the day is judged with at least an hour of samples across the year.</summary>
    internal const int HourMinSamples = GlucoseYearGrid.SlotsPerHour;

    /// <summary>Four weeks: every weekday needs this many days with data.</summary>
    internal const int WeekdayMinDays = 4;

    /// <summary>An hour of one day counts towards its spread with at least this many of its twelve samples.</summary>
    internal const int SpreadMinSamples = 10;

    /// <summary>An hour of the day has a typical spread once this many days gave one.</summary>
    internal const int SpreadMinDays = 7;

    internal const int NightToHour = 6;
    internal const int MorningToHour = 10;

    internal static BestMonthFact? BestMonth(GlucoseYearGrid grid)
    {
        var filled = new long[12];
        var inRange = new long[12];
        var days = new int[12];
        for (var d = 0; d < grid.DayCount; d++)
        {
            var month = grid.DateOf(d).Month - 1;
            filled[month] += grid.Filled[d];
            inRange[month] += grid.InRange[d];
            if (grid.HasData(d))
                days[month]++;
        }

        var monthTir = new int?[12];
        var best = -1;
        var bestTir = -1.0;
        var months = 0;
        for (var m = 0; m < 12; m++)
        {
            if (days[m] < MonthMinDays || filled[m] == 0)
                continue;
            months++;
            var tir = (double)inRange[m] / filled[m];
            monthTir[m] = WrappedMath.Percent(tir);
            if (tir > bestTir)
            {
                best = m;
                bestTir = tir;
            }
        }

        return months < BestMonthMinMonths ? null : new BestMonthFact(best + 1, WrappedMath.Percent(bestTir), monthTir);
    }

    internal static GoldenHourFact? GoldenHour(GlucoseYearGrid grid)
    {
        var best = -1;
        var bestTir = -1.0;
        for (var h = WakingFromHour; h < WakingToHour; h++)
        {
            if (grid.HourFilled[h] < HourMinSamples)
                continue;
            var tir = (double)grid.HourInRange[h] / grid.HourFilled[h];
            if (tir > bestTir)
            {
                best = h;
                bestTir = tir;
            }
        }
        return best < 0 ? null : new GoldenHourFact(best, WrappedMath.Percent(bestTir));
    }

    internal static WeekdayFact? Weekday(GlucoseYearGrid grid)
    {
        var filled = new long[7];
        var inRange = new long[7];
        var days = new int[7];
        for (var d = 0; d < grid.DayCount; d++)
        {
            if (!grid.HasData(d))
                continue;
            var weekday = IsoWeekday(grid.DateOf(d)) - 1;
            filled[weekday] += grid.Filled[d];
            inRange[weekday] += grid.InRange[d];
            days[weekday]++;
        }

        var tirs = new int[7];
        var best = -1;
        var bestTir = -1.0;
        for (var w = 0; w < 7; w++)
        {
            if (days[w] < WeekdayMinDays)
                return null;
            var tir = (double)inRange[w] / filled[w];
            tirs[w] = WrappedMath.Percent(tir);
            if (tir > bestTir)
            {
                best = w;
                bestTir = tir;
            }
        }
        return new WeekdayFact(best + 1, WrappedMath.Percent(bestTir), tirs);
    }

    /// <summary>
    /// Each hour of the day's typical spread: the mean, over the days it has enough samples, of
    /// the highest less the lowest sample in it. Null for an hour too few days gave one.
    /// </summary>
    internal static double?[] HourSpread(GlucoseYearGrid grid)
    {
        var sum = new double[24];
        var days = new int[24];
        for (var d = 0; d < grid.DayCount; d++)
        {
            for (var h = 0; h < 24; h++)
            {
                var start = d * GlucoseYearGrid.SlotsPerDay + h * GlucoseYearGrid.SlotsPerHour;
                double min = double.MaxValue, max = double.MinValue;
                var n = 0;
                for (var s = 0; s < GlucoseYearGrid.SlotsPerHour; s++)
                {
                    var value = grid.WallValue(start + s);
                    if (double.IsNaN(value))
                        continue;
                    n++;
                    if (value < min)
                        min = value;
                    if (value > max)
                        max = value;
                }
                if (n < SpreadMinSamples)
                    continue;
                sum[h] += max - min;
                days[h]++;
            }
        }

        var spread = new double?[24];
        for (var h = 0; h < 24; h++)
            spread[h] = days[h] < SpreadMinDays ? null : sum[h] / days[h];
        return spread;
    }

    internal static int? CalmestHour(IReadOnlyList<double?> hourSpread)
    {
        int? calmest = null;
        for (var h = 0; h < hourSpread.Count; h++)
        {
            if (hourSpread[h] is not { } spread)
                continue;
            if (calmest is null || spread < hourSpread[calmest.Value]!.Value)
                calmest = h;
        }
        return calmest;
    }

    /// <summary>The calmest hour, when it starts inside the person's typical sleep window.</summary>
    internal static SleptSteadyFact? SleptSteady(IReadOnlyList<double?> hourSpread, WrappedSleepWindow? sleep)
    {
        if (sleep is null || CalmestHour(hourSpread) is not { } hour || !sleep.ContainsHour(hour))
            return null;
        return new SleptSteadyFact(hour, sleep.AsleepFromMinute, sleep.AsleepToMinute);
    }

    internal static GlucoseYearSummary? Summary(GlucoseYearGrid grid, int nights, int nightsInRange, int? calmestHour)
    {
        long filled = 0, inRange = 0, weekendFilled = 0, weekendIn = 0, weekdayFilled = 0, weekdayIn = 0;
        double sum = 0, sumSquares = 0;
        var daysWithData = 0;
        for (var d = 0; d < grid.DayCount; d++)
        {
            filled += grid.Filled[d];
            inRange += grid.InRange[d];
            sum += grid.Sum[d];
            sumSquares += grid.SumSquares[d];
            if (grid.HasData(d))
                daysWithData++;

            if (IsoWeekday(grid.DateOf(d)) >= 6)
            {
                weekendFilled += grid.Filled[d];
                weekendIn += grid.InRange[d];
            }
            else
            {
                weekdayFilled += grid.Filled[d];
                weekdayIn += grid.InRange[d];
            }
        }

        if (filled == 0)
            return null;

        var mean = sum / filled;
        var deviation = GlucoseYearGrid.StandardDeviation(filled, sum, sumSquares);
        return new GlucoseYearSummary(
            TirPercent: 100.0 * inRange / filled,
            NightTirPercent: HoursTir(grid, 0, NightToHour),
            MorningTirPercent: HoursTir(grid, NightToHour, MorningToHour),
            WeekendTirPercent: Share(weekendIn, weekendFilled),
            WeekdayTirPercent: Share(weekdayIn, weekdayFilled),
            CvPercent: 100.0 * deviation / mean,
            MeanMgdl: mean,
            GmiPercent: GlucoseGrowthFacts.Gmi(mean),
            DaysWithData: daysWithData,
            Nights: nights,
            NightsInRange: nightsInRange,
            CalmestHour: calmestHour);
    }

    internal static int IsoWeekday(DateOnly date) => date.DayOfWeek == DayOfWeek.Sunday ? 7 : (int)date.DayOfWeek;

    private static double? HoursTir(GlucoseYearGrid grid, int fromHour, int toHour)
    {
        long filled = 0, inRange = 0;
        for (var h = fromHour; h < toHour; h++)
        {
            filled += grid.HourFilled[h];
            inRange += grid.HourInRange[h];
        }
        return Share(inRange, filled);
    }

    private static double? Share(long part, long whole) => whole == 0 ? null : 100.0 * part / whole;
}
