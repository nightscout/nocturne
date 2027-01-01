using Nocturne.API.Services.Caching;
using Nocturne.Core.Contracts.Events;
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
/// A version from before the rule looks a record up by the id as sent, so after a rollback it misses a lower-cased row and
/// stores the record again. A tenant with nothing to lower-case costs one read of each table the job walks, a window at a
/// time: every table but the profile tables here, and only those in <see cref="LegacyIdCaseProfileBackfillJob"/>. Both save
/// a position as an index into the one table list of <see cref="LegacyIdCaseBackfill"/>.
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesIdentityKeepingUpstreamResolvable, "Lower-cases the uuid-shaped legacy ids of every record table. Of the rows of one source that hold one id in two cases it keeps one and retires the others, as a system soft-delete that stays local, and the one kept takes what it lacks from them, which can be a dose or a time; upstream keeps what it was sent. Write-back resolves the upstream copy through LegacyIdCase.NamesUpstream and UpstreamForms, which compare and list the id in every case, so the upstream copy under the old case is still found.")]
internal sealed class LegacyIdCaseBackfillJob(ILogger<LegacyIdCaseBackfillJob> logger, int stepsPerRun = LegacyIdCaseBackfillJobBase.StepsPerRun)
    : LegacyIdCaseBackfillJobBase(logger, LegacyIdCaseScope.Records, stepsPerRun)
{
    internal const string JobName = "legacy-id-case-backfill-v2";

    public override string Name => JobName;
}

/// <summary>
/// <see cref="LegacyIdCaseBackfillJob"/> for the document ids of the five profile tables' keys
/// (<see cref="LegacyIdCaseScope.ProfileDocuments"/>), a job of its own because it came later, when many tenants'
/// record tables had been walked.
/// </summary>
[WriteBackEffect(WriteBackEffect.ChangesIdentityKeepingUpstreamResolvable, "Lower-cases the document id of the legacy keys of the five profile tables and retires the rows of a document held in two cases as a system soft-delete that stays local. A profile goes upstream under the ObjectId UpstreamObjectId.Of derives from the uuid, which is the same for both cases, so an edit after the job replaces the document sent before it.")]
internal sealed class LegacyIdCaseProfileBackfillJob(
    ILogger<LegacyIdCaseProfileBackfillJob> logger, int stepsPerRun = LegacyIdCaseBackfillJobBase.StepsPerRun)
    : LegacyIdCaseBackfillJobBase(logger, LegacyIdCaseScope.ProfileDocuments, stepsPerRun)
{
    internal const string JobName = "legacy-id-case-profile-backfill-v2";

    public override string Name => JobName;
}

/// <summary>The windows a <see cref="LegacyIdCaseScope"/> is lower-cased in.</summary>
internal abstract class LegacyIdCaseBackfillJobBase(ILogger logger, LegacyIdCaseScope scope, int stepsPerRun)
    : StandingBackfillJob<LegacyIdCaseBackfillStep>(stepsPerRun)
{
    internal const int StepsPerRun = 20;

    protected override async Task<LegacyIdCaseBackfillStep> StepAsync(JobRun run, TableWalkPosition position, CancellationToken ct)
    {
        var step = await run.Services.GetRequiredService<ILegacyIdCaseBackfill>().RunAsync(scope, position, ct);
        if (step.Retired > 0)
        {
            await run.Services.GetRequiredService<IRecordChangePublisher>().PublishWrittenAsync(step.RetiredOf);
            await run.Services.GetRequiredService<ITenantCache>().RemoveFamilyAsync(TenantCacheFamily.Statistics, CancellationToken.None);
        }

        return step;
    }

    protected override void Report(JobRun run, IReadOnlyList<LegacyIdCaseBackfillStep> steps) =>
        logger.LogInformation(
            "Lower-cased {Lowered} uuid legacy ids, soft-deleted {Retired} rows another row held the id of in another case and merged {Merged} recreation blocks for tenant {TenantId}",
            steps.Sum(s => s.Lowered), steps.Sum(s => s.Retired), steps.Sum(s => s.Merged), run.RequiredTenant.TenantId);
}
