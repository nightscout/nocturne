using Nocturne.API.Services.Caching;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>The walk every glucose stream recompute job runs (<see cref="ISensorGlucoseRepository.RecomputeStreamsAsync"/>).</summary>
internal static class GlucoseStreamWalk
{
    /// <summary>
    /// Walks the tenant's history and clears the eHbA1c timelines, which read one stream, when a reading's stream
    /// decision changed or when the walk stopped part way, since the parts it finished are stored.
    /// </summary>
    /// <returns>The number of readings whose decision changed.</returns>
    public static async Task<int> RunAsync(JobRun run, bool stampPromoted, CancellationToken ct)
    {
        int? changed = null;
        try
        {
            changed = await run.Services.GetRequiredService<ISensorGlucoseRepository>().RecomputeStreamsAsync(stampPromoted, ct);
            return changed.Value;
        }
        finally
        {
            // A later walk finds nothing to change in what this one stored, so a cancelled job still clears.
            if (changed != 0)
                await run.Services.GetRequiredService<ITenantCache>().RemoveFamilyAsync(TenantCacheFamily.EHbA1c, CancellationToken.None);
        }
    }
}
