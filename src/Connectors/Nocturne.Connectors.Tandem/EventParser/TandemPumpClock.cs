using Nocturne.Core.Models;
using Nocturne.Core.Models.Timezones;

namespace Nocturne.Connectors.Tandem.EventParser;

/// <summary>How <see cref="TandemPumpClock"/> read an event's time.</summary>
public enum TandemClockReading
{
    /// <summary>In the zone: the pump clock agreed with it within <see cref="DeviceClockSkew.Tolerance"/>.</summary>
    Zone,

    /// <summary>At the offset the pump clock had, worked back from the clock changes logged after the event.</summary>
    ClockChange,

    /// <summary>
    /// In the zone, because a clock change whose shift cannot be read, or the start of a later sequence
    /// group, lies between the event and the newest events.
    /// </summary>
    ZoneBelowBreak,
}

/// <summary>A set of the pump clock, as the pump logged it.</summary>
/// <param name="SequenceGroup">The sequence group of the set.</param>
/// <param name="SequenceNumber">The sequence number of the set.</param>
/// <param name="Name">The set's LID name.</param>
/// <param name="Shift">How far the set moved the wall clock, or <c>null</c> when the event does not say.</param>
/// <param name="PumpTime">The wall clock the set itself was logged at.</param>
/// <param name="DatePrior">The date a date set moved the clock from.</param>
/// <param name="DateAfter">The date a date set moved the clock to.</param>
/// <param name="TimePrior">The time of day a time set moved the clock from.</param>
/// <param name="TimeAfter">The time of day a time set moved the clock to.</param>
public sealed record TandemClockChange(
    long SequenceGroup,
    uint SequenceNumber,
    string Name,
    TimeSpan? Shift,
    DateTime PumpTime,
    DateOnly? DatePrior,
    DateOnly? DateAfter,
    TimeOnly? TimePrior,
    TimeOnly? TimeAfter);

/// <summary>The events read between two clock changes of one sequence group.</summary>
/// <param name="SequenceGroup">The sequence group.</param>
/// <param name="First">The first sequence number read.</param>
/// <param name="Last">The last sequence number read.</param>
/// <param name="Events">How many events were read.</param>
/// <param name="PumpFrom">The earliest wall clock among them.</param>
/// <param name="PumpTo">The latest wall clock among them.</param>
/// <param name="UtcFrom">The earliest instant they were read at.</param>
/// <param name="UtcTo">The latest instant they were read at.</param>
/// <param name="Ahead">
/// How far the pump clock ran ahead of the zone at the first event, or <c>null</c> where the stretch was
/// read in the zone.
/// </param>
/// <param name="AheadAtLast">
/// How far it ran ahead at the last event, which differs from <paramref name="Ahead"/> when the zone
/// changed its offset within the stretch.
/// </param>
public sealed record TandemClockStretch(
    long SequenceGroup,
    uint First,
    uint Last,
    int Events,
    DateTime PumpFrom,
    DateTime PumpTo,
    DateTime UtcFrom,
    DateTime UtcTo,
    TimeSpan? Ahead,
    TimeSpan? AheadAtLast);

/// <summary>
/// Reads each Tandem event with the offset the pump clock had when it logged it. The pump logs
/// every set of its clock (<c>LID_TIME_CHANGED</c>, <c>LID_DATE_CHANGED</c>) in its own sequence, and
/// the instant runs on through a set, so the stretch before a set had the offset of the stretch after
/// it less the set's shift. The newest stretch, after the last set, is read in the zone
/// (<see cref="TandemTimeResolver"/>), and each earlier one is worked back from it.
/// </summary>
/// <remarks>
/// <para>The newest stretch is the anchor, not the stretch after each set: a user sets a clock wrong as
/// well as right, and a stretch the pump logged ahead of time is put back only by the set that ended it.
/// A user who moves the clock for daylight saving the evening before the zone does has set it right
/// early: when the sets before the anchor moved the clock by what the zone moves it by within about a
/// day after them, the anchor holds the zone's offset after that move from the sets on. An event of it
/// is read at that offset while that reading falls within that day and the zone does not read it at
/// that offset itself; any other is read in the zone, so a later move of the zone is the zone's own,
/// whichever events are read with it.</para>
/// <para>The pump-logs API returns about two in five of the pump's sequence numbers, but its
/// <c>clockChanges</c> hold every set the pump ever logged, whatever dates are asked for (a read of
/// 2026 returns the sets made when the pump was first set up). So an event that was not read hides no
/// set, and the reading runs across gaps in the sequence. A set whose shift cannot be read breaks it,
/// so does a set the events hold that <c>clockChanges</c> do not, which shows the list is not whole, and
/// sequence numbers start again in a new group: below each, the newest stretch is read in the zone
/// again. A set with no event read after it says nothing about any event and is not used.</para>
/// <para>Every set by hand also corrects the seconds the clock drifted, which no zone holds. An event
/// whose worked-back offset is within <see cref="DeviceClockSkew.Tolerance"/> of the zone's is read in
/// the zone, so that drift moves nothing.</para>
/// <para>An event logged after a set is never dated before the set: in the hour a set back repeats,
/// the zone's later reading of a time it reads twice is used.</para>
/// </remarks>
public sealed class TandemPumpClock
{
    private const string TimeChanged = "LID_TIME_CHANGED";
    private const string DateChanged = "LID_DATE_CHANGED";

