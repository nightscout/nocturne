using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Analytics;

/// <summary>
/// The <see cref="StateSpanCategory.DataExclusion"/> time statistics leave out: over readings they hold in memory, the
/// counterpart of <c>CountedInStatistics</c>, and summed over a report period for the note that says so. An empty or
/// inverted span leaves out nothing.
/// </summary>
internal static class DataExclusionTime
{
    /// <summary>The DataExclusion spans over <paramref name="readings"/>' range, one still open running on.</summary>
    public static async Task<IntervalSet> ReadAsync(
        IStateSpanRepository spans, IReadOnlyCollection<SensorGlucose> readings, CancellationToken ct)
    {
        if (readings.Count == 0)
            return IntervalSet.Empty;

        var found = await spans.GetDataExclusionsAsync(
            readings.Min(r => r.Mills).ToUtcDateTime(), readings.Max(r => r.Mills).ToUtcDateTime(), ct);
        return IntervalSet.Of(found.Select(s => new MillsInterval(s.StartMills, s.EndMills ?? long.MaxValue)));
    }

    /// <summary>The time statistics leave out of [<paramref name="fromMills"/>, <paramref name="toMills"/>).</summary>
    public static async Task<ExcludedTimeSummary> SummariseAsync(
        IStateSpanRepository spans, long fromMills, long toMills, CancellationToken ct)
    {
        if (toMills <= fromMills)
            return new ExcludedTimeSummary();

        var found = await spans.GetDataExclusionsAsync(fromMills.ToUtcDateTime(), toMills.ToUtcDateTime(), ct);
        var excluded = IntervalSet.Of(found.Select(s => new MillsInterval(s.StartMills, s.EndMills ?? long.MaxValue)))
            .Intersect(IntervalSet.Of(fromMills, toMills));
        return new ExcludedTimeSummary
        {
            Minutes = ScaledRounding.Round(excluded.TotalMs / 60_000.0, 1),
            Periods = excluded.Intervals.Count,
        };
    }
}
