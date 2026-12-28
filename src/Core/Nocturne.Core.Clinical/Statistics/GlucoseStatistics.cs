using Nocturne.Core.Constants;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Statistics;

/// <summary>
/// The arithmetic that glucose statistics are assembled from — variance, median and estimated A1C —
/// in one place, so a divisor or a formula exists once rather than once per metric.
/// </summary>
public static class GlucoseStatistics
{
    /// <summary>
    /// Sample variance (divisor <c>n - 1</c>) of <paramref name="values"/> about
    /// <paramref name="mean"/>. Every glycaemic metric here takes its spread from this one divisor.
    /// The mean is supplied rather than derived because callers differ on whether they centre on
    /// the raw average or on the rounded one <c>StatisticsService.CalculateMean</c> returns. Fewer
    /// than two readings have no spread to report and give zero, never NaN.
    /// </summary>
    public static double Variance(IReadOnlyCollection<double> values, double mean)
    {
        if (values.Count < 2)
            return 0;

        var sumOfSquares = values.Sum(value => Math.Pow(value - mean, 2));
        return sumOfSquares / (values.Count - 1);
    }

    /// <inheritdoc cref="Variance(IReadOnlyCollection{double}, double)"/>
    public static double StandardDeviation(IReadOnlyCollection<double> values, double mean) =>
        Math.Sqrt(Variance(values, mean));

    /// <summary>
    /// Sample standard deviation about the raw arithmetic mean of <paramref name="values"/>, and
    /// zero for fewer than two readings.
    /// </summary>
    public static double StandardDeviation(IReadOnlyCollection<double> values) =>
        values.Count == 0 ? 0 : StandardDeviation(values, values.Average());

    /// <summary>
    /// Median of an already-sorted, non-empty series: the middle reading, or the midpoint of the
    /// two middle readings when the count is even.
    /// </summary>
    public static double Median(IReadOnlyList<double> sortedValues) =>
        sortedValues.Count % 2 == 0
            ? (sortedValues[sortedValues.Count / 2 - 1] + sortedValues[sortedValues.Count / 2]) / 2.0
            : sortedValues[sortedValues.Count / 2];

    /// <inheritdoc cref="Median(IReadOnlyList{double})"/>
    public static double Median(ReadOnlySpan<double> sortedValues) =>
        sortedValues.Length % 2 == 0
            ? (sortedValues[sortedValues.Length / 2 - 1] + sortedValues[sortedValues.Length / 2]) / 2.0
            : sortedValues[sortedValues.Length / 2];

    /// <summary>
    /// Linearly interpolated percentile (0-100) of an already-sorted series; 0 for an empty one.
    /// </summary>
    public static double Percentile(IList<double> sortedValues, double percentile)
    {
        if (sortedValues.Count == 0)
            return 0;

        var index = (percentile / 100) * (sortedValues.Count - 1);
        var lower = (int)Math.Floor(index);
        var upper = (int)Math.Ceiling(index);

        if (lower == upper)
        {
            return sortedValues[lower];
        }

        var weight = index - lower;
        return sortedValues[lower] * (1 - weight) + sortedValues[upper] * weight;
    }

    /// <summary>
    /// The side of each percentile of <paramref name="readings"/>: that of the readings
    /// <see cref="Percentile"/> takes it from, when both have the same one. Null when none has one.
    /// </summary>
    public static GlucosePercentileSides? PercentileSides(IEnumerable<(double Mgdl, SensorRangeSide? Side)> readings)
    {
        var all = readings.ToList();
        if (!all.Exists(r => r.Side is not null))
            return null;

        // Equal values keep the stand-ins outermost, since glucose was then past the value.
        var sides = all
            .OrderBy(r => r.Mgdl)
            .ThenBy(r => r.Side switch { SensorRangeSide.Below => -1, SensorRangeSide.Above => 1, _ => 0 })
            .Select(r => r.Side)
            .ToList();

        SensorRangeSide? At(double percentile)
        {
            var index = percentile / 100 * (sides.Count - 1);
            var lower = sides[(int)Math.Floor(index)];
            return lower == sides[(int)Math.Ceiling(index)] ? lower : null;
        }

        var found = new GlucosePercentileSides
        {
            P5 = At(5),
            P10 = At(10),
            P25 = At(25),
            P50 = At(50),
            P75 = At(75),
            P90 = At(90),
            P95 = At(95),
        };
        return found == new GlucosePercentileSides() ? null : found;
    }

    /// <summary>
    /// <paramref name="values"/> in ascending order, for <see cref="Median"/> and percentiles. An
    /// in-place array sort orders doubles exactly as <c>OrderBy</c> does, NaN first, at a fraction
    /// of the cost; the two can differ only in the order of equal values, which a median or a
    /// percentile cannot tell apart.
    /// </summary>
    public static double[] Ascending(IEnumerable<double> values)
    {
        var sorted = values.ToArray();
        Array.Sort(sorted);
        return sorted;
    }