    /// <summary>The ids of the events that set the pump clock, the ones <see cref="Of"/> reads among the events.</summary>
    public static readonly IReadOnlySet<int> ClockChangeIds = TandemEventCatalog.Definitions.Values
        .Where(definition => definition.Name is TimeChanged or DateChanged)
        .Select(definition => definition.Id)
        .ToHashSet();

    private readonly TandemTimeResolver _zone;
    private readonly Dictionary<(long Group, uint Seq), Reading> _readings;

    private TandemPumpClock(
        TandemTimeResolver zone,
        Dictionary<(long, uint), Reading> readings,
        List<TandemPumpEvent> logged,
        HashSet<(long, uint)> unlisted)
    {
        _zone = zone;
        _readings = readings;
        Changes = [.. logged.Where(IsClockChange).Select(ChangeOf)];
        Unlisted = [.. Changes.Where(c => unlisted.Contains((c.SequenceGroup, c.SequenceNumber)))];
        Stretches = StretchesOf(logged);

        List<TandemClockChange> trailing = logged.LastOrDefault(e => !IsClockChange(e)) is { } newest
            ? [.. Changes.Where(c => c.Shift is not null && c.SequenceGroup == newest.SequenceGroup && c.SequenceNumber > newest.SeqNum)]
            : [];
        AfterNewest = trailing.Aggregate(TimeSpan.Zero, (total, c) => total + c.Shift!.Value).Duration() > DeviceClockSkew.Tolerance
            ? trailing
            : [];
    }

    /// <summary>Every clock change logged in the events read, used or not, oldest first.</summary>
    public IReadOnlyList<TandemClockChange> Changes { get; }

    /// <summary>The clock changes the events hold and the pump's <c>clockChanges</c> do not; the reading stops at each.</summary>
    public IReadOnlyList<TandemClockChange> Unlisted { get; }

    /// <summary>
    /// The readable clock changes logged after the newest event read, in its sequence group, when
    /// together they moved the clock by more than <see cref="DeviceClockSkew.Tolerance"/>; otherwise none.
    /// They moved the clock for the events before them by their sum, but with no event read after them,
    /// those events are read as if they had not been made.
    /// </summary>
    public IReadOnlyList<TandemClockChange> AfterNewest { get; }

    /// <summary>The events read between each two clock changes, oldest first, split where the way they are read changes.</summary>
    public IReadOnlyList<TandemClockStretch> Stretches { get; }

    /// <summary>The zone the newest stretch is read in.</summary>
    public TandemTimeResolver Zone => _zone;

    /// <param name="zone">The zone the newest stretch of each sequence group is read in.</param>
    /// <param name="events">The events read. Any clock change among them is used too.</param>
    /// <param name="clockChanges">The clock changes the pump-logs response returns apart from its events.</param>
    public static TandemPumpClock Of(
        TandemTimeResolver zone, IEnumerable<TandemPumpEvent> events, IEnumerable<TandemPumpEvent> clockChanges)
    {
        var read = events.ToList();
        var listed = clockChanges.ToList();
        var logged = read.Concat(listed)
            .DistinctBy(e => (e.SequenceGroup, e.SeqNum))
            .OrderBy(e => (e.SequenceGroup, e.SeqNum))
            .ToList();
        var unlisted = read.Where(IsClockChange).Select(e => (e.SequenceGroup, e.SeqNum))
            .Except(listed.Select(e => (e.SequenceGroup, e.SeqNum)))
            .ToHashSet();

        var readings = new Dictionary<(long, uint), Reading>();
        var spans = SpansOf(logged, unlisted);
        for (var i = 0; i < spans.Count; i++)
            ReadSpan(zone, spans[i], i == spans.Count - 1 ? TandemClockReading.Zone : TandemClockReading.ZoneBelowBreak, readings);

        return new TandemPumpClock(zone, readings, logged, unlisted);
    }

