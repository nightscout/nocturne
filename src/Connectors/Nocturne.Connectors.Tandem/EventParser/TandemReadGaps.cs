using Nocturne.Connectors.Tandem.Models;

namespace Nocturne.Connectors.Tandem.EventParser;

/// <summary>
/// Where a read of the pump's log is known to lack events: under the pump dates of a window that was not answered,
/// and at an event whose time cannot be read. A mapper that closes a span with the event after it asks here whether
/// that event is the one that ended it.
/// </summary>
/// <param name="unanswered">The windows that were not answered.</param>
/// <param name="untimed">The events read with no readable time, which no list of timed events holds.</param>
/// <param name="changes">The pump's clock changes, which take it to other dates and back.</param>
public sealed class TandemReadGaps(
    IReadOnlyList<TandemUnansweredWindow> unanswered, IReadOnlyList<TandemPumpEvent> untimed,
    IReadOnlyList<TandemClockChange> changes)
{
    /// <summary>A read that lacks nothing.</summary>
    public static readonly TandemReadGaps None = new([], [], []);

    /// <summary>
    /// Whether the pump can have logged an event of the kind of <paramref name="ev"/> after it and before
    /// <paramref name="next"/>, or after it at all when that is <c>null</c>, that the read does not hold a time of.
    /// </summary>
    public bool Follows(TandemPumpEvent ev, TandemPumpEvent? next)
    {
        var kind = TandemEventClasses.ForEvent(ev);
        if (untimed.Any(other => TandemEventClasses.ForEvent(other) == kind && Between(other.SequenceGroup, other.SeqNum)))
            return true;
        if (unanswered.Count == 0)
            return false;

        var from = PumpDate(ev);
        foreach (var change in changes
            .Where(change => change is { DatePrior: not null, DateAfter: not null } && Between(change.SequenceGroup, change.SequenceNumber))
            .OrderBy(change => (change.SequenceGroup, change.SequenceNumber)))
        {
            if (Crosses(from, change.DatePrior!.Value))
                return true;
            from = change.DateAfter!.Value;
        }

        return Crosses(from, next is null ? DateOnly.MaxValue : PumpDate(next));

        bool Between(long group, uint number) =>
            (group, number).CompareTo((ev.SequenceGroup, ev.SeqNum)) > 0
            && (next is null || (group, number).CompareTo((next.SequenceGroup, next.SeqNum)) < 0);
    }

    private bool Crosses(DateOnly a, DateOnly b)
    {
        var (first, last) = a <= b ? (a, b) : (b, a);
        return unanswered.Any(window =>
            DateOnly.FromDateTime(window.From) <= last && DateOnly.FromDateTime(window.Through) >= first);
    }

    private static DateOnly PumpDate(TandemPumpEvent ev) =>
        DateOnly.FromDateTime(TandemTimeResolver.WallClock(ev.RawTimestampSeconds));
}
