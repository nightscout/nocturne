using Nocturne.Core.Models;

namespace Nocturne.Core.Clinical.Wrapped;

/// <summary>The story's persistent dots and its per-day rows.</summary>
internal static class GlucoseStoryRows
{
    internal const int DotsPerDay = 4;

    private const int QuarterSlots = GlucoseYearGrid.SlotsPerDay / DotsPerDay;

    /// <summary>
    /// Up to four real readings a day, one per quarter of the day: the one nearest a minute the
    /// seed picks for that day and quarter. A quarter with no reading gives no dot.
    /// </summary>
    internal static IReadOnlyList<GlucoseDot> Dots(GlucoseYearGrid grid, int seed)
    {
        var dots = new List<GlucoseDot>(grid.DayCount * DotsPerDay);
        for (var d = 0; d < grid.DayCount; d++)
        {
            for (var q = 0; q < DotsPerDay; q++)
            {
                var from = d * GlucoseYearGrid.SlotsPerDay + q * QuarterSlots;
                var target = SeededPick.Below(QuarterSlots, seed, d, q);
                var found = -1;
                for (var distance = 0; distance < QuarterSlots && found < 0; distance++)
                {
                    if (target - distance >= 0 && grid.WallReal(from + target - distance))
                        found = target - distance;
                    else if (target + distance < QuarterSlots && grid.WallReal(from + target + distance))
                        found = target + distance;
                }
                if (found < 0)
                    continue;

                dots.Add(new GlucoseDot(
                    d,
                    (q * QuarterSlots + found) * GlucoseYearGrid.SlotMinutes,
                    ScaledRounding.Round(grid.WallValue(from + found), 1)));
            }
        }
        return dots;
    }

    internal static IReadOnlyList<GlucoseDayRow> Days(GlucoseYearGrid grid)
    {
        var rows = new GlucoseDayRow[grid.DayCount];
        for (var d = 0; d < grid.DayCount; d++)
        {
            int? tir = grid.HasData(d) ? WrappedMath.Percent((double)grid.InRange[d] / grid.Filled[d]) : null;
            rows[d] = new GlucoseDayRow(
                d,
                grid.DateOf(d),
                tir,
                GlucoseTraceFacts.IsFullDay(grid, d),
                ScaledRounding.Round(Math.Min(1, grid.Coverage(d)), 2));
        }
        return rows;
    }
}
