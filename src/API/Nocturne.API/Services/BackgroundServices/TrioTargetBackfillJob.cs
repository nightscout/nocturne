using Nocturne.Core.Contracts.Jobs;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Fills once per tenant the empty target of its stored Trio snapshots (<see cref="TrioTargetBackfill"/>),
/// <see cref="PagesPerRun"/> pages a run.
/// </summary>
/// <remarks>
/// The decomposer stores a snapshot with its target, so the job is done for a tenant once a run walks off the end of its
/// snapshots; until then each run resumes from the last row the previous one walked. An older version still serving after
/// that leaves the target empty on what it stores, and the job does not revisit those. One tenant is filled at a time per
/// process, so that the reads and writes stay small beside those of a serving site.
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets aps_snapshots.target_bg, where it was null, from the command the row stores. A served device status takes the target from that command, not from the column, so the upstream document is the same. sys_updated_at is left alone; no identity column.")]
internal sealed class TrioTargetBackfillJob(
    ILogger<TrioTargetBackfillJob> logger,
    int pageSize = TrioTargetBackfillJob.PageSize, int pagesPerRun = TrioTargetBackfillJob.PagesPerRun, TimeSpan? pause = null)
    : IScheduledJob
{
    internal const string JobName = "trio-target-backfill";

    /// <summary>Larger than <see cref="TenantSweepPaging.PageSize"/>, since most rows of a page are only read.</summary>
    internal const int PageSize = 2_000;

    internal const int PagesPerRun = 20;

    private readonly TimeSpan _pause = pause ?? TimeSpan.FromMilliseconds(100);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public int MaxConcurrency => 1;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var tenantId = run.RequiredTenant.TenantId;
        var after = run.Cursor is { At: { } at, Id: { } id } ? (at.UtcDateTime, id) : ((DateTime, Guid)?)null;

        ApsSnapshotWalk.Pass pass;
        await using (var db = await run.Services.GetRequiredService<INocturneDbContextFactory>().CreateAsync(ct))
        {
            pass = await TrioTargetBackfill.FillTenantAsync(db, tenantId, after, pagesPerRun, pageSize, _pause, _pause, ct);
        }

        if (pass.Changed > 0)
            logger.LogInformation("Filled the target of {Changed} Trio snapshot(s) for tenant {TenantId}", pass.Changed, tenantId);

        return pass.Next is { } next
            ? JobOutcome.Resume(new JobCursor(At: new DateTimeOffset(next.At, TimeSpan.Zero), Id: next.Id), run.StartedAt)
            : JobOutcome.Done;
    }
}
