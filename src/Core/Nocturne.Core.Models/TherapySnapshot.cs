using System.Text;
using Nocturne.Core.Models.V4;

namespace Nocturne.Core.Models;

/// <summary>
/// Frozen, request-scoped snapshot of a tenant's therapy state for a single profile segment.
/// Captures DIA, the sensitivity and carb ratio schedules, CCP adjustment, and timezone so per-tick
/// chart-data computations can resolve sensitivity and carb ratio via in-memory lookup instead of
/// awaiting nested async calls per evaluation. The scheduled basal is not held here: every reader
/// takes it from <c>IBasalSegmentService</c>.
/// </summary>
/// <remarks>
/// <para>
/// The percentage and timeshift apply as <see cref="ScheduleShift"/> rules, as the per-instant
/// resolvers apply them.
/// </para>
/// <para>
/// Schedule entries are sorted once at construction so each lookup is a forward
/// scan with no allocation. A null entry list means "no schedule loaded for this
/// segment": sensitivity and the carb ratio are unknown.
/// </para>
/// <para>
/// CCP is conveyed via primitives (<see cref="CcpPercentage"/> nullable, <see cref="CcpTimeshiftMs"/> long).
/// A null <see cref="CcpPercentage"/> means no CCP active and scaling is skipped — matching the
/// <c>adjustment is null</c> branch in the legacy resolvers.
/// </para>
/// </remarks>
public sealed class TherapySnapshot
{
    private readonly IReadOnlyList<TimedValue>? _sensitivityEntries;
    private readonly IReadOnlyList<TimedValue>? _carbRatioEntries;

    public TherapySnapshot(
        double? dia,
        double? carbsPerHour,
        TimeZoneInfo? timezone,
        double? ccpPercentage,
        long ccpTimeshiftMs,
        IEnumerable<ScheduleEntry>? sensitivityEntries,
        IEnumerable<ScheduleEntry>? carbRatioEntries,
        bool takesNoInsulin = false
    )
    {
        Dia = dia;
        CarbsPerHour = carbsPerHour > 0 ? carbsPerHour : null;
        Timezone = timezone;
        CcpPercentage = ccpPercentage;
        CcpTimeshiftMs = ccpTimeshiftMs;
        _sensitivityEntries = Sorted(sensitivityEntries);
        _carbRatioEntries = Sorted(carbRatioEntries);
        TakesNoInsulin = takesNoInsulin;
    }

    private readonly record struct TimedValue(int Seconds, double Value);

    private static List<TimedValue>? Sorted(IEnumerable<ScheduleEntry>? entries) =>
        entries?
            .Select(e => new TimedValue(ScheduleEntryTime.SecondsOf(e.TimeAsSeconds, e.Time), e.Value))
            .OrderBy(e => e.Seconds)
            .ToList();

    /// <summary>Duration of Insulin Action (hours); null when nothing sets one.</summary>
    public double? Dia { get; }

    /// <summary>
    /// Carb absorption rate (g/hr), a profile-level constant with no schedule variation; null when
    /// nothing sets one. A value of 0 or less is not set.
    /// </summary>
    public double? CarbsPerHour { get; }

    /// <summary>
    /// The person takes no insulin, so carbs on board need no carb ratio. Only read where no carb ratio is set,
    /// and false where one is.
    /// </summary>
    public bool TakesNoInsulin { get; }

    /// <summary>Resolved IANA timezone for time-of-day lookup, or <c>null</c> for UTC.</summary>
    public TimeZoneInfo? Timezone { get; }

    /// <summary>
    /// CCP percentage (100 = neutral) as <c>CircadianAdjustment.Percentage</c> reads it, never at or below 0.
    /// <c>null</c> means no CCP is active for this segment.
    /// </summary>
    public double? CcpPercentage { get; }

    /// <summary>CCP time shift (ms). 0 when no shift, or no CCP.</summary>
    public long CcpTimeshiftMs { get; }

    /// <summary>
    /// Returns the active sensitivity (mg/dL per U) at the given time; null when no schedule sets one
    /// there. A value of 0 or less is not set.
    /// </summary>
    public double? FindSensitivityAt(long timeMills) =>
        _sensitivityEntries is not null
        && LookupAt(_sensitivityEntries, ScheduleSecondAt(timeMills)) is > 0 and var sensitivity
            ? ApplyInverseCcp(sensitivity)
            : null;

