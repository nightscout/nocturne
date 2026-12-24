using Nocturne.Core.Contracts.DeviceStatuses;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Infrastructure.Data;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Adds the pump modes, pump suspensions and loop suspensions that the stored AAPS statuses of a tenant tell of
/// (<see cref="AapsModeHistory"/>), once. It changes no stored span.
/// </summary>
/// <remarks>
/// <para>The first run only keeps when it started, in the cursor. A loop that stopped before then with no
/// <c>OpenAPS Offline</c> treatment stored gets a <see cref="StateSpanCategory.LoopSuspension"/> span, which names no
/// treatment, so v1 and v3 serve none for it. One that stops later is told of by its treatment alone.</para>
/// <para>A mode that has not changed since before the live fold read the texts has no change for that fold to open a
/// span at, so the run leaves the mode and the suspension still reported open. A status can arrive while it runs, and
/// find neither to end: the statuses since shortly before the first run are folded again once both are written, which
/// changes nothing they already did. It is all of those, not the ones after the last one read, since a run that failed
/// after it wrote may have read less. A status stored after that finds the open spans.</para>
/// <para>A run again finds what the last one wrote stored, and adds only the rest.</para>
/// </remarks>
[WriteBackEffect(WriteBackEffect.TouchesNoSentRow, "Adds PumpMode spans, a category neither a treatment nor an activity is stored as, and LoopSuspension spans without the treatments marker (StateSpanOrigin.WrittenFromTreatment), so write-back sends none of them.")]
internal sealed class BackfillAapsPumpModesJob(
    ILogger<BackfillAapsPumpModesJob> logger, int pageSize = BackfillAapsPumpModesJob.PageSize) : PumpModeSpanRefoldJob
{
    internal const string JobName = "backfill-aaps-pump-modes";

    internal const int PageSize = 5_000;

    private const int SpansPerWrite = 500;

    private static readonly TimeSpan FoldedAgainBefore = TimeSpan.FromHours(1);

    private static readonly string[] WaitsFor =
    [
        RefoldCutShortPumpModeSpansJob.JobName, RefoldCareLinkPumpClockSpansJob.JobName,
        RefoldOverlappingPumpSuspensionsJob.JobName,
    ];

    public override string Name => JobName;

    public override async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var snapshots = run.Services.GetRequiredService<IPumpSnapshotRepository>();
        if (run.Cursor?.At is not { } startedAt)
        {
            return await snapshots.GetFirstAapsModeAsync(ct) is null
                ? JobOutcome.Done
                : JobOutcome.Resume(new JobCursor(At: run.StartedAt), run.StartedAt);
        }

        if (await PumpModeSpanRefold.WaitForAsync(run, WaitsFor, logger, ct) is { } wait)
            return wait is JobOutcome.Resumed waiting ? JobOutcome.Resume(run.Cursor, waiting.NextDueAt) : wait;
        if (await snapshots.GetFirstAapsModeAsync(ct) is not { } first)
            return JobOutcome.Done;

        var store = run.Services.GetRequiredService<IStateSpanRepository>();
        var history = new AapsModeHistory(
            await store.GetAllCopiesAsync(StateSpanCategory.PumpMode, first, null, ct),
            await store.GetAllCopiesAsync(StateSpanCategory.LoopSuspension, first, null, ct),
            startedAt.UtcDateTime);

        var now = run.StartedAt.UtcDateTime;
        var last = (At: first, Id: Guid.Empty);
        var added = 0;
        while (true)
        {
            var page = await snapshots.GetPageAfterAsync(last, now, pageSize, ct: ct);
            foreach (var snapshot in page)
                history.Take(snapshot);
            if (page.Count > 0)
                last = (page[^1].Timestamp, page[^1].Id);
            if (page.Count < pageSize)
                break;
        }

        var open = history.Finish(now);
        foreach (var spans in history.Ended.Concat(open).Chunk(SpansPerWrite))
            added += (await store.BulkUpsertAsync(spans, WriteOrigin.Backfill, ct)).Count(s => s.Outcome == UpsertOutcome.Created);

        await FoldSinceAsync(run, snapshots, startedAt.UtcDateTime - FoldedAgainBefore, ct);
        logger.LogInformation(
            "Added {Added} AAPS mode span(s) from {From} for tenant {TenantId}", added, first, run.RequiredTenant.TenantId);
        return JobOutcome.Done;
    }

    private async Task FoldSinceAsync(
        JobRun run, IPumpSnapshotRepository snapshots, DateTime since, CancellationToken ct)
    {
        var last = (At: since, Id: Guid.Empty);
        var statuses = run.Services.GetRequiredService<IDeviceStatusService>();
        while (true)
        {
            var page = await snapshots.GetPageAfterAsync(last, DateTime.MaxValue, pageSize, ct: ct);
            if (page.Count > 0)
            {
                await statuses.ReplayPumpModesAsync([.. page.Select(p => p.Id)], WriteOrigin.Backfill, moveEndsWithStarts: false, ct);
                last = (page[^1].Timestamp, page[^1].Id);
            }

            if (page.Count < pageSize)
                return;
        }
    }
}
