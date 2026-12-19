using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Recomputes which stream every glucose bucket of a tenant's history shows
/// (<see cref="ISensorGlucoseRepository.RecomputeStreamsAsync"/>) once a day, which repairs whatever a
/// write path left out of date. The walks a person's action asks for are
/// <see cref="GlucoseStreamRequestedRecomputeJob"/>.
/// </summary>
/// <remarks>
/// A run walks the whole history and keeps no cursor: a crashed run starts again, and the walk writes
/// only readings still out of date. A request made while a run holds the row brings the row due again
/// when it finishes. This run writes the flag only: it is a repair, so it moves no reading's modified
/// stamp and a modified-since reader is not sent what it changes. The exception is a page that reads
/// the tenant's <see cref="GlucoseStreamRequestedRecomputeJob"/> as due or held: a person's change asked for
/// those flips to be stamped, so the page stamps what it makes canonical. Readings it changes are logged at
/// Information. An inactive tenant's row is not claimed (<see cref="SkipsInactiveTenants"/>).
/// </remarks>
internal sealed class GlucoseStreamRecomputeJob(ILogger<GlucoseStreamRecomputeJob> logger) : IScheduledJob
{
    internal static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    public string Name => ISensorGlucoseRepository.RecomputeStreamsJob;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public TimeSpan Spread => Interval;

    public bool SkipsInactiveTenants => true;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var changed = await run.Services.GetRequiredService<ISensorGlucoseRepository>().RecomputeStreamsAsync(stampPromoted: false, ct);
        if (changed > 0)
            logger.LogInformation(
                "Recomputed the glucose streams of tenant {TenantSlug}: {Changed} readings changed",
                run.Tenant.Slug, changed);

        return JobOutcome.Resume(null, run.StartedAt + Interval);
    }
}
