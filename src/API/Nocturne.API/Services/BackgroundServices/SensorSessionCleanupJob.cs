using Nocturne.Core.Contracts.Jobs;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Withdraws, once per tenant, the inferred sensor starts that the deferral to a recorded session
/// event and the warm-up signature leave unwritten (<see cref="ISensorSessionInferenceService.CleanUpAsync"/>).
/// </summary>
/// <remarks>
/// A job that returns <see cref="JobOutcome.Done"/> never comes due again for its row, so a later
/// change to those rules is applied to stored starts by a new <see cref="JobName"/>. Every tenant's
/// first run is due within <see cref="Spread"/>, not at once, and an inactive tenant's row is not
/// claimed (<see cref="SkipsInactiveTenants"/>), as <see cref="DeduplicationReconciliationJob"/>, whose scan of a
/// tenant's whole record history this job's shares, has it.
/// </remarks>
[WriteBackEffect(WriteBackEffect.TouchesNoSentRow, "Withdraws only inferred sensor starts in device_events, rows of the sensor-session-inference source that the inference service wrote itself (CleanUpAsync selects them by that source); an inferred start is the system's own write, never a person's, so none was sent, and a recorded session event of another source is not touched.")]
internal sealed class SensorSessionCleanupJob(ILogger<SensorSessionCleanupJob> logger) : IScheduledJob
{
    internal const string JobName = "sensor-session-inference-cleanup";

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public TimeSpan Spread => TimeSpan.FromHours(1);

    public bool SkipsInactiveTenants => true;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var withdrawn = await run.Services.GetRequiredService<ISensorSessionInferenceService>().CleanUpAsync(ct);

        logger.LogInformation(
            "Withdrew {NearRecorded} inferred sensor start(s) beside a recorded one and {OnlyGap} resting on a gap alone for tenant {TenantId}",
            withdrawn.NearRecorded, withdrawn.OnlyGap, run.RequiredTenant.TenantId);

        return JobOutcome.Done;
    }
}
