using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// The glucose stream walk a person's action asks for: a CGM device's place in the priority order
/// moved or edited, readings back-stamped to a device, or a delete or restore too wide to recompute
/// inline. It runs the walk of <see cref="GlucoseStreamRecomputeJob"/> and moves the modified stamp of
/// each reading it makes canonical, as an inline recompute does.
/// </summary>
/// <remarks>
/// Rows come only from requests. A request made while a run holds the row brings the row due again
/// when it finishes, so a device moved mid-walk is walked again. It pushes no realtime event. A
/// <see cref="GlucoseStreamRepairRecomputeJob"/> page that finds this job due or held stamps in its place, so
/// whichever walk reaches a bucket first delivers its newly canonical reading.
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets the secondary stream flag of sensor glucose readings and moves the modified stamp of each reading it makes canonical (RecomputeStreamsAsync). The reading, its time and its identity columns are untouched.")]
internal sealed class GlucoseStreamRequestedRecomputeJob : IScheduledJob
{
    public string Name => ISensorGlucoseRepository.RecomputeStreamsRequestedJob;

    public JobEnrolment Enrolment => JobEnrolment.OnRequest;

    public bool SkipsInactiveTenants => true;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        await run.Services.GetRequiredService<ISensorGlucoseRepository>().RecomputeStreamsAsync(stampPromoted: true, ct);
        return JobOutcome.Done;
    }
}
