using Microsoft.EntityFrameworkCore;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Core.Contracts.Repositories;
using Nocturne.Core.Contracts.V4.Repositories;
using Nocturne.Core.Models;
using Nocturne.Core.Models.V4;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Extensions;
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

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var history = run.Services.GetRequiredService<IAidConfigurationRepository>();
        var after = run.Cursor is { At: { } at, Id: { } id } ? (At: at.UtcDateTime, Id: id) : default;
        if (run.Cursor is null)
            await RecordDocumentAsync(run, history, ct);

        for (var page = 0; page < pagesPerRun; page++)
        {
            var statuses = await ReadPageAsync(run, after, ct);
            await history.RecordAsync(
                [.. statuses.Select(AapsConfigurationReader.OfStatus).OfType<AidConfigurationObservation>()], ct);
            if (statuses.Count < pageSize)
            {
                logger.LogInformation("Filled the AID configuration history of tenant {TenantId}", run.RequiredTenant.TenantId);
                return JobOutcome.Done;
            }

            after = (statuses[^1].Timestamp, statuses[^1].Id);
            await Task.Delay(TenantSweepPaging.PauseAfterWrite, ct);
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

    private async Task<List<DeviceStatusExtras>> ReadPageAsync(JobRun run, (DateTime At, Guid Id) after, CancellationToken ct)
    {
        await using var db = await run.Services.GetRequiredService<INocturneDbContextFactory>().CreateAsync(ct);
        var rows = await db.DeviceStatusExtras
            .FromSql(LiveRows.Apply(db.TenantId, $"""
                SELECT * FROM device_status_extras e
                WHERE LIVE_ROWS(e) AND jsonb_exists(extras, {AapsConfigurationReader.StatusKey})
                """, "e"))
            .AsNoTracking()
            .Where(e => e.Timestamp > after.At || (e.Timestamp == after.At && e.Id > after.Id))
            .OrderBy(e => e.Timestamp).ThenBy(e => e.Id)
            .Take(pageSize)
            .ToListAsync(ct);
        return rows.ConvertAll(DeviceStatusExtrasMapper.ToDomainModel);
    }
}
