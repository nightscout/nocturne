using Nocturne.Connectors.Tandem.EventParser;

namespace Nocturne.Connectors.Tandem.Models;

/// <summary>
/// The newest pump event a run published, by the pump's own sequence, and the time it was stamped.
/// A run never starts after <see cref="At"/>, so a record stored with a clock that ran ahead cannot
/// carry the start past the pump's real history. <see cref="Running"/> is the exercise still running in the
/// events the run read, so the next run reads its start again whether or not a row of it was stored.
/// </summary>
public sealed record TandemPosition(long SequenceGroup, uint SequenceNumber, DateTime At, TandemRunningExercise? Running = null)
{
    /// <summary>The vendor-state key a pump's position is kept under.</summary>
    public static string StateKey(string deviceAssignmentId) => $"position:{deviceAssignmentId}";

    /// <summary>The position of the highest-sequenced event in <paramref name="events"/>, or <c>null</c> when there is none.</summary>
    public static TandemPosition? Of(
        IEnumerable<TandemPumpEvent> events, TandemPumpClock clock, TandemRunningExercise? running = null) =>
        events.MaxBy(e => (e.SequenceGroup, e.SeqNum)) is { } newest
            ? new TandemPosition(newest.SequenceGroup, newest.SeqNum, clock.ToUtc(newest), running)
            : null;

    public bool IsAfter(TandemPosition? other) =>
        other is null || (SequenceGroup, SequenceNumber).CompareTo((other.SequenceGroup, other.SequenceNumber)) > 0;
}

/// <summary>An exercise a run read the start of and no end.</summary>
/// <param name="Id">The id it is stored under.</param>
/// <param name="Start">When it started.</param>
public sealed record TandemRunningExercise(string Id, DateTime Start);
