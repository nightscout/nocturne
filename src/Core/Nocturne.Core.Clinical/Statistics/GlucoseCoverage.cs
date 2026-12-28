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
    /// (<see cref="GlucoseCadence.SourceIntervalMinutes"/>) has each of them stand for its own interval. That is read a day
    /// at a time: a day at one minute holds as many readings as five days at five minutes, and would speak for them.
    /// </summary>
    internal static List<(SensorGlucose Reading, DateTime Start, DateTime End)> Credit(
        IReadOnlyCollection<SensorGlucose> readings, IReadOnlyDictionary<Guid, double> cadences)
    {
        var credited = new List<(SensorGlucose, DateTime, DateTime)>(readings.Count);
        foreach (var stream in readings.GroupBy(CanonicalGlucoseStream.StreamKey, StringComparer.Ordinal))
        {
            if (stream.First().PatientDeviceId is { } id && cadences.TryGetValue(id, out var registered))
            {
                foreach (var source in stream.GroupBy(reading => (reading.DataSource, reading.Device)))
                {
                    var sent = SourceInterval(source, registered);
                    foreach (var day in source.GroupBy(reading => reading.Timestamp.Date))
                        Add(day, Math.Max(registered, SourceInterval(day, registered) ?? sent ?? 0));
                }
            }
            else
            {
                Add(stream, GlucoseCadence.SeriesCadenceMinutes(Intervals(stream)));
            }
        }

        return credited;

        static double[] Intervals(IEnumerable<SensorGlucose> series) =>
            GlucoseCadence.ReadingIntervals([.. series.OrderBy(reading => reading.Mills)]);

        static double? SourceInterval(IEnumerable<SensorGlucose> series, double sensorMinutes) =>
            GlucoseCadence.SourceIntervalMinutes(Intervals(series), sensorMinutes);

        void Add(IEnumerable<SensorGlucose> series, double minutes) =>
            credited.AddRange(series.Select(reading => (reading, reading.Timestamp, reading.Timestamp + TimeSpan.FromMinutes(minutes))));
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
