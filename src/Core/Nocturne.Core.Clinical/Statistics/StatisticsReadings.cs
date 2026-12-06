using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Statistics;

/// <summary>
/// In-memory form of the statistics filter, for readings a caller posts rather than ones read with
/// <c>CountedInStatistics</c>: a client may post what it read from the sensor glucose endpoints, which
/// return every reading.
/// </summary>
public static class StatisticsReadings
{
    /// <summary>The readings statistics use (<see cref="SensorGlucoseQualityRules.CountsInStatistics"/>).</summary>
    public static IEnumerable<SensorGlucose> Counted(IEnumerable<SensorGlucose> readings) =>
        readings.Where(r => r.CountsInStatistics());
}
