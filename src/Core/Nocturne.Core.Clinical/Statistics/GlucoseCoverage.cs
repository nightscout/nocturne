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
    /// The time each reading covers. <paramref name="cadences"/> holds the catalogue cadence, in minutes, of the
    /// registered devices that have one.
    /// </summary>
    internal static List<(SensorGlucose Reading, DateTime Start, DateTime End)> Credit(
        IReadOnlyCollection<SensorGlucose> readings, IReadOnlyDictionary<Guid, double> cadences)
    {
        var credited = new List<(SensorGlucose, DateTime, DateTime)>(readings.Count);
        foreach (var stream in readings.GroupBy(CanonicalGlucoseStream.StreamKey, StringComparer.Ordinal))
        {
            var ordered = stream.OrderBy(reading => reading.Mills).ToList();
            var cadence = TimeSpan.FromMinutes(
                ordered[0].PatientDeviceId is { } id && cadences.TryGetValue(id, out var registered)
                    ? registered
                    : GlucoseCadence.SeriesCadenceMinutes(GlucoseCadence.ReadingIntervals(ordered)));

            for (var i = 0; i < ordered.Count; i++)
            {
                var end = ordered[i].Timestamp + cadence;
                if (i + 1 < ordered.Count && ordered[i + 1].Timestamp < end)
                    end = ordered[i + 1].Timestamp;
                credited.Add((ordered[i], ordered[i].Timestamp, end));
            }
        }

        return credited;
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
