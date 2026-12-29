using System.Text.Json;
using System.Text.Json.Serialization;
using Nocturne.Connectors.Tandem.EventParser;
using Nocturne.Core.Models;

namespace Nocturne.Connectors.Tandem.Models;

/// <summary>
/// The newest pump event a run published, by the pump's own sequence, and the time it was stamped.
/// A run never starts after <see cref="At"/>, so a record stored with a clock that ran ahead cannot
/// carry the start past the pump's real history. <see cref="Running"/> holds the exercises still running in the
/// events the runs read, so the next run reads their starts again whether or not a row of them was stored.
/// <see cref="Unanswered"/> counts the runs in a row that left the window the position is held before
/// unanswered, and <see cref="NotBefore"/> is the day after a window given up: a run never starts before it.
/// </summary>
public sealed record TandemPosition(
    long SequenceGroup, uint SequenceNumber, DateTime At,
    [property: JsonConverter(typeof(TandemRunningExercisesConverter))] IReadOnlyList<TandemRunningExercise>? Running = null,
    TandemFailedSyncs? Unanswered = null,
    DateTime? NotBefore = null)
{
    /// <summary>The vendor-state key a pump's position is kept under.</summary>
    public static string StateKey(string deviceAssignmentId) => $"position:{deviceAssignmentId}";

    /// <summary>The position of the highest-sequenced event in <paramref name="events"/>, or <c>null</c> when there is none.</summary>
    public static TandemPosition? Of(
        IEnumerable<TandemPumpEvent> events, TandemPumpClock clock, IReadOnlyList<TandemRunningExercise>? running = null) =>
        events.MaxBy(e => (e.SequenceGroup, e.SeqNum)) is { } newest
            ? new TandemPosition(newest.SequenceGroup, newest.SeqNum, clock.ToUtc(newest), running)
            : null;

    /// <summary>
    /// The position an open-ended run stores when it has none and left a window unanswered: the newest event
    /// before the window (<paramref name="reached"/>) held no later than <paramref name="gap"/>, the window's
    /// start, or with no such event a position before every event that starts there. The next run starts at
    /// or before the gap, which the stored records alone would put it after.
    /// </summary>
    public static TandemPosition HeldAt(TandemPosition? reached, DateTime gap, IReadOnlyList<TandemRunningExercise>? running) =>
        reached is null
            ? new TandemPosition(0, 0, gap, running)
            : reached with { At = TimeBounds.Earlier(reached.At, gap) };

    /// <summary><paramref name="position"/>, or one before every event when there is none, leading the next run back to <paramref name="start"/>.</summary>
    public static TandemPosition HeldFrom(TandemPosition? position, DateTime start) =>
        position is null ? HeldAt(null, start, null) : position with { At = start };

    /// <summary>Overrides the record's equality, which compares the list-valued <c>Running</c> by reference; a null list equals an empty one.</summary>
    public bool Equals(TandemPosition? other) =>
        other is not null
        && SequenceGroup == other.SequenceGroup
        && SequenceNumber == other.SequenceNumber
        && At == other.At
        && (Running ?? []).SequenceEqual(other.Running ?? [])
        && Unanswered == other.Unanswered
        && NotBefore == other.NotBefore;

    /// <summary>Leaves <c>Running</c> out, so it agrees with <see cref="Equals(TandemPosition?)"/>.</summary>
    public override int GetHashCode() => HashCode.Combine(SequenceGroup, SequenceNumber, At);

    public bool IsAfter(TandemPosition? other) =>
        other is null || (SequenceGroup, SequenceNumber).CompareTo((other.SequenceGroup, other.SequenceNumber)) > 0;
}

/// <summary>An exercise a run read the start of and no end.</summary>
/// <param name="Id">The id it is stored under.</param>
/// <param name="Start">When it started.</param>
public sealed record TandemRunningExercise(string Id, DateTime Start);

/// <summary>
/// Reads the exercises a position holds, and the one a position stored before there could be more than one:
/// a single object is a list of one. Writes the list.
/// </summary>
internal sealed class TandemRunningExercisesConverter : JsonConverter<IReadOnlyList<TandemRunningExercise>>
{
    public override IReadOnlyList<TandemRunningExercise>? Read(
        ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        reader.TokenType == JsonTokenType.StartObject
            ? [JsonSerializer.Deserialize<TandemRunningExercise>(ref reader, options)!]
            : JsonSerializer.Deserialize<List<TandemRunningExercise>>(ref reader, options);

    public override void Write(
        Utf8JsonWriter writer, IReadOnlyList<TandemRunningExercise> value, JsonSerializerOptions options) =>
        JsonSerializer.Serialize(writer, value.ToList(), options);
}