    /// <summary>
    /// The clock for a read of past days, which can end before a set that says how far off the clock was. <see cref="Of"/>
    /// uses no set that no event follows, so each sequence group is read back from its <see cref="SetHistory"/>, and in the
    /// zone when it has none.
    /// </summary>
    /// <inheritdoc cref="MisreadBeforeSet"/>
    public static TandemPumpClock OfPastDays(
        TandemTimeResolver zone, IReadOnlyCollection<TandemPumpEvent> events, IReadOnlyCollection<TandemPumpEvent> clockChanges,
        DateTime? first)
    {
        List<TandemPumpEvent> dating = [.. events];
        foreach (var group in events.Where(ev => !IsClockChange(ev)).GroupBy(ev => ev.SequenceGroup))
        {
            var newest = group.Max(ev => ev.SeqNum);
            // The nearest set, since each later one brings in the minutes of drift it corrected.
            if (SetHistory.From(zone, events, clockChanges, group.Key, set => set.SeqNum > newest, first).LastOrDefault() is not { } history)
                continue;

            dating.RemoveAll(ev => ev.SequenceGroup == group.Key && ev.SeqNum > history.Newest.SeqNum);
            dating.Add(new TandemPumpEvent
            {
                Id = 0,
                Name = "",
                Source = 0,
                SequenceGroup = group.Key,
                SeqNum = history.Newest.SeqNum + 1,
                RawTimestampSeconds = history.Newest.RawTimestampSeconds + (long)ShiftOf(history.Newest)!.Value.TotalSeconds,
            });
        }

        return Of(zone, dating, clockChanges);
    }

    /// <summary>
    /// The time a pump logged with its clock off the zone before a set at or after <paramref name="sequenceNumber"/>, which
    /// a read that did not know of the set took to be right. Null when there is no such set with an event after it, or the
    /// clock was right.
    /// </summary>
    /// <param name="zone">The zone the newest stretch is read in.</param>
    /// <param name="events">The events read.</param>
    /// <param name="clockChanges">The clock changes the pump-logs response returns apart from its events.</param>
    /// <param name="sequenceGroup">The sequence group of the newest event read before.</param>
    /// <param name="sequenceNumber">The sequence number of that event. It can be a set, which no event followed yet.</param>
    /// <param name="first">The pump's first event.</param>
    public static (DateTime Since, DateTime Until)? MisreadBeforeSet(
        TandemTimeResolver zone, IReadOnlyCollection<TandemPumpEvent> events, IReadOnlyCollection<TandemPumpEvent> clockChanges,
        long sequenceGroup, uint sequenceNumber, DateTime? first)
    {
        var newest = events.Where(ev => !IsClockChange(ev) && ev.SequenceGroup == sequenceGroup)
            .Select(ev => ev.SeqNum).DefaultIfEmpty().Max();
        if (SetHistory.From(
                zone, events, clockChanges, sequenceGroup, set => set.SeqNum >= sequenceNumber && set.SeqNum < newest, first)
            .FirstOrDefault() is not { } history)
            return null;

        // The sets just before one that no event followed were not used yet either.
        var last = history.Sets.Find(set => set.SeqNum == sequenceNumber);
        (DateTime Since, DateTime Until)? misread = null;
        foreach (var set in history.Sets.Where(set => set.SeqNum >= sequenceNumber || last?.At - set.At <= TimeSpan.FromDays(1)))
        {
            var since = set.At.AddTicks(-1);
            if (!history.IsOff(since))
                continue;
            while (since > history.Start && history.IsOff(since))
                since = since.AddDays(-1);
            misread = (misread is { } wrong ? TimeBounds.Earlier(wrong.Since, since) : since, set.At);
        }

        return misread;
    }

