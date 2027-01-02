using Nocturne.API.Services.Jobs;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Reads once per tenant what AAPS said of its pump out of every stored pump status, then gives every stored AAPS temp
/// basal the scheduled rate of its pump (<see cref="AapsScheduledRates"/>), <see cref="PagesPerRun"/> pages a run.
/// </summary>
/// <remarks>
/// The cursor's <see cref="JobCursor.Page"/> is the step. A temp basal still settling is left to
/// <see cref="AapsScheduledRateJob"/>.
/// </remarks>
[WriteBackEffect(WriteBackEffect.ChangesSentRowsLocally, "Sets the empty scheduled_rate of AAPS temp basals from the pump status near their start, and the columns of pump_snapshots derived from their additional_properties, over all of the history. Rate, duration, insulin, the identity columns and sys_updated_at are untouched, and nothing is sent again.")]
internal sealed class AapsScheduledRateBackfillJob(
    ILogger<AapsScheduledRateBackfillJob> logger,
    int pageSize = TenantSweepPaging.PageSize, int pagesPerRun = AapsScheduledRateBackfillJob.PagesPerRun)
    : IScheduledJob
{
    internal const string JobName = "aaps-scheduled-rate-backfill";

    internal const int PagesPerRun = 20;

    private const int ReportStep = 0;
    private const int RateStep = 1;

    private static readonly DateTime End = DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc);

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    /// <inheritdoc cref="BackfillJobs.MaxConcurrency"/>
    public int MaxConcurrency => BackfillJobs.MaxConcurrency;

    public string ConcurrencyGroup => BackfillJobs.ConcurrencyGroup;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var tenantId = run.RequiredTenant.TenantId;
        var settledBy = (run.StartedAt - TempBasalOriginCorroborationJob.SettlingDelay).UtcDateTime;
        var step = run.Cursor?.Page ?? ReportStep;
        var next = run.Cursor is { At: { } at, Id: { } id } ? (at.UtcDateTime, id) : ((DateTime At, Guid Id)?)null;
        var rates = 0;
        var done = false;

        try
        {
            await using var db = await run.Services.GetRequiredService<INocturneDbContextFactory>().CreateAsync(ct);
            for (var pages = 0; pages < pagesPerRun && !done; pages++)
            {
                var page = step == ReportStep
                    ? await AapsScheduledRates.FillReportsPageAsync(db, tenantId, DateTime.UnixEpoch, End, next, pageSize, ct)
                    : await AapsScheduledRates.FillRatesPageAsync(
                        db, tenantId, DateTime.UnixEpoch, End, settledBy, next, pageSize, ct);
                if (step == RateStep)
                    rates += page.Written;

                next = page.Next;
                if (next is null)
                    (step, done) = (RateStep, step == RateStep);
                await Task.Delay(page.Written > 0 ? TenantSweepPaging.PauseAfterWrite : TenantSweepPaging.PauseAfterRead, ct);
            }
        }
        finally
        {
            await AapsScheduledRateJob.AnnounceAsync(run, rates, logger);
        }

        return done
            ? JobOutcome.Done
            : JobOutcome.Resume(
                new JobCursor(At: next is { } n ? new DateTimeOffset(n.At, TimeSpan.Zero) : null, Id: next?.Id, Page: step), run.StartedAt);
    }
}
