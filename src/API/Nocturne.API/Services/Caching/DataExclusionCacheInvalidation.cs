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
/// Uncancellable, as <see cref="LegacyReadCacheInvalidation"/> is: the write has committed. A created or deleted span clears
/// the eHbA1c years its own range covers; a span still open feeds every year from its start on, so it clears the whole
/// eHbA1c family. An updated span clears the whole family too, because a committed change carries no before-form of a span
/// moved within its category, so the years its old range covered cannot be named. A span moved out of the category is
/// among the deleted, in its old form.
/// </remarks>
public sealed class DataExclusionCacheInvalidation(ITenantCache cache)
{
    /// <summary>Under a year, so the eHbA1c years of consecutive steps meet and a long span clears every year it covers.</summary>
    private static readonly TimeSpan Step = TimeSpan.FromDays(300);

    /// <param name="created">The spans a write created.</param>
    /// <param name="updated">The spans a write changed.</param>
    /// <param name="deleted">The spans a write deleted, or left in the category's old form.</param>
    public async Task ClearForAsync(
        IEnumerable<StateSpan> created, IEnumerable<StateSpan> updated, IEnumerable<StateSpan> deleted)
    {
        var updatedExclusions = ExclusionsOf(updated);
        var ranged = ExclusionsOf(created).Concat(ExclusionsOf(deleted)).ToList();
        if (updatedExclusions.Count == 0 && ranged.Count == 0)
            return;

        var families = updatedExclusions.Count > 0 || ranged.Any(s => s.EndTimestamp is null)
            ? DataOverviewService.EHbA1cCacheFamilies([])
            : DataOverviewService.EHbA1cCacheFamilies([.. ranged.SelectMany(Times)]);
        foreach (var family in families.Prepend(TenantCacheFamily.Statistics))
            await cache.RemoveFamilyAsync(family, CancellationToken.None);
    }

    private static List<StateSpan> ExclusionsOf(IEnumerable<StateSpan> spans) =>
        [.. spans.Where(s => s.Category == StateSpanCategory.DataExclusion)];

    private static IEnumerable<DateTime> Times(StateSpan span)
    {
        var end = span.EndTimestamp!.Value;
        for (var at = span.StartTimestamp; at < end; at += Step)
            yield return at;
        yield return end;
    }
}
