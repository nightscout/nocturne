using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Clinical.Schedules;

/// <summary>Resolves the active value of a time-of-day schedule by <see cref="ScheduleEntryTime.TryEntryAt{T}"/>.</summary>
public static class ScheduleResolution
{
    /// <summary>
    /// Finds the active value at a given time of day from a schedule of single-value entries.
    /// </summary>
    /// <returns>The active value, or null if the list is empty.</returns>
    public static double? FindValueAtTime(List<ScheduleEntry> entries, int secondsFromMidnight)
    {
        return ScheduleEntryTime.TryEntryAt(entries, secondsFromMidnight, SecondsOf, out var entry)
            ? entry.Value
            : null;
    }

    /// <summary>
    /// Finds the active target range entry at a given time of day from a schedule of range entries.
    /// </summary>
    /// <returns>The active entry, or null if the list is empty.</returns>
    public static TargetRangeEntry? FindRangeEntryAtTime(List<TargetRangeEntry> entries, int secondsFromMidnight)
    {
        return ScheduleEntryTime.TryEntryAt(entries, secondsFromMidnight, SecondsOf, out var entry)
            ? entry
            : null;
    }

    /// <summary>
    /// Finds the active target range at a given time of day from a schedule of range entries.
    /// </summary>
    /// <returns>The active (Low, High) range, or null if the list is empty.</returns>
    public static (double Low, double High)? FindRangeAtTime(
        List<TargetRangeEntry> entries,
        int secondsFromMidnight
    )
    {
        return FindRangeEntryAtTime(entries, secondsFromMidnight) is { } entry
            ? (entry.Low, entry.High)
            : null;
    }

    /// <summary>
    /// The first Unix millisecond after <paramref name="fromMills"/> at which
    /// <see cref="FindRangeEntryAtTime"/> gives another entry of <paramref name="entries"/> than at
    /// <paramref name="fromMills"/> by the wall clock in <paramref name="zone"/>, or
    /// <paramref name="untilMills"/> when none does before it. A boundary the clock skips falls where the
    /// gap ends, and one it repeats falls at both readings and where the clock steps back over it.
    /// </summary>
    public static long RangeEntryHoldsUntil(
        List<TargetRangeEntry> entries, long fromMills, long untilMills, TimeZoneInfo zone)
    {
        const long day = TimeSpan.MillisecondsPerDay;

        // Midnight as well: a time before every start reads the earliest entry.
        var starts = entries.Select(SecondsOf).Append(0).Distinct().Select(s => s * 1000L).ToArray();
        TargetRangeEntry? EntryAt(long mills) =>
            FindRangeEntryAtTime(entries, ScheduleEntryTime.SecondsOfDay(mills, zone));

        var held = EntryAt(fromMills);
        for (var cursor = fromMills; cursor < untilMills;)
        {
            var offset = TimeZoneHelper.OffsetMills(zone, cursor);
            var offsetEnds = TimeZoneHelper.OffsetHoldsUntil(zone, cursor, untilMills);
            var local = ((cursor + offset) % day + day) % day;
            foreach (var at in starts.Select(start => cursor + (start - local + day) % day).Order())
            {
                if (at < offsetEnds && !ReferenceEquals(EntryAt(at), held))
                    return at;
            }

            if (offsetEnds < untilMills && !ReferenceEquals(EntryAt(offsetEnds), held))
                return offsetEnds;
            cursor = offsetEnds;
        }

        return untilMills;
    }

    private static int SecondsOf(ScheduleEntry entry) => ScheduleEntryTime.SecondsOf(entry.TimeAsSeconds, entry.Time);

    private static int SecondsOf(TargetRangeEntry entry) => ScheduleEntryTime.SecondsOf(entry.TimeAsSeconds, entry.Time);
}
