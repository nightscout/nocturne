namespace Nocturne.Connectors.Core.Models;

/// <summary>
///     What a batch read of its source, in the source's own positions: from the first record to the last in
///     each sequence the batch holds. This holds only for a batch that is a complete read of its range; a batch
///     that may lack records from between its first and last says nothing of what is absent.
/// </summary>
/// <remarks>
///     A stored time does not say whether a record was read: after a time zone history edit a stored row keeps
///     the time of the old history and can lie among the times of records the source gave from elsewhere.
/// </remarks>
public sealed class SourceReadRange
{
    private readonly Func<string, SourcePosition?> _positionOf;
    private readonly Dictionary<string, (long First, long Last)> _read;

    /// <param name="legacyIds">The legacy ids of the batch.</param>
    /// <param name="positionOf">Reads the position a legacy id holds, or null when it holds none.</param>
    public SourceReadRange(IEnumerable<string> legacyIds, Func<string, SourcePosition?> positionOf)
    {
        _positionOf = positionOf;
        _read = legacyIds
            .Select(positionOf)
            .OfType<SourcePosition>()
            .GroupBy(position => position.Sequence, position => position.At)
            .ToDictionary(sequence => sequence.Key, sequence => (sequence.Min(), sequence.Max()));
    }

    /// <summary>
    ///     Whether the batch did not read the place <paramref name="legacyId"/> names, so its absence from the
    ///     batch says nothing. An id that holds no position is never left out: nothing tells where it stood.
    /// </summary>
    public bool LeftOut(string legacyId) =>
        _positionOf(legacyId) is { } position
        && !(_read.TryGetValue(position.Sequence, out var read) && position.At >= read.First && position.At <= read.Last);
}
