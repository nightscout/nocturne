using Microsoft.EntityFrameworkCore;
using Nocturne.API.Services.Jobs;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities.V4;
using Nocturne.Infrastructure.Data.Mappers.V4;
using Nocturne.Infrastructure.Data.Services;

namespace Nocturne.API.Services.AidConfigurations;

/// <summary>
/// Fills the configuration history once per tenant from the stored <c>aaps</c> settings document and the stored device
/// statuses, oldest first.
/// </summary>
/// <remarks>A report counts once however often it is recorded, so uploads meanwhile and a repeated page do no harm.</remarks>
[WriteBackEffect(WriteBackEffect.TouchesNoSentRow, "Reads device statuses and the aaps settings document, and writes aid_configurations alone, which write-back never sends.")]
internal sealed class AidConfigurationBackfillJob(
    ILogger<AidConfigurationBackfillJob> logger,
    int pageSize = TenantSweepPaging.PageSize, int pagesPerRun = AidConfigurationBackfillJob.PagesPerRun)
    : IScheduledJob
{
    internal const string JobName = "aid-configuration-backfill";

    internal const int PagesPerRun = 20;

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    /// <inheritdoc cref="BackfillJobs.MaxConcurrency"/>
    public int MaxConcurrency => BackfillJobs.MaxConcurrency;

    public string ConcurrencyGroup => BackfillJobs.ConcurrencyGroup;

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var history = run.Services.GetRequiredService<IAidConfigurationRepository>();
        var after = run.Cursor is { At: { } at, Id: { } id } ? (At: at.UtcDateTime, Id: id) : default;

        // First and last: AAPS can replace the document while the job runs, or an older version of the API can store one.
        if (run.Cursor is null)
            await RecordDocumentAsync(run, history, ct);

        for (var page = 0; page < pagesPerRun; page++)
        {
            var rows = await ReadPageAsync(run, after, ct);
            // A status dated in the future says nothing of now, which the history would take it for.
            var reports = rows
                .Where(row => row.Extras is not null && row.Timestamp <= run.StartedAt.UtcDateTime)
                .Select(AapsConfigurationReader.OfStatus)
                .OfType<AidConfigurationObservation>()
                .ToList();
            await history.RecordAsync(reports, ct);
            if (rows.Count < pageSize)
            {
                await RecordDocumentAsync(run, history, ct);
                logger.LogInformation("Filled the AID configuration history of tenant {TenantId}", run.RequiredTenant.TenantId);
                return JobOutcome.Done;
            }

            after = (rows[^1].Timestamp, rows[^1].Id);
            await Task.Delay(reports.Count > 0 ? TenantSweepPaging.PauseAfterWrite : TenantSweepPaging.PauseAfterRead, ct);
        }

        return JobOutcome.Resume(new JobCursor(At: new DateTimeOffset(after.At, TimeSpan.Zero), Id: after.Id), run.StartedAt);
    }

    private static async Task RecordDocumentAsync(JobRun run, IAidConfigurationRepository history, CancellationToken ct)
    {
        var document = await run.Services.GetRequiredService<ISettingsRepository>()
            .GetSettingsByIdAsync(AapsConfigurationReader.DocumentKey, ct);
        if (document?.SrvModified is { } receivedAt
            && AapsConfigurationReader.OfDocument(document, receivedAt.ToUtcDateTime()) is { } report)
            await history.RecordAsync([report], ct);
    }

    /// <summary>
    /// The next rows in time, each with its extras only when they hold a configuration. A page is counted in rows read,
    /// since most tenants have many and none that match.
    /// </summary>
    private async Task<List<DeviceStatusExtras>> ReadPageAsync(JobRun run, (DateTime At, Guid Id) after, CancellationToken ct)
    {
        await using var db = await run.Services.GetRequiredService<INocturneDbContextFactory>().CreateAsync(ct);
        var rows = await db.DeviceStatusExtras.AsNoTracking()
            .Where(e => e.Timestamp >= after.At && (e.Timestamp > after.At || e.Id > after.Id))
            .OrderBy(e => e.Timestamp).ThenBy(e => e.Id)
            .Take(pageSize)
            .Select(e => new DeviceStatusExtrasEntity
            {
                Id = e.Id,
                Timestamp = e.Timestamp,
                ExtrasJson = EF.Functions.JsonExists(e.ExtrasJson!, AapsConfigurationReader.StatusKey) ? e.ExtrasJson : null,
            })
            .ToListAsync(ct);
        return rows.ConvertAll(DeviceStatusExtrasMapper.ToDomainModel);
    }
}
