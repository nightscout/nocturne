using Nocturne.Core.Contracts.Analytics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Statistics;

/// <summary>
/// The time glucose readings cover, by the rule of <see cref="IStatisticsService.CalculateCgmActivePercent"/>, kept
/// apart per reading so a figure over some of the readings credits each what the figure over all of them does.
/// </summary>
internal static class GlucoseCoverage
{
    /// <summary>
    /// The time each reading covers, which may run into the next reading's: a reading left out of a figure takes
    /// nothing from the one before it. <paramref name="cadences"/> holds the catalogue cadence, in minutes, of the
    /// registered devices. A source that passes on fewer readings than the sensor takes
    /// (<see cref="GlucoseCadence.SourceIntervalMinutes"/>) has each of them stand for its own interval.
    /// </summary>
    internal static List<(SensorGlucose Reading, DateTime Start, DateTime End)> Credit(
        IReadOnlyCollection<SensorGlucose> readings, IReadOnlyDictionary<Guid, double> cadences)
    {
        var credited = new List<(SensorGlucose, DateTime, DateTime)>(readings.Count);
        foreach (var stream in readings.GroupBy(CanonicalGlucoseStream.StreamKey, StringComparer.Ordinal))
        {
            if (stream.First().PatientDeviceId is { } id && cadences.TryGetValue(id, out var registered))
            {
                foreach (var source in stream.GroupBy(reading => reading.DataSource, StringComparer.Ordinal))
                    Add(source, intervals => Math.Max(registered, GlucoseCadence.SourceIntervalMinutes(intervals)));
            }
            else
            {
                Add(stream, GlucoseCadence.SeriesCadenceMinutes);
            }
        }

        return credited;

        void Add(IEnumerable<SensorGlucose> series, Func<double[], double> cadenceOf)
        {
            var ordered = series.OrderBy(reading => reading.Mills).ToList();
            var cadence = TimeSpan.FromMinutes(cadenceOf(GlucoseCadence.ReadingIntervals(ordered)));
            credited.AddRange(ordered.Select(reading => (reading, reading.Timestamp, reading.Timestamp + cadence)));
        }
    }

    /// <summary>
    /// The share of <paramref name="period"/>, disjoint intervals, that <paramref name="covered"/> covers; null for
    /// an empty period.
    /// </summary>
    internal static double? Percent(
        IEnumerable<(DateTime Start, DateTime End)> covered, IReadOnlyCollection<(DateTime Start, DateTime End)> period)
    {
        var minutes = period.Sum(window => (window.End - window.Start).TotalMinutes);
        if (minutes <= 0)
            return null;

        var inside = covered.SelectMany(c => period.Select(window =>
            (TimeBounds.Later(c.Start, window.Start), TimeBounds.Earlier(c.End, window.End))));
        return IntervalUnion.Length(inside).TotalMinutes / minutes * 100.0;
    }
}