    /// <summary>
    /// Whether <paramref name="mgdl"/> is a glucose reading at all. A <c>&gt; 0</c> test does not
    /// settle it: PostgreSQL orders NaN above every number, so a NaN stored in a
    /// <c>double precision</c> column passes that test when it runs in SQL. Admitted into a
    /// series, a NaN fails every bound of a <see cref="GlucoseZoneScale"/> and so is classified
    /// into the remainder zone — severe hyperglycaemia, on a scale that ends there — and makes any
    /// mean taken over the series NaN.
    /// </summary>
    public static bool IsReading(double mgdl) => mgdl > 0 && !double.IsNaN(mgdl);

    /// <summary>
    /// Whether a reading is admitted to the glucose statistics: a reading at all, and below
    /// <see cref="GlucoseConstants.MaxPlausibleMgdl"/>. Every glucose statistic filters with this
    /// one predicate, so two endpoints never report different denominators for one upload.
    /// </summary>
    public static bool IsPlausibleReading(double mgdl) =>
        IsReading(mgdl) && mgdl < GlucoseConstants.MaxPlausibleMgdl;

    /// <summary>
    /// The <see cref="ExcludingZone"/> scale for <paramref name="thresholds"/>.
    /// </summary>
    internal static GlucoseZoneScale ExcludingZones(GlycemicThresholds thresholds) =>
        new(
            GlucoseZoneBound.Under(thresholds.VeryLow),
            GlucoseZoneBound.Under(thresholds.Low),
            GlucoseZoneBound.Over(thresholds.VeryHigh),
            GlucoseZoneBound.Over(thresholds.TargetTop)
        );

    /// <summary>
    /// Estimated A1C as a percentage from mean glucose in mg/dL, by the ADAG regression
    /// <c>(mean + 46.7) / 28.7</c>. A mean of zero means there were no readings, and reports zero
    /// rather than the 1.6% the regression would give.
    /// </summary>
    public static double EstimatedA1C(double meanGlucose) =>
        meanGlucose == 0 ? 0 : (meanGlucose + 46.7) / 28.7;
}

/// <summary>
/// The mutually excluding zones time in range and its episodes count against, listed in the order
/// <see cref="StatisticsService.CalculateTimeInRange"/> has always tested them: very-high before
/// high, so a tenant who configures <c>VeryHigh</c> below <c>TargetTop</c> keeps seeing the
/// reading reported as very high. <see cref="Target"/> is the remainder and is not reported from
/// here: the target percentage comes from the closed <c>TargetBottom</c>..<c>TargetTop</c> band,
/// which overlaps <see cref="Low"/> when the two are configured apart.
/// </summary>
internal enum ExcludingZone
{
    VeryLow,
    Low,
    VeryHigh,
    High,
    Target,
}

/// <summary>
/// One bound of a <see cref="GlucoseZoneScale"/>: the reading admitted into that zone is the one
/// on the named side of <paramref name="Threshold"/>, with the edge itself belonging to the zone
/// only when <paramref name="Inclusive"/>.
/// </summary>
public readonly record struct GlucoseZoneBound(double Threshold, bool Above, bool Inclusive)
{
    /// <summary>Readings strictly below <paramref name="threshold"/>.</summary>
    public static GlucoseZoneBound Under(double threshold) => new(threshold, Above: false, Inclusive: false);

    /// <summary>Readings up to and including <paramref name="threshold"/>.</summary>
    public static GlucoseZoneBound UpTo(double threshold) => new(threshold, Above: false, Inclusive: true);

    /// <summary>Readings strictly above <paramref name="threshold"/>.</summary>
    public static GlucoseZoneBound Over(double threshold) => new(threshold, Above: true, Inclusive: false);

    internal bool Admits(double value) =>
        Above
            ? (Inclusive ? value >= Threshold : value > Threshold)
            : (Inclusive ? value <= Threshold : value < Threshold);
}

/// <summary>
/// An ordered set of glucose zones, given as the bounds that separate them. A reading falls into
/// the first zone whose bound admits it, and into a final remainder zone if none does — so the
/// scale is the if-chain the zone sets were written as, with the edges as data.
/// <para>
/// Order is significant, and is the caller's: a scale that tests <c>&gt; veryHigh</c> before
/// <c>&gt; targetTop</c> classifies differently from one that does not when a tenant configures
/// the two out of order, so each caller lists its bounds in the order it has always tested them.
/// Zones are identified by position, which the caller names with an enum whose members follow the
/// same order, the remainder last.
/// </para>
/// </summary>
public sealed class GlucoseZoneScale(params GlucoseZoneBound[] bounds)
{
    /// <summary>Number of zones, counting the remainder.</summary>
    public int ZoneCount => bounds.Length + 1;

    /// <summary>Zero-based index of the zone <paramref name="value"/> falls into.</summary>
    public int Classify(double value)
    {
        for (var index = 0; index < bounds.Length; index++)
        {
            if (bounds[index].Admits(value))
                return index;
        }

        return bounds.Length;
    }

    /// <summary>Readings per zone, indexed as <see cref="Classify"/> returns.</summary>
    public int[] Count(IEnumerable<double> values)
    {
        var counts = new int[ZoneCount];

        foreach (var value in values)
            counts[Classify(value)]++;

        return counts;
    }
}
