using Nocturne.Core.Models.Timezones;

namespace Nocturne.Connectors.Tandem.EventParser;

/// <summary>How <see cref="TandemPumpClock"/> read an event's time.</summary>
public enum TandemClockReading
{
    /// <summary>In the zone: the newest stretch of the pump's log, after every clock change in it.</summary>
    Zone,

    /// <summary>At the offset the pump clock had, worked back from the clock changes logged after the event.</summary>
    ClockChange,

    /// <summary>In the zone, because the events after it in the pump's sequence were not fetched.</summary>
    ZoneBelowGap,
}

/// <summary>A set of the pump clock, by how far it moved the wall clock, or <c>null</c> when the event does not say.</summary>
public sealed record TandemClockChange(long SequenceGroup, uint SequenceNumber, string Name, TimeSpan? Shift);

/// <summary>An unbroken stretch of the pump's sequence numbers that was fetched.</summary>
public sealed record TandemSequenceRun(long SequenceGroup, uint First, uint Last);

/// <summary>
/// Reads each Tandem event with the offset the pump clock had when it logged it. The pump logs
/// every set of its clock (<c>LID_TIME_CHANGED</c>, <c>LID_DATE_CHANGED</c>) in its own sequence, and
/// the instant runs on through a set, so the stretch before a set had the offset of the stretch after
/// it less the set's shift. The newest stretch, after the last set, is read in the zone
/// (<see cref="TandemTimeResolver"/>), and each earlier one is worked back from it.
/// </summary>
/// <remarks>
/// <para>The newest stretch is the anchor, not the stretch after each set: a user sets a clock wrong as
/// well as right, and a stretch the pump logged ahead of time is put back only by the set that ended it.</para>
/// <para>Working back is only as good as the sets in hand, and an event that was not fetched may be one.
/// The pump numbers every event, so the reading never crosses a gap in the sequence: below one, the
/// newest stretch is read in the zone again. A set with no fetched event after it says nothing about any
/// event and is not used, nor is one whose shift cannot be read. Sequence numbers start again in a new
/// group, so each group is read on its own.</para>
/// <para>An event logged after a set is never dated before the set: in the hour a set back repeats,
/// the zone's later reading of a time it reads twice is used.</para>
/// </remarks>
public sealed class TandemPumpClock
{
    private const string TimeChanged = "LID_TIME_CHANGED";
    private const string DateChanged = "LID_DATE_CHANGED";

    private readonly TandemTimeResolver _zone;
    private readonly Dictionary<(long Group, uint Seq), Reading> _readings;

    private TandemPumpClock(
        TandemTimeResolver zone,
        Dictionary<(long, uint), Reading> readings,
        IReadOnlyList<TandemClockChange> changes,
        IReadOnlyList<TandemSequenceRun> runs)
    {
        _zone = zone;
        _readings = readings;
        Changes = changes;
        Runs = runs;
    }

    /// <summary>Every clock change logged in the events read, used or not.</summary>
    public IReadOnlyList<TandemClockChange> Changes { get; }

    /// <summary>The unbroken stretches of sequence numbers read, oldest first.</summary>
    public IReadOnlyList<TandemSequenceRun> Runs { get; }

    /// <summary>The zone the newest stretch is read in.</summary>
    public TandemTimeResolver Zone => _zone;

