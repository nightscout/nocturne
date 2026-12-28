using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.Treatments;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Removes a tenant's pump suspensions whose record was deleted, or given another type, before a delete and an edit took
/// back what the record did (<see cref="RemovedPumpEvents"/>), and works out their time again from the records left.
/// Which those are, <see cref="IStateSpanRepository.GetUnsupportedPumpSuspensionsAsync"/> says.
/// </summary>
/// <remarks>A run again finds only those the last one left, since the ones removed are no longer live.</remarks>
[WriteBackEffect(WriteBackEffect.TouchesNoSentRow, "Deletes and opens PumpMode suspensions only, a category neither a treatment nor an activity is stored as (StateSpanCategories.TreatmentSpans, ActivityStateSpanMapper.ActivityCategories), so write-back sends none of them.")]
internal sealed class RemoveUnsupportedPumpSuspensionsJob(
    ILogger<RemoveUnsupportedPumpSuspensionsJob> logger, int pageSize = RemoveUnsupportedPumpSuspensionsJob.PageSize) : PumpModeSpanRefoldJob
{
    internal const string JobName = "remove-unsupported-pump-suspensions";

    internal const int PageSize = 500;

    private static readonly string[] WaitsFor =
    [
        RefoldCutShortPumpModeSpansJob.JobName, RefoldCareLinkPumpClockSpansJob.JobName,
        RefoldOverlappingPumpSuspensionsJob.JobName, BackfillAapsPumpModesJob.JobName,
    ];

    public override string Name => JobName;

    public override async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        if (await PumpModeSpanRefold.WaitForAsync(run, WaitsFor, logger, ct) is { } wait)
            return wait;

        var store = run.Services.GetRequiredService<IStateSpanRepository>();
        var treatments = run.Services.GetRequiredService<ITreatmentService>();
        (DateTime Start, Guid Id)? after = null;
        var removed = 0;
        do
        {
            var page = await store.GetUnsupportedPumpSuspensionsAsync(after, pageSize, ct);
            if (page.Keys.Count > 0)
                removed += await treatments.RemovePumpSuspensionsAsync(page.Keys, ct);
            after = page.Last;
        }
        while (after is not null);

        if (removed > 0)
            logger.LogInformation(
                "Removed {Removed} pump suspension(s) with no record for tenant {TenantId}", removed, run.RequiredTenant.TenantId);
        return JobOutcome.Done;
    }
}
