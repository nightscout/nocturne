using Nocturne.Core.Contracts.Infrastructure;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Every <see cref="Interval"/>, merges an active tenant's duplicate canonical groups created since its
/// reconcile cursor (<see cref="IDuplicateReconciler.ReconcileNewLinksAsync(int, int, int?, CancellationToken)"/>),
/// then runs <see cref="IDuplicateReconciler.RepairStateSpanPrimariesAsync(CancellationToken)"/> and
/// <see cref="IDuplicateReconciler.PruneSingletonLinksAsync(int, int, CancellationToken)"/>.
/// </summary>
/// <remarks>
/// Both cursors are kept in <c>dedup_reconcile_state</c>, not in the ledger, so the run's
/// <see cref="JobCursor"/> stays empty. A tenant whose merge lock is held has its merges left to the
/// next run, which is not a failure. An inactive tenant's row is not claimed
/// (<see cref="SkipsInactiveTenants"/>). A failing run is retried after the scheduler's
/// backoff. A reconcile batch that fails <see cref="SkipBatchAfterFailures"/> passes in a row is
/// skipped, so one batch that always fails cannot stop the tenant's reconcile. The reconciler counts
/// those failures per batch, not the run's attempts, so a failed repair or prune never counts.
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Merges duplicate groups, moves a group's primary and sets is_duplicate (ReconcileNewLinksAsync, RepairStateSpanPrimariesAsync); it prunes singleton links. It changes no insulin, carbs, time, duration, rate or identity column of a record row.")]
internal sealed class DeduplicationReconciliationJob(ILogger<DeduplicationReconciliationJob> logger) : IScheduledJob
{
    internal const string JobName = "dedup-reconciliation";

    internal static readonly TimeSpan Interval = TimeSpan.FromMinutes(2);

    private const int BatchSize = 5000;
    private const int MaxBatchesPerRun = 4;
    private const int PruneBatchSize = 10_000;
    private const int MaxPruneBatchesPerRun = 10;

    internal const int SkipBatchAfterFailures = 3;

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public TimeSpan Spread => Interval;

    public bool SkipsInactiveTenants => true;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var dedup = run.Services.GetRequiredService<IDuplicateReconciler>();
        var result = await dedup.ReconcileNewLinksAsync(BatchSize, MaxBatchesPerRun, SkipBatchAfterFailures, ct);
        var repaired = await dedup.RepairStateSpanPrimariesAsync(ct);
        var pruned = await dedup.PruneSingletonLinksAsync(PruneBatchSize, MaxPruneBatchesPerRun, ct);

        logger.LogDebug(
            "Reconciled deduplication for tenant {TenantSlug}: {GroupsMerged} groups merged, {SpanPrimariesRepaired} state span primaries repaired, {LinksPruned} singleton links pruned",
            run.RequiredTenant.Slug, result.GroupsMerged, repaired, pruned);

        return JobOutcome.Resume(null, run.StartedAt + Interval);
    }
}
