using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4.Repositories;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// The glucose stream walk a repair asks for: a one-time repair whose change to the readings is too wide
/// to recompute inline, or that changes the rule the streams follow. It runs the walk of
/// <see cref="GlucoseStreamRecomputeJob"/> and writes the flag only, so a modified-since reader is not
/// sent what it changes.
/// </summary>
/// <remarks>
/// Rows come only from requests. A page that finds a person's requested walk due or held stamps all the
/// same (<see cref="ISensorGlucoseRepository.RecomputeStreamsAsync"/>).
/// </remarks>
internal sealed class GlucoseStreamRepairRecomputeJob : IScheduledJob
{
    public string Name => ISensorGlucoseRepository.RecomputeStreamsRepairJob;

    public JobEnrolment Enrolment => JobEnrolment.OnRequest;

    public bool SkipsInactiveTenants => true;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        await run.Services.GetRequiredService<ISensorGlucoseRepository>().RecomputeStreamsAsync(stampPromoted: false, ct);
        return JobOutcome.Done;
    }
}
