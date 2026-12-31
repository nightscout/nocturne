using Nocturne.API.Services.Audit;
using Nocturne.API.Services.Caching;
using Nocturne.API.Services.Profiles.Resolvers;
using Nocturne.API.Services.V4;
using Nocturne.Core.Contracts.Events;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Takes, once per tenant, the rate from the stored temp basals that got it from a dose sent with them
/// (<see cref="DoseCountedAsBasal"/>), <see cref="PagesPerRun"/> pages a run.
/// </summary>
/// <remarks>
/// Each page commits alone and the cursor is the last row a run read, so a run that was stopped starts again at rows that
/// are corrected already and no longer found. The cursor's <see cref="JobCursor.Page"/> is the start of the first run in
/// Unix seconds, since a row written after it is not the job's. No client is told of a corrected row live, and nothing is sent to
/// Nightscout; a v3 history client gets the row once more, as a save stamps it.
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentDoseOrTimeLocally, "Takes the rate, and for a percent the scheduled rate, from temp basals that got it from the insulin of the bolus under the same id, where no one changed the row. The upstream keeps the document it was sent until someone edits the record. Time, duration, insulin and the identity columns are untouched.")]
internal sealed class DoseCountedAsBasalJob(
    ILogger<DoseCountedAsBasalJob> logger,
    int pageSize = TenantSweepPaging.PageSize, int pagesPerRun = DoseCountedAsBasalJob.PagesPerRun, TimeSpan? pause = null)
    : IScheduledJob
{
    internal const string JobName = "dose-counted-as-basal";

    internal const int PagesPerRun = 20;

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    public int MaxConcurrency => 1;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var contexts = run.Services.GetRequiredService<INocturneDbContextFactory>();
        var auditedSince = await run.Services.GetRequiredService<MutationAuditHorizon>().CompleteSinceAsync(ct);
        var reresolver = run.Services.GetRequiredService<ITempBasalRateReresolver>();
        // A rate that is stored must not come from a kept copy of the schedules.
        run.Services.GetRequiredService<ProfileVersionCache>().ReadUncached();
        var rates = run.Services.GetRequiredService<RelativeTempBasalRates>();

        var began = run.Cursor?.Page ?? (int)run.StartedAt.ToUnixTimeSeconds();
        var writtenBefore = DateTimeOffset.FromUnixTimeSeconds(began).UtcDateTime;
        TimedKey? next = run.Cursor is { At: { } at, Id: { } id } ? new TimedKey(at.UtcDateTime, id) : TimedKey.Start;
        var (corrected, changed) = (0, 0);
        try
        {
            for (var pages = 0; pages < pagesPerRun && next is { } after; pages++)
            {
                await using var db = await contexts.CreateAsync(ct);
                var page = await DoseCountedAsBasal.CorrectPageAsync(db, after, pageSize, writtenBefore, auditedSince, rates.RatesAtAsync, ct);
                (next, corrected, changed) = (page.Next, corrected + page.Corrected, changed + page.Changed);
                // A schedule saved since the scope first read the schedules passed over rows that still had the wrong rate.
                if (page.Relative is { } span)
                    await reresolver.WithinAsync(span.First, span.Last, CancellationToken.None);
                await Task.Delay(pause ?? (page.Corrected > 0 ? TenantSweepPaging.PauseAfterWrite : TenantSweepPaging.PauseAfterRead), ct);
            }
        }
        finally
        {
            await ReportAsync(run, corrected, changed, isLast: next is null);
        }

        return next is { } last
            ? JobOutcome.Resume(new JobCursor(At: new DateTimeOffset(last.At, TimeSpan.Zero), Id: last.Id, Page: began), run.StartedAt)
            : JobOutcome.Done;
    }

    /// <remarks>
    /// The last run clears the caches also when it corrected nothing: one before it can have been killed after a page.
    /// </remarks>
    private async Task ReportAsync(JobRun run, int corrected, int changed, bool isLast)
    {
        if (corrected > 0 || isLast)
        {
            await run.Services.GetRequiredService<IRecordChangePublisher>().PublishWrittenAsync([typeof(TempBasal)]);
            foreach (var family in LegacyReadCacheInvalidation.MadeFromSchedule)
                await run.Services.GetRequiredService<ITenantCache>().RemoveFamilyAsync(family, CancellationToken.None);
        }

        if (corrected + changed > 0)
            logger.LogInformation(
                "Took the rate worked out from a dose from {Corrected} temp basal(s) of tenant {TenantId} and left {Changed} that someone changed, or may have",
                corrected, run.RequiredTenant.TenantId, changed);
    }
}
