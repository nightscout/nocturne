namespace Nocturne.Infrastructure.Data.Services.Deduplication;

/// <summary>
/// The records a write's linking or restore left hidden as copies, the stored ones it made reads show, and the
/// inserted ones that joined a stored group (<see cref="Nocturne.Core.Contracts.Events.RecordTypeChange.Joined"/>).
/// </summary>
internal readonly record struct CopyMoves(
    IReadOnlyCollection<Guid> Hidden, IReadOnlyCollection<Guid> Promoted, IReadOnlyCollection<Guid> Joined)
{
    /// <summary>The stored glucose readings the linking made canonical.</summary>
    public IReadOnlyCollection<Guid> StreamPromoted { get; init; } = [];

    /// <inheritdoc cref="Nocturne.Core.Models.DeduplicationBatchResult.Separated"/>
    public IReadOnlyCollection<Guid> Separated { get; init; } = [];

    public static CopyMoves None { get; } = new([], [], []);

    /// <summary>These moves with those of <paramref name="later"/>, which decides about a record in both.</summary>
    public CopyMoves Then(CopyMoves later) => new(
        [.. Hidden.Except(later.Promoted).Union(later.Hidden)],
        [.. Promoted.Except(later.Hidden).Union(later.Promoted)],
        [.. Joined.Union(later.Joined)])
    {
        StreamPromoted = [.. StreamPromoted.Union(later.StreamPromoted)],
        Separated = [.. Separated.Union(later.Separated)],
    };

    /// <summary><see cref="Hidden"/> with <paramref name="copies"/>, whose flags were read before the moves.</summary>
    public IReadOnlyCollection<Guid> HiddenWith(IEnumerable<Guid> copies) => [.. Hidden.Union(copies.Except(Promoted))];
}
