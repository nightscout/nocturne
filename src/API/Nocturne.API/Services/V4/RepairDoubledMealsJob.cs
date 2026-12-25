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
/// <remarks>No client is sent the deletes as they happen; a v3 history client is told of them when it next asks.</remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentDoseOrTimeLocally, "Deletes the second copy of a meal that a history-clamped writer stored twice: its carbs, and the bolus it brought. A copy that write-back sent stays in Nightscout, which goes on showing both meals. No identity column changes.")]
internal sealed class RepairDoubledMealsJob(ILogger<RepairDoubledMealsJob> logger) : IScheduledJob
{
    internal const string JobName = "repair-doubled-meals";

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public int MaxConcurrency => 1;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var result = await run.Services.GetRequiredService<IDoubledMealRepair>().RepairAsync(ct);
        if (result.CarbIntakes == 0)
            return JobOutcome.Done;

        await run.Services.GetRequiredService<IRecordChangePublisher>().PublishWrittenAsync([typeof(CarbIntake), typeof(Bolus)]);
        await run.Services.GetRequiredService<ITenantCache>().RemoveFamilyAsync(TenantCacheFamily.Statistics, ct);
        logger.LogInformation(
            "Deleted {CarbIntakes} carb intake(s) and {Boluses} bolus(es) of meals stored twice for tenant {TenantId}",
            result.CarbIntakes, result.Boluses, run.RequiredTenant.TenantId);
        return JobOutcome.Done;
    }
}
