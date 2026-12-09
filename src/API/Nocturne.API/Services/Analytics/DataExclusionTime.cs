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
}
