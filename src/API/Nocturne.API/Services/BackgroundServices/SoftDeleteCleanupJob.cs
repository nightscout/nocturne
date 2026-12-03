using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;
using Nocturne.Core.Contracts.Jobs;
using Nocturne.Infrastructure.Data;
using Nocturne.Infrastructure.Data.Entities;
using Nocturne.Infrastructure.Data.Extensions;
using Nocturne.Infrastructure.Data.Services;
using Nocturne.Infrastructure.Data.Services.Deduplication;

namespace Nocturne.API.Services.BackgroundServices;

/// <summary>
/// Hard-deletes a tenant's soft-deleted records past its retention period, in batches to avoid WAL
/// bloat. The tables behind the Nightscout v3 collections (<see cref="V3CollectionTables"/>) are never
/// purged: a v3 history read sends a deleted document whole for as long as it is kept. A purged row the
/// user deleted leaves its re-creation blocks, so its delete still holds against a resync.
/// </summary>
public class SoftDeleteCleanupJob(
    IConfiguration configuration,
    ILogger<SoftDeleteCleanupJob> logger) : IScheduledJob
{
    internal const string JobName = "soft-delete-cleanup";

    internal static readonly TimeSpan Interval = TimeSpan.FromDays(1);

    private const int BatchSize = 10_000;

    public string Name => JobName;

    public JobEnrolment Enrolment => JobEnrolment.PerTenant;

    /// <summary>
    /// Every table this job purges: the one behind each tenant-scoped soft-deletable entity, except the
    /// <see cref="V3CollectionTables"/>. Restricted to tenant-scoped entities because
    /// <see cref="RetentionPurgeExtensions.PurgeOlderThanAsync"/> relies on row-level security to keep
    /// its raw DELETE inside one tenant.
    /// </summary>
    internal static IReadOnlyList<PurgeTable> SoftDeletableTables(IModel model)
    {
        var kept = V3CollectionTables.TableNames(model);
        return [.. model.GetEntityTypes()
            .Where(t => typeof(ISoftDeletable).IsAssignableFrom(t.ClrType)
                        && typeof(ITenantScoped).IsAssignableFrom(t.ClrType)
                        && t.BaseType is null
                        && t.GetTableName() is { } table
                        && !kept.Contains(table))
            .Select(t => new PurgeTable(t.GetTableName()!, LinkedRecordTypes.LinkedRecordTypeKeyOf(t.ClrType), t))
            .DistinctBy(t => t.Table)
            .OrderBy(t => t.Table, StringComparer.Ordinal)];
    }

    /// <summary>
    /// A table the job purges, with the <see cref="Nocturne.Core.Models.RecordTypeKeys"/> key its
    /// rows are linked under when deduplication covers them, and the entity its blocks are read from.
    /// </summary>
    internal sealed record PurgeTable(string Table, string? LinkedRecordType, IEntityType Entity);

    public async Task<JobOutcome> RunAsync(JobRun run, CancellationToken ct)
    {
        var tenantId = run.Tenant!.TenantId;
        var contexts = run.Services.GetRequiredService<INocturneDbContextFactory>();

        IReadOnlyList<PurgeTable> tables;
        int? configuredDays;
        await using (var db = await contexts.CreateAsync(ct))
        {
            tables = SoftDeletableTables(db.Model);
            configuredDays = await db.TenantDataRetentionConfig
                .Select(c => c.SoftDeleteRetentionDays)
                .FirstOrDefaultAsync(ct);
        }

        var retentionDays = SoftDeleteRetentionPolicy.ResolveDays(configuredDays, configuration);
        var minAge = TimeSpan.FromDays(retentionDays);

        var totalDeleted = 0;
        foreach (var table in tables)
        {
            totalDeleted += await contexts.PurgeOlderThanAsync(
                tenantId, table.Table, AgeColumn, minAge, BatchSize, table.LinkedRecordType, table.Entity, ct);
        }

        if (totalDeleted > 0)
        {
            logger.LogInformation(
                "Soft-delete cleanup for tenant {TenantId}: hard-deleted {Count} expired records "
                + "(retention: {Days} days)",
                tenantId, totalDeleted, retentionDays);
        }

        return JobOutcome.Resume(null, run.StartedAt + Interval);
    }

    /// <summary>Age column on every soft-deletable table.</summary>
    internal const string AgeColumn = "deleted_at";
}
