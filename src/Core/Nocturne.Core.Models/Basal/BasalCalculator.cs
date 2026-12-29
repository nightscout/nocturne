using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models.Basal;

/// <summary>
/// Pure, deterministic calculations over the basal-rate timeline. No IO, no DI, no async, no clocks.
/// </summary>
/// <remarks>
/// Given a list of <see cref="ScheduleAssignment"/>s covering a query <see cref="BasalWindow"/>,
/// emits a sequence of <see cref="BasalSegment"/>s clipped to the window. Segments are emitted in
/// chronological order. Adjacent segments with identical effective rates are NOT coalesced —
/// callers that care about visual deduplication can post-process.
///
/// Closed-form integration (no time-step sampling): each segment is one schedule entry's tenure
/// within one local day at one UTC offset, inside one assignment's overlap with the window, so total cost is O(assignments × entries × days).
/// For typical inputs (1 assignment, 4 entries, 90 days) that's ~360 segments — bounded and tiny.
/// </remarks>
public static class BasalCalculator
{
    /// <summary>
    /// Walk the assignments, emit clipped segments in chronological order. Empty input or an invalid
    /// window yields no segments. Assignments that don't overlap the window are skipped, and an
    /// assignment with no entries yields none. Assignments must already be non-overlapping; the
    /// orchestrator is responsible for sub-dividing at profile-switch and schedule-version boundaries.
    /// </summary>
    public static IEnumerable<BasalSegment> BuildSegments(
        BasalWindow window,
        IReadOnlyList<ScheduleAssignment> assignments)
    {
        if (!window.IsValid || assignments.Count == 0)
            yield break;

        var sorted = assignments
            .Where(a => a.EndMills > window.StartMills && a.StartMills < window.EndMills)
            .OrderBy(a => a.StartMills)
            .ToList();

        foreach (var assignment in sorted)
        {
            var aStart = Math.Max(assignment.StartMills, window.StartMills);
            var aEnd = Math.Min(assignment.EndMills, window.EndMills);
            if (aEnd <= aStart) continue;

            foreach (var seg in BuildSegmentsForAssignment(aStart, aEnd, assignment))
                yield return seg;
        }
    }

    /// <summary>
    /// Emit segments for one assignment between <paramref name="fromMills"/> and <paramref name="toMills"/>.
    /// </summary>
    private static IEnumerable<BasalSegment> BuildSegmentsForAssignment(
        long fromMills,
        long toMills,
        ScheduleAssignment assignment)
    {
        if (assignment.Entries.Count == 0)
            yield break;

        var tz = ResolveTimeZone(assignment.TimeZoneId);
        // A stable sort: ScheduledRateAt picks between entries that start together by the order they are listed in.
        var entries = assignment.Entries
            .Select(e => (Seconds: ScheduleEntryTime.SecondsOf(e.TimeAsSeconds, e.Time), e.Value))
            .OrderBy(e => e.Seconds)
            .ToList();

        var segStart = fromMills;
        foreach (var boundary in Boundaries(fromMills, toMills, entries, tz, assignment.TimeshiftMs).Append(toMills))
        {
            // Read as a lookup at that time reads it, not from the entry that made the boundary: two
            // entries inside a spring-forward gap make one boundary, and midnight may have none.
            var scheduled = ScheduledRateAt(segStart, entries, tz, assignment.TimeshiftMs);
            yield return new BasalSegment(
                segStart, boundary, ScheduleShift.Basal(scheduled, assignment.Percentage), scheduled, assignment.ProfileName);
            segStart = boundary;
        }
    }

    /// <summary>
    /// The instants strictly inside (<paramref name="fromMills"/>, <paramref name="toMills"/>) a lookup can read
    /// another rate from, in order: where each entry takes effect; where the schedule's day starts, as its last entry
    /// gives way to its earliest there when none starts then; and each clock change. A start the clock repeats in
    /// autumn counts both times, and one it skips in spring falls at the clock change.
    /// </summary>
    private static IEnumerable<long> Boundaries(
        long fromMills,
        long toMills,
        List<(int Seconds, double Value)> entries,
        TimeZoneInfo tz,
        long timeshiftMs)
    {
        const long day = TimeSpan.MillisecondsPerDay;
        const long minute = TimeSpan.MillisecondsPerMinute;

        // A lookup rounds to its nearest minute, so it reads a start half a minute before the clock does: the walk
        // runs on the clock, half a minute ahead of the instants it is given and gives.
        const long ahead = minute / 2;
        var starts = entries.Select(e => e.Seconds).Append(0)
            .Select(s => ScheduleShift.TakesEffectAtSecond(s, timeshiftMs) * 1000L)
            .Select(s => (s + minute - 1) / minute * minute)
            .Distinct().ToList();
        var (from, to) = (fromMills + ahead, toMills + ahead);

        var boundaries = new List<long>();
        for (var cursor = from; cursor < to;)
        {
            var offset = TimeZoneHelper.OffsetMills(tz, cursor);
            var offsetEnds = TimeZoneHelper.OffsetHoldsUntil(tz, cursor, to);
            if (cursor > from)
                boundaries.Add(cursor - ahead);

            var local = cursor + offset;
            for (var midnight = local - (local % day + day) % day - offset; midnight < offsetEnds; midnight += day)
            {
                foreach (var start in starts)
                {
                    var boundary = midnight + start;
                    if (boundary > cursor && boundary < offsetEnds)
                        boundaries.Add(boundary - ahead);
                }
            }
            cursor = offsetEnds;
        }
        boundaries.Sort();
        for (var i = 0; i < boundaries.Count; i++)
        {
            if (i == 0 || boundaries[i] != boundaries[i - 1])
                yield return boundaries[i];
        }
    }

    /// <summary>
    /// What <see cref="ScheduleEntryTime.TryEntryAt"/> reads at <paramref name="atMills"/>, found in
    /// <paramref name="entries"/> sorted by start: a year of a schedule is read once per boundary.
    /// </summary>
    private static double ScheduledRateAt(
        long atMills, List<(int Seconds, double Value)> entries, TimeZoneInfo tz, long timeshiftMs)
    {
        var seconds = ScheduleShift.SecondOfDayAt(atMills, tz, timeshiftMs);
        int low = 0, high = entries.Count;
        while (low < high)
        {
            var mid = low + (high - low) / 2;
            if (entries[mid].Seconds <= seconds)
                low = mid + 1;
            else
                high = mid;
        }

        return entries[Math.Max(low - 1, 0)].Value;
    }

    private static TimeZoneInfo ResolveTimeZone(string? timezoneId)
    {
        if (string.IsNullOrEmpty(timezoneId)) return TimeZoneInfo.Utc;
        return TimeZoneHelper.GetTimeZoneInfoFromId(timezoneId);
    }
}
