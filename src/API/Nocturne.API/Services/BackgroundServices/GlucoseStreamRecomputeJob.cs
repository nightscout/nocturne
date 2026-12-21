using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Recomputes which stream every glucose bucket of a tenant's history shows
/// (<see cref="ISensorGlucoseRepository.RecomputeStreamsAsync"/>) once a day, which repairs whatever a
/// write path left out of date. The walks a person's action asks for are
/// <see cref="GlucoseStreamRequestedRecomputeJob"/>, and those a repair asks for
/// <see cref="GlucoseStreamRepairRecomputeJob"/>.
/// </summary>
/// <remarks>
/// A run walks the whole history and keeps no cursor: a crashed run starts again, and the walk writes
/// only readings still out of date. It moves the modified stamp of each reading it makes canonical, so a
/// modified-since reader is sent it, and pushes no realtime event. Readings it changes are logged at
/// Information. An inactive tenant's row is not claimed (<see cref="SkipsInactiveTenants"/>).
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets the secondary stream flag of sensor glucose readings (RecomputeStreamsAsync) when a device's priority moves or a delete or restore is wide. The reading, its time and its identity columns are untouched.")]
internal sealed class GlucoseStreamRecomputeJob(ILogger<GlucoseStreamRecomputeJob> logger) : IScheduledJob
{
    internal static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    public string Name => ISensorGlucoseRepository.RecomputeStreamsJob;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public TimeSpan Spread => Interval;

    public bool SkipsInactiveTenants => true;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var changed = await run.Services.GetRequiredService<ISensorGlucoseRepository>().RecomputeStreamsAsync(stampPromoted: true, ct);
        if (changed > 0)
            logger.LogInformation(
                "Recomputed the glucose streams of tenant {TenantSlug}: {Changed} readings changed",
                run.RequiredTenant.Slug, changed);

        return JobOutcome.Resume(null, run.StartedAt + Interval);
    }
}
