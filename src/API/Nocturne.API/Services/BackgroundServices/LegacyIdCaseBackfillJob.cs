using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Lower-cases, for each tenant, the uuid-shaped legacy ids stored in another case before every write
/// stored them in lower case (<see cref="ILegacyIdCaseBackfill"/>), so a lookup that asks only for the
/// lower-case form finds every row.
/// </summary>
/// <remarks>
/// Runs <see cref="LegacyIdCaseBackfillJobBase.StepsPerRun"/> windows a run and resumes at the next. A tenant with nothing to lower-case
/// costs one read of each table the job walks, a window at a time: every table but the profile tables here, and only
/// those in <see cref="LegacyIdCaseProfileBackfillJob"/>. Both save a position as an index into the one table list of
/// <see cref="LegacyIdCaseBackfill"/>, so the cursor of a run saved before the second job existed resumes where it stopped.
/// A second run finds nothing to change.
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesIdentityKeepingUpstreamResolvable, "Lower-cases the uuid-shaped legacy ids of every record table and retires the row of a pair that held one id in two cases, as a system soft-delete that stays local. Write-back resolves the upstream copy through LegacyIdCase.NamesUpstream and UpstreamForms, which compare and list the id in every case, so the upstream copy under the old case is still found.")]
internal sealed class LegacyIdCaseBackfillJob(ILogger<LegacyIdCaseBackfillJob> logger, int stepsPerRun = LegacyIdCaseBackfillJobBase.StepsPerRun)
    : LegacyIdCaseBackfillJobBase(logger, LegacyIdCaseScope.Records, stepsPerRun)
{
    internal const string JobName = "legacy-id-case-backfill";

    public override string Name => JobName;
}

/// <summary>
/// <see cref="LegacyIdCaseBackfillJob"/> for the document ids of the five profile tables' keys
/// (<see cref="LegacyIdCaseScope.ProfileDocuments"/>), a job of its own because a finished
/// <see cref="LegacyIdCaseBackfillJob"/> never comes due again and its tables are not walked a second time.
/// </summary>
[WriteBackEffect(WriteBackEffect.LosesSentIdentity, "Lower-cases the document id of the legacy keys of the five profile tables and retires the rows of a document held in two cases as a system soft-delete that stays local. The profile upsert sink (NightscoutUpsertWriteBackSink) POSTs or PUTs by id with no case lookup, so StringIdQuery and LegacyIdCase.UpstreamForms are never asked for a profile: a document first stored upstream in upper case gains a lower-case twin on its next send. The arrival rule (#6075) already sends these ids lower-cased, so the job does not start the split, but it does not keep the old case resolvable. Tracked in #6165.")]
internal sealed class LegacyIdCaseProfileBackfillJob(
    ILogger<LegacyIdCaseProfileBackfillJob> logger, int stepsPerRun = LegacyIdCaseBackfillJobBase.StepsPerRun)
    : LegacyIdCaseBackfillJobBase(logger, LegacyIdCaseScope.ProfileDocuments, stepsPerRun)
{
    internal const string JobName = "legacy-id-case-profile-backfill";

    public override string Name => JobName;
}

/// <summary>The windows a <see cref="LegacyIdCaseScope"/> is lower-cased in, a run at a time.</summary>
internal abstract class LegacyIdCaseBackfillJobBase(ILogger logger, LegacyIdCaseScope scope, int stepsPerRun) : IScheduledJob
{
    internal const int StepsPerRun = 20;

    public abstract string Name { get; }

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
            var step = await backfill.RunAsync(scope, position, ct);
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
            lowered, retired, merged, run.RequiredTenant.TenantId);
    }
}