    /// <summary>
    /// The sets of one sequence group up to <see cref="Newest"/>, read back from the zone as it was after that one.
    /// </summary>
    /// <remarks>
    /// A set can put the clock right, or wrong: by mistake, or for a trip that the zone does not know of. Read back from a
    /// set that put it wrong, all the days the clock was right look wrong. So a set is only read back from when the clock,
    /// read so, agreed with the zone for most of the year before it.
    /// </remarks>
    private sealed record SetHistory(
        TandemTimeResolver Zone, TandemPumpEvent Newest, TimeSpan Offset, DateTime Start, List<KnownSet> Sets)
    {
        /// <summary>The history from each set that <paramref name="from"/> allows and that can be read back from, newest first.</summary>
        public static IEnumerable<SetHistory> From(
            TandemTimeResolver zone, IEnumerable<TandemPumpEvent> events, IEnumerable<TandemPumpEvent> clockChanges,
            long sequenceGroup, Func<TandemPumpEvent, bool> from, DateTime? first)
        {
            var sets = events.Where(IsClockChange).Concat(clockChanges)
                .Where(set => set.HasTime && set.SequenceGroup == sequenceGroup)
                .DistinctBy(set => set.SeqNum).OrderBy(set => set.SeqNum).ToList();
            for (var i = sets.Count - 1; i >= 0; i--)
                if (from(sets[i]) && ShiftOf(sets[i]) is not null && BackFrom(zone, sets, i, first) is { } history && history.AgreesMostly())
                    yield return history;
        }

        private static SetHistory BackFrom(TandemTimeResolver zone, List<TandemPumpEvent> sets, int newest, DateTime? first)
        {
            DateTime WallAfter(TandemPumpEvent set) =>
                TandemTimeResolver.WallClock(set.RawTimestampSeconds) + (ShiftOf(set) ?? TimeSpan.Zero);

            var wall = WallAfter(sets[newest]);
            var offset = wall - zone.ResolveLater(wall).Utc;
            var start = TimeBounds.Later((wall - offset).AddYears(-1), first);
            var found = new List<KnownSet>();
            var clock = offset;
            for (var i = newest; i >= 0; i--)
            {
                var at = WallAfter(sets[i]) - clock;
                if (at < start)
                    break;
                // Nothing says how far off the clock was before a set whose shift cannot be read.
                if (ShiftOf(sets[i]) is not { } shift)
                {
                    start = at;
                    break;
                }

                found.Insert(0, new KnownSet(sets[i].SeqNum, at, shift));
                clock -= shift;
            }

            return new SetHistory(zone, sets[newest], offset, start, found);
        }

        public bool IsOff(DateTime instant) => OffBy(instant) > DeviceClockSkew.Tolerance;

        private TimeSpan OffBy(DateTime instant) =>
            (Offset - Sets.Where(set => set.At > instant).Aggregate(TimeSpan.Zero, (total, set) => total + set.Shift)
                - Zone.OffsetAt(instant)).Duration();

        private bool AgreesMostly()
        {
            if (Sets.Count == 0)
                return false;

            var (off, days) = (0, 0);
            for (var at = Sets[^1].At.AddTicks(-1); at > Start; at = at.AddDays(-1))
            {
                // A clock whole days off is a wrong date, or a pump before it was set up, and says nothing about the zone.
                if (OffBy(at) >= TimeSpan.FromHours(20))
                    continue;
                days++;
                off += IsOff(at) ? 1 : 0;
            }
            return off * 2 < days;
        }
    }

    private sealed record KnownSet(uint SeqNum, DateTime At, TimeSpan Shift);

    /// <summary>The instant <paramref name="ev"/> was logged at, and the offset it was read with.</summary>
    public TimelineInstant Resolve(TandemPumpEvent ev) => Resolve(ev, ev.RawTimestampSeconds);

    /// <summary>
    /// The instant of a raw pump time <paramref name="ev"/> carries (such as a CGM reading's own time),
    /// read with the offset the pump clock had when it logged <paramref name="ev"/>.
    /// </summary>
    public TimelineInstant Resolve(TandemPumpEvent ev, long rawSeconds)
    {
        var wall = TandemTimeResolver.WallClock(rawSeconds);
        if (!_readings.TryGetValue((ev.SequenceGroup, ev.SeqNum), out var reading))
            return _zone.Resolve(wall);

        if (reading.Offset is { } offset)
            return new TimelineInstant(
                DateTime.SpecifyKind(wall - offset, DateTimeKind.Utc), (int)Math.Round(reading.Local.TotalMinutes));

        var instant = _zone.Resolve(wall);
        return reading.NotBefore is { } floor && instant.Utc < floor ? _zone.ResolveLater(wall) : instant;
    }