    /// <param name="zone">The zone the newest stretch of each run is read in.</param>
    /// <param name="events">The events read. Any clock change among them is used too.</param>
    /// <param name="clockChanges">The clock changes the pump-logs response returns apart from its events.</param>
    public static TandemPumpClock Of(
        TandemTimeResolver zone, IEnumerable<TandemPumpEvent> events, IEnumerable<TandemPumpEvent> clockChanges)
    {
        var logged = events.Concat(clockChanges)
            .DistinctBy(e => (e.SequenceGroup, e.SeqNum))
            .ToList();

        var changes = logged
            .Where(IsClockChange)
            .Select(e => new TandemClockChange(e.SequenceGroup, e.SeqNum, e.Name, ShiftOf(e)))
            .OrderBy(c => (c.SequenceGroup, c.SequenceNumber))
            .ToList();

        var readings = new Dictionary<(long, uint), Reading>();
        var runs = RunsOf(logged);
        for (var i = 0; i < runs.Count; i++)
            ReadRun(zone, runs[i], i == runs.Count - 1 ? TandemClockReading.Zone : TandemClockReading.ZoneBelowGap, readings);

        return new TandemPumpClock(
            zone,
            readings,
            changes,
            runs.Select(r => new TandemSequenceRun(r[0].SequenceGroup, r[0].SeqNum, r[^1].SeqNum)).ToList());
    }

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
                DateTime.SpecifyKind(wall - offset, DateTimeKind.Utc), (int)Math.Round(offset.TotalMinutes));

        var instant = _zone.Resolve(wall);
        return reading.NotBefore is { } floor && instant.Utc < floor ? _zone.ResolveLater(wall) : instant;
    }

    /// <summary>The UTC instant <paramref name="ev"/> was logged at.</summary>
    public DateTime ToUtc(TandemPumpEvent ev) => Resolve(ev).Utc;

    /// <summary>How <paramref name="ev"/>'s time is read; an event not read here is read in the zone.</summary>
    public TandemClockReading ReadingOf(TandemPumpEvent ev) =>
        _readings.TryGetValue((ev.SequenceGroup, ev.SeqNum), out var reading) ? reading.Kind : TandemClockReading.Zone;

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

    /// <summary>
    /// The events in runs of consecutive sequence numbers, each oldest first. A clock change whose shift
    /// cannot be read ends a run, as a gap does.
    /// </summary>
    private static List<List<TandemPumpEvent>> RunsOf(List<TandemPumpEvent> logged)
    {
        var runs = new List<List<TandemPumpEvent>>();
        List<TandemPumpEvent>? run = null;
        foreach (var ev in logged.OrderBy(e => (e.SequenceGroup, e.SeqNum)))
        {
            var unreadable = IsClockChange(ev) && ShiftOf(ev) is null;
            if (run is null || run[^1].SequenceGroup != ev.SequenceGroup || run[^1].SeqNum + 1 != ev.SeqNum
                || unreadable || (IsClockChange(run[^1]) && ShiftOf(run[^1]) is null))
                runs.Add(run = []);
            run.Add(ev);
        }

        return runs;
    }

    private static void ReadRun(
        TandemTimeResolver zone, List<TandemPumpEvent> run, TandemClockReading anchor,
        Dictionary<(long, uint), Reading> readings)
    {
        var end = run.Count;
        while (end > 0 && IsClockChange(run[end - 1]))
            end--;

        var anchorStart = end;
        while (anchorStart > 0 && !IsClockChange(run[anchorStart - 1]))
            anchorStart--;

        DateTime? floor = null;
        var offset = TimeSpan.Zero;
        if (anchorStart > 0)
        {
            var first = zone.ResolveLater(TandemTimeResolver.WallClock(run[anchorStart].RawTimestampSeconds));
            floor = first.Utc;
            offset = TandemTimeResolver.WallClock(run[anchorStart].RawTimestampSeconds) - first.Utc;
        }

        for (var i = anchorStart; i < end; i++)
            readings[(run[i].SequenceGroup, run[i].SeqNum)] = new Reading(anchor, null, floor);

        for (var i = anchorStart - 1; i >= 0; i--)
        {
            if (IsClockChange(run[i]))
                offset -= ShiftOf(run[i])!.Value;
            else
                readings[(run[i].SequenceGroup, run[i].SeqNum)] = new Reading(TandemClockReading.ClockChange, offset, null);
        }
    }

    /// <param name="Kind">How the event's time is read.</param>
    /// <param name="Offset">The fixed offset of a stretch worked back from a set, or <c>null</c> to read it in the zone.</param>
    /// <param name="NotBefore">The instant of the first event after the set the stretch follows, which no event of it precedes.</param>
    private readonly record struct Reading(TandemClockReading Kind, TimeSpan? Offset, DateTime? NotBefore);
}
