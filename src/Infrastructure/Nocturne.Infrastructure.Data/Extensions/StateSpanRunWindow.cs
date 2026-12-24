using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data.Entities;

namespace Nocturne.Infrastructure.Data.Extensions;

/// <summary><see cref="StateSpanLongestRun"/> as a filter of a query.</summary>
public static class StateSpanRunWindow
{
    private static readonly IReadOnlyList<(string Category, TimeSpan Longest)> Limited =
    [
        .. Enum.GetValues<StateSpanCategory>()
            .Where(category => StateSpanLongestRun.Of(category) is not null)
            .Select(category => (category.ToString(), StateSpanLongestRun.Of(category)!.Value)),
    ];

    /// <summary>
    /// Leaves out each span with no end whose longest run ended before <paramref name="at"/>, or at it where
    /// <paramref name="edges"/> leave out a span that ends at the window's start. A span with an end is always kept.
    /// </summary>
    public static IQueryable<StateSpanEntity> WhereCanRunAt(
        this IQueryable<StateSpanEntity> spans, DateTime at, OverlapEdges edges = OverlapEdges.Closed)
    {
        foreach (var (category, longest) in Limited)
        {
            if (at - DateTime.MinValue < longest)
                continue;
            var oldest = at - longest;
            spans = edges.HasFlag(OverlapEdges.EndAtFromExcluded)
                ? spans.Where(s => s.Category != category || s.EndTimestamp != null || s.StartTimestamp > oldest)
                : spans.Where(s => s.Category != category || s.EndTimestamp != null || s.StartTimestamp >= oldest);
        }

        return spans;
    }
}
