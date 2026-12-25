using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Analytics;

/// <summary>The spans of given categories as intervals.</summary>
internal static class StateSpanIntervals
{
    /// <summary>The spans of <paramref name="category"/> as intervals, one with no end
    /// ending at <paramref name="openEnd"/> or after its <see cref="StateSpanLongestRun"/>, whichever is first.</summary>
    internal static List<(StateSpan Span, MillsInterval Interval)> Of(
        Dictionary<StateSpanCategory, List<StateSpan>> spans, StateSpanCategory category, long openEnd) =>
        spans.TryGetValue(category, out var list)
            ? [.. list.Select(s => (s, new MillsInterval(s.StartMills, s.EndMills ?? Math.Min(s.LatestEndMills ?? openEnd, openEnd))))]
            : [];
}
