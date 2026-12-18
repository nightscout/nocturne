namespace Nocturne.Connectors.Core.Models;

/// <summary>
///     Where a record stands in its source's own order, read from the legacy id it is stored under. It stays
///     the same when a time zone history edit changes the time the record is read at.
/// </summary>
/// <param name="Sequence">What <paramref name="At"/> counts in. Positions of two sequences do not compare.</param>
/// <param name="At">The position within the sequence.</param>
public readonly record struct SourcePosition(string Sequence, long At);
