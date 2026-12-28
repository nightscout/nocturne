namespace Nocturne.Core.Models.Timezones;

/// <summary>
/// Resolves a connector's "fake UTC" timestamps — local wall-clock stamped as if UTC — to true UTC,
/// using an ordered timezone timeline. For each timestamp it picks the timeline entry in effect at
/// that local instant and converts via <see cref="TimeZoneInfo"/>, so daylight saving is applied per
/// the zone's historical rules for that date and travel/relocation is honoured by successive entries.
/// </summary>
/// <remarks>
/// A fake-UTC value is matched in <b>local wall-clock</b> space (the same space the value and the
/// entries' <see cref="TimezoneTimelineEntry.EffectiveFrom"/> live in), so there is no chicken-and-egg
/// between "need the zone to get UTC" and "need the instant to pick the zone". A true UTC instant is
/// matched against each entry's start as an instant: its wall clock read in the zone in effect before
/// it, so the entry starts when the clocks of the place left first show that time.
///
/// When the timeline is empty, or a timestamp predates the earliest entry, the resolver falls back to
/// an optional legacy fixed offset (the connector's historical behaviour); with no offset it treats
/// the value as already-UTC. This keeps existing tenants from regressing before an origin entry is seeded.
/// </remarks>
/// <seealso cref="TimezoneTimelineEntry"/>
/// <seealso cref="Nocturne.Core.Models.TimeZoneHelper"/>
public sealed class TimezoneTimeline
{
    // Entries sorted by EffectiveFrom descending, so the first whose EffectiveFrom <= the
    // queried wall-clock is the one in effect.
    private readonly IReadOnlyList<TimezoneTimelineEntry> _entriesDesc;
    private readonly IReadOnlyList<DateTime> _startsUtcDesc;
    private readonly double? _fallbackOffsetHours;
    private readonly IReadOnlyList<DeviceClockSegment> _deviceClockSegments;
    private readonly IReadOnlySet<TimezoneTimelineEntry> _fallbackEntries;

    /// <summary>
    /// Creates a timeline resolver.
    /// </summary>
    /// <param name="entries">The timeline entries (any order).</param>
    /// <param name="fallbackOffsetHours">
    /// Legacy fixed offset (hours east of UTC) applied when no entry covers a timestamp. When null and
    /// no entry applies, the timestamp is treated as already-UTC.
    /// </param>
    /// <param name="deviceClockSegments">
    /// Derived device-clock deviations for the connector this resolver serves. A segment overrides the
    /// zone conversion only where the entry in effect is the machine-seeded origin (or there is none):
    /// an explicit user entry — a trip or move with a real <see cref="TimezoneTimelineEntry.EffectiveFrom"/>
    /// — always wins over derived evidence.
    /// </param>
    /// <param name="fallbackEntries">
    /// Zones nobody asserted for these times, used only for a time before the first of
    /// <paramref name="entries"/>. A device-clock segment overrides them whatever their start.
    /// </param>
    public TimezoneTimeline(
        IEnumerable<TimezoneTimelineEntry> entries,
        double? fallbackOffsetHours = null,
        IEnumerable<DeviceClockSegment>? deviceClockSegments = null,
        IEnumerable<TimezoneTimelineEntry>? fallbackEntries = null)
    {
        ArgumentNullException.ThrowIfNull(entries);

        var asserted = entries.Where(e => !string.IsNullOrWhiteSpace(e.Timezone)).ToList();
        var assertedFrom = asserted.Count > 0 ? asserted.Min(e => e.EffectiveFrom) : DateTime.MaxValue;
        _fallbackEntries = (fallbackEntries ?? [])
            .Where(e => !string.IsNullOrWhiteSpace(e.Timezone) && e.EffectiveFrom < assertedFrom)
            .ToHashSet<TimezoneTimelineEntry>(ReferenceEqualityComparer.Instance);
        _entriesDesc = asserted
            .Concat(_fallbackEntries)
            .OrderByDescending(e => e.EffectiveFrom)
            .ToList();
        _fallbackOffsetHours = fallbackOffsetHours;
        _startsUtcDesc = [.. _entriesDesc.Select((entry, i) => StartUtc(
            entry, i + 1 < _entriesDesc.Count ? TimeZoneHelper.GetTimeZoneInfoFromId(_entriesDesc[i + 1].Timezone) : null))];
        _deviceClockSegments = deviceClockSegments?.OrderBy(s => s.FromUtc).ToList() ?? [];
    }

    /// <summary>Whether the timeline has at least one usable entry.</summary>
    public bool HasEntries => _entriesDesc.Count > 0;

