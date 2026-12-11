using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Lower-cases, for each tenant, the uuid-shaped legacy ids stored in another case before every write
/// stored them in lower case (<see cref="ILegacyIdCaseBackfill"/>), so a lookup that asks only for the
/// lower-case form finds every row.
/// </summary>
/// <remarks>
/// Runs <see cref="StepsPerRun"/> windows a run and resumes at the next. A tenant with nothing to lower-case
/// costs one read of each record table, a window at a time. A second run finds nothing to change.
/// </remarks>
internal sealed class LegacyIdCaseBackfillJob(ILogger<LegacyIdCaseBackfillJob> logger, int stepsPerRun = LegacyIdCaseBackfillJob.StepsPerRun)
    : IScheduledJob
{
    internal const string JobName = "legacy-id-case-backfill";

    internal const int StepsPerRun = 20;

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var backfill = run.Services.GetRequiredService<ILegacyIdCaseBackfill>();
        var start = LegacyIdCaseBackfillPosition.Start;
        var position = run.Cursor is { } cursor
            ? new LegacyIdCaseBackfillPosition(cursor.Page ?? start.Table, cursor.At?.UtcDateTime ?? start.At, cursor.Id ?? start.After)
            : start;
        var (lowered, retired, merged) = (0, 0, 0);
        for (var steps = 0; steps < stepsPerRun; steps++)
        {
            var step = await backfill.RunAsync(position, ct);
            (lowered, retired, merged) = (lowered + step.Lowered, retired + step.Retired, merged + step.Merged);
            if (step.Next is not { } next)
            {
                Report(run, lowered, retired, merged);
                return JobOutcome.Done;
            }

            position = next;
            var wrote = step.Lowered + step.Retired + step.Merged > 0;
            await Task.Delay(wrote ? TenantSweepPaging.PauseAfterWrite : TenantSweepPaging.PauseAfterRead, ct);
        }

        Report(run, lowered, retired, merged);
        return JobOutcome.Resume(
            new JobCursor(At: new DateTimeOffset(position.At, TimeSpan.Zero), Id: position.After, Page: position.Table), run.StartedAt);
    }

    private void Report(JobRun run, int lowered, int retired, int merged)
    {
        if (lowered + retired + merged == 0)
            return;

        logger.LogInformation(
            "Lower-cased {Lowered} uuid legacy ids, soft-deleted {Retired} rows another row held the id of in another case and merged {Merged} recreation blocks for tenant {TenantId}",
            lowered, retired, merged, run.Tenant!.TenantId);
    }
}
