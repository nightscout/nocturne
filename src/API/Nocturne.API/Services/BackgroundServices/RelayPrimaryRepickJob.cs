using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Once per tenant, moves the primary of each stored duplicate group a relay connector's copy leads onto
/// the device's own copy (<see cref="IDuplicateReconciler.RepickRelayPrimariesAsync"/>), a slice at a
/// time: a slice that stops short is due again at once and resumes from where it stopped. A slice that
/// moved a group announces its types with no record (<see cref="RecordsChanged.Written"/>), which clears
/// their cached reads and reaches no client: a move changes no id and no field a client was served.
/// </summary>
/// <remarks>
/// A job that returns <see cref="JobOutcome.Done"/> never comes due again for its row, so a later change to
/// which copy leads a group is applied to stored groups by a new <see cref="JobName"/>. One slice at a time
/// per process: a slice walks a tenant's whole history of links.
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Moves the primary of each stored duplicate group a relay connector's copy leads onto the device's own copy (RepickRelayPrimariesAsync): is_duplicate and the group's primary. It changes no id and no field a client was served; no insulin, carbs, time, duration, rate or identity column.")]
internal sealed class RelayPrimaryRepickJob : IScheduledJob
{
    internal const string JobName = "duplicate-relay-primary-repick-v2";

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public int MaxConcurrency => 1;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var slice = await run.Services.GetRequiredService<IDuplicateReconciler>().RepickRelayPrimariesAsync(run.Cursor, ct);
        if (slice.MovedModels.Count > 0)
            await run.Services.GetRequiredService<IRecordChangePublisher>().PublishWrittenAsync(slice.MovedModels);

        return slice.Next is { } next ? JobOutcome.Resume(next, run.StartedAt) : JobOutcome.Done;
    }
}