    /// <summary>
    /// Converts a fake-UTC timestamp (local wall-clock stamped as UTC) to true UTC.
    /// </summary>
    /// <param name="fakeUtc">
    /// The connector timestamp. Only its wall-clock components are used (the kind is ignored), since the
    /// value is the local clock reading dressed up as UTC.
    /// </param>
    /// <returns>The true UTC instant (<see cref="DateTimeKind.Utc"/>).</returns>
    public DateTime ToUtc(DateTime fakeUtc) => Resolve(fakeUtc).Utc;

    /// <summary>
    /// Returns the IANA/Windows timezone id in effect at the given local wall-clock instant, or null
    /// when no entry covers it (timeline empty or instant predates the earliest entry).
    /// </summary>
    public string? ZoneAt(DateTime fakeUtc) =>
        ResolveEntry(DateTime.SpecifyKind(fakeUtc, DateTimeKind.Unspecified))?.Timezone;

    /// <summary>
    /// Converts a true UTC instant to the local wall-clock in the zone in effect at that time.
    /// When no entry covers the instant, falls back to the fixed offset; with no offset the UTC
    /// value is returned unchanged.
    /// </summary>
    public DateTime ToLocal(DateTime utc)
    {
        var entry = ResolveEntryAtUtc(utc);
        if (DerivedMayOverride(entry))
        {
            foreach (var segment in _deviceClockSegments)
            {
                if (segment.Contains(utc))
                    return utc.AddMinutes(segment.OffsetMinutes);
            }
        }

        if (entry is null)
            return _fallbackOffsetHours is { } offset ? utc.AddHours(offset) : utc;

        var tz = TimeZoneHelper.GetTimeZoneInfoFromId(entry.Timezone);
        return TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), tz);
    }

    /// <summary>
    /// The offset (minutes east of UTC) the user-asserted timeline — entries plus legacy fallback,
    /// never derived segments — predicts at a real-UTC instant. This is the "expected" clock the
    /// device-clock detector measures deviations against, so it deliberately excludes the detector's
    /// own output.
    /// </summary>
    /// <remarks>
    /// A record's own offset comes from <see cref="Resolve"/>, never from here.
    /// </remarks>
    public int OffsetMinutesAtUtc(DateTime utc) => OffsetMinutesAtUtc(utc, null) ?? FallbackOffsetMinutes;

    /// <summary>
    /// The offset (minutes east of UTC) of the entry in effect at a real-UTC instant, or null when no
    /// entry is. The earliest entry's start is read in <paramref name="before"/>, the zone in effect
    /// before it, in place of the fallback offset.
    /// </summary>
    public int? OffsetMinutesAtUtc(DateTime utc, TimeZoneInfo? before)
    {
        if (ResolveEntryAtUtc(utc, before) is not { } entry)
            return null;

        var tz = TimeZoneHelper.GetTimeZoneInfoFromId(entry.Timezone);
        return (int)tz.GetUtcOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).TotalMinutes;
    }

    private int FallbackOffsetMinutes => _fallbackOffsetHours is { } fallback ? (int)Math.Round(fallback * 60) : 0;

    /// <summary>
    /// Converts a fake-UTC timestamp to true UTC and returns the offset it was converted at, from
    /// the one resolution <see cref="ToUtc"/> uses, so a record's <c>UtcOffset</c> is the offset its
    /// time was read with.
    /// </summary>
    /// <remarks>
    /// Where the zone skips a time clocks never showed, the offset is that of the instant returned,
    /// so adding it to that instant gives a time the zone did show.
    /// </remarks>
    public TimelineInstant Resolve(DateTime fakeUtc)
    {
        var wall = DateTime.SpecifyKind(fakeUtc, DateTimeKind.Unspecified);

        var entry = ResolveEntry(wall);
        if (DerivedSegmentForWall(wall, entry) is { } segment)
            return new TimelineInstant(DateTime.SpecifyKind(wall.AddMinutes(-segment.OffsetMinutes), DateTimeKind.Utc), segment.OffsetMinutes);

        if (entry is null)
        {
            var utc = _fallbackOffsetHours is { } offset ? wall.AddHours(-offset) : wall;
            return new TimelineInstant(DateTime.SpecifyKind(utc, DateTimeKind.Utc), FallbackOffsetMinutes);
        }

        var tz = TimeZoneHelper.GetTimeZoneInfoFromId(entry.Timezone);
        var zoned = TimeZoneHelper.LocalToUtc(wall, tz);
        return new TimelineInstant(zoned, (int)tz.GetUtcOffset(zoned).TotalMinutes);
    }

    /// <summary>
    /// The instant the clocks showed <paramref name="fakeUtc"/> for the second time, or null when they showed it once.
    /// <see cref="Resolve"/> gives the first time. A device clock or a fixed offset never repeats a time.
    /// </summary>
    public DateTime? SecondShowing(DateTime fakeUtc)
    {
        var wall = DateTime.SpecifyKind(fakeUtc, DateTimeKind.Unspecified);
        return ResolveEntry(wall) is { } entry && DerivedSegmentForWall(wall, entry) is null ? SecondShowingInZone(fakeUtc) : null;
    }

    /// <summary>
    /// <see cref="SecondShowing"/> by the zone alone, for a time that is not the device's: the clocks of the zone
    /// repeat an hour whatever a device clock did.
    /// </summary>
    public DateTime? SecondShowingInZone(DateTime fakeUtc)
    {
        var wall = DateTime.SpecifyKind(fakeUtc, DateTimeKind.Unspecified);
        if (ResolveEntry(wall) is not { } entry)
            return null;

        var tz = TimeZoneHelper.GetTimeZoneInfoFromId(entry.Timezone);
        return tz.IsAmbiguousTime(wall)
            ? DateTime.SpecifyKind(wall - tz.GetAmbiguousTimeOffsets(wall).Min(), DateTimeKind.Utc)
            : null;
    }

    /// <summary>
    /// Derived evidence may only override where the user has asserted nothing specific: no entry at
    /// all, the machine-seeded origin entry (which covers all history from the minimum instant), or a
    /// fallback entry.
    /// </summary>
    private bool DerivedMayOverride(TimezoneTimelineEntry? entry) =>
        entry is null || entry.EffectiveFrom == DateTime.MinValue || _fallbackEntries.Contains(entry);

    /// <summary>
    /// Finds the derived segment covering a fake-UTC wall clock, if any is allowed to apply. The
    /// segment spans real UTC, so the wall clock is tested via the segment's own offset: the
    /// conversion it implies must land inside the segment for the match to be self-consistent.
    /// </summary>
    private DeviceClockSegment? DerivedSegmentForWall(DateTime wall, TimezoneTimelineEntry? entry)
    {
        if (!DerivedMayOverride(entry))
            return null;

        foreach (var segment in _deviceClockSegments)
        {
            if (segment.Contains(wall.AddMinutes(-segment.OffsetMinutes)))
                return segment;
        }

        return null;
    }

    private TimezoneTimelineEntry? ResolveEntry(DateTime wallUnspecified)
    {
        // Entries are descending by EffectiveFrom, so the first one at or before the instant wins.
        foreach (var entry in _entriesDesc)
        {
            if (DateTime.SpecifyKind(entry.EffectiveFrom, DateTimeKind.Unspecified) <= wallUnspecified)
                return entry;
        }

        return null;
    }

    private TimezoneTimelineEntry? ResolveEntryAtUtc(DateTime utc, TimeZoneInfo? before = null)
    {
        for (var i = 0; i < _entriesDesc.Count; i++)
        {
            var start = before is not null && i == _entriesDesc.Count - 1 ? StartUtc(_entriesDesc[i], before) : _startsUtcDesc[i];
            if (start <= utc)
                return _entriesDesc[i];
        }

        return null;
    }

    /// <summary>
    /// The instant <paramref name="entry"/> starts: its wall clock read in <paramref name="before"/>, the
    /// zone in effect before it, or with the fallback offset when there is none. A wall clock that zone
    /// shows twice starts at its first showing, and one it skips at the end of the gap, as
    /// <see cref="TimeZoneHelper.LocalToUtc"/> reads them: the first instant that zone's clocks reach it.
    /// A start <see cref="DateTime"/> cannot hold is the end of its range it passes.
    /// </summary>
    private DateTime StartUtc(TimezoneTimelineEntry entry, TimeZoneInfo? before)
    {
        var wall = DateTime.SpecifyKind(entry.EffectiveFrom, DateTimeKind.Unspecified);
        if (wall == DateTime.MinValue)
            return DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);

        if (before is null)
            return Saturated(wall, TimeSpan.FromMinutes(FallbackOffsetMinutes));

        return wall - DateTime.MinValue < TimeSpan.FromDays(1) || DateTime.MaxValue - wall < TimeSpan.FromDays(1)
            ? Saturated(wall, before.GetUtcOffset(wall))
            : TimeZoneHelper.LocalToUtc(wall, before);
    }

    private static DateTime Saturated(DateTime wall, TimeSpan offset) =>
        new(Math.Clamp(wall.Ticks - offset.Ticks, DateTime.MinValue.Ticks, DateTime.MaxValue.Ticks), DateTimeKind.Utc);
}