    /// <summary>
    /// Returns the active carb ratio (g/U) at the given time; null when no schedule sets one there.
    /// A value of 0 or less is not set.
    /// </summary>
    public double? CarbRatioAt(long timeMills) =>
        _carbRatioEntries is not null
        && LookupAt(_carbRatioEntries, ScheduleSecondAt(timeMills)) is > 0 and var ratio
            ? ApplyInverseCcp(ratio)
            : null;

    /// <summary>
    /// Appends everything a lookup on this snapshot reads to <paramref name="sb"/>, so two snapshots
    /// that append the same text answer every lookup alike.
    /// </summary>
    public void AppendFingerprint(StringBuilder sb)
    {
        sb.Append(Dia?.ToString() ?? "~").Append(':')
            .Append(CarbsPerHour?.ToString() ?? "~").Append(':')
            .Append(Timezone?.Id ?? "~").Append(':')
            .Append(CcpPercentage?.ToString() ?? "~").Append(':')
            .Append(CcpTimeshiftMs).Append(':')
            .Append(TakesNoInsulin);
        AppendEntries(sb, 's', _sensitivityEntries);
        AppendEntries(sb, 'c', _carbRatioEntries);
    }

    private static void AppendEntries(StringBuilder sb, char schedule, IReadOnlyList<TimedValue>? entries)
    {
        sb.Append('|').Append(schedule);
        if (entries is null)
        {
            sb.Append('~');
            return;
        }

        foreach (var entry in entries)
            sb.Append(entry.Seconds).Append('=').Append(entry.Value).Append(',');
    }

    /// <summary>The schedule second this snapshot's schedules are read at, at <paramref name="timeMills"/>.</summary>
    public int ScheduleSecondAt(long timeMills) =>
        ScheduleShift.SecondOfDayAt(timeMills, Timezone, CcpTimeshiftMs);

    private static double? LookupAt(IReadOnlyList<TimedValue> sortedEntries, int secondsFromMidnight)
    {
        return ScheduleEntryTime.TryEntryAt(sortedEntries, secondsFromMidnight, e => e.Seconds, out var entry)
            ? entry.Value
            : null;
    }

    private double ApplyInverseCcp(double value) =>
        CcpPercentage is { } pct ? ScheduleShift.Inverse(value, pct) : value;
}

/// <summary>
/// A contiguous time range over which a single <see cref="TherapySnapshot"/> applies.
/// </summary>
public sealed record TherapySegment(long StartMills, long EndMills, TherapySnapshot Snapshot)
{
    public bool Contains(long timeMills) => timeMills >= StartMills && timeMills < EndMills;
}

/// <summary>
/// Ordered list of <see cref="TherapySegment"/> covering a query window without overlap or gap.
/// Lookup cost is amortized O(1) when callers advance monotonically through time
/// (chart-data tick loop) via the sticky cursor.
/// </summary>
public sealed class TherapyTimeline
{
    private readonly IReadOnlyList<TherapySegment> _segments;
    private int _cursor;

    public TherapyTimeline(IReadOnlyList<TherapySegment> segments)
    {
        if (segments.Count == 0)
            throw new ArgumentException("Timeline must contain at least one segment", nameof(segments));
        _segments = segments;
        _cursor = 0;
    }

    public IReadOnlyList<TherapySegment> Segments => _segments;

    /// <summary>
    /// Returns the snapshot active at <paramref name="timeMills"/>.
    /// Advances the internal cursor when the caller queries forward in time.
    /// Falls back to a binary search over the segments if the query is not monotonic.
    /// </summary>
    public TherapySnapshot SnapshotAt(long timeMills)
    {
        // Sticky-cursor fast path
        while (_cursor < _segments.Count - 1 && timeMills >= _segments[_cursor + 1].StartMills)
            _cursor++;

        if (_segments[_cursor].Contains(timeMills))
            return _segments[_cursor].Snapshot;

        // Caller went backward: search, leaving the cursor for the common forward case.
        var lo = 0;
        var hi = _segments.Count - 1;
        while (lo < hi)
        {
            var mid = lo + (hi - lo + 1) / 2;
            if (_segments[mid].StartMills <= timeMills)
                lo = mid;
            else
                hi = mid - 1;
        }
        if (_segments[lo].Contains(timeMills))
            return _segments[lo].Snapshot;

        // Outside any segment — clamp to nearest. By contract callers query within
        // [first.StartMills, last.EndMills); we still return something sensible.
        return timeMills < _segments[0].StartMills
            ? _segments[0].Snapshot
            : _segments[^1].Snapshot;
    }
}
