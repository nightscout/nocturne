using Nocturne.Core.Clinical.LoopAnalysis;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;

namespace Nocturne.API.Services.Analytics;

/// <summary>
/// The <see cref="StateSpanCategory.DataExclusion"/> time statistics leave out of readings they hold in memory,
/// the counterpart of <c>CountedInStatistics</c>.
/// </summary>
internal static class DataExclusionTime
{
    /// <summary>The DataExclusion spans over [<paramref name="from"/>, <paramref name="to"/>], one still open running on.</summary>
    public static async Task<IntervalSet> ReadAsync(
        IStateSpanRepository spans, DateTime from, DateTime to, CancellationToken ct)
    {
        var found = await spans.GetByCategories([StateSpanCategory.DataExclusion], from, to, ct);
        return IntervalSet.Of(ExerciseTimeReader.SpansOf(found, StateSpanCategory.DataExclusion, long.MaxValue).Select(s => s.Interval));
    }

    /// <summary><see cref="ReadAsync(IStateSpanRepository, DateTime, DateTime, CancellationToken)"/> over <paramref name="readings"/>' range.</summary>
    public static async Task<IntervalSet> ReadAsync(
        IStateSpanRepository spans, IReadOnlyCollection<SensorGlucose> readings, CancellationToken ct) =>
        readings.Count == 0
            ? IntervalSet.Empty
            : await ReadAsync(spans, readings.Min(r => r.Mills).ToUtcDateTime(), readings.Max(r => r.Mills).ToUtcDateTime(), ct);
}
