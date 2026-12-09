using Nocturne.API.Services.Analytics;
using Nocturne.Core.Models;

namespace Nocturne.API.Services.Caching;

/// <summary>
/// Clears the cached statistics a write of a <see cref="StateSpanCategory.DataExclusion"/> span changes: statistics leave
/// out the readings under one, so the <see cref="TenantCacheFamily.Statistics"/> family and the eHbA1c years its time
/// feeds (<see cref="DataOverviewService.EHbA1cCacheFamilies"/>) are stale once it is written, moved or deleted. A span of
/// another category changes no cached statistic and clears nothing.
/// </summary>
/// <remarks>
/// Uncancellable, as <see cref="LegacyReadCacheInvalidation"/> is: the write has committed. A span still open feeds every
/// year from its start on, so it clears the whole eHbA1c family.
/// </remarks>
public sealed class DataExclusionCacheInvalidation(ITenantCache cache, ILogger<DataExclusionCacheInvalidation> logger)
{
    /// <summary>Under a year, so the eHbA1c years of consecutive steps meet and a long span clears every year it covers.</summary>
    private static readonly TimeSpan Step = TimeSpan.FromDays(300);

    /// <param name="spans">The spans as written, and as they were before an update or a delete; nulls are skipped.</param>
    public async Task ClearForAsync(IEnumerable<StateSpan?> spans)
    {
        var exclusions = spans.OfType<StateSpan>().Where(s => s.Category == StateSpanCategory.DataExclusion).ToList();
        if (exclusions.Count == 0)
            return;

        var families = exclusions.Any(s => s.EndTimestamp is null)
            ? DataOverviewService.EHbA1cCacheFamilies([])
            : DataOverviewService.EHbA1cCacheFamilies([.. exclusions.SelectMany(Times)]);
        foreach (var family in families.Prepend(TenantCacheFamily.Statistics))
        {
            try
            {
                await cache.RemoveFamilyAsync(family, CancellationToken.None);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Failed to clear the {Family} cache after a data exclusion write", family);
            }
        }
    }

    private static IEnumerable<DateTime> Times(StateSpan span)
    {
        var end = span.EndTimestamp!.Value;
        for (var at = span.StartTimestamp; at < end; at += Step)
            yield return at;
        yield return end;
    }
}