    /// <summary>The UTC instant <paramref name="ev"/> was logged at.</summary>
    public DateTime ToUtc(TandemPumpEvent ev) => Resolve(ev).Utc;

    /// <summary>How <paramref name="ev"/>'s time is read; an event not read here is read in the zone.</summary>
    public TandemClockReading ReadingOf(TandemPumpEvent ev) =>
        _readings.TryGetValue((ev.SequenceGroup, ev.SeqNum), out var reading) ? reading.Kind : TandemClockReading.Zone;

    /// <summary>The index in <see cref="Stretches"/> of the stretch that holds <paramref name="ev"/>, or -1 for an event not read here.</summary>
    public int StretchOf(TandemPumpEvent ev)
    {
        for (var i = 0; i < Stretches.Count; i++)
            if (Stretches[i].SequenceGroup == ev.SequenceGroup && Stretches[i].First <= ev.SeqNum && ev.SeqNum <= Stretches[i].Last)
                return i;
        return -1;
    }

    /// <summary>
    /// The pump dates of each stretch the pump logged with its date set wrong by whole days, for the
    /// real dates <paramref name="from"/> to <paramref name="to"/>. The pump-logs API is read by pump
    /// date, so such a stretch is not under its real dates.
    /// </summary>
    /// <remarks>
    /// A stretch runs from the date the set that opens it moved the clock to (<c>DateAfter</c>) to the
    /// date the next date set moved it from (<c>DatePrior</c>); its clock ran ahead by the sets after it.
    /// A day either side covers the zone's offset and the time sets between.
    /// </remarks>
    public IEnumerable<(DateOnly From, DateOnly To)> ShiftedPumpDates(DateOnly from, DateOnly to)
    {
        foreach (var group in Changes.GroupBy(c => c.SequenceGroup))
        {
            var changes = group.ToList();
            for (var i = 0; i < changes.Count; i++)
            {
                if (changes[i].DateAfter is not { } opened
                    || changes.Skip(i + 1).FirstOrDefault(c => c.DatePrior is not null) is not { DatePrior: { } closed })
                    continue;

                var later = changes.Skip(i + 1).ToList();
                if (later.Any(c => c.Shift is null))
                    continue;

                var ahead = (int)Math.Round(-later.Sum(c => c.Shift!.Value.TotalDays));
                if (ahead == 0)
                    continue;

                var first = Later(opened.AddDays(-1), from.AddDays(ahead - 1));
                var last = Earlier(closed.AddDays(1), to.AddDays(ahead + 1));
                if (first <= last)
                    yield return (first, last);
            }
        }

        static DateOnly Later(DateOnly a, DateOnly b) => a > b ? a : b;
        static DateOnly Earlier(DateOnly a, DateOnly b) => a < b ? a : b;
    }

    private static bool IsClockChange(TandemPumpEvent ev) => ev.Name is TimeChanged or DateChanged;

    /// <summary>How far the set moved the wall clock, or <c>null</c> when the event does not say.</summary>
    private static TimeSpan? ShiftOf(TandemPumpEvent ev) => ev.Name switch
    {
        TimeChanged when ev.Raw("TimeAfter") is { } after && ev.Raw("TimePrior") is { } prior =>
            TimeSpan.FromMilliseconds(after - prior),
        DateChanged when ev.Raw("DateAfter") is { } after && ev.Raw("DatePrior") is { } prior =>
            TimeSpan.FromDays(after - prior),
        _ => null,
    };

    private static TandemClockChange ChangeOf(TandemPumpEvent ev)
    {
        DateOnly? Date(string field) =>
            ev.Name == DateChanged && ev.Raw(field) is { } days ? DateOnly.FromDateTime(TandemTimeResolver.WallClock(days * 86_400)) : null;
        TimeOnly? Time(string field) =>
            ev.Name == TimeChanged && ev.Raw(field) is { } ms && ms is >= 0 and < 86_400_000
                ? TimeOnly.FromTimeSpan(TimeSpan.FromMilliseconds(ms))
                : null;

        return new TandemClockChange(
            ev.SequenceGroup, ev.SeqNum, ev.Name, ShiftOf(ev), TandemTimeResolver.WallClock(ev.RawTimestampSeconds),
            Date("DatePrior"), Date("DateAfter"), Time("TimePrior"), Time("TimeAfter"));
    }

