using Nocturne.Core.Models;

namespace Nocturne.Connectors.Core.Models;

/// <summary>A stretch of a source's history.</summary>
/// <param name="From">Where it starts, or null when it reaches back to the first record the source holds.</param>
/// <param name="To">Where it ends.</param>
public sealed record HistoryStretch(DateTime? From, DateTime To)
{
    /// <summary>The smallest stretch covering this and <paramref name="other"/>.</summary>
    public HistoryStretch Hull(HistoryStretch? other) =>
        other is null
            ? this
            : new(
                From is { } from && other.From is { } otherFrom ? TimeBounds.Earlier(from, otherFrom) : null,
                TimeBounds.Later(To, other.To));
}
