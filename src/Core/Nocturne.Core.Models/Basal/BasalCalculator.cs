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
/// within one local day, inside one assignment's overlap with the window, so total cost is O(assignments × entries × days).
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
        var entries = assignment.Entries
            .Select(e => (Seconds: ScheduleEntryTime.SecondsOf(e.TimeAsSeconds, e.Time), e.Value))
            .ToList();

        var segStart = fromMills;
        foreach (var boundary in Boundaries(fromMills, toMills, entries, tz, assignment.TimeshiftMs).Append(toMills))
        {
            // Read as a lookup at that time reads it, not from the entry that made the boundary: two
            // entries inside a spring-forward gap make one boundary, and midnight may have none.
            var scheduled = ScheduledRateAt(segStart, entries, tz, assignment.TimeshiftMs);
            yield return new BasalSegment(
                segStart, boundary, scheduled * (assignment.Percentage / 100.0), scheduled, assignment.ProfileName);
            segStart = boundary;
        }
    }

    /// <summary>
    /// The instants strictly inside (<paramref name="fromMills"/>, <paramref name="toMills"/>) the rate can
    /// change, in order: each entry's start, and local midnight, where the day's last entry gives way to
    /// its earliest when none starts there. A start the clock repeats in autumn counts once, the first time.
    /// </summary>
    private static SortedSet<long> Boundaries(
        long fromMills,
        long toMills,
        List<(int Seconds, double Value)> entries,
        TimeZoneInfo tz,
        long timeshiftMs)
    {
        // Span one local day before fromMills and one after toMills to capture boundaries that
        // straddle midnight after timeshift.
        var firstLocalDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(fromMills.ToUtcDateTime(), tz)).AddDays(-1);
        var lastLocalDate = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(toMills.ToUtcDateTime(), tz)).AddDays(1);
        var starts = entries.Select(e => e.Seconds).Append(0).Distinct().ToList();

        var boundaries = new SortedSet<long>();
        for (var day = firstLocalDate; day <= lastLocalDate; day = day.AddDays(1))
        {
            foreach (var seconds in starts)
            {
                var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified).AddSeconds(seconds);
                var boundary = TimeZoneHelper.LocalToUtc(local, tz).ToMills() - timeshiftMs;
                if (boundary > fromMills && boundary < toMills)
                    boundaries.Add(boundary);
            }
        }
        return boundaries;
    }

    private static double ScheduledRateAt(
        long atMills, List<(int Seconds, double Value)> entries, TimeZoneInfo tz, long timeshiftMs)
    {
        ScheduleEntryTime.TryEntryAt(
            entries, ScheduleEntryTime.SecondsOfDay(atMills + timeshiftMs, tz), e => e.Seconds, out var entry);
        return entry.Value;
    }

    private static TimeZoneInfo ResolveTimeZone(string? timezoneId)
    {
        if (string.IsNullOrEmpty(timezoneId)) return TimeZoneInfo.Utc;
        return TimeZoneHelper.GetTimeZoneInfoFromId(timezoneId);
    }
}