    /// <summary>
    /// The events in spans read from one anchor, each oldest first: a new sequence group starts a span,
    /// and a clock change whose shift cannot be read, or one in <paramref name="unlisted"/>, stands alone
    /// between two.
    /// </summary>
    private static List<List<TandemPumpEvent>> SpansOf(List<TandemPumpEvent> logged, HashSet<(long, uint)> unlisted)
    {
        var spans = new List<List<TandemPumpEvent>>();
        List<TandemPumpEvent>? span = null;
        foreach (var ev in logged)
        {
            if (span is null || span[^1].SequenceGroup != ev.SequenceGroup || Breaks(ev) || Breaks(span[^1]))
                spans.Add(span = []);
            span.Add(ev);
        }

        return spans;

        bool Breaks(TandemPumpEvent ev) =>
            IsClockChange(ev) && (ShiftOf(ev) is null || unlisted.Contains((ev.SequenceGroup, ev.SeqNum)));
    }

    /// <summary>
    /// The offset after the move the zone makes within about a day after the last set before
    /// <paramref name="anchorStart"/>, and the end of that day, when the last set, or the last few,
    /// moved the clock by as much, the same way; otherwise <c>null</c>.
    /// </summary>
    /// <remarks>
    /// <para>Each set's time is read in the anchor's clock: its pump time moved by its own shift and
    /// every later one. A set is of the day when that time is within a day of the last set's, and the
    /// sets of the day are tried from the last back, the last alone, then with the one before it, and so
    /// on, so a clock fix earlier the same day, or a date slip set right, leaves the hour set to be
    /// found. The events read between the sets do not part them. That time, read in the zone, can be
    /// off by the move itself, so the day searched is widened by the shift tried either side.</para>
    /// <para>Sets of the day that add up to within <see cref="DeviceClockSkew.Tolerance"/> of nothing,
    /// those beyond it all made within an hour of each other, are a mistake undone, not the zone's move,
    /// whatever run of them matches it.</para>
    /// <para>A set of the zone's size made within the day before its move is taken for it even when the
    /// clock was that far wrong: one genuine set of an hour the evening before, or two genuine sets that
    /// add up to it. The dry run shows such a stretch as ahead of the zone by the move. A drift fix of
    /// more than the tolerance made after the hour set hides it. A real set of the zone's size the other
    /// way within that hour cancels it the same way. Drift fixes of the day that add up to more than the
    /// tolerance stop a mistake undone from adding up to nothing, so it is taken for the zone's move. A
    /// trip and a move of the zone in the same day are not matched.</para>
    /// </remarks>
    private static (TimeSpan Offset, DateTime Until)? MoveSetEarly(
        TandemTimeResolver zone, List<TandemPumpEvent> span, int anchorStart)
    {
        DateTime? last = null;
        DateTime? firstSet = null;
        DateTime? lastSet = null;
        (TimeSpan, DateTime)? moved = null;
        var shift = TimeSpan.Zero;
        for (var i = anchorStart - 1; i >= 0; i--)
        {
            if (!IsClockChange(span[i]))
                continue;

            var total = shift + ShiftOf(span[i])!.Value;
            var set = zone.Resolve(TandemTimeResolver.WallClock(span[i].RawTimestampSeconds) + total).Utc;
            last ??= set;
            if ((last.Value - set).Duration() > TimeSpan.FromDays(1))
                break;

            shift = total;
            if (ShiftOf(span[i])!.Value.Duration() > DeviceClockSkew.Tolerance)
            {
                lastSet ??= set;
                firstSet = set;
            }

            if (moved is not null)
                continue;

            var from = last.Value - shift.Duration();
            var until = from + TimeSpan.FromDays(1) + 2 * shift.Duration();
            var before = zone.OffsetAt(from);
            var after = zone.OffsetAt(until);
            if (before != after && (shift - (after - before)).Duration() <= DeviceClockSkew.Tolerance)
                moved = (after, until);
        }

        return shift.Duration() > DeviceClockSkew.Tolerance || lastSet - firstSet > TimeSpan.FromHours(1) ? moved : null;
    }

