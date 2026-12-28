using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.V4;

/// <summary>
/// For a tenant whose batch decomposers wrote one correlation id across many source records: gives each
/// source record its own (<see cref="ICorrelationIdRepair"/>), so the meals view, meal-bolus statistics,
/// carb to bolus pairing, Linked Records and the devicestatus projection read each record alone.
/// </summary>
/// <remarks>
/// The migration that requests it makes a row due for every tenant, so it enrols no tenant itself. A tenant
/// with nothing to repair costs it one read of its record tables. A second run finds nothing to repair. A
/// shared id any of whose records a connector wrote is left alone, since a connector links a meal's halves
/// that way. A device status extras row that no status, or more than one, owns by timestamp stays where it is
/// and is counted in the log. Its reads are heavy, so one tenant runs at a time.
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Gives each source record that shared a batch correlation id its own, and moves the device status extras and sensor state reports that named it. correlation_id is a link between records: no insulin, carbs, time, duration or rate and no identity column.")]
internal sealed class RepairBatchCorrelationIdsJob(ILogger<RepairBatchCorrelationIdsJob> logger) : IScheduledJob
{
    /// <summary>The name the migration that requests the job writes into <c>job_ledger</c>.</summary>
    internal const string JobName = "repair-batch-correlation-ids";

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.OnRequest;

    public int MaxConcurrency => 1;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var result = await run.Services.GetRequiredService<ICorrelationIdRepair>().RepairAsync(ct);
        logger.LogInformation(
            "Gave {Records} source records of {Batches} shared correlation ids their own for tenant {TenantId}; "
            + "moved {Moved} extras rows and {Reports} sensor state reports, left {Orphans} extras rows with no owner and {Ambiguous} with several",
            result.SourceRecords, result.Batches, run.RequiredTenant.TenantId,
            result.ExtrasMoved, result.SensorStateReportsMoved, result.ExtrasWithoutOwner, result.ExtrasWithSeveralOwners);
        return JobOutcome.Done;
    }
}
