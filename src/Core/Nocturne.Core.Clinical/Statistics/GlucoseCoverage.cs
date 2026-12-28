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
    /// devices, and the readings of any other show it. A source that passes on fewer readings than the sensor takes
    /// (<see cref="GlucoseCadence.SourceIntervalMinutes"/>) has each of them stand for its own interval.
    /// </summary>
    /// <remarks>
    /// <para>
    /// The interval is read a day at a time: a day at one minute holds as many readings as five days at five minutes, and
    /// would speak for them. A change within a day is found by <see cref="GlucoseCadence.RaiseSlowerRuns"/>.
    /// </para>
    /// <para>
    /// A steady day shows its cadence (<see cref="GlucoseCadence.SteadyCadenceMinutes"/>). Any other day has that of the
    /// steady day whose cadence fits it (<see cref="GlucoseCadence.CanSplit"/>) and is nearest to its shortest intervals, or
    /// of the nearest date when it has too few readings to tell. Without one it has that of the whole series.
    /// </para>
    /// </remarks>
    internal static double[] IntervalMinutes(
        IReadOnlyList<SensorGlucose> readings, IReadOnlyDictionary<Guid, double>? cadences = null)
    {
        cadences ??= NoneRegistered;
        var minutes = new double[readings.Count];
        foreach (var source in readings.Select((reading, i) => (Reading: reading, Index: i))
                     .GroupBy(r => (CanonicalGlucoseStream.StreamKey(r.Reading), r.Reading.DataSource, r.Reading.Device)))
        {
            var ordered = source.OrderBy(r => r.Reading.Mills).ToList();
            var intervals = GlucoseCadence.ReadingIntervals(ordered.ConvertAll(r => r.Reading));
            double? registered = ordered[0].Reading.PatientDeviceId is { } id && cadences.TryGetValue(id, out var cadence)
                ? cadence
                : null;
            var days = ordered.GroupBy(r => r.Reading.Timestamp.Date).Select(day =>
            {
                var ofDay = GlucoseCadence.ReadingIntervals([.. day.Select(r => r.Reading)]);
                return (Date: day.Key, Count: day.Count(), Intervals: ofDay, Steady: registered ?? GlucoseCadence.SteadyCadenceMinutes(ofDay));
            }).ToList();
            var steady = days.Where(day => day.Steady is not null).Select(day => (day.Date, Cadence: day.Steady!.Value)).ToList();

            var sent = days.SelectMany(day =>
            {
                var sensor = day.Steady ?? Nearest(day.Date, day.Intervals);
                var ofSource = GlucoseCadence.SourceIntervalMinutes(day.Intervals, sensor)
                    ?? GlucoseCadence.SourceIntervalMinutes(intervals, sensor)
                    ?? 0;
                return Enumerable.Repeat(Math.Max(sensor, ofSource), day.Count);
            }).ToArray();
            GlucoseCadence.RaiseSlowerRuns(intervals, sent);
            for (var i = 0; i < ordered.Count; i++)
                minutes[ordered[i].Index] = sent[i];

            double Nearest(DateTime date, double[] ofDay)
            {
                if (GlucoseCadence.ShortestQuarterMinutes(ofDay) is not { } shortest)
                    return OrOfSeries(steady.OrderBy(day => (day.Date - date).Duration()));

                return OrOfSeries(steady.Where(day => GlucoseCadence.CanSplit(day.Cadence, ofDay))
                    .OrderBy(day => Math.Abs(Math.Log(day.Cadence / shortest))));
            }

            double OrOfSeries(IEnumerable<(DateTime Date, double Cadence)> nearest) =>
                nearest.Select(day => (double?)day.Cadence).FirstOrDefault() ?? GlucoseCadence.SeriesCadenceMinutes(intervals);
        }

        return minutes;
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