    private static void ReadSpan(
        TandemTimeResolver zone, List<TandemPumpEvent> span, TandemClockReading anchor,
        Dictionary<(long, uint), Reading> readings)
    {
        var end = span.Count;
        while (end > 0 && IsClockChange(span[end - 1]))
            end--;

        var anchorStart = end;
        while (anchorStart > 0 && !IsClockChange(span[anchorStart - 1]))
            anchorStart--;

        var early = MoveSetEarly(zone, span, anchorStart);
        var offset = early?.Offset ?? ZoneOffsetLater(TandemTimeResolver.WallClock(span[anchorStart].RawTimestampSeconds));
        DateTime? floor = null;
        for (var i = anchorStart; i < end; i++)
        {
            var key = (span[i].SequenceGroup, span[i].SeqNum);
            var wall = TandemTimeResolver.WallClock(span[i].RawTimestampSeconds);
            if (early is { } move && wall - move.Offset < move.Until && ZoneOffsetLater(wall) != move.Offset)
            {
                readings[key] = new Reading(TandemClockReading.ClockChange, move.Offset, null, move.Offset);
                continue;
            }

            if (anchorStart > 0)
                floor ??= zone.ResolveLater(wall).Utc;
            readings[key] = new Reading(anchor, null, floor, TimeSpan.Zero);
        }

        for (var i = anchorStart - 1; i >= 0; i--)
        {
            if (IsClockChange(span[i]))
            {
                offset -= ShiftOf(span[i])!.Value;
                continue;
            }

            var wall = TandemTimeResolver.WallClock(span[i].RawTimestampSeconds);
            var zoneOffset = wall - zone.Resolve(wall).Utc;
            var key = (span[i].SequenceGroup, span[i].SeqNum);
            if ((offset - zoneOffset).Duration() <= DeviceClockSkew.Tolerance)
            {
                readings[key] = new Reading(anchor, null, null, TimeSpan.Zero);
                continue;
            }

            var days = TimeSpan.FromDays(Math.Round((offset - zoneOffset).TotalDays));
            readings[key] = new Reading(TandemClockReading.ClockChange, offset, null, offset - days);
        }

        TimeSpan ZoneOffsetLater(DateTime wall) => wall - zone.ResolveLater(wall).Utc;
    }

    private List<TandemClockStretch> StretchesOf(List<TandemPumpEvent> logged)
    {
        var stretches = new List<TandemClockStretch>();
        var stretch = new List<TandemPumpEvent>();
        for (var i = 0; i <= logged.Count; i++)
        {
            if (i < logged.Count && !IsClockChange(logged[i])
                && (stretch.Count == 0
                    || (stretch[^1].SequenceGroup == logged[i].SequenceGroup && ReadingOf(stretch[^1]) == ReadingOf(logged[i]))))
            {
                stretch.Add(logged[i]);
                continue;
            }

            if (stretch.Count > 0)
                stretches.Add(StretchOf(stretch));
            stretch = i < logged.Count && !IsClockChange(logged[i]) ? [logged[i]] : [];
        }

        return stretches;
    }

    private TandemClockStretch StretchOf(List<TandemPumpEvent> events)
    {
        var walls = events.Select(e => TandemTimeResolver.WallClock(e.RawTimestampSeconds)).ToList();
        var instants = events.Select(ToUtc).ToList();
        return new TandemClockStretch(
            events[0].SequenceGroup, events[0].SeqNum, events[^1].SeqNum, events.Count,
            walls.Min(), walls.Max(), instants.Min(), instants.Max(), AheadOf(events[0]), AheadOf(events[^1]));
    }

    /// <summary>How far the pump clock ran ahead of the zone when it logged <paramref name="ev"/>, or <c>null</c> where it is read in the zone.</summary>
    private TimeSpan? AheadOf(TandemPumpEvent ev)
    {
        if (!_readings.TryGetValue((ev.SequenceGroup, ev.SeqNum), out var reading) || reading.Offset is not { } offset)
            return null;

        var local = ToUtc(ev) + reading.Local;
        return offset - (local - _zone.Resolve(local).Utc);
    }

    /// <param name="Kind">How the event's time is read.</param>
    /// <param name="Offset">The fixed offset of a stretch worked back from a set, or <c>null</c> to read it in the zone.</param>
    /// <param name="NotBefore">
    /// The instant no event of the stretch precedes: the later reading of the first event after the set it
    /// follows that is read in the zone.
    /// </param>
    /// <param name="Local">The UTC offset of the record: <paramref name="Offset"/> less the whole days the pump's date was wrong by.</param>
    private readonly record struct Reading(TandemClockReading Kind, TimeSpan? Offset, DateTime? NotBefore, TimeSpan Local);
}
