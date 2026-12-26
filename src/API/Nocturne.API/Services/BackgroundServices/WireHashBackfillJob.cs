using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Stores, for each tenant, the hash of the legacy id of each treatment row written before the hash was kept
/// (<see cref="IWireHashBackfill"/>). Until a row has one, a pull finds it by the hash only near its own time. The blocks
/// of erased treatments get theirs too, which is why it runs again as v2.
/// </summary>
/// <remarks>
/// An older version can still serve during an update and write rows with no hash behind the walk, so the tenant is walked a
/// second time after <see cref="OverlapEndsAfter"/>. A cursor of the second walk
/// holds the complement of its table as the page, which is negative.
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Writes legacy_id_hash and split_carbs_hash alone, which are derived from the legacy id and never sent.")]
internal sealed class WireHashBackfillJob(ILogger<WireHashBackfillJob> logger, int stepsPerRun = WireHashBackfillJob.StepsPerRun)
    : IScheduledJob
{
    internal const string JobName = "wire-hash-backfill-v2";

    internal const int StepsPerRun = 20;

    internal static readonly TimeSpan OverlapEndsAfter = TimeSpan.FromDays(1);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var backfill = run.Services.GetRequiredService<IWireHashBackfill>();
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
                return again ? JobOutcome.Done : JobOutcome.Resume(CursorOf(start, again: true), run.StartedAt + OverlapEndsAfter);
            }

            position = next;
            await Task.Delay(step.Hashed > 0 ? TenantSweepPaging.PauseAfterWrite : TenantSweepPaging.PauseAfterRead, ct);
        }

        Report(run, hashed);
        return JobOutcome.Resume(CursorOf(position, again), run.StartedAt);
    }

    private static JobCursor CursorOf(WireHashBackfillPosition position, bool again) =>
        new(At: new DateTimeOffset(position.At, TimeSpan.Zero), Id: position.After, Page: again ? ~position.Table : position.Table);

    private void Report(JobRun run, int hashed)
    {
        if (hashed > 0)
            logger.LogInformation(
                "Stored {Hashed} hashes of treatment ids for tenant {TenantId}", hashed, run.RequiredTenant.TenantId);
    }
}
