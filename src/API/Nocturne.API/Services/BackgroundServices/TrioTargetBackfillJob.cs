using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Fills the empty target of each tenant's stored Trio snapshots (<see cref="TrioTargetBackfill"/>). The decomposer stores
/// a snapshot with its target; a version from before that leaves it empty.
/// </summary>
[WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets aps_snapshots.target_bg, where it was null, from the command the row stores. A served device status takes the target from that command, not from the column, so the upstream document is the same. sys_updated_at is left alone; no identity column.")]
internal sealed class TrioTargetBackfillJob(
    ILogger<TrioTargetBackfillJob> logger,
    int pageSize = TrioTargetBackfillJob.PageSize, int pagesPerRun = TrioTargetBackfillJob.PagesPerRun, TimeSpan? pause = null)
    : StandingBackfillJob<TableWalkStep>(pagesPerRun, pause ?? TimeSpan.FromMilliseconds(100))
{
    internal const string JobName = "trio-target-backfill-v2";

    /// <summary>Larger than <see cref="TenantSweepPaging.PageSize"/>, since most rows of a page are only read.</summary>
    internal const int PageSize = 2_000;

    internal const int PagesPerRun = 20;

    public override string Name => JobName;

    protected override async Task<TableWalkStep> StepAsync(JobRun run, TableWalkPosition position, CancellationToken ct)
    {
        await using var db = await run.Services.GetRequiredService<INocturneDbContextFactory>().CreateAsync(ct);
        var page = await TrioTargetBackfill.FillTenantAsync(
            db, run.RequiredTenant.TenantId, (position.At, position.After), maxPages: 1, pageSize, TimeSpan.Zero, TimeSpan.Zero, ct);
        return new TableWalkStep(page.Next is { } last ? position with { At = last.At, After = last.Id } : null, page.Changed);
    }

    protected override void Report(JobRun run, IReadOnlyList<TableWalkStep> steps) =>
        logger.LogInformation(
            "Filled the target of {Changed} Trio snapshot(s) for tenant {TenantId}", steps.Sum(s => s.Changed), run.RequiredTenant.TenantId);
}
