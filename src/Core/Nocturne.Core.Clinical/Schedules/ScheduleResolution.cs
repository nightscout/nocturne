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
    /// <paramref name="fromMills"/>, read by <see cref="ScheduleShift.SecondOfDayAt"/> in
    /// <paramref name="zone"/> under <paramref name="timeshiftMs"/>, or <paramref name="untilMills"/> when
    /// none does before it. A boundary the clock skips falls where the gap ends, and one it repeats falls
    /// at both readings and where the clock steps back over it.
    /// </summary>
    public static long RangeEntryHoldsUntil(
        List<TargetRangeEntry> entries, long fromMills, long untilMills, TimeZoneInfo zone, long timeshiftMs)
    {
        const long day = TimeSpan.MillisecondsPerDay;
        const long minute = TimeSpan.MillisecondsPerMinute;

        // A lookup rounds to its nearest minute, so it reads a boundary half a minute before the clock
        // does: the scan runs on the clock, half a minute ahead of the instants it is given and gives.
        const long ahead = minute / 2;
        var end = untilMills + ahead;

        // Midnight as well: a time before every start reads the earliest entry.
        var starts = entries.Select(SecondsOf).Append(0)
            .Select(s => ScheduleShift.TakesEffectAtSecond(s, timeshiftMs) * 1000L)
            .Select(s => (s + minute - 1) / minute * minute)
            .Distinct().ToArray();
        TargetRangeEntry? EntryAt(long clock) =>
            FindRangeEntryAtTime(entries, ScheduleShift.SecondOfDayAt(clock - ahead, zone, timeshiftMs));

        var held = EntryAt(fromMills + ahead);
        for (var cursor = fromMills + ahead; cursor < end;)
        {
            var offset = OffsetMills(zone, cursor);
            var offsetEnds = OffsetHoldsUntil(zone, cursor, end);
            var local = ((cursor + offset) % day + day) % day;
            foreach (var at in starts.Select(start => cursor + (start - local + day) % day).Order())
            {
                if (at < offsetEnds && !ReferenceEquals(EntryAt(at), held))
                    return at - ahead;
            }

            if (offsetEnds < end && !ReferenceEquals(EntryAt(offsetEnds), held))
                return offsetEnds - ahead;
            cursor = offsetEnds;
        }

        return untilMills;
    }

    /// <summary>The first millisecond after <paramref name="fromMills"/> at another UTC offset, or <paramref name="untilMills"/>.</summary>
    private static long OffsetHoldsUntil(TimeZoneInfo zone, long fromMills, long untilMills)
    {
        var offset = OffsetMills(zone, fromMills);
        var same = fromMills;
        while (same < untilMills)
        {
            var probe = Math.Min(same + TimeSpan.MillisecondsPerHour, untilMills);
            if (OffsetMills(zone, probe) == offset)
            {
                same = probe;
                continue;
            }

            while (probe - same > 1)
            {
                var middle = same + (probe - same) / 2;
                if (OffsetMills(zone, middle) == offset)
                    same = middle;
                else
                    probe = middle;
            }
            return probe;
        }

        return untilMills;
    }

    private static long OffsetMills(TimeZoneInfo zone, long mills) =>
        (long)zone.GetUtcOffset(DateTimeOffset.FromUnixTimeMilliseconds(mills)).TotalMilliseconds;

    private static int SecondsOf(ScheduleEntry entry) => ScheduleEntryTime.SecondsOf(entry.TimeAsSeconds, entry.Time);

    private static int SecondsOf(TargetRangeEntry entry) => ScheduleEntryTime.SecondsOf(entry.TimeAsSeconds, entry.Time);
}
