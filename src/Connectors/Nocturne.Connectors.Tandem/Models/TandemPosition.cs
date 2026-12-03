using Nocturne.Connectors.Tandem.EventParser;

namespace Nocturne.Connectors.Tandem.Models;

/// <summary>
/// The newest pump event a run published, by the pump's own sequence, and the time it was stamped.
/// A run never starts after <see cref="At"/>, so a record stored with a clock that ran ahead cannot
/// carry the start past the pump's real history.
/// </summary>
public sealed record TandemPosition(long SequenceGroup, uint SequenceNumber, DateTime At)
{
    /// <summary>The vendor-state key a pump's position is kept under.</summary>
    public static string StateKey(string deviceAssignmentId) => $"position:{deviceAssignmentId}";

    /// <summary>The position of the highest-sequenced event in <paramref name="events"/>, or <c>null</c> when there is none.</summary>
    public static TandemPosition? Of(IEnumerable<TandemPumpEvent> events, TandemTimeResolver time) =>
        events.MaxBy(e => (e.SequenceGroup, e.SeqNum)) is { } newest
            ? new TandemPosition(newest.SequenceGroup, newest.SeqNum, time.ToUtc(newest.RawTimestampSeconds))
            : null;

    public bool IsAfter(TandemPosition? other) =>
        other is null || (SequenceGroup, SequenceNumber).CompareTo((other.SequenceGroup, other.SequenceNumber)) > 0;
}
