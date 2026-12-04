using Nocturne.Core.Models;

namespace Nocturne.Core.Clinical.Wrapped;

/// <summary>
/// What got better between the first and the last 90 days with data. Only improvements of a
/// clinically meaningful step are reported, judged on the values as displayed, so the two numbers
/// shown always differ by at least the step.
/// </summary>
/// <remarks>
/// A gain in time in range, time above range, time very high or GMI is not reported when time below range rose by
/// <see cref="TimeBelowStep"/> or more: each can be bought with more lows, which is not an improvement. CV stays: a
/// lower CV is less spread both ways, and more lows widen the spread rather than narrow it.
/// </remarks>
internal static class GlucoseGrowthFacts
{
    internal const int PeriodDays = 90;

    /// <summary>The two periods must not overlap: data on at least twice <see cref="PeriodDays"/> days.</summary>
    internal const int MinDaysWithData = 2 * PeriodDays;

    internal const double TimeInRangeStep = 5;
    internal const double TimeAboveStep = 5;
    internal const double TimeVeryHighStep = 2;
    internal const double TimeBelowStep = 1;
    internal const double GmiStep = 0.3;
    internal const double CvStep = 3;

    /// <summary>GMI (%) = 3.31 + 0.02392 x mean glucose in mg/dL.</summary>
    internal static double Gmi(double meanMgdl) => 3.31 + 0.02392 * meanMgdl;

    internal static IReadOnlyList<GrowthFact> Growth(GlucoseYearGrid grid)
    {
        var days = new List<int>();
        for (var d = 0; d < grid.DayCount; d++)
        {
            if (grid.HasData(d))
                days.Add(d);
        }
        if (days.Count < MinDaysWithData)
            return [];

        var first = Measure(grid, days.Take(PeriodDays));
        var last = Measure(grid, days.Skip(days.Count - PeriodDays));
        var facts = new List<GrowthFact>();
        var lowsRose = last.Below - first.Below >= TimeBelowStep - 1e-9;

        if (!lowsRose)
        {
            Add(GrowthFigure.TimeInRange, first.Tir, last.Tir, TimeInRangeStep, GrowthDirection.Up);
            Add(GrowthFigure.TimeAbove, first.Above, last.Above, TimeAboveStep, GrowthDirection.Down);
            Add(GrowthFigure.TimeVeryHigh, first.VeryHigh, last.VeryHigh, TimeVeryHighStep, GrowthDirection.Down);
        }
        Add(GrowthFigure.TimeBelow, first.Below, last.Below, TimeBelowStep, GrowthDirection.Down);
        if (!lowsRose)
            Add(GrowthFigure.Gmi, first.Gmi, last.Gmi, GmiStep, GrowthDirection.Down);
        Add(GrowthFigure.Cv, first.Cv, last.Cv, CvStep, GrowthDirection.Down);
        return facts;

        void Add(GrowthFigure figure, double from, double to, double step, GrowthDirection better)
        {
            var gain = better == GrowthDirection.Up ? to - from : from - to;
            if (gain >= step - 1e-9)
                facts.Add(new GrowthFact(figure, from, to, better));
        }
    }

    private static Period Measure(GlucoseYearGrid grid, IEnumerable<int> days)
    {
        long filled = 0, inRange = 0, above = 0, veryHigh = 0, below = 0;
        double sum = 0, sumSquares = 0;
        foreach (var d in days)
        {
            filled += grid.Filled[d];
            inRange += grid.InRange[d];
            above += grid.Above[d];
            veryHigh += grid.VeryHigh[d];
            below += grid.Below[d];
            sum += grid.Sum[d];
            sumSquares += grid.SumSquares[d];
        }

        var mean = sum / filled;
        var deviation = GlucoseYearGrid.StandardDeviation(filled, sum, sumSquares);
        return new Period(
            Tir: WrappedMath.Percent((double)inRange / filled),
            Above: WrappedMath.Percent((double)above / filled),
            VeryHigh: WrappedMath.Percent((double)veryHigh / filled),
            Below: WrappedMath.Percent((double)below / filled),
            Gmi: ScaledRounding.Round(Gmi(mean), 1, MidpointRounding.AwayFromZero),
            Cv: WrappedMath.Percent(deviation / mean));
    }

    private readonly record struct Period(double Tir, double Above, double VeryHigh, double Below, double Gmi, double Cv);
}
