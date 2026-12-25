using Nocturne.API.Services.Caching;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Deletes, once for each tenant, the meals that a writer limited to the last 24 hours stored a second time
/// (<see cref="IDoubledMealRepair"/>), so carbs and insulin count once.
/// </summary>
/// <remarks>
/// It waits for <see cref="RepairBatchCorrelationIdsJob"/>: until that has run, a correlation id can join one meal's carbs
/// to another's bolus. No client is sent the deletes as they happen; a v3 history client is told of them when it next asks.
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentDoseOrTimeLocally, "Deletes the second copy of a meal that a history-clamped writer stored twice: its carbs, and the bolus it brought. A copy that write-back sent stays in Nightscout, which goes on showing both meals. No identity column changes.")]
internal sealed class RepairDoubledMealsJob(ILogger<RepairDoubledMealsJob> logger) : IScheduledJob
{
    internal const string JobName = "repair-doubled-meals";

    private static readonly TimeSpan WaitForCorrelationIds = TimeSpan.FromMinutes(10);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public int MaxConcurrency => 1;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var tenantId = run.RequiredTenant.TenantId;
        if (await run.Services.GetRequiredService<IJobLedger>().IsPendingAsync(RepairBatchCorrelationIdsJob.JobName, tenantId, ct))
            return JobOutcome.Resume(null, run.StartedAt + WaitForCorrelationIds);

        var repair = run.Services.GetRequiredService<IDoubledMealRepair>();
        var (carbIntakes, boluses) = (0, 0);
        try
        {
            foreach (var moment in await repair.FindMomentsAsync(ct))
            {
                var deleted = await repair.RepairAsync(moment, ct);
                carbIntakes += deleted.CarbIntakes;
                boluses += deleted.Boluses;
            }
        }
        finally
        {
            // A run that was killed told no one of what it had deleted.
            if (carbIntakes > 0 || run.Attempts > 0)
            {
                await run.Services.GetRequiredService<IRecordChangePublisher>().PublishWrittenAsync([typeof(CarbIntake), typeof(Bolus)]);
                await run.Services.GetRequiredService<ITenantCache>().RemoveFamilyAsync(TenantCacheFamily.Statistics, CancellationToken.None);
            }
        }

        if (carbIntakes > 0)
            logger.LogInformation(
                "Deleted {CarbIntakes} carb intake(s) and {Boluses} bolus(es) of meals stored twice for tenant {TenantId}",
                carbIntakes, boluses, tenantId);
        return JobOutcome.Done;
    }
}
