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
    private static readonly Dictionary<Guid, double> NoneRegistered = [];

    /// <summary>
    /// The time each reading covers (<see cref="IntervalMinutes"/>), which may run into the next reading's: a reading left
    /// out of a figure takes nothing from the one before it.
    /// </summary>
    internal static IEnumerable<(SensorGlucose Reading, DateTime Start, DateTime End)> Credit(
        IReadOnlyList<SensorGlucose> readings, IReadOnlyDictionary<Guid, double>? cadences = null) =>
        IntervalMinutes(readings, cadences).Select((minutes, i) =>
            (readings[i], readings[i].Timestamp, readings[i].Timestamp + TimeSpan.FromMinutes(minutes)));

    /// <summary>
    /// The minutes after which the source of each reading usually sends the next, in the order of
    /// <paramref name="readings"/>. <paramref name="cadences"/> holds the catalogue cadence, in minutes, of the registered
    /// devices, and any other stream shows its own (<see cref="GlucoseCadence.UsualIntervalMinutes"/>). A source that passes
    /// on fewer readings than the sensor takes (<see cref="GlucoseCadence.SourceIntervalMinutes"/>) has each of them stand
    /// for its own interval.
    /// </summary>
    /// <remarks>
    /// The interval is read a day at a time: a day at one minute holds as many readings as five days at five minutes, and
    /// would speak for them. A change seldom falls at midnight, so a day beside a slower one takes the interval of that.
    /// </remarks>
    internal static double[] IntervalMinutes(
        IReadOnlyList<SensorGlucose> readings, IReadOnlyDictionary<Guid, double>? cadences = null)
    {
        cadences ??= NoneRegistered;
        var minutes = new double[readings.Count];
        foreach (var source in readings.Select((reading, i) => (Reading: reading, Index: i))
                     .GroupBy(r => (CanonicalGlucoseStream.StreamKey(r.Reading), r.Reading.DataSource, r.Reading.Device)))
        {
            double? registered = source.First().Reading.PatientDeviceId is { } id && cadences.TryGetValue(id, out var cadence)
                ? cadence
                : null;
            var whole = Intervals(source.Select(r => r.Reading));
            var days = source.GroupBy(r => r.Reading.Timestamp.Date)
                .Select(day => (Date: day.Key, Readings: day.ToList(), Intervals: Intervals(day.Select(r => r.Reading))))
                .ToList();
            var usual = registered ?? GlucoseCadence.UsualIntervalMinutes(days.Select(day => day.Intervals), whole);
            var sent = GlucoseCadence.SourceIntervalMinutes(whole, usual) ?? 0;
            var ofDay = days.ToDictionary(day => day.Date, day =>
                (registered is null ? GlucoseCadence.FasterIntervalMinutes(day.Intervals, usual) : null)
                ?? Math.Max(usual, GlucoseCadence.SourceIntervalMinutes(day.Intervals, usual) ?? sent));

            foreach (var day in days)
            {
                var slowest = Math.Max(ofDay[day.Date], Math.Max(
                    ofDay.GetValueOrDefault(day.Date.AddDays(-1)), ofDay.GetValueOrDefault(day.Date.AddDays(1))));
                foreach (var (_, index) in day.Readings)
                    minutes[index] = slowest;
            }
        }

        return minutes;

        static double[] Intervals(IEnumerable<SensorGlucose> series) =>
            GlucoseCadence.ReadingIntervals([.. series.OrderBy(reading => reading.Mills)]);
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
