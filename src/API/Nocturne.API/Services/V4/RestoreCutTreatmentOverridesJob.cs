using Nocturne.API.Services.Jobs;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.V4;

/// <summary>
/// Gives back their end to a tenant's treatment override spans that a device status ended early, before the
/// override fold stopped ending them (<see cref="IStateSpanRepository.RestoreCutTreatmentOverridesAsync"/>).
/// </summary>
/// <remarks>
/// A fold no longer touches a treatment span, so only a new upload of its treatment would correct one already
/// cut. Each page is read on its own and written in its own short transaction, which locks only the spans it
/// restores. A second run finds every restored span at its end and writes nothing.
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentDoseOrTimeLocally, "Gives back their end_timestamp to treatment override spans a device status ended early (RestoreCutTreatmentOverridesAsync, WriteOrigin.Backfill), so a span's end and duration change. No identity column.")]
internal sealed class RestoreCutTreatmentOverridesJob(
    ILogger<RestoreCutTreatmentOverridesJob> logger, int pagesPerRun = RestoreCutTreatmentOverridesJob.PagesPerRun)
    : IScheduledJob
{
    internal const string JobName = "restore-cut-treatment-overrides";

    internal const int PagesPerRun = 20;

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    /// <inheritdoc cref="BackfillJobs.MaxConcurrency"/>
    public int MaxConcurrency => BackfillJobs.MaxConcurrency;

    public string ConcurrencyGroup => BackfillJobs.ConcurrencyGroup;

    /// <summary>Spreads the tenants' first runs over an hour, so a deploy does not start them all at once.</summary>
    public TimeSpan Spread => TimeSpan.FromHours(1);

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var store = run.Services.GetRequiredService<IStateSpanRepository>();
        var after = run.Cursor?.Id ?? Guid.Empty;
        var (restored, unproven) = (0, 0);
        for (var pages = 0; pages < pagesPerRun; pages++)
        {
            var page = await store.RestoreCutTreatmentOverridesAsync(after, TenantSweepPaging.PageSize, WriteOrigin.Backfill, ct);
            (restored, unproven) = (restored + page.Restored, unproven + page.Unproven);
            if (page.Last is not { } last)
            {
                Report(run, restored, unproven);
                return JobOutcome.Done;
            }

            after = last;
            await Task.Delay(page.Restored > 0 ? TenantSweepPaging.PauseAfterWrite : TenantSweepPaging.PauseAfterRead, ct);
        }

        Report(run, restored, unproven);
        return JobOutcome.Resume(new JobCursor(Id: after), run.StartedAt);
    }

    private void Report(JobRun run, int restored, int unproven)
    {
        if (restored + unproven == 0)
            return;

        logger.LogInformation(
            "Restored the end of {Restored} treatment override span(s) a device status ended early, and left {Unproven} that end before their duration but not on a device status, for tenant {TenantId}",
            restored, unproven, run.RequiredTenant.TenantId);
    }
}
