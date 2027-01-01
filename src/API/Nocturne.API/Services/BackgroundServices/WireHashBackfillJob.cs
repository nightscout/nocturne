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
/// A version from before the hash writes rows with none, while an update overlaps or after a rollback, and may change an id
/// beside the hash of the old one. So the tenant is walked a second time after <see cref="Interval"/>, and the job never
/// ends: each <see cref="Interval"/>, and when a process starts, it reads the rows changed since <see cref="Interval"/>
/// before its last run. An older version does not run it, so that run is from before anything such a version wrote, and no
/// row older than that is read again.
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Writes legacy_id_hash and split_carbs_hash alone, which are derived from the legacy id and never sent.")]
internal sealed class WireHashBackfillJob(ILogger<WireHashBackfillJob> logger, int stepsPerRun = WireHashBackfillJob.StepsPerRun)
    : IScheduledJob
{
    internal const string JobName = IWireHashBackfill.JobName;

    internal const int StepsPerRun = 20;

    internal static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    /// <summary>At a start every tenant's row is due at once.</summary>
    public int MaxConcurrency => 1;

    public bool IsDueAtStart => true;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var backfill = run.Services.GetRequiredService<IWireHashBackfill>();
        if (run.Cursor is { Page: < 0, Id: null, At: { } lastRun })
            return await ReadChangedAsync(run, backfill, lastRun - Interval, ct);

        var start = WireHashBackfillPosition.Start;
        var again = run.Cursor is { Page: < 0 };
        var position = run.Cursor is { } cursor
            ? new WireHashBackfillPosition(
                again ? ~cursor.Page!.Value : cursor.Page ?? start.Table, cursor.At?.UtcDateTime ?? start.At, cursor.Id ?? start.After)
            : start;
        var hashed = 0;
        for (var steps = 0; steps < stepsPerRun; steps++)
        {
            var step = await backfill.RunAsync(position, ct);
            hashed += step.Hashed;
            if (step.Next is not { } next)
            {
                Report(run, hashed);
                return again ? ReadChangesLater(run) : JobOutcome.Resume(CursorOf(start, again: true), run.StartedAt + Interval);
            }

            position = next;
            await Task.Delay(step.Hashed > 0 ? TenantSweepPaging.PauseAfterWrite : TenantSweepPaging.PauseAfterRead, ct);
        }

        Report(run, hashed);
        return JobOutcome.Resume(CursorOf(position, again), run.StartedAt);
    }

    /// <summary>Hashes the rows changed since <paramref name="from"/>, in one run however many they are, since a cursor holds no second position.</summary>
    private async Task<JobOutcome> ReadChangedAsync(JobRun run, IWireHashBackfill backfill, DateTimeOffset from, CancellationToken ct)
    {
        var position = WireHashBackfillPosition.Start with { At = from.UtcDateTime };
        var hashed = 0;
        while (true)
        {
            var step = await backfill.RunAsync(position, ct);
            hashed += step.Hashed;
            if (step.Next is not { } next)
                break;

            var sameTable = next.Table == position.Table;
            position = sameTable ? next : next with { At = from.UtcDateTime };
            if (sameTable)
                await Task.Delay(step.Hashed > 0 ? TenantSweepPaging.PauseAfterWrite : TenantSweepPaging.PauseAfterRead, ct);
        }

        Report(run, hashed);
        return ReadChangesLater(run);
    }

    /// <summary>A cursor with no id is that of a tenant both walks are done for.</summary>
    private static JobOutcome ReadChangesLater(JobRun run) =>
        JobOutcome.Resume(new JobCursor(At: run.StartedAt, Page: ~WireHashBackfillPosition.Start.Table), run.StartedAt + Interval);

    private static JobCursor CursorOf(WireHashBackfillPosition position, bool again) =>
        new(At: new DateTimeOffset(position.At, TimeSpan.Zero), Id: position.After, Page: again ? ~position.Table : position.Table);

    private void Report(JobRun run, int hashed)
    {
        if (hashed > 0)
            logger.LogInformation(
                "Stored {Hashed} hashes of treatment ids for tenant {TenantId}", hashed, run.RequiredTenant.TenantId);
    }
}
