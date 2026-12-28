using System.Runtime.ExceptionServices;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.Monitoring;

/// <summary>
/// Syncs the managed alert rules of a tenant's trackers that do not match them
/// (<see cref="ITrackerAlertRuleSyncService.GetDefinitionsOutOfStepAsync"/>).
/// It also deletes the managed rules whose definition is gone, which no person can delete
/// (<see cref="ITrackerAlertRuleSyncService.GetDeletedDefinitionsWithRulesAsync"/>).
/// </summary>
/// <remarks>
/// A definition and its rules are saved together, so a daily pass only finds what a lost rule left, or a
/// save or delete from before that stopped halfway. A definition that fails is logged and the rest are
/// still handled; the run then fails with the first error, so the ledger retries it.
/// </remarks>
/// <seealso cref="TrackerAlertRuleSyncService"/>
[WriteBackEffect(WriteBackEffect.TouchesNoSentRow, "Writes only the alert rules of trackers. The guard reads the device events the tracker repository looks up as written, hence the declaration.")]
internal sealed class TrackerAlertRuleBackfillJob(ILogger<TrackerAlertRuleBackfillJob> logger) : IScheduledJob
{
    internal const string JobName = "tracker-alert-rule-backfill";

    internal static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var tenantId = run.RequiredTenant.TenantId;

        var sync = run.Services.GetRequiredService<ITrackerAlertRuleSyncService>();
        var definitionIds = await sync.GetDefinitionsOutOfStepAsync(ct);
        var failures = new List<Exception>();
        async Task ForEachAsync(IReadOnlyList<Guid> ids, Func<Guid, CancellationToken, Task> work)
        {
            foreach (var definitionId in ids)
            {
                try
                {
                    await work(definitionId, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failures.Add(ex);
                    logger.LogError(ex,
                        "Error backfilling managed alert rules for tracker definition {DefinitionId} on tenant {TenantId}",
                        definitionId, tenantId);
                }
            }
        }

        await ForEachAsync(definitionIds, sync.SyncDefinitionAsync);
        await ForEachAsync(await sync.GetDeletedDefinitionsWithRulesAsync(ct), sync.DeleteRulesForDefinitionAsync);

        if (failures.Count > 0)
            ExceptionDispatchInfo.Throw(failures[0]);

        if (definitionIds.Count > 0)
        {
            logger.LogInformation(
                "Backfilled managed alert rules for {Count} tracker definition(s) of tenant {TenantId}",
                definitionIds.Count, tenantId);
        }

        return JobOutcome.Resume(null, run.StartedAt + Interval);
    }
}
