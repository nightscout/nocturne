using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Wrapped;

/// <summary>The Wrapped facts drawn as a glucose trace: best day, longest run, typical day and the rest.</summary>
internal static class GlucoseTraceFacts
{
    /// <summary>Share of a day or night that must have readings for it to be judged whole.</summary>
    internal const double WholeCoverage = 0.9;

    internal const int LongestRunMinHours = 12;

    internal const int TypicalDayMinDays = 30;

    private const int HalfHourSlots = 6;
    private const int HalfHoursPerDay = GlucoseYearGrid.SlotsPerDay / HalfHourSlots;

    internal const double FlattestHourMaxMovedMgdl = 5;
    internal const double FlattestHourMaxMovedMmol = 0.3;

    internal const int NightStartSlot = 22 * GlucoseYearGrid.SlotsPerHour;
    internal const int NightSlots = 9 * GlucoseYearGrid.SlotsPerHour;

    internal static BestDayFact? BestDay(GlucoseYearGrid grid)
    {
        var best = -1;
        double bestTir = -1, bestSpread = double.MaxValue;
        for (var d = 0; d < grid.DayCount; d++)
        {
            if (grid.Coverage(d) < WholeCoverage)
                continue;
            var tir = (double)grid.InRange[d] / grid.Filled[d];
            var spread = grid.DayStandardDeviation(d);
            if (tir > bestTir || (tir == bestTir && spread < bestSpread))
            {
                best = d;
                bestTir = tir;
                bestSpread = spread;
            }
        }

        if (best < 0)
            return null;

        int low = -1, high = -1;
        var start = best * GlucoseYearGrid.SlotsPerDay;
        for (var i = 0; i < GlucoseYearGrid.SlotsPerDay; i++)
        {
            if (!grid.WallReal(start + i))
                continue;
            var value = grid.WallValue(start + i);
            var side = grid.WallSide(start + i);
            if (low < 0 || value < grid.WallValue(start + low) || WinsTie(value, side, low))
                low = i;
            if (high < 0 || value > grid.WallValue(start + high) || WinsTie(value, side, high))
                high = i;
        }

        return new BestDayFact(
            grid.DateOf(best),
            best,
            WrappedMath.Percent(bestTir),
            grid.DayTrace(best),
            Point(grid, start, low),
            Point(grid, start, high));

        bool WinsTie(double value, SensorRangeSide? side, int held) =>
            value == grid.WallValue(start + held) && side.WinsTieOver(grid.WallSide(start + held));
    }

    internal static LongestRunFact? LongestRun(GlucoseYearGrid grid)
    {
        int bestStart = -1, bestLength = 0, runStart = -1;
        for (var k = 0; k <= grid.SlotCount; k++)
        {
            var inRange = k < grid.SlotCount && !double.IsNaN(grid.Values[k]) && GlucoseYearGrid.IsInRange(grid.Values[k]);
            if (inRange)
            {
                if (runStart < 0)
                    runStart = k;
                continue;
            }

            if (runStart >= 0 && k - runStart > bestLength)
            {
                bestStart = runStart;
                bestLength = k - runStart;
            }
            runStart = -1;
        }

        var minutes = bestLength * GlucoseYearGrid.SlotMinutes;
        if (bestStart < 0 || minutes < LongestRunMinHours * 60)
            return null;

        var last = bestStart + bestLength - 1;
        var firstDay = grid.SlotDay[bestStart];
        var lastDay = grid.SlotDay[last];
        var days = lastDay - firstDay + 1;

        return new LongestRunFact(
            minutes / 60,
            grid.LocalStartOf(bestStart),
            grid.LocalStartOf(last).AddMinutes(GlucoseYearGrid.SlotMinutes),
            firstDay,
            grid.Trace(firstDay * GlucoseYearGrid.SlotsPerDay, days * GlucoseYearGrid.SlotsPerDay),
            grid.LocalSlot[bestStart],
            (lastDay - firstDay) * GlucoseYearGrid.SlotsPerDay + grid.LocalSlot[last]);
    }

    internal static bool IsFullDay(GlucoseYearGrid grid, int day) =>
        grid.Coverage(day) >= WholeCoverage && grid.InRange[day] == grid.Filled[day];

    internal static FullDaysFact? FullDays(GlucoseYearGrid grid)
    {
        var count = 0;
        for (var d = 0; d < grid.DayCount; d++)
        {
            if (IsFullDay(grid, d))
                count++;
        }
        return count >= 1 ? new FullDaysFact(count) : null;
    }

