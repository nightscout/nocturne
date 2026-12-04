using Nocturne.Core.Clinical.Statistics;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Wrapped;

/// <summary>How the person came back from lows, over the episodes <see cref="GlucoseEpisodes"/> finds.</summary>
internal static class GlucoseRecoveryFacts
{
    internal const int MinLows = 5;

    internal const int MaxListed = 400;

    /// <summary>
    /// The reading back in range must follow the low's last reading within the slowest CGM
    /// cadence; a low that ends in a longer gap has no known recovery and is left out of the
    /// minutes, though it still counts as a low.
    /// </summary>
    internal const long MaxRecoveryGapMillis = 15 * 60_000;

    internal static ComingBackFact? ComingBack(GlucoseYearGrid grid, IReadOnlyList<SensorGlucose> readings)
    {
        var start = grid.StartMillis;
        var end = grid.DayStartMillis[grid.DayCount];
        var episodes = GlucoseEpisodes.Find(
            readings.Where(r => r.Mills >= start && r.Mills < end),
            new GlycemicThresholds());

        var lows = 0;
        var recoveries = new List<int>();
        foreach (var episode in episodes)
        {
            if (!episode.BelowRange)
                continue;
            lows++;

            var startMillis = GlucoseYearGrid.UnixMillis(episode.StartAt);
            var endMillis = GlucoseYearGrid.UnixMillis(episode.EndAt);
            var lastLow = -1;
            for (var i = grid.FirstReadingAtOrAfter(startMillis); i < grid.Count && grid.Mills[i] < endMillis; i++)
            {
                if (grid.Mgdl[i] < GlucoseYearGrid.LowMgdl)
                    lastLow = i;
            }

            var back = lastLow + 1;
            if (lastLow < 0
                || back >= grid.Count
                || grid.Mgdl[back] < GlucoseYearGrid.LowMgdl
                || grid.Mills[back] - grid.Mills[lastLow] > MaxRecoveryGapMillis)
            {
                continue;
            }

            recoveries.Add((int)Math.Round((grid.Mills[back] - startMillis) / 60_000.0, MidpointRounding.AwayFromZero));
        }

        if (lows < MinLows || recoveries.Count == 0)
            return null;

        var median = WrappedMath.Median(recoveries.Select(minutes => (double)minutes).ToList());
        return new ComingBackFact(
            lows,
            (int)Math.Round(median, MidpointRounding.AwayFromZero),
            SeededPick.Spread(recoveries, MaxListed));
    }
}
