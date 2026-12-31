using Nocturne.API.Services.Devices;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Gives a device its records and sensor sessions when the write that added or changed it could not
/// (<see cref="IPatientDeviceHistory.ExplainOverdueAsync"/>), whoever wrote it: a connector, a person or setup. Takes back
/// the sensor sessions of a deleted one.
/// </summary>
/// <remarks>
/// Rows come only from the writes. A run that leaves a device unfinished fails, so the scheduler tries again after a
/// growing wait and the failure shows among the failing jobs. One tenant at a time per process: a run can read every
/// record of a device.
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets the patient device link of records that have none (SetPatientDeviceIdsAsync), and writes and withdraws inferred sensor starts, rows of the sensor-session-inference source that are never sent. No insulin, carbs, time, duration, rate or identity column changes.")]
internal sealed class PatientDeviceHistoryJob : IScheduledJob
{
    public string Name => IPatientDeviceRepository.ExplainRequestedJob;

    public JobEnrolment Enrolment => JobEnrolment.OnRequest;

    public bool SkipsInactiveTenants => true;

    public int MaxConcurrency => 1;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct) =>
        await run.Services.GetRequiredService<IPatientDeviceHistory>().ExplainOverdueAsync(ct) is { } next
            ? JobOutcome.Resume(null, next)
            : JobOutcome.Done;
}
