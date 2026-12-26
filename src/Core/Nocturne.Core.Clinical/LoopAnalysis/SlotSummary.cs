using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models.LoopAnalysis;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.LoopAnalysis;

/// <summary>A glucose value read off one reading or averaged over several.</summary>
/// <param name="OutsideSensorRange">The side when every reading behind it was past that side, so the value is a stand-in.</param>
/// <param name="IsEstimate">Any reading behind it was past the sensor's range.</param>
public readonly record struct GlucoseFigure(double Mgdl, SensorRangeSide? OutsideSensorRange, bool IsEstimate)
{
    public static GlucoseFigure Of(double mgdl, SensorRangeSide? side) => new(mgdl, side, side is not null);
}

/// <summary>Summarises the values behind one series in one slot.</summary>
public static class SlotSummary
{
    /// <summary>
    /// Days a slot needs before its spread is read as a pattern rather than as a handful of days.
    /// </summary>
    public const int SparseDayThreshold = 5;

    /// <summary>
    /// At least this share of a slot must hold a value for the slot to count on a day; less, and
    /// the slot is absent that day rather than averaged over a sliver.
    /// </summary>
    public const double MinimumSlotCoverage = 0.5;

    private const int Decimals = 3;

    /// <returns>Null when there are no values: absent, never zero.</returns>
    /// <param name="days">Days the values came from, for <see cref="LoopAnalysisAggregate.Sparse"/>.</param>
    public static LoopAnalysisAggregate? Of(List<double> values, int days)
    {
        if (values.Count == 0)
            return null;

        values.Sort();
        return new LoopAnalysisAggregate
        {
            P10 = Round(GlucoseStatistics.Percentile(values, 10)),
            P25 = Round(GlucoseStatistics.Percentile(values, 25)),
            P50 = Round(GlucoseStatistics.Percentile(values, 50)),
            P75 = Round(GlucoseStatistics.Percentile(values, 75)),
            P90 = Round(GlucoseStatistics.Percentile(values, 90)),
            Mean = Round(values.Average()),
            N = values.Count,
            Sparse = days < SparseDayThreshold,
        };
    }

    /// <summary>The spread of glucose, whose percentiles name the side of the sensor's range they were past.</summary>
    public static LoopAnalysisAggregate? OfGlucose(IReadOnlyCollection<GlucoseFigure> values, int days)
    {
        if (Of([.. values.Select(v => v.Mgdl)], days) is not { } summary)
            return null;
        summary.OutsideSensorRange = GlucoseStatistics.PercentileSides(values.Select(v => (v.Mgdl, v.OutsideSensorRange)));
        summary.MeanIsEstimate = values.Any(v => v.IsEstimate);
        return summary;
    }

    /// <summary>The spread of changes in glucose, each with whether it is an estimate.</summary>
    public static LoopAnalysisAggregate? OfChanges(IReadOnlyCollection<(double Mgdl, bool IsEstimate)> changes)
    {
        if (Of([.. changes.Select(c => c.Mgdl)]) is not { } summary)
            return null;
        summary.MeanIsEstimate = summary.PercentilesAreEstimates = changes.Any(c => c.IsEstimate);
        return summary;
    }

    public static LoopAnalysisAggregate? Of(List<double> perDayValues) => Of(perDayValues, perDayValues.Count);

    public static double Round(double value) => ScaledRounding.Round(value, Decimals);
}