    /// <summary>
    /// The whole day whose half-hour profile lies closest, by mean absolute difference, to the
    /// median of every whole day's profile.
    /// </summary>
    internal static TypicalDayFact? TypicalDay(GlucoseYearGrid grid)
    {
        var days = new List<int>();
        for (var d = 0; d < grid.DayCount; d++)
        {
            if (grid.Coverage(d) >= WholeCoverage)
                days.Add(d);
        }
        if (days.Count < TypicalDayMinDays)
            return null;

        var profiles = new double[days.Count * HalfHoursPerDay];
        for (var i = 0; i < days.Count; i++)
        {
            var start = days[i] * GlucoseYearGrid.SlotsPerDay;
            for (var h = 0; h < HalfHoursPerDay; h++)
            {
                double sum = 0;
                var n = 0;
                for (var s = 0; s < HalfHourSlots; s++)
                {
                    var value = grid.WallValue(start + h * HalfHourSlots + s);
                    if (double.IsNaN(value))
                        continue;
                    sum += value;
                    n++;
                }
                profiles[i * HalfHoursPerDay + h] = n == 0 ? double.NaN : sum / n;
            }
        }

        var median = new double[HalfHoursPerDay];
        var column = new List<double>(days.Count);
        for (var h = 0; h < HalfHoursPerDay; h++)
        {
            column.Clear();
            for (var i = 0; i < days.Count; i++)
            {
                var value = profiles[i * HalfHoursPerDay + h];
                if (!double.IsNaN(value))
                    column.Add(value);
            }
            median[h] = WrappedMath.Median(column);
        }

        var best = -1;
        var bestScore = double.MaxValue;
        for (var i = 0; i < days.Count; i++)
        {
            double score = 0;
            var n = 0;
            for (var h = 0; h < HalfHoursPerDay; h++)
            {
                var value = profiles[i * HalfHoursPerDay + h];
                if (double.IsNaN(value) || double.IsNaN(median[h]))
                    continue;
                score += Math.Abs(value - median[h]);
                n++;
            }
            if (n == 0)
                continue;
            score /= n;
            if (score < bestScore)
            {
                best = days[i];
                bestScore = score;
            }
        }

        return best < 0 ? null : new TypicalDayFact(grid.DateOf(best), best, grid.DayTrace(best));
    }

    /// <summary>
    /// The hour of twelve consecutive real, in-range readings within one local day that moved the
    /// least, if it moved no more than the unit's threshold. A stuck sensor's readings
    /// (<see cref="GlucoseYearGrid.Stuck"/>) are never part of it.
    /// </summary>
    internal static FlattestHourFact? FlattestHour(GlucoseYearGrid grid, GlucoseUnit unit)
    {
        var limit = unit == GlucoseUnit.Mmol
            ? FlattestHourMaxMovedMmol * GlucoseConstants.MgdlPerMmol
            : FlattestHourMaxMovedMgdl;
        const int window = GlucoseYearGrid.SlotsPerHour;

        var bestStart = -1;
        var bestMoved = double.MaxValue;
        var run = 0;
        for (var k = 0; k < grid.SlotCount; k++)
        {
            var usable = grid.Real[k] && !grid.Stuck[k] && GlucoseYearGrid.IsInRange(grid.Values[k]);
            var ok = usable && (run == 0 || grid.SlotDay[k] == grid.SlotDay[k - 1]);
            if (!ok)
            {
                run = usable ? 1 : 0;
                continue;
            }

            run++;
            if (run < window)
                continue;

            var start = k - window + 1;
            double min = double.MaxValue, max = double.MinValue;
            for (var j = start; j <= k; j++)
            {
                var value = grid.Values[j];
                if (value < min)
                    min = value;
                if (value > max)
                    max = value;
            }
            var moved = max - min;
            if (moved < bestMoved)
            {
                bestMoved = moved;
                bestStart = start;
            }
        }

        if (bestStart < 0 || bestMoved > limit + 1e-9)
            return null;

        var day = grid.SlotDay[bestStart];
        return new FlattestHourFact(
            grid.DateOf(day),
            day,
            grid.LocalSlot[bestStart] * GlucoseYearGrid.SlotMinutes,
            ScaledRounding.Round(bestMoved, 1),
            grid.DayTrace(day));
    }

    /// <summary>The whole night, 22:00 to 07:00, with the most time in range; the steadiest of equals.</summary>
    internal static (BestNightFact? Best, int Nights, int NightsInRange) Nights(GlucoseYearGrid grid)
    {
        int best = -1, nights = 0, nightsInRange = 0;
        double bestTir = -1, bestSpread = double.MaxValue;
        for (var d = 0; d + 1 < grid.DayCount; d++)
        {
            var start = d * GlucoseYearGrid.SlotsPerDay + NightStartSlot;
            int filled = 0, inRange = 0;
            double sum = 0, sumSquares = 0;
            for (var i = 0; i < NightSlots; i++)
            {
                var value = grid.WallValue(start + i);
                if (double.IsNaN(value))
                    continue;
                filled++;
                sum += value;
                sumSquares += value * value;
                if (GlucoseYearGrid.IsInRange(value))
                    inRange++;
            }

            if (filled < WholeCoverage * NightSlots)
                continue;

            nights++;
            if (inRange == filled)
                nightsInRange++;

            var tir = (double)inRange / filled;
            var spread = GlucoseYearGrid.StandardDeviation(filled, sum, sumSquares);
            if (tir > bestTir || (tir == bestTir && spread < bestSpread))
            {
                best = d;
                bestTir = tir;
                bestSpread = spread;
            }
        }

        var fact = best < 0
            ? null
            : new BestNightFact(
                grid.DateOf(best),
                best,
                WrappedMath.Percent(bestTir),
                grid.Trace(best * GlucoseYearGrid.SlotsPerDay + NightStartSlot, NightSlots));
        return (fact, nights, nightsInRange);
    }

    private static GlucosePoint Point(GlucoseYearGrid grid, int dayStart, int slot) =>
        new(ScaledRounding.Round(grid.WallValue(dayStart + slot), 1), slot * GlucoseYearGrid.SlotMinutes, grid.WallSide(dayStart + slot));
}
