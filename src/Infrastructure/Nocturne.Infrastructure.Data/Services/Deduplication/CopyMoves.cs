namespace Nocturne.Infrastructure.Data.Services.Deduplication;

/// <summary>The records a write's linking or restore left hidden as copies, and the stored ones it made reads show.</summary>
internal readonly record struct CopyMoves(IReadOnlyCollection<Guid> Hidden, IReadOnlyCollection<Guid> Promoted)
{
    public static CopyMoves None { get; } = new([], []);

    /// <summary><see cref="Hidden"/> with <paramref name="copies"/>, whose flags were read before the moves.</summary>
    public IReadOnlyCollection<Guid> HiddenWith(IEnumerable<Guid> copies) => [.. Hidden.Union(copies.Except(Promoted))];
}
