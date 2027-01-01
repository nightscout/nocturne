using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Stores, for each tenant, the hash of the legacy id of each treatment row written before the hash was kept
/// (<see cref="IWireHashBackfill"/>). Until a row has one, a pull finds it by the hash only near its own time. The blocks
/// of erased treatments get theirs too.
/// </summary>
/// <remarks>
/// A version from before the hash writes rows with none, while an update overlaps or after a rollback. So the tenant is
/// walked a second time after <see cref="Interval"/>, and the job never ends: each <see cref="Interval"/>, and when a
/// process starts, it reads the rows changed since <see cref="Interval"/> before its last run. An older version does not run
/// it, so that run is from before anything such a version wrote. A bulk change of an id that leaves <c>sys_updated_at</c>
/// alone is not seen.
/// <para>
/// From the second walk on, each read is one run however many rows it has, and starts again when it is stopped: the cursor
/// then always holds the time a whole read began, which one that resumed part way could not.
/// </para>
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Writes legacy_id_hash and split_carbs_hash alone, which are derived from the legacy id and never sent.")]
internal sealed class WireHashBackfillJob(ILogger<WireHashBackfillJob> logger, int stepsPerRun = WireHashBackfillJob.StepsPerRun)
    : IScheduledJob
{
    internal const string JobName = IWireHashBackfill.JobName;

    internal const int StepsPerRun = 20;

    private const int FirstWalkDone = -1;

    internal static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    /// <summary>At a start every tenant's row is due at once.</summary>
    public int MaxConcurrency => 1;

    public bool IsDueAtStart => true;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var backfill = run.Services.GetRequiredService<IWireHashBackfill>();
        if (run.Cursor is { Page: < 0 } whole)
            return await ReadSinceAsync(run, backfill, FromOf(whole), ct);

        var start = WireHashBackfillPosition.Start;
        var position = run.Cursor is { } cursor
            ? new WireHashBackfillPosition(cursor.Page ?? start.Table, cursor.At?.UtcDateTime ?? start.At, cursor.Id ?? start.After)
            : start;
        var hashed = 0;
        for (var steps = 0; steps < stepsPerRun; steps++)
        {
            var step = await backfill.RunAsync(position, ct);
            hashed += step.Hashed;
            if (step.Next is not { } next)
            {
                Report(run, hashed);
                return JobOutcome.Resume(new JobCursor(Page: FirstWalkDone), run.StartedAt + Interval);
            }

            position = next;
            await PauseAsync(step, ct);
        }

        Report(run, hashed);
        return JobOutcome.Resume(
            new JobCursor(At: new DateTimeOffset(position.At, TimeSpan.Zero), Id: position.After, Page: position.Table), run.StartedAt);
    }

    /// <summary>
    /// Where the read of a cursor whose first walk is done starts. One without a time, and one with a row id, which an
    /// earlier version left part way through its second walk, read everything.
    /// </summary>
    private static DateTime FromOf(JobCursor cursor) =>
        cursor is { Id: null, At: { } lastRun } ? (lastRun - Interval).UtcDateTime : WireHashBackfillPosition.Start.At;

    private async Task<JobOutcome> ReadSinceAsync(JobRun run, IWireHashBackfill backfill, DateTime from, CancellationToken ct)
    {
        var position = WireHashBackfillPosition.Start with { At = from };
        var hashed = 0;
        while (true)
        {
            var step = await backfill.RunAsync(position, ct);
            hashed += step.Hashed;
            if (step.Next is not { } next)
                break;

            if (next.Table == position.Table)
                await PauseAsync(step, ct);
            else
                next = next with { At = from };
            position = next;
        }

        Report(run, hashed);
        return JobOutcome.Resume(new JobCursor(At: run.StartedAt, Page: FirstWalkDone), run.StartedAt + Interval);
    }

    private static Task PauseAsync(WireHashBackfillStep step, CancellationToken ct) =>
        Task.Delay(step.Hashed > 0 ? TenantSweepPaging.PauseAfterWrite : TenantSweepPaging.PauseAfterRead, ct);

    private void Report(JobRun run, int hashed)
    {
        if (hashed > 0)
            logger.LogInformation(
                "Stored {Hashed} hashes of treatment ids for tenant {TenantId}", hashed, run.RequiredTenant.TenantId);
    }
}
