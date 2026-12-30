using Nocturne.Core.Models.Widget;

namespace Nocturne.Widget.Contracts.Live;

/// <summary>Builds the readings a chart draws from successive summaries.</summary>
public static class GlucoseHistory
{
    /// <summary>
    /// The readings of <paramref name="summary"/> that have a value, oldest first, in place of every shown reading in their range.
    /// </summary>
    /// <remarks>
    /// An older server sends the newest twelve readings per hour asked for, plus one, and never more. A sensor
    /// that reads each minute fills that in far less than <paramref name="hours"/>, so when the history holds
    /// exactly that many beside the current one, the shown readings from before its first one stay. They are for drawing only: a
    /// correction to one of them is not seen, so no number may be taken from them.
    /// </remarks>
    public static IReadOnlyList<V4GlucoseReading> Merge(
        IReadOnlyList<V4GlucoseReading> shown, V4SummaryResponse summary, int hours)
    {
        var fresh = summary.History.Where(r => r.Sgv > 0).ToList();
        if (summary.Current is { } current && fresh.All(r => r.Mills != current.Mills))
            fresh.Add(current);

        fresh.Sort((a, b) => a.Mills.CompareTo(b.Mills));
        if (fresh.Count == 0 || summary.History.Count != hours * 12)
            return fresh;

        var windowStart = summary.ServerMills - (hours * 60 * 60 * 1000L);
        return [.. shown.Where(r => r.Mills >= windowStart && r.Mills < fresh[0].Mills), .. fresh];
    }
}
