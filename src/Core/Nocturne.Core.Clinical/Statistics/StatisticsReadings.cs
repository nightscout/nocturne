using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Statistics;

/// <summary>
/// In-memory form of the statistics filter, for readings a caller posts rather than ones read with
/// <c>CountedInStatistics</c>: a client may post what it read from the sensor glucose endpoints, which
/// return every reading.
/// </summary>
public static class StatisticsReadings
{
    /// <summary>
    /// The readings statistics use (<see cref="SensorGlucoseQualityRules.CountsInStatistics"/>) outside
    /// <paramref name="exclusions"/>, the time of the <see cref="Models.StateSpanCategory.DataExclusion"/> spans.
    /// </summary>
    public static IEnumerable<SensorGlucose> Counted(IEnumerable<SensorGlucose> readings, IntervalSet exclusions) =>
        readings.Where(r => r.CountsInStatistics() && !exclusions.Contains(r.Mills));
}
