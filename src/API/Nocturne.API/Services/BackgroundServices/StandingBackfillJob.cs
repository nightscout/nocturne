using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// A backfill of what a version from before some rule stored, which such a version can store again: while an update
/// overlaps, or after a rollback. It walks each tenant twice, <see cref="Interval"/> apart, and never ends: each
/// <see cref="Interval"/>, and when a process starts, it reads the rows changed since <see cref="Interval"/> before its
/// last run.
/// </summary>
/// <remarks>
/// A version from before the rule does not have the job, so the last run is from before anything such a version wrote. One
/// whose job of this purpose ended needs another <see cref="Name"/>, or it ends the row again after a rollback. A bulk
/// change that leaves <c>sys_updated_at</c> alone is not seen.
/// <para>
/// From the second walk on, each read is one run however many rows it has, and starts again when it is stopped: the cursor
/// then always holds the time a whole read began, which one that resumed part way could not. A cursor's page is the table,
/// and negative once the first walk is done.
/// </para>
/// </remarks>
/// <param name="stepsPerRun">The windows a run of the first walk takes.</param>
/// <param name="pause">The pause after each window, in place of those of <see cref="TenantSweepPaging"/>.</param>
internal abstract class StandingBackfillJob(int stepsPerRun, TimeSpan? pause = null) : IScheduledJob
{
    private const int FirstWalkDone = -1;

    internal static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    public abstract string Name { get; }

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    /// <summary>At a start every tenant's row of each of these jobs is due at once.</summary>
    public int MaxConcurrency => 1;

    public string ConcurrencyGroup => "standing-backfill";

    public bool IsDueAtStart => true;

    /// <summary>Repairs the next window of rows from <paramref name="position"/>.</summary>
    protected abstract Task<TableWalkStep> StepAsync(JobRun run, TableWalkPosition position, CancellationToken ct);

    /// <summary>Logs what a run changed: <paramref name="steps"/> are those that changed something, at least one.</summary>
    protected abstract void Report(JobRun run, IReadOnlyList<TableWalkStep> steps);

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var changed = new List<TableWalkStep>();
        var outcome = run.Cursor is { Page: < 0 } whole
            ? await ReadSinceAsync(run, FromOf(whole), changed, ct)
            : await WalkAsync(run, changed, ct);
        if (changed.Count > 0)
            Report(run, changed);
        return outcome;
    }

    /// <summary>
    /// Where the read of a cursor whose first walk is done starts. One without a time, and one with a row id, which an
    /// earlier version left part way through its second walk, read everything.
    /// </summary>
    private static DateTime FromOf(JobCursor cursor) =>
        cursor is { Id: null, At: { } lastRun } ? (lastRun - Interval).UtcDateTime : TableWalkPosition.Start.At;

    private async Task<JobOutcome> WalkAsync(JobRun run, List<TableWalkStep> changed, CancellationToken ct)
    {
        var start = TableWalkPosition.Start;
        var position = run.Cursor is { } cursor
            ? new TableWalkPosition(cursor.Page ?? start.Table, cursor.At?.UtcDateTime ?? start.At, cursor.Id ?? start.After)
            : start;
        for (var steps = 0; steps < stepsPerRun; steps++)
        {
            var step = await StepAsync(run, position, changed, ct);
            if (step.Next is not { } next)
                return JobOutcome.Resume(new JobCursor(Page: FirstWalkDone), run.StartedAt + Interval);

            position = next;
            await PauseAsync(step, ct);
        }

        return JobOutcome.Resume(
            new JobCursor(At: new DateTimeOffset(position.At, TimeSpan.Zero), Id: position.After, Page: position.Table), run.StartedAt);
    }

    private async Task<JobOutcome> ReadSinceAsync(JobRun run, DateTime from, List<TableWalkStep> changed, CancellationToken ct)
    {
        var position = TableWalkPosition.Start with { At = from };
        while (true)
        {
            var step = await StepAsync(run, position, changed, ct);
            if (step.Next is not { } next)
                return JobOutcome.Resume(new JobCursor(At: run.StartedAt, Page: FirstWalkDone), run.StartedAt + Interval);

            if (next.After == Guid.Empty)
                next = next with { At = from };
            else
                await PauseAsync(step, ct);
            position = next;
        }
    }

    private async Task<TableWalkStep> StepAsync(JobRun run, TableWalkPosition position, List<TableWalkStep> changed, CancellationToken ct)
    {
        var step = await StepAsync(run, position, ct);
        if (step.Changed > 0)
            changed.Add(step);
        return step;
    }

    private Task PauseAsync(TableWalkStep step, CancellationToken ct) =>
        Task.Delay(pause ?? (step.Changed > 0 ? TenantSweepPaging.PauseAfterWrite : TenantSweepPaging.PauseAfterRead), ct);
}
